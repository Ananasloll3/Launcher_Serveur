using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Launcher_Serveur.Core.Platform
{
    public static class PathHelper
    {
        /// <summary>Vrai si un fichier (ou dossier) correspondant au motif existe dans le dossier.</summary>
        public static bool PatternExists(string folder, string pattern)
        {
            try
            {
                string full = Resolve(folder, pattern);
                string dir = Path.GetDirectoryName(full);
                string name = Path.GetFileName(full);
                if (!Directory.Exists(dir)) return false;
                if (name.IndexOf('*') < 0 && name.IndexOf('?') < 0)
                    return File.Exists(full) || Directory.Exists(full);
                return Directory.EnumerateFiles(dir, name).Any();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Sous-dossiers jusqu'à une certaine profondeur (largeur d'abord), sans les dossiers lourds connus.</summary>
        public static IEnumerable<string> SubDirectories(string folder, int maxDepth)
        {
            var queue = new Queue<KeyValuePair<string, int>>();
            queue.Enqueue(new KeyValuePair<string, int>(folder, 0));
            while (queue.Count > 0)
            {
                var item = queue.Dequeue();
                if (item.Value >= maxDepth) continue;
                string[] subs;
                try { subs = Directory.GetDirectories(item.Key); } catch { continue; }
                foreach (string sub in subs)
                {
                    string name = Path.GetFileName(sub).ToLowerInvariant();
                    if (name.StartsWith(".", StringComparison.Ordinal) || name == "libraries" || name == "mods" || name == "plugins" || name == "logs"
                        || name == "world" || name == "worlds" || name == "cache" || name == "steamapps" || name == "crash-reports")
                        continue;
                    yield return sub;
                    queue.Enqueue(new KeyValuePair<string, int>(sub, item.Value + 1));
                }
            }
        }

        /// <summary>Cherche un fichier par son nom dans le dossier puis dans ses sous-dossiers.</summary>
        public static string FindFileRecursive(string folder, string fileName, int maxDepth)
        {
            try
            {
                string direct = Path.Combine(folder, fileName);
                if (File.Exists(direct)) return direct;
                foreach (string dir in SubDirectories(folder, maxDepth))
                {
                    string candidate = Path.Combine(dir, fileName);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Transforme un chemin relatif au serveur (ou avec %VARIABLES%) en chemin absolu.</summary>
        public static string Resolve(string folder, string path)
        {
            path = Os.NativePath(Environment.ExpandEnvironmentVariables(path ?? ""));
            if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
            return Path.GetFullPath(Path.Combine(folder, path));
        }

        /// <summary>Liste les fichiers correspondant à un ou plusieurs motifs séparés par « ; ».</summary>
        public static List<string> FindFiles(string folder, string patterns)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(patterns) || !Directory.Exists(folder)) return result;
            foreach (string pattern in patterns.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try { result.AddRange(Directory.GetFiles(folder, pattern.Trim()).Select(Path.GetFileName)); }
                catch { }
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f).ToList();
        }

        /// <summary>Choisit le fichier le plus probable (ex : le .jar du serveur plutôt que l'installeur).</summary>
        public static string PickBestFile(string folder, string patterns)
        {
            var files = FindFiles(folder, patterns);
            if (files.Count == 0) return "";
            return files
                .OrderByDescending(f => Score(f))
                .ThenByDescending(f => { try { return new FileInfo(Path.Combine(folder, f)).Length; } catch { return 0L; } })
                .First();
        }

        private static int Score(string fileName)
        {
            string n = fileName.ToLowerInvariant();
            int score = 0;
            if (n.Contains("installer") || n.Contains("uninstall") || n.Contains("crash") || n.Contains("unitycrashhandler")) score -= 100;
            if (n.Contains("server")) score += 10;
            if (n.Contains("fabric-server") || n.Contains("quilt-server-launch")) score += 20;
            if (n.StartsWith("forge", StringComparison.Ordinal) && !n.Contains("installer")) score += 25; // vieux Forge (1.12…) : forge-…-universal.jar
            if (n.StartsWith("minecraft_server", StringComparison.Ordinal)) score -= 3;
            if (n.StartsWith("paper", StringComparison.Ordinal) || n.StartsWith("purpur", StringComparison.Ordinal) || n.StartsWith("spigot", StringComparison.Ordinal) || n.StartsWith("folia", StringComparison.Ordinal)) score += 15;
            if (n.EndsWith(".exe", StringComparison.Ordinal)) score += 2;
            return score;
        }
    }
}
