using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>Petites différences entre Windows et Linux, au même endroit.</summary>
    public static class Os
    {
        public static bool Windows { get { return OperatingSystem.IsWindows(); } }

        /// <summary>Chemin complet d'un programme trouvé dans le PATH, ou null.</summary>
        public static string Which(string name)
        {
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string full = Path.Combine(dir, Exe(name));
                if (File.Exists(full)) return full;
            }
            return null;
        }

        /// <summary>Wine (pour lancer un serveur Windows sous Linux), ou null s'il n'est pas installé.</summary>
        public static string Wine() { return Which("wine") ?? Which("wine64"); }

        /// <summary>Commande pour installer Wine, selon la distribution.</summary>
        public static string WineInstallHint()
        {
            if (Which("apt-get") != null) return "sudo dpkg --add-architecture i386 && sudo apt update && sudo apt install wine wine64 xvfb";
            if (Which("dnf") != null) return "sudo dnf install wine xorg-x11-server-Xvfb";
            if (Which("pacman") != null) return "sudo pacman -S wine xorg-server-xvfb";
            return "installe « wine » et « xvfb » avec le gestionnaire de paquets de ta distribution";
        }

        /// <summary>Nom d'un exécutable : « java » → « java.exe » sous Windows.</summary>
        public static string Exe(string name) { return Windows ? name + ".exe" : name; }

        /// <summary>Chemin avec le bon séparateur (les profils de jeux sont écrits avec « \ »).</summary>
        public static string NativePath(string path)
        {
            if (path == null) return null;
            return Windows ? path.Replace('/', '\\') : path.Replace('\\', '/');
        }

        /// <summary>Nom du système pour les téléchargements (Adoptium…).</summary>
        public static string Name { get { return Windows ? "windows" : OperatingSystem.IsMacOS() ? "mac" : "linux"; } }

        public static bool Arm64 { get { return RuntimeInformation.OSArchitecture == Architecture.Arm64; } }

        /// <summary>Rend un fichier exécutable (Linux).</summary>
        public static void MakeExecutable(string path)
        {
            if (Windows || !File.Exists(path)) return;
            try
            {
                var mode = File.GetUnixFileMode(path);
                File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            catch { }
        }

        /// <summary>
        /// Dossier temporaire du launcher, à lui seul (dans ses données, pas dans /tmp partagé avec les autres comptes de la machine :
        /// un autre compte pourrait y préparer un fichier ou un lien à la place de ce que le launcher télécharge).
        /// </summary>
        public static string PrivateTemp(string sub = null)
        {
            string folder = System.IO.Path.Combine(Storage.AppSettings.AppDataFolder, "tmp");
            if (!string.IsNullOrEmpty(sub)) folder = System.IO.Path.Combine(folder, sub);
            Directory.CreateDirectory(folder);
            MakePrivate(folder);
            return folder;
        }

        /// <summary>Nom de fichier temporaire unique dans le dossier temporaire du launcher.</summary>
        public static string PrivateTempFile(string name)
        {
            return System.IO.Path.Combine(PrivateTemp(), Guid.NewGuid().ToString("N").Substring(0, 8) + "_" + name);
        }

        /// <summary>Fichier lisible seulement par son propriétaire (Linux) : réglages, clés…</summary>
        public static void MakePrivate(string path)
        {
            if (Windows) return;
            try
            {
                if (File.Exists(path)) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                else if (Directory.Exists(path)) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { }
        }

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int SysKill(int pid, int signal);

        /// <summary>Envoie un signal (Linux) : 2 = SIGINT (comme Ctrl+C), 15 = SIGTERM.</summary>
        public static bool Signal(int pid, int signal)
        {
            if (Windows) return false;
            try { return SysKill(pid, signal) == 0; } catch { return false; }
        }
    }
}
