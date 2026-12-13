using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Launcher_Serveur.Core.Hosts;

namespace Launcher_Serveur.Core.Files
{
    /// <summary>
    /// Accès aux fichiers d'un serveur, enfermé dans son dossier : impossible de remonter avec « .. »,
    /// de suivre un raccourci (jonction / lien) vers l'extérieur, ou de toucher un fichier système.
    /// </summary>
    public class FileExplorer
    {
        public const long MaxEditableSize = 2 * 1024 * 1024;

        private static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".log", ".properties", ".json", ".json5", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf", ".config",
            ".xml", ".md", ".csv", ".lang", ".mcmeta", ".mcfunction", ".sk", ".js", ".lua", ".py", ".sh", ".bat", ".cmd",
            ".ps1", ".env", ".html", ".css", ".snbt", ".jsonc", ".list", ".secret", ".options", ".acf", ".vdf",
        };

        /// <summary>Fichiers qui peuvent lancer du code sur le PC : seuls le propriétaire peut les créer ou les modifier.</summary>
        private static readonly HashSet<string> ExecutableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".scr",
            ".com", ".pif", ".lnk", ".reg", ".dll", ".sys", ".cpl", ".hta", ".url", ".sh",
        };

        private readonly string root;

        /// <param name="root">Dossier du serveur.</param>
        public FileExplorer(string root)
        {
            this.root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public string Root { get { return root; } }

        // ───────────────────────── Chemins ─────────────────────────

        /// <summary>Normalise un chemin relatif (« a\b/../c » → « a/c ») ; refuse tout ce qui sort du dossier.</summary>
        public static string Normalize(string relative)
        {
            var parts = new List<string>();
            foreach (string raw in (relative ?? "").Replace('\\', '/').Split('/'))
            {
                string p = raw.Trim();
                if (p.Length == 0 || p == ".") continue;
                if (p == "..") throw new InvalidOperationException("Chemin interdit.");
                if (p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Contains(':')) throw new InvalidOperationException("Nom invalide : " + p);
                if (p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal)) throw new InvalidOperationException("Nom invalide : " + p);
                parts.Add(p);
            }
            return string.Join("/", parts);
        }

        /// <summary>Chemin complet sur le disque, vérifié pour rester dans le dossier du serveur.</summary>
        public string Full(string relative)
        {
            string rel = Normalize(relative);
            string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Chemin interdit.");
            // Aucun dossier intermédiaire ne doit être un lien vers ailleurs
            string current = root;
            foreach (string part in rel.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!File.Exists(current) && !Directory.Exists(current)) break;
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Les raccourcis et liens ne peuvent pas être ouverts ici.");
            }
            return full;
        }

        private static string Parent(string relative)
        {
            string rel = Normalize(relative);
            int i = rel.LastIndexOf('/');
            return i < 0 ? "" : rel.Substring(0, i);
        }

        private static string Join(string folder, string name)
        {
            string f = Normalize(folder);
            return f.Length == 0 ? name : f + "/" + name;
        }

        public static bool IsEditable(string name, long size)
        {
            return size <= MaxEditableSize && (TextExtensions.Contains(Path.GetExtension(name)) || !Path.HasExtension(name) && size < 64 * 1024 && name != "");
        }

        public static bool IsExecutable(string name)
        {
            return ExecutableExtensions.Contains(Path.GetExtension(name));
        }

        private static void CheckAllowed(string name, bool owner)
        {
            if (!owner && IsExecutable(name))
                throw new InvalidOperationException("Par sécurité, seul le propriétaire du PC peut ajouter ou modifier des fichiers " +
                                                    Path.GetExtension(name) + " (ils peuvent lancer des programmes).");
        }

        private void CheckNotRoot(string full)
        {
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Impossible sur le dossier du serveur lui-même.");
        }

        // ───────────────────────── Lecture ─────────────────────────

        public FolderVm List(string relative)
        {
            string rel = Normalize(relative);
            string full = Full(rel);
            if (!Directory.Exists(full)) throw new InvalidOperationException("Dossier introuvable : " + (rel.Length == 0 ? "/" : rel));
            var vm = new FolderVm { Path = rel };
            var dir = new DirectoryInfo(full);
            foreach (var d in dir.GetDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if ((d.Attributes & FileAttributes.Hidden) != 0 && (d.Attributes & FileAttributes.System) != 0) continue;
                vm.Entries.Add(new FileEntryVm { Name = d.Name, IsFolder = true, Modified = d.LastWriteTime.ToString("dd/MM/yyyy HH:mm") });
            }
            foreach (var f in dir.GetFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if ((f.Attributes & FileAttributes.Hidden) != 0 && (f.Attributes & FileAttributes.System) != 0) continue;
                vm.Entries.Add(new FileEntryVm
                {
                    Name = f.Name,
                    Size = f.Length,
                    Modified = f.LastWriteTime.ToString("dd/MM/yyyy HH:mm"),
                    Editable = IsEditable(f.Name, f.Length),
                });
            }
            return vm;
        }

        public string ReadText(string relative)
        {
            string full = Full(relative);
            var info = new FileInfo(full);
            if (!info.Exists) throw new InvalidOperationException("Fichier introuvable.");
            if (info.Length > MaxEditableSize) throw new InvalidOperationException("Fichier trop gros pour être ouvert ici (2 Mo max). Télécharge-le plutôt.");
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs, Encoding.UTF8, true))
            {
                string text = reader.ReadToEnd();
                if (text.IndexOf('\0') >= 0) throw new InvalidOperationException("Ce fichier n'est pas un fichier texte.");
                return text.Replace("\r\n", "\n");
            }
        }

        public long Length(string relative)
        {
            var info = new FileInfo(Full(relative));
            if (!info.Exists) throw new InvalidOperationException("Fichier introuvable.");
            return info.Length;
        }

        public byte[] ReadChunk(string relative, long offset, int count)
        {
            count = Math.Max(0, Math.Min(count, 1024 * 1024));
            using (var fs = new FileStream(Full(relative), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (offset >= fs.Length) return new byte[0];
                fs.Position = offset;
                var buffer = new byte[(int)Math.Min(count, fs.Length - offset)];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = fs.Read(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read != buffer.Length) Array.Resize(ref buffer, read);
                return buffer;
            }
        }

        // ───────────────────────── Écriture ─────────────────────────

        public void WriteText(string relative, string text, bool owner)
        {
            string full = Full(relative);
            CheckNotRoot(full);
            CheckAllowed(full, owner);
            if (text == null) throw new InvalidOperationException("Texte manquant.");
            if (Directory.Exists(full)) throw new InvalidOperationException("C'est un dossier.");
            // On garde le format d'origine (BOM, fins de ligne Windows)
            bool bom = false, crlf = Environment.NewLine == "\r\n";
            if (File.Exists(full))
            {
                byte[] raw = File.ReadAllBytes(full);
                bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
                string old = Encoding.UTF8.GetString(raw);
                crlf = old.Contains("\r\n") || (!old.Contains("\n") && crlf);
            }
            text = text.Replace("\r\n", "\n");
            if (crlf) text = text.Replace("\n", "\r\n");
            File.WriteAllText(full, text, new UTF8Encoding(bom));
        }

        public string CreateFolder(string parent, string name)
        {
            string n = Normalize(name);
            if (n.Length == 0 || n.Contains('/')) throw new InvalidOperationException("Nom invalide.");
            string rel = Join(parent, n);
            string full = Full(rel);
            if (File.Exists(full) || Directory.Exists(full)) throw new InvalidOperationException("« " + name + " » existe déjà.");
            Directory.CreateDirectory(full);
            return rel;
        }

        public string CreateFile(string parent, string name, bool owner)
        {
            string n = Normalize(name);
            if (n.Length == 0 || n.Contains('/')) throw new InvalidOperationException("Nom invalide.");
            string rel = Join(parent, n);
            string full = Full(rel);
            CheckAllowed(full, owner);
            if (File.Exists(full) || Directory.Exists(full)) throw new InvalidOperationException("« " + name + " » existe déjà.");
            File.WriteAllText(full, "");
            return rel;
        }

        public string Rename(string relative, string newName, bool owner)
        {
            string full = Full(relative);
            CheckNotRoot(full);
            string n = Normalize(newName);
            if (n.Length == 0 || n.Contains('/')) throw new InvalidOperationException("Nom invalide.");
            string target = Full(Join(Parent(relative), n));
            if (!Directory.Exists(full)) CheckAllowed(target, owner);
            if (!Directory.Exists(full)) CheckAllowed(full, owner);
            if (string.Equals(full, target, StringComparison.Ordinal)) return Join(Parent(relative), n);
            bool sameIgnoringCase = string.Equals(full, target, StringComparison.OrdinalIgnoreCase);
            if (!sameIgnoringCase && (File.Exists(target) || Directory.Exists(target))) throw new InvalidOperationException("« " + n + " » existe déjà.");
            if (Directory.Exists(full))
            {
                if (sameIgnoringCase) { string tmp = full + ".renaming"; Directory.Move(full, tmp); Directory.Move(tmp, target); }
                else Directory.Move(full, target);
            }
            else if (File.Exists(full)) File.Move(full, target);
            else throw new InvalidOperationException("Introuvable.");
            return Join(Parent(relative), n);
        }

        public void Delete(string relative)
        {
            string full = Full(relative);
            CheckNotRoot(full);
            if (Directory.Exists(full)) DeleteFolder(full);
            else if (File.Exists(full)) { File.SetAttributes(full, FileAttributes.Normal); File.Delete(full); }
            else throw new InvalidOperationException("Introuvable.");
        }

        private static void DeleteFolder(string folder)
        {
            // Un lien à l'intérieur : on supprime le lien, jamais ce qu'il y a derrière
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(folder, false); return; }
            foreach (string f in Directory.GetFiles(folder)) { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); }
            foreach (string d in Directory.GetDirectories(folder)) DeleteFolder(d);
            Directory.Delete(folder, false);
        }

        /// <summary>Écrit un morceau d'un fichier envoyé. Le fichier n'apparaît sous son vrai nom qu'au dernier morceau.</summary>
        public void WriteChunk(string relative, long offset, byte[] data, bool last, bool owner)
        {
            string full = Full(relative);
            CheckNotRoot(full);
            CheckAllowed(full, owner);
            if (Directory.Exists(full)) throw new InvalidOperationException("Un dossier porte déjà ce nom.");
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            string temp = full + ".upload";
            using (var fs = new FileStream(temp, offset == 0 ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                if (offset != fs.Length) throw new InvalidOperationException("Envoi interrompu, recommence.");
                fs.Position = offset;
                if (data != null) fs.Write(data, 0, data.Length);
            }
            if (last)
            {
                if (File.Exists(full)) { File.SetAttributes(full, FileAttributes.Normal); File.Delete(full); }
                File.Move(temp, full);
            }
        }

        public void CancelUpload(string relative)
        {
            try { string temp = Full(relative) + ".upload"; if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}
