using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Games;
using Launcher_Serveur.Core.Servers;
using Launcher_Serveur.Core.Storage;

namespace Launcher_Serveur.Core.Net
{
    /// <summary>Tunnel d'un serveur (enregistré dans ses réglages).</summary>
    public class TunnelSettings
    {
        public bool Enabled { get; set; }
        public string TunnelId { get; set; }
        /// <summary>Adresse à donner aux joueurs (ex : cool-name.gl.joinmc.link ou 123.ply.gg:45678).</summary>
        public string Address { get; set; }
        public int LocalPort { get; set; }
    }

    /// <summary>
    /// Tunnel playit.gg : donne au serveur une adresse publique sans ouvrir de port sur la box.
    /// Rien ne se fait sans l'accord de l'utilisateur : le tunnel s'active serveur par serveur,
    /// et le programme playit ne tourne que si au moins un serveur a son tunnel activé.
    /// </summary>
    public class TunnelService : IDisposable
    {
        /// <summary>Adresses (modifiables pour les tests).</summary>
        public static string ApiBase = "https://api.playit.gg";
        public static string AgentUrl = "https://github.com/playit-cloud/playit-agent/releases/latest/download/" +
            (Platform.Os.Windows ? "playit-windows-x86_64-signed.exe" : Platform.Os.Arm64 ? "playit-linux-aarch64" : "playit-linux-amd64");
        /// <summary>Dossier de la clé playit (le même que le programme playit officiel, pour partager le compte).</summary>
        public static string ConfigDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "playit_gg");
        /// <summary>Programme playit déjà présent (tests) : sinon il est téléchargé dans le dossier du launcher.</summary>
        public static string AgentPathOverride;

        private readonly AppSettings app;
        private readonly ServerManager manager;
        private readonly object sync = new object();
        private Process agent;
        private bool agentWanted, disposed;
        private readonly LinkedList<string> agentLog = new LinkedList<string>();
        private CancellationTokenSource linkCts;

        public string AgentStatus { get; private set; } = "Arrêté";
        public bool AgentRunning { get { lock (sync) return agent != null && !agent.HasExited; } }
        public event Action Changed;

        public TunnelService(AppSettings app, ServerManager manager)
        {
            this.app = app;
            this.manager = manager;
        }

        private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

        public static string SecretPath { get { return Path.Combine(ConfigDir, "playit.toml"); } }

        /// <summary>Clé du compte playit lié à ce PC (null = pas encore lié).</summary>
        public static string ReadSecret()
        {
            try
            {
                if (!File.Exists(SecretPath)) return null;
                var m = Regex.Match(File.ReadAllText(SecretPath), @"secret_key\s*=\s*[""']([^""']+)[""']");
                return m.Success && m.Groups[1].Value.Trim().Length > 0 ? m.Groups[1].Value.Trim() : null;
            }
            catch { return null; }
        }

        public bool Linked { get { return ReadSecret() != null; } }

        public IEnumerable<ServerInstance> TunnelServers { get { return manager.Servers.Where(s => s.Settings.Tunnel != null && s.Settings.Tunnel.Enabled); } }

        // ───────────────────────── API playit ─────────────────────────

        private static async Task<object> Call(string path, object body, string secret)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + path))
            {
                if (secret != null) req.Headers.TryAddWithoutValidation("Authorization", "Agent-Key " + secret);
                req.Content = new StringContent(Json.Serialize(body ?? new Dictionary<string, object>(), false), Encoding.UTF8, "application/json");
                using (var res = await Network.Client.SendAsync(req))
                {
                    if ((int)res.StatusCode == 429) throw new InvalidOperationException("playit.gg demande d'attendre un peu (trop de demandes). Réessaie dans une minute.");
                    string text = await res.Content.ReadAsStringAsync();
                    var d = Json.ParseObject(text);
                    string status = Json.Str(d, "status");
                    object data = d != null && d.ContainsKey("data") ? d["data"] : null;
                    if (status == "success") return data;
                    string detail = data is string ds ? ds : Json.Str(data as Dictionary<string, object>, "message") ?? Json.Str(data as Dictionary<string, object>, "type") ?? text;
                    if (detail == "InvalidAgentKey") throw new InvalidOperationException("Le compte playit lié n'est plus valable : délie-le puis lie-le à nouveau (Paramètres → Accès depuis Internet).");
                    throw new PlayitException(detail);
                }
            }
        }

        public class PlayitException : InvalidOperationException
        {
            public string Code { get; }
            public PlayitException(string code) : base(Explain(code)) { Code = code; }

            private static string Explain(string code)
            {
                switch (code)
                {
                    case "RequiresPlayitPremium": return "Ce type de tunnel demande l'offre payante de playit.gg (Premium).";
                    case "RequiresVerifiedAccount": return "playit.gg demande de vérifier ton compte (e-mail) avant de créer un tunnel : ouvre playit.gg et suis les indications.";
                    case "InvalidPortCount": return "playit.gg refuse ce nombre de ports.";
                    case "AgentVersionTooOld": return "Le programme playit est trop ancien : il sera mis à jour au prochain démarrage du launcher.";
                    case "CodeExpired": return "Le lien a expiré : recommence.";
                    case "UserRejected": return "Tu as refusé la liaison sur playit.gg.";
                    default: return "playit.gg a répondu : " + code;
                }
            }
        }

        // ───────────────────────── Liaison du compte ─────────────────────────

        /// <summary>
        /// Lie un compte playit.gg à ce PC : onUrl reçoit le lien à ouvrir, puis on attend que l'utilisateur valide sur le site.
        /// Retourne true quand c'est fait.
        /// </summary>
        public async Task<bool> LinkAsync(Action<string> onUrl, Action<string> onStatus)
        {
            if (Linked) return true;
            var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            lock (sync) { linkCts?.Cancel(); linkCts = cts; }
            var bytes = new byte[5];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            string code = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            onUrl("https://playit.gg/claim/" + code);
            var body = new Dictionary<string, object> { { "code", code }, { "agent_type", "self-managed" }, { "version", "Launcher_Serveur" } };
            string last = null;
            while (!cts.IsCancellationRequested)
            {
                string state;
                try { state = await Call("/claim/setup", body, null) as string; }
                catch (PlayitException ex) when (ex.Code == "CodeExpired") { throw; }
                catch (Exception) { state = null; }
                if (state != last && state != null)
                {
                    last = state;
                    onStatus(state == "WaitingForUserVisit" ? "En attente : ouvre la page playit.gg."
                           : state == "WaitingForUser" ? "Page ouverte : connecte-toi (ou crée un compte gratuit) puis clique sur « Approve » / « Accepter »."
                           : state == "UserAccepted" ? "Validé ! Finalisation…" : state);
                }
                if (state == "UserRejected") throw new PlayitException("UserRejected");
                if (state == "UserAccepted")
                {
                    for (int i = 0; i < 10 && !cts.IsCancellationRequested; i++)
                    {
                        try
                        {
                            var d = await Call("/claim/exchange", new Dictionary<string, object> { { "code", code } }, null) as Dictionary<string, object>;
                            string secret = Json.Str(d, "secret_key");
                            if (!string.IsNullOrEmpty(secret))
                            {
                                Directory.CreateDirectory(ConfigDir);
                                File.WriteAllText(SecretPath, "secret_key = \"" + secret + "\"\n");
                                app.TunnelSecretCreatedByLauncher = true;
                                app.Save();
                                RaiseChanged();
                                return true;
                            }
                        }
                        catch (PlayitException ex) when (ex.Code == "NotAccepted") { }
                        await Task.Delay(1500);
                    }
                    throw new InvalidOperationException("La liaison n'a pas pu se terminer : réessaie.");
                }
                try { await Task.Delay(2000, cts.Token); } catch (OperationCanceledException) { break; }
            }
            return false;
        }

        public void CancelLink() { lock (sync) linkCts?.Cancel(); }

        // ───────────────────────── Tunnels ─────────────────────────

        /// <summary>Type de tunnel selon le jeu : (type playit ou null, tcp/udp/both, nombre de ports).</summary>
        public static Tuple<string, string, int> KindFor(GameProfile p)
        {
            switch (p.Id)
            {
                case "minecraft-java": case "minecraft-forge": case "minecraft-modpack": return Tuple.Create("minecraft-java", "tcp", 1);
                case "minecraft-bedrock": return Tuple.Create("minecraft-bedrock", "udp", 1);
                case "terraria": return Tuple.Create("terraria", "tcp", 1);
                case "valheim": return Tuple.Create((string)null, "udp", 2);
                case "project-zomboid": return Tuple.Create((string)null, "udp", 2);
                case "v-rising": return Tuple.Create((string)null, "udp", 2);
                case "7-days-to-die": return Tuple.Create((string)null, "both", 1);
                case "satisfactory": return Tuple.Create((string)null, "both", 1);
                case "source": return Tuple.Create((string)null, "both", 1);
                case "factorio": case "rust": case "palworld": case "enshrouded": case "sons-of-the-forest":
                case "ark-survival-ascended": case "ark-survival-evolved": return Tuple.Create((string)null, "udp", 1);
                default: return Tuple.Create((string)null, "both", 1);
            }
        }

        private static string AsciiName(string server)
        {
            var sb = new StringBuilder("Launcher ");
            foreach (char c in server.Normalize(NormalizationForm.FormD))
            {
                if (c < 128 && (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_')) sb.Append(c);
                else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && c >= 128) sb.Append('_');
            }
            string n = sb.ToString().Trim();
            return n.Length > 30 ? n.Substring(0, 30) : n;
        }

        private class RunData
        {
            public string AgentId;
            public List<Dictionary<string, object>> Tunnels = new List<Dictionary<string, object>>();
            public List<Dictionary<string, object>> Pending = new List<Dictionary<string, object>>();
        }

        private static async Task<RunData> RunDataAsync(string secret)
        {
            var d = await Call("/agents/rundata", new Dictionary<string, object>(), secret) as Dictionary<string, object>;
            var r = new RunData { AgentId = Json.Str(d, "agent_id") };
            if (d != null && d.ContainsKey("tunnels") && d["tunnels"] is System.Collections.IEnumerable t) r.Tunnels = t.OfType<Dictionary<string, object>>().ToList();
            if (d != null && d.ContainsKey("pending") && d["pending"] is System.Collections.IEnumerable p) r.Pending = p.OfType<Dictionary<string, object>>().ToList();
            return r;
        }

        private static string AddressOf(Dictionary<string, object> t)
        {
            string domain = Json.Str(t, "custom_domain");
            if (string.IsNullOrEmpty(domain)) domain = Json.Str(t, "assigned_domain");
            if (string.IsNullOrEmpty(domain)) return null;
            // Minecraft Java : le nom seul suffit (enregistrement SRV)
            if (Json.Str(t, "tunnel_type") == "minecraft-java") return domain;
            var port = t.ContainsKey("port") ? t["port"] as Dictionary<string, object> : null;
            string from = Json.Str(port, "from");
            return string.IsNullOrEmpty(from) ? domain : domain + ":" + from;
        }

        /// <summary>Active le tunnel d'un serveur (crée le tunnel sur le compte playit et lance le programme). Retourne l'adresse ou un message d'attente.</summary>
        public async Task<string> EnableAsync(ServerInstance s, Action<string> log)
        {
            string secret = ReadSecret();
            if (secret == null) throw new InvalidOperationException("Lie d'abord un compte playit.gg (gratuit).");
            int? port = s.GetPort();
            if (!port.HasValue || port.Value <= 0) throw new InvalidOperationException("Le port du serveur est inconnu : indique-le dans l'onglet Paramètres.");
            var kind = KindFor(s.Profile);
            var t = s.Settings.Tunnel ?? new TunnelSettings();

            // Déjà créé et toujours là ? (réactivation, port inchangé)
            var run = await RunDataAsync(secret);
            if (string.IsNullOrEmpty(run.AgentId)) throw new InvalidOperationException("Compte playit introuvable : délie-le puis lie-le à nouveau.");
            bool exists = t.TunnelId != null && (run.Tunnels.Any(x => Json.Str(x, "id") == t.TunnelId) || run.Pending.Any(x => Json.Str(x, "id") == t.TunnelId));
            if (exists && t.LocalPort != port.Value)
            {
                try { await Call("/tunnels/delete", new Dictionary<string, object> { { "tunnel_id", t.TunnelId } }, secret); } catch { }
                exists = false;
            }
            if (!exists)
            {
                int count = kind.Item3;
                Dictionary<string, object> created = null;
                for (int attempt = 0; attempt < 2 && created == null; attempt++)
                {
                    var body = new Dictionary<string, object>
                    {
                        { "name", AsciiName(s.Name) },
                        { "tunnel_type", kind.Item1 },
                        { "port_type", kind.Item2 },
                        { "port_count", count },
                        { "origin", new Dictionary<string, object> { { "type", "agent" }, { "data", new Dictionary<string, object> { { "agent_id", run.AgentId }, { "local_ip", "127.0.0.1" }, { "local_port", port.Value } } } } },
                        { "enabled", true },
                        { "alloc", null },
                        { "firewall_id", null },
                        { "proxy_protocol", null },
                    };
                    try { created = await Call("/tunnels/create", body, secret) as Dictionary<string, object>; }
                    catch (PlayitException ex) when (count > 1 && (ex.Code == "InvalidPortCount" || ex.Code == "RequiresPlayitPremium"))
                    {
                        // Offre gratuite : un seul port, celui du jeu
                        log("Tunnel : un seul port possible avec l'offre gratuite, on garde le port du jeu.");
                        count = 1;
                    }
                }
                t.TunnelId = Json.Str(created, "id");
                if (t.TunnelId == null) throw new InvalidOperationException("playit.gg n'a pas créé le tunnel.");
                t.Address = null;
            }
            t.Enabled = true;
            t.LocalPort = port.Value;
            s.Settings.Tunnel = t;
            s.SaveSettings();
            await EnsureAgentAsync(log);

            // L'adresse arrive quand le tunnel est prêt (quelques secondes)
            for (int i = 0; i < 12 && t.Address == null; i++)
            {
                await RefreshAsync();
                if (t.Address == null) await Task.Delay(2500);
            }
            RaiseChanged();
            return t.Address ?? "Tunnel en préparation : l'adresse apparaîtra dans quelques instants.";
        }

        /// <summary>Désactive le tunnel d'un serveur (et le supprime du compte playit).</summary>
        public async Task DisableAsync(ServerInstance s)
        {
            var t = s.Settings.Tunnel;
            if (t == null) return;
            string secret = ReadSecret();
            if (secret != null && t.TunnelId != null)
            {
                try { await Call("/tunnels/delete", new Dictionary<string, object> { { "tunnel_id", t.TunnelId } }, secret); } catch { }
            }
            s.Settings.Tunnel = null;
            s.SaveSettings();
            if (!TunnelServers.Any()) StopAgent();
            RaiseChanged();
        }

        /// <summary>Met à jour les adresses des tunnels actifs.</summary>
        public async Task RefreshAsync()
        {
            string secret = ReadSecret();
            var servers = TunnelServers.ToList();
            if (secret == null || servers.Count == 0) return;
            RunData run;
            try { run = await RunDataAsync(secret); } catch { return; }
            bool changed = false;
            foreach (var s in servers)
            {
                var t = s.Settings.Tunnel;
                var found = run.Tunnels.FirstOrDefault(x => Json.Str(x, "id") == t.TunnelId);
                string address = found != null ? AddressOf(found) : null;
                if (address != null && address != t.Address) { t.Address = address; s.SaveSettings(); changed = true; }
            }
            if (changed) RaiseChanged();
        }

        /// <summary>Oublie le compte : supprime les tunnels créés par le launcher et arrête playit.</summary>
        public async Task UnlinkAsync()
        {
            foreach (var s in TunnelServers.ToList()) await DisableAsync(s);
            StopAgent();
            if (app.TunnelSecretCreatedByLauncher) { try { File.Delete(SecretPath); } catch { } }
            app.TunnelSecretCreatedByLauncher = false;
            app.Save();
            RaiseChanged();
        }

        // ───────────────────────── Programme playit ─────────────────────────

        /// <summary>Au lancement du launcher : relance playit seulement si un serveur a son tunnel activé.</summary>
        public void StartIfNeeded()
        {
            if (TunnelServers.Any() && Linked)
            {
                var ignored = Task.Run(async () =>
                {
                    try { await EnsureAgentAsync(_ => { }); await RefreshAsync(); }
                    catch (Exception ex) { SetStatus("Erreur : " + ex.Message); }
                });
            }
        }

        private void SetStatus(string text) { AgentStatus = text; RaiseChanged(); }

        public IReadOnlyList<string> AgentLog { get { lock (agentLog) return agentLog.ToList(); } }

        private async Task<string> AgentPathAsync(Action<string> log)
        {
            if (!string.IsNullOrEmpty(AgentPathOverride)) return AgentPathOverride;
            string folder = Path.Combine(AppSettings.AppDataFolder, "playit");
            string exe = Path.Combine(folder, Platform.Os.Windows ? "playit.exe" : "playitd");
            if (File.Exists(exe) && new FileInfo(exe).Length > 100000) return exe;
            log("Téléchargement du programme playit…");
            SetStatus("Téléchargement de playit…");
            Directory.CreateDirectory(folder);
            string temp = exe + ".download";
            await Games.GameInstaller.DownloadFileAsync(AgentUrl, temp, null);
            using (var fs = File.OpenRead(temp))
            {
                // Windows : « MZ » ; Linux : « \x7FELF »
                int a = fs.ReadByte(), b = fs.ReadByte();
                bool ok = fs.Length >= 100000 && (Platform.Os.Windows ? a == 'M' && b == 'Z' : a == 0x7F && b == 'E');
                if (!ok) throw new InvalidOperationException("Le fichier playit téléchargé n'est pas valide.");
            }
            if (File.Exists(exe)) File.Delete(exe);
            File.Move(temp, exe);
            Platform.Os.MakeExecutable(exe);
            return exe;
        }

        public async Task EnsureAgentAsync(Action<string> log)
        {
            lock (sync)
            {
                agentWanted = true;
                if (agent != null && !agent.HasExited) return;
            }
            string path = await AgentPathAsync(log);
            StartAgent(path, 0);
        }

        private void StartAgent(string path, int failures)
        {
            lock (sync)
            {
                if (!agentWanted || disposed || (agent != null && !agent.HasExited)) return;
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    // Windows : playit en mode portable ; Linux : le service playitd avec notre fichier de clé, sans droits root
                    Arguments = Platform.Os.Windows ? "-s"
                        : "--secret-path \"" + SecretPath + "\" --socket-path \"" + Path.Combine(Path.GetDirectoryName(path), "playitd.sock") + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    WorkingDirectory = Path.GetDirectoryName(path),
                };
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                DataReceivedEventHandler onLine = (o, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    string line = Regex.Replace(e.Data, @"\x1B\[[0-9;?]*[A-Za-z]", "").Trim();
                    lock (agentLog) { agentLog.AddLast(line); while (agentLog.Count > 200) agentLog.RemoveFirst(); }
                    if (line.IndexOf("already running in another window", StringComparison.OrdinalIgnoreCase) >= 0)
                        SetStatus("playit est déjà ouvert sur ce PC : tes tunnels passent par lui.");
                };
                p.OutputDataReceived += onLine;
                p.ErrorDataReceived += onLine;
                p.Exited += (o, e) =>
                {
                    bool again;
                    lock (sync) { again = agentWanted && !disposed && agent == p; }
                    if (!again) { SetStatus("Arrêté"); return; }
                    bool otherWindow = AgentLog.Any(l => l.IndexOf("already running in another window", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (otherWindow) return;
                    SetStatus("playit s'est arrêté, relance…");
                    int wait = Math.Min(60, 2 << Math.Min(failures, 5));
                    Task.Delay(TimeSpan.FromSeconds(wait)).ContinueWith(_ => { try { StartAgent(path, failures + 1); } catch (Exception ex) { SetStatus("Erreur : " + ex.Message); } });
                };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                agent = p;
            }
            SetStatus("En marche");
        }

        public void StopAgent()
        {
            Process p;
            lock (sync) { agentWanted = false; p = agent; agent = null; }
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                try { p.Dispose(); } catch { }
            }
            SetStatus("Arrêté");
        }

        public void Dispose()
        {
            disposed = true;
            CancelLink();
            StopAgent();
        }
    }
}
