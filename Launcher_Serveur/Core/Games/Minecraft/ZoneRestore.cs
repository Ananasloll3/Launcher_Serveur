using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Servers;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Zone du monde, en coordonnées de blocs (comme dans le jeu, touche F3).</summary>
    public class ZoneVm
    {
        public string Dimension { get; set; }
        public int X1 { get; set; }
        public int Z1 { get; set; }
        public int X2 { get; set; }
        public int Z2 { get; set; }

        public int ChunkX1 { get { return Math.Min(X1, X2) >> 4; } }
        public int ChunkX2 { get { return Math.Max(X1, X2) >> 4; } }
        public int ChunkZ1 { get { return Math.Min(Z1, Z2) >> 4; } }
        public int ChunkZ2 { get { return Math.Max(Z1, Z2) >> 4; } }
        public int Width { get { return ChunkX2 - ChunkX1 + 1; } }
        public int Height { get { return ChunkZ2 - ChunkZ1 + 1; } }
    }

    public class DimensionVm
    {
        /// <summary>Dossier de la dimension, relatif au dossier du serveur (avec des « / »).</summary>
        public string Id { get; set; }
        public string Label { get; set; }
        public string Kind { get; set; }
    }

    public class WorldInfoVm
    {
        public List<DimensionVm> Dimensions { get; set; } = new List<DimensionVm>();
        public bool HasUndo { get; set; }
        public string UndoDate { get; set; }
        /// <summary>Carte du monde (extension) active : port et type (« squaremap » ou « bluemap »), sinon 0.</summary>
        public int MapPort { get; set; }
        public string MapKind { get; set; }
        public string LevelName { get; set; }
    }

    public class PlayerPosVm
    {
        public string Name { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public string Dimension { get; set; }
    }

    public class ZonePreviewVm
    {
        public int Chunks { get; set; }
        /// <summary>Chunks qui existent dans la sauvegarde (ceux qui seront remis).</summary>
        public int InBackup { get; set; }
        /// <summary>Chunks modifiés depuis la sauvegarde.</summary>
        public int Changed { get; set; }
        /// <summary>Chunks apparus après la sauvegarde (laissés tels quels).</summary>
        public int NewSince { get; set; }
        /// <summary>
        /// Une ligne par rangée de chunks (nord en haut) : « . » rien, « s » identique, « c » modifié,
        /// « n » apparu depuis, « b » seulement dans la sauvegarde. null si la zone est trop grande pour être dessinée.
        /// </summary>
        public List<string> Grid { get; set; }
        public int ChunkX1 { get; set; }
        public int ChunkZ1 { get; set; }
        public string BackupDate { get; set; }
        public bool HasUndo { get; set; }
        public string UndoDate { get; set; }
    }

    /// <summary>
    /// « Retour dans le temps d'une zone » : remet seulement certains chunks du monde tels qu'ils étaient
    /// dans une sauvegarde (terrain, coffres, entités, points d'intérêt), sans toucher au reste.
    /// L'état d'avant est mis de côté pour pouvoir annuler.
    /// </summary>
    public static class ZoneRestore
    {
        public const int MaxChunksPerSide = 256;     // 4096 blocs de côté
        public const int MaxGridSide = 96;
        private const string UndoFolderName = "zones-avant-restauration";
        private const int UndoKept = 5;
        private static readonly string[] Kinds = { "region", "entities", "poi" };

        // ───────────────────────── Dimensions ─────────────────────────

        public static string LevelName(ServerInstance s)
        {
            string level = null;
            try { level = Platform.ConfigFileHelper.ReadValue(Path.Combine(s.WorkDir, "server.properties"), "level-name"); } catch { }
            return string.IsNullOrWhiteSpace(level) ? "world" : level.Trim();
        }

        /// <summary>Dimensions présentes (overworld, nether, end, et celles des mods/datapacks).</summary>
        public static List<DimensionVm> Dimensions(ServerInstance s)
        {
            string level = LevelName(s);
            var found = new List<DimensionVm>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in new[] { level, level + "_nether", level + "_the_end" })
            {
                string dir = Path.Combine(s.WorkDir, root);
                if (!Directory.Exists(dir)) continue;
                foreach (string region in FindRegionDirs(dir, 0))
                {
                    string parent = Path.GetDirectoryName(region);
                    string rel = Rel(s.WorkDir, parent);
                    if (!seen.Add(rel)) continue;
                    if (!Directory.EnumerateFiles(region, "r.*.mca").Any()) continue;
                    found.Add(Describe(rel, level));
                }
            }
            return found.OrderBy(d => d.Kind == "overworld" ? 0 : d.Kind == "nether" ? 1 : d.Kind == "end" ? 2 : 3).ThenBy(d => d.Id).ToList();
        }

        private static IEnumerable<string> FindRegionDirs(string dir, int depth)
        {
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { yield break; }
            foreach (string sub in subs)
            {
                string name = Path.GetFileName(sub);
                if (name.Equals("region", StringComparison.OrdinalIgnoreCase)) { yield return sub; continue; }
                if (depth >= 4 || name.Equals("entities", StringComparison.OrdinalIgnoreCase) || name.Equals("poi", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("playerdata", StringComparison.OrdinalIgnoreCase) || name.Equals("datapacks", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string r in FindRegionDirs(sub, depth + 1)) yield return r;
            }
        }

        private static DimensionVm Describe(string rel, string level)
        {
            string low = rel.ToLowerInvariant();
            if (low.EndsWith("/dim-1", StringComparison.Ordinal) || low.EndsWith("/the_nether", StringComparison.Ordinal)) return new DimensionVm { Id = rel, Kind = "nether", Label = "Nether" };
            if (low.EndsWith("/dim1", StringComparison.Ordinal) || low.EndsWith("/the_end", StringComparison.Ordinal)) return new DimensionVm { Id = rel, Kind = "end", Label = "End" };
            if (low == level.ToLowerInvariant() || low.EndsWith("/overworld", StringComparison.Ordinal)) return new DimensionVm { Id = rel, Kind = "overworld", Label = "Monde normal" };
            return new DimensionVm { Id = rel, Kind = "other", Label = rel };
        }

        private static string Rel(string root, string path)
        {
            return Path.GetRelativePath(root, path).Replace('\\', '/');
        }

        private static string DimFolder(ServerInstance s, string dimension)
        {
            if (string.IsNullOrWhiteSpace(dimension)) throw new InvalidOperationException("Choisis une dimension.");
            var dim = Dimensions(s).FirstOrDefault(d => d.Id == dimension);
            if (dim == null) throw new InvalidOperationException("Cette dimension n'existe pas dans le monde du serveur.");
            return Path.Combine(s.WorkDir, dim.Id.Replace('/', Path.DirectorySeparatorChar));
        }

        public static WorldInfoVm Info(ServerInstance s)
        {
            var vm = new WorldInfoVm { Dimensions = Dimensions(s), LevelName = LevelName(s) };
            var undo = LastUndo(s);
            vm.HasUndo = undo != null;
            if (undo != null) vm.UndoDate = Directory.GetCreationTime(undo).ToString("g");
            try
            {
                string json;
                if (s.Settings.ExtensionData != null && s.Settings.ExtensionData.TryGetValue("world-map", out json) && !string.IsNullOrEmpty(json))
                {
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var r = doc.RootElement;
                        JsonElement e;
                        bool on = r.TryGetProperty("Enabled", out e) && e.ValueKind == JsonValueKind.True;
                        if (on && r.TryGetProperty("Port", out e) && e.TryGetInt32(out int port) && port > 0)
                        {
                            vm.MapPort = port;
                            vm.MapKind = r.TryGetProperty("Kind", out e) && e.ValueKind == JsonValueKind.String ? e.GetString() : "squaremap";
                        }
                    }
                }
            }
            catch { }
            return vm;
        }

        // ───────────────────────── Sauvegarde ─────────────────────────

        private static string BackupPath(ServerInstance s, string backupFile)
        {
            string name = Path.GetFileName(backupFile ?? "");
            string path = Path.Combine(s.BackupFolder, name);
            if (string.IsNullOrEmpty(name) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidOperationException("Sauvegarde introuvable.");
            return path;
        }

        /// <summary>Trouve un fichier du monde dans le zip (le chemin dans le zip peut commencer autrement).</summary>
        private static ZipArchiveEntry FindEntry(ZipArchive zip, Dictionary<string, ZipArchiveEntry> index, string rel)
        {
            ZipArchiveEntry e;
            if (index.TryGetValue(rel.ToLowerInvariant(), out e)) return e;
            string suffix = "/" + rel.ToLowerInvariant();
            foreach (var kv in index) if (kv.Key.EndsWith(suffix, StringComparison.Ordinal)) return kv.Value;
            return null;
        }

        private static Dictionary<string, ZipArchiveEntry> Index(ZipArchive zip)
        {
            var d = new Dictionary<string, ZipArchiveEntry>();
            foreach (var e in zip.Entries)
            {
                string k = e.FullName.Replace('\\', '/').ToLowerInvariant();
                if (k.EndsWith(".mca", StringComparison.Ordinal) || k.EndsWith(".mcc", StringComparison.Ordinal)) d[k] = e;
            }
            return d;
        }

        private static byte[] ReadEntry(ZipArchiveEntry e)
        {
            if (e == null) return null;
            using (var st = e.Open())
            using (var ms = new MemoryStream())
            {
                st.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static IEnumerable<(int rx, int rz)> Regions(ZoneVm z)
        {
            for (int rx = z.ChunkX1 >> 5; rx <= z.ChunkX2 >> 5; rx++)
                for (int rz = z.ChunkZ1 >> 5; rz <= z.ChunkZ2 >> 5; rz++)
                    yield return (rx, rz);
        }

        private static void Check(ZoneVm z)
        {
            if (z == null) throw new InvalidOperationException("Choisis une zone.");
            if (z.Width > MaxChunksPerSide || z.Height > MaxChunksPerSide)
                throw new InvalidOperationException("Zone trop grande : " + (MaxChunksPerSide * 16) + " blocs de côté au maximum.");
        }

        // ───────────────────────── Aperçu ─────────────────────────

        public static ZonePreviewVm Preview(ServerInstance s, string backupFile, ZoneVm z)
        {
            Check(z);
            string dimDir = DimFolder(s, z.Dimension);
            string zipPath = BackupPath(s, backupFile);
            var vm = new ZonePreviewVm { ChunkX1 = z.ChunkX1, ChunkZ1 = z.ChunkZ1, BackupDate = File.GetCreationTime(zipPath).ToString("g") };
            bool grid = z.Width <= MaxGridSide && z.Height <= MaxGridSide;
            var cells = grid ? new char[z.Height, z.Width] : null;

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var index = Index(zip);
                foreach (var (rx, rz) in Regions(z))
                {
                    string file = "r." + rx + "." + rz + ".mca";
                    var now = AnvilRegion.LoadFile(Path.Combine(dimDir, "region", file));
                    var old = AnvilRegion.Load(ReadEntry(FindEntry(zip, index, Rel(s.WorkDir, Path.Combine(dimDir, "region", file)))));
                    for (int cx = Math.Max(z.ChunkX1, rx * 32); cx <= Math.Min(z.ChunkX2, rx * 32 + 31); cx++)
                        for (int cz = Math.Max(z.ChunkZ1, rz * 32); cz <= Math.Min(z.ChunkZ2, rz * 32 + 31); cz++)
                        {
                            int i = AnvilRegion.Index(cx, cz);
                            bool a = old.Chunks[i] != null && old.IsFull(i), b = now.Chunks[i] != null && now.IsFull(i);
                            char c = '.';
                            if (a && b)
                            {
                                bool changed = !AnvilRegion.Same(old.Chunks[i], now.Chunks[i]) && AnvilRegion.ContentChanged(old, now, i);
                                c = changed ? 'c' : 's';
                                if (changed) vm.Changed++;
                            }
                            else if (b) { c = 'n'; vm.NewSince++; }
                            else if (a) { c = 'b'; vm.Changed++; }
                            if (a) vm.InBackup++;
                            vm.Chunks++;
                            if (cells != null) cells[cz - z.ChunkZ1, cx - z.ChunkX1] = c;
                        }
                }
            }
            if (cells != null)
            {
                vm.Grid = new List<string>();
                for (int r = 0; r < z.Height; r++)
                {
                    var sb = new StringBuilder(z.Width);
                    for (int c = 0; c < z.Width; c++) sb.Append(cells[r, c]);
                    vm.Grid.Add(sb.ToString());
                }
            }
            var undo = LastUndo(s);
            vm.HasUndo = undo != null;
            if (undo != null) vm.UndoDate = Directory.GetCreationTime(undo).ToString("g");
            return vm;
        }

        // ───────────────────────── Restauration ─────────────────────────

        /// <summary>Remet la zone telle qu'elle était dans la sauvegarde. Le serveur doit être arrêté.</summary>
        public static int Restore(ServerInstance s, string backupFile, ZoneVm z, Action<string> log)
        {
            Check(z);
            if (s.IsProcessAlive) throw new InvalidOperationException("Arrête le serveur avant de restaurer une zone.");
            string dimDir = DimFolder(s, z.Dimension);
            string zipPath = BackupPath(s, backupFile);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string undoDir = Path.Combine(s.BackupFolder, UndoFolderName, stamp);
            var written = new List<(string target, byte[] data)>();
            int restored = 0;

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var index = Index(zip);
                foreach (var (rx, rz) in Regions(z))
                {
                    var skip = new HashSet<int>();   // chunks pas finis de générer dans la sauvegarde
                    foreach (string kind in Kinds)
                    {
                        string folder = Path.Combine(dimDir, kind);
                        string target = Path.Combine(folder, "r." + rx + "." + rz + ".mca");
                        var old = AnvilRegion.Load(ReadEntry(FindEntry(zip, index, Rel(s.WorkDir, target))));
                        if (old.Count == 0) continue;
                        var now = AnvilRegion.LoadFile(target);
                        int count = 0;
                        for (int cx = Math.Max(z.ChunkX1, rx * 32); cx <= Math.Min(z.ChunkX2, rx * 32 + 31); cx++)
                            for (int cz = Math.Max(z.ChunkZ1, rz * 32); cz <= Math.Min(z.ChunkZ2, rz * 32 + 31); cz++)
                            {
                                int i = AnvilRegion.Index(cx, cz);
                                if (old.Chunks[i] == null) continue;   // pas encore généré à l'époque : on n'y touche pas
                                if (kind == "region" && !old.IsFull(i)) { skip.Add(i); continue; }
                                if (skip.Contains(i)) continue;
                                if (old.IsExternal(i))
                                {
                                    string mcc = "c." + cx + "." + cz + ".mcc";
                                    var data = ReadEntry(FindEntry(zip, index, Rel(s.WorkDir, Path.Combine(folder, mcc))));
                                    if (data == null) continue;
                                    written.Add((Path.Combine(folder, mcc), data));
                                }
                                now.Chunks[i] = old.Chunks[i];
                                now.Timestamps[i] = old.Timestamps[i];
                                count++;
                            }
                        if (count == 0) continue;
                        if (kind == "region") restored += count;
                        written.Add((target, now.Save()));
                    }
                }
            }
            if (written.Count == 0) throw new InvalidOperationException("La sauvegarde ne contient rien pour cette zone.");

            // Met de côté l'état actuel des fichiers touchés, pour pouvoir annuler
            Directory.CreateDirectory(undoDir);
            var info = new UndoInfo { Backup = Path.GetFileName(zipPath), Zone = z, Files = new List<UndoFile>() };
            foreach (var (target, _) in written)
            {
                string rel = Rel(s.WorkDir, target);
                var f = new UndoFile { Path = rel, Existed = File.Exists(target) };
                if (f.Existed)
                {
                    string copy = Path.Combine(undoDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy));
                    File.Copy(target, copy, true);
                }
                if (!info.Files.Any(x => x.Path == rel)) info.Files.Add(f);
            }
            File.WriteAllText(Path.Combine(undoDir, "zone.json"), JsonSerializer.Serialize(info));

            foreach (var (target, data) in written) WriteSafe(target, data);
            PruneUndo(s);
            if (log != null) log(string.Format("Zone restaurée depuis {0} : {1} chunks remis comme avant.", Path.GetFileName(zipPath), restored));
            return restored;
        }

        private static void WriteSafe(string target, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string tmp = target + ".lsrv-tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, target, true);
        }

        // ───────────────────────── Annuler ─────────────────────────

        private class UndoInfo
        {
            public string Backup { get; set; }
            public ZoneVm Zone { get; set; }
            public List<UndoFile> Files { get; set; }
        }

        private class UndoFile
        {
            public string Path { get; set; }
            public bool Existed { get; set; }
        }

        private static string LastUndo(ServerInstance s)
        {
            string root = Path.Combine(s.BackupFolder, UndoFolderName);
            if (!Directory.Exists(root)) return null;
            return Directory.GetDirectories(root).Where(d => File.Exists(Path.Combine(d, "zone.json"))).OrderByDescending(d => Path.GetFileName(d)).FirstOrDefault();
        }

        private static void PruneUndo(ServerInstance s)
        {
            string root = Path.Combine(s.BackupFolder, UndoFolderName);
            try
            {
                foreach (string d in Directory.GetDirectories(root).OrderByDescending(d => Path.GetFileName(d)).Skip(UndoKept))
                    Directory.Delete(d, true);
            }
            catch { }
        }

        /// <summary>Annule la dernière restauration de zone (remet les fichiers tels qu'ils étaient juste avant).</summary>
        public static void Undo(ServerInstance s, Action<string> log)
        {
            if (s.IsProcessAlive) throw new InvalidOperationException("Arrête le serveur avant d'annuler.");
            string dir = LastUndo(s);
            if (dir == null) throw new InvalidOperationException("Aucune restauration de zone à annuler.");
            var info = JsonSerializer.Deserialize<UndoInfo>(File.ReadAllText(Path.Combine(dir, "zone.json")));
            string workRoot = Path.GetFullPath(s.WorkDir);
            foreach (var f in info.Files)
            {
                string target = Path.GetFullPath(Path.Combine(s.WorkDir, f.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(workRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (f.Existed)
                {
                    string copy = Path.Combine(dir, f.Path.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(copy)) WriteSafe(target, File.ReadAllBytes(copy));
                }
                else if (File.Exists(target)) File.Delete(target);
            }
            Directory.Delete(dir, true);
            if (log != null) log("Restauration de zone annulée : la zone est revenue comme juste avant.");
        }

        // ───────────────────────── Position des joueurs ─────────────────────────

        private static readonly Regex Ansi = new Regex(@"\x1B\[[0-9;]*m|§.");
        private static readonly Regex PosLine = new Regex(@"(\S+) has the following entity data: \[(-?[\d.]+)d, (-?[\d.]+)d, (-?[\d.]+)d\]");
        private static readonly Regex DimLine = new Regex(@"(\S+) has the following entity data: ""([a-z0-9_.\-]+:[a-z0-9_./\-]+)""");

        /// <summary>Demande au serveur (en marche) la position des joueurs connectés.</summary>
        public static async Task<List<PlayerPosVm>> PlayerPositionsAsync(ServerInstance s)
        {
            var result = new Dictionary<string, PlayerPosVm>(StringComparer.OrdinalIgnoreCase);
            if (s.State != ServerState.Running) return new List<PlayerPosVm>();
            var players = s.GetPlayers();
            if (players.Count == 0) return new List<PlayerPosVm>();
            Action<ConsoleLine> handler = line =>
            {
                string text = Ansi.Replace(line.Text ?? "", "");
                var m = PosLine.Match(text);
                if (m.Success)
                {
                    lock (result)
                    {
                        PlayerPosVm p;
                        if (!result.TryGetValue(m.Groups[1].Value, out p)) result[m.Groups[1].Value] = p = new PlayerPosVm { Name = m.Groups[1].Value };
                        p.X = (int)Math.Floor(double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                        p.Y = (int)Math.Floor(double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
                        p.Z = (int)Math.Floor(double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture));
                    }
                    return;
                }
                var d = DimLine.Match(text);
                if (d.Success)
                {
                    lock (result)
                    {
                        PlayerPosVm p;
                        if (!result.TryGetValue(d.Groups[1].Value, out p)) result[d.Groups[1].Value] = p = new PlayerPosVm { Name = d.Groups[1].Value };
                        p.Dimension = d.Groups[2].Value;
                    }
                }
            };
            s.LineReceived += handler;
            try
            {
                foreach (string name in players.Take(20))
                {
                    if (!Regex.IsMatch(name, "^[A-Za-z0-9_.]{1,32}$")) continue;
                    s.SendCommand("data get entity " + name + " Pos");
                    s.SendCommand("data get entity " + name + " Dimension");
                }
                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(100);
                    lock (result) if (result.Count >= players.Count && result.Values.All(p => p.Dimension != null)) break;
                }
            }
            finally { s.LineReceived -= handler; }
            lock (result) return result.Values.Where(p => p.Dimension != null || p.X != 0 || p.Z != 0).OrderBy(p => p.Name).ToList();
        }

        /// <summary>Dossier de dimension qui correspond à un nom du jeu (« minecraft:the_nether »…).</summary>
        public static string DimensionFor(ServerInstance s, string gameDimension)
        {
            var dims = Dimensions(s);
            string kind = gameDimension == "minecraft:the_nether" ? "nether" : gameDimension == "minecraft:the_end" ? "end"
                : gameDimension == "minecraft:overworld" || string.IsNullOrEmpty(gameDimension) ? "overworld" : null;
            if (kind != null) return dims.FirstOrDefault(d => d.Kind == kind)?.Id;
            string path = gameDimension.Replace(':', '/');
            return dims.FirstOrDefault(d => d.Id.EndsWith(path, StringComparison.OrdinalIgnoreCase))?.Id;
        }
    }
}
