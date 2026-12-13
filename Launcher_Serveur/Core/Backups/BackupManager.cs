using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Launcher_Serveur.Core.Backups
{
    public static class BackupManager
    {
        /// <summary>
        /// Crée un zip des chemins demandés. Les fichiers verrouillés par le serveur sont ouverts en lecture partagée,
        /// et ignorés s'ils sont vraiment inaccessibles. Retourne le chemin du zip.
        /// </summary>
        public static string CreateBackup(string serverFolder, IEnumerable<string> paths, string destinationFolder,
            int keepCount, Action<string> log)
        {
            Directory.CreateDirectory(destinationFolder);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
            string zipPath = Path.Combine(destinationFolder, stamp + ".zip");
            // Deux sauvegardes dans la même seconde (double clic, auto + manuelle) : noms différents
            for (int i = 2; File.Exists(zipPath); i++) zipPath = Path.Combine(destinationFolder, stamp + "_" + i + ".zip");
            string backupRoot = WithSeparator(destinationFolder);

            var sources = paths.ToList();
            if (sources.Count == 0) sources.Add(serverFolder);

            int files = 0, skipped = 0;
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (string source in sources)
                {
                    string entryRoot;
                    if (Directory.Exists(source))
                    {
                        entryRoot = IsInside(source, serverFolder)
                            ? GetRelative(serverFolder, source)
                            : new DirectoryInfo(source).Name;
                        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                        {
                            if (file.StartsWith(backupRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            if (Path.GetFileName(file).Equals(ServerSettings.FileName, StringComparison.OrdinalIgnoreCase) && sources.Count > 1) continue;
                            string entry = CombineEntry(entryRoot, GetRelative(source, file));
                            if (AddFile(zip, file, entry)) files++; else skipped++;
                        }
                    }
                    else if (File.Exists(source))
                    {
                        string entry = IsInside(source, serverFolder) ? GetRelative(serverFolder, source) : Path.GetFileName(source);
                        if (AddFile(zip, source, entry)) files++; else skipped++;
                    }
                    else
                    {
                        if (log != null) log("Sauvegarde : introuvable, ignoré → " + source);
                    }
                }
            }

            if (log != null)
                log(string.Format("Sauvegarde créée : {0} ({1} fichiers{2}).", Path.GetFileName(zipPath), files,
                    skipped > 0 ? ", " + skipped + " ignorés car verrouillés" : ""));

            Prune(destinationFolder, keepCount, log);
            return zipPath;
        }

        /// <summary>Associe chaque dossier racine du zip au dossier où il doit être restauré.</summary>
        public static List<KeyValuePair<string, string>> BuildMapping(string serverFolder, IEnumerable<string> paths)
        {
            var sources = paths.ToList();
            if (sources.Count == 0) sources.Add(serverFolder);
            var map = new List<KeyValuePair<string, string>>();
            foreach (string source in sources)
            {
                string prefix = IsInside(source, serverFolder) ? GetRelative(serverFolder, source) : Path.GetFileName(source.TrimEnd('\\', '/'));
                map.Add(new KeyValuePair<string, string>(prefix.Replace('\\', '/').Trim('/'), Path.GetFullPath(source)));
            }
            return map.OrderByDescending(m => m.Key.Length).ToList();
        }

        /// <summary>
        /// Restaure un zip créé par CreateBackup. Si clearTargets, les dossiers sauvegardés (ex : world) sont vidés avant,
        /// pour ne pas mélanger l'ancien et le nouveau monde.
        /// </summary>
        public static int Restore(string zipPath, List<KeyValuePair<string, string>> mapping, bool clearTargets, Action<string> log)
        {
            if (clearTargets)
            {
                foreach (var m in mapping)
                {
                    if (Directory.Exists(m.Value))
                    {
                        Directory.Delete(m.Value, true);
                        if (log != null) log("Supprimé avant restauration : " + m.Value);
                    }
                }
            }

            int count = 0;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    string name = entry.FullName.Replace('\\', '/');
                    foreach (var m in mapping)
                    {
                        if (!(name == m.Key || name.StartsWith(m.Key + "/", StringComparison.Ordinal) || m.Key.Length == 0)) continue;
                        string rel = m.Key.Length == 0 ? name : name.Substring(m.Key.Length).TrimStart('/');
                        string target = rel.Length == 0 ? m.Value : Path.GetFullPath(Path.Combine(m.Value, rel.Replace('/', Path.DirectorySeparatorChar)));
                        // Protection : jamais en dehors du dossier cible
                        if (target != Path.GetFullPath(m.Value) && !target.StartsWith(WithSeparator(m.Value), StringComparison.OrdinalIgnoreCase)) break;
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        entry.ExtractToFile(target, true);
                        count++;
                        break;
                    }
                }
            }
            if (log != null) log("Restauration : " + count + " fichiers restaurés.");
            return count;
        }

        private static bool AddFile(ZipArchive zip, string file, string entryName)
        {
            try
            {
                using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var entry = zip.CreateEntry(entryName.Replace('\\', '/'), CompressionLevel.Optimal);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using (var output = entry.Open()) input.CopyTo(output);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void Prune(string folder, int keep, Action<string> log)
        {
            try
            {
                var old = new DirectoryInfo(folder).GetFiles("*.zip")
                    .OrderByDescending(f => f.CreationTimeUtc)
                    .Skip(Math.Max(1, keep))
                    .ToList();
                foreach (var f in old)
                {
                    f.Delete();
                    if (log != null) log("Ancienne sauvegarde supprimée : " + f.Name);
                }
            }
            catch { }
        }

        private static bool IsInside(string path, string folder)
        {
            string p = WithSeparator(path);
            string f = WithSeparator(folder);
            return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetRelative(string folder, string path)
        {
            string f = WithSeparator(folder);
            string p = Path.GetFullPath(path);
            return p.StartsWith(f, StringComparison.OrdinalIgnoreCase) ? p.Substring(f.Length) : Path.GetFileName(p);
        }

        private static string CombineEntry(string root, string relative)
        {
            if (string.IsNullOrEmpty(root)) return relative;
            return root.TrimEnd('\\', '/') + "/" + relative;
        }

        /// <summary>Chemin complet terminé par le séparateur du système (\ sous Windows, / sous Linux).</summary>
        private static string WithSeparator(string path)
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        }
    }
}
