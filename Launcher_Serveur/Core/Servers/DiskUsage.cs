using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Launcher_Serveur.Core.Platform;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>Un disque utilisé par le launcher.</summary>
    public class DriveUsageVm
    {
        public string Name { get; set; }
        /// <summary>Ce que le launcher y range (« serveurs, sauvegardes »).</summary>
        public string Uses { get; set; }
        public long Free { get; set; }
        public long Total { get; set; }
        public bool Low { get; set; }
    }

    /// <summary>Place prise par un serveur.</summary>
    public class ServerUsageVm
    {
        public string Server { get; set; }
        public long Worlds { get; set; }
        public long Backups { get; set; }
        public int BackupCount { get; set; }
        public long Logs { get; set; }
        public long OldVersions { get; set; }
        /// <summary>Dossier du serveur entier + ses sauvegardes.</summary>
        public long Total { get; set; }
    }

    /// <summary>Espace disque : disques utilisés, place prise par chaque serveur, nettoyage.</summary>
    public static class DiskUsage
    {
        public const int OldLogDays = 30;

        private static IEnumerable<KeyValuePair<string, string>> Locations(AppSettings app)
        {
            if (!string.IsNullOrWhiteSpace(app.RootFolder)) yield return new KeyValuePair<string, string>(app.RootFolder, "serveurs");
            yield return new KeyValuePair<string, string>(app.GetBackupRoot(), "sauvegardes");
            yield return new KeyValuePair<string, string>(AppSettings.AppDataFolder, "Java et extensions");
        }

        /// <summary>Disques où le launcher écrit (un seul par disque, même s'il y range plusieurs choses).</summary>
        public static List<DriveUsageVm> Drives(AppSettings app)
        {
            var result = new List<DriveUsageVm>();
            var byRoot = new Dictionary<string, DriveUsageVm>(StringComparer.OrdinalIgnoreCase);
            foreach (var loc in Locations(app))
            {
                try
                {
                    string path = ExistingParent(Path.GetFullPath(loc.Key));
                    if (path == null) continue;
                    var drive = DriveOf(path);
                    if (drive == null || !drive.IsReady) continue;
                    DriveUsageVm vm;
                    if (!byRoot.TryGetValue(drive.RootDirectory.FullName, out vm))
                    {
                        vm = new DriveUsageVm
                        {
                            Name = drive.Name,
                            Free = drive.AvailableFreeSpace,
                            Total = drive.TotalSize,
                            Low = drive.AvailableFreeSpace < (long)Math.Max(1, app.AlertDiskGb) * 1024 * 1024 * 1024,
                            Uses = loc.Value,
                        };
                        byRoot[drive.RootDirectory.FullName] = vm;
                        result.Add(vm);
                    }
                    else if (!vm.Uses.Split(new[] { ", " }, StringSplitOptions.None).Contains(loc.Value)) vm.Uses += ", " + loc.Value;
                }
                catch { }
            }
            return result;
        }

        private static string ExistingParent(string path)
        {
            while (!string.IsNullOrEmpty(path) && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(path) ? null : path;
        }

        /// <summary>Disque qui contient ce dossier (Linux : le point de montage le plus précis).</summary>
        private static DriveInfo DriveOf(string path)
        {
            if (Os.Windows) return new DriveInfo(Path.GetPathRoot(path));
            DriveInfo best = null;
            foreach (var d in DriveInfo.GetDrives())
            {
                string root = d.RootDirectory.FullName.TrimEnd('/') + "/";
                if (!(path.TrimEnd('/') + "/").StartsWith(root, StringComparison.Ordinal)) continue;
                if (best == null || root.Length > best.RootDirectory.FullName.TrimEnd('/').Length + 1) best = d;
            }
            return best;
        }

        /// <summary>Place prise par chaque serveur (peut prendre quelques secondes : à appeler hors de l'interface).</summary>
        public static List<ServerUsageVm> Servers(ServerManager manager)
        {
            var list = new List<ServerUsageVm>();
            foreach (var s in manager.Servers)
            {
                var vm = new ServerUsageVm { Server = s.Name };
                try
                {
                    foreach (string b in s.Profile.BackupPaths)
                    {
                        string p = PathHelper.Resolve(s.WorkDir, s.Expand(b));
                        vm.Worlds += Directory.Exists(p) ? Size(p) : File.Exists(p) ? new FileInfo(p).Length : 0;
                    }
                    foreach (string dir in LogFolders(s)) vm.Logs += Size(dir);
                    var backups = s.ListBackups();
                    vm.Backups = backups.Sum(f => f.Length);
                    vm.BackupCount = backups.Count;
                    string old = Path.Combine(s.BackupFolder, "anciennes-versions");
                    if (Directory.Exists(old)) vm.OldVersions = Size(old);
                    vm.Total = Size(s.Folder) + vm.Backups + vm.OldVersions;
                }
                catch { }
                list.Add(vm);
            }
            return list.OrderByDescending(x => x.Total).ToList();
        }

        private static IEnumerable<string> LogFolders(ServerInstance s)
        {
            foreach (string name in new[] { "logs", "crash-reports" })
            {
                string dir = Path.Combine(s.WorkDir, name);
                if (Directory.Exists(dir)) yield return dir;
            }
        }

        public static long Size(string dir)
        {
            long total = 0;
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    try { total += f.Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        /// <summary>Vieux logs et rapports de crash (plus de 30 jours), sauf ceux en cours d'écriture.</summary>
        private static IEnumerable<FileInfo> OldLogs(ServerManager manager)
        {
            var limit = DateTime.Now.AddDays(-OldLogDays);
            foreach (var s in manager.Servers)
                foreach (string dir in LogFolders(s))
                {
                    IEnumerable<FileInfo> files;
                    try { files = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).ToList(); }
                    catch { continue; }
                    foreach (var f in files)
                    {
                        if (f.Name.Equals("latest.log", StringComparison.OrdinalIgnoreCase) || f.Name.Equals("debug.log", StringComparison.OrdinalIgnoreCase)) continue;
                        if (f.LastWriteTime < limit) yield return f;
                    }
                }
        }

        public static long OldLogsSize(ServerManager manager)
        {
            return OldLogs(manager).Sum(f => { try { return f.Length; } catch { return 0L; } });
        }

        /// <summary>Supprime les vieux logs. Retourne la place libérée.</summary>
        public static long CleanOldLogs(ServerManager manager)
        {
            long freed = 0;
            foreach (var f in OldLogs(manager).ToList())
            {
                try { long len = f.Length; f.Delete(); freed += len; } catch { }
            }
            return freed;
        }

        /// <summary>Anciennes versions de serveurs gardées après une mise à jour, sauf celle qui permet encore d'annuler la dernière.</summary>
        private static IEnumerable<DirectoryInfo> OldVersionFolders(ServerManager manager)
        {
            foreach (var s in manager.Servers)
            {
                string root = Path.Combine(s.BackupFolder, "anciennes-versions");
                if (!Directory.Exists(root)) continue;
                var c = s.Settings.LastVersionChange;
                string keep = c != null && !c.RolledBack && !c.Failed && !string.IsNullOrEmpty(c.OldJarCopy) ? Path.GetDirectoryName(c.OldJarCopy) : null;
                DirectoryInfo[] dirs;
                try { dirs = new DirectoryInfo(root).GetDirectories(); } catch { continue; }
                foreach (var d in dirs)
                    if (keep == null || !string.Equals(d.FullName.TrimEnd(Path.DirectorySeparatorChar), keep.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                        yield return d;
            }
        }

        public static long OldVersionsSize(ServerManager manager)
        {
            return OldVersionFolders(manager).Sum(d => Size(d.FullName));
        }

        public static long CleanOldVersions(ServerManager manager)
        {
            long freed = 0;
            foreach (var d in OldVersionFolders(manager).ToList())
            {
                long size = Size(d.FullName);
                try { d.Delete(true); freed += size; } catch { }
            }
            return freed;
        }
    }
}
