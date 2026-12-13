using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Games.Minecraft;
using Launcher_Serveur.Core.Platform;
using Launcher_Serveur.Core.Servers;
using Launcher_Serveur.Sdk;

namespace Launcher_Serveur.Core.Extensions.Isolation
{
    public enum IsolatedState
    {
        Starting,
        Running,
        /// <summary>Plantée : relancée automatiquement bientôt.</summary>
        Restarting,
        /// <summary>Plantée trop souvent : attend que l'utilisateur la relance.</summary>
        Crashed,
        Stopped,
    }

    /// <summary>
    /// Une extension (API 2) qui tourne dans son propre processus. Si elle plante, le launcher et les serveurs continuent :
    /// elle est relancée (3 fois au plus en 5 minutes). Elle ne peut toucher aux serveurs qu'avec les permissions
    /// de son manifeste, et seulement en passant par le launcher.
    /// </summary>
    public sealed class IsolatedExtension : IDisposable
    {
        private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan BeforeStartTimeout = TimeSpan.FromSeconds(60);
        private static JobObject job;

        private readonly ExtensionManager manager;
        private readonly InstalledExtension ext;
        private readonly HashSet<string> permissions;
        private readonly ConcurrentDictionary<string, ActionCallbacks> actions = new ConcurrentDictionary<string, ActionCallbacks>();
        private readonly ConcurrentDictionary<string, ICommandContext> commandCalls = new ConcurrentDictionary<string, ICommandContext>();
        private readonly LinkedList<string> journal = new LinkedList<string>();
        private readonly List<DateTime> crashes = new List<DateTime>();
        private readonly object gate = new object();
        private Process process;
        private RpcChannel rpc;
        private Channel<object> lines;
        private Contributions contributions = new Contributions();
        private bool stopping;
        private long counter;
        private int generation;

        public IsolatedExtension(ExtensionManager manager, InstalledExtension ext)
        {
            this.manager = manager;
            this.ext = ext;
            permissions = new HashSet<string>(ext.Manifest.Permissions ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        }

        public string Id { get { return ext.Manifest.Id; } }
        public IsolatedState State { get; private set; } = IsolatedState.Stopped;
        /// <summary>Dernière erreur (à montrer à l'utilisateur), ou null.</summary>
        public string LastError { get; private set; }
        public int? ProcessId { get { try { return process != null && !process.HasExited ? process.Id : (int?)null; } catch { return null; } } }
        public bool IsRunning { get { return State == IsolatedState.Running; } }

        /// <summary>Dernières lignes écrites par l'extension (pour comprendre un plantage).</summary>
        public IReadOnlyList<string> Journal { get { lock (journal) return journal.ToList(); } }

        public event Action StateChanged;

        // ───────── Démarrage et arrêt ─────────

        /// <summary>Lance le processus et démarre l'extension. Retourne faux (avec LastError) si elle n'a pas pu démarrer.</summary>
        public async Task<bool> StartAsync()
        {
            int gen;
            lock (gate)
            {
                if (State == IsolatedState.Running || State == IsolatedState.Starting) return true;
                stopping = false;
                gen = ++generation;
                SetState(IsolatedState.Starting);
            }
            try
            {
                var p = new Process { StartInfo = StartInfo(), EnableRaisingEvents = true };
                p.Start();
                Group().Add(p);
                var channel = new RpcChannel(p.StandardOutput.BaseStream, p.StandardInput.BaseStream);
                channel.OnRequest = (m, args) => HandleAsync(m, args);
                channel.OnNotify = HandleNotify;
                channel.Closed += () => OnClosed(gen);
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) Write(e.Data); };
                p.BeginErrorReadLine();
                lock (gate)
                {
                    process = p;
                    rpc = channel;
                    lines = Channel.CreateBounded<object>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
                }
                _ = PumpLinesAsync(channel, lines.Reader);
                channel.Start();

                var init = new InitParams { Id = Id, DataFolder = DataFolder, Headless = manager.Headless };
                var c = await channel.CallAsync<Contributions>("init", init, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                lock (gate)
                {
                    if (gen != generation) return false;
                    contributions = c ?? new Contributions();
                    LastError = null;
                    SetState(IsolatedState.Running);
                }
                manager.SetContributions(this, contributions);
                return true;
            }
            catch (Exception ex)
            {
                RpcChannel channel;
                lock (gate)
                {
                    if (gen != generation) return false;
                    generation++;
                    LastError = "Impossible de la démarrer : " + Clean(ex);
                    channel = rpc;
                    rpc = null;
                    lines?.Writer.TryComplete();
                    Kill();
                    process = null;
                    SetState(IsolatedState.Crashed);
                }
                Write(LastError);
                channel?.Dispose();
                return false;
            }
        }

        public static string DataFolderFor(string id) { return Path.Combine(ExtensionManager.Folder, ".data", id); }
        private string DataFolder { get { return DataFolderFor(Id); } }

        private ProcessStartInfo StartInfo()
        {
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new System.Text.UTF8Encoding(false),
                StandardErrorEncoding = new System.Text.UTF8Encoding(false),
                WorkingDirectory = ext.Folder,
            };
            string exe = Environment.ProcessPath;
            psi.FileName = exe;
            // Lancé avec « dotnet launcher.dll » (tests) : on relance la même .dll
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
                psi.ArgumentList.Add(Assembly.GetEntryAssembly().Location);
            psi.ArgumentList.Add(ExtensionProcess.Argument);
            psi.ArgumentList.Add(ext.Folder);
            // Petit processus : pas de ramasse-miettes « serveur » qui réserve beaucoup de mémoire
            psi.Environment["DOTNET_gcServer"] = "0";
            return psi;
        }

        /// <summary>Windows : les extensions sont fermées avec le launcher, même s'il plante, et limitées à 2 Go de mémoire.</summary>
        private static JobObject Group()
        {
            if (job == null) job = new JobObject(2L * 1024 * 1024 * 1024);
            return job;
        }

        /// <summary>Arrête l'extension (le processus a 3 secondes pour se fermer).</summary>
        public async Task StopAsync()
        {
            Process p;
            RpcChannel channel;
            lock (gate)
            {
                stopping = true;
                generation++;
                p = process;
                channel = rpc;
                process = null;
                rpc = null;
                lines?.Writer.TryComplete();
                SetState(IsolatedState.Stopped);
            }
            manager.SetContributions(this, null);
            // Une extension figée peut ne plus rien lire : la fermeture du canal ne doit pas bloquer l'arrêt
            if (channel != null) _ = Task.Run(() => channel.Dispose());
            if (p == null) return;
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                    await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch { try { p.Kill(true); } catch { } }
            finally { p.Dispose(); }
        }

        /// <summary>Relance demandée par l'utilisateur (remet à zéro le compte des plantages).</summary>
        public async Task<bool> RestartAsync()
        {
            await StopAsync().ConfigureAwait(false);
            lock (crashes) crashes.Clear();
            return await StartAsync().ConfigureAwait(false);
        }

        private void OnClosed(int gen)
        {
            int delay;
            lock (gate)
            {
                if (stopping || gen != generation) return;
                generation++;
                lines?.Writer.TryComplete();
                int code = -1;
                try { if (process != null && process.WaitForExit(2000)) code = process.ExitCode; } catch { }
                Kill();
                process = null;
                rpc = null;
                LastError = "L'extension s'est arrêtée toute seule" + (code >= 0 ? " (code " + code + ")" : "") + ".";
                Write(LastError);
                lock (crashes)
                {
                    crashes.Add(DateTime.UtcNow);
                    crashes.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
                    delay = crashes.Count > 3 ? -1 : crashes.Count * 2;
                }
                if (delay < 0)
                {
                    LastError = "Elle a planté plusieurs fois de suite, alors le launcher l'a laissée arrêtée. Tes serveurs ne sont pas touchés.";
                    SetState(IsolatedState.Crashed);
                }
                else SetState(IsolatedState.Restarting);
            }
            foreach (var a in actions.Values) a.Log?.Invoke("L'extension s'est arrêtée pendant l'action.");
            if (delay >= 0)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(delay));
                    lock (gate) if (State != IsolatedState.Restarting) return;
                    State = IsolatedState.Stopped;
                    await StartAsync();
                });
            }
            manager.Alerts?.RaiseExternal(null, "ext-crash-" + Id, delay < 0 ? "error" : "warning",
                "Extension « " + ext.Manifest.Name + " » arrêtée", LastError + (delay >= 0 ? " Elle redémarre." : ""));
        }

        private void Kill()
        {
            try { if (process != null && !process.HasExited) process.Kill(true); } catch { }
        }

        private void SetState(IsolatedState s)
        {
            State = s;
            SafeEvents.Raise(StateChanged);
            manager.NotifyChanged();
        }

        private void Write(string line)
        {
            lock (journal)
            {
                journal.AddLast(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                while (journal.Count > 200) journal.RemoveFirst();
            }
            Console.Error.WriteLine("[" + Id + "] " + line);
        }

        public void Dispose()
        {
            try { StopAsync().Wait(4000); } catch { }
        }

        private RpcChannel Channel_()
        {
            var c = rpc;
            if (c == null || c.IsClosed || State != IsolatedState.Running) throw new RpcException(StoppedMessage);
            return c;
        }

        public string StoppedMessage
        {
            get
            {
                switch (State)
                {
                    case IsolatedState.Starting: return "L'extension démarre…";
                    case IsolatedState.Restarting: return "L'extension a planté, elle redémarre…";
                    case IsolatedState.Crashed: return LastError ?? "L'extension est arrêtée.";
                    default: return "L'extension est arrêtée.";
                }
            }
        }

        // ───────── Appels du launcher vers l'extension ─────────

        public async Task<RenderResult> RenderAsync(string view, ServerInstance s, UiSlot slot, bool desktop, IReadOnlyDictionary<string, string> values)
        {
            return await Channel_().CallAsync<RenderResult>("render", new { view, server = s == null ? null : Snapshot(s), slot, desktop, values }, RenderTimeout);
        }

        /// <summary>Exécute une action (bouton…). Retourne vrai s'il faut redessiner la vue.</summary>
        public async Task<bool> ActionAsync(string render, string action, ServerInstance s, IReadOnlyDictionary<string, string> values, ActionCallbacks ui)
        {
            var channel = Channel_();
            string call = "a" + Interlocked.Increment(ref counter);
            actions[call] = ui ?? new ActionCallbacks();
            try
            {
                var r = await channel.CallAsync("action", new { render, action, server = s == null ? null : Snapshot(s), values, call }, null, drain: true);
                return r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("refresh", out var refresh) || refresh.ValueKind != JsonValueKind.False;
            }
            finally { actions.TryRemove(call, out _); }
        }

        internal async Task BeforeStartAsync(ServerInstance s)
        {
            // Démarrage du launcher : l'extension n'est peut-être pas encore prête
            for (int i = 0; i < 150 && (State == IsolatedState.Starting || State == IsolatedState.Restarting); i++) await Task.Delay(100).ConfigureAwait(false);
            if (!contributions.BeforeStart || !IsRunning || !permissions.Contains(Permissions.Launch)) return;
            var r = await Channel_().CallAsync("beforeStart", new { server = Snapshot(s), env = s.LaunchEnvironment }, BeforeStartTimeout);
            var env = r.Get("env").As<Dictionary<string, string>>();
            if (env == null) return;
            s.LaunchEnvironment.Clear();
            foreach (var kv in env) if (!string.IsNullOrEmpty(kv.Key)) s.LaunchEnvironment[kv.Key] = kv.Value ?? "";
        }

        internal void OnLine(ServerInstance s, ConsoleLine line)
        {
            if (!contributions.Line || !IsRunning || !permissions.Contains(Permissions.Console)) return;
            var l = lines;
            l?.Writer.TryWrite(new { server = Snapshot(s, false), text = line.Text, kind = line.Kind.ToString().ToLowerInvariant() });
        }

        internal void OnStopped(ServerInstance s, int code, bool crashed)
        {
            if (!contributions.Stopped || !IsRunning) return;
            try { rpc?.Notify("stopped", new { server = Snapshot(s, false), code, crashed }); } catch { }
        }

        /// <summary>
        /// Les lignes de console partent par une file : si l'extension est lente, les plus anciennes sont perdues
        /// plutôt que de ralentir la lecture de la console du serveur.
        /// </summary>
        private static async Task PumpLinesAsync(RpcChannel channel, ChannelReader<object> reader)
        {
            try
            {
                await foreach (var item in reader.ReadAllAsync())
                {
                    if (channel.IsClosed) return;
                    channel.Notify("line", item);
                }
            }
            catch { }
        }

        public async Task<int> RunCommandAsync(string name, ICommandContext ctx)
        {
            var channel = Channel_();
            string call = "c" + Interlocked.Increment(ref counter);
            commandCalls[call] = ctx;
            try { return await channel.CallAsync<int>("command", new { name, args = ctx.Args, call }, null, drain: true); }
            finally { commandCalls.TryRemove(call, out _); }
        }

        // ───────── Appels de l'extension vers le launcher ─────────

        private void Require(string permission)
        {
            if (!permissions.Contains(permission))
                throw new RpcException("Cette extension n'a pas la permission « " + permission + " » (à demander dans son extension.json).");
        }

        private ServerInstance Server(JsonElement p)
        {
            string name = p.Str("name");
            return manager.Servers.Servers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new RpcException("Serveur introuvable : " + name);
        }

        private async Task<object> HandleAsync(string method, JsonElement p)
        {
            switch (method)
            {
                case "servers": return manager.Servers.Servers.Select(s => Snapshot(s)).ToList();
                case "server":
                {
                    string name = p.Str("name");
                    var s = manager.Servers.Servers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    return s == null ? null : Snapshot(s);
                }
                case "server.send":
                    Require(Permissions.Console);
                    Server(p).SendCommand(p.Str("command") ?? "");
                    return true;
                case "server.lines":
                {
                    Require(Permissions.Console);
                    int count = Math.Clamp(p.Int("count", 50), 1, 2000);
                    return Server(p).GetLogSnapshot(count).Select(raw =>
                    {
                        string text;
                        var kind = ServerInstance.DecodeKind(raw, out text);
                        return new ConsoleLineInfo { Text = text, Kind = kind.ToString().ToLowerInvariant() };
                    }).ToList();
                }
                case "server.restart":
                    Require(Permissions.Control);
                    Server(p).Restart();
                    return true;
                case "data.get":
                {
                    var s = Server(p);
                    string json;
                    return s.Settings.ExtensionData != null && s.Settings.ExtensionData.TryGetValue(Id, out json) ? json : null;
                }
                case "data.set":
                {
                    var s = Server(p);
                    string json = p.Str("json");
                    if (json != null && json.Length > 256 * 1024) throw new RpcException("Données trop grosses (256 Ko au plus par serveur).");
                    if (s.Settings.ExtensionData == null) s.Settings.ExtensionData = new Dictionary<string, string>();
                    if (json == null) s.Settings.ExtensionData.Remove(Id);
                    else s.Settings.ExtensionData[Id] = json;
                    s.SaveSettings();
                    return true;
                }
                case "addons.info":
                {
                    var a = new AddonAdapter(Server(p));
                    return new AddonInfo { Supported = a.Supported, Reason = a.Reason, Loader = a.Loader, GameVersion = a.GameVersion, FolderName = a.FolderName, FolderPath = a.FolderPath, Files = a.Files.ToList() };
                }
                case "addons.install":
                {
                    Require(Permissions.Addons);
                    string call = p.Str("call");
                    await new AddonAdapter(Server(p)).InstallFromModrinthAsync(p.Str("slug"), line => rpc?.Notify("log", new { call, text = line }));
                    return true;
                }
                case "addons.update":
                {
                    Require(Permissions.Addons);
                    string call = p.Str("call");
                    return await new AddonAdapter(Server(p)).UpdateAsync(p.Str("prefix"), line => rpc?.Notify("log", new { call, text = line }));
                }
                case "addons.enable":
                    Require(Permissions.Addons);
                    new AddonAdapter(Server(p)).SetEnabled(p.Str("file"), p.Bool("enabled"));
                    return true;
                case "act.confirm":
                {
                    ActionCallbacks ui;
                    if (!actions.TryGetValue(p.Str("call") ?? "", out ui) || ui.Confirm == null) return false;
                    return await ui.Confirm(p.Str("title"), p.Str("message"), p.Str("ok") ?? "OK");
                }
                case "act.alert":
                {
                    ActionCallbacks ui;
                    if (actions.TryGetValue(p.Str("call") ?? "", out ui) && ui.Alert != null) await ui.Alert(p.Str("title"), p.Str("message"));
                    return true;
                }
                case "cmd.find":
                {
                    ICommandContext ctx;
                    if (!commandCalls.TryGetValue(p.Str("call") ?? "", out ctx)) return null;
                    var found = ctx.FindServer(p.Str("name"));
                    if (found == null) return null;
                    var s = manager.Servers.Servers.FirstOrDefault(x => x.Name == found.Name);
                    return s == null ? null : Snapshot(s);
                }
            }
            throw new RpcException("Demande inconnue : " + method);
        }

        private void HandleNotify(string method, JsonElement p)
        {
            switch (method)
            {
                case "log": Write(p.Str("text") ?? ""); return;
                case "alert":
                {
                    string level = p.Str("level");
                    if (level != "info" && level != "warning" && level != "error") level = "info";
                    manager.Alerts?.RaiseExternal(p.Str("server"), "ext-" + Id + "-" + p.Str("key"), level, Short(p.Str("title"), 120), Short(p.Str("message"), 2000));
                    return;
                }
                case "server.info":
                {
                    var s = manager.Servers.Servers.FirstOrDefault(x => string.Equals(x.Name, p.Str("name"), StringComparison.OrdinalIgnoreCase));
                    if (s == null) return;
                    string text = "« " + ext.Manifest.Name + " » " + Short(p.Str("text"), 1000);
                    if (p.Bool("warn")) s.WarnPublic(text); else s.Info(text);
                    return;
                }
                case "refresh": manager.RequestRefresh(p.Str("server")); return;
                case "contributions":
                {
                    var c = p.As<Contributions>();
                    if (c == null || !IsRunning) return;
                    contributions = c;
                    manager.SetContributions(this, c);
                    return;
                }
                case "act.toast": WithAction(p, ui => ui.Toast?.Invoke(Short(p.Str("text"), 500), p.Bool("error"))); return;
                case "act.log": WithAction(p, ui => ui.Log?.Invoke(Short(p.Str("text"), 2000))); return;
                case "act.copy": WithAction(p, ui => ui.Copy?.Invoke(p.Str("text"))); return;
                case "act.url":
                {
                    string url = p.Str("url");
                    // Seulement des liens web : pas de fichier ni de programme à ouvrir
                    if (url != null && (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                        WithAction(p, ui => ui.OpenUrl?.Invoke(url));
                    return;
                }
                case "cmd.out":
                {
                    ICommandContext ctx;
                    if (!commandCalls.TryGetValue(p.Str("call") ?? "", out ctx)) return;
                    string text = p.Str("text") ?? "";
                    switch (p.Str("t"))
                    {
                        case "ok": ctx.Ok(text); break;
                        case "warn": ctx.Warn(text); break;
                        case "err": ctx.Fail(text); break;
                        default: ctx.Info(text); break;
                    }
                    return;
                }
            }
        }

        private void WithAction(JsonElement p, Action<ActionCallbacks> a)
        {
            ActionCallbacks ui;
            if (actions.TryGetValue(p.Str("call") ?? "", out ui)) a(ui);
        }

        private static string Short(string s, int max) { return s == null ? null : s.Length <= max ? s : s.Substring(0, max) + "…"; }

        internal static ServerSnapshot Snapshot(ServerInstance s, bool full = true)
        {
            return new ServerSnapshot
            {
                Name = s.Name,
                Folder = s.WorkDir,
                GameId = s.Profile?.Id,
                GameName = s.Profile?.Name,
                McJava = IsMinecraftJava(s),
                Running = full && s.IsProcessAlive,
                Port = full ? s.GetPort() : null,
            };
        }

        internal static bool IsMinecraftJava(ServerInstance s)
        {
            return s.Profile != null && s.Profile.UsesJava && string.Equals(s.Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase);
        }

        private static string Clean(Exception ex)
        {
            while (ex is AggregateException && ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }
    }
}
