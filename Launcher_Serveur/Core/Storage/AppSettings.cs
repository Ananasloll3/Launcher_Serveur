using System;
using System.Collections.Generic;
using System.IO;

namespace Launcher_Serveur.Core.Storage
{
    /// <summary>Paramètres globaux du launcher (%AppData%\Launcher_Serveur\settings.json).</summary>
    public class AppSettings
    {
        /// <summary>
        /// Dossier des données du launcher. Windows : %APPDATA%\Launcher_Serveur.
        /// Linux : $LSRV_HOME, sinon ~/.local/share/lsrv.
        /// </summary>
        public static readonly string AppDataFolder = DataFolder();

        private static string DataFolder()
        {
            string custom = Environment.GetEnvironmentVariable("LSRV_HOME");
            if (!string.IsNullOrWhiteSpace(custom)) return Path.GetFullPath(custom);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Launcher_Serveur");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "lsrv");
        }

        public static string FilePath { get { return Path.Combine(AppDataFolder, "settings.json"); } }

        public string RootFolder { get; set; }
        /// <summary>Langue de l'interface : « fr », « en » ou « zh » (null : celle du système).</summary>
        public string Language { get; set; }

        /// <summary>Langue à utiliser (celle choisie, sinon celle du système).</summary>
        public string UiLanguage { get { return Platform.Tr.Normalize(Language) ?? Platform.Tr.SystemLanguage(); } }
        public string JavaPath { get; set; }
        public string SteamCmdPath { get; set; }

        /// <summary>Dossier des sauvegardes. Vide = &lt;dossier des serveurs&gt;\_Backups.</summary>
        public string BackupFolder { get; set; }

        public int MaxConsoleLines { get; set; }

        /// <summary>Réduire dans la zone de notification (à côté de l'horloge) au lieu de la barre des tâches.</summary>
        public bool MinimizeToTray { get; set; }

        /// <summary>Copies des sauvegardes ailleurs que sur ce PC (dossier partagé, Google Drive, WebDAV…).</summary>
        public List<Backups.BackupDestination> BackupDestinations { get; set; } = new List<Backups.BackupDestination>();

        /// <summary>Clé API CurseForge (facultative, gratuite sur console.curseforge.com).</summary>
        public string CurseForgeApiKey { get; set; }
        /// <summary>Clé Steam Web API (facultative) : recherche dans le Workshop.</summary>
        public string SteamWebApiKey { get; set; }
        /// <summary>La clé playit.gg a été créée par le launcher (on peut la supprimer en déliant le compte).</summary>
        public bool TunnelSecretCreatedByLauncher { get; set; }

        // Bot Discord (facultatif)
        public bool DiscordBotEnabled { get; set; }
        /// <summary>Jeton du bot, chiffré pour ce compte Windows.</summary>
        public string DiscordBotToken { get; set; }
        /// <summary>Rôles Discord → rôle dans le launcher (null = réglages par défaut).</summary>
        public List<Discord.DiscordRoleRule> DiscordBotRules { get; set; }
        /// <summary>Adresse donnée par /ip.</summary>
        public string DiscordBotAddress { get; set; }
        public string DiscordBotApplicationId { get; set; }
        /// <summary>
        /// Serveurs Discord où le bot répond (identifiants). Un bot Discord est public par défaut : n'importe qui peut l'ajouter
        /// à son propre serveur. Sans cette liste, ses admins auraient les droits « Admins du serveur Discord ».
        /// null : pas encore réglé (le premier serveur rejoint est autorisé tout seul).
        /// </summary>
        public List<string> DiscordBotGuilds { get; set; }

        // Vrai certificat HTTPS pour l'interface web (Let's Encrypt)
        /// <summary>null (certificat du launcher), « duckdns » ou « domain ».</summary>
        public string WebCertMode { get; set; }
        /// <summary>Ex : monserveur.duckdns.org</summary>
        public string WebCertDomain { get; set; }
        /// <summary>Jeton DuckDNS, chiffré.</summary>
        public string DuckDnsToken { get; set; }

        /// <summary>Interface web (navigateur / téléphone).</summary>
        public bool WebEnabled { get; set; }
        public int WebPort { get; set; }

        /// <summary>Alertes : mémoire du PC, serveur qui rame, disque, crashs.</summary>
        public bool AlertsEnabled { get; set; }
        public bool AlertOnRam { get; set; }
        public int AlertRamPercent { get; set; }
        public bool AlertOnLag { get; set; }
        public bool AlertOnDisk { get; set; }
        public int AlertDiskGb { get; set; }
        public bool DiscordOnAlerts { get; set; }

        /// <summary>Dépôt GitHub d'où viennent les mises à jour du launcher (ex : https://github.com/pseudo/Launcher_Serveur).</summary>
        public string UpdateRepoUrl { get; set; }

        // Extensions
        /// <summary>Extensions installées mais désactivées (id).</summary>
        public List<string> DisabledExtensions { get; set; } = new List<string>();
        /// <summary>Thème choisi (id d'une extension « theme »), null = thème du launcher.</summary>
        public string Theme { get; set; }
        /// <summary>Adresse du catalogue d'extensions (vide = celui du dépôt GitHub du launcher).</summary>
        public string ExtensionCatalogUrl { get; set; }
        /// <summary>Télécharger les mises à jour automatiquement (l'installation se fait au redémarrage).</summary>
        public bool AutoDownloadUpdates { get; set; }

        /// <summary>Webhook Discord (Paramètres du salon → Intégrations → Webhooks).</summary>
        public string DiscordWebhook { get; set; }
        public bool DiscordOnStart { get; set; }
        public bool DiscordOnStop { get; set; }
        public bool DiscordOnCrash { get; set; }
        public bool DiscordOnPlayers { get; set; }

        // ── Accès à distance ──
        public bool RemoteEnabled { get; set; }
        /// <summary>Interface web : double authentification obligatoire pour les Admin et Propriétaires.</summary>
        public bool WebTwoFactorRequired { get; set; } = true;
        public int RemotePort { get; set; }
        public string RemoteHostName { get; set; }
        /// <summary>Adresses ajoutées à la main (tunnel playit.gg / ngrok, nom de domaine, DynDNS…), avec ou sans :port.</summary>
        public List<string> RemoteCustomAddresses { get; set; }
        /// <summary>Serveurs d'amis enregistrés (côté client).</summary>
        public List<Remote.SavedConnection> SavedConnections { get; set; }

        public AppSettings()
        {
            RemotePort = 27500;
            RemoteHostName = "";
            RemoteCustomAddresses = new List<string>();
            SavedConnections = new List<Remote.SavedConnection>();
            MinimizeToTray = true;
            UpdateRepoUrl = "";
            AutoDownloadUpdates = true;
            AlertsEnabled = AlertOnRam = AlertOnLag = AlertOnDisk = DiscordOnAlerts = true;
            AlertRamPercent = 10;
            WebPort = 27580;
            AlertDiskGb = 5;
            DiscordWebhook = "";
            DiscordOnStart = true;
            DiscordOnStop = true;
            DiscordOnCrash = true;
            DiscordOnPlayers = true;
            RootFolder = "";
            JavaPath = "";
            SteamCmdPath = "";
            BackupFolder = "";
            MaxConsoleLines = 5000;
        }

        public string GetBackupRoot()
        {
            if (!string.IsNullOrWhiteSpace(BackupFolder)) return BackupFolder;
            if (string.IsNullOrWhiteSpace(RootFolder)) return Path.Combine(AppDataFolder, "Backups");
            return Path.Combine(RootFolder, "_Backups");
        }

        public static AppSettings Load()
        {
            var loaded = Json.Load<AppSettings>(FilePath);
            var s = loaded ?? new AppSettings();
            // Launcher déjà utilisé avant les traductions : il reste en français (nouvelle installation : langue du système)
            if (loaded != null && s.Language == null) s.Language = Platform.Tr.French;
            if (s.MaxConsoleLines < 500) s.MaxConsoleLines = 5000;
            if (s.RemotePort <= 0) s.RemotePort = 27500;
            if (s.RemoteCustomAddresses == null) s.RemoteCustomAddresses = new List<string>();
            if (s.SavedConnections == null) s.SavedConnections = new List<Remote.SavedConnection>();
            if (s.RemoteHostName == null) s.RemoteHostName = "";
            if (s.BackupDestinations == null) s.BackupDestinations = new List<Backups.BackupDestination>();
            if (s.DisabledExtensions == null) s.DisabledExtensions = new List<string>();
            return s;
        }

        public void Save()
        {
            Json.Save(FilePath, this);
            // Linux : le fichier contient des clés (Discord, CurseForge…) : lisible par son propriétaire seulement
            Platform.Os.MakePrivate(FilePath);
        }
    }
}
