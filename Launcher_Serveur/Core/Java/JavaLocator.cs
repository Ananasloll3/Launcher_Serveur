using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Launcher_Serveur.Core.Java
{
    public class JavaInstall
    {
        public string Path { get; set; }
        public string Version { get; set; }
        public int Major { get; set; }
        public string Vendor { get; set; }

        public string Display
        {
            get { return "Java " + Version + (string.IsNullOrEmpty(Vendor) ? "" : " (" + Vendor + ")") + " — " + Path; }
        }

        public string ShortDisplay
        {
            get { return "Java " + Version + (string.IsNullOrEmpty(Vendor) ? "" : " (" + Vendor + ")"); }
        }
    }

    /// <summary>
    /// Trouve toutes les installations de Java du PC : JAVA_HOME, PATH, registre, dossiers d'installation classiques
    /// (Oracle, Adoptium, Zulu, Microsoft, Corretto…), Java embarqués par les launchers Minecraft (officiel, CurseForge,
    /// Modrinth, Prism…) et les Java téléchargés par ce launcher.
    /// </summary>
    public static class JavaLocator
    {
        public static string ManagedFolder { get { return System.IO.Path.Combine(AppSettings.AppDataFolder, "java"); } }

        private static List<JavaInstall> cache;
        private static readonly object Sync = new object();

        public static List<JavaInstall> GetAll(bool refresh = false)
        {
            lock (Sync)
            {
                if (cache == null || refresh) cache = Scan();
                return cache.ToList();
            }
        }

        /// <summary>Lance la recherche des Java en arrière-plan (au démarrage, pour que l'interface n'attende pas).</summary>
        public static void GetAllAsyncWarmup()
        {
            Task.Run(() => GetAll());
        }

        /// <summary>Choisit le meilleur Java pour une version requise (0 = inconnue → le plus récent).</summary>
        public static JavaInstall FindBest(int required)
        {
            var all = GetAll();
            if (all.Count == 0) return null;
            if (required <= 0) return all.OrderByDescending(j => j.Major).First();

            var exact = all.FirstOrDefault(j => j.Major == required);
            if (exact != null) return exact;

            // Java 8 : les vieux serveurs (Forge 1.12…) plantent souvent avec un Java plus récent
            if (required == 8) return null;

            // Sinon le plus petit Java compatible (un Java trop récent peut casser certains mods)
            return all.Where(j => j.Major >= required).OrderBy(j => j.Major).FirstOrDefault();
        }

        public static int ParseMajor(string version)
        {
            if (string.IsNullOrEmpty(version)) return 0;
            var m = Regex.Match(version, @"^(\d+)(?:\.(\d+))?");
            if (!m.Success) return 0;
            int first = int.Parse(m.Groups[1].Value);
            if (first == 1 && m.Groups[2].Success) return int.Parse(m.Groups[2].Value); // 1.8.0_392 → 8
            return first;
        }

        // ───────────────────────── Recherche ─────────────────────────

        private static List<JavaInstall> Scan()
        {
            var exes = new List<string>();

            // Variables d'environnement
            AddHome(exes, Environment.GetEnvironmentVariable("JAVA_HOME"));
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try { AddExe(exes, System.IO.Path.Combine(dir.Trim().Trim('"'), JavaExe)); } catch { }
            }

            if (!Os.Windows)
            {
                // Linux : paquets de la distribution, SDKMAN, IntelliJ, installations manuelles
                foreach (string folder in new[] { "/usr/lib/jvm", "/usr/java", "/usr/local/java", "/opt/java", "/opt" })
                    SearchFolder(exes, folder, 2);
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                SearchFolder(exes, System.IO.Path.Combine(home, ".sdkman", "candidates", "java"), 2);
                SearchFolder(exes, System.IO.Path.Combine(home, ".jdks"), 2);
                SearchFolder(exes, ManagedFolder, 4);
                return Finish(exes);
            }

            // Registre
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                foreach (string root in new[] { @"SOFTWARE\JavaSoft", @"SOFTWARE\Eclipse Adoptium", @"SOFTWARE\Eclipse Foundation",
                                                @"SOFTWARE\AdoptOpenJDK", @"SOFTWARE\Azul Systems", @"SOFTWARE\Microsoft\JDK",
                                                @"SOFTWARE\BellSoft", @"SOFTWARE\Amazon Corretto" })
                {
                    try
                    {
                        using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                        using (var key = hklm.OpenSubKey(root))
                            if (key != null) ScanRegistry(key, exes, 0);
                    }
                    catch { }
                }
            }

            // Dossiers d'installation classiques
            var programFiles = new[]
            {
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            }.Where(p => !string.IsNullOrEmpty(p)).Distinct();
            foreach (string pf in programFiles)
            {
                foreach (string vendor in new[] { "Java", "Eclipse Adoptium", "Eclipse Foundation", "AdoptOpenJDK", "Zulu", "Microsoft",
                                                  "BellSoft", "Amazon Corretto", "Semeru", "OpenJDK", "GraalVM", "Liberica", "ojdkbuild", "RedHat" })
                    SearchFolder(exes, System.IO.Path.Combine(pf, vendor), 3);
            }

            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)";

            SearchFolder(exes, System.IO.Path.Combine(user, ".jdks"), 3);
            SearchFolder(exes, System.IO.Path.Combine(user, "scoop", "apps"), 4);

            // Java embarqués par les launchers Minecraft
            SearchFolder(exes, System.IO.Path.Combine(roaming, ".minecraft", "runtime"), 6);
            SearchFolder(exes, System.IO.Path.Combine(local, @"Packages\Microsoft.4297127D64EC6_8wekyb3d8bbwe\LocalCache\Local\runtime"), 6);
            SearchFolder(exes, System.IO.Path.Combine(pf86, @"Minecraft Launcher\runtime"), 6);
            SearchFolder(exes, System.IO.Path.Combine(user, @"curseforge\minecraft\Install\runtime"), 6);
            SearchFolder(exes, System.IO.Path.Combine(roaming, @"com.modrinth.theseus\meta\java_versions"), 4);
            SearchFolder(exes, System.IO.Path.Combine(roaming, @"ModrinthApp\meta\java_versions"), 4);
            SearchFolder(exes, System.IO.Path.Combine(roaming, @"PrismLauncher\java"), 4);
            SearchFolder(exes, System.IO.Path.Combine(roaming, @"ATLauncher\runtimes"), 4);
            SearchFolder(exes, System.IO.Path.Combine(local, @"Programs\ATLauncher\runtimes"), 4);
            SearchFolder(exes, System.IO.Path.Combine(roaming, @".tlauncher\jvms"), 4);
            SearchFolder(exes, System.IO.Path.Combine(roaming, @"gdlauncher_next\java"), 4);

            // Java téléchargés par ce launcher
            SearchFolder(exes, ManagedFolder, 4);
            return Finish(exes);
        }

        private static string JavaExe { get { return Os.Exe("java"); } }

        private static List<JavaInstall> Finish(List<string> exes)
        {
            var result = new List<JavaInstall>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string exe in exes)
            {
                string full;
                try
                {
                    full = System.IO.Path.GetFullPath(exe);
                    // Linux : /usr/bin/java est un raccourci vers le vrai Java (/usr/lib/jvm/…)
                    if (!Os.Windows) { var target = new FileInfo(full).ResolveLinkTarget(true); if (target != null) full = target.FullName; }
                }
                catch { continue; }
                if (!seen.Add(full) || !File.Exists(full)) continue;
                var info = Inspect(full);
                if (info != null && info.Major > 0) result.Add(info);
            }

            // Doublons (même Java vu via le PATH et via son dossier) : on garde un seul exemplaire par dossier réel
            return result
                .GroupBy(j => j.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(j => j.Major)
                .ThenBy(j => j.Path)
                .ToList();
        }

        private static void ScanRegistry(RegistryKey key, List<string> exes, int depth)
        {
            if (depth > 5) return;
            foreach (string name in new[] { "JavaHome", "Path", "InstallationPath", "InstallPath" })
            {
                try
                {
                    var v = key.GetValue(name) as string;
                    if (!string.IsNullOrWhiteSpace(v)) AddHome(exes, v);
                }
                catch { }
            }
            foreach (string sub in key.GetSubKeyNames())
            {
                try
                {
                    using (var child = key.OpenSubKey(sub)) if (child != null) ScanRegistry(child, exes, depth + 1);
                }
                catch { }
            }
        }

        private static void AddHome(List<string> exes, string home)
        {
            if (string.IsNullOrWhiteSpace(home)) return;
            try { AddExe(exes, System.IO.Path.Combine(home.Trim().Trim('"'), "bin", JavaExe)); } catch { }
        }

        private static void AddExe(List<string> exes, string exe)
        {
            // Raccourcis d'Oracle (…\Common Files\Oracle\Java\javapath) : le vrai Java est trouvé ailleurs
            if (exe.IndexOf("javapath", StringComparison.OrdinalIgnoreCase) >= 0) return;
            if (File.Exists(exe)) exes.Add(exe);
        }

        /// <summary>Cherche des bin\java.exe dans un dossier, sur quelques niveaux de profondeur.</summary>
        private static void SearchFolder(List<string> exes, string folder, int maxDepth)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                AddExe(exes, System.IO.Path.Combine(folder, "bin", JavaExe));
                if (maxDepth <= 0) return;
                foreach (string sub in Directory.GetDirectories(folder))
                {
                    string name = System.IO.Path.GetFileName(sub).ToLowerInvariant();
                    if (name == "bin" || name == "lib" || name == "legal" || name == "include" || name == "jmods") continue;
                    SearchFolder(exes, sub, maxDepth - 1);
                }
            }
            catch { }
        }

        /// <summary>Lit la version : fichier « release » du JDK/JRE, sinon « java -version ».</summary>
        private static JavaInstall Inspect(string exe)
        {
            var info = new JavaInstall { Path = exe };
            try
            {
                string home = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(exe));
                string release = System.IO.Path.Combine(home, "release");
                if (File.Exists(release))
                {
                    string text = File.ReadAllText(release);
                    var v = Regex.Match(text, "JAVA_VERSION=\"([^\"]+)\"");
                    if (v.Success) info.Version = v.Groups[1].Value;
                    var impl = Regex.Match(text, "IMPLEMENTOR=\"([^\"]+)\"");
                    if (impl.Success) info.Vendor = CleanVendor(impl.Groups[1].Value);
                }
            }
            catch { }

            if (string.IsNullOrEmpty(info.Version))
            {
                try
                {
                    var psi = new ProcessStartInfo(exe, "-version")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                    };
                    using (var p = Process.Start(psi))
                    {
                        var errTask = p.StandardError.ReadToEndAsync();
                        var outTask = p.StandardOutput.ReadToEndAsync();
                        if (!p.WaitForExit(6000)) { try { p.Kill(); } catch { } return null; }
                        string output = errTask.Result + outTask.Result;
                        var m = Regex.Match(output, "version \"([^\"]+)\"");
                        if (m.Success) info.Version = m.Groups[1].Value;
                        if (output.Contains("Temurin")) info.Vendor = "Eclipse Adoptium";
                        else if (output.Contains("Zulu")) info.Vendor = "Azul Zulu";
                        else if (output.Contains("Microsoft")) info.Vendor = "Microsoft";
                        else if (output.Contains("Corretto")) info.Vendor = "Amazon Corretto";
                    }
                }
                catch { return null; }
            }

            string lower = exe.ToLowerInvariant();
            if (lower.Contains(@"\runtime\java-runtime") || lower.Contains(@"\.minecraft\runtime") || lower.Contains("microsoft.4297127d64ec6"))
                info.Vendor = "Launcher Minecraft";
            else if (lower.StartsWith(ManagedFolder.ToLowerInvariant(), StringComparison.Ordinal))
                info.Vendor = "Eclipse Temurin · launcher";

            info.Major = ParseMajor(info.Version);
            return info;
        }

        private static string CleanVendor(string v)
        {
            if (v.Contains("Adoptium") || v.Contains("Temurin")) return "Eclipse Adoptium";
            if (v.Contains("Azul")) return "Azul Zulu";
            if (v.Contains("Oracle")) return "Oracle";
            if (v.Contains("Microsoft")) return "Microsoft";
            if (v.Contains("Amazon")) return "Amazon Corretto";
            return v;
        }

        // ───────────────────────── Téléchargement automatique ─────────────────────────

        /// <summary>Télécharge un Java (Eclipse Temurin) dans %AppData%\Launcher_Serveur\java et le retourne.</summary>
        public static async Task<JavaInstall> DownloadAsync(int major, Action<string> log)
        {
            // Versions dispo en JRE chez Adoptium : 8, 11, 17, 21, 25… Minecraft 1.17 (Java 16) tourne avec 17.
            int target = major;
            if (target == 16) target = 17;

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string url = "https://api.adoptium.net/v3/binary/latest/" + target + "/ga/" + Os.Name + "/" + (Os.Arm64 ? "aarch64" : "x64") + "/jre/hotspot/normal/eclipse";
            string dest = System.IO.Path.Combine(ManagedFolder, "java-" + target);
            // Windows : .zip ; Linux : .tar.gz
            string zipPath = Os.PrivateTempFile("java_" + target + (Os.Windows ? ".zip" : ".tar.gz"));

            log("Téléchargement de Java " + target + " (Eclipse Temurin)…");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                if (!response.IsSuccessStatusCode && target != major)
                    throw new Exception("Java " + target + " introuvable chez Adoptium (" + (int)response.StatusCode + ").");
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                using (var input = await response.Content.ReadAsStreamAsync())
                using (var output = File.Create(zipPath))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int lastPercent = -1;
                    int read;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await output.WriteAsync(buffer, 0, read);
                        done += read;
                        if (total > 0)
                        {
                            int percent = (int)(done * 100 / total);
                            if (percent / 10 != lastPercent / 10)
                            {
                                lastPercent = percent;
                                log("Java " + target + " : " + percent + " % (" + Format.Bytes(done) + " / " + Format.Bytes(total) + ")");
                            }
                        }
                    }
                }
            }

            log("Extraction…");
            await Task.Run(() =>
            {
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                Directory.CreateDirectory(dest);
                if (Os.Windows) ZipFile.ExtractToDirectory(zipPath, dest);
                else
                    using (var file = File.OpenRead(zipPath))
                    using (var gz = new GZipStream(file, CompressionMode.Decompress))
                        System.Formats.Tar.TarFile.ExtractToDirectory(gz, dest, true);
                try { File.Delete(zipPath); } catch { }
            });

            var all = GetAll(true);
            var installed = all.FirstOrDefault(j => j.Path.StartsWith(dest, StringComparison.OrdinalIgnoreCase));
            if (installed == null) throw new Exception("Java téléchargé mais " + JavaExe + " introuvable dans " + dest);
            log("Java " + installed.Version + " installé : " + installed.Path);
            return installed;
        }
    }
}
