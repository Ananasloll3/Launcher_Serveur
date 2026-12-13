using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>
    /// Trouve la version de Minecraft d'un serveur (et donc le Java nécessaire) en regardant :
    /// le .jar (version.json, versions.list), les dossiers libraries/versions, le nom des fichiers, puis logs/latest.log.
    /// </summary>
    public class MinecraftInfo
    {
        public string Version { get; private set; }
        public string Loader { get; private set; }
        public int RequiredJava { get; private set; }
        public string Source { get; private set; }

        public string Describe()
        {
            if (string.IsNullOrEmpty(Version) && RequiredJava == 0) return "Version de Minecraft inconnue";
            string v = "Minecraft " + (Version ?? "?");
            if (!string.IsNullOrEmpty(Loader)) v += " (" + Loader + ")";
            return v;
        }

        private static readonly Regex McVersion = new Regex(@"(?<!\d)(?<!\d\.)(1\.\d{1,2}(?:\.\d{1,2})?|2[6-9]\.\d{1,2}(?:\.\d{1,2})?)(?![\d.])");

        public static MinecraftInfo Detect(string dir, string jarPath)
        {
            var info = new MinecraftInfo();
            info.Loader = DetectLoader(dir, jarPath);

            // 1. Le .jar lui-même
            if (!string.IsNullOrEmpty(jarPath) && File.Exists(jarPath)) ReadJar(info, jarPath);

            // 2. Dossiers créés par les loaders
            if (info.Version == null) info.SetFromFolder(dir, @"libraries/net/minecraft/server", "dossier libraries");
            if (info.Version == null) info.SetFromFolder(dir, @"libraries/net/fabricmc/intermediary", "dossier libraries (Fabric)");
            if (info.Version == null) info.SetFromForge(dir);
            if (info.Version == null) info.SetFromNeoForge(dir);
            if (info.Version == null) info.SetFromFolder(dir, "versions", "dossier versions");

            // 3. Nom des fichiers .jar
            if (info.Version == null)
            {
                var names = new List<string>();
                if (!string.IsNullOrEmpty(jarPath)) names.Add(Path.GetFileName(jarPath));
                try { names.AddRange(Directory.GetFiles(dir, "*.jar").Select(Path.GetFileName)); } catch { }
                try { names.AddRange(Directory.GetFiles(Path.Combine(dir, "cache"), "mojang_*.jar").Select(Path.GetFileName)); } catch { }
                foreach (string n in names)
                {
                    if (n.IndexOf("neoforge", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var m = McVersion.Match(n);
                    if (m.Success) { info.Version = m.Groups[1].Value; info.Source = "nom du fichier " + n; break; }
                }
            }

            // 4. Dernier lancement
            if (info.Version == null)
            {
                try
                {
                    string log = Path.Combine(dir, @"logs/latest.log");
                    if (File.Exists(log))
                    {
                        using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var reader = new StreamReader(fs))
                        {
                            for (int i = 0; i < 200 && !reader.EndOfStream; i++)
                            {
                                var m = Regex.Match(reader.ReadLine() ?? "", @"minecraft server version ([\w.\-]+)", RegexOptions.IgnoreCase);
                                if (m.Success) { info.Version = m.Groups[1].Value; info.Source = "logs/latest.log"; break; }
                            }
                        }
                    }
                }
                catch { }
            }

            if (info.RequiredJava == 0) info.RequiredJava = JavaForVersion(info.Version);
            if (info.RequiredJava == 0 && !string.IsNullOrEmpty(jarPath) && File.Exists(jarPath))
            {
                info.RequiredJava = JavaFromClasses(jarPath);
                if (info.RequiredJava > 0) info.Source = "classes du .jar";
            }
            return info;
        }

        private static void ReadJar(MinecraftInfo info, string jarPath)
        {
            try
            {
                using (var fs = new FileStream(jarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    // Jar officiel (et Paper) : version.json contient la version et le Java requis
                    var versionJson = zip.GetEntry("version.json");
                    if (versionJson != null)
                    {
                        using (var r = new StreamReader(versionJson.Open()))
                        {
                            var data = Json.ParseObject(r.ReadToEnd());
                            object v;
                            if (data.TryGetValue("java_version", out v)) info.RequiredJava = Convert.ToInt32(v);
                            if (data.TryGetValue("id", out v) || data.TryGetValue("name", out v))
                            {
                                info.Version = Convert.ToString(v);
                                info.Source = "version.json du .jar";
                            }
                        }
                    }

                    // Jar « bundler » (officiel 1.18+, Paper) : META-INF/versions.list
                    if (info.Version == null)
                    {
                        var list = zip.GetEntry("META-INF/versions.list");
                        if (list != null)
                        {
                            using (var r = new StreamReader(list.Open()))
                            {
                                var m = McVersion.Match(r.ReadToEnd());
                                if (m.Success) { info.Version = m.Groups[1].Value; info.Source = "versions.list du .jar"; }
                            }
                        }
                    }

                    // Fabric / Quilt : fabric-server-launcher.properties ou install.properties
                    if (info.Version == null)
                    {
                        foreach (string name in new[] { "install.properties", "fabric-server-launcher.properties" })
                        {
                            var e = zip.GetEntry(name);
                            if (e == null) continue;
                            using (var r = new StreamReader(e.Open()))
                            {
                                var m = Regex.Match(r.ReadToEnd(), @"game-version\s*=\s*([\w.\-]+)");
                                if (m.Success) { info.Version = m.Groups[1].Value; info.Source = name; }
                            }
                        }
                    }

                }
            }
            catch { }
        }

        /// <summary>En dernier recours : la version des classes compilées du .jar donne le Java minimum.</summary>
        private static int JavaFromClasses(string jarPath)
        {
            int best = 0;
            try
            {
                using (var fs = new FileStream(jarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    foreach (var e in zip.Entries.Where(x => x.FullName.EndsWith(".class", StringComparison.Ordinal) && !x.FullName.StartsWith("META-INF", StringComparison.Ordinal)).Take(40))
                    {
                        using (var s = e.Open())
                        {
                            var header = new byte[8];
                            if (s.Read(header, 0, 8) == 8 && header[0] == 0xCA && header[1] == 0xFE)
                            {
                                int major = header[6] << 8 | header[7];
                                best = Math.Max(best, major - 44); // 52 → Java 8, 65 → Java 21…
                            }
                        }
                    }
                }
            }
            catch { }
            return best >= 8 ? best : 0;
        }

        private void SetFromFolder(string dir, string relative, string source)
        {
            try
            {
                string folder = Path.Combine(dir, relative);
                if (!Directory.Exists(folder)) return;
                var versions = Directory.GetDirectories(folder).Select(Path.GetFileName).Where(n => McVersion.IsMatch(n)).ToList();
                if (versions.Count == 0) return;
                Version = versions.OrderByDescending(v => v, new VersionComparer()).First();
                Source = source;
            }
            catch { }
        }

        private void SetFromForge(string dir)
        {
            foreach (string rel in new[] { @"libraries/net/minecraftforge/forge", @"libraries/net/neoforged/forge" })
            {
                try
                {
                    string folder = Path.Combine(dir, rel);
                    if (!Directory.Exists(folder)) continue;
                    foreach (string name in Directory.GetDirectories(folder).Select(Path.GetFileName))
                    {
                        // ex : 1.20.1-47.2.0
                        string mc = name.Split('-')[0];
                        if (McVersion.IsMatch(mc)) { Version = mc; Source = "libraries Forge"; return; }
                    }
                }
                catch { }
            }
        }

        private void SetFromNeoForge(string dir)
        {
            try
            {
                string folder = Path.Combine(dir, @"libraries/net/neoforged/neoforge");
                if (!Directory.Exists(folder)) return;
                foreach (string name in Directory.GetDirectories(folder).Select(Path.GetFileName))
                {
                    // NeoForge 21.1.77 → Minecraft 1.21.1 ; NeoForge 26.1.x → Minecraft 26.1
                    var m = Regex.Match(name, @"^(\d+)\.(\d+)");
                    if (!m.Success) continue;
                    int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
                    Version = a >= 26 ? a + "." + b : "1." + a + (b > 0 ? "." + b : "");
                    Source = "libraries NeoForge";
                    return;
                }
            }
            catch { }
        }

        private static string DetectLoader(string dir, string jarPath)
        {
            string jar = (Path.GetFileName(jarPath ?? "") ?? "").ToLowerInvariant();
            // Le nom du .jar d'abord : Paper 1.21.11+ range aussi des outils « net/neoforged » dans libraries
            if (jar.StartsWith("purpur", StringComparison.Ordinal)) return "Purpur";
            if (jar.StartsWith("folia", StringComparison.Ordinal)) return "Folia";
            if (jar.StartsWith("paper", StringComparison.Ordinal)) return "Paper";
            if (jar.Contains("fabric")) return "Fabric";
            if (jar.Contains("quilt")) return "Quilt";
            if (jar.StartsWith("spigot", StringComparison.Ordinal) || jar.StartsWith("craftbukkit", StringComparison.Ordinal)) return "Spigot";
            if (Directory.Exists(Path.Combine(dir, @"libraries/net/neoforged/neoforge")) || Directory.Exists(Path.Combine(dir, @"libraries/net/neoforged/forge")) || jar.StartsWith("neoforge", StringComparison.Ordinal)) return "NeoForge";
            if (Directory.Exists(Path.Combine(dir, @"libraries/net/minecraftforge/forge")) || jar.StartsWith("forge", StringComparison.Ordinal)) return "Forge";
            if (Directory.Exists(Path.Combine(dir, ".fabric"))) return "Fabric";
            if (File.Exists(Path.Combine(dir, "config", "paper-global.yml"))) return "Paper";
            if (File.Exists(Path.Combine(dir, "spigot.yml"))) return "Spigot";
            if (jar.Contains("velocity")) return "Velocity";
            if (jar.Contains("bungee") || jar.Contains("waterfall")) return "BungeeCord";
            return "";
        }

        /// <summary>Java requis selon la version de Minecraft (0 = inconnu).</summary>
        public static int JavaForVersion(string version)
        {
            if (string.IsNullOrEmpty(version)) return 0;
            var m = Regex.Match(version, @"^(\d+)\.(\d+)(?:\.(\d+))?");
            if (!m.Success)
            {
                // Snapshots : 24w14a → année 24, semaine 14
                var s = Regex.Match(version, @"^(\d\d)w(\d\d)");
                if (!s.Success) return 0;
                int year = int.Parse(s.Groups[1].Value), week = int.Parse(s.Groups[2].Value);
                if (year >= 26) return 25;
                if (year > 24 || (year == 24 && week >= 14)) return 21;
                if (year >= 22 || (year == 21 && week >= 19)) return 17;
                return 8;
            }
            int major = int.Parse(m.Groups[1].Value);
            int minor = int.Parse(m.Groups[2].Value);
            int patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;

            if (major >= 26) return 25;            // nouvelle numérotation (26.1…) → Java 25
            if (major != 1) return 0;
            if (minor <= 16) return 8;
            if (minor == 17) return 16;
            if (minor <= 19) return 17;
            if (minor == 20) return patch >= 5 ? 21 : 17;
            return 21;
        }

        private class VersionComparer : IComparer<string>
        {
            public int Compare(string x, string y)
            {
                var a = Regex.Matches(x ?? "", @"\d+").Cast<Match>().Select(m => int.Parse(m.Value)).ToArray();
                var b = Regex.Matches(y ?? "", @"\d+").Cast<Match>().Select(m => int.Parse(m.Value)).ToArray();
                for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
                {
                    int va = i < a.Length ? a[i] : 0, vb = i < b.Length ? b[i] : 0;
                    if (va != vb) return va.CompareTo(vb);
                }
                return 0;
            }
        }
    }
}
