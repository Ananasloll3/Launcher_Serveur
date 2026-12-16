using System;
using System.IO;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>
    /// Fichier de région Minecraft (r.X.Z.mca, format « Anvil ») : 32 × 32 chunks.
    /// En-tête de 8 Kio (position et taille de chaque chunk, puis date de modification), puis les chunks
    /// compressés, chacun calé sur des blocs de 4 Kio. On garde chaque chunk tel quel (sans le décompresser).
    /// </summary>
    public class AnvilRegion
    {
        public const int Sector = 4096;

        /// <summary>Chunk brut : longueur (4 octets) + type de compression + données. null = chunk absent.</summary>
        public readonly byte[][] Chunks = new byte[1024][];
        public readonly int[] Timestamps = new int[1024];

        public static int Index(int localX, int localZ) { return (localX & 31) + (localZ & 31) * 32; }

        public static AnvilRegion Load(byte[] data)
        {
            var r = new AnvilRegion();
            if (data == null || data.Length < 2 * Sector) return r;
            for (int i = 0; i < 1024; i++)
            {
                int loc = (data[i * 4] << 16) | (data[i * 4 + 1] << 8) | data[i * 4 + 2];
                int count = data[i * 4 + 3];
                r.Timestamps[i] = (data[Sector + i * 4] << 24) | (data[Sector + i * 4 + 1] << 16) | (data[Sector + i * 4 + 2] << 8) | data[Sector + i * 4 + 3];
                if (loc < 2 || count == 0) continue;
                long start = (long)loc * Sector;
                if (start + 5 > data.Length) continue;
                int length = (data[start] << 24) | (data[start + 1] << 16) | (data[start + 2] << 8) | data[start + 3];
                if (length <= 0 || start + 4 + length > data.Length) continue;   // chunk abîmé : ignoré
                var chunk = new byte[4 + length];
                Buffer.BlockCopy(data, (int)start, chunk, 0, chunk.Length);
                r.Chunks[i] = chunk;
            }
            return r;
        }

        public static AnvilRegion LoadFile(string path)
        {
            return File.Exists(path) ? Load(File.ReadAllBytes(path)) : new AnvilRegion();
        }

        /// <summary>Le chunk est rangé dans un fichier à part (c.X.Z.mcc) car trop gros.</summary>
        public bool IsExternal(int i)
        {
            var c = Chunks[i];
            return c != null && c.Length > 4 && (c[4] & 0x80) != 0;
        }

        public int Count
        {
            get { int n = 0; foreach (var c in Chunks) if (c != null) n++; return n; }
        }

        public byte[] Save()
        {
            using (var ms = new MemoryStream())
            {
                var header = new byte[2 * Sector];
                ms.Write(header, 0, header.Length);
                for (int i = 0; i < 1024; i++)
                {
                    var c = Chunks[i];
                    if (c == null) continue;
                    int sectors = (c.Length + Sector - 1) / Sector;
                    if (sectors > 255) continue;   // impossible en pratique : Minecraft passe alors par un fichier .mcc
                    int offset = (int)(ms.Position / Sector);
                    ms.Write(c, 0, c.Length);
                    int pad = sectors * Sector - c.Length;
                    if (pad > 0) ms.Write(new byte[pad], 0, pad);
                    header[i * 4] = (byte)(offset >> 16);
                    header[i * 4 + 1] = (byte)(offset >> 8);
                    header[i * 4 + 2] = (byte)offset;
                    header[i * 4 + 3] = (byte)sectors;
                    int t = Timestamps[i];
                    header[Sector + i * 4] = (byte)(t >> 24);
                    header[Sector + i * 4 + 1] = (byte)(t >> 16);
                    header[Sector + i * 4 + 2] = (byte)(t >> 8);
                    header[Sector + i * 4 + 3] = (byte)t;
                }
                var bytes = ms.ToArray();
                Buffer.BlockCopy(header, 0, bytes, 0, header.Length);
                return bytes;
            }
        }

        /// <summary>
        /// Empreinte du contenu « visible » d'un chunk (blocs et coffres/blocs spéciaux), sans les champs qui changent
        /// à chaque sauvegarde (heure, temps passé…). null si illisible (on comparera alors les octets).
        /// </summary>
        public string ContentHash(int i)
        {
            bool full;
            return Inspect(i, out full);
        }

        /// <summary>Le chunk est-il entièrement généré ? (sinon Minecraft le finira lui-même, il ne compte pas comme « existant »)</summary>
        public bool IsFull(int i)
        {
            bool full;
            Inspect(i, out full);
            return full;
        }

        private readonly string[] hashCache = new string[1024];
        private readonly bool[] fullCache = new bool[1024];
        private readonly bool[] inspected = new bool[1024];

        private string Inspect(int i, out bool full)
        {
            if (inspected[i]) { full = fullCache[i]; return hashCache[i]; }
            string h = InspectRaw(i, out full);
            inspected[i] = true;
            hashCache[i] = h;
            fullCache[i] = full;
            return h;
        }

        private string InspectRaw(int i, out bool full)
        {
            var c = Chunks[i];
            full = c != null;
            if (c == null || c.Length < 6 || IsExternal(i)) return null;
            try
            {
                byte[] nbt;
                int length = (c[0] << 24) | (c[1] << 16) | (c[2] << 8) | c[3];
                using (var input = new MemoryStream(c, 5, Math.Min(length - 1, c.Length - 5)))
                {
                    Stream st;
                    switch (c[4])
                    {
                        case 1: st = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress); break;
                        case 2: st = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress); break;
                        case 3: st = input; break;
                        default: return null;
                    }
                    using (var ms = new MemoryStream())
                    {
                        st.CopyTo(ms);
                        nbt = ms.ToArray();
                    }
                }
                var parts = new System.Collections.Generic.List<(int, int)>();
                string status;
                if (!Nbt.FindParts(nbt, parts, out status)) return null;
                if (status != null)
                {
                    string st = status.StartsWith("minecraft:", StringComparison.Ordinal) ? status.Substring(10) : status;
                    full = st == "full" || st == "postprocessed" || st == "fullchunk";
                }
                using (var sha = System.Security.Cryptography.SHA1.Create())
                {
                    foreach (var (start, len) in parts) sha.TransformBlock(nbt, start, len, null, 0);
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    return Convert.ToBase64String(sha.Hash);
                }
            }
            catch { return null; }
        }

        /// <summary>Le contenu du chunk a-t-il changé entre deux versions ?</summary>
        public static bool ContentChanged(AnvilRegion a, AnvilRegion b, int i)
        {
            string ha = a.ContentHash(i), hb = b.ContentHash(i);
            if (ha != null && hb != null) return ha != hb;
            return !Same(a.Chunks[i], b.Chunks[i]);
        }

        public static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            return a.AsSpan().SequenceEqual(b);
        }
    }

    /// <summary>Lecture minimale du format NBT de Minecraft : juste de quoi retrouver certaines balises.</summary>
    internal static class Nbt
    {
        private static readonly string[] Wanted = { "sections", "block_entities", "Sections", "TileEntities" };

        /// <summary>Positions (début, longueur) des balises de blocs du chunk, en cherchant aussi dans « Level » (anciens mondes).</summary>
        public static bool FindParts(byte[] d, System.Collections.Generic.List<(int, int)> parts, out string status)
        {
            status = null;
            if (d.Length < 3 || d[0] != 10) return false;
            int p = 3 + ((d[1] << 8) | d[2]);
            Compound(d, ref p, parts, 0, ref status);
            return parts.Count > 0;
        }

        private static void Compound(byte[] d, ref int p, System.Collections.Generic.List<(int, int)> parts, int depth, ref string status)
        {
            while (p < d.Length)
            {
                byte type = d[p++];
                if (type == 0) return;
                int nameLen = (d[p] << 8) | d[p + 1];
                string name = System.Text.Encoding.UTF8.GetString(d, p + 2, nameLen);
                p += 2 + nameLen;
                int start = p;
                if (depth == 0 && type == 10 && name == "Level") { Compound(d, ref p, parts, 1, ref status); continue; }
                if (depth <= 1 && type == 8 && name == "Status") status = System.Text.Encoding.UTF8.GetString(d, p + 2, (d[p] << 8) | d[p + 1]);
                if (depth <= 1 && type == 9 && (name == "sections" || name == "Sections") && d[p] == 10)
                {
                    // Pour chaque section : seulement les blocs (pas la lumière ni les biomes, recalculés par le jeu)
                    int n = I32(d, p + 1);
                    p += 5;
                    for (int k = 0; k < n; k++) Section(d, ref p, parts);
                    continue;
                }
                Skip(d, ref p, type);
                if (depth <= 1 && Array.IndexOf(Wanted, name) >= 0) parts.Add((start, p - start));
            }
        }

        private static readonly string[] SectionKeys = { "Y", "block_states", "Palette", "BlockStates" };

        private static void Section(byte[] d, ref int p, System.Collections.Generic.List<(int, int)> parts)
        {
            while (true)
            {
                byte t = d[p++];
                if (t == 0) return;
                int nameLen = (d[p] << 8) | d[p + 1];
                string name = System.Text.Encoding.UTF8.GetString(d, p + 2, nameLen);
                int start = p;
                p += 2 + nameLen;
                Skip(d, ref p, t);
                if (Array.IndexOf(SectionKeys, name) >= 0) parts.Add((start, p - start));
            }
        }

        private static int I32(byte[] d, int p) { return (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3]; }

        private static void Skip(byte[] d, ref int p, byte type)
        {
            switch (type)
            {
                case 1: p += 1; break;
                case 2: p += 2; break;
                case 3: case 5: p += 4; break;
                case 4: case 6: p += 8; break;
                case 7: p += 4 + I32(d, p); break;
                case 8: p += 2 + ((d[p] << 8) | d[p + 1]); break;
                case 9:
                {
                    byte inner = d[p];
                    int n = I32(d, p + 1);
                    p += 5;
                    for (int i = 0; i < n; i++) Skip(d, ref p, inner);
                    break;
                }
                case 10:
                    while (true)
                    {
                        byte t = d[p++];
                        if (t == 0) break;
                        p += 2 + ((d[p] << 8) | d[p + 1]);
                        Skip(d, ref p, t);
                    }
                    break;
                case 11: p += 4 + 4 * I32(d, p); break;
                case 12: p += 4 + 8 * I32(d, p); break;
                default: throw new InvalidDataException("NBT inconnu");
            }
            if (p > d.Length) throw new InvalidDataException("NBT tronqué");
        }
    }
}
