using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Linux
{
    /// <summary>Demande envoyée par la commande « lsrv » au launcher en marche.</summary>
    public class ControlRequest
    {
        public string Cmd { get; set; }
        public List<string> Args { get; set; } = new List<string>();
        public Dictionary<string, string> Opts { get; set; } = new Dictionary<string, string>();

        public string Opt(string key) { string v; return Opts != null && Opts.TryGetValue(key, out v) ? v : null; }
        public string Arg(int i) { return Args != null && i < Args.Count ? Args[i] : null; }
    }

    /// <summary>
    /// Un morceau de réponse. t = « line » (ligne de console), « ok », « warn », « err », « info »,
    /// « table », « data » (objet JSON), « end » (fin, avec un code de sortie).
    /// </summary>
    public class ControlReply
    {
        public string T { get; set; }
        public string Text { get; set; }
        public int Kind { get; set; }
        public int Code { get; set; }
        public string[] Headers { get; set; }
        public List<string[]> Rows { get; set; }
        public JsonElement? Data { get; set; }
    }

    public static class ControlPaths
    {
        /// <summary>Prise locale (fichier) utilisée par « lsrv » pour parler au launcher. Accessible seulement à son utilisateur.</summary>
        public static string Socket { get { return Path.Combine(AppSettings.AppDataFolder, "lsrv.sock"); } }

        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    /// <summary>Côté launcher : reçoit les commandes « lsrv » du terminal.</summary>
    public class ControlServer
    {
        private readonly Daemon d;
        private Socket listener;
        private CancellationTokenSource cts;

        public ControlServer(Daemon daemon) { d = daemon; }

        public void Start()
        {
            string path = ControlPaths.Socket;
            try { File.Delete(path); } catch { }
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            Os.MakePrivate(path);
            listener.Listen(16);
            cts = new CancellationTokenSource();
            Task.Run(() => AcceptLoop(cts.Token));
        }

        public void Stop()
        {
            try { cts?.Cancel(); } catch { }
            try { listener?.Close(); } catch { }
            try { File.Delete(ControlPaths.Socket); } catch { }
        }

        private async Task AcceptLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Socket client;
                try { client = await listener.AcceptAsync(token); }
                catch { if (token.IsCancellationRequested) return; continue; }
                _ = Task.Run(() => Handle(client));
            }
        }

        private async Task Handle(Socket socket)
        {
            using (socket)
            using (var stream = new NetworkStream(socket, true))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            {
                var session = new ControlSession(d, reader, writer);
                try
                {
                    string first = await reader.ReadLineAsync();
                    if (first == null) return;
                    var req = JsonSerializer.Deserialize<ControlRequest>(first, ControlPaths.Json);
                    int code = await session.RunAsync(req);
                    session.Send(new ControlReply { T = "end", Code = code });
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    try
                    {
                        session.Send(new ControlReply { T = "err", Text = Clean(ex) });
                        session.Send(new ControlReply { T = "end", Code = 1 });
                    }
                    catch { }
                }
            }
        }

        public static string Clean(Exception ex)
        {
            while (ex is AggregateException && ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }
    }

    /// <summary>Une commande en cours (une connexion).</summary>
    public class ControlSession
    {
        private readonly Daemon d;
        private readonly StreamReader reader;
        private readonly StreamWriter writer;
        private readonly object sendLock = new object();

        public ControlSession(Daemon daemon, StreamReader reader, StreamWriter writer)
        {
            d = daemon;
            this.reader = reader;
            this.writer = writer;
        }

        public void Send(ControlReply r)
        {
            string json = JsonSerializer.Serialize(r, ControlPaths.Json);
            lock (sendLock) writer.WriteLine(json);
        }

        private void Ok(string text) { Send(new ControlReply { T = "ok", Text = text }); }
        private void Warn(string text) { Send(new ControlReply { T = "warn", Text = text }); }
        private void Info(string text) { Send(new ControlReply { T = "info", Text = text }); }
        private int Fail(string text) { Send(new ControlReply { T = "err", Text = text }); return 1; }
        private void Data(object o) { Send(new ControlReply { T = "data", Data = JsonSerializer.SerializeToElement(o, ControlPaths.Json) }); }
        private void SendLine(string text, LineKind kind) { Send(new ControlReply { T = "line", Text = text, Kind = (int)kind }); }

        public async Task<int> RunAsync(ControlRequest r)
        {
            switch ((r.Cmd ?? "").ToLowerInvariant())
            {
                case "ping": Data(new { version = UpdateService.CurrentVersion, url = Addresses.MainUrl(d.Web) }); return 0;
                case "status": return Status();
                case "link": return Link();
                case "check": return await Check(r);
                case "start": return await Start(r);
                case "stop": return await Stop(r);
                case "restart": return await Restart(r);
                case "kill": return Kill(r);
                case "logs": return await Logs(r);
                case "console": return await ConsoleMode(r);
                case "send": return await SendCommand(r);
                case "backup": return await Backup(r);
                case "upgrade": return await Upgrade(r);
                case "limit": return Limit(r);
                case "zone": return await Zone(r);
                case "pregen": return await PregenCmd(r);
                case "disk": return Disk(r);
                case "invite": return await Invite(r);
                case "2fa": return await TwoFactorCmd(r);
                case "root": return Root(r);
                case "port": return Port(r);
                case "down": Ok("Arrêt de lsrv demandé."); d.RequestExit(); return 0;
                case "cert": return await Cert(r);
                case "ext": return await Ext(r);
                case "extcommands": return ExtCommands();
            }
            // Commande ajoutée par une extension ?
            var extCmd = d.Extensions.Commands.FirstOrDefault(c => string.Equals(c.Name, r.Cmd, StringComparison.OrdinalIgnoreCase));
            if (extCmd != null)
            {
                try { return await extCmd.Run(new CommandContext(this, d, extCmd.ExtensionId, r.Args)); }
                catch (Exception ex) { return Fail("Extension « " + d.Extensions.NameOf(extCmd.ExtensionId) + " » : " + ControlServer.Clean(ex)); }
            }
            return Fail("Commande inconnue : « " + r.Cmd + " ». Tape « lsrv help » pour voir les commandes.");
        }

        // ───────── Trouver un serveur ─────────

        public ServerInstance FindServer(string name, out string error) { return Find(name, out error); }

        /// <summary>Nom exact, sinon début du nom ou partie du nom, sans tenir compte des majuscules.</summary>
        private ServerInstance Find(string name, out string error)
        {
            error = null;
            var all = d.Manager.Servers;
            if (string.IsNullOrWhiteSpace(name))
            {
                if (all.Count == 1) return all[0];
                error = all.Count == 0 ? "Aucun serveur pour l'instant. Crée-en un depuis l'interface web (« lsrv link »)."
                                       : "Précise le serveur : " + string.Join(", ", all.Select(s => Quote(s.Name))) + ".";
                return null;
            }
            var exact = all.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var matches = all.Where(s => s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) matches = all.Where(s => s.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1) error = "« " + name + " » peut désigner " + string.Join(", ", matches.Select(s => Quote(s.Name))) + ".";
            else error = "Aucun serveur « " + name + " »." + (all.Count > 0 ? " Serveurs : " + string.Join(", ", all.Select(s => Quote(s.Name))) + "." : "");
            return null;
        }

        private static string Quote(string name) { return name.Contains(' ') ? "\"" + name + "\"" : name; }

        private ServerInstance Need(ControlRequest r)
        {
            string error;
            var s = Find(r.Arg(0), out error);
            if (s == null) Fail(error);
            return s;
        }

        private ServerVm Vm(ServerInstance s) { return d.Local.Servers.FirstOrDefault(v => v.Name == s.Name); }

        // ───────── État ─────────

        private int Status()
        {
            var rows = new List<string[]>();
            foreach (var v in d.Local.Servers.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            {
                rows.Add(new[]
                {
                    v.Name,
                    v.Game ?? "",
                    v.StateText ?? v.State ?? "",
                    v.Alive && v.TracksPlayers ? v.PlayerCount.ToString() : "—",
                    v.Alive ? Math.Round(v.Cpu) + " %" : "—",
                    v.Alive ? Out.Size(v.Ram) : "—",
                    v.Alive && v.Tps.HasValue ? v.Tps.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "—",
                    v.Alive ? Out.Duration(v.UptimeSeconds) : "—",
                    v.Port.HasValue ? v.Port.Value.ToString() : "—",
                });
            }
            Data(new
            {
                version = UpdateService.CurrentVersion,
                url = Addresses.MainUrl(d.Web),
                root = d.App.RootFolder,
                tunnel = d.Local.Servers.Any(v => !string.IsNullOrEmpty(v.TunnelAddress)),
                discord = d.App.DiscordBotEnabled,
                remote = d.App.RemoteEnabled,
            });
            Send(new ControlReply
            {
                T = "table",
                Headers = new[] { "SERVEUR", "JEU", "ÉTAT", "JOUEURS", "CPU", "RAM", "TPS", "DEPUIS", "PORT" },
                Rows = rows,
            });
            return 0;
        }

        private int Link()
        {
            string host = Addresses.MainHost(d.Web);
            bool replaced = d.Store.Snapshot().Any(u => u.RoleValue == RemoteRole.Owner && u.Name == "Moi (interface web)");
            string link = d.Web.CreateOwnerLink(host);
            string token = link.Substring(link.IndexOf("#c=", StringComparison.Ordinal) + 3);
            var others = ConnectionMethods.GetLocalAddresses().Where(a => a.Address != host)
                .Select(a => new { method = a.Method, link = d.Web.LinkFor(a.Address, Uri.UnescapeDataString(token)) }).ToList();
            Data(new { link, others, replaced, trusted = d.Web.PublicDomain != null });
            return 0;
        }

        // ───────── Démarrer / arrêter ─────────

        private async Task<int> Check(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            var c = await d.Local.CheckStartAsync(s.Name);
            Data(new { name = s.Name, alive = s.IsProcessAlive, needsEula = c.NeedsEula, missingJava = c.MissingJava, javaReason = c.JavaReason, warnings = c.Warnings });
            return 0;
        }

        /// <summary>Transmet les messages du launcher (et éventuellement toute la console) pendant une action.</summary>
        private IDisposable Forward(ServerInstance s, bool everything)
        {
            Action<ConsoleLine> handler = line =>
            {
                if (everything || line.Kind == LineKind.Info || line.Kind == LineKind.Warning || line.Kind == LineKind.Error)
                {
                    try { SendLine(line.Text, line.Kind); } catch { }
                }
            };
            s.LineReceived += handler;
            return new Unsubscribe(() => s.LineReceived -= handler);
        }

        private sealed class Unsubscribe : IDisposable
        {
            private Action a;
            public Unsubscribe(Action a) { this.a = a; }
            public void Dispose() { var x = a; a = null; x?.Invoke(); }
        }

        private async Task<int> Start(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            if (s.IsProcessAlive) { Info("« " + s.Name + " » tourne déjà."); return 0; }
            using (Forward(s, false))
            {
                await d.Local.StartAsync(s.Name, r.Opt("eula") == "1", r.Opt("java") == "1");
                // Laisse le temps de voir un plantage immédiat
                for (int i = 0; i < 12 && s.IsProcessAlive; i++) await Task.Delay(250);
            }
            if (!s.IsProcessAlive) return Fail("« " + s.Name + " » s'est arrêté juste après le démarrage. Regarde la console : lsrv logs " + Quote(s.Name));
            Ok("« " + s.Name + " » démarre." + PortText(s));
            return 0;
        }

        private string PortText(ServerInstance s)
        {
            var v = Vm(s);
            if (v == null) return "";
            if (!string.IsNullOrEmpty(v.TunnelAddress)) return " Adresse pour les joueurs : " + v.TunnelAddress;
            return v.Port.HasValue ? " Port " + v.Port.Value + "." : "";
        }

        private async Task<bool> WaitStopped(ServerInstance s, int seconds)
        {
            var limit = DateTime.UtcNow.AddSeconds(seconds);
            while (s.IsProcessAlive && DateTime.UtcNow < limit) await Task.Delay(250);
            return !s.IsProcessAlive;
        }

        private async Task<int> Stop(ControlRequest r)
        {
            if (r.Opt("all") == "1")
            {
                var running = d.Manager.Servers.Where(x => x.IsProcessAlive).ToList();
                if (running.Count == 0) { Info("Aucun serveur ne tourne."); return 0; }
                foreach (var x in running) await d.Local.StopAsync(x.Name);
                foreach (var x in running)
                {
                    if (await WaitStopped(x, 90)) Ok("« " + x.Name + " » est arrêté.");
                    else Warn("« " + x.Name + " » ne s'arrête pas. Pour le forcer : lsrv kill " + Quote(x.Name));
                }
                return 0;
            }
            var s = Need(r);
            if (s == null) return 1;
            if (!s.IsProcessAlive) { Info("« " + s.Name + " » est déjà arrêté."); return 0; }
            using (Forward(s, false))
            {
                await d.Local.StopAsync(s.Name);
                if (!await WaitStopped(s, 90))
                {
                    Warn("« " + s.Name + " » ne s'arrête pas. Pour le forcer : lsrv kill " + Quote(s.Name));
                    return 1;
                }
            }
            Ok("« " + s.Name + " » est arrêté.");
            return 0;
        }

        private async Task<int> Restart(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            if (!s.IsProcessAlive) return await Start(r);
            using (Forward(s, false)) await d.Local.RestartAsync(s.Name);
            Ok("« " + s.Name + " » redémarre.");
            return 0;
        }

        private int Kill(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            if (!s.IsProcessAlive) { Info("« " + s.Name + " » est déjà arrêté."); return 0; }
            s.Kill();
            Warn("« " + s.Name + " » a été arrêté de force (sans sauvegarde du monde).");
            return 0;
        }

        // ───────── Console ─────────

        private void SendHistory(ServerInstance s, int count)
        {
            foreach (string raw in s.GetLogSnapshot(count))
            {
                string text;
                var kind = ServerInstance.DecodeKind(raw, out text);
                SendLine(text, kind);
            }
        }

        private async Task<int> Logs(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            int n;
            if (!int.TryParse(r.Opt("n"), out n) || n <= 0) n = 50;
            if (r.Opt("follow") != "1")
            {
                SendHistory(s, n);
                return 0;
            }
            using (Forward(s, true))
            {
                SendHistory(s, n);
                // Jusqu'à ce que la commande soit quittée (Ctrl+C ferme la connexion)
                while (await reader.ReadLineAsync() != null) { }
            }
            return 0;
        }

        private async Task<int> ConsoleMode(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            Data(new { name = s.Name, alive = s.IsProcessAlive });
            using (Forward(s, true))
            {
                SendHistory(s, 30);
                string input;
                while ((input = await reader.ReadLineAsync()) != null)
                {
                    input = input.Trim();
                    if (input.Length == 0) continue;
                    if (!s.IsProcessAlive) { Warn("Le serveur est arrêté : la commande n'est pas envoyée."); continue; }
                    try { await d.Local.CommandAsync(s.Name, input); }
                    catch (Exception ex) { Fail(ControlServer.Clean(ex)); }
                }
            }
            return 0;
        }

        private async Task<int> SendCommand(ControlRequest r)
        {
            // « lsrv send say Bonjour » : avec un seul serveur, son nom peut être omis
            string error;
            var s = Find(r.Arg(0), out error);
            int skip = 1;
            if (s == null && d.Manager.Servers.Count == 1) { s = d.Manager.Servers[0]; skip = 0; }
            if (s == null) return Fail(error);
            string text = string.Join(" ", r.Args.Skip(skip)).Trim();
            if (text.Length == 0) return Fail("Indique la commande à envoyer, par exemple : lsrv send " + Quote(s.Name) + " say Bonjour");
            if (!s.IsProcessAlive) return Fail("« " + s.Name + " » est arrêté.");
            using (Forward(s, true))
            {
                await d.Local.CommandAsync(s.Name, text);
                // Montre la réponse du serveur
                await Task.Delay(1200);
            }
            return 0;
        }

        // ───────── Extensions ─────────

        private int ExtCommands()
        {
            Data(new { commands = d.Extensions.Commands.Select(c => new { name = c.Name, usage = c.Usage, description = c.Description, extension = d.Extensions.NameOf(c.ExtensionId) }).ToList() });
            return 0;
        }

        private string RestartHint
        {
            get { return "Relance lsrv pour l'appliquer : sudo systemctl restart lsrv (ou lsrv down, puis lsrv up)."; }
        }

        private async Task<int> Ext(ControlRequest r)
        {
            var m = d.Extensions;
            string action = (r.Arg(0) ?? "").ToLowerInvariant();
            string target = r.Arg(1);
            switch (action)
            {
                case "":
                case "list":
                {
                    var catalog = await d.Catalog.GetAsync();
                    var rows = m.Installed.Select(e => new[]
                    {
                        e.Manifest.Id, e.Manifest.Name, e.Manifest.Version,
                        e.PendingRemoval ? "supprimée au redémarrage"
                            : e.PendingVersion != null ? "v" + e.PendingVersion + " au redémarrage"
                            : e.Error != null ? "erreur"
                            : !e.Enabled ? "désactivée"
                            : e.Isolated?.State == Launcher_Serveur.Core.Extensions.Isolation.IsolatedState.Crashed ? "plantée"
                            : e.Isolated?.State == Launcher_Serveur.Core.Extensions.Isolation.IsolatedState.Restarting ? "redémarre"
                            : ExtensionCatalog.UpdateFor(catalog, e) is CatalogEntry u ? "mise à jour : v" + u.Version
                            : e.Manifest.IsTheme ? (m.CurrentTheme == e.Manifest.Id ? "thème utilisé" : "thème")
                            : "active",
                        e.Origin.Verified ? "oui" : "non",
                    }).ToList();
                    if (rows.Count == 0) Info("Aucune extension installée. Pour voir le catalogue : lsrv ext available");
                    else Send(new ControlReply { T = "table", Headers = new[] { "ID", "NOM", "VERSION", "ÉTAT", "VÉRIFIÉE" }, Rows = rows });
                    foreach (var e in m.Installed.Where(e => e.Error != null)) Warn(e.Manifest.Name + " : " + e.Error);
                    foreach (var e in m.Installed.Where(e => e.Isolated?.State == Launcher_Serveur.Core.Extensions.Isolation.IsolatedState.Crashed))
                        Warn(e.Manifest.Name + " : " + e.Isolated.LastError + " Pour la relancer : lsrv ext restart " + e.Manifest.Id);
                    if (m.RestartNeeded) Info(RestartHint);
                    return 0;
                }
                case "available":
                case "catalog":
                {
                    var catalog = await d.Catalog.GetAsync(true);
                    if (d.Catalog.LastError != null) Warn(d.Catalog.LastError);
                    var ids = new HashSet<string>(m.Installed.Select(e => e.Manifest.Id));
                    var rows = catalog.Extensions.Where(e => !ids.Contains(e.Id))
                        .Select(e => new[] { e.Id, e.Name + (e.Official ? " ✓" : ""), e.Version, e.Description ?? "" }).ToList();
                    if (rows.Count == 0) Info(catalog.Extensions.Count == 0 ? "Le catalogue est vide." : "Tu as déjà toutes les extensions du catalogue.");
                    else
                    {
                        Send(new ControlReply { T = "table", Headers = new[] { "ID", "NOM", "VERSION", "DESCRIPTION" }, Rows = rows });
                        Info("");
                        Info("Pour en installer une : lsrv ext install <id>");
                    }
                    return 0;
                }
                case "install":
                {
                    if (string.IsNullOrWhiteSpace(target)) return Fail("Exemple : lsrv ext install bedrock-bridge  (ou un lien GitHub, ou un fichier .lsx)");
                    var catalog = await d.Catalog.GetAsync();
                    string path;
                    ExtensionOrigin origin;
                    var entry = catalog.Extensions.FirstOrDefault(e => string.Equals(e.Id, target, StringComparison.OrdinalIgnoreCase));
                    if (r.Opt("confirmed") != null)
                    {
                        // 2e étape : fichier déjà téléchargé et confirmé par l'utilisateur
                        path = r.Opt("confirmed");
                        string temp = Path.GetFullPath(ExtensionCatalog.TempFolder) + Path.DirectorySeparatorChar;
                        if (!Path.GetFullPath(path).StartsWith(temp, StringComparison.Ordinal) || !File.Exists(path)) return Fail("Fichier introuvable : recommence l'installation.");
                        origin = new ExtensionOrigin { Source = target.StartsWith("http", StringComparison.Ordinal) ? "github" : "file", Url = target.StartsWith("http", StringComparison.Ordinal) ? target : null };
                    }
                    else if (entry != null)
                    {
                        Info("Téléchargement de « " + entry.Name + " » v" + entry.Version + "…");
                        path = await d.Catalog.DownloadAsync(entry);
                        origin = new ExtensionOrigin { Source = "catalog", Url = entry.Repo, Verified = true };
                    }
                    else
                    {
                        if (File.Exists(target)) path = await ExtensionCatalog.DownloadToTempAsync(target);
                        else
                        {
                            var packages = await ExtensionCatalog.FindOnGitHubAsync(target);
                            if (packages.Count > 1 && r.Arg(2) == null)
                            {
                                Info("Ce dépôt contient plusieurs extensions :");
                                foreach (var p in packages) Info("  " + p.FileName);
                                return Fail("Précise laquelle : lsrv ext install " + target + " <fichier.lsx>");
                            }
                            var pkg = packages.Count == 1 ? packages[0] : packages.FirstOrDefault(p => p.FileName.Equals(r.Arg(2), StringComparison.OrdinalIgnoreCase));
                            if (pkg == null) return Fail("Fichier « " + r.Arg(2) + " » introuvable dans ce dépôt.");
                            Info("Téléchargement de " + pkg.FileName + (pkg.Tag != null ? " (" + pkg.Tag + ")" : "") + "…");
                            path = await ExtensionCatalog.DownloadToTempAsync(pkg.Url);
                        }
                        var manifest = ExtensionManager.ReadPackage(path);
                        string sha = ExtensionManager.Sha256(path);
                        var known = catalog.Extensions.FirstOrDefault(e => e.Id == manifest.Id && string.Equals(e.Sha256, sha, StringComparison.OrdinalIgnoreCase));
                        origin = new ExtensionOrigin { Source = known != null ? "catalog" : (File.Exists(target) ? "file" : "github"), Url = File.Exists(target) ? null : target, Verified = known != null };
                        if (known == null && r.Opt("yes") != "1")
                        {
                            // Le terminal demande confirmation, puis rappelle avec « confirmed »
                            Data(new
                            {
                                confirm = path, name = manifest.Name, version = manifest.Version, author = manifest.Author,
                                description = manifest.Description, theme = manifest.IsTheme,
                                isolated = manifest.IsIsolated, rights = ExtensionManager.DescribePermissions(manifest.Permissions),
                            });
                            return 0;
                        }
                    }
                    var mf = ExtensionManager.ReadPackage(path);
                    bool restart = m.Install(path, origin);
                    try { File.Delete(path); } catch { }
                    var ext = m.Find(mf.Id);
                    if (ext?.Error != null) return Fail("« " + mf.Name + " » : " + ext.Error);
                    Ok("« " + mf.Name + " » v" + mf.Version + (restart ? " installée." : " installée et active."));
                    if (restart) Info(RestartHint);
                    else if (mf.IsTheme) Info("Pour l'utiliser : interface web → Extensions → « Utiliser ».");
                    var cmds = restart ? new List<ExtensionCommand>() : m.Commands.Where(c => c.ExtensionId == mf.Id).ToList();
                    foreach (var c in cmds) Info("Nouvelle commande : lsrv " + (c.Usage ?? c.Name) + (string.IsNullOrEmpty(c.Description) ? "" : "  — " + c.Description));
                    return 0;
                }
                case "update":
                {
                    var catalog = await d.Catalog.GetAsync(true);
                    var todo = m.Installed.Where(e => target == null || e.Manifest.Id == target)
                        .Select(e => new { Ext = e, Entry = ExtensionCatalog.UpdateFor(catalog, e) }).Where(x => x.Entry != null).ToList();
                    if (todo.Count == 0) { Info(target == null ? "Tout est à jour." : "« " + target + " » est à jour (ou pas dans le catalogue)."); return 0; }
                    bool restart = false;
                    foreach (var x in todo)
                    {
                        Info("Mise à jour de « " + x.Entry.Name + " » → v" + x.Entry.Version + "…");
                        string path = await d.Catalog.DownloadAsync(x.Entry);
                        restart |= m.Install(path, new ExtensionOrigin { Source = "catalog", Url = x.Entry.Repo, Verified = true });
                        try { File.Delete(path); } catch { }
                    }
                    Ok(todo.Count + " extension" + (todo.Count > 1 ? "s" : "") + " mise" + (todo.Count > 1 ? "s" : "") + " à jour.");
                    if (restart) Info(RestartHint);
                    return 0;
                }
                case "restart":
                {
                    var ext = target == null ? null : m.Find(target);
                    if (ext == null) return Fail("Extension « " + target + " » introuvable. Liste : lsrv ext");
                    if (ext.Isolated == null) return Fail("« " + ext.Manifest.Name + " » ne tourne pas à part : relance lsrv pour la relancer.");
                    Info("Relance de « " + ext.Manifest.Name + " »…");
                    if (!await ext.Isolated.RestartAsync()) return Fail(ext.Isolated.LastError ?? "Elle n'a pas pu redémarrer.");
                    Ok("« " + ext.Manifest.Name + " » relancée.");
                    return 0;
                }
                case "remove":
                case "enable":
                case "disable":
                {
                    var ext = target == null ? null : m.Find(target);
                    if (ext == null) return Fail("Extension « " + target + " » introuvable. Liste : lsrv ext");
                    bool restart;
                    if (action == "remove") { restart = m.Uninstall(ext.Manifest.Id); Ok("« " + ext.Manifest.Name + " » " + (restart ? "sera supprimée." : "supprimée.")); }
                    else { restart = m.SetEnabled(ext.Manifest.Id, action == "enable"); Ok("« " + ext.Manifest.Name + " » " + (action == "enable" ? "activée." : "désactivée.")); }
                    if (ext.Error != null) Warn(ext.Error);
                    if (restart) Info(RestartHint);
                    return 0;
                }
            }
            return Fail("Utilisation : lsrv ext [available | install <id|lien|fichier> | update [id] | remove <id> | enable <id> | disable <id> | restart <id>]");
        }

        // ───────── Vrai certificat (Let's Encrypt) ─────────

        private async Task<int> Cert(ControlRequest r)
        {
            var c = d.Certificates;
            string action = (r.Arg(0) ?? "").ToLowerInvariant();
            string error;
            switch (action)
            {
                case "":
                    if (string.IsNullOrEmpty(d.App.WebCertMode))
                    {
                        Info("Certificat : celui de lsrv (le navigateur affiche un avertissement).");
                        Info("");
                        Info("Pour un vrai certificat, reconnu partout :");
                        Info("  Adresse DuckDNS gratuite (recommandé, aucun port en plus à ouvrir) :");
                        Info("    1. Crée un compte sur https://www.duckdns.org et choisis un nom (ex : monserveur)");
                        Info("    2. lsrv cert duckdns monserveur <jeton affiché sur duckdns.org>");
                        Info("  Ton propre domaine (le port 80 doit arriver sur cette machine) :");
                        Info("    lsrv cert domain serveur.mondomaine.fr");
                        return 0;
                    }
                    Info("Adresse   : " + d.App.WebCertDomain + (d.App.WebCertMode == WebCertificateService.ModeDuckDns ? " (DuckDNS)" : ""));
                    if (c.Current != null) Info("Certificat: Let's Encrypt, valable jusqu'au " + c.Current.NotAfter.ToString("dd/MM/yyyy") + " (renouvelé tout seul)");
                    else Info("Certificat: pas encore obtenu" + (c.Busy ? " (demande en cours)" : " — lsrv cert renew"));
                    if (c.LastError != null) Warn("Dernière erreur : " + c.LastError);
                    if (c.LastIpError != null) Warn("DuckDNS : " + c.LastIpError);
                    Info("Lien      : " + d.Web.Url(d.App.WebCertDomain));
                    Send(new ControlReply { T = "info", Text = "" });
                    Send(new ControlReply { T = "info", Text = "Pense à rediriger le port " + d.App.WebPort + " (TCP) de ta box vers cette machine pour y accéder depuis internet." });
                    return 0;
                case "duckdns":
                    error = c.ConfigureDuckDns(r.Arg(1), r.Arg(2));
                    if (error != null) return Fail(error + " Exemple : lsrv cert duckdns monserveur 1234abcd-…");
                    return await Obtain(c);
                case "domain":
                    error = c.ConfigureDomain(r.Arg(1));
                    if (error != null) return Fail(error);
                    return await Obtain(c);
                case "renew":
                    if (string.IsNullOrEmpty(d.App.WebCertMode)) return Fail("Aucun domaine réglé. Tape « lsrv cert » pour voir comment faire.");
                    return await Obtain(c);
                case "off":
                    c.Disable();
                    Ok("Vrai certificat désactivé : lsrv reprend son propre certificat.");
                    return 0;
            }
            return Fail("Utilisation : lsrv cert [duckdns <nom> <jeton> | domain <nom> | renew | off]");
        }

        private async Task<int> Obtain(WebCertificateService c)
        {
            string error = await c.ObtainAsync(line => Info(line));
            if (error != null) return Fail(error);
            Ok("C'est prêt : " + d.Web.Url(d.App.WebCertDomain));
            Info("Pense à rediriger le port " + d.App.WebPort + " (TCP) de ta box vers cette machine pour y accéder depuis internet.");
            Info("Nouveau lien personnel avec cette adresse : lsrv link");
            return 0;
        }

        // ───────── Sauvegarde, réglages ─────────

        private async Task<int> Backup(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            if (s.BackupInProgress) { Info("Une sauvegarde de « " + s.Name + " » est déjà en cours."); return 0; }
            var before = s.LastBackup;
            using (Forward(s, false)) await s.BackupAsync();
            if (s.LastBackup == before) return Fail("La sauvegarde n'a pas pu être faite (voir le message ci-dessus).");
            var last = s.ListBackups().FirstOrDefault();
            Ok("Sauvegarde de « " + s.Name + " » terminée" + (last != null ? " : " + last.FullName + " (" + Out.Size(last.Length) + ")." : "."));
            return 0;
        }

        // ───────── Mise à jour du serveur (Minecraft) ─────────

        private async Task<int> Upgrade(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            string what = (r.Arg(1) ?? "").Trim();
            if (what == "")
            {
                var vm = await d.Local.VersionAsync(s.Name);
                if (!vm.Supported) return Fail(vm.Reason);
                Info("Installé : " + ServerUpdater.Describe(vm.Type, vm.Version, vm.Build));
                if (!string.IsNullOrEmpty(vm.CheckError)) Warn(vm.CheckError);
                if (!string.IsNullOrEmpty(vm.LatestBuild)) Info((vm.LatestBuildUnstable ? "Nouvelle build de test : " : "Nouvelle build : ") + vm.LatestBuild + "   →  lsrv upgrade " + s.Name + " build");
                if (vm.NewerVersions.Count > 0) Info("Versions plus récentes : " + string.Join(", ", vm.NewerVersions.Take(10).Select(v => vm.TestVersions.Contains(v) ? v + " (test)" : v)) + "   →  lsrv upgrade " + s.Name + " <version>");
                Info(vm.AllowUnstable ? "Versions bêta et de test : proposées (lsrv upgrade " + s.Name + " beta off pour les cacher)."
                                      : "Versions bêta et de test : cachées (lsrv upgrade " + s.Name + " beta on pour les voir).");
                if (string.IsNullOrEmpty(vm.LatestBuild) && vm.NewerVersions.Count == 0 && string.IsNullOrEmpty(vm.CheckError)) Ok("Le serveur est à jour.");
                if (!string.IsNullOrEmpty(vm.LastResult)) Info("Dernière mise à jour (" + vm.LastTime + ") : " + vm.LastResult);
                if (vm.CanRollback) Info("Pour revenir à " + vm.RollbackTo + " : lsrv upgrade " + s.Name + " undo");
                foreach (var w in vm.Waiting)
                    Info(w.Available ? w.Title + " : version " + w.AvailableVersion + " disponible pour Minecraft " + w.GameVersion + " (lsrv upgrade " + s.Name + " reactiver " + w.FileName + ")"
                                     : w.Title + " : désactivé en attendant une version pour Minecraft " + w.GameVersion + ".");
                if (vm.NewerVersions.Count > 0) Info("Avant de changer de version : lsrv upgrade " + s.Name + " check <version> montre quels plugins/mods sont prêts.");
                return 0;
            }

            if (what.Equals("check", StringComparison.OrdinalIgnoreCase) || what.Equals("verifier", StringComparison.OrdinalIgnoreCase))
            {
                string version = (r.Arg(2) ?? "").Trim();
                if (version == "") return Fail("Utilise : lsrv upgrade " + s.Name + " check <version>");
                try
                {
                    var rep = await Launcher_Serveur.Core.Games.Minecraft.ModManager.CompatAsync(s, version, false);
                    if (!rep.Supported || rep.Items.Count == 0) { Ok("Aucun plugin ni mod à vérifier."); return 0; }
                    if (rep.Error != null) return Fail(rep.Error);
                    foreach (var i in rep.Items)
                    {
                        string line = i.Status == "update" ? "↑ " + i.Title + " " + i.CurrentVersion + " → " + i.NewVersion + (i.NewIsBeta ? " (bêta)" : "")
                            : i.Status == "ok" ? "✓ " + i.Title + " (déjà compatible)"
                            : i.Status == "none" ? "✗ " + i.Title + " : pas encore de version" + (i.DefaultAction == "disable" ? " (sera désactivé)" : " (gardé tel quel)")
                            : "? " + i.Title + " : à vérifier toi-même";
                        if (i.Status == "none") Warn(line); else Info(line);
                    }
                    Info("Pour passer à cette version : lsrv upgrade " + s.Name + " " + version);
                }
                catch (Exception ex) { return Fail(ControlServer.Clean(ex)); }
                return 0;
            }

            if (what.Equals("reactiver", StringComparison.OrdinalIgnoreCase) || what.Equals("resume", StringComparison.OrdinalIgnoreCase))
            {
                try { Ok(await d.Local.WaitingAddonAsync(s.Name, r.Arg(2) ?? "", "resume")); return 0; }
                catch (Exception ex) { return Fail(ControlServer.Clean(ex)); }
            }

            if (what.Equals("beta", StringComparison.OrdinalIgnoreCase))
            {
                string onoff = (r.Arg(2) ?? "").ToLowerInvariant();
                if (onoff != "on" && onoff != "off") return Fail("Utilise : lsrv upgrade " + s.Name + " beta on   (ou off)");
                s.Settings.AllowUnstable = onoff == "on";
                s.SaveSettings();
                Ok(s.Settings.AllowUnstable ? "Les versions bêta et de test sont proposées pour « " + s.Name + " »." : "Seules les versions stables sont proposées pour « " + s.Name + " ».");
                return 0;
            }
            bool undo = what.Equals("undo", StringComparison.OrdinalIgnoreCase);
            try
            {
                using (Forward(s, false))
                {
                    if (undo) ServerUpdater.Rollback(s);
                    else await ServerUpdater.StartAsync(s, what.Equals("build", StringComparison.OrdinalIgnoreCase) ? "" : what);
                    await Task.Delay(300);
                    while (ServerUpdater.IsBusy(s)) await Task.Delay(500);
                }
            }
            catch (Exception ex) { return Fail(ex.Message); }
            var c = s.Settings.LastVersionChange;
            if (c == null) return Fail("La mise à jour n'a pas abouti (voir les messages ci-dessus).");
            if (c.Failed) return Fail(c.Result.Split('\n')[0]);
            Ok(c.Result);
            return 0;
        }

        // ───────── Double authentification de l'interface web ─────────

        private async Task<int> TwoFactorCmd(ControlRequest r)
        {
            string what = (r.Arg(0) ?? "").ToLowerInvariant();
            if (what == "on" || what == "off")
            {
                d.App.WebTwoFactorRequired = what == "on";
                d.App.Save();
                d.Remote.Log(what == "on" ? "Double authentification activée pour l'interface web (terminal)." : "Double authentification désactivée pour l'interface web (terminal).");
                Ok(what == "on" ? "Double authentification demandée aux Admin et Propriétaires de l'interface web." : "Double authentification désactivée : le code d'accès seul suffit.");
                return 0;
            }
            if (what == "reset")
            {
                string name = string.Join(" ", (r.Args ?? new List<string>()).Skip(1)).Trim();
                var u = d.Store.Snapshot().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (u == null) return Fail("Personne introuvable : « " + name + " ». Tape « lsrv 2fa » pour voir la liste.");
                await d.Local.ResetTwoFactorAs("Terminal", u.Id);
                Ok("Double authentification réinitialisée pour « " + u.Name + " » : un nouveau QR code lui sera proposé à sa prochaine connexion.");
                return 0;
            }
            if (what.Length > 0) return Fail("Utilise : lsrv 2fa   |   lsrv 2fa reset <nom>   |   lsrv 2fa on|off");
            Info("Double authentification de l'interface web : " + (d.App.WebTwoFactorRequired ? "demandée aux Admin et Propriétaires" : "désactivée"));
            foreach (var u in d.Store.Snapshot().OrderByDescending(x => x.RoleValue))
            {
                string state = TwoFactor.IsSetUp(u) ? "activée (" + (u.RecoveryHashes?.Count ?? 0) + " codes de secours)"
                             : TwoFactor.Required(u, d.App) ? "à mettre en place à sa prochaine connexion web" : "non demandée";
                Info("  " + u.Name + " (" + Roles.Label(u.RoleValue) + ") : " + state);
            }
            Info("Téléphone perdu : lsrv 2fa reset <nom>");
            return 0;
        }

        // ───────── Invitation (ajouter cette machine dans un autre launcher) ─────────

        private async Task<int> Invite(ControlRequest r)
        {
            string name = (r.Arg(0) ?? "").Trim();
            if (name.Length == 0) return Fail("Donne un nom à la personne ou à l'appareil : lsrv invite <nom> [viewer|moderator|admin|owner]");
            string roleText = (r.Arg(1) ?? "admin").ToLowerInvariant();
            RemoteRole role;
            switch (roleText)
            {
                case "viewer": case "lecteur": role = RemoteRole.Viewer; break;
                case "mod": case "moderator": case "modérateur": case "moderateur": role = RemoteRole.Moderator; break;
                case "admin": role = RemoteRole.Admin; break;
                case "owner": case "propriétaire": case "proprietaire": role = RemoteRole.Owner; break;
                default: return Fail("Rôle inconnu : « " + roleText + " ». Choisis viewer, moderator, admin ou owner.");
            }
            if (!d.Remote.IsRunning)
            {
                d.App.RemoteEnabled = true;
                d.App.Save();
                if (!d.Remote.Start(d.App.RemotePort)) return Fail("L'accès à distance n'a pas pu démarrer : " + d.Remote.LastError);
                Info("Accès à distance activé (port " + d.App.RemotePort + ").");
            }
            string code;
            try { code = await d.Local.CreateUserAsync(name, role, true, new List<string>()); }
            catch (Exception ex) { return Fail(ex.Message); }
            Ok("Invitation créée pour « " + name + " » (" + Roles.Label(role) + ", tous les serveurs).");
            Info("");
            Info(code);
            Info("");
            Info("Dans le launcher Windows : Autres machines → Ajouter avec un code, puis coche « Garder connecté ».");
            Info("Ce code est comme un mot de passe : ne le donne qu'à la bonne personne. Pour le retirer : interface web → Partager mes serveurs.");
            int port = d.App.RemotePort;
            Info("Si l'autre machine n'est pas sur le même réseau, le port " + port + " (TCP) doit être joignable (box, VPN comme Tailscale ou ZeroTier…).");
            return 0;
        }

        // ───────── Limites de ressources ─────────

        private string BackupArg(ServerInstance s, string a)
        {
            var list = s.ListBackups();
            if (list.Count == 0) return null;
            int n;
            if (a == "derniere" || a == "dernière" || a == "last" || a == "latest") return list[0].Name;
            if (int.TryParse(a, out n) && n >= 1 && n <= list.Count) return list[n - 1].Name;
            var f = list.FirstOrDefault(x => x.Name.Equals(a, StringComparison.OrdinalIgnoreCase) || x.Name.Equals(a + ".zip", StringComparison.OrdinalIgnoreCase));
            return f?.Name;
        }

        private static string DimArg(List<Launcher_Serveur.Core.Games.Minecraft.DimensionVm> dims, string a)
        {
            string kind = a == "nether" ? "nether" : a == "end" ? "end" : "overworld";
            return dims.FirstOrDefault(x => x.Kind == kind)?.Id;
        }

        private async Task<int> Zone(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            var a = (r.Args ?? new List<string>()).Skip(1).ToList();
            string usage = "Utilisation : lsrv zone " + s.Name + " voir|restaurer <sauvegarde> <x1> <z1> <x2> <z2> [nether|end]   ·   lsrv zone " + s.Name + " annuler";
            try
            {
                if (a.Count == 0)
                {
                    var info = await d.Local.WorldInfoAsync(s.Name);
                    var list = s.ListBackups();
                    if (list.Count == 0) Info("Aucune sauvegarde pour l'instant (lsrv backup " + s.Name + ").");
                    for (int i = 0; i < Math.Min(10, list.Count); i++) Info((i + 1) + ". " + list[i].CreationTime.ToString("g") + "   " + list[i].Name);
                    if (info.HasUndo) Info("Dernière restauration de zone le " + info.UndoDate + " : lsrv zone " + s.Name + " annuler pour revenir avant.");
                    Info(usage);
                    Info("La sauvegarde peut être son numéro dans la liste, son nom, ou « derniere ». Coordonnées en blocs (touche F3 en jeu).");
                    return 0;
                }
                string action = a[0].ToLowerInvariant();
                if (action == "annuler" || action == "undo")
                {
                    Info("Annulation en cours…");
                    Ok(await d.Local.ZoneUndoAsync(s.Name));
                    return 0;
                }
                if (action != "voir" && action != "restaurer" && action != "preview" && action != "restore") return Fail(usage);
                if (a.Count < 6) return Fail(usage);
                string backup = BackupArg(s, a[1]);
                if (backup == null) return Fail("Sauvegarde « " + a[1] + " » introuvable. Tape « lsrv zone " + s.Name + " » pour voir la liste.");
                int x1, z1, x2, z2;
                if (!int.TryParse(a[2], out x1) || !int.TryParse(a[3], out z1) || !int.TryParse(a[4], out x2) || !int.TryParse(a[5], out z2)) return Fail("Coordonnées invalides. " + usage);
                var dims = (await d.Local.WorldInfoAsync(s.Name)).Dimensions;
                string dim = DimArg(dims, a.Count > 6 ? a[6].ToLowerInvariant() : "");
                if (dim == null) return Fail("Cette dimension n'existe pas encore dans le monde.");
                var zone = new Launcher_Serveur.Core.Games.Minecraft.ZoneVm { Dimension = dim, X1 = x1, Z1 = z1, X2 = x2, Z2 = z2 };
                var pv = await d.Local.ZonePreviewAsync(s.Name, backup, zone);
                Info(pv.Chunks + " chunks dans la zone, " + pv.Changed + " modifiés depuis la sauvegarde du " + pv.BackupDate + ".");
                if (pv.NewSince > 0) Info(pv.NewSince + " chunks n'existaient pas encore à l'époque : ils restent tels quels.");
                if (action == "voir" || action == "preview")
                {
                    Info("Pour la remettre : lsrv zone " + s.Name + " restaurer " + string.Join(" ", a.Skip(1)));
                    return 0;
                }
                if (pv.InBackup == 0) return Fail("Cette zone n'existait pas dans la sauvegarde : rien à remettre.");
                if (s.IsProcessAlive) Info("Le serveur va être arrêté (joueurs prévenus 10 s avant), puis relancé.");
                Ok(await d.Local.ZoneRestoreAsync(s.Name, backup, zone) + " Pour annuler : lsrv zone " + s.Name + " annuler");
                return 0;
            }
            catch (Exception ex) { return Fail(ControlServer.Clean(ex)); }
        }

        private static string PregenState(Launcher_Serveur.Core.Games.Minecraft.PregenVm vm)
        {
            switch (vm.Status)
            {
                case "running": return "en cours";
                case "waiting-empty": return "en pause tant que des joueurs sont connectés";
                case "waiting-start": return "démarrera avec le serveur";
                case "paused": return "en pause";
                case "stopped": return "reprendra au prochain démarrage du serveur";
                default: return vm.Status;
            }
        }

        private async Task<int> PregenCmd(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            var a = (r.Args ?? new List<string>()).Skip(1).Select(x => x.ToLowerInvariant()).ToList();
            try
            {
                if (a.Count == 0)
                {
                    var vm = await d.Local.PregenStatusAsync(s.Name);
                    if (!vm.Supported) return Fail(vm.Reason);
                    if (!vm.Installed) { Info("Chunky n'est pas installé : lsrv pregen " + s.Name + " install"); return 0; }
                    var p = vm.Settings;
                    if (p.Active)
                    {
                        Info("Prégénération : " + p.Percent.ToString("0.0") + " % (" + Format.Count(p.Processed) + " chunks sur " + Format.Count(vm.TotalChunks) + "), " + PregenState(vm)
                             + (string.IsNullOrEmpty(vm.Eta) ? "" : ", reste " + vm.Eta) + ".");
                        Info("lsrv pregen " + s.Name + " pause | resume | stop");
                    }
                    else
                    {
                        if (vm.Status == "done") Info("Dernière prégénération terminée : " + Format.Count(p.Processed) + " chunks.");
                        if (!string.IsNullOrEmpty(p.Error)) Warn(p.Error);
                        Info("Lancer : lsrv pregen " + s.Name + " start <rayon en blocs> [nether|end] [x z] [toujours]");
                        Info("Par défaut autour du spawn, et seulement quand personne ne joue (« toujours » pour ne jamais faire de pause).");
                    }
                    return 0;
                }
                switch (a[0])
                {
                    case "install": Ok(await d.Local.PregenAsync(s.Name, "install")); return 0;
                    case "pause": Ok(await d.Local.PregenAsync(s.Name, "pause")); return 0;
                    case "resume": case "reprendre": Ok(await d.Local.PregenAsync(s.Name, "resume")); return 0;
                    case "stop": case "cancel": case "arreter": Ok(await d.Local.PregenAsync(s.Name, "cancel")); return 0;
                    case "start":
                    {
                        int radius;
                        if (a.Count < 2 || !int.TryParse(a[1], out radius)) return Fail("Indique le rayon en blocs : lsrv pregen " + s.Name + " start 2500");
                        var req = new Launcher_Serveur.Core.Games.Minecraft.PregenRequestVm { Radius = radius, Dimension = "overworld", UseSpawn = true, OnlyWhenEmpty = true };
                        var nums = new List<int>();
                        foreach (string x in a.Skip(2))
                        {
                            int n;
                            if (x == "nether" || x == "end") req.Dimension = x;
                            else if (x == "toujours" || x == "always") req.OnlyWhenEmpty = false;
                            else if (int.TryParse(x, out n)) nums.Add(n);
                            else return Fail("« " + x + " » inconnu.");
                        }
                        if (nums.Count == 2) { req.UseSpawn = false; req.CenterX = nums[0]; req.CenterZ = nums[1]; }
                        else if (nums.Count != 0) return Fail("Donne le centre avec deux nombres : x z");
                        Ok(await d.Local.PregenAsync(s.Name, "start", req));
                        return 0;
                    }
                    default: return Fail("Actions : install, start, pause, resume, stop");
                }
            }
            catch (Exception ex) { return Fail(ControlServer.Clean(ex)); }
        }

        private int Limit(ControlRequest r)
        {
            var s = Need(r);
            if (s == null) return 1;
            var args = (r.Args ?? new List<string>()).Skip(1).Select(a => a.ToLowerInvariant()).ToList();
            if (args.Count == 0)
            {
                string why = ProcessLimits.Unavailable();
                if (why != null) Warn("Limites indisponibles sur cette machine : " + why + ".");
                Info("Processeur : " + (s.Settings.CpuLimitPercent > 0 ? s.Settings.CpuLimitPercent + " % de la machine (" + ProcessLimits.Cores + " cœurs)" : "sans limite"));
                Info("Mémoire : " + (s.Settings.MemoryLimitMb > 0 ? s.Settings.MemoryLimitMb + " Mo" : "sans limite"));
                if (s.LimitsError != null) Warn("Au dernier démarrage : " + s.LimitsError + ".");
                Info("Changer : lsrv limit " + s.Name + " cpu 50 ram 4096   (lsrv limit " + s.Name + " off pour tout retirer)");
                return 0;
            }
            int cpu = s.Settings.CpuLimitPercent, mem = s.Settings.MemoryLimitMb;
            if (args[0] == "off") { cpu = 0; mem = 0; }
            else
            {
                for (int i = 0; i < args.Count; i += 2)
                {
                    string key = args[i], value = i + 1 < args.Count ? args[i + 1] : null;
                    int n;
                    bool off = value == "off" || value == "0";
                    if (value == null || (!off && !int.TryParse(value.TrimEnd('%', 'm', 'o', 'b'), out n))) return Fail("Valeur manquante ou invalide après « " + key + " ». Exemple : lsrv limit " + s.Name + " cpu 50 ram 4096");
                    n = off ? 0 : int.Parse(value.TrimEnd('%', 'm', 'o', 'b'));
                    if (key == "cpu") cpu = n;
                    else if (key == "ram" || key == "mem" || key == "memory") mem = n;
                    else return Fail("« " + key + " » inconnu : utilise cpu ou ram.");
                }
            }
            if (cpu < 0 || cpu > 100) return Fail("La limite du processeur doit être entre 0 et 100 %.");
            if (mem != 0 && mem < 256) return Fail("La limite de mémoire doit être d'au moins 256 Mo (0 ou off = sans limite).");
            s.Settings.CpuLimitPercent = cpu;
            s.Settings.MemoryLimitMb = mem;
            s.SaveSettings();
            string unavailable = ProcessLimits.Unavailable();
            if ((cpu > 0 || mem > 0) && unavailable != null) Warn("Enregistré, mais les limites ne marchent pas sur cette machine : " + unavailable + ".");
            Ok(cpu == 0 && mem == 0 ? "Limites retirées pour « " + s.Name + " »." :
               "Limites de « " + s.Name + " » : processeur " + (cpu > 0 ? cpu + " %" : "sans limite") + ", mémoire " + (mem > 0 ? mem + " Mo" : "sans limite") + ". Appliqué au prochain démarrage.");
            return 0;
        }

        // ───────── Espace disque ─────────

        private int Disk(ControlRequest r)
        {
            if ((r.Arg(0) ?? "").Equals("clean", StringComparison.OrdinalIgnoreCase))
            {
                long logs = DiskUsage.CleanOldLogs(d.Manager);
                long versions = DiskUsage.CleanOldVersions(d.Manager);
                Ok(Out.Size(logs + versions) + " libérés (logs de plus de " + DiskUsage.OldLogDays + " jours : " + Out.Size(logs) + ", anciennes versions : " + Out.Size(versions) + ").");
                return 0;
            }
            foreach (var drive in DiskUsage.Drives(d.App))
            {
                string line = drive.Name + " : " + Out.Size(drive.Free) + " libres sur " + Out.Size(drive.Total) + " (" + drive.Uses + ")";
                if (drive.Low) Warn(line); else Info(line);
            }
            foreach (var u in DiskUsage.Servers(d.Manager))
                Info("  " + u.Server + " : " + Out.Size(u.Total) + " (mondes " + Out.Size(u.Worlds) + ", sauvegardes " + Out.Size(u.Backups) + ", logs " + Out.Size(u.Logs) +
                     (u.OldVersions > 0 ? ", anciennes versions " + Out.Size(u.OldVersions) : "") + ")");
            long cleanable = DiskUsage.OldLogsSize(d.Manager) + DiskUsage.OldVersionsSize(d.Manager);
            if (cleanable > 0) Info("« lsrv disk clean » libère " + Out.Size(cleanable) + " (vieux logs et anciennes versions).");
            return 0;
        }

        private int Root(ControlRequest r)
        {
            string path = r.Arg(0);
            if (string.IsNullOrWhiteSpace(path))
            {
                Info(d.App.RootFolder);
                return 0;
            }
            path = Path.GetFullPath(path);
            if (!Directory.Exists(path)) return Fail("Ce dossier n'existe pas : " + path);
            if (d.Manager.Servers.Any(x => x.IsProcessAlive)) return Fail("Arrête d'abord les serveurs (lsrv stop --all).");
            d.Manager.SetRootFolder(path);
            Ok("Dossier des serveurs : " + path + " (" + d.Manager.Servers.Count + " serveur" + (d.Manager.Servers.Count > 1 ? "s" : "") + ").");
            return 0;
        }

        private int Port(ControlRequest r)
        {
            int port;
            if (string.IsNullOrWhiteSpace(r.Arg(0))) { Info(d.App.WebPort.ToString()); return 0; }
            if (!int.TryParse(r.Arg(0), out port) || port < 1 || port > 65535) return Fail("Port invalide (1 à 65535).");
            d.App.WebPort = port;
            d.App.Save();
            Ok("Port de l'interface web : " + port + ". Il sera utilisé au prochain démarrage de lsrv.");
            return 0;
        }
    }

    /// <summary>Ce que voit une commande ajoutée par une extension.</summary>
    public class CommandContext : Launcher_Serveur.Sdk.ICommandContext
    {
        private readonly ControlSession session;
        private readonly Daemon d;
        private readonly string extensionId;

        public CommandContext(ControlSession session, Daemon d, string extensionId, List<string> args)
        {
            this.session = session;
            this.d = d;
            this.extensionId = extensionId;
            Args = args ?? new List<string>();
        }

        public IReadOnlyList<string> Args { get; }
        public void Info(string text) { session.Send(new ControlReply { T = "info", Text = text }); }
        public void Ok(string text) { session.Send(new ControlReply { T = "ok", Text = text }); }
        public void Warn(string text) { session.Send(new ControlReply { T = "warn", Text = text }); }
        public int Fail(string text) { session.Send(new ControlReply { T = "err", Text = text }); return 1; }

        public Launcher_Serveur.Sdk.IServerContext FindServer(string name)
        {
            string error;
            var s = session.FindServer(name, out error);
            if (s == null) { Fail(error); return null; }
            // Extension chargée dans le launcher : son propre contexte ; extension isolée : un contexte suffit pour retrouver le nom
            return (Launcher_Serveur.Sdk.IServerContext)d.Extensions.Host(extensionId)?.GetServer(s.Name) ?? new ServerContext(s, extensionId);
        }
    }

    /// <summary>Côté terminal : envoie une commande au launcher et affiche la réponse.</summary>
    public static class ControlClient
    {
        public static bool IsDaemonRunning()
        {
            try { using (Connect()) return true; }
            catch { return false; }
        }

        private static Socket Connect()
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { socket.Connect(new UnixDomainSocketEndPoint(ControlPaths.Socket)); return socket; }
            catch { socket.Dispose(); throw; }
        }

        /// <summary>Connexion ouverte avec le launcher (null s'il n'est pas en marche).</summary>
        public class Call : IDisposable
        {
            private readonly Socket socket;
            private readonly StreamReader reader;
            private readonly StreamWriter writer;

            public Call(ControlRequest request)
            {
                socket = Connect();
                var stream = new NetworkStream(socket, true);
                reader = new StreamReader(stream, new UTF8Encoding(false));
                writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                writer.WriteLine(JsonSerializer.Serialize(request, ControlPaths.Json));
            }

            public ControlReply Next()
            {
                string line = reader.ReadLine();
                return line == null ? null : JsonSerializer.Deserialize<ControlReply>(line, ControlPaths.Json);
            }

            public void Input(string text) { writer.WriteLine(text); }

            public void Dispose() { try { socket.Shutdown(SocketShutdown.Both); } catch { } socket.Dispose(); }
        }

        public static Call Open(ControlRequest request)
        {
            try { return new Call(request); }
            catch (SocketException) { return null; }
            catch (IOException) { return null; }
        }
    }
}
