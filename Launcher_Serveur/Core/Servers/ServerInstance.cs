using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Servers
{
    public enum ServerState { Stopped, Starting, Running, Stopping, Crashed, Updating }

    public enum LineKind { Output, Error, Info, Warning, Command }

    public enum NotifyKind { Started, Stopped, Crashed, PlayerJoined, PlayerLeft, Info }

    public class StatSample
    {
        public double Cpu;
        public long Ram;
        /// <summary>Ticks par seconde du jeu (Minecraft), null si inconnu.</summary>
        public double? Tps;
    }

    public class ConsoleLine
    {
        public ServerInstance Server;
        public string Text;
        public LineKind Kind;
    }

    /// <summary>Un serveur (un dossier) : lancement, arrêt, console, stats, automatisations.</summary>
    public class ServerInstance
    {
        public string Folder { get; private set; }

        /// <summary>Dossier où se trouvent les fichiers du jeu (le dossier du serveur, ou un sous-dossier).</summary>
        public string WorkDir { get; set; }
        public string Name { get { return Path.GetFileName(Folder); } }
        public GameProfile Profile { get; set; }
        public GameProfile DetectedProfile { get; set; }
        public ServerSettings Settings { get; private set; }
        public AppSettings App { get; set; }

        public ServerState State { get; private set; }
        public DateTime? StartTime { get; private set; }
        public double CpuPercent { get; private set; }
        public long RamBytes { get; private set; }
        public bool BackupInProgress { get; private set; }
        public DateTime? NextScheduledRestart { get; private set; }
        public DateTime? NextBackup { get; private set; }
        public DateTime? LastBackup { get; private set; }

        public event Action<ConsoleLine> LineReceived;
        public event Action<ServerInstance> StateChanged;
        public event Action<ServerInstance> PlayersChanged;
        /// <summary>Événements importants (démarrage, crash, joueurs…) pour Discord et les notifications Windows.</summary>
        public event Action<ServerInstance, NotifyKind, string> Notification;

        private readonly List<string> players = new List<string>();
        private readonly List<StatSample> statHistory = new List<StatSample>();
        private Regex joinRegex, leaveRegex;
        public const int StatHistorySize = 150; // 150 × 2 s = 5 minutes

        private Process process;
        private bool isCmdWrapper;
        /// <summary>Nombre de processus quand le script de lancement reste seul (le jeu est fermé).</summary>
        private static int WrapperAlone { get { return Os.Windows ? 2 : 1; } }
        private volatile bool stopRequested;
        private volatile bool restartRequested;
        private readonly List<DateTime> crashTimes = new List<DateTime>();
        private readonly List<string> log = new List<string>();
        private readonly object logLock = new object();
        private readonly object stateLock = new object();
        private Regex readyRegex;
        private bool restartWarningSent;
        private DateTime lastCpuSample;
        private TimeSpan lastCpuTime;
        private DateTime? childlessSince;

        public ServerInstance(string folder, GameProfile detected, AppSettings app)
        {
            Folder = folder;
            WorkDir = folder;
            DetectedProfile = detected;
            App = app;
            Settings = ServerSettings.Load(folder);
            State = ServerState.Stopped;
        }

        /// <summary>Pendant un essai de mise à jour : un crash ne relance pas le serveur (le launcher revient en arrière à la place).</summary>
        public bool SuppressAutoRestart { get; set; }

        /// <summary>Opération longue sur le serveur arrêté (mise à jour, retour arrière) : il apparaît « Mise à jour… ».</summary>
        public void SetMaintenance(bool on)
        {
            SetState(on ? ServerState.Updating : ServerState.Stopped);
        }

        /// <summary>Message dans la console, en orange.</summary>
        public void WarnLine(string text) { Warn(text); }

        /// <summary>Notification (Windows, Discord…) pour ce serveur.</summary>
        public void Announce(NotifyKind kind, string message) { Notify(kind, message); }

        public bool IsActive
        {
            get { return State == ServerState.Starting || State == ServerState.Running || State == ServerState.Stopping || State == ServerState.Updating; }
        }

        public bool IsProcessAlive
        {
            get
            {
                try { return process != null && !process.HasExited; } catch { return false; }
            }
        }

        public int? ProcessId
        {
            get
            {
                try { return IsProcessAlive ? (int?)process.Id : null; } catch { return null; }
            }
        }

        public string BackupFolder
        {
            get { return Path.Combine(App.GetBackupRoot(), Name); }
        }

        public List<string> GetPlayers()
        {
            lock (players) return players.ToList();
        }

        public List<StatSample> GetStatHistory()
        {
            lock (statHistory) return statHistory.ToList();
        }

        private void Notify(NotifyKind kind, string message)
        {
            var handler = Notification;
            if (handler != null) { try { handler(this, kind, message); } catch { } }
        }

        private void ClearPlayers()
        {
            bool changed;
            lock (players) { changed = players.Count > 0 || playerCountHint > 0; players.Clear(); playerCountHint = 0; }
            if (changed) SafeEvents.Raise(PlayersChanged, this);
        }

        private int playerCountHint;

        /// <summary>Nombre de joueurs connectés (noms connus, ou compteur donné par le jeu).</summary>
        public int GetPlayerCount()
        {
            lock (players) return Math.Max(players.Count, playerCountHint);
        }

        /// <summary>Le launcher sait suivre les joueurs de ce jeu (logs, compteur ou RCON).</summary>
        public bool TracksPlayers
        {
            get
            {
                return !string.IsNullOrWhiteSpace(Profile.PlayerJoinPattern) || !string.IsNullOrWhiteSpace(Profile.PlayerCountPattern)
                    || (Profile.Rcon != null && !string.IsNullOrWhiteSpace(Profile.Rcon.PlayerListCommand));
            }
        }

        /// <summary>Remplace la liste des joueurs (réponse RCON) et prévient des arrivées / départs.</summary>
        private void SetPlayers(List<string> names)
        {
            List<string> joined, left;
            lock (players)
            {
                joined = names.Where(n => !players.Contains(n)).ToList();
                left = players.Where(n => !names.Contains(n)).ToList();
                players.Clear();
                players.AddRange(names);
            }
            if (joined.Count == 0 && left.Count == 0) return;
            SafeEvents.Raise(PlayersChanged, this);
            foreach (string n in joined) Notify(NotifyKind.PlayerJoined, n + " a rejoint " + Name);
            foreach (string n in left) Notify(NotifyKind.PlayerLeft, n + " a quitté " + Name);
        }

        // ───────────────────────── RCON ─────────────────────────

        private RconClient rcon;
        private string rconKey;
        private bool pollBusy;
        private DateTime lastPoll;
        private bool rconWarned;

        public int GetRconPort()
        {
            int port;
            if (Profile.Rcon != null && !string.IsNullOrWhiteSpace(Profile.Rcon.PortParameter) && int.TryParse(GetValue(Profile.Rcon.PortParameter), out port) && port > 0)
                return port;
            return Profile.Rcon != null ? Profile.Rcon.DefaultPort : 0;
        }

        public string GetRconPassword()
        {
            if (Profile.Rcon == null || string.IsNullOrWhiteSpace(Profile.Rcon.PasswordParameter)) return "";
            return GetValue(Profile.Rcon.PasswordParameter);
        }

        /// <summary>Génère un mot de passe RCON s'il n'y en a pas (sinon le RCON reste désactivé par le jeu).</summary>
        private void EnsureRconPassword()
        {
            if (Profile.Rcon == null || string.IsNullOrWhiteSpace(Profile.Rcon.PasswordParameter)) return;
            if (!string.IsNullOrWhiteSpace(GetRconPassword())) return;
            const string chars = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var bytes = new byte[16];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            string pw = new string(bytes.Select(b => chars[b % chars.Length]).ToArray());
            Settings.Values[Profile.Rcon.PasswordParameter] = pw;
            SaveSettings();
            Info("Mot de passe RCON généré automatiquement (visible dans l'onglet Paramètres).");
        }

        private RconClient GetRcon()
        {
            string key = Profile.Rcon.Type + "|" + GetRconPort() + "|" + GetRconPassword();
            if (rcon == null || key != rconKey)
            {
                if (rcon != null) rcon.Dispose();
                rcon = RconClient.Create(Profile.Rcon.Type, "127.0.0.1", GetRconPort(), GetRconPassword());
                rconKey = key;
            }
            return rcon;
        }

        private void CloseRcon()
        {
            if (rcon != null) { rcon.Dispose(); rcon = null; }
            rconWarned = false;
        }

        /// <summary>Envoie une commande par RCON. Retourne la réponse, ou null en cas d'échec.</summary>
        public async Task<string> SendRconAsync(string command, bool echo)
        {
            if (Profile.Rcon == null) return null;
            if (echo) Emit("> " + command, LineKind.Command);
            try
            {
                string answer = await GetRcon().ExecuteAsync(command);
                if (echo)
                    foreach (string line in (answer ?? "").Replace("\r", "").Split('\n'))
                        if (line.Trim().Length > 0) Emit(line, LineKind.Output);
                rconWarned = false;
                return answer ?? "";
            }
            catch (Exception ex)
            {
                if (echo || !rconWarned)
                {
                    Warn("RCON (port " + GetRconPort() + ") : " + ex.Message + (State == ServerState.Running ? "" : " Le serveur n'a peut-être pas fini de démarrer."));
                    rconWarned = true;
                }
                return null;
            }
        }

        private async Task PollPlayersAsync()
        {
            if (pollBusy) return;
            pollBusy = true;
            try
            {
                string answer = await SendRconAsync(Profile.Rcon.PlayerListCommand, false);
                if (answer == null || string.IsNullOrWhiteSpace(Profile.Rcon.PlayerListPattern)) return;
                var names = Regex.Matches(answer, Profile.Rcon.PlayerListPattern, RegexOptions.Multiline)
                    .Cast<Match>()
                    .Select(m => m.Groups["name"].Value.Trim())
                    .Where(n => n.Length > 0)
                    .Distinct()
                    .ToList();
                SetPlayers(names);
            }
            catch { }
            finally { pollBusy = false; }
        }

        /// <summary>Applique les réglages automatiques dans les fichiers de config (ex : activer le RCON de Palworld).</summary>
        private void ApplyConfigPatches()
        {
            var byFile = Profile.ConfigPatches.Where(c => !string.IsNullOrWhiteSpace(c.File)).GroupBy(c => Expand(c.File));
            foreach (var group in byFile)
            {
                try
                {
                    string path = PathHelper.Resolve(WorkDir, group.Key);
                    string template = group.Select(g => g.CreateFrom).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                    string templatePath = template != null ? PathHelper.Resolve(WorkDir, Expand(template)) : null;
                    bool missing = !File.Exists(path) || new FileInfo(path).Length < 20;
                    if (missing)
                    {
                        if (templatePath == null || !File.Exists(templatePath)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.Copy(templatePath, path, true);
                        Info("Fichier de config créé depuis " + Path.GetFileName(templatePath) + " : " + group.Key);
                    }

                    byte[] raw = File.ReadAllBytes(path);
                    bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
                    string text = File.ReadAllText(path);
                    string original = text;
                    foreach (var patch in group)
                    {
                        string value = Expand(patch.Value ?? "");
                        string key = Regex.Escape(patch.Key);
                        switch ((patch.Format ?? "ini").ToLowerInvariant())
                        {
                            case "xml":
                                text = Regex.Replace(text, "(<property\\s+name=\"" + key + "\"\\s+value=\")[^\"]*(\")",
                                    m => m.Groups[1].Value + System.Security.SecurityElement.Escape(value) + m.Groups[2].Value, RegexOptions.IgnoreCase);
                                break;
                            case "json":
                                string jsonValue = Regex.IsMatch(value, @"^(true|false|-?\d+(\.\d+)?)$") ? value : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                                text = Regex.Replace(text, "(\"" + key + "\"\\s*:\\s*)(\"[^\"]*\"|[^,}\\r\\n]+)", m => m.Groups[1].Value + jsonValue);
                                break;
                            default:
                                // Clé=valeur en début de ligne, ou dans une liste (A=1,B=2) comme OptionSettings=(…) de Palworld
                                text = Regex.Replace(text, "(?<=^|[\\s,(])(" + key + ")\\s*=\\s*(\"[^\"]*\"|[^,)\\r\\n]*)",
                                    m => m.Groups[1].Value + "=" + value, RegexOptions.Multiline);
                                break;
                        }
                    }
                    if (text != original)
                    {
                        File.WriteAllText(path, text, new UTF8Encoding(bom));
                        Info("Réglages automatiques appliqués dans " + Path.GetFileName(path) + " (RCON…).");
                    }
                }
                catch (Exception ex)
                {
                    Warn("Impossible de modifier " + group.Key + " : " + ex.Message);
                }
            }
        }

        private Regex countRegex;

        private void DetectPlayers(string line)
        {
            if (countRegex != null)
            {
                var c = countRegex.Match(line);
                int count;
                if (c.Success && int.TryParse(c.Groups["count"].Value, out count))
                {
                    bool changed;
                    lock (players)
                    {
                        changed = count != playerCountHint;
                        playerCountHint = count;
                        // Le jeu n'indique pas qui part : on retire les plus anciens noms quand le compteur baisse
                        while (players.Count > count) players.RemoveAt(0);
                    }
                    if (changed) SafeEvents.Raise(PlayersChanged, this);
                    return;
                }
            }
            if (joinRegex != null)
            {
                var m = joinRegex.Match(line);
                if (m.Success)
                {
                    string name = m.Groups["name"].Value.Trim();
                    bool added = false;
                    lock (players) if (name.Length > 0 && !players.Contains(name)) { players.Add(name); added = true; }
                    if (added)
                    {
                        SafeEvents.Raise(PlayersChanged, this);
                        Notify(NotifyKind.PlayerJoined, name + " a rejoint " + Name);
                    }
                    return;
                }
            }
            if (leaveRegex != null)
            {
                var m = leaveRegex.Match(line);
                if (m.Success)
                {
                    string name = m.Groups["name"].Value.Trim();
                    bool removed;
                    lock (players) removed = players.Remove(name);
                    if (removed)
                    {
                        SafeEvents.Raise(PlayersChanged, this);
                        Notify(NotifyKind.PlayerLeft, name + " a quitté " + Name);
                    }
                }
            }
        }

        // ───────────────────────── Paramètres ─────────────────────────

        public string GetValue(string key)
        {
            var p = Profile.FindParameter(key);
            string v;
            if (Settings.Values.TryGetValue(key, out v) && v != null) return v;
            return p != null ? (p.Default ?? "") : "";
        }

        /// <summary>Valeur réellement utilisée (ex : le .jar choisi automatiquement si le champ est vide).</summary>
        public string GetEffectiveValue(ProfileParameter p)
        {
            string v = GetValue(p.Key);
            if (p.Type == "file" && string.IsNullOrWhiteSpace(v))
                v = PathHelper.PickBestFile(WorkDir, p.FilePattern);
            if (p.Type == "java") v = ResolveJava();
            return v;
        }

        /// <summary>Remplace {java}, {script}, {folder}, {Clé} et les %VARIABLES% dans un texte.</summary>
        public string Expand(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string result = text;
            // {java} d'abord : sinon il serait confondu avec le paramètre « Java » (vide = automatique)
            if (result.IndexOf("{java}", StringComparison.OrdinalIgnoreCase) >= 0)
                result = Regex.Replace(result, @"\{java\}", ResolveJava().Replace("$", "$$"), RegexOptions.IgnoreCase);
            if (result.Contains("{script}"))
                result = result.Replace("{script}", GetScriptJavaArgs() ?? "");
            foreach (var p in Profile.Parameters)
            {
                if (p.Type == "java") continue;
                result = Regex.Replace(result, "\\{" + Regex.Escape(p.Key) + "\\}", (GetEffectiveValue(p) ?? "").Replace("$", "$$"), RegexOptions.IgnoreCase);
            }
            result = result.Replace("{folder}", WorkDir);
            return Environment.ExpandEnvironmentVariables(result);
        }

        // ───────────────────────── Java ─────────────────────────

        private MinecraftInfo mcInfoCache;
        private DateTime mcInfoTime;

        /// <summary>Version de Minecraft du serveur (mise en cache quelques secondes).</summary>
        public MinecraftInfo GetMinecraftInfo()
        {
            if (mcInfoCache != null && (DateTime.Now - mcInfoTime).TotalSeconds < 10) return mcInfoCache;
            string jar = null;
            var jarParam = Profile.Parameters.FirstOrDefault(p => p.Type == "file" && (p.FilePattern ?? "").Contains(".jar"));
            if (jarParam != null)
            {
                string v = GetEffectiveValue(jarParam);
                if (!string.IsNullOrWhiteSpace(v)) jar = PathHelper.Resolve(WorkDir, v);
            }
            mcInfoCache = MinecraftInfo.Detect(WorkDir, jar);
            mcInfoTime = DateTime.Now;
            return mcInfoCache;
        }

        public void InvalidateCache()
        {
            mcInfoCache = null;
            scriptArgsCache = null;
        }

        /// <summary>Version de Java nécessaire (0 = inconnue).</summary>
        public int GetRequiredJava()
        {
            if (!Profile.UsesJava) return 0;
            if (string.Equals(Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase))
            {
                int fromMc = GetMinecraftInfo().RequiredJava;
                if (fromMc > 0) return fromMc;
            }
            return Profile.MinJava;
        }

        /// <summary>Java choisi à la main (dans ce serveur ou dans les paramètres du launcher), sinon null.</summary>
        public string GetManualJava()
        {
            var javaParam = Profile.Parameters.FirstOrDefault(p => p.Type == "java" || p.Key.Equals("Java", StringComparison.OrdinalIgnoreCase));
            string perServer = javaParam != null ? GetValue(javaParam.Key) : "";
            if (!string.IsNullOrWhiteSpace(perServer)) return perServer.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(App.JavaPath)) return App.JavaPath.Trim().Trim('"');
            return null;
        }

        /// <summary>Java automatique : le Java installé qui correspond à la version demandée.</summary>
        public JavaInstall GetAutoJava()
        {
            return JavaLocator.FindBest(GetRequiredJava());
        }

        private string ResolveJava()
        {
            string manual = GetManualJava();
            if (manual != null) return manual;
            var auto = GetAutoJava();
            if (auto != null) return auto.Path;
            // Aucun Java correspondant : on prend le plus récent trouvé, sinon celui du PATH
            var any = JavaLocator.FindBest(0);
            return any != null ? any.Path : "java";
        }

        /// <summary>Problème de Java avant lancement : version requise si aucun Java compatible n'est trouvé, sinon 0.</summary>
        public int MissingJavaVersion()
        {
            if (!Profile.UsesJava || GetManualJava() != null) return 0;
            int required = GetRequiredJava();
            if (JavaLocator.GetAll().Count == 0) return required > 0 ? required : 21;
            if (required > 0 && GetAutoJava() == null) return required;
            return 0;
        }

        /// <summary>Explication lisible de la façon dont le serveur sera lancé.</summary>
        public string DescribeLaunch()
        {
            var sb = new StringBuilder();
            if (Profile.UsesJava)
            {
                int required = GetRequiredJava();
                if (string.Equals(Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    var mc = GetMinecraftInfo();
                    // Une phrase entière par cas (pour la traduction)
                    bool source = !string.IsNullOrEmpty(mc.Source);
                    if (required > 0 && source) sb.AppendLine(mc.Describe() + " → Java " + required + " requis (trouvé via " + mc.Source + ")");
                    else if (required > 0) sb.AppendLine(mc.Describe() + " → Java " + required + " requis");
                    else if (source) sb.AppendLine(mc.Describe() + " (trouvé via " + mc.Source + ")");
                    else sb.AppendLine(mc.Describe());
                }
                else if (required > 0) sb.AppendLine("Java " + required + " minimum requis");

                string manual = GetManualJava();
                if (manual != null)
                {
                    var known = JavaLocator.GetAll().FirstOrDefault(j => j.Path.Equals(manual, StringComparison.OrdinalIgnoreCase));
                    sb.Append("Java choisi à la main : " + (known != null ? known.ShortDisplay + " — " : "") + manual);
                    if (known != null && required > 0 && known.Major < required) sb.Append("   ⚠ trop ancien !");
                }
                else
                {
                    var auto = GetAutoJava();
                    if (auto != null) sb.Append("Java trouvé automatiquement : " + auto.ShortDisplay + " — " + auto.Path);
                    else if (JavaLocator.GetAll().Count == 0) sb.Append("⚠ Aucun Java trouvé sur le PC : il sera proposé de le télécharger au démarrage.");
                    else sb.Append("⚠ Aucun Java " + required + " trouvé : il sera proposé de le télécharger au démarrage.");
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(Profile.LaunchScript))
            {
                if (GetScriptJavaArgs() != null) sb.AppendLine("Arguments lus dans " + Profile.LaunchScript + " (Java est lancé directement, sans le script).");
                else sb.AppendLine("Lancement via " + Profile.LaunchScript + " (ligne « java » introuvable dans le script).");
            }

            string exe = GetExecutable();
            if (!Profile.UsesJava && !string.IsNullOrWhiteSpace(exe))
            {
                string full = PathHelper.Resolve(WorkDir, exe);
                sb.AppendLine(File.Exists(full) ? "Exécutable : " + full : "⚠ Exécutable introuvable : " + exe);
            }
            if (Profile.Rcon != null)
            {
                string kind = Profile.Rcon.Type == "telnet" ? "Telnet" : Profile.Rcon.Type == "webrcon" ? "WebRCON" : "RCON";
                sb.AppendLine("Console à distance (" + kind + ") sur le port " + GetRconPort()
                    + (Profile.ConfigPatches.Count > 0 ? ", activée automatiquement dans la config du jeu" : "")
                    + (string.IsNullOrWhiteSpace(GetRconPassword()) ? " — mot de passe généré au premier démarrage." : "."));
            }
            if (!WorkDir.Equals(Folder, StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("Fichiers du jeu trouvés dans le sous-dossier : " + WorkDir.Substring(Folder.Length).TrimStart('\\', '/'));
            return sb.ToString().TrimEnd();
        }

        // ───────────────────────── Script de lancement (run.bat…) ─────────────────────────

        private string scriptArgsCache;
        private DateTime scriptArgsTime;

        /// <summary>Arguments Java lus dans le script de lancement, ou null si le script n'a pas de ligne « java ».</summary>
        public string GetScriptJavaArgs()
        {
            if (string.IsNullOrWhiteSpace(Profile.LaunchScript)) return null;
            if (scriptArgsCache != null && (DateTime.Now - scriptArgsTime).TotalSeconds < 10)
                return scriptArgsCache.Length == 0 ? null : scriptArgsCache;

            string result = null;
            string script = PathHelper.Resolve(WorkDir, Expand(Profile.LaunchScript));
            try
            {
                if (File.Exists(script)) result = ParseJavaLine(File.ReadAllLines(script), WorkDir);
            }
            catch { }
            scriptArgsCache = result ?? "";
            scriptArgsTime = DateTime.Now;
            return result;
        }

        private static readonly Regex JavaLine = new Regex(
            @"^@?\s*(?:""[^""]*(?:java(?:w)?(?:\.exe)?|%[^%""]*JAVA[^%""]*%)""|[^\s""]*java(?:w)?(?:\.exe)?|%[^%\s]*JAVA[^%\s]*%(?:\\bin\\javaw?(?:\.exe)?)?)\s+(.+)$",
            RegexOptions.IgnoreCase);

        public static string ParseJavaLine(IEnumerable<string> lines, string folder)
        {
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                string lower = line.ToLowerInvariant();
                if (line.Length == 0 || lower.StartsWith("rem", StringComparison.Ordinal) || lower.StartsWith("::", StringComparison.Ordinal) || lower.StartsWith("echo", StringComparison.Ordinal)
                    || lower.StartsWith("@echo", StringComparison.Ordinal) || lower.StartsWith("set ", StringComparison.Ordinal) || lower.StartsWith("if ", StringComparison.Ordinal) || lower.StartsWith("goto", StringComparison.Ordinal)
                    || lower.StartsWith("pause", StringComparison.Ordinal) || lower.StartsWith("#", StringComparison.Ordinal)) continue;
                var m = JavaLine.Match(line);
                if (!m.Success) continue;
                string args = m.Groups[1].Value;
                args = args.Replace("%*", "").Replace("\"$@\"", "").Replace("$@", "");
                args = args.Replace("%~dp0", folder.TrimEnd('\\') + "\\");
                // Variables définies dans le script (%ARGS%, !JAR!…) : impossible à reproduire, on lancera le script lui-même
                if (args.IndexOf('%') >= 0 || Regex.IsMatch(args, @"![A-Za-z_]\w*!")) return null;
                return Regex.Replace(args, @"\s+", " ").Trim();
            }
            return null;
        }

        private bool ScriptFallback
        {
            get { return !string.IsNullOrWhiteSpace(Profile.LaunchScript) && GetScriptJavaArgs() == null; }
        }

        // ───────────────────────── Ligne de commande ─────────────────────────

        private string ParamArg(ProfileParameter p)
        {
            if (string.IsNullOrWhiteSpace(p.ArgFormat)) return null;
            string value = GetEffectiveValue(p);
            if (p.Type == "bool")
                return IsTrue(value) ? Expand(p.ArgFormat.Replace("{value}", "true")) : null;
            if (string.IsNullOrWhiteSpace(value)) return null;
            return Expand(p.ArgFormat.Replace("{value}", value));
        }

        public string BuildArguments()
        {
            var normal = new List<string>();
            var end = new List<string>();
            foreach (var p in Profile.Parameters)
            {
                string arg = ParamArg(p);
                if (arg == null) continue;
                if (string.Equals(p.Position, "end", StringComparison.OrdinalIgnoreCase)) end.Add(arg); else normal.Add(arg);
            }

            // Script sans ligne « java » : on lance le script tel quel avec seulement les arguments de fin
            if (ScriptFallback) return Format.JoinArgs(end.Concat(new[] { Settings.ExtraArguments }));

            var parts = new List<string>();
            string baseArgs = Profile.BaseArguments ?? "";
            if (baseArgs.Contains("{params}"))
            {
                string[] halves = baseArgs.Split(new[] { "{params}" }, 2, StringSplitOptions.None);
                parts.Add(Expand(halves[0]));
                parts.AddRange(normal);
                parts.Add(Expand(halves[1]));
            }
            else
            {
                parts.Add(Expand(baseArgs));
                parts.AddRange(normal);
            }
            parts.AddRange(end);
            parts.Add(Games.Workshop.WorkshopManager.ExtraArguments(this));
            parts.Add(Settings.ExtraArguments);
            return Format.JoinArgs(parts);
        }

        /// <summary>Exécutable à lancer, cherché aussi dans les sous-dossiers s'il n'est pas à l'endroit prévu.</summary>
        public string GetExecutable()
        {
            string exe = (ScriptFallback ? Expand(Profile.LaunchScript) : Expand(Profile.Executable)).Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(exe)) return exe;
            bool looksLikePath = exe.IndexOf('\\') >= 0 || exe.IndexOf('/') >= 0 || Path.HasExtension(exe);
            if (!looksLikePath || Path.IsPathRooted(exe)) return exe;
            string full = PathHelper.Resolve(WorkDir, exe);
            if (File.Exists(full)) return exe;
            string found = PathHelper.FindFileRecursive(WorkDir, Path.GetFileName(exe), 4);
            return found ?? exe;
        }

        public string GetCommandLinePreview()
        {
            string exe = GetExecutable();
            if (string.IsNullOrWhiteSpace(exe)) return "(aucun exécutable défini)";
            return "\"" + exe + "\" " + BuildArguments();
        }

        public static bool IsTrue(string v)
        {
            return v != null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("oui", StringComparison.OrdinalIgnoreCase));
        }

        public int? GetPort()
        {
            int port;
            if (!string.IsNullOrWhiteSpace(Profile.PortParameter) && int.TryParse(GetValue(Profile.PortParameter), out port) && port > 0)
                return port;
            if (!string.IsNullOrWhiteSpace(Profile.PortConfigFile) && !string.IsNullOrWhiteSpace(Profile.PortConfigKey))
            {
                string v = ConfigFileHelper.ReadValue(PathHelper.Resolve(WorkDir, Expand(Profile.PortConfigFile)), Profile.PortConfigKey);
                if (int.TryParse(v, out port) && port > 0) return port;
            }
            return Profile.DefaultPort > 0 ? (int?)Profile.DefaultPort : null;
        }

        /// <summary>Fichiers de configuration existants pour ce serveur.</summary>
        public List<string> GetConfigFiles()
        {
            var result = new List<string>();
            foreach (string raw in Profile.ConfigFiles)
            {
                string pattern = Expand(raw);
                try
                {
                    if (pattern.StartsWith("**/", StringComparison.Ordinal) || pattern.StartsWith("**\\", StringComparison.Ordinal))
                    {
                        string name = pattern.Substring(3);
                        result.AddRange(Directory.EnumerateFiles(WorkDir, name, SearchOption.AllDirectories).Take(10));
                    }
                    else
                    {
                        string full = PathHelper.Resolve(WorkDir, pattern);
                        if (File.Exists(full)) result.Add(full);
                    }
                }
                catch { }
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Variables d'environnement ajoutées pour le prochain lancement (ex : port Bedrock de Geyser).</summary>
        public Dictionary<string, string> LaunchEnvironment { get; } = new Dictionary<string, string>();

        public void SaveSettings()
        {
            Settings.Save(Folder);
        }

        // ───────────────────────── Ancien lancement resté en arrière-plan ─────────────────────────

        private void RememberProcess(Process p)
        {
            try
            {
                Settings.RunningPid = p.Id;
                Settings.RunningPidStart = p.StartTime.ToUniversalTime().Ticks;
                SaveSettings();
            }
            catch { }
        }

        private void ForgetProcess()
        {
            if (Settings.RunningPid == 0) return;
            Settings.RunningPid = 0;
            Settings.RunningPidStart = 0;
            try { SaveSettings(); } catch { }
        }

        /// <summary>
        /// Le processus lancé la dernière fois par le launcher, s'il tourne encore (même numéro ET même heure de lancement :
        /// un numéro de processus peut être réutilisé par un tout autre programme).
        /// </summary>
        private Process FindLeftover()
        {
            if (Settings.RunningPid <= 0 || IsProcessAlive) return null;
            try
            {
                var p = Process.GetProcessById(Settings.RunningPid);
                if (p.HasExited) return null;
                long diff = Math.Abs(p.StartTime.ToUniversalTime().Ticks - Settings.RunningPidStart);
                return diff <= TimeSpan.FromSeconds(2).Ticks ? p : null;
            }
            catch { return null; }
        }

        private async Task StopLeftoverAsync()
        {
            var old = FindLeftover();
            if (old == null) { ForgetProcess(); return; }
            Warn("Un ancien lancement de ce serveur tournait encore en arrière-plan (le launcher avait été fermé sans l'arrêter).");
            Info("Arrêt propre de l'ancien lancement (le monde est sauvegardé), puis démarrage…");
            // Windows : Ctrl+C. Linux : SIGTERM, que Java traite comme Ctrl+C (sauvegarde du monde comprise),
            // et qui n'est jamais ignoré, alors que Ctrl+C (SIGINT) l'est pour un programme lancé en arrière-plan par un script.
            try
            {
                if (Os.Windows) ConsoleSignal.SendCtrlC(old.Id);
                else Os.Signal(old.Id, 15);
            }
            catch { }
            var deadline = DateTime.Now.AddSeconds(Math.Max(15, Profile.StopTimeoutSeconds));
            while (DateTime.Now < deadline && !old.HasExited && !stopRequested) await Task.Delay(500);
            if (!old.HasExited)
            {
                Warn("L'ancien lancement ne répond pas : arrêt forcé.");
                ProcessTree.KillTree(old);
                for (int i = 0; i < 20 && !old.HasExited; i++) await Task.Delay(250);
            }
            ForgetProcess();
        }

        /// <summary>
        /// Minecraft : le monde est-il verrouillé par un autre programme (session.lock) ? Retourne son nom, sinon null.
        /// Lancer quand même ferait planter le serveur en boucle.
        /// </summary>
        private string WorldInUseByAnother()
        {
            string level = null;
            try
            {
                level = ConfigFileHelper.ReadValue(Path.Combine(WorkDir, "server.properties"), "level-name");
                if (string.IsNullOrWhiteSpace(level)) level = "world";
                level = level.Trim();
                string lockFile = Path.Combine(WorkDir, level, "session.lock");
                if (!File.Exists(lockFile)) return null;
                using (var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Lock(0, 1);
                    fs.Unlock(0, 1);
                }
                return null;
            }
            catch (IOException) { return level; }
            catch { return null; }
        }

        // ───────────────────────── Console ─────────────────────────

        public List<string> GetLogSnapshot(int maxLines)
        {
            lock (logLock)
            {
                int skip = Math.Max(0, log.Count - maxLines);
                return log.Skip(skip).ToList();
            }
        }

        private void Emit(string text, LineKind kind)
        {
            if (text == null) return;
            lock (logLock)
            {
                log.Add(EncodeKind(kind) + text);
                int max = Math.Max(500, App.MaxConsoleLines);
                if (log.Count > max + 500) log.RemoveRange(0, log.Count - max);
            }
            var handler = LineReceived;
            var any = AnyLine;
            if (handler != null || any != null)
            {
                var line = new ConsoleLine { Server = this, Text = text, Kind = kind };
                SafeEvents.Raise(handler, line);
                SafeEvents.Raise(any, this, line);
            }
        }

        // Messages du launcher dans la console : dans la langue choisie
        public void Info(string text) { Emit("[Launcher] " + Tr.T(text), LineKind.Info); }
        private void Warn(string text) { Emit("[Launcher] " + Tr.T(text), LineKind.Warning); }
        public void WarnPublic(string text) { Warn(text); }

        // ───────── Extensions ─────────
        /// <summary>Appelé juste avant chaque lancement (extensions).</summary>
        public static Func<ServerInstance, Task> ExtensionsBeforeStart;
        /// <summary>Chaque ligne de console, tous serveurs confondus (extensions).</summary>
        public static event Action<ServerInstance, ConsoleLine> AnyLine;
        /// <summary>Fin du processus d'un serveur : code de sortie, et vrai si c'est un plantage (extensions).</summary>
        public static event Action<ServerInstance, int, bool> AnyExited;

        private void RaiseExited(int code, bool crashed)
        {
            SafeEvents.Raise(AnyExited, this, code, crashed);
        }

        // Le type de ligne est stocké dans le 1er caractère du journal, pour garder les couleurs après un changement de serveur
        private static string EncodeKind(LineKind k) { return ((int)k).ToString(); }
        public static LineKind DecodeKind(string line, out string text)
        {
            int k;
            if (line.Length > 0 && int.TryParse(line.Substring(0, 1), out k)) { text = line.Substring(1); return (LineKind)k; }
            text = line;
            return LineKind.Output;
        }

        private void SetState(ServerState s)
        {
            lock (stateLock) State = s;
            SafeEvents.Raise(StateChanged, this);
        }

        // ───────────────────────── Démarrage ─────────────────────────

        /// <summary>Vérifications avant lancement. Retourne des avertissements (vide = tout va bien).</summary>
        public List<string> PreStartWarnings()
        {
            InvalidateCache();
            var warnings = new List<string>();
            int? port = GetPort();
            if (port.HasValue && !Sleeping && PortChecker.IsInUse(port.Value))
                warnings.Add("Le port " + port.Value + " est déjà utilisé par un autre programme.");

            string exe = GetExecutable();
            if (string.IsNullOrWhiteSpace(exe))
                warnings.Add("Aucun exécutable n'est défini (onglet Paramètres).");
            else if (!exe.Equals("java", StringComparison.OrdinalIgnoreCase))
            {
                string full = PathHelper.Resolve(WorkDir, exe);
                if (!File.Exists(full) && !File.Exists(exe))
                    warnings.Add("Exécutable introuvable : " + exe);
            }

            foreach (var p in Profile.Parameters.Where(x => x.Type == "file" && !string.IsNullOrWhiteSpace(x.ArgFormat)))
                if (string.IsNullOrWhiteSpace(GetEffectiveValue(p)))
                    warnings.Add("Aucun fichier trouvé pour « " + p.Label + " ».");

            // Java choisi à la main mais trop ancien pour cette version de Minecraft
            string manual = Profile.UsesJava ? GetManualJava() : null;
            int required = GetRequiredJava();
            if (manual != null && required > 0)
            {
                var known = JavaLocator.GetAll().FirstOrDefault(j => j.Path.Equals(manual, StringComparison.OrdinalIgnoreCase));
                if (known != null && known.Major < required)
                    warnings.Add("Le Java choisi (" + known.Version + ") est trop ancien : il faut Java " + required + ".");
            }
            return warnings;
        }

        public bool NeedsEulaAcceptance()
        {
            if (!Profile.HasEula) return false;
            string eula = Path.Combine(WorkDir, "eula.txt");
            if (!File.Exists(eula)) return false; // le serveur le créera au 1er lancement
            return !File.ReadAllText(eula).Replace(" ", "").ToLowerInvariant().Contains("eula=true");
        }

        public void AcceptEula()
        {
            string eula = Path.Combine(WorkDir, "eula.txt");
            string text = File.Exists(eula) ? File.ReadAllText(eula) : "";
            text = Regex.Replace(text, @"eula\s*=\s*false", "eula=true", RegexOptions.IgnoreCase);
            if (!text.ToLowerInvariant().Contains("eula=true")) text += Environment.NewLine + "eula=true" + Environment.NewLine;
            File.WriteAllText(eula, text);
            Info("EULA acceptée.");
        }

        private int startPending;

        public async Task StartAsync()
        {
            // Un seul démarrage à la fois (double clic, démarrage auto + reprise en main…)
            if (IsActive || Interlocked.Exchange(ref startPending, 1) == 1) return;
            try { await StartCoreAsync(); }
            finally { Interlocked.Exchange(ref startPending, 0); }
        }

        /// <summary>Un ancien lancement de ce serveur tourne encore, sans être relié au launcher.</summary>
        public bool HasLeftover { get { return FindLeftover() != null; } }

        private async Task StartCoreAsync()
        {
            stopRequested = false;
            restartRequested = false;

            if (Settings.UpdateBeforeStart && CanUpdate())
            {
                await UpdateAsync();
                if (stopRequested) return;
            }

            // Un ancien lancement de ce serveur tourne encore (launcher fermé sans l'arrêter) : on l'arrête proprement
            await StopLeftoverAsync();
            if (stopRequested) return;

            // Extensions (pont Bedrock, carte…) : juste avant le lancement
            LaunchEnvironment.Clear();
            var beforeStart = ExtensionsBeforeStart;
            if (beforeStart != null)
            {
                try { await beforeStart(this); }
                catch (Exception ex) { Warn("Extensions : " + ex.Message + " (le serveur démarre quand même)."); }
            }

            // Mods du Workshop / CurseForge : écrits dans la config du jeu juste avant le lancement
            try { await Games.Workshop.WorkshopManager.ApplyAsync(this, Info); }
            catch (Exception ex) { Warn("Mods : " + ex.Message + " (le serveur démarre quand même)."); }
            if (stopRequested) return;

            StartProcess();
        }

        private void StartProcess()
        {
            // Le port doit être libéré par la veille avant que le vrai serveur ne démarre
            StopSleeping();
            idleSince = null;
            string lockedWorld = WorldInUseByAnother();
            if (lockedWorld != null)
            {
                Warn("Le monde « " + lockedWorld + " » est déjà ouvert par un autre programme : le serveur n'a pas été lancé.");
                Warn("C'est presque toujours un ancien lancement de ce serveur resté en arrière-plan (launcher fermé sans l'arrêter).");
                Warn(Os.Windows
                    ? "Ouvre le Gestionnaire des tâches (Ctrl+Maj+Échap), onglet Détails, termine le java.exe qui reste, puis redémarre le serveur. Sinon, redémarre le PC."
                    : "Arrête le java qui reste (« ps aux | grep java » pour trouver son numéro, puis « kill <numéro> »), ou redémarre la machine, puis redémarre le serveur.");
                SetState(ServerState.Stopped);
                return;
            }
            try
            {
                InvalidateCache();
                string exe = GetExecutable();
                string args = BuildArguments();
                if (string.IsNullOrWhiteSpace(exe)) { Warn("Aucun exécutable défini."); SetState(ServerState.Stopped); return; }

                string fullExe = PathHelper.Resolve(WorkDir, exe);
                string fileName = File.Exists(fullExe) ? fullExe : exe; // ex : « java » trouvé dans le PATH

                var psi = new ProcessStartInfo
                {
                    WorkingDirectory = WorkDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                string ext = Path.GetExtension(fileName).ToLowerInvariant();
                isCmdWrapper = Os.Windows ? ext == ".bat" || ext == ".cmd" : ext == ".sh";
                if (Profile.RunsWithWine && !Os.Windows)
                {
                    // Linux : serveur Windows lancé avec Wine (dans un écran virtuel si xvfb est installé)
                    string wine = Os.Wine();
                    if (wine == null)
                    {
                        Warn("Ce jeu n'a pas de serveur Linux : il tourne avec Wine, qui n'est pas installé.");
                        Warn("Pour l'installer : " + Os.WineInstallHint());
                        SetState(ServerState.Stopped);
                        return;
                    }
                    isCmdWrapper = false;
                    string xvfb = Os.Which("xvfb-run");
                    if (xvfb != null)
                    {
                        psi.FileName = xvfb;
                        psi.Arguments = "-a \"" + wine + "\" \"" + fileName + "\" " + args;
                    }
                    else
                    {
                        psi.FileName = wine;
                        psi.Arguments = "\"" + fileName + "\" " + args;
                    }
                    // Un « Windows » à part pour les serveurs, dans les données du launcher
                    string prefix = Path.Combine(AppSettings.AppDataFolder, "wine");
                    Directory.CreateDirectory(prefix);
                    psi.EnvironmentVariables["WINEPREFIX"] = prefix;
                    psi.EnvironmentVariables["WINEARCH"] = "win64";
                    psi.EnvironmentVariables["WINEDEBUG"] = "-all";
                    psi.EnvironmentVariables["WINEDLLOVERRIDES"] = "mscoree,mshtml=";   // pas de fenêtre « installer Mono / Gecko »
                }
                else if (isCmdWrapper && Os.Windows)
                {
                    psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                    psi.Arguments = "/c \"\"" + fileName + "\" " + args + "\"";
                }
                else if (isCmdWrapper)
                {
                    // Linux : script lancé par sh (pas besoin qu'il soit marqué exécutable)
                    psi.FileName = "/bin/sh";
                    psi.Arguments = "\"" + fileName + "\" " + args;
                }
                else
                {
                    psi.FileName = fileName;
                    psi.Arguments = args;
                }

                foreach (var kv in LaunchEnvironment)
                    psi.EnvironmentVariables[kv.Key] = kv.Value;
                foreach (var kv in Profile.EnvironmentVariables)
                    psi.EnvironmentVariables[kv.Key] = Expand(kv.Value);

                // Java : JAVA_HOME et PATH pointent vers le Java choisi (utile aussi pour les scripts .bat)
                if (Profile.UsesJava)
                {
                    string java = ResolveJava();
                    if (Path.IsPathRooted(java) && File.Exists(java))
                    {
                        string bin = Path.GetDirectoryName(java);
                        psi.EnvironmentVariables["JAVA_HOME"] = Path.GetDirectoryName(bin);
                        psi.EnvironmentVariables["PATH"] = bin + Path.PathSeparator + (psi.EnvironmentVariables["PATH"] ?? "");
                    }
                }

                readyRegex = null;
                if (!string.IsNullOrWhiteSpace(Profile.ReadyPattern))
                {
                    try { readyRegex = new Regex(Profile.ReadyPattern, RegexOptions.IgnoreCase); } catch { }
                }
                joinRegex = leaveRegex = null;
                try { if (!string.IsNullOrWhiteSpace(Profile.PlayerJoinPattern)) joinRegex = new Regex(Profile.PlayerJoinPattern); } catch { }
                try { if (!string.IsNullOrWhiteSpace(Profile.PlayerLeavePattern)) leaveRegex = new Regex(Profile.PlayerLeavePattern); } catch { }
                countRegex = null;
                try { if (!string.IsNullOrWhiteSpace(Profile.PlayerCountPattern)) countRegex = new Regex(Profile.PlayerCountPattern); } catch { }
                ClearPlayers();
                lock (statHistory) statHistory.Clear();

                EnsureRconPassword();
                ApplyConfigPatches();
                CloseRcon();
                lastPoll = DateTime.Now;
                Info("Démarrage : " + GetCommandLinePreview());

                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.OutputDataReceived += (s, e) => OnOutput(e.Data, false);
                p.ErrorDataReceived += (s, e) => OnOutput(e.Data, true);
                p.Exited += (s, e) => OnExited(p);

                tickFailures = 0; Tps = null; Mspt = null; SetState(ServerState.Starting);
                p.Start();
                // L'ancien processus (déjà terminé) gardait ses poignées Windows ouvertes à chaque redémarrage
                var previous = process;
                process = p;
                if (previous != null && previous != p) { try { if (previous.HasExited) previous.Dispose(); } catch { } }
                RememberProcess(p);
                ApplyLimits(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                StartTime = DateTime.Now;
                lastCpuSample = DateTime.MinValue;
                childlessSince = null;
                restartWarningSent = false;
                NextScheduledRestart = Settings.ScheduledRestartEnabled ? (DateTime?)DateTime.Now.AddHours(Settings.ScheduledRestartHours) : null;
                NextBackup = Settings.AutoBackupEnabled ? (DateTime?)DateTime.Now.AddMinutes(Settings.AutoBackupMinutes) : null;

                if (readyRegex == null)
                {
                    SetState(ServerState.Running);
                    Notify(NotifyKind.Started, Name + " a démarré");
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Warn("Impossible de lancer le serveur : " + ex.Message);
                if (GetExecutable().Equals("java", StringComparison.OrdinalIgnoreCase))
                    Warn("Java est introuvable. Installe Java ou indique son chemin dans les Paramètres du launcher.");
                SetState(ServerState.Stopped);
            }
            catch (Exception ex)
            {
                Warn("Impossible de lancer le serveur : " + ex.Message);
                SetState(ServerState.Stopped);
            }
        }

        private void OnOutput(string line, bool isError)
        {
            if (line == null) return;
            if (SwallowQuiet(line)) return;
            Emit(line, isError ? LineKind.Error : LineKind.Output);
            // Les codes couleur (ANSI, §) gêneraient la détection
            line = ConsoleText.Strip(line);
            if (State == ServerState.Starting && readyRegex != null && readyRegex.IsMatch(line))
            {
                SetState(ServerState.Running);
                Info("Serveur en ligne.");
                Notify(NotifyKind.Started, Name + " est en ligne");
            }
            DetectPlayers(line);
        }

        // ───────────────────────── Questions discrètes au jeu ─────────────────────────

        private class QuietQuery
        {
            public Regex Match;
            public int Expected;
            public List<string> Lines = new List<string>();
            public DateTime Until;
            public TaskCompletionSource<List<string>> Done = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly List<QuietQuery> quietQueries = new List<QuietQuery>();
        private readonly object stdinLock = new object();

        /// <summary>
        /// Envoie une commande au jeu sans l'afficher, et récupère les lignes de réponse qui correspondent à <paramref name="match"/>
        /// (elles ne sont pas montrées dans la console). Retourne les lignes reçues avant le délai, sans les codes couleur.
        /// </summary>
        public async Task<List<string>> QueryQuietAsync(string command, Regex match, int expectedLines, int timeoutMs = 2000)
        {
            var p = process;
            if (p == null || !IsProcessAlive || (Profile.Rcon != null && Profile.Rcon.UseForCommands)) return new List<string>();
            var q = new QuietQuery { Match = match, Expected = Math.Max(1, expectedLines), Until = DateTime.Now.AddMilliseconds(timeoutMs) };
            lock (quietQueries) quietQueries.Add(q);
            try
            {
                lock (stdinLock) { p.StandardInput.WriteLine(command); p.StandardInput.Flush(); }
                var finished = await Task.WhenAny(q.Done.Task, Task.Delay(timeoutMs));
                lock (q.Lines) return q.Lines.ToList();
            }
            catch { lock (q.Lines) return q.Lines.ToList(); }
            finally { lock (quietQueries) quietQueries.Remove(q); }
        }

        private bool SwallowQuiet(string raw)
        {
            if (quietQueries.Count == 0) return false;
            string clean = ConsoleText.Strip(raw);
            lock (quietQueries)
            {
                foreach (var q in quietQueries)
                {
                    if (DateTime.Now > q.Until || !q.Match.IsMatch(clean)) continue;
                    lock (q.Lines)
                    {
                        q.Lines.Add(clean);
                        if (q.Lines.Count >= q.Expected) q.Done.TrySetResult(q.Lines);
                    }
                    return true;
                }
            }
            return false;
        }

        // ───────────────────────── TPS (Minecraft Java) ─────────────────────────

        /// <summary>Ticks par seconde (20 = parfait), mis à jour toutes les 10 s quand le serveur tourne. null si inconnu.</summary>
        public double? Tps { get; private set; }
        /// <summary>Temps moyen d'un tick en millisecondes (au-delà de 50 ms, le serveur rame).</summary>
        public double? Mspt { get; private set; }
        private DateTime tickAt;
        private int tickPollCount;
        private bool tickBusy;
        private int tickFailures;

        /// <summary>Le TPS s'il a moins de 30 secondes.</summary>
        public double? TpsFresh { get { return (DateTime.Now - tickAt).TotalSeconds < 30 ? Tps : null; } }
        public double? MsptFresh { get { return (DateTime.Now - tickAt).TotalSeconds < 30 ? Mspt : null; } }

        private static readonly Regex TickQueryLines = new Regex(@"(The game is (running normally|frozen|sprinting)|Game is (frozen|sprinting)|Target tick rate: |Average time per tick: |Percentiles: P50: |" + UnknownCommand + ")");
        private static readonly Regex TickAverage = new Regex(@"Average time per tick: (\d+(?:[.,]\d+)?)\s*ms");
        private static readonly Regex TickTarget = new Regex(@"Target tick rate: (\d+(?:[.,]\d+)?)");
        private static readonly Regex PaperTpsLine = new Regex(@"TPS from last 1m, 5m, 15m: \*?(\d+(?:[.,]\d+)?)");
        private static readonly Regex PaperTpsReply = new Regex(@"(TPS from last 1m, 5m, 15m: |" + UnknownCommand + ")");
        /// <summary>Réponses « commande inconnue » : avalées aussi, pour ne pas remplir la console toutes les 10 s.</summary>
        private const string UnknownCommand = @"Unknown or incomplete command|Unknown command|Incorrect argument for command|<--\[HERE\]|Unknown command\. Type";

        private static double ParseNum(string v)
        {
            double d;
            return double.TryParse(v.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) ? d : 0;
        }

        /// <summary>
        /// Demande le TPS au jeu sans rien afficher : « tick query » (Minecraft 1.20.3 et plus, tous les serveurs),
        /// sinon « tps » (Paper, Purpur, Spigot).
        /// </summary>
        private async Task PollTickAsync()
        {
            if (tickBusy || tickFailures >= 6 || !Profile.UsesJava || !string.Equals(Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase)) return;
            tickBusy = true;
            try
            {
                var info = GetMinecraftInfo();
                string version = info != null ? info.Version : null;
                string loader = info != null ? (info.Loader ?? "") : "";
                bool modern = version != null && ServerUpdater.Compare(version, "1.20.3") >= 0;
                bool paper = loader.IndexOf("Paper", StringComparison.OrdinalIgnoreCase) >= 0 || loader.IndexOf("Purpur", StringComparison.OrdinalIgnoreCase) >= 0
                    || loader.IndexOf("Spigot", StringComparison.OrdinalIgnoreCase) >= 0 || loader.IndexOf("Folia", StringComparison.OrdinalIgnoreCase) >= 0;
                if (loader.IndexOf("Velocity", StringComparison.OrdinalIgnoreCase) >= 0 || loader.IndexOf("Bungee", StringComparison.OrdinalIgnoreCase) >= 0) { tickFailures = 99; return; }

                if (paper)
                {
                    var lines = await QueryQuietAsync("tps", PaperTpsReply, 1);
                    var m = lines.Select(l => PaperTpsLine.Match(l)).FirstOrDefault(x => x.Success);
                    if (m != null)
                    {
                        Tps = Math.Min(20, ParseNum(m.Groups[1].Value));
                        Mspt = null;
                        if (modern)
                        {
                            var t = await QueryQuietAsync("tick query", TickQueryLines, 4);
                            var avg = t.Select(l => TickAverage.Match(l)).FirstOrDefault(x => x.Success);
                            if (avg != null) Mspt = ParseNum(avg.Groups[1].Value);
                        }
                        tickAt = DateTime.Now;
                        tickFailures = 0;
                        return;
                    }
                }
                else if (modern)
                {
                    var t = await QueryQuietAsync("tick query", TickQueryLines, 4);
                    var avg = t.Select(l => TickAverage.Match(l)).FirstOrDefault(x => x.Success);
                    if (avg != null)
                    {
                        double ms = ParseNum(avg.Groups[1].Value);
                        var target = t.Select(l => TickTarget.Match(l)).FirstOrDefault(x => x.Success);
                        double rate = target != null ? ParseNum(target.Groups[1].Value) : 20;
                        if (rate <= 0) rate = 20;
                        Mspt = ms;
                        Tps = ms <= 0 ? rate : Math.Min(rate, 1000.0 / ms);
                        tickAt = DateTime.Now;
                        tickFailures = 0;
                        return;
                    }
                }
                tickFailures++;
            }
            catch { tickFailures++; }
            finally { tickBusy = false; }
        }

        // ───────────────────────── Limites de ressources ─────────────────────────

        private ProcessLimits limits;

        /// <summary>Les limites demandées n'ont pas pu être posées au dernier démarrage (null si tout va bien).</summary>
        public string LimitsError { get; private set; }
        /// <summary>Des limites sont actives sur le serveur en cours.</summary>
        public bool LimitsActive { get { return limits != null && IsProcessAlive; } }

        private void ApplyLimits(Process p)
        {
            if (limits != null) { limits.Dispose(); limits = null; }
            LimitsError = null;
            int cpu = Settings.CpuLimitPercent, mem = Settings.MemoryLimitMb;
            if (cpu <= 0 && mem <= 0) return;
            string error;
            limits = ProcessLimits.Apply(Name, p, cpu, mem, out error);
            if (limits == null)
            {
                LimitsError = error;
                Warn("Limites non appliquées : " + error + ". Le serveur tourne sans limite.");
                return;
            }
            var parts = new List<string>();
            if (cpu > 0) parts.Add(cpu + " % du processeur");
            if (mem > 0) parts.Add(mem + " Mo de mémoire");
            Info("Limites : " + string.Join(", ", parts) + ".");
            int ram = RamMaxMb();
            if (mem > 0 && ram > 0 && ram > mem * 0.8)
                Warn("La RAM maximale de Java (" + ram + " Mo) est trop proche de la limite de mémoire (" + mem + " Mo) : le serveur risque d'être coupé. Garde au moins 25 % de marge.");
            // Les scripts (.bat, .sh) lancent Java un peu après : on l'ajoute au groupe dès qu'il apparaît
            var l = limits;
            foreach (int delay in new[] { 1500, 5000, 15000 })
                Task.Delay(delay).ContinueWith(t => { if (limits == l && p == process && IsProcessAlive) l.AddTree(p.Id); });
        }

        /// <summary>RAM maximale donnée à Java (-Xmx), en Mo (0 = inconnue).</summary>
        private int RamMaxMb()
        {
            int v;
            return int.TryParse(GetValue("RamMax"), out v) ? v : 0;
        }

        private void OnExited(Process p)
        {
            if (p != process) return;
            if (limits != null) { limits.Dispose(); limits = null; }
            int code = 0;
            try { code = p.ExitCode; } catch { }
            ForgetProcess();
            StartTime = null;
            CpuPercent = 0;
            RamBytes = 0;
            ClearPlayers();
            CloseRcon();
            NextScheduledRestart = null;
            NextBackup = null;

            if (restartRequested)
            {
                restartRequested = false;
                stopRequested = false;
                Info("Serveur arrêté, redémarrage…");
                RaiseExited(code, false);
                SetState(ServerState.Stopped);
                Task.Delay(2000).ContinueWith(t => { if (!stopRequested && !IsProcessAlive) StartProcess(); });
                return;
            }

            if (stopRequested)
            {
                Info("Serveur arrêté (code " + code + ").");
                RaiseExited(code, false);
                SetState(ServerState.Stopped);
                Notify(NotifyKind.Stopped, Name + " est arrêté");
                return;
            }

            Warn("Le serveur s'est arrêté de façon inattendue (code " + code + ").");
            RaiseExited(code, true);
            SetState(ServerState.Crashed);
            bool autoRestart = Settings.AutoRestartOnCrash && !SuppressAutoRestart;
            Notify(NotifyKind.Crashed, Name + " a crashé (code " + code + ")" + (autoRestart ? ", redémarrage automatique…" : ""));

            if (autoRestart)
            {
                lock (crashTimes)
                {
                    crashTimes.RemoveAll(t => (DateTime.Now - t).TotalMinutes > 10);
                    crashTimes.Add(DateTime.Now);
                    if (crashTimes.Count > 3)
                    {
                        Warn("Trop de crashs en 10 minutes : redémarrage automatique désactivé pour cette fois.");
                        return;
                    }
                }
                Info("Redémarrage automatique dans 5 secondes…");
                Task.Delay(5000).ContinueWith(t =>
                {
                    if (State == ServerState.Crashed && !stopRequested) StartProcess();
                });
            }
        }

        // ───────────────────────── Arrêt ─────────────────────────

        public void SendCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return;
            if (!IsProcessAlive) { Warn("Le serveur n'est pas lancé."); return; }
            if (Profile.Rcon != null && Profile.Rcon.UseForCommands)
            {
                var ignored = SendRconAsync(command, true);
                return;
            }
            try
            {
                Emit("> " + command, LineKind.Command);
                // Même verrou que les questions discrètes (TPS) : deux commandes ne doivent jamais se mélanger
                lock (stdinLock) { process.StandardInput.WriteLine(command); process.StandardInput.Flush(); }
            }
            catch (Exception ex)
            {
                Warn("Impossible d'envoyer la commande : " + ex.Message);
            }
        }

        public void Say(string message)
        {
            if (string.IsNullOrWhiteSpace(Profile.SayCommand) || !IsProcessAlive) return;
            SendCommand(Profile.SayCommand.Replace("{message}", message));
        }

        public void Stop()
        {
            if (!IsProcessAlive)
            {
                // Arrêt demandé pendant une mise à jour ou un redémarrage auto en attente
                stopRequested = true;
                if (State == ServerState.Crashed || State == ServerState.Starting) SetState(ServerState.Stopped);
                return;
            }
            if (State == ServerState.Stopping) return;

            stopRequested = true;
            SetState(ServerState.Stopping);
            Info("Arrêt du serveur…");

            Process p = process;
            string method = (Profile.StopMethod ?? "stdin").ToLowerInvariant();
            Task.Run(async () =>
            {
                if (method == "stdin" && !string.IsNullOrWhiteSpace(Profile.StopCommand))
                {
                    foreach (string cmd in Profile.StopCommand.Split('\n'))
                    {
                        SendCommand(cmd.Trim());
                        await Task.Delay(500);
                    }
                }
                else if (method == "rcon" && Profile.Rcon != null && !string.IsNullOrWhiteSpace(Profile.StopCommand))
                {
                    bool ok = true;
                    foreach (string cmd in Profile.StopCommand.Split('\n'))
                    {
                        if (await SendRconAsync(cmd.Trim(), true) == null) { ok = false; break; }
                        await Task.Delay(1000);
                    }
                    if (!ok)
                    {
                        Warn("RCON indisponible : arrêt par Ctrl+C à la place.");
                        if (!ConsoleSignal.SendCtrlC(p.Id)) Warn("Le Ctrl+C n'a pas pu être envoyé.");
                    }
                }
                else if (method == "ctrlc" || method == "rcon")
                {
                    int pid = p.Id;
                    if (Profile.RunsWithWine && !Os.Windows) SendCtrlCToWineGame(p);
                    else if (!ConsoleSignal.SendCtrlC(pid)) Warn("Le Ctrl+C n'a pas pu être envoyé.");
                }
                else
                {
                    ProcessTree.KillTree(p);
                    return;
                }

                DateTime deadline = DateTime.Now.AddSeconds(Profile.StopTimeoutSeconds);
                while (DateTime.Now < deadline)
                {
                    await Task.Delay(1000);
                    bool alive;
                    try { alive = !p.HasExited; } catch { alive = false; }
                    if (!alive) return;

                    // Un .bat peut rester bloqué (« pause », « Terminer le programme de commandes ? ») alors que le jeu est fermé
                    if (isCmdWrapper)
                    {
                        var tree = ProcessTree.GetTree(p.Id, ProcessTree.SnapshotChildren());
                        if (tree.Count <= WrapperAlone) // cmd.exe (+ éventuellement conhost.exe), ou sh seul sous Linux
                        {
                            ProcessTree.KillTree(p);
                            return;
                        }
                    }
                }

                bool stillAlive;
                try { stillAlive = !p.HasExited; } catch { stillAlive = false; }
                if (stillAlive)
                {
                    Warn("Le serveur ne répond pas après " + Profile.StopTimeoutSeconds + " s : arrêt forcé.");
                    ProcessTree.KillTree(p);
                }
            });
        }

        public void Restart()
        {
            if (!IsProcessAlive)
            {
                var ignored = StartAsync();
                return;
            }
            restartRequested = true;
            Stop();
        }

        public void Kill()
        {
            stopRequested = true;
            restartRequested = false;
            if (!IsProcessAlive)
            {
                if (State != ServerState.Updating) SetState(ServerState.Stopped);
                return;
            }
            Warn("Arrêt forcé (kill).");
            ProcessTree.KillTree(process);
        }

        // ───────────────────────── Stats & tâches planifiées ─────────────────────────

        /// <summary>Appelé en arrière-plan toutes les 2 secondes avec la liste des processus du PC.</summary>
        public void UpdateStats(Dictionary<int, List<int>> children)
        {
            var p = process;
            if (p == null || !IsProcessAlive || State == ServerState.Updating) { CpuPercent = 0; RamBytes = 0; return; }

            List<int> tree;
            try { tree = ProcessTree.GetTree(p.Id, children); } catch { return; }

            long ram = 0;
            TimeSpan cpu = TimeSpan.Zero;
            foreach (int pid in tree)
            {
                try
                {
                    using (var proc = Process.GetProcessById(pid))
                    {
                        ram += proc.WorkingSet64;
                        cpu += proc.TotalProcessorTime;
                    }
                }
                catch { }
            }

            DateTime now = DateTime.Now;
            if (lastCpuSample != DateTime.MinValue)
            {
                double elapsed = (now - lastCpuSample).TotalMilliseconds;
                double used = (cpu - lastCpuTime).TotalMilliseconds;
                if (elapsed > 0) CpuPercent = Math.Max(0, Math.Min(100, used / (elapsed * Environment.ProcessorCount) * 100));
            }
            lastCpuSample = now;
            lastCpuTime = cpu;
            RamBytes = ram;
            // TPS : demandé au jeu toutes les 10 secondes
            if (State == ServerState.Running && ++tickPollCount % 5 == 1) { var ignored = PollTickAsync(); }
            lock (statHistory)
            {
                statHistory.Add(new StatSample { Cpu = CpuPercent, Ram = ram, Tps = TpsFresh });
                if (statHistory.Count > StatHistorySize) statHistory.RemoveAt(0);
            }

            // .bat resté ouvert alors que le jeu a planté (ex : « pause » de Project Zomboid)
            if (isCmdWrapper && !stopRequested && (State == ServerState.Running || State == ServerState.Starting))
            {
                if (tree.Count <= WrapperAlone && (now - (StartTime ?? now)).TotalSeconds > 20)
                {
                    if (childlessSince == null) childlessSince = now;
                    else if ((now - childlessSince.Value).TotalSeconds > 10)
                    {
                        childlessSince = null;
                        Warn("Le jeu s'est fermé mais le script .bat est resté ouvert : fermeture du script.");
                        ProcessTree.KillTree(p);
                    }
                }
                else childlessSince = null;
            }
        }

        /// <summary>Recalcule les prochaines échéances après un changement de réglage.</summary>
        // ───────────────────────── Veille / activité ─────────────────────────

        private DateTime? idleSince;
        private SleepListener sleeper;
        private readonly object sleepLock = new object();
        private DateTime nextSleepAttempt = DateTime.MinValue;
        private string sleepError;

        /// <summary>Le réveil à la connexion est possible (serveurs Minecraft Java).</summary>
        public bool CanWake
        {
            get { return Profile.UsesJava && string.Equals(Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>Le serveur est arrêté mais attend une connexion pour se réveiller.</summary>
        public bool Sleeping { get { var sl = sleeper; return sl != null && sl.Running; } }

        /// <summary>Heure de l'arrêt automatique si personne ne se connecte d'ici là.</summary>
        public DateTime? IdleStopAt
        {
            get { var i = idleSince; return i.HasValue && Settings.IdleStopEnabled ? (DateTime?)i.Value.AddMinutes(Settings.IdleStopMinutes) : null; }
        }

        /// <summary>Pourquoi la veille ne marche pas (port occupé…), sinon null.</summary>
        public string SleepError { get { return sleepError; } }

        /// <summary>Appelé régulièrement : met en veille ou réveille l'écoute selon l'état du serveur.</summary>
        public void UpdateSleep()
        {
            bool changed = false;
            lock (sleepLock)
            {
                bool want = Settings.WakeOnConnect && CanWake && State == ServerState.Stopped && !IsProcessAlive && !wakePending;
                if (!want && sleeper == null) { sleepError = null; return; }
                int port = GetPort() ?? 25565;
                if (sleeper != null && (!want || sleeper.Port != port))
                {
                    sleeper.Stop();
                    sleeper = null;
                    changed = true;
                }
                if (!want) sleepError = null;
                if (want && sleeper == null && DateTime.Now >= nextSleepAttempt)
                {
                    try
                    {
                        var sl = new SleepListener(port, SleepMotd, SleepFavicon, OnWakeRequest);
                        sl.Start();
                        sleeper = sl;
                        sleepError = null;
                        changed = true;
                        Info("En veille : le serveur se réveillera dès qu'un joueur se connectera (port " + port + ").");
                    }
                    catch (Exception ex)
                    {
                        nextSleepAttempt = DateTime.Now.AddSeconds(30);
                        string err = "Veille impossible : le port " + port + " est déjà utilisé par un autre programme.";
                        if (!(ex is System.Net.Sockets.SocketException)) err = "Veille impossible : " + ex.Message;
                        if (err != sleepError) Warn(err + " Nouvel essai toutes les 30 secondes.");
                        sleepError = err;
                    }
                }
            }
            if (changed) SafeEvents.Raise(StateChanged, this);
        }

        public void StopSleeping()
        {
            bool changed = false;
            lock (sleepLock)
            {
                if (sleeper != null) { sleeper.Stop(); sleeper = null; changed = true; }
                // Pas de nouvelle mise en veille pendant le démarrage
                nextSleepAttempt = DateTime.Now.AddSeconds(5);
            }
            if (changed) SafeEvents.Raise(StateChanged, this);
        }

        private string SleepMotd()
        {
            string motd = ConfigFileHelper.ReadValue(Path.Combine(WorkDir, "server.properties"), "motd");
            if (string.IsNullOrWhiteSpace(motd)) motd = Name;
            motd = System.Text.RegularExpressions.Regex.Replace(motd.Replace("\\u00A7", "§").Replace("\u00A7", "§"), @"\\(.)", "$1");
            return motd + "\n§e☾ En veille §7- connecte-toi pour le réveiller";
        }

        private string SleepFavicon()
        {
            string icon = Path.Combine(WorkDir, "server-icon.png");
            if (!File.Exists(icon) || new FileInfo(icon).Length > 64 * 1024) return null;
            return "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(icon));
        }

        /// <summary>
        /// Linux + Wine : le Ctrl+C va au processus du jeu (le .exe), pas à xvfb-run ni à l'écran virtuel.
        /// Wine le transmet au jeu comme un vrai Ctrl+C de Windows.
        /// </summary>
        private void SendCtrlCToWineGame(Process root)
        {
            string exeName = Path.GetFileName(Profile.Executable ?? "").ToLowerInvariant();
            bool sent = false;
            foreach (int pid in ProcessTree.GetTree(root.Id, ProcessTree.SnapshotChildren()))
            {
                string cmd;
                try { cmd = File.ReadAllText("/proc/" + pid + "/cmdline").Replace('\0', ' ').ToLowerInvariant(); }
                catch { continue; }
                if (exeName.Length > 0 && cmd.Contains(exeName) && !cmd.Contains("xvfb-run") && Os.Signal(pid, 2)) sent = true;
            }
            if (!sent && !ConsoleSignal.SendCtrlC(root.Id)) Warn("Le Ctrl+C n'a pas pu être envoyé.");
        }

        private volatile bool wakePending;

        private WakeDecision OnWakeRequest(string player)
        {
            if (wakePending || State != ServerState.Stopped || IsProcessAlive)
                return new WakeDecision { Message = "§eLe serveur démarre déjà.\n§7Reviens dans quelques secondes !" };
            if (Profile.HasEula && NeedsEulaAcceptance())
                return new WakeDecision { Message = "§cLe serveur ne peut pas se réveiller tout seul.\n§7L'EULA de Minecraft doit d'abord être acceptée dans le launcher." };
            int java = MissingJavaVersion();
            if (java > 0)
                return new WakeDecision { Message = "§cLe serveur ne peut pas se réveiller tout seul.\n§7Java " + java + " doit d'abord être installé dans le launcher." };

            wakePending = true;
            Info("Réveil demandé par " + player + ".");
            Notify(NotifyKind.Info, player + " a réveillé " + Name);
            // Plus aucune nouvelle connexion sur la veille ; le démarrage attend que ce joueur soit déconnecté
            StopSleeping();
            return new WakeDecision
            {
                Message = "§a" + Name + " se réveille !\n§7Reviens dans environ 30 secondes.",
                Wake = () => Task.Run(async () =>
                {
                    await Task.Delay(300);
                    try { await StartAsync(); }
                    catch (Exception ex) { Warn("Réveil impossible : " + ex.Message); }
                    finally { wakePending = false; }
                }),
            };
        }

        public void ResetSchedules()
        {
            NextScheduledRestart = null;
            NextBackup = null;
            restartWarningSent = false;
        }

        /// <summary>Appelé chaque seconde par l'interface.</summary>
        public void Tick()
        {
            DateTime now = DateTime.Now;
            if (State != ServerState.Running) { idleSince = null; return; }

            // Arrêt automatique quand personne n'est connecté
            if (Settings.IdleStopEnabled && TracksPlayers)
            {
                if (GetPlayerCount() > 0) idleSince = null;
                else
                {
                    if (idleSince == null) idleSince = now;
                    if ((now - idleSince.Value).TotalMinutes >= Settings.IdleStopMinutes)
                    {
                        idleSince = null;
                        Info("Personne n'est connecté depuis " + Settings.IdleStopMinutes + " min : arrêt automatique" +
                             (Settings.WakeOnConnect && CanWake ? ". Le serveur passe en veille et se réveillera à la prochaine connexion." : "."));
                        Stop();
                        return;
                    }
                }
            }
            else idleSince = null;

            // Liste des joueurs via RCON
            if (Profile.Rcon != null && !string.IsNullOrWhiteSpace(Profile.Rcon.PlayerListCommand)
                && (now - lastPoll).TotalSeconds >= Profile.Rcon.PollSeconds)
            {
                lastPoll = now;
                var ignoredPoll = PollPlayersAsync();
            }

            // Redémarrage programmé
            if (Settings.ScheduledRestartEnabled)
            {
                if (NextScheduledRestart == null) NextScheduledRestart = now.AddHours(Settings.ScheduledRestartHours);
                if (!restartWarningSent && now >= NextScheduledRestart.Value.AddMinutes(-1))
                {
                    restartWarningSent = true;
                    Say("Redemarrage automatique du serveur dans 1 minute.");
                    Info("Redémarrage programmé dans 1 minute.");
                }
                if (now >= NextScheduledRestart.Value)
                {
                    NextScheduledRestart = null;
                    Info("Redémarrage programmé.");
                    Restart();
                    return;
                }
            }
            else NextScheduledRestart = null;

            // Sauvegarde automatique
            if (Settings.AutoBackupEnabled)
            {
                if (NextBackup == null) NextBackup = now.AddMinutes(Settings.AutoBackupMinutes);
                if (now >= NextBackup.Value && !BackupInProgress)
                {
                    NextBackup = now.AddMinutes(Settings.AutoBackupMinutes);
                    var ignored = BackupAsync();
                }
            }
            else NextBackup = null;
        }

        // ───────────────────────── Sauvegardes ─────────────────────────

        public async Task BackupAsync()
        {
            if (BackupInProgress) return;
            BackupInProgress = true;
            try
            {
                Info("Sauvegarde en cours…");
                if (IsProcessAlive && !string.IsNullOrWhiteSpace(Profile.SaveCommand))
                {
                    SendCommand(Profile.SaveCommand);
                    await Task.Delay(5000);
                }
                var paths = Profile.BackupPaths.Select(b => PathHelper.Resolve(WorkDir, Expand(b))).ToList();
                string dest = BackupFolder;
                int keep = Settings.BackupKeepCount;
                string zip = await Task.Run(() => BackupManager.CreateBackup(paths.Count == 0 ? Folder : WorkDir, paths, dest, keep, Info));
                LastBackup = DateTime.Now;
                // Copie vers les destinations externes (Google Drive, dossier partagé…)
                var h = BackupCreated;
                if (h != null && zip != null) { try { h(this, zip); } catch { } }
            }
            catch (Exception ex)
            {
                Warn("Échec de la sauvegarde : " + ex.Message);
            }
            finally
            {
                BackupInProgress = false;
            }
        }

        /// <summary>Une sauvegarde vient d'être créée (serveur, chemin du zip).</summary>
        public event Action<ServerInstance, string> BackupCreated;

        public List<FileInfo> ListBackups()
        {
            try
            {
                if (!Directory.Exists(BackupFolder)) return new List<FileInfo>();
                return new DirectoryInfo(BackupFolder).GetFiles("*.zip").OrderByDescending(f => f.CreationTime).ToList();
            }
            catch { return new List<FileInfo>(); }
        }

        /// <summary>Restaure une sauvegarde (le serveur doit être arrêté). Une sauvegarde de l'état actuel est faite avant.</summary>
        public async Task RestoreBackupAsync(string zipPath)
        {
            if (IsProcessAlive) { Warn("Arrête le serveur avant de restaurer une sauvegarde."); return; }
            if (BackupInProgress) return;
            BackupInProgress = true;
            try
            {
                var paths = Profile.BackupPaths.Select(b => PathHelper.Resolve(WorkDir, Expand(b))).ToList();
                string root = paths.Count == 0 ? Folder : WorkDir;
                string dest = BackupFolder;
                int keep = Settings.BackupKeepCount + 1;

                Info("Sauvegarde de sécurité de l'état actuel avant restauration…");
                await Task.Run(() => BackupManager.CreateBackup(root, paths, dest, keep, Info));

                Info("Restauration de " + Path.GetFileName(zipPath) + "…");
                var mapping = BackupManager.BuildMapping(root, paths);
                await Task.Run(() => BackupManager.Restore(zipPath, mapping, paths.Count > 0, Info));
                Info("Restauration terminée.");
            }
            catch (Exception ex)
            {
                Warn("Échec de la restauration : " + ex.Message);
            }
            finally
            {
                BackupInProgress = false;
            }
        }

        // ───────────────────────── Mise à jour SteamCMD ─────────────────────────

        public bool CanUpdate()
        {
            return !string.IsNullOrWhiteSpace(Profile.SteamAppId);
        }

        /// <summary>Met à jour le serveur via SteamCMD (téléchargé automatiquement s'il manque).</summary>
        public async Task UpdateAsync()
        {
            if (IsProcessAlive) { Warn("Arrête le serveur avant de le mettre à jour."); return; }
            if (string.IsNullOrWhiteSpace(Profile.SteamAppId)) { Warn("Ce jeu n'a pas d'identifiant Steam (SteamAppId) dans son profil."); return; }

            SetState(ServerState.Updating);
            try
            {
                string steamCmd = await GameInstaller.EnsureSteamCmdAsync(App, Info);
                Info(string.IsNullOrEmpty(Settings.SteamBranch)
                    ? "Mise à jour via SteamCMD (app " + Profile.SteamAppId + ")…"
                    : "Mise à jour via SteamCMD (app " + Profile.SteamAppId + ", branche bêta « " + Settings.SteamBranch + " »)…");
                int lastStep = -1;
                bool ok = await GameInstaller.InstallSteamAppAsync(steamCmd, Profile.SteamAppId, WorkDir,
                    line =>
                    {
                        // Évite d'inonder la console avec chaque pourcentage
                        var m = Regex.Match(line, @": ([\d.]+) %$");
                        if (m.Success)
                        {
                            int step = (int)(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) / 10);
                            if (step == lastStep) return;
                            lastStep = step;
                        }
                        Emit(line, LineKind.Output);
                    }, null, Profile.RunsWithWine, Settings.SteamBranch);
                Info(ok ? "Mise à jour terminée." : "SteamCMD a terminé sans confirmer la mise à jour (voir les messages ci-dessus).");
            }
            catch (Exception ex)
            {
                Warn("Échec de la mise à jour : " + ex.Message);
            }
            SetState(ServerState.Stopped);
        }

        public static string StateText(ServerState s)
        {
            switch (s)
            {
                case ServerState.Starting: return "Démarrage…";
                case ServerState.Running: return "En ligne";
                case ServerState.Stopping: return "Arrêt…";
                case ServerState.Crashed: return "Crash";
                case ServerState.Updating: return "Mise à jour…";
                default: return "Arrêté";
            }
        }
    }
}
