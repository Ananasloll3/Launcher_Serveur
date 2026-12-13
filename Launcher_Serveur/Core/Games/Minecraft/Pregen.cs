using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Servers;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Prégénération enregistrée dans les réglages du serveur (elle survit aux redémarrages).</summary>
    public class PregenSettings
    {
        /// <summary>Une prégénération est en cours (même en pause ou serveur arrêté).</summary>
        public bool Active { get; set; }
        /// <summary>À lancer dès que le serveur sera en ligne.</summary>
        public bool PendingStart { get; set; }
        public string Dimension { get; set; } = "overworld";
        public int Radius { get; set; } = 2000;
        public int CenterX { get; set; }
        public int CenterZ { get; set; }
        /// <summary>Centrer sur le point d'apparition du monde (sinon CenterX/CenterZ).</summary>
        public bool UseSpawn { get; set; } = true;
        public bool OnlyWhenEmpty { get; set; } = true;
        /// <summary>Mise en pause par l'utilisateur (ne reprend pas toute seule).</summary>
        public bool PausedByUser { get; set; }
        public double Percent { get; set; }
        public long Processed { get; set; }
        public bool Done { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
        public string Error { get; set; }
        /// <summary>Nom du monde pour Chunky, quand celui deviné n'existait pas.</summary>
        public string World { get; set; }
    }

    public class PregenVm
    {
        public bool Supported { get; set; }
        public string Reason { get; set; }
        public bool Installed { get; set; }
        /// <summary>Chunky vient d'être installé : il faut redémarrer le serveur pour qu'il soit chargé.</summary>
        public bool NeedsRestart { get; set; }
        public bool ServerRunning { get; set; }
        public int Players { get; set; }
        /// <summary>« idle », « waiting-start », « running », « waiting-empty », « paused », « stopped », « done ».</summary>
        public string Status { get; set; }
        public PregenSettings Settings { get; set; }
        public string Eta { get; set; }
        public double Rate { get; set; }
        public long TotalChunks { get; set; }
        public List<string> Dimensions { get; set; } = new List<string>();
    }

    public class PregenRequestVm
    {
        public string Dimension { get; set; }
        public int Radius { get; set; }
        public int CenterX { get; set; }
        public int CenterZ { get; set; }
        public bool UseSpawn { get; set; }
        public bool OnlyWhenEmpty { get; set; }
    }

    /// <summary>
    /// Prégénération du monde avec Chunky (plugin/mod libre très utilisé) : le launcher l'installe, lui envoie
    /// les commandes, suit sa progression dans la console, et le met en pause dès qu'un joueur se connecte
    /// (puis reprend quand le serveur est de nouveau vide).
    /// </summary>
    public class PregenManager
    {
        public const string ChunkyProjectId = "fALzjamp";
        public const int MaxRadius = 50000;

        private readonly HashSet<ServerInstance> hooked = new HashSet<ServerInstance>();
        private readonly Dictionary<ServerInstance, Live> live = new Dictionary<ServerInstance, Live>();

        /// <summary>Ce qui n'est pas enregistré (vitesse, temps restant, état du moment).</summary>
        private class Live
        {
            public bool Running;
            public bool WaitingEmpty;
            public bool NeedsRestart;
            public string Eta;
            public double Rate;
            public DateTime LastSave;
        }

        public PregenManager(ServerManager manager)
        {
            manager.InstanceAdded += Hook;
            foreach (var s in manager.Servers) Hook(s);
        }

        private Live L(ServerInstance s)
        {
            lock (live)
            {
                Live l;
                if (!live.TryGetValue(s, out l)) live[s] = l = new Live();
                return l;
            }
        }

        private void Hook(ServerInstance s)
        {
            lock (hooked) if (!hooked.Add(s)) return;
            s.LineReceived += OnLine;
            s.PlayersChanged += OnPlayers;
            s.Notification += OnNotification;
            s.StateChanged += OnState;
        }

        // ───────────────────────── État ─────────────────────────

        public static string Unsupported(ServerInstance s)
        {
            var ctx = ModManager.GetContext(s);
            if (ctx.LoaderName == "Vanilla")
                return "Ce serveur est en Vanilla : la prégénération utilise Chunky, qui a besoin de Paper ou Purpur (plugins), ou de Fabric, Forge ou NeoForge (mods).";
            if (!ctx.Supported) return ctx.Reason ?? "La prégénération est faite pour les serveurs Minecraft Java.";
            if (ctx.LoaderName == "Velocity" || ctx.LoaderName == "BungeeCord")
                return "Ce serveur est un proxy : la prégénération se fait sur les serveurs de jeu derrière lui.";
            return null;
        }

        private static string ChunkyFile(ServerInstance s)
        {
            var ctx = ModManager.GetContext(s);
            if (!ctx.Supported) return null;
            string folder = Path.Combine(s.WorkDir, ctx.FolderName);
            if (!Directory.Exists(folder)) return null;
            return Directory.GetFiles(folder, "*.jar").FirstOrDefault(f => Path.GetFileName(f).StartsWith("chunky", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(f).StartsWith("chunkyborder", StringComparison.OrdinalIgnoreCase));
        }

        public PregenVm Status(ServerInstance s)
        {
            var vm = new PregenVm { Settings = s.Settings.Pregen ?? new PregenSettings() };
            vm.Reason = Unsupported(s);
            vm.Supported = vm.Reason == null;
            if (!vm.Supported) return vm;
            var l = L(s);
            vm.Installed = ChunkyFile(s) != null;
            vm.NeedsRestart = l.NeedsRestart && s.IsProcessAlive;
            vm.ServerRunning = s.State == ServerState.Running;
            vm.Players = s.GetPlayers().Count;
            vm.Eta = l.Eta;
            vm.Rate = l.Rate;
            long side = (2L * vm.Settings.Radius + 15) / 16;
            vm.TotalChunks = side * side;
            vm.Dimensions = ZoneRestore.Dimensions(s).Where(d => d.Kind != "other").Select(d => d.Kind).Distinct().ToList();
            if (vm.Dimensions.Count == 0) vm.Dimensions.Add("overworld");
            var p = vm.Settings;
            if (p.Done && !p.Active) vm.Status = "done";
            else if (!p.Active) vm.Status = "idle";
            else if (p.PendingStart) vm.Status = "waiting-start";
            else if (!vm.ServerRunning) vm.Status = "stopped";
            else if (p.PausedByUser) vm.Status = "paused";
            else if (l.WaitingEmpty) vm.Status = "waiting-empty";
            else vm.Status = "running";
            return vm;
        }

        private static PregenSettings Get(ServerInstance s)
        {
            if (s.Settings.Pregen == null) s.Settings.Pregen = new PregenSettings();
            return s.Settings.Pregen;
        }

        // ───────────────────────── Actions ─────────────────────────

        public async Task<string> InstallAsync(ServerInstance s, Action<string> log)
        {
            string why = Unsupported(s);
            if (why != null) throw new InvalidOperationException(why);
            if (ChunkyFile(s) != null) return "Chunky est déjà installé.";
            await ModManager.InstallAsync(s, ChunkyProjectId, log);
            if (s.IsProcessAlive)
            {
                L(s).NeedsRestart = true;
                return "Chunky est installé. Redémarre le serveur pour qu'il soit chargé.";
            }
            return "Chunky est installé.";
        }

        public string Start(ServerInstance s, PregenRequestVm r)
        {
            string why = Unsupported(s);
            if (why != null) throw new InvalidOperationException(why);
            if (ChunkyFile(s) == null) throw new InvalidOperationException("Installe d'abord Chunky.");
            if (r == null || r.Radius < 16 || r.Radius > MaxRadius) throw new InvalidOperationException("Rayon entre 16 et " + MaxRadius + " blocs.");
            if (Math.Abs((long)r.CenterX) > 29_000_000 || Math.Abs((long)r.CenterZ) > 29_000_000) throw new InvalidOperationException("Centre en dehors du monde.");
            string dim = r.Dimension == "nether" || r.Dimension == "end" ? r.Dimension : "overworld";
            var p = Get(s);
            p.Dimension = dim;
            p.Radius = r.Radius;
            p.CenterX = r.CenterX;
            p.CenterZ = r.CenterZ;
            p.UseSpawn = r.UseSpawn;
            p.OnlyWhenEmpty = r.OnlyWhenEmpty;
            p.Active = true;
            p.Done = false;
            p.PausedByUser = false;
            p.Percent = 0;
            p.Processed = 0;
            p.Error = null;
            p.StartedAt = DateTime.Now;
            p.FinishedAt = null;
            p.World = null;
            var l = L(s);
            l.Eta = null;
            l.Rate = 0;
            l.WaitingEmpty = false;
            if (s.State == ServerState.Running && !l.NeedsRestart)
            {
                p.PendingStart = false;
                SendStart(s, p);
                s.SaveSettings();
                return "Prégénération lancée.";
            }
            p.PendingStart = true;
            s.SaveSettings();
            return "La prégénération démarrera dès que le serveur sera en ligne.";
        }

        private static string WorldName(ServerInstance s, string dim)
        {
            var ctx = ModManager.GetContext(s);
            if (ctx.FolderName == "plugins")
            {
                string level = ZoneRestore.LevelName(s);
                return dim == "nether" ? level + "_nether" : dim == "end" ? level + "_the_end" : level;
            }
            return dim == "nether" ? "minecraft:the_nether" : dim == "end" ? "minecraft:the_end" : "minecraft:overworld";
        }

        private void SendStart(ServerInstance s, PregenSettings p)
        {
            var l = L(s);
            s.Info("Prégénération du monde : lancement de Chunky.");
            s.SendCommand("chunky quiet 10");
            s.SendCommand("chunky world " + (string.IsNullOrEmpty(p.World) ? WorldName(s, p.Dimension) : p.World));
            s.SendCommand("chunky shape square");
            if (p.UseSpawn) s.SendCommand("chunky spawn");
            else s.SendCommand("chunky center " + p.CenterX.ToString(CultureInfo.InvariantCulture) + " " + p.CenterZ.ToString(CultureInfo.InvariantCulture));
            s.SendCommand("chunky radius " + p.Radius.ToString(CultureInfo.InvariantCulture));
            s.SendCommand("chunky start");
            l.Running = true;
            if (p.OnlyWhenEmpty && s.GetPlayers().Count > 0) PauseForPlayers(s);
        }

        public string Pause(ServerInstance s)
        {
            var p = Get(s);
            if (!p.Active) throw new InvalidOperationException("Aucune prégénération en cours.");
            p.PausedByUser = true;
            s.SaveSettings();
            if (s.State == ServerState.Running && !p.PendingStart) s.SendCommand("chunky pause");
            L(s).Running = false;
            return "Prégénération en pause.";
        }

        public string Resume(ServerInstance s)
        {
            var p = Get(s);
            if (!p.Active) throw new InvalidOperationException("Aucune prégénération en cours.");
            p.PausedByUser = false;
            s.SaveSettings();
            var l = L(s);
            if (s.State != ServerState.Running || p.PendingStart) return "La prégénération reprendra dès que le serveur sera en ligne.";
            if (p.OnlyWhenEmpty && s.GetPlayers().Count > 0)
            {
                l.WaitingEmpty = true;
                return "La prégénération reprendra quand plus personne ne jouera.";
            }
            l.WaitingEmpty = false;
            l.Running = true;
            s.SendCommand("chunky continue");
            return "Prégénération reprise.";
        }

        public string Cancel(ServerInstance s)
        {
            var p = Get(s);
            bool wasStarted = p.Active && !p.PendingStart;
            p.Active = false;
            p.PendingStart = false;
            p.PausedByUser = false;
            s.SaveSettings();
            var l = L(s);
            l.Running = false;
            l.WaitingEmpty = false;
            if (wasStarted && s.State == ServerState.Running)
            {
                s.SendCommand("chunky cancel");
                s.SendCommand("chunky confirm");
            }
            return "Prégénération arrêtée. Les chunks déjà générés sont gardés.";
        }

        public string SetOnlyWhenEmpty(ServerInstance s, bool value)
        {
            var p = Get(s);
            p.OnlyWhenEmpty = value;
            s.SaveSettings();
            if (!value && L(s).WaitingEmpty) ResumeAfterPlayers(s);
            else if (value && p.Active && s.GetPlayers().Count > 0) PauseForPlayers(s);
            return null;
        }

        // ───────────────────────── Joueurs ─────────────────────────

        private void PauseForPlayers(ServerInstance s)
        {
            var p = Get(s);
            var l = L(s);
            if (!p.Active || p.PendingStart || p.PausedByUser || l.WaitingEmpty) return;
            l.WaitingEmpty = true;
            l.Running = false;
            s.SendCommand("chunky pause");
            s.Info("Prégénération en pause : un joueur est connecté. Elle reprendra quand le serveur sera vide.");
        }

        private void ResumeAfterPlayers(ServerInstance s)
        {
            var p = Get(s);
            var l = L(s);
            if (!l.WaitingEmpty) return;
            l.WaitingEmpty = false;
            if (!p.Active || p.PausedByUser || p.PendingStart) return;
            l.Running = true;
            s.SendCommand("chunky continue");
            s.Info("Plus personne ne joue : la prégénération reprend.");
        }

        private void OnPlayers(ServerInstance s)
        {
            var p = s.Settings.Pregen;
            if (p == null || !p.Active || !p.OnlyWhenEmpty || s.State != ServerState.Running) return;
            if (s.GetPlayers().Count > 0) PauseForPlayers(s);
            else
            {
                // Petit délai : un joueur qui se reconnecte aussitôt ne relance pas la génération pour rien
                Task.Delay(15000).ContinueWith(_ => { if (s.GetPlayers().Count == 0 && s.State == ServerState.Running) ResumeAfterPlayers(s); });
            }
        }

        private void OnNotification(ServerInstance s, NotifyKind kind, string text)
        {
            if (kind != NotifyKind.Started) return;
            var l = L(s);
            l.NeedsRestart = false;
            var p = s.Settings.Pregen;
            if (p == null || !p.Active) return;
            // Laisse le temps aux plugins de finir de charger
            Task.Delay(5000).ContinueWith(_ =>
            {
                if (s.State != ServerState.Running || !p.Active) return;
                if (p.PendingStart)
                {
                    p.PendingStart = false;
                    s.SaveSettings();
                    SendStart(s, p);
                    return;
                }
                if (p.PausedByUser) return;
                if (p.OnlyWhenEmpty && s.GetPlayers().Count > 0) { l.WaitingEmpty = true; return; }
                l.Running = true;
                s.Info("Prégénération du monde : reprise là où elle s'était arrêtée.");
                s.SendCommand("chunky continue");
            });
        }

        private void OnState(ServerInstance s)
        {
            if (s.IsProcessAlive) return;
            var l = L(s);
            l.Running = false;
            l.WaitingEmpty = false;
            l.Rate = 0;
        }

        // ───────────────────────── Console ─────────────────────────

        private static readonly Regex AnsiCodes = new Regex(@"\x1B\[[0-9;]*m");
        private static readonly Regex Update = new Regex(@"Task running for (\S+)\. Processed: ([\d,.\s]+) chunks \(([\d.,]+)%\), ETA: (\d+:\d+:\d+), Rate: ([\d.,]+) cps");
        private static readonly Regex Finished = new Regex(@"Task finished for (\S+)\. Processed: ([\d,.\s]+) chunks");
        private static readonly Regex AskConfirm = new Regex(@"A task was already started for this world");
        private static readonly Regex NoWorld = new Regex(@"World (\S+) not found\. Available worlds: (.+)$");
        private static readonly Regex Disk = new Regex(@"The server only has (.+?) disk space remaining, but the estimated disk space required for the task is (.+?)\.");
        private static readonly Regex Cancelled = new Regex(@"Task cancelled for (\S+)\.");

        private static double Num(string v)
        {
            v = v.Replace(",", "").Replace(" ", "").Trim();
            double d;
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0;
        }

        private static string PickWorld(string list, string dim)
        {
            var names = list.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(n => n.Trim().TrimEnd('.')).Where(n => n.Length > 0).ToList();
            Func<string, bool> nether = n => n.IndexOf("nether", StringComparison.OrdinalIgnoreCase) >= 0;
            Func<string, bool> end = n => n.IndexOf("end", StringComparison.OrdinalIgnoreCase) >= 0;
            if (dim == "nether") return names.FirstOrDefault(nether);
            if (dim == "end") return names.FirstOrDefault(end);
            return names.FirstOrDefault(n => n.IndexOf("overworld", StringComparison.OrdinalIgnoreCase) >= 0) ?? names.FirstOrDefault(n => !nether(n) && !end(n));
        }

        private void OnLine(ConsoleLine line)
        {
            var s = line.Server;
            string text = line.Text;
            if (text != null && text.IndexOf('\x1B') >= 0) text = AnsiCodes.Replace(text, "");
            if (s == null || text == null || text.IndexOf("ask", StringComparison.Ordinal) < 0 && text.IndexOf("orld", StringComparison.Ordinal) < 0) return;
            var p = s.Settings.Pregen;
            if (p == null || !p.Active) return;
            var l = L(s);
            Match m;
            if ((m = Update.Match(text)).Success)
            {
                p.Processed = (long)Num(m.Groups[2].Value);
                p.Percent = Math.Min(100, Num(m.Groups[3].Value));
                l.Eta = m.Groups[4].Value;
                l.Rate = Num(m.Groups[5].Value);
                if (!l.WaitingEmpty && !p.PausedByUser) l.Running = true;
                if ((DateTime.Now - l.LastSave).TotalSeconds > 60) { l.LastSave = DateTime.Now; s.SaveSettings(); }
            }
            else if ((m = Finished.Match(text)).Success)
            {
                p.Processed = (long)Num(m.Groups[2].Value);
                p.Percent = 100;
                p.Done = true;
                p.Active = false;
                p.FinishedAt = DateTime.Now;
                l.Running = false;
                l.Eta = null;
                s.SaveSettings();
                s.Info("Prégénération terminée : " + Platform.Format.Count(p.Processed) + " chunks générés.");
            }
            else if (AskConfirm.IsMatch(text))
            {
                // Une ancienne tâche existe pour ce monde : on la remplace par la nouvelle
                s.SendCommand("chunky confirm");
            }
            else if ((m = NoWorld.Match(text)).Success)
            {
                // Le nom deviné n'existe pas (versions récentes, mondes renommés…) : on prend celui qui correspond dans la liste donnée
                string pick = PickWorld(m.Groups[2].Value, p.Dimension);
                if (pick != null && string.IsNullOrEmpty(p.World))
                {
                    p.World = pick;
                    s.SaveSettings();
                    SendStart(s, p);
                    return;
                }
                p.Error = "Monde introuvable pour Chunky (mondes disponibles : " + m.Groups[2].Value.Trim() + ").";
                p.Active = false;
                l.Running = false;
                s.SaveSettings();
            }
            else if ((m = Disk.Match(text)).Success)
            {
                p.Error = "Pas assez de place sur le disque : il reste " + m.Groups[1].Value + " et il faudrait environ " + m.Groups[2].Value + ". Réduis le rayon.";
                p.Active = false;
                l.Running = false;
                s.SaveSettings();
            }
            else if (Cancelled.IsMatch(text) && !p.Done)
            {
                // Annulée depuis la console à la main
                p.Active = false;
                l.Running = false;
                s.SaveSettings();
            }
        }
    }
}
