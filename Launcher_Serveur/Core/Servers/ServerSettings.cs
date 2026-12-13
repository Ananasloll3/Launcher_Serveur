using System;
using System.Collections.Generic;
using System.IO;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>Réglages propres à un serveur, enregistrés dans son dossier (launcher_server.json).</summary>
    public class ServerSettings
    {
        public const string FileName = "launcher_server.json";

        /// <summary>Profil forcé. Vide = détection automatique.</summary>
        public string ProfileId { get; set; }

        public Dictionary<string, string> Values { get; set; }
        public string ExtraArguments { get; set; }

        public bool AutoStart { get; set; }
        public bool AutoRestartOnCrash { get; set; }

        public bool ScheduledRestartEnabled { get; set; }
        public int ScheduledRestartHours { get; set; }

        public bool AutoBackupEnabled { get; set; }
        public int AutoBackupMinutes { get; set; }
        public int BackupKeepCount { get; set; }

        public bool UpdateBeforeStart { get; set; }

        /// <summary>Arrêter le serveur quand personne n'est connecté depuis IdleStopMinutes.</summary>
        public bool IdleStopEnabled { get; set; }
        public int IdleStopMinutes { get; set; }

        /// <summary>Minecraft Java : quand le serveur est arrêté, le réveiller dès qu'un joueur se connecte.</summary>
        public bool WakeOnConnect { get; set; }

        /// <summary>Mods du Workshop / CurseForge (jeux Steam), dans l'ordre de chargement.</summary>
        public List<Games.Workshop.WorkshopItem> Workshop { get; set; } = new List<Games.Workshop.WorkshopItem>();
        /// <summary>La liste a déjà été utilisée : le launcher gère alors les lignes de mods du fichier de config.</summary>
        public bool WorkshopUsed { get; set; }

        /// <summary>
        /// Processus du serveur en cours (et son heure de lancement, pour ne jamais confondre avec un autre programme).
        /// Si le launcher est fermé sans arrêter le serveur, le prochain démarrage retrouve ainsi l'ancien lancement.
        /// </summary>
        public int RunningPid { get; set; }
        public long RunningPidStart { get; set; }

        /// <summary>Données des extensions pour ce serveur (id de l'extension → JSON).</summary>
        public Dictionary<string, string> ExtensionData { get; set; }

        /// <summary>Tunnel playit.gg (null = jamais activé).</summary>
        public Net.TunnelSettings Tunnel { get; set; }

        /// <summary>Proposer aussi les versions de test (bêta, snapshots, Bedrock Preview…).</summary>
        public bool AllowUnstable { get; set; }

        /// <summary>Jeux Steam : branche bêta de SteamCMD (vide = version normale).</summary>
        public string SteamBranch { get; set; }

        /// <summary>Dernier changement de version du serveur (pour pouvoir revenir en arrière).</summary>
        public VersionChange LastVersionChange { get; set; }

        /// <summary>Limite du processeur en % de la machine entière (0 = pas de limite).</summary>
        public int CpuLimitPercent { get; set; }
        /// <summary>Limite de mémoire du serveur en Mo, tous ses processus compris (0 = pas de limite).</summary>
        public int MemoryLimitMb { get; set; }

        /// <summary>Minecraft : prégénération du monde (Chunky).</summary>
        public Games.Minecraft.PregenSettings Pregen { get; set; }

        /// <summary>Plugins/mods désactivés à une mise à jour de Minecraft, en attente d'une version compatible.</summary>
        public List<Games.Minecraft.WaitingAddon> WaitingAddons { get; set; } = new List<Games.Minecraft.WaitingAddon>();

        public ServerSettings()
        {
            ProfileId = "";
            Values = new Dictionary<string, string>();
            ExtraArguments = "";
            AutoRestartOnCrash = true;
            ScheduledRestartHours = 6;
            AutoBackupMinutes = 60;
            BackupKeepCount = 10;
            IdleStopMinutes = 15;
        }

        public static ServerSettings Load(string serverFolder)
        {
            var s = Json.Load<ServerSettings>(Path.Combine(serverFolder, FileName)) ?? new ServerSettings();
            if (s.Values == null) s.Values = new Dictionary<string, string>();
            if (s.ProfileId == null) s.ProfileId = "";
            if (s.ExtraArguments == null) s.ExtraArguments = "";
            if (s.Workshop == null) s.Workshop = new List<Games.Workshop.WorkshopItem>();
            if (s.ScheduledRestartHours < 1) s.ScheduledRestartHours = 6;
            if (s.AutoBackupMinutes < 5) s.AutoBackupMinutes = 60;
            if (s.BackupKeepCount < 1) s.BackupKeepCount = 10;
            if (s.IdleStopMinutes < 1) s.IdleStopMinutes = 15;
            return s;
        }

        public void Save(string serverFolder)
        {
            Json.Save(Path.Combine(serverFolder, FileName), this);
        }
    }

    /// <summary>Un changement de version (mise à jour) d'un serveur Minecraft.</summary>
    public class VersionChange
    {
        public DateTime Time { get; set; }
        public string Type { get; set; }
        public string FromVersion { get; set; }
        public string FromBuild { get; set; }
        public string ToVersion { get; set; }
        public string ToBuild { get; set; }
        /// <summary>Ancien .jar (nom dans le dossier du serveur) et sa copie gardée de côté.</summary>
        public string OldJar { get; set; }
        public string OldJarCopy { get; set; }
        /// <summary>Valeur du paramètre « Jar » avant la mise à jour (vide = automatique).</summary>
        public string OldJarValue { get; set; }
        public string NewJar { get; set; }
        /// <summary>Sauvegarde du monde faite juste avant.</summary>
        public string BackupZip { get; set; }
        public bool RolledBack { get; set; }
        /// <summary>Copie des plugins/mods d'avant la mise à jour, et leur dossier dans le serveur.</summary>
        public string AddonsCopy { get; set; }
        public string AddonFolder { get; set; }
        /// <summary>Résumé des plugins/mods (« 10 mis à jour, 1 désactivé »).</summary>
        public string AddonsSummary { get; set; }
        /// <summary>Résultat lisible (« Mise à jour réussie… », « Échec… retour à l'ancienne version »).</summary>
        public string Result { get; set; }
        public bool Failed { get; set; }
    }
}
