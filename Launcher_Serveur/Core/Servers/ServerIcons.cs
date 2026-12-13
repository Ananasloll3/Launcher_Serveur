using System;
using System.Collections.Concurrent;
using System.IO;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// Icône d'un serveur. Pour Minecraft Java c'est « server-icon.png » (celle que les joueurs voient dans la liste
    /// des serveurs du jeu) ; pour les autres jeux, « launcher_icon.png » dans le dossier du serveur.
    /// </summary>
    public static class ServerIcons
    {
        public const string LauncherIconFile = "launcher_icon.png";
        public const string MinecraftIconFile = "server-icon.png";
        private const int MaxBytes = 512 * 1024;

        private static readonly ConcurrentDictionary<string, Tuple<DateTime, string>> cache = new ConcurrentDictionary<string, Tuple<DateTime, string>>(StringComparer.OrdinalIgnoreCase);

        private static string[] Candidates(ServerInstance s)
        {
            return new[] { Path.Combine(s.Folder, LauncherIconFile), Path.Combine(s.WorkDir, MinecraftIconFile) };
        }

        /// <summary>L'icône en « data:image/png;base64,… », ou null s'il n'y en a pas.</summary>
        public static string GetDataUrl(ServerInstance s)
        {
            foreach (string path in Candidates(s))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length == 0 || info.Length > MaxBytes) continue;
                    Tuple<DateTime, string> cached;
                    if (cache.TryGetValue(path, out cached) && cached.Item1 == info.LastWriteTimeUtc) return cached.Item2;
                    byte[] bytes = File.ReadAllBytes(path);
                    if (!IsPng(bytes)) continue;
                    string url = "data:image/png;base64," + Convert.ToBase64String(bytes);
                    cache[path] = Tuple.Create(info.LastWriteTimeUtc, url);
                    return url;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Change l'icône (PNG déjà redimensionné en 64×64 par l'interface). null = retirer l'icône.</summary>
        public static void Set(ServerInstance s, byte[] png)
        {
            string target = s.CanWake ? Path.Combine(s.WorkDir, MinecraftIconFile) : Path.Combine(s.Folder, LauncherIconFile);
            if (png == null)
            {
                foreach (string path in Candidates(s)) if (File.Exists(path)) File.Delete(path);
                return;
            }
            if (png.Length > MaxBytes || !IsPng(png)) throw new InvalidOperationException("Image invalide (PNG de 512 Ko maximum).");
            // Une seule icône à la fois
            foreach (string path in Candidates(s)) if (!path.Equals(target, StringComparison.OrdinalIgnoreCase) && File.Exists(path)) File.Delete(path);
            File.WriteAllBytes(target, png);
        }

        private static bool IsPng(byte[] b)
        {
            return b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;
        }
    }
}
