using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Hosts;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// Modèles de serveur (un serveur « prêt à l'emploi » à recopier) et duplication.
    /// Les modèles sont rangés dans %AppData%\Launcher_Serveur\Templates\&lt;nom&gt;.
    /// </summary>
    public class TemplateManager
    {
        private const string InfoFile = "template.json";
        private const string FilesFolder = "fichiers";

        private class TemplateInfo
        {
            public string Name { get; set; }
            public string Game { get; set; }
            public string ProfileId { get; set; }
            public string Source { get; set; }
            public DateTime Created { get; set; }
            public bool IncludesWorlds { get; set; }
            public long Size { get; set; }
        }

        private readonly ServerManager manager;

        public TemplateManager(ServerManager manager)
        {
            this.manager = manager;
        }

        public static string TemplatesFolder { get { return Path.Combine(AppSettings.AppDataFolder, "Templates"); } }

        // ───────────────────────── Liste ─────────────────────────

        public List<TemplateVm> List()
        {
            var list = new List<TemplateVm>();
            if (!Directory.Exists(TemplatesFolder)) return list;
            foreach (string dir in Directory.GetDirectories(TemplatesFolder))
            {
                var info = Json.Load<TemplateInfo>(Path.Combine(dir, InfoFile));
                if (info == null || !Directory.Exists(Path.Combine(dir, FilesFolder))) continue;
                list.Add(new TemplateVm
                {
                    Name = Path.GetFileName(dir),
                    Game = info.Game,
                    Source = info.Source,
                    Created = info.Created.ToString("dd/MM/yyyy HH:mm"),
                    Size = info.Size,
                    IncludesWorlds = info.IncludesWorlds,
                });
            }
            return list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public void Delete(string name)
        {
            string dir = TemplateDir(name);
            if (!Directory.Exists(dir)) throw new InvalidOperationException("Modèle introuvable.");
            DeleteFolder(dir);
        }

        // ───────────────────────── Création ─────────────────────────

        /// <summary>Enregistre un serveur comme modèle. Retourne un résumé lisible.</summary>
        public Task<string> SaveAsTemplateAsync(ServerInstance s, string templateName, bool includeWorlds, Action<string> progress)
        {
            return Task.Run(() =>
            {
                string name = CheckName(templateName, "modèle");
                string dir = TemplateDir(name);
                if (Directory.Exists(dir)) throw new InvalidOperationException("Un modèle « " + name + " » existe déjà.");
                string files = Path.Combine(dir, FilesFolder);
                var excluded = Exclusions(s, includeWorlds);
                var result = new CopyResult();
                try
                {
                    Copy(s.Folder, files, s.Folder, excluded, result, progress);
                    // Le modèle ne doit pas démarrer tout seul une fois recopié
                    var settings = Json.Load<ServerSettings>(Path.Combine(files, ServerSettings.FileName));
                    if (settings != null)
                    {
                        settings.AutoStart = false;
                        Json.Save(Path.Combine(files, ServerSettings.FileName), settings);
                    }
                    Json.Save(Path.Combine(dir, InfoFile), new TemplateInfo
                    {
                        Name = name,
                        Game = s.Profile.Name,
                        ProfileId = s.Profile.Id,
                        Source = s.Name,
                        Created = DateTime.Now,
                        IncludesWorlds = includeWorlds,
                        Size = result.Bytes,
                    });
                }
                catch
                {
                    try { DeleteFolder(dir); } catch { }
                    throw;
                }
                return "Modèle « " + name + " » créé (" + result.Files + " fichiers, " + Format.Bytes(result.Bytes) + ")." + result.SkippedText();
            });
        }

        /// <summary>Copie un serveur sous un nouveau nom. Retourne un résumé lisible.</summary>
        public Task<string> DuplicateAsync(ServerInstance s, string newName, bool includeWorlds, Action<string> progress)
        {
            return Task.Run(() =>
            {
                string name = CheckName(newName, "serveur");
                string target = NewServerFolder(name);
                var result = new CopyResult();
                try { Copy(s.Folder, target, s.Folder, Exclusions(s, includeWorlds), result, progress); }
                catch { try { DeleteFolder(target); } catch { } throw; }
                string ports = Finish(name);
                return "« " + name + " » créé à partir de « " + s.Name + " » (" + Format.Bytes(result.Bytes) + ")." + ports + result.SkippedText();
            });
        }

        /// <summary>Crée un nouveau serveur à partir d'un modèle. Retourne un résumé lisible.</summary>
        public Task<string> CreateFromTemplateAsync(string templateName, string newName, Action<string> progress)
        {
            return Task.Run(() =>
            {
                string source = Path.Combine(TemplateDir(templateName), FilesFolder);
                if (!Directory.Exists(source)) throw new InvalidOperationException("Modèle introuvable.");
                string name = CheckName(newName, "serveur");
                string target = NewServerFolder(name);
                var result = new CopyResult();
                try { Copy(source, target, source, new List<string>(), result, progress); }
                catch { try { DeleteFolder(target); } catch { } throw; }
                string ports = Finish(name);
                return "« " + name + " » créé depuis le modèle « " + templateName + " »." + ports;
            });
        }

        private string NewServerFolder(string name)
        {
            if (!manager.RootFolderValid) throw new InvalidOperationException("Choisis d'abord le dossier des serveurs (Paramètres).");
            string target = Path.Combine(manager.App.RootFolder, name);
            if (Directory.Exists(target) || File.Exists(target)) throw new InvalidOperationException("Un dossier « " + name + " » existe déjà.");
            return target;
        }

        /// <summary>Après une copie : détection, démarrage auto coupé, ports libres.</summary>
        private string Finish(string name)
        {
            manager.Scan();
            var s = manager.Find(name);
            if (s == null) return "";
            s.Settings.AutoStart = false;
            s.SaveSettings();
            var changes = FixPorts(s);
            s.InvalidateCache();
            return changes.Count == 0 ? "" : "\nPorts changés pour ne pas gêner tes autres serveurs : " + string.Join(", ", changes) + ".";
        }

        // ───────────────────────── Ports ─────────────────────────

        private static readonly string[] PropertyPortKeys = { "server-port", "query.port", "rcon.port", "server-portv6" };

        /// <summary>Tous les réglages de port d'un serveur : « param:Port » ou « prop:server-port » → valeur.</summary>
        private static Dictionary<string, int> PortSettings(ServerInstance s)
        {
            var ports = new Dictionary<string, int>();
            int v;
            foreach (var p in s.Profile.Parameters.Where(p => p.Key.IndexOf("port", StringComparison.OrdinalIgnoreCase) >= 0))
                if (int.TryParse(s.GetEffectiveValue(p), out v) && v > 0 && v < 65536) ports["param:" + p.Key] = v;
            string props = Path.Combine(s.WorkDir, "server.properties");
            if (File.Exists(props))
            {
                bool queryOn = string.Equals(ConfigFileHelper.ReadValue(props, "enable-query"), "true", StringComparison.OrdinalIgnoreCase);
                bool rconOn = string.Equals(ConfigFileHelper.ReadValue(props, "enable-rcon"), "true", StringComparison.OrdinalIgnoreCase);
                foreach (string key in PropertyPortKeys)
                {
                    if (key == "query.port" && !queryOn) continue;
                    if (key == "rcon.port" && !rconOn) continue;
                    if (int.TryParse(ConfigFileHelper.ReadValue(props, key), out v) && v > 0 && v < 65536) ports["prop:" + key] = v;
                }
                if (!ports.ContainsKey("prop:server-port") && s.Profile.DefaultPort > 0 && s.Profile.PortConfigKey == "server-port")
                    ports["prop:server-port"] = s.Profile.DefaultPort;
            }
            return ports;
        }

        /// <summary>Décale tous les ports du serveur (du même écart) jusqu'à ce qu'aucun ne soit déjà pris.</summary>
        public List<string> FixPorts(ServerInstance s)
        {
            var mine = PortSettings(s);
            var changes = new List<string>();
            if (mine.Count == 0) return changes;
            var used = new HashSet<int>();
            foreach (var other in manager.Servers.Where(o => o != s))
                foreach (int p in PortSettings(other).Values) { used.Add(p); used.Add(p + 1); used.Add(p - 1); }

            int offset = 0;
            for (int k = 0; k < 2000; k++)
            {
                bool ok = mine.Values.All(p => p + k < 65536 && !used.Contains(p + k) && (k == 0 || !PortChecker.IsInUse(p + k)));
                if (ok) { offset = k; break; }
            }
            if (offset == 0) return changes;

            string props = Path.Combine(s.WorkDir, "server.properties");
            foreach (var kv in mine)
            {
                int value = kv.Value + offset;
                if (kv.Key.StartsWith("param:", StringComparison.Ordinal))
                {
                    string key = kv.Key.Substring(6);
                    s.Settings.Values[key] = value.ToString();
                    var p = s.Profile.FindParameter(key);
                    changes.Add((p != null ? p.Label : key) + " → " + value);
                }
                else
                {
                    string key = kv.Key.Substring(5);
                    string text = File.ReadAllText(props);
                    var re = new Regex("^(" + Regex.Escape(key) + @"\s*=\s*).*$", RegexOptions.Multiline);
                    text = re.IsMatch(text) ? re.Replace(text, m => m.Groups[1].Value + value + (m.Value.EndsWith("\r", StringComparison.Ordinal) ? "\r" : ""), 1)
                                            : text.TrimEnd('\r', '\n') + Environment.NewLine + key + "=" + value + Environment.NewLine;
                    File.WriteAllText(props, text);
                    changes.Add(key + " → " + value);
                }
            }
            s.SaveSettings();
            return changes;
        }

        // ───────────────────────── Copie ─────────────────────────

        private class CopyResult
        {
            public int Files;
            public long Bytes;
            public List<string> Skipped = new List<string>();

            public string SkippedText()
            {
                if (Skipped.Count == 0) return "";
                return "\n" + Skipped.Count + " fichier(s) verrouillé(s) non copié(s) (arrête le serveur pour une copie complète) : " +
                       string.Join(", ", Skipped.Take(5)) + (Skipped.Count > 5 ? "…" : "");
            }
        }

        /// <summary>Dossiers et fichiers à ne pas copier (chemins complets).</summary>
        internal static List<string> Exclusions(ServerInstance s, bool includeWorlds)
        {
            var list = new List<string>();
            foreach (string n in new[] { "logs", "crash-reports", "debug", Path.Combine(".fabric", "processedMods"), ".cache" })
                list.Add(Path.Combine(s.WorkDir, n));
            if (!includeWorlds)
            {
                // Mondes Minecraft : tout dossier qui contient un level.dat
                foreach (string d in SafeDirs(s.WorkDir))
                    if (File.Exists(Path.Combine(d, "level.dat"))) list.Add(d);
                // Sauvegardes déclarées par le profil du jeu (si elles sont dans le dossier du serveur)
                foreach (string b in s.Profile.BackupPaths)
                {
                    string full = PathHelper.Resolve(s.WorkDir, s.Expand(b));
                    if (full.StartsWith(s.Folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) list.Add(full);
                }
            }
            return list.Select(p => p.TrimEnd('\\', '/')).ToList();
        }

        private static IEnumerable<string> SafeDirs(string dir)
        {
            try { return Directory.GetDirectories(dir); } catch { return new string[0]; }
        }

        private static void Copy(string source, string target, string root, List<string> excluded, CopyResult result, Action<string> progress)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
            {
                string name = Path.GetFileName(file);
                if (excluded.Contains(file, StringComparer.OrdinalIgnoreCase)) continue;
                if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".upload", StringComparison.Ordinal) || name.EndsWith(".download", StringComparison.Ordinal)) continue;
                try
                {
                    using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var output = File.Create(Path.Combine(target, name)))
                        input.CopyTo(output);
                    File.SetLastWriteTime(Path.Combine(target, name), File.GetLastWriteTime(file));
                    result.Files++;
                    result.Bytes += new FileInfo(file).Length;
                    if (progress != null && result.Files % 200 == 0) progress(result.Files + " fichiers copiés (" + Format.Bytes(result.Bytes) + ")…");
                }
                catch (IOException)
                {
                    result.Skipped.Add(file.Substring(root.Length).TrimStart('\\', '/'));
                }
            }
            foreach (string dir in Directory.GetDirectories(source))
            {
                if (excluded.Contains(dir, StringComparer.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                Copy(dir, Path.Combine(target, Path.GetFileName(dir)), root, excluded, result, progress);
            }
        }

        // ───────────────────────── Outils ─────────────────────────

        private static string TemplateDir(string name)
        {
            return Path.Combine(TemplatesFolder, CheckName(name, "modèle"));
        }

        public static string CheckName(string name, string what)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) throw new InvalidOperationException("Donne un nom au " + what + ".");
            if (name.Length > 60) throw new InvalidOperationException("Nom trop long (60 caractères max).");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new InvalidOperationException("Le nom ne peut pas contenir \\ / : * ? \" < > |");
            if (name.StartsWith("_", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal) || name == "..")
                throw new InvalidOperationException("Le nom ne peut pas commencer par « _ » ou « . » ni finir par « . ».");
            return name;
        }

        private static void DeleteFolder(string folder)
        {
            if (!Directory.Exists(folder)) return;
            foreach (string f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(folder, true);
        }
    }
}
