using System.Collections.Generic;

namespace Launcher_Serveur.Core.Hosts
{
    // Données affichées par l'interface. Les mêmes objets circulent en local et par le réseau (accès à distance).

    public class ServerVm
    {
        public string Name { get; set; }
        public string Game { get; set; }
        public string ProfileId { get; set; }
        public string State { get; set; }
        public string StateText { get; set; }
        public double Cpu { get; set; }
        public long Ram { get; set; }
        /// <summary>Ticks par seconde (Minecraft : 20 = parfait), null si inconnu.</summary>
        public double? Tps { get; set; }
        /// <summary>Temps moyen d'un tick en ms (au-delà de 50 ms, le serveur rame), null si inconnu.</summary>
        public double? Mspt { get; set; }
        public int PlayerCount { get; set; }
        public List<string> Players { get; set; } = new List<string>();
        public bool TracksPlayers { get; set; }
        public int? Port { get; set; }
        public long UptimeSeconds { get; set; }
        public bool Alive { get; set; }
        public bool Active { get; set; }
        public bool BackupInProgress { get; set; }
        public bool CanUpdate { get; set; }
        public bool NeedsEula { get; set; }
        public bool HasSay { get; set; }
        public string LastBackup { get; set; }
        /// <summary>Adresse Internet du tunnel playit.gg, si activé.</summary>
        public string TunnelAddress { get; set; }
        /// <summary>Arrêté, mais se réveille quand un joueur se connecte.</summary>
        public bool Sleeping { get; set; }
        /// <summary>Icône (data:image/png;base64,…) ou null.</summary>
        public string Icon { get; set; }
        /// <summary>À distance / web : le rôle de la personne connectée sur CE serveur (null = celui de l'hôte).</summary>
        public RemoteRole? MyRole { get; set; }

        public ServerVm WithRole(RemoteRole? role)
        {
            var copy = (ServerVm)MemberwiseClone();
            copy.MyRole = role;
            return copy;
        }
    }

    public class ChoiceVm
    {
        public string Value { get; set; }
        public string Label { get; set; }
    }

    public class ParamVm
    {
        public string Key { get; set; }
        public string Label { get; set; }
        /// <summary>text, number, bool, choice, file ou java.</summary>
        public string Type { get; set; }
        public string Value { get; set; }
        public string Description { get; set; }
        /// <summary>Ce qui sera réellement utilisé quand la valeur est automatique.</summary>
        public string Hint { get; set; }
        public bool Secret { get; set; }
        public List<ChoiceVm> Choices { get; set; } = new List<ChoiceVm>();
    }

    public class CommandVm
    {
        public string Label { get; set; }
        public string Command { get; set; }
    }

    public class AutoVm
    {
        public bool AutoStart { get; set; }
        public bool AutoRestart { get; set; }
        public bool ScheduledRestart { get; set; }
        public int ScheduledHours { get; set; } = 6;
        public bool AutoBackup { get; set; }
        public int BackupMinutes { get; set; } = 60;
        public int BackupKeep { get; set; } = 10;
        public bool UpdateBeforeStart { get; set; }
        public string NextRestart { get; set; }
        public string NextBackup { get; set; }

        public bool IdleStop { get; set; }
        public int IdleMinutes { get; set; } = 15;
        public bool WakeOnConnect { get; set; }
        /// <summary>Le launcher sait compter les joueurs de ce jeu (sinon pas d'arrêt automatique possible).</summary>
        public bool IdleAvailable { get; set; }
        /// <summary>Réveil à la connexion possible (Minecraft Java).</summary>
        public bool WakeAvailable { get; set; }
        public string IdleStopAt { get; set; }
        public bool Sleeping { get; set; }
        public string SleepError { get; set; }
    }

    public class DetailsVm
    {
        public ServerVm Summary { get; set; }
        public string ProfileId { get; set; }
        /// <summary>Serveur Minecraft Java : outils du monde (retour dans le temps d'une zone, prégénération).</summary>
        public bool MinecraftWorld { get; set; }
        public string DetectedProfileName { get; set; }
        public List<ChoiceVm> Profiles { get; set; } = new List<ChoiceVm>();
        public List<ParamVm> Params { get; set; } = new List<ParamVm>();
        public string ExtraArgs { get; set; }
        public string LaunchInfo { get; set; }
        public string CommandLine { get; set; }
        public List<CommandVm> QuickCommands { get; set; } = new List<CommandVm>();
        public List<string> PlayerActions { get; set; } = new List<string>();
        /// <summary>Si la personne n'a droit qu'à certaines commandes de console : lesquelles (sinon vide).</summary>
        public List<string> AllowedCommands { get; set; } = new List<string>();
        /// <summary>Commandes pour l'autocomplétion de la console (Command = modèle, Label = explication).</summary>
        public List<CommandVm> CommandHints { get; set; } = new List<CommandVm>();
        public string PlayersInfo { get; set; }
        public List<string> ConfigFiles { get; set; } = new List<string>();
        public AutoVm Auto { get; set; } = new AutoVm();
        public string BackupInfo { get; set; }
        public string SteamAppId { get; set; }
        /// <summary>Branche bêta Steam choisie (null = version normale).</summary>
        public string SteamBranch { get; set; }
        public string Folder { get; set; }
        /// <summary>« Mods » ou « Plugins » pour les serveurs Minecraft Java, sinon null (pas d'onglet).</summary>
        public string AddonLabel { get; set; }
        /// <summary>Onglet des mods Workshop / CurseForge (« Workshop » ou « Mods »), null si le jeu n'en a pas.</summary>
        public string WorkshopLabel { get; set; }
        /// <summary>Limites de processeur et de mémoire (administrateurs seulement, sinon null).</summary>
        public LimitsVm Limits { get; set; }
    }

    public class LimitsVm
    {
        public int CpuPercent { get; set; }
        public int MemoryMb { get; set; }
        /// <summary>Cœurs et mémoire de la machine, pour aider à choisir.</summary>
        public int Cores { get; set; }
        public long MachineMemoryMb { get; set; }
        /// <summary>RAM maximale donnée à Java (0 si ce n'est pas un serveur Java).</summary>
        public int JavaRamMb { get; set; }
        /// <summary>Pourquoi les limites ne marchent pas sur cette machine (null si elles marchent).</summary>
        public string Unavailable { get; set; }
        /// <summary>Erreur au dernier démarrage (null si tout va bien).</summary>
        public string LastError { get; set; }
        /// <summary>Le serveur tourne avec ces limites.</summary>
        public bool Active { get; set; }
    }

    /// <summary>État de la machine qui fait tourner les serveurs.</summary>
    public class MachineVm
    {
        /// <summary>Processeur de toute la machine, en % (-1 = inconnu).</summary>
        public double Cpu { get; set; } = -1;
        public long RamUsed { get; set; }
        public long RamTotal { get; set; }
        /// <summary>Place libre sur le disque le plus rempli parmi ceux qu'utilise le launcher.</summary>
        public long DiskFree { get; set; } = -1;
        public bool DiskLow { get; set; }
        public string Os { get; set; }
        public string Version { get; set; }
        public int Running { get; set; }
        public int Servers { get; set; }
        public int Players { get; set; }
    }

    /// <summary>Version d'un serveur Minecraft et mises à jour possibles.</summary>
    public class VersionVm
    {
        public bool Supported { get; set; }
        /// <summary>Pourquoi la mise à jour en un clic n'est pas possible (si Supported est faux).</summary>
        public string Reason { get; set; }
        public string Type { get; set; }
        public string Version { get; set; }
        public string Build { get; set; }
        /// <summary>Build plus récente pour la même version de Minecraft (null s'il n'y en a pas).</summary>
        public string LatestBuild { get; set; }
        /// <summary>Versions de Minecraft plus récentes, la plus récente en premier.</summary>
        public List<string> NewerVersions { get; set; } = new List<string>();
        public string CheckError { get; set; }
        public bool Busy { get; set; }
        public string LastResult { get; set; }
        public bool LastFailed { get; set; }
        public string LastTime { get; set; }
        public bool CanRollback { get; set; }
        public string RollbackTo { get; set; }
        /// <summary>Le retour arrière remet aussi le monde d'avant la mise à jour (changement de version de Minecraft).</summary>
        public bool RollbackRestoresWorld { get; set; }
        /// <summary>Les versions de test sont proposées pour ce serveur.</summary>
        public bool AllowUnstable { get; set; }
        /// <summary>La nouvelle build proposée est une version de test.</summary>
        public bool LatestBuildUnstable { get; set; }
        /// <summary>Parmi NewerVersions, celles qui sont des versions de test.</summary>
        public List<string> TestVersions { get; set; } = new List<string>();
        /// <summary>Plugins/mods désactivés à la dernière mise à jour, en attente d'une version compatible.</summary>
        public List<Games.Minecraft.WaitingAddon> Waiting { get; set; } = new List<Games.Minecraft.WaitingAddon>();
        /// <summary>Revenir en arrière remet aussi les plugins/mods d'avant.</summary>
        public bool RollbackRestoresAddons { get; set; }
        /// <summary>Ce qui a été fait aux plugins/mods à la dernière mise à jour (une phrase par ligne).</summary>
        public List<string> LastAddons { get; set; } = new List<string>();
    }

    public class LineVm
    {
        public string Text { get; set; }
        public LineKind Kind { get; set; }
    }

    public class BackupVm
    {
        public string Name { get; set; }
        public string Date { get; set; }
        public long Size { get; set; }
    }

    public class StatVm
    {
        public double Cpu { get; set; }
        public long Ram { get; set; }
        /// <summary>Ticks par seconde (Minecraft), null si inconnu.</summary>
        public double? Tps { get; set; }
    }

    public class StartCheckVm
    {
        public bool NeedsEula { get; set; }
        public int MissingJava { get; set; }
        public string JavaReason { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class UserVm
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Role { get; set; }
        public bool AllServers { get; set; }
        public List<string> Servers { get; set; } = new List<string>();
        public Dictionary<string, string> ServerRoles { get; set; } = new Dictionary<string, string>();
        public List<string> AllowedCommands { get; set; } = new List<string>();
        public string LastSeen { get; set; }
        public string LastAddress { get; set; }
        public bool Online { get; set; }
        /// <summary>Double authentification activée pour l'interface web.</summary>
        public bool TwoFactor { get; set; }
        /// <summary>La double authentification lui est demandée sur l'interface web (Admin ou Propriétaire).</summary>
        public bool TwoFactorRequired { get; set; }
        public int RecoveryLeft { get; set; }
    }

    public class UsersVm
    {
        public List<UserVm> Users { get; set; } = new List<UserVm>();
        public List<string> ServerNames { get; set; } = new List<string>();
    }

    // ───────────────────────── Explorateur de fichiers ─────────────────────────

    public class FileEntryVm
    {
        public string Name { get; set; }
        public bool IsFolder { get; set; }
        public long Size { get; set; }
        public string Modified { get; set; }
        /// <summary>Fichier texte modifiable directement dans le launcher.</summary>
        public bool Editable { get; set; }
    }

    public class FolderVm
    {
        /// <summary>Chemin relatif au dossier du serveur, avec des « / » (vide = racine).</summary>
        public string Path { get; set; }
        public List<FileEntryVm> Entries { get; set; } = new List<FileEntryVm>();
        /// <summary>Le serveur tourne : certains fichiers peuvent être verrouillés.</summary>
        public bool ServerRunning { get; set; }
    }

    // ───────────────────────── Modèles de serveur ─────────────────────────

    public class TemplateVm
    {
        public string Name { get; set; }
        public string Game { get; set; }
        public string Source { get; set; }
        public string Created { get; set; }
        public long Size { get; set; }
        public bool IncludesWorlds { get; set; }
    }

    // ───────────────────────── Alertes ─────────────────────────

    public class AlertVm
    {
        public int Id { get; set; }
        public string Time { get; set; }
        /// <summary>Serveur concerné, ou null pour une alerte sur tout le PC (mémoire, disque).</summary>
        public string Server { get; set; }
        /// <summary>ram, oom, lag, disk, crash, crashloop, test.</summary>
        public string Kind { get; set; }
        /// <summary>warning ou critical.</summary>
        public string Level { get; set; }
        public string Title { get; set; }
        public string Message { get; set; }
    }
}
