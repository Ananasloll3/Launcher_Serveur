using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Files;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>Aperçu d'un fichier d'export, avant de l'importer.</summary>
    public class PackInfoVm
    {
        public bool FromLauncher { get; set; }
        public string Name { get; set; }
        public string Game { get; set; }
        public string MinecraftVersion { get; set; }
        public string Loader { get; set; }
        public string Created { get; set; }
        public bool IncludesWorlds { get; set; }
        public int FilesIncluded { get; set; }
        public long ZipSize { get; set; }
        public long UnpackedSize { get; set; }
        /// <summary>Mods / plugins retéléchargés depuis Modrinth à l'import.</summary>
        public List<string> AddonsToDownload { get; set; } = new List<string>();
        /// <summary>Mods / plugins perso, inclus dans le fichier.</summary>
        public List<string> AddonsIncluded { get; set; } = new List<string>();
        public string ServerJarToDownload { get; set; }
        public int Backups { get; set; }
    }

    public class ExportOptions
    {
        public bool IncludeWorlds { get; set; } = true;
        public bool IncludeBackups { get; set; }
        /// <summary>Mettre aussi les mods / plugins du catalogue et le jar du serveur (plus lourd, mais marche sans Internet).</summary>
        public bool IncludeEverything { get; set; }
    }

    /// <summary>
    /// Export / import d'un serveur dans un seul .zip léger, façon CurseForge :
    /// les mods et plugins publiés sur Modrinth ne sont pas copiés, seulement leur référence (et leur empreinte pour vérifier) ;
    /// le jar Paper / Vanilla / Fabric est retéléchargé ; tout le reste (configs, mondes, plugins perso…) est dans le zip.
    /// </summary>
    public class ServerPack
    {
        public const string ManifestName = "launcher_pack.json";
        private const string FilesPrefix = "serveur/";
        private const string BackupsPrefix = "sauvegardes/";
        private const int Format = 1;

        private class Manifest
        {
            public int Format { get; set; }
            public string Name { get; set; }
            public string ProfileId { get; set; }
            public string Game { get; set; }
            public DateTime Created { get; set; }
            public string LauncherVersion { get; set; }
            public string MinecraftVersion { get; set; }
            public string Loader { get; set; }
            public bool IncludesWorlds { get; set; }
            public JarRef ServerJar { get; set; }
            public List<AddonRef> Addons { get; set; } = new List<AddonRef>();
            public List<string> IncludedAddons { get; set; } = new List<string>();
            public List<string> Backups { get; set; } = new List<string>();
        }

        private class JarRef
        {
            /// <summary>Paper, Vanilla ou Fabric.</summary>
            public string Type { get; set; }
            public string Version { get; set; }
            /// <summary>Chemin du jar dans le dossier du serveur (le fichier retéléchargé reprend ce nom).</summary>
            public string Path { get; set; }
        }

        private class AddonRef
        {
            public string Path { get; set; }
            public string Title { get; set; }
            public string ProjectId { get; set; }
            public string VersionId { get; set; }
            public string Url { get; set; }
            public string Sha1 { get; set; }
            public long Size { get; set; }
        }

        private readonly ServerManager manager;
        private readonly TemplateManager templates;

        public ServerPack(ServerManager manager, TemplateManager templates)
        {
            this.manager = manager;
            this.templates = templates;
        }

        // ───────────────────────── Export ─────────────────────────

        public async Task<string> ExportAsync(ServerInstance s, string zipPath, ExportOptions options, Action<string> progress)
        {
            progress = progress ?? (_ => { });
            string root = s.Folder.TrimEnd('\\', '/');
            var manifest = new Manifest
            {
                Format = Format,
                Name = s.Name,
                ProfileId = s.Profile.Id,
                Game = s.Profile.Name,
                Created = DateTime.Now,
                LauncherVersion = Updates.UpdateService.CurrentVersion,
                IncludesWorlds = options.IncludeWorlds,
            };
            var skipFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skipFolders = TemplateManager.Exclusions(s, options.IncludeWorlds);

            if (s.CanWake && !options.IncludeEverything)
            {
                var info = s.GetMinecraftInfo();
                manifest.MinecraftVersion = info.Version;
                manifest.Loader = string.IsNullOrEmpty(info.Loader) ? "Vanilla" : info.Loader;

                // Jar du serveur : retéléchargé à l'import (Paper, Vanilla, Fabric)
                string jar = FindServerJar(s);
                if (jar != null && !string.IsNullOrEmpty(info.Version) && MinecraftDownloader.Types.Contains(manifest.Loader))
                {
                    manifest.ServerJar = new JarRef { Type = manifest.Loader, Version = info.Version, Path = Relative(root, jar) };
                    skipFiles.Add(jar);
                    // Fichiers que le serveur recrée tout seul au premier démarrage
                    foreach (string dir in new[] { "cache", "libraries", "versions", ".fabric" })
                        skipFolders.Add(Path.Combine(s.WorkDir, dir));
                }

                // Mods / plugins : référence Modrinth au lieu du fichier
                var ctx = ModManager.GetContext(s);
                if (ctx.Supported)
                {
                    progress("Identification des " + ctx.Label.ToLower() + " sur Modrinth…");
                    string folder = Path.Combine(s.WorkDir, ctx.FolderName);
                    var jars = Directory.Exists(folder)
                        ? Directory.GetFiles(folder).Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)).ToList()
                        : new List<string>();
                    var hashes = jars.ToDictionary(f => f, f => ModManager.Sha1(f));
                    Dictionary<string, Dictionary<string, object>> known;
                    try { known = await ModManager.LookupHashesAsync(hashes.Values); }
                    catch { known = new Dictionary<string, Dictionary<string, object>>(); progress("Modrinth injoignable : tous les fichiers seront inclus."); }
                    foreach (string f in jars)
                    {
                        Dictionary<string, object> version;
                        var file = known.TryGetValue(hashes[f], out version) ? ModManager.FileWithHash(version, hashes[f]) : null;
                        string url = Json.Str(file, "url");
                        if (url == null || !url.StartsWith("https://cdn.modrinth.com/", StringComparison.OrdinalIgnoreCase))
                        {
                            manifest.IncludedAddons.Add(Path.GetFileName(f));
                            continue;
                        }
                        manifest.Addons.Add(new AddonRef
                        {
                            Path = Relative(root, f),
                            Title = Path.GetFileName(f),
                            ProjectId = Json.Str(version, "project_id"),
                            VersionId = Json.Str(version, "id"),
                            Url = url,
                            Sha1 = hashes[f],
                            Size = new FileInfo(f).Length,
                        });
                        skipFiles.Add(f);
                    }
                }
            }

            string temp = zipPath + ".tmp";
            int count = 0;
            long bytes = 0;
            var skipped = new List<string>();
            await Task.Run(() =>
            {
                using (var fs = new FileStream(temp, FileMode.Create))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    foreach (string file in Walk(root, skipFolders, skipFiles))
                    {
                        string rel = Relative(root, file);
                        if (!TryAdd(zip, file, FilesPrefix + rel, ref bytes)) { skipped.Add(rel); continue; }
                        if (++count % 200 == 0) progress(count + " fichiers ajoutés (" + Format_(bytes) + ")…");
                    }
                    if (options.IncludeBackups)
                    {
                        foreach (var b in s.ListBackups())
                        {
                            progress("Ajout de la sauvegarde " + b.Name + "…");
                            if (TryAdd(zip, b.FullName, BackupsPrefix + b.Name, ref bytes)) manifest.Backups.Add(b.Name);
                        }
                    }
                    var entry = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                    using (var w = new StreamWriter(entry.Open()))
                        w.Write(Json.Serialize(manifest, true));
                }
            });
            if (File.Exists(zipPath)) File.Delete(zipPath);
            File.Move(temp, zipPath);

            long size = new FileInfo(zipPath).Length;
            string text = "« " + s.Name + " » exporté : " + Format_(size) + ".";
            if (manifest.Addons.Count > 0) text += "\n" + manifest.Addons.Count + " mod(s)/plugin(s) du catalogue Modrinth seront retéléchargés à l'import (non inclus, d'où le petit fichier).";
            if (manifest.IncludedAddons.Count > 0) text += "\n" + manifest.IncludedAddons.Count + " mod(s)/plugin(s) perso inclus : " + string.Join(", ", manifest.IncludedAddons.Take(6)) + (manifest.IncludedAddons.Count > 6 ? "…" : "") + ".";
            if (manifest.ServerJar != null) text += "\nLe serveur " + manifest.ServerJar.Type + " " + manifest.ServerJar.Version + " sera retéléchargé à l'import.";
            if (manifest.Backups.Count > 0) text += "\n" + manifest.Backups.Count + " sauvegarde(s) incluse(s).";
            if (skipped.Count > 0) text += "\n" + skipped.Count + " fichier(s) verrouillé(s) non exporté(s) (arrête le serveur pour un export complet) : " + string.Join(", ", skipped.Take(4));
            return text;
        }

        private static string FindServerJar(ServerInstance s)
        {
            var jarParam = s.Profile.Parameters.FirstOrDefault(p => p.Type == "file" && (p.FilePattern ?? "").Contains(".jar"));
            if (jarParam == null) return null;
            string v = s.GetEffectiveValue(jarParam);
            if (string.IsNullOrWhiteSpace(v)) return null;
            string full = PathHelper.Resolve(s.WorkDir, v);
            return File.Exists(full) ? full : null;
        }

        private static IEnumerable<string> Walk(string dir, List<string> skipFolders, HashSet<string> skipFiles)
        {
            string[] files, dirs;
            try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
            catch { yield break; }
            foreach (string f in files)
            {
                string name = Path.GetFileName(f);
                if (skipFiles.Contains(f)) continue;
                if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".upload", StringComparison.Ordinal) || name.EndsWith(".download", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal)) continue;
                yield return f;
            }
            foreach (string d in dirs)
            {
                if (skipFolders.Contains(d.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (string f in Walk(d, skipFolders, skipFiles)) yield return f;
            }
        }

        private static bool TryAdd(ZipArchive zip, string file, string entryName, ref long bytes)
        {
            try
            {
                using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    // Déjà compressés : inutile de recompresser
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    var level = ext == ".zip" || ext == ".jar" || ext == ".png" || ext == ".gz" || ext == ".7z" || ext == ".mca" ? CompressionLevel.Fastest : CompressionLevel.Optimal;
                    var entry = zip.CreateEntry(entryName, level);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using (var output = entry.Open()) input.CopyTo(output);
                    bytes += input.Length;
                }
                return true;
            }
            catch (IOException) { return false; }
        }

        // ───────────────────────── Aperçu ─────────────────────────

        public static PackInfoVm ReadInfo(string zipPath)
        {
            var vm = new PackInfoVm { ZipSize = new FileInfo(zipPath).Length };
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var m = ReadManifest(zip);
                if (m == null)
                {
                    // Un simple zip d'un dossier de serveur
                    vm.FromLauncher = false;
                    vm.Name = Path.GetFileNameWithoutExtension(zipPath);
                    vm.FilesIncluded = zip.Entries.Count(e => !string.IsNullOrEmpty(e.Name));
                    vm.UnpackedSize = zip.Entries.Sum(e => e.Length);
                    return vm;
                }
                vm.FromLauncher = true;
                vm.Name = m.Name;
                vm.Game = m.Game;
                vm.MinecraftVersion = m.MinecraftVersion;
                vm.Loader = m.Loader;
                vm.Created = m.Created.ToString("dd/MM/yyyy HH:mm");
                vm.IncludesWorlds = m.IncludesWorlds;
                vm.FilesIncluded = zip.Entries.Count(e => e.FullName.StartsWith(FilesPrefix, StringComparison.Ordinal) && !string.IsNullOrEmpty(e.Name));
                vm.UnpackedSize = zip.Entries.Where(e => e.FullName.StartsWith(FilesPrefix, StringComparison.Ordinal)).Sum(e => e.Length) + m.Addons.Sum(a => a.Size);
                vm.AddonsToDownload = m.Addons.Select(a => a.Title).ToList();
                vm.AddonsIncluded = m.IncludedAddons;
                vm.ServerJarToDownload = m.ServerJar != null ? m.ServerJar.Type + " " + m.ServerJar.Version : null;
                vm.Backups = m.Backups.Count;
            }
            return vm;
        }

        private static Manifest ReadManifest(ZipArchive zip)
        {
            var entry = zip.GetEntry(ManifestName);
            if (entry == null || entry.Length > 4 * 1024 * 1024) return null;
            using (var r = new StreamReader(entry.Open()))
            {
                var m = Json.Deserialize<Manifest>(r.ReadToEnd());
                if (m == null || m.Format < 1) return null;
                if (m.Format > Format) throw new InvalidOperationException("Ce fichier vient d'une version plus récente du launcher : mets le launcher à jour.");
                return m;
            }
        }

        // ───────────────────────── Import ─────────────────────────

        public async Task<string> ImportAsync(string zipPath, string newName, Action<string> progress)
        {
            progress = progress ?? (_ => { });
            string name = TemplateManager.CheckName(newName, "serveur");
            if (!manager.RootFolderValid) throw new InvalidOperationException("Choisis d'abord le dossier des serveurs (Paramètres).");
            string target = Path.Combine(manager.App.RootFolder, name);
            if (Directory.Exists(target) || File.Exists(target)) throw new InvalidOperationException("Un dossier « " + name + " » existe déjà.");

            var problems = new List<string>();
            Manifest m;
            try
            {
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    m = ReadManifest(zip);
                    progress("Décompression…");
                    await Task.Run(() => Extract(zip, m != null ? FilesPrefix : CommonRoot(zip), target, progress));
                }

                if (m != null)
                {
                    // Jar du serveur
                    if (m.ServerJar != null)
                    {
                        progress("Téléchargement du serveur " + m.ServerJar.Type + " " + m.ServerJar.Version + "…");
                        string jarPath = SafePath(target, m.ServerJar.Path);
                        string dir = Path.GetDirectoryName(jarPath);
                        Directory.CreateDirectory(dir);
                        try
                        {
                            string downloaded = await MinecraftDownloader.DownloadServerAsync(m.ServerJar.Type, m.ServerJar.Version, dir, progress);
                            string full = Path.IsPathRooted(downloaded) ? downloaded : Path.Combine(dir, downloaded);
                            // Même nom qu'avant : les scripts et réglages qui le citent continuent de marcher
                            if (File.Exists(full) && !string.Equals(full, jarPath, StringComparison.OrdinalIgnoreCase))
                            {
                                if (File.Exists(jarPath)) File.Delete(jarPath);
                                File.Move(full, jarPath);
                            }
                        }
                        catch (Exception ex) { problems.Add("serveur " + m.ServerJar.Type + " " + m.ServerJar.Version + " (" + ex.Message + ")"); }
                    }

                    // Mods / plugins du catalogue, vérifiés par empreinte
                    int i = 0;
                    foreach (var a in m.Addons)
                    {
                        progress("Téléchargement des mods / plugins : " + (++i) + " / " + m.Addons.Count + " (" + a.Title + ")…");
                        try { await ModManager.DownloadVerifiedAsync(a.Url, a.Sha1, SafePath(target, a.Path)); }
                        catch (Exception ex) { problems.Add(a.Title + " (" + ex.Message + ")"); }
                    }
                }
            }
            catch
            {
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch { }
                throw;
            }

            // Le nouveau serveur : détection, sauvegardes, ports libres, pas de démarrage automatique
            manager.Scan();
            var s = manager.Find(name);
            string ports = "";
            int backups = 0;
            if (s != null)
            {
                s.Settings.AutoStart = false;
                s.SaveSettings();
                if (m != null && m.Backups.Count > 0)
                {
                    progress("Copie des sauvegardes…");
                    using (var zip = ZipFile.OpenRead(zipPath))
                    {
                        Directory.CreateDirectory(s.BackupFolder);
                        foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith(BackupsPrefix, StringComparison.Ordinal) && !string.IsNullOrEmpty(e.Name)))
                        {
                            string dest = Path.Combine(s.BackupFolder, Path.GetFileName(e.Name));
                            if (File.Exists(dest)) continue;
                            e.ExtractToFile(dest);
                            backups++;
                        }
                    }
                }
                var changes = templates.FixPorts(s);
                if (changes.Count > 0) ports = "\nPorts changés pour ne pas gêner tes autres serveurs : " + string.Join(", ", changes) + ".";
                s.InvalidateCache();
            }

            string text = "« " + name + " » importé" + (s != null ? " (" + s.Profile.Name + ")" : "") + ".";
            if (m != null && m.Addons.Count > 0) text += "\n" + (m.Addons.Count - problems.Count(p => m.Addons.Any(a => p.StartsWith(a.Title, StringComparison.Ordinal)))) + " mod(s)/plugin(s) téléchargé(s) et vérifié(s).";
            if (backups > 0) text += "\n" + backups + " sauvegarde(s) restaurée(s) dans l'onglet Sauvegardes.";
            if (m == null) text += "\nCe zip ne venait pas du launcher : il a simplement été décompressé.";
            text += ports;
            if (problems.Count > 0)
                text += "\n\n⚠ Pas pu télécharger : " + string.Join(" ; ", problems) + ".\nAjoute-les à la main (onglet Mods / Plugins), ou réessaie plus tard.";
            return text;
        }

        /// <summary>Décompresse les entrées sous « prefix » dans target, sans jamais sortir de target.</summary>
        private static void Extract(ZipArchive zip, string prefix, string target, Action<string> progress)
        {
            Directory.CreateDirectory(target);
            int n = 0;
            foreach (var e in zip.Entries)
            {
                if (!e.FullName.StartsWith(prefix, StringComparison.Ordinal) || string.IsNullOrEmpty(e.Name)) continue;
                string rel = e.FullName.Substring(prefix.Length);
                if (rel.Length == 0 || rel == ManifestName) continue;
                string dest = SafePath(target, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                e.ExtractToFile(dest, true);
                try { File.SetLastWriteTime(dest, e.LastWriteTime.DateTime); } catch { }
                if (++n % 200 == 0) progress(n + " fichiers décompressés…");
            }
        }

        /// <summary>Zip « ordinaire » : si tout est dans un seul dossier, on prend son contenu.</summary>
        private static string CommonRoot(ZipArchive zip)
        {
            var tops = zip.Entries.Where(e => e.FullName.Length > 0).Select(e => e.FullName.Split('/')[0]).Distinct().ToList();
            bool single = tops.Count == 1 && zip.Entries.All(e => e.FullName.Contains('/'));
            return single ? tops[0] + "/" : "";
        }

        /// <summary>Chemin dans le dossier cible ; refuse « .. », les chemins absolus, etc. (zip malveillant).</summary>
        private static string SafePath(string root, string relative)
        {
            string rel = FileExplorer.Normalize(relative);
            if (rel.Length == 0) throw new InvalidOperationException("Chemin invalide dans le fichier.");
            string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(r, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Chemin interdit dans le fichier : " + relative);
            return full;
        }

        private static string Relative(string root, string path)
        {
            return path.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
        }

        private static string Format_(long bytes) { return Platform.Format.Bytes(bytes); }
    }
}
