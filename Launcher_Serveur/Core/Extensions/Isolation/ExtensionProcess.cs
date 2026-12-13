using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Net;
using Launcher_Serveur.Core.Platform;
using Launcher_Serveur.Core.Updates;
using Launcher_Serveur.Sdk;
using View = Launcher_Serveur.Sdk.View;

namespace Launcher_Serveur.Core.Extensions.Isolation
{
    /// <summary>
    /// Processus d'une extension isolée (« Launcher_Serveur --extension-host &lt;dossier&gt; »).
    /// Charge le code de l'extension et lui donne un hôte qui passe par le launcher pour tout ce qui touche aux serveurs.
    /// Parle au launcher par l'entrée et la sortie standard ; s'arrête quand le launcher ferme le canal.
    /// </summary>
    public static class ExtensionProcess
    {
        public const string Argument = "--extension-host";

        public static int Run(string folder)
        {
            // La sortie standard sert au canal : tout ce que l'extension écrit avec Console va dans le journal (sortie d'erreur)
            var stdout = Console.OpenStandardOutput();
            var stdin = Console.OpenStandardInput();
            Console.SetOut(Console.Error);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Console.Error.WriteLine("Erreur non gérée : " + e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (s, e) => { Console.Error.WriteLine("Erreur non gérée : " + e.Exception.GetBaseException().Message); e.SetObserved(); };

            var channel = new RpcChannel(stdin, stdout);
            var host = new ChildHost(channel, folder);
            var done = new ManualResetEventSlim();
            channel.OnRequest = host.HandleAsync;
            channel.OnNotify = host.HandleNotify;
            channel.Closed += done.Set;
            channel.Start();
            done.Wait();
            return 0;
        }
    }

    /// <summary>L'hôte vu par une extension isolée.</summary>
    internal sealed class ChildHost : IExtensionHost, IUiRegistry, ICommandRegistry
    {
        private readonly RpcChannel rpc;
        private readonly string folder;
        private readonly Dictionary<string, (ViewDecl Decl, Func<ViewContext, Task<View>> Render)> views = new Dictionary<string, (ViewDecl, Func<ViewContext, Task<View>>)>();
        private readonly Dictionary<string, Func<ICommandContext, Task<int>>> commands = new Dictionary<string, Func<ICommandContext, Task<int>>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<CommandDecl> commandDecls = new List<CommandDecl>();
        private readonly LinkedList<(string Id, View View)> renders = new LinkedList<(string, View)>();
        private readonly Dictionary<string, Action<string>> logs = new Dictionary<string, Action<string>>();
        private long counter;
        private bool started;

        public ChildHost(RpcChannel rpc, string folder)
        {
            this.rpc = rpc;
            this.folder = folder;
        }

        internal RpcChannel Rpc { get { return rpc; } }

        // ───────── IExtensionHost ─────────

        public string ExtensionId { get; private set; }
        public string DataFolder { get; private set; }
        public string LauncherVersion { get { return UpdateService.CurrentVersion; } }
        public bool IsHeadless { get; private set; }
        public string Platform { get { return Os.Windows ? "windows" : "linux"; } }
        public HttpClient Http { get { return Network.Client; } }
        public IUiRegistry Ui { get { return this; } }
        public ICommandRegistry Commands { get { return this; } }

        public IReadOnlyList<IServerContext> Servers
        {
            get { return rpc.Call<List<ServerSnapshot>>("servers", null).Select(s => (IServerContext)new RemoteServer(this, s)).ToList(); }
        }

        public IServerContext GetServer(string name)
        {
            var s = rpc.Call<ServerSnapshot>("server", new { name });
            return s == null ? null : new RemoteServer(this, s);
        }

        private Func<IServerContext, Task> beforeStart;
        private Action<IServerContext, ConsoleLineInfo> line;
        private Action<IServerContext, StopInfo> stopped;

        public event Func<IServerContext, Task> BeforeStart { add { beforeStart += value; Changed(); } remove { beforeStart -= value; Changed(); } }
        public event Action<IServerContext, ConsoleLineInfo> Line { add { line += value; Changed(); } remove { line -= value; Changed(); } }
        public event Action<IServerContext, StopInfo> Stopped { add { stopped += value; Changed(); } remove { stopped -= value; Changed(); } }

        public void Alert(IServerContext server, string key, string level, string title, string message)
        {
            rpc.Notify("alert", new { server = server?.Name, key, level, title, message });
        }

        public bool IsPortInUse(int port) { return PortChecker.IsInUse(port); }

        public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetAddressesAsync()
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var a in ConnectionMethods.GetLocalAddresses()) list.Add(new KeyValuePair<string, string>(a.Method, a.Address));
            string pub = await Network.GetPublicIpAsync();
            if (pub != null && !list.Any(x => x.Value == pub)) list.Add(new KeyValuePair<string, string>("Internet", pub));
            return list;
        }

        public void Log(string message) { rpc.Notify("log", new { text = message }); }

        // ───────── Interface et commandes ─────────

        public void Add(UiSlot slot, Type component, string title = null, Func<IServerContext, bool> when = null)
        {
            throw new NotSupportedException("Une extension isolée (API 2) ne peut pas ajouter de composant Razor : utilise Ui.AddView.");
        }

        public void AddView(UiSlot slot, string title, Func<ViewContext, Task<View>> render, ViewFilter filter = null)
        {
            if (render == null) throw new ArgumentNullException(nameof(render));
            var decl = new ViewDecl { Key = "v" + (views.Count + 1), Slot = slot, Title = title, Filter = filter ?? ViewFilter.All };
            lock (views) views[decl.Key] = (decl, render);
            Changed();
        }

        public void Refresh(string serverName = null) { rpc.Notify("refresh", new { server = serverName }); }

        public void Add(string name, string usage, string description, Func<ICommandContext, Task<int>> run)
        {
            if (string.IsNullOrWhiteSpace(name) || run == null) throw new ArgumentException("Commande invalide.");
            name = name.Trim().ToLowerInvariant();
            lock (commands)
            {
                commands[name] = run;
                commandDecls.RemoveAll(c => c.Name == name);
                commandDecls.Add(new CommandDecl { Name = name, Usage = usage, Description = description });
            }
            Changed();
        }

        private Contributions Describe()
        {
            var c = new Contributions { Line = line != null, BeforeStart = beforeStart != null, Stopped = stopped != null };
            lock (views) c.Views = views.Values.Select(v => v.Decl).ToList();
            lock (commands) c.Commands = commandDecls.ToList();
            return c;
        }

        /// <summary>Ce que l'extension ajoute a changé après le démarrage : on prévient le launcher.</summary>
        private void Changed()
        {
            if (started) rpc.Notify("contributions", Describe());
        }

        // ───────── Messages du launcher ─────────

        public async Task<object> HandleAsync(string method, JsonElement p)
        {
            switch (method)
            {
                case "init": return Init(p.As<InitParams>());
                case "render": return await RenderAsync(p);
                case "action": return await ActionAsync(p);
                case "beforeStart": return await BeforeStartAsync(p);
                case "command": return await CommandAsync(p);
                case "ping": return true;
            }
            throw new RpcException("Message inconnu : " + method);
        }

        public void HandleNotify(string method, JsonElement p)
        {
            switch (method)
            {
                case "line":
                {
                    var h = line;
                    if (h == null) return;
                    var server = new RemoteServer(this, p.Get("server").As<ServerSnapshot>());
                    var info = new ConsoleLineInfo { Text = p.Str("text"), Kind = p.Str("kind") };
                    foreach (Action<IServerContext, ConsoleLineInfo> d in h.GetInvocationList())
                    {
                        try { d(server, info); } catch (Exception ex) { Console.Error.WriteLine("Erreur sur une ligne de console : " + ex.Message); }
                    }
                    return;
                }
                case "stopped":
                {
                    var h = stopped;
                    if (h == null) return;
                    var server = new RemoteServer(this, p.Get("server").As<ServerSnapshot>());
                    var info = new StopInfo { ExitCode = p.Int("code"), Crashed = p.Bool("crashed") };
                    foreach (Action<IServerContext, StopInfo> d in h.GetInvocationList())
                    {
                        try { d(server, info); } catch (Exception ex) { Console.Error.WriteLine("Erreur à l'arrêt du serveur : " + ex.Message); }
                    }
                    return;
                }
                case "log":
                {
                    Action<string> log;
                    lock (logs) logs.TryGetValue(p.Str("call") ?? "", out log);
                    try { log?.Invoke(p.Str("text")); } catch { }
                    return;
                }
            }
        }

        private Contributions Init(InitParams p)
        {
            if (started) throw new RpcException("Déjà démarrée.");
            ExtensionId = p.Id;
            DataFolder = p.DataFolder;
            IsHeadless = p.Headless;
            Directory.CreateDirectory(DataFolder);

            var manifest = JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(Path.Combine(folder, "extension.json")), ExtensionManifest.JsonOptions);
            string entry = Path.Combine(folder, manifest.Entry);
            if (!File.Exists(entry)) throw new RpcException("Fichier " + manifest.Entry + " introuvable dans l'extension.");
            var context = new ChildLoadContext(folder);
            var assembly = context.LoadFromAssemblyPath(entry);
            List<Type> types;
            try { types = assembly.GetTypes().Where(t => typeof(IExtension).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null).ToList(); }
            catch (ReflectionTypeLoadException ex) { throw new RpcException((ex.LoaderExceptions.FirstOrDefault() ?? ex).Message); }
            if (types.Count == 0) throw new RpcException("Aucune classe IExtension dans " + manifest.Entry + ".");
            try
            {
                foreach (var t in types) ((IExtension)Activator.CreateInstance(t)).Start(this);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw new RpcException(ex.InnerException.Message); }
            started = true;
            return Describe();
        }

        private async Task<RenderResult> RenderAsync(JsonElement p)
        {
            (ViewDecl Decl, Func<ViewContext, Task<View>> Render) v;
            lock (views) if (!views.TryGetValue(p.Str("view") ?? "", out v)) throw new RpcException("Vue inconnue.");
            var snapshot = p.Get("server").As<ServerSnapshot>();
            var ctx = new ViewContext(v.Decl.Slot, snapshot == null ? null : new RemoteServer(this, snapshot), p.Bool("desktop"), Values(p));
            var view = await v.Render(ctx) ?? new View();
            string id = "r" + Interlocked.Increment(ref counter);
            lock (renders)
            {
                renders.AddFirst((id, view));
                while (renders.Count > 64) renders.RemoveLast();
            }
            return new RenderResult { Id = id, Nodes = view.Nodes };
        }

        private async Task<object> ActionAsync(JsonElement p)
        {
            string renderId = p.Str("render"), actionId = p.Str("action"), call = p.Str("call");
            View view = null;
            lock (renders)
            {
                foreach (var r in renders) if (r.Id == renderId) { view = r.View; break; }
            }
            Func<ActionContext, Task> action;
            if (view == null || actionId == null || !view.Actions.TryGetValue(actionId, out action))
                throw new RpcException("Cette page a changé entre-temps : réessaie.");

            var snapshot = p.Get("server").As<ServerSnapshot>();
            var ui = new ActionCallbacks
            {
                Toast = (text, error) => rpc.Notify("act.toast", new { call, text, error }),
                Log = text => rpc.Notify("act.log", new { call, text }),
                Copy = text => rpc.Notify("act.copy", new { call, text }),
                OpenUrl = url => rpc.Notify("act.url", new { call, url }),
                Confirm = (title, message, ok) => rpc.CallAsync<bool>("act.confirm", new { call, title, message, ok }),
                Alert = (title, message) => rpc.CallAsync("act.alert", new { call, title, message }),
            };
            var ctx = new ActionContext(snapshot == null ? null : new RemoteServer(this, snapshot), Values(p), ui);
            await action(ctx);
            return new { refresh = ctx.Refresh };
        }

        private async Task<object> BeforeStartAsync(JsonElement p)
        {
            var server = new RemoteServer(this, p.Get("server").As<ServerSnapshot>());
            var env = p.Get("env").As<Dictionary<string, string>>() ?? new Dictionary<string, string>();
            server.Environment = env;
            var h = beforeStart;
            if (h != null) foreach (Func<IServerContext, Task> d in h.GetInvocationList()) await d(server);
            return new { env };
        }

        private async Task<object> CommandAsync(JsonElement p)
        {
            Func<ICommandContext, Task<int>> run;
            lock (commands) if (!commands.TryGetValue(p.Str("name") ?? "", out run)) throw new RpcException("Commande inconnue.");
            var ctx = new RemoteCommandContext(this, p.Str("call"), p.Get("args").As<List<string>>() ?? new List<string>());
            return await run(ctx);
        }

        private static IReadOnlyDictionary<string, string> Values(JsonElement p)
        {
            return p.Get("values").As<Dictionary<string, string>>() ?? new Dictionary<string, string>();
        }

        /// <summary>Appel au launcher dont le journal est renvoyé en direct vers <paramref name="log"/>.</summary>
        internal async Task<T> CallWithLogAsync<T>(string method, Dictionary<string, object> args, Action<string> log)
        {
            string call = "l" + Interlocked.Increment(ref counter);
            args["call"] = call;
            if (log != null) lock (logs) logs[call] = log;
            try { return await rpc.CallAsync<T>(method, args, null, drain: true); }
            finally { lock (logs) logs.Remove(call); }
        }

        /// <summary>Le code de l'extension, avec le SDK partagé avec le launcher.</summary>
        private sealed class ChildLoadContext : AssemblyLoadContext
        {
            private readonly string folder;

            public ChildLoadContext(string folder) : base("extension", false) { this.folder = folder; }

            protected override Assembly Load(AssemblyName name)
            {
                if (Default.Assemblies.Any(a => a.GetName().Name == name.Name)) return null;
                string path = Path.Combine(folder, name.Name + ".dll");
                return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
            }
        }
    }

    /// <summary>Un serveur vu par une extension isolée : tout passe par le launcher.</summary>
    internal sealed class RemoteServer : IServerContext
    {
        private static readonly JsonSerializerOptions DataJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        private readonly ChildHost host;
        private readonly ServerSnapshot s;

        public RemoteServer(ChildHost host, ServerSnapshot s)
        {
            this.host = host;
            this.s = s ?? new ServerSnapshot();
            Addons = new RemoteAddons(host, this.s.Name);
        }

        private RpcChannel Rpc { get { return host.Rpc; } }

        public string Name { get { return s.Name; } }
        public string Folder { get { return s.Folder; } }
        public string GameId { get { return s.GameId; } }
        public string GameName { get { return s.GameName; } }
        public bool IsMinecraftJava { get { return s.McJava; } }
        public bool IsRunning { get { return Rpc.Call<ServerSnapshot>("server", new { name = s.Name })?.Running ?? false; } }
        public int? Port { get { return Rpc.Call<ServerSnapshot>("server", new { name = s.Name })?.Port; } }
        public IAddonManager Addons { get; }

        /// <summary>Rempli seulement pendant BeforeStart : ce qui y est mis est renvoyé au launcher.</summary>
        internal Dictionary<string, string> Environment { get; set; }

        public IDictionary<string, string> LaunchEnvironment
        {
            get
            {
                if (Environment == null) throw new InvalidOperationException("LaunchEnvironment se remplit dans l'événement BeforeStart.");
                return Environment;
            }
        }

        public Task SendCommandAsync(string command) { return Rpc.CallAsync("server.send", new { name = s.Name, command }); }
        public void Info(string message) { Rpc.Notify("server.info", new { name = s.Name, text = message }); }
        public void Warn(string message) { Rpc.Notify("server.info", new { name = s.Name, text = message, warn = true }); }
        public IReadOnlyList<ConsoleLineInfo> RecentLines(int count) { return Rpc.Call<List<ConsoleLineInfo>>("server.lines", new { name = s.Name, count }) ?? new List<ConsoleLineInfo>(); }
        public Task RestartAsync() { return Rpc.CallAsync("server.restart", new { name = s.Name }); }

        public T GetData<T>() where T : class
        {
            string json = Rpc.Call<string>("data.get", new { name = s.Name });
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonSerializer.Deserialize<T>(json, DataJson); }
            catch { return null; }
        }

        public void SetData<T>(T data) where T : class
        {
            Rpc.Call<bool>("data.set", new { name = s.Name, json = data == null ? null : JsonSerializer.Serialize(data) });
        }
    }

    internal sealed class AddonInfo
    {
        public bool Supported { get; set; }
        public string Reason { get; set; }
        public string Loader { get; set; }
        public string GameVersion { get; set; }
        public string FolderName { get; set; }
        public string FolderPath { get; set; }
        public List<string> Files { get; set; }
    }

    /// <summary>Plugins et mods d'un serveur, vus par une extension isolée.</summary>
    internal sealed class RemoteAddons : IAddonManager
    {
        private readonly ChildHost host;
        private readonly string server;

        public RemoteAddons(ChildHost host, string server)
        {
            this.host = host;
            this.server = server;
        }

        private AddonInfo Info() { return host.Rpc.Call<AddonInfo>("addons.info", new { name = server }) ?? new AddonInfo(); }

        public bool Supported { get { return Info().Supported; } }
        public string Reason { get { return Info().Reason; } }
        public string Loader { get { return Info().Loader; } }
        public string GameVersion { get { return Info().GameVersion; } }
        public string FolderName { get { return Info().FolderName; } }
        public string FolderPath { get { return Info().FolderPath; } }
        public IReadOnlyList<string> Files { get { return Info().Files ?? new List<string>(); } }

        public Task InstallFromModrinthAsync(string projectSlug, Action<string> log)
        {
            return host.CallWithLogAsync<bool>("addons.install", new Dictionary<string, object> { { "name", server }, { "slug", projectSlug } }, log);
        }

        public Task<int> UpdateAsync(string fileNamePrefix, Action<string> log)
        {
            return host.CallWithLogAsync<int>("addons.update", new Dictionary<string, object> { { "name", server }, { "prefix", fileNamePrefix } }, log);
        }

        public void SetEnabled(string fileName, bool enabled)
        {
            host.Rpc.Call<bool>("addons.enable", new { name = server, file = fileName, enabled });
        }
    }

    /// <summary>Une commande du terminal exécutée dans une extension isolée.</summary>
    internal sealed class RemoteCommandContext : ICommandContext
    {
        private readonly ChildHost host;
        private readonly string call;

        public RemoteCommandContext(ChildHost host, string call, List<string> args)
        {
            this.host = host;
            this.call = call;
            Args = args;
        }

        public IReadOnlyList<string> Args { get; }
        public void Info(string text) { host.Rpc.Notify("cmd.out", new { call, t = "info", text }); }
        public void Ok(string text) { host.Rpc.Notify("cmd.out", new { call, t = "ok", text }); }
        public void Warn(string text) { host.Rpc.Notify("cmd.out", new { call, t = "warn", text }); }
        public int Fail(string text) { host.Rpc.Notify("cmd.out", new { call, t = "err", text }); return 1; }

        public IServerContext FindServer(string name)
        {
            var s = host.Rpc.Call<ServerSnapshot>("cmd.find", new { call, name });
            return s == null ? null : new RemoteServer(host, s);
        }
    }
}
