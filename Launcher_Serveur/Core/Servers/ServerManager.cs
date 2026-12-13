using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// Tous les serveurs du dossier choisi : détection, liste, tâches planifiées (chaque seconde) et statistiques (toutes les 2 s).
    /// </summary>
    public class ServerManager : IDisposable
    {
        public AppSettings App { get; private set; }
        public ProfileManager Profiles { get; private set; }

        private readonly List<ServerInstance> servers = new List<ServerInstance>();
        private readonly object sync = new object();
        private Timer timer;
        private int tickCount;
        private int ticking;

        /// <summary>Un nouveau serveur vient d'être trouvé (pour brancher ses événements).</summary>
        public event Action<ServerInstance> InstanceAdded;
        /// <summary>La liste des serveurs a changé.</summary>
        public event Action ListChanged;
        /// <summary>Les statistiques CPU / RAM viennent d'être mises à jour.</summary>
        public event Action StatsUpdated;

        public ServerManager(AppSettings app, ProfileManager profiles)
        {
            App = app;
            Profiles = profiles;
        }

        public List<ServerInstance> Servers
        {
            get { lock (sync) return servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList(); }
        }

        public ServerInstance Find(string name)
        {
            if (name == null) return null;
            lock (sync) return servers.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public bool RootFolderValid
        {
            get { return !string.IsNullOrWhiteSpace(App.RootFolder) && Directory.Exists(App.RootFolder); }
        }

        /// <summary>Relit le dossier des serveurs : ajoute les nouveaux, retire ceux qui ont disparu (sauf s'ils tournent).</summary>
        public void Scan()
        {
            var folders = new List<string>();
            if (RootFolderValid)
            {
                try
                {
                    folders = Directory.GetDirectories(App.RootFolder)
                        .Where(d => { string n = Path.GetFileName(d); return !n.StartsWith("_", StringComparison.Ordinal) && !n.StartsWith(".", StringComparison.Ordinal); })
                        .ToList();
                }
                catch { }
            }

            var added = new List<ServerInstance>();
            lock (sync)
            {
                foreach (var gone in servers.Where(s => !s.IsActive && !folders.Contains(s.Folder, StringComparer.OrdinalIgnoreCase)).ToList())
                {
                    gone.Settings.WakeOnConnect = false;
                    gone.StopSleeping();
                    servers.Remove(gone);
                }
                foreach (string folder in folders)
                {
                    if (servers.Any(s => s.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))) continue;
                    string baseDir;
                    var detected = Profiles.Detect(folder, out baseDir);
                    var server = new ServerInstance(folder, detected, App);
                    ApplyProfile(server, Profiles.Get(server.Settings.ProfileId), baseDir);
                    servers.Add(server);
                    added.Add(server);
                }
            }
            foreach (var s in added) { var h = InstanceAdded; if (h != null) h(s); }
            RaiseListChanged();
        }

        /// <summary>Recharge les profils de jeux puis le dossier.</summary>
        public void Reload()
        {
            Profiles.Load();
            foreach (var s in Servers.Where(x => !x.IsActive))
            {
                string baseDir;
                s.DetectedProfile = Profiles.Detect(s.Folder, out baseDir);
                ApplyProfile(s, Profiles.Get(s.Settings.ProfileId), baseDir);
            }
            Scan();
        }

        /// <summary>Applique le profil forcé (ou détecté) et trouve le dossier où sont les fichiers du jeu.</summary>
        public static void ApplyProfile(ServerInstance s, GameProfile forced, string detectedBaseDir)
        {
            s.Profile = forced ?? s.DetectedProfile;
            s.WorkDir = forced == null || forced == s.DetectedProfile ? detectedBaseDir : ProfileManager.FindBaseDir(forced, s.Folder);
            s.InvalidateCache();
        }

        public void SetProfile(ServerInstance s, string profileId)
        {
            var forced = Profiles.Get(profileId);
            s.Settings.ProfileId = forced == null ? "" : forced.Id;
            string baseDir;
            Profiles.Detect(s.Folder, out baseDir);
            ApplyProfile(s, forced, baseDir);
            s.SaveSettings();
        }

        public void SetRootFolder(string path)
        {
            App.RootFolder = path;
            App.Save();
            Scan();
        }

        public void StartTimers()
        {
            if (timer != null) return;
            timer = new Timer(OnTimer, null, 1000, 1000);
        }

        /// <summary>
        /// Le launcher a redémarré (plantage, mise à jour…) pendant que des serveurs tournaient : ils sont repris en main
        /// (arrêt propre de l'ancien lancement, puis redémarrage), pour pouvoir de nouveau les contrôler.
        /// </summary>
        public List<ServerInstance> ResumeLeftovers()
        {
            var list = Servers.Where(s => s.HasLeftover).ToList();
            foreach (var s in list)
            {
                s.Info("Le launcher a redémarré pendant que ce serveur tournait : il est repris en main (arrêt propre, puis redémarrage).");
                var ignored = s.StartAsync();
            }
            return list;
        }

        public void AutoStart()
        {
            foreach (var s in Servers.Where(x => x.Settings.AutoStart && !x.IsActive && !x.HasLeftover))
            {
                s.Info("Démarrage automatique à l'ouverture du launcher.");
                var ignored = s.StartAsync();
            }
        }

        private void OnTimer(object state)
        {
            // Pas de chevauchement si un tour prend plus d'une seconde
            if (Interlocked.Exchange(ref ticking, 1) == 1) return;
            try
            {
                tickCount++;
                var list = Servers;
                foreach (var s in list)
                {
                    try { s.Tick(); } catch { }
                    try { s.UpdateSleep(); } catch { }
                }
                if (tickCount % 2 == 0)
                {
                    var alive = list.Where(s => s.IsProcessAlive).ToList();
                    if (alive.Count > 0)
                    {
                        var map = ProcessTree.SnapshotChildren();
                        foreach (var s in alive) { try { s.UpdateStats(map); } catch { } }
                    }
                    var h = StatsUpdated;
                    if (h != null) h();
                }
            }
            finally
            {
                Interlocked.Exchange(ref ticking, 0);
            }
        }

        private void RaiseListChanged()
        {
            var h = ListChanged;
            if (h != null) h();
        }

        public void Dispose()
        {
            if (timer != null) { timer.Dispose(); timer = null; }
            foreach (var srv in Servers) { try { srv.StopSleeping(); } catch { } }
        }
    }
}
