using System.Collections.Generic;

namespace Launcher_Serveur.Core.Games
{
    /// <summary>
    /// Décrit un type de serveur de jeu : comment le reconnaître, le lancer, l'arrêter, le sauvegarder.
    /// Les profils sont stockés en JSON dans %AppData%\Launcher_Serveur\Profiles : pour ajouter un jeu,
    /// il suffit d'ajouter un fichier JSON, sans toucher au code.
    /// </summary>
    public class GameProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }

        /// <summary>Sous Linux : serveur Windows lancé avec Wine (calculé au chargement, pas enregistré).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool RunsWithWine { get; set; }

        /// <summary>Version du profil intégré : un profil plus récent remplace l'ancien fichier.</summary>
        public int Version { get; set; }

        /// <summary>Les profils avec la plus grande priorité sont testés en premier.</summary>
        public int Priority { get; set; }

        /// <summary>Tous ces fichiers doivent exister (jokers * et ? autorisés, chemins relatifs au dossier du serveur).</summary>
        public List<string> DetectAll { get; set; }

        /// <summary>Au moins un de ces fichiers doit exister (si la liste n'est pas vide).</summary>
        public List<string> DetectAny { get; set; }

        /// <summary>Exécutable à lancer. Peut contenir {java}, {folder} ou {CléParamètre}. Les .bat/.cmd passent par cmd.exe.</summary>
        public string Executable { get; set; }

        /// <summary>Arguments toujours ajoutés, avant ceux des paramètres.</summary>
        public string BaseArguments { get; set; }

        public List<ProfileParameter> Parameters { get; set; }

        public Dictionary<string, string> EnvironmentVariables { get; set; }

        /// <summary>stdin (commande envoyée à la console), ctrlc (signal Ctrl+C) ou kill.</summary>
        public string StopMethod { get; set; }

        /// <summary>Commande(s) d'arrêt pour la méthode stdin. Plusieurs commandes séparées par \n.</summary>
        public string StopCommand { get; set; }

        /// <summary>Délai avant de forcer l'arrêt (kill) si le serveur ne s'arrête pas.</summary>
        public int StopTimeoutSeconds { get; set; }

        /// <summary>Expression régulière : quand une ligne de la console correspond, le serveur passe « En ligne ».</summary>
        public string ReadyPattern { get; set; }

        /// <summary>Commande envoyée avant une sauvegarde (ex : save-all).</summary>
        public string SaveCommand { get; set; }

        /// <summary>Commande pour envoyer un message aux joueurs ({message} est remplacé).</summary>
        public string SayCommand { get; set; }

        /// <summary>Fichiers de configuration modifiables dans le launcher. Relatifs, absolus (%USERPROFILE%…) ou **/nom pour chercher dans les sous-dossiers.</summary>
        public List<string> ConfigFiles { get; set; }

        /// <summary>Dossiers/fichiers à sauvegarder. Vide = tout le dossier du serveur.</summary>
        public List<string> BackupPaths { get; set; }

        /// <summary>Clé du paramètre qui contient le port.</summary>
        public string PortParameter { get; set; }

        /// <summary>Sinon : fichier de config + clé qui contient le port.</summary>
        public string PortConfigFile { get; set; }
        public string PortConfigKey { get; set; }
        public int DefaultPort { get; set; }

        /// <summary>Identifiant Steam du serveur dédié (pour les mises à jour via SteamCMD).</summary>
        public string SteamAppId { get; set; }

        /// <summary>Le serveur a un fichier eula.txt à accepter (Minecraft).</summary>
        public bool HasEula { get; set; }

        /// <summary>Le serveur tourne avec Java : le launcher cherche automatiquement le bon Java.</summary>
        public bool UsesJava { get; set; }

        /// <summary>« minecraft » = Java requis déduit de la version de Minecraft. Sinon MinJava est utilisé.</summary>
        public string JavaVersionSource { get; set; }
        public int MinJava { get; set; }

        /// <summary>
        /// Script de lancement (ex : run.bat de Forge). Le launcher lit la ligne « java … » du script et lance Java
        /// directement avec ces arguments (remplace {script}). Si la ligne est introuvable, le script est lancé tel quel.
        /// </summary>
        public string LaunchScript { get; set; }

        /// <summary>Regex détectant l'arrivée d'un joueur (groupe nommé « name »).</summary>
        public string PlayerJoinPattern { get; set; }

        /// <summary>Regex détectant le départ d'un joueur (groupe nommé « name »).</summary>
        public string PlayerLeavePattern { get; set; }

        /// <summary>Actions sur un joueur ({player} est remplacé), ex : Expulser → kick {player}.</summary>
        public List<QuickCommand> PlayerCommands { get; set; }

        /// <summary>Boutons de commandes rapides affichés au-dessus de la console.</summary>
        public List<QuickCommand> QuickCommands { get; set; }

        /// <summary>Regex donnant le nombre de joueurs (groupe « count ») quand le jeu n'écrit pas les départs.</summary>
        public string PlayerCountPattern { get; set; }

        /// <summary>Console à distance (null = pas de RCON). Si StopMethod = « rcon », l'arrêt passe par là.</summary>
        public RconSettings Rcon { get; set; }

        /// <summary>Mods du Workshop Steam ou de CurseForge (null = pas de mods gérés).</summary>
        public Workshop.WorkshopSettings Workshop { get; set; }

        /// <summary>Différences sous Linux (exécutable, scripts…). Appliquées au chargement quand le launcher tourne sous Linux.</summary>
        public PlatformOverride Linux { get; set; }

        /// <summary>Réglages écrits automatiquement dans les fichiers de config avant chaque démarrage (ex : activer le RCON).</summary>
        public List<ConfigPatch> ConfigPatches { get; set; }

        public GameProfile()
        {
            DetectAll = new List<string>();
            DetectAny = new List<string>();
            BaseArguments = "";
            Parameters = new List<ProfileParameter>();
            EnvironmentVariables = new Dictionary<string, string>();
            StopMethod = "stdin";
            StopCommand = "stop";
            StopTimeoutSeconds = 60;
            ConfigFiles = new List<string>();
            BackupPaths = new List<string>();
            JavaVersionSource = "";
            LaunchScript = "";
            PlayerCommands = new List<QuickCommand>();
            QuickCommands = new List<QuickCommand>();
            ConfigPatches = new List<ConfigPatch>();
        }

        public ProfileParameter FindParameter(string key)
        {
            if (Parameters == null) return null;
            foreach (var p in Parameters)
                if (string.Equals(p.Key, key, System.StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        public override string ToString()
        {
            return Name;
        }
    }

    public class ProfileParameter
    {
        public string Key { get; set; }
        public string Label { get; set; }

        /// <summary>text, number, bool, choice, file ou java (liste des Java trouvés sur le PC).</summary>
        public string Type { get; set; }

        public string Default { get; set; }

        /// <summary>Morceau de ligne de commande ajouté. {value} = valeur. Pour un bool, ajouté seulement si coché. Vide = paramètre utilisé seulement via {Clé}.</summary>
        public string ArgFormat { get; set; }

        public string Description { get; set; }

        /// <summary>Choix possibles pour le type choice.</summary>
        public List<string> Choices { get; set; }

        /// <summary>« end » = argument placé tout à la fin (après le .jar / le script), ex : nogui.</summary>
        public string Position { get; set; }

        /// <summary>Motif de fichiers pour le type file (ex : *.jar ou *.exe;*.bat). Si vide, le meilleur fichier est choisi automatiquement.</summary>
        public string FilePattern { get; set; }

        public ProfileParameter()
        {
            Type = "text";
            Default = "";
            ArgFormat = "";
            Description = "";
            Choices = new List<string>();
            Position = "";
        }
    }

    public class QuickCommand
    {
        public string Label { get; set; }
        public string Command { get; set; }

        public QuickCommand() { Label = ""; Command = ""; }
        public QuickCommand(string label, string command) { Label = label; Command = command; }
    }

    public class RconSettings
    {
        /// <summary>source (Valve RCON), webrcon (Rust) ou telnet (7 Days to Die).</summary>
        public string Type { get; set; }

        /// <summary>Paramètre contenant le port RCON (sinon DefaultPort).</summary>
        public string PortParameter { get; set; }
        public int DefaultPort { get; set; }

        /// <summary>Paramètre contenant le mot de passe. S'il est vide, un mot de passe est généré automatiquement.</summary>
        public string PasswordParameter { get; set; }

        /// <summary>Les commandes tapées dans la console passent par le RCON (le jeu ne lit pas sa console).</summary>
        public bool UseForCommands { get; set; }

        /// <summary>Commande qui liste les joueurs, interrogée régulièrement.</summary>
        public string PlayerListCommand { get; set; }

        /// <summary>Regex (multi-lignes) qui extrait les noms (groupe « name ») de la réponse.</summary>
        public string PlayerListPattern { get; set; }

        public int PollSeconds { get; set; }

        public RconSettings()
        {
            Type = "source";
            PollSeconds = 30;
        }
    }

    public class ConfigPatch
    {
        /// <summary>Fichier à modifier (relatif au dossier du jeu, {Paramètres} acceptés).</summary>
        public string File { get; set; }

        /// <summary>Si le fichier n'existe pas (ou est vide), il est d'abord copié depuis ce modèle.</summary>
        public string CreateFrom { get; set; }

        /// <summary>ini (Clé=valeur, aussi dans les lignes OptionSettings=(…) de Palworld), xml (&lt;property name=… value=…&gt;) ou json.</summary>
        public string Format { get; set; }

        public string Key { get; set; }
        public string Value { get; set; }

        public ConfigPatch() { Format = "ini"; }
    }

    /// <summary>Ce qui change pour un jeu sous un autre système.</summary>
    public class PlatformOverride
    {
        /// <summary>Le jeu n'a pas de serveur pour ce système.</summary>
        public bool Unsupported { get; set; }
        /// <summary>Pas de serveur Linux natif : la version Windows est téléchargée et lancée avec Wine.</summary>
        public bool Wine { get; set; }
        public string Executable { get; set; }
        public string LaunchScript { get; set; }
        public List<string> DetectAll { get; set; }
        public List<string> DetectAny { get; set; }
        /// <summary>Variables d'environnement ajoutées (ex : LD_LIBRARY_PATH).</summary>
        public Dictionary<string, string> EnvironmentVariables { get; set; }
        /// <summary>Motifs de fichiers des paramètres de type fichier (clé du paramètre → motif).</summary>
        public Dictionary<string, string> FilePatterns { get; set; }
    }
}
