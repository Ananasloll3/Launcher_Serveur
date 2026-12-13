using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Launcher_Serveur.Core.Games
{
    /// <summary>Charge les profils de jeux et reconnaît le jeu d'un dossier de serveur.</summary>
    public class ProfileManager
    {
        public static string ProfilesFolder { get { return Path.Combine(AppSettings.AppDataFolder, "Profiles"); } }

        public List<GameProfile> Profiles { get; private set; }

        public ProfileManager()
        {
            Profiles = new List<GameProfile>();
        }

        public void Load()
        {
            Directory.CreateDirectory(ProfilesFolder);

            // Écrit (ou met à jour) les profils intégrés
            foreach (var builtIn in BuiltInProfiles.GetAll())
            {
                string path = Path.Combine(ProfilesFolder, builtIn.Id + ".json");
                var existing = Json.Load<GameProfile>(path);
                if (existing == null || existing.Version < builtIn.Version)
                {
                    try { Json.Save(path, builtIn); } catch { }
                }
            }

            var loaded = new Dictionary<string, GameProfile>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(ProfilesFolder, "*.json"))
            {
                var p = Json.Load<GameProfile>(file);
                if (p == null || string.IsNullOrWhiteSpace(p.Id)) continue;
                Normalize(p);
                if (!ApplyPlatform(p)) continue;
                loaded[p.Id] = p;
            }

            // Si l'écriture a échoué, on garde au moins les profils intégrés
            foreach (var builtIn in BuiltInProfiles.GetAll())
                if (!loaded.ContainsKey(builtIn.Id) && ApplyPlatform(builtIn)) loaded[builtIn.Id] = builtIn;

            Profiles = loaded.Values.OrderByDescending(p => p.Priority).ThenBy(p => p.Name).ToList();
        }

        /// <summary>Sous Linux : remplace l'exécutable, les scripts… par ceux de Linux. false = jeu indisponible sous ce système.</summary>
        private static bool ApplyPlatform(GameProfile p)
        {
            if (Platform.Os.Windows) return true;
            var o = p.Linux;
            if (o == null) return true;
            if (o.Unsupported) return false;
            p.RunsWithWine = o.Wine;
            if (o.Executable != null) p.Executable = o.Executable;
            if (o.LaunchScript != null) p.LaunchScript = o.LaunchScript;
            if (o.DetectAll != null) p.DetectAll = o.DetectAll;
            if (o.DetectAny != null) p.DetectAny = o.DetectAny;
            if (o.EnvironmentVariables != null)
                foreach (var kv in o.EnvironmentVariables) p.EnvironmentVariables[kv.Key] = kv.Value;
            if (o.FilePatterns != null)
                foreach (var param in p.Parameters)
                {
                    string pattern;
                    if (o.FilePatterns.TryGetValue(param.Key, out pattern)) param.FilePattern = pattern;
                }
            return true;
        }

        private static void Normalize(GameProfile p)
        {
            if (p.DetectAll == null) p.DetectAll = new List<string>();
            if (p.DetectAny == null) p.DetectAny = new List<string>();
            if (p.Parameters == null) p.Parameters = new List<ProfileParameter>();
            if (p.EnvironmentVariables == null) p.EnvironmentVariables = new Dictionary<string, string>();
            if (p.ConfigFiles == null) p.ConfigFiles = new List<string>();
            if (p.BackupPaths == null) p.BackupPaths = new List<string>();
            if (p.BaseArguments == null) p.BaseArguments = "";
            if (p.PlayerCommands == null) p.PlayerCommands = new List<QuickCommand>();
            if (p.QuickCommands == null) p.QuickCommands = new List<QuickCommand>();
            if (p.ConfigPatches == null) p.ConfigPatches = new List<ConfigPatch>();
            if (p.Rcon != null && p.Rcon.PollSeconds < 5) p.Rcon.PollSeconds = 30;
            if (string.IsNullOrWhiteSpace(p.StopMethod)) p.StopMethod = "stdin";
            if (p.StopTimeoutSeconds <= 0) p.StopTimeoutSeconds = 60;
            if (string.IsNullOrWhiteSpace(p.Name)) p.Name = p.Id;
            foreach (var param in p.Parameters)
            {
                if (param.Choices == null) param.Choices = new List<string>();
                if (param.Default == null) param.Default = "";
                if (param.ArgFormat == null) param.ArgFormat = "";
                if (string.IsNullOrWhiteSpace(param.Type)) param.Type = "text";
                if (string.IsNullOrWhiteSpace(param.Label)) param.Label = param.Key;
            }
        }

        public GameProfile Get(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            return Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public GameProfile Detect(string folder)
        {
            string baseDir;
            return Detect(folder, out baseDir);
        }

        /// <summary>
        /// Reconnaît le jeu. Cherche d'abord à la racine du dossier, puis dans les sous-dossiers (2 niveaux),
        /// pour les serveurs rangés dans un sous-dossier (ex : MonServeur\server\…). baseDir = dossier où le jeu a été trouvé.
        /// </summary>
        public GameProfile Detect(string folder, out string baseDir)
        {
            baseDir = folder;
            foreach (var profile in Profiles)
                if (Matches(profile, folder)) return profile;

            foreach (string dir in PathHelper.SubDirectories(folder, 2))
            {
                foreach (var profile in Profiles)
                {
                    if (profile.DetectAll.Count == 0 && profile.DetectAny.Count == 0) continue; // « Personnalisé » : seulement à la racine
                    if (Matches(profile, dir)) { baseDir = dir; return profile; }
                }
            }
            return Get("custom") ?? Profiles.LastOrDefault();
        }

        /// <summary>Dossier où se trouvent les fichiers du jeu pour un profil donné (racine ou sous-dossier).</summary>
        public static string FindBaseDir(GameProfile profile, string folder)
        {
            if (profile.DetectAll.Count == 0 && profile.DetectAny.Count == 0) return folder;
            if (Matches(profile, folder)) return folder;
            foreach (string dir in PathHelper.SubDirectories(folder, 2))
                if (Matches(profile, dir)) return dir;
            return folder;
        }

        private static bool Matches(GameProfile profile, string dir)
        {
            bool all = profile.DetectAll.All(pattern => PathHelper.PatternExists(dir, pattern));
            bool any = profile.DetectAny.Count == 0 || profile.DetectAny.Any(pattern => PathHelper.PatternExists(dir, pattern));
            return all && any;
        }
    }
}
