using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Le fichier à installer pour un mod / plugin, quelle que soit la source.</summary>
    public class AddonFile
    {
        public string Url;
        public string FileName;
        public string Sha1;
        public string Sha256;
        public string VersionId;
        public string VersionName;
        /// <summary>Le fichier n'est pas téléchargeable directement (site de l'auteur, plugin payant…).</summary>
        public bool External;
        public string PageUrl;
        /// <summary>Dépendances obligatoires (identifiants dans la même source).</summary>
        public List<string> RequiredDependencies = new List<string>();
    }

    /// <summary>Ce que le launcher retient d'un fichier installé depuis une autre source que Modrinth.</summary>
    public class AddonRecord
    {
        public string Source { get; set; }
        public string ProjectId { get; set; }
        public string VersionId { get; set; }
        public string VersionName { get; set; }
        public string Title { get; set; }
        public string IconUrl { get; set; }
        public string PageUrl { get; set; }
    }

    public static class AddonSources
    {
        public const string Modrinth = "modrinth";
        public const string Hangar = "hangar";
        public const string Spigot = "spigot";
        public const string CurseForge = "curseforge";

        public static string Label(string source)
        {
            switch (source)
            {
                case Hangar: return "Hangar";
                case Spigot: return "SpigotMC";
                case CurseForge: return "CurseForge";
                default: return "Modrinth";
            }
        }

        // Sites d'où le launcher accepte de télécharger des fichiers
        private static readonly string[] AllowedHosts =
        {
            "cdn.modrinth.com", "hangarcdn.papermc.io", "hangar.papermc.io", "cdn.spiget.org", "api.spiget.org",
            "edge.forgecdn.net", "mediafilez.forgecdn.net", "media.forgecdn.net",
        };

        // ───────────────────────── Téléchargement commun ─────────────────────────

        /// <summary>Télécharge, vérifie (empreinte, vrai fichier .jar) et met le fichier en place. Retourne son nom.</summary>
        public static async Task<string> DownloadAsync(AddonFile file, string folder)
        {
            Uri uri;
            if (file.External || file.Url == null || !Uri.TryCreate(file.Url, UriKind.Absolute, out uri) || uri.Scheme != "https" || !AllowedHosts.Contains(uri.Host.ToLowerInvariant()))
                throw new InvalidOperationException("Ce fichier ne peut pas être téléchargé automatiquement : ouvre sa page" + (file.PageUrl != null ? " (" + file.PageUrl + ")" : "") + ".");
            string name = SafeJarName(file.FileName);
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, name);
            string temp = target + ".download";
            try
            {
                using (var response = await Network.Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    // Après redirection, on vérifie encore où l'on est arrivé
                    var final = response.RequestMessage?.RequestUri;
                    if (final != null && !AllowedHosts.Contains(final.Host.ToLowerInvariant()))
                        throw new InvalidOperationException("Téléchargement redirigé vers un site non autorisé (" + final.Host + ") : installe-le depuis sa page.");
                    using (var input = await response.Content.ReadAsStreamAsync())
                    using (var output = File.Create(temp))
                        await input.CopyToAsync(output);
                }
                // Un .jar est une archive zip : « PK »
                using (var fs = File.OpenRead(temp))
                {
                    if (fs.Length < 4 || fs.ReadByte() != 'P' || fs.ReadByte() != 'K')
                        throw new InvalidOperationException("Le fichier reçu n'est pas un plugin valide.");
                }
                if (!string.IsNullOrEmpty(file.Sha1) && !Hash(temp, SHA1.Create()).Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Téléchargement corrompu : " + name);
                if (!string.IsNullOrEmpty(file.Sha256) && !Hash(temp, SHA256.Create()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Téléchargement corrompu : " + name);
                if (File.Exists(target)) File.Delete(target);
                if (File.Exists(target + ".disabled")) File.Delete(target + ".disabled");
                File.Move(temp, target);
                return name;
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
        }

        private static string Hash(string path, HashAlgorithm algo)
        {
            using (algo)
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(algo.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        public static string SafeJarName(string name)
        {
            name = Path.GetFileName(name ?? "");
            name = Regex.Replace(name, @"[^\w\-\.\+ ]", "_").Trim();
            if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) name += ".jar";
            if (name.Length < 5) name = "plugin_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".jar";
            return name;
        }

        private static async Task<object> GetJson(string url, string apiKey = null)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (apiKey != null) req.Headers.Add("x-api-key", apiKey);
                using (var res = await Network.Client.SendAsync(req))
                {
                    if (apiKey != null && (res.StatusCode == System.Net.HttpStatusCode.Forbidden || res.StatusCode == System.Net.HttpStatusCode.Unauthorized))
                        throw new InvalidOperationException("La clé API CurseForge est refusée : vérifie-la dans les Paramètres.");
                    res.EnsureSuccessStatusCode();
                    return Json.Parse(await res.Content.ReadAsStringAsync());
                }
            }
        }

        private static IEnumerable<Dictionary<string, object>> Items(object list)
        {
            return (list as IEnumerable)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>();
        }

        private static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        private static long Long(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        // ───────────────────────── Hangar (plugins Paper / Velocity / Waterfall) ─────────────────────────

        private const string HangarApi = "https://hangar.papermc.io/api/v1";

        public static async Task<AddonSearchPageVm> HangarSearchAsync(AddonContext ctx, string query, int offset)
        {
            string url = HangarApi + "/projects?limit=20&offset=" + offset + "&platform=" + ctx.HangarPlatform +
                         "&version=" + Uri.EscapeDataString(ctx.GameVersion ?? "") + (string.IsNullOrWhiteSpace(query) ? "&sort=-downloads" : "&q=" + Uri.EscapeDataString(query));
            var result = await GetJson(url) as Dictionary<string, object>;
            var page = new AddonSearchPageVm { Total = (int)Long(Obj(result, "pagination"), "count") };
            foreach (var p in Items(result?["result"]))
            {
                var ns = Obj(p, "namespace");
                page.Results.Add(new AddonSearchVm
                {
                    Source = Hangar,
                    ProjectId = Long(p, "id").ToString(),
                    Slug = Json.Str(ns, "slug"),
                    Title = Json.Str(p, "name"),
                    Description = Json.Str(p, "description"),
                    Author = Json.Str(ns, "owner"),
                    Downloads = Long(Obj(p, "stats"), "downloads"),
                    IconUrl = Json.Str(p, "avatarUrl"),
                    PageUrl = "https://hangar.papermc.io/" + Json.Str(ns, "owner") + "/" + Json.Str(ns, "slug"),
                });
            }
            return page;
        }

        public static async Task<AddonFile> HangarLatestAsync(AddonContext ctx, string projectId)
        {
            string url = HangarApi + "/projects/" + Uri.EscapeDataString(projectId) + "/versions?limit=15&platform=" + ctx.HangarPlatform +
                         (string.IsNullOrEmpty(ctx.GameVersion) ? "" : "&platformVersion=" + Uri.EscapeDataString(ctx.GameVersion));
            var versions = Items((await GetJson(url) as Dictionary<string, object>)?["result"]).ToList();
            var v = versions.FirstOrDefault(x => Json.Str(Obj(x, "channel"), "name") == "Release") ?? versions.FirstOrDefault();
            if (v == null) return null;
            var dl = Obj(Obj(v, "downloads"), ctx.HangarPlatform);
            var info = Obj(dl, "fileInfo");
            var file = new AddonFile
            {
                Url = Json.Str(dl, "downloadUrl"),
                FileName = Json.Str(info, "name"),
                Sha256 = Json.Str(info, "sha256Hash"),
                VersionId = Long(v, "id").ToString(),
                VersionName = Json.Str(v, "name"),
                PageUrl = Platform.WebLink.Safe(Json.Str(dl, "externalUrl")),
            };
            file.External = file.Url == null;
            object deps;
            var allDeps = Obj(v, "pluginDependencies");
            if (allDeps != null && allDeps.TryGetValue(ctx.HangarPlatform, out deps))
                foreach (var d in Items(deps))
                    if (d.ContainsKey("required") && Convert.ToBoolean(d["required"]) && Long(d, "projectId") > 0)
                        file.RequiredDependencies.Add(Long(d, "projectId").ToString());
            return file;
        }

        public static async Task<AddonRecord> HangarInfoAsync(string projectId)
        {
            var p = await GetJson(HangarApi + "/projects/" + Uri.EscapeDataString(projectId)) as Dictionary<string, object>;
            var ns = Obj(p, "namespace");
            return new AddonRecord
            {
                Source = Hangar,
                ProjectId = projectId,
                Title = Json.Str(p, "name") ?? projectId,
                IconUrl = Json.Str(p, "avatarUrl"),
                PageUrl = "https://hangar.papermc.io/" + Json.Str(ns, "owner") + "/" + Json.Str(ns, "slug"),
            };
        }

        // ───────────────────────── SpigotMC (via l'API Spiget) ─────────────────────────

        private const string SpigetApi = "https://api.spiget.org/v2";

        private static AddonSearchVm SpigotItem(Dictionary<string, object> r)
        {
            var icon = Obj(r, "icon");
            string data = Json.Str(icon, "data");
            var tested = Items(null);
            var versions = (r.ContainsKey("testedVersions") ? r["testedVersions"] as IEnumerable : null)?.OfType<object>().Select(o => o.ToString()).ToList() ?? new List<string>();
            bool external = r.ContainsKey("external") && Convert.ToBoolean(r["external"]);
            return new AddonSearchVm
            {
                Source = Spigot,
                ProjectId = Long(r, "id").ToString(),
                Title = Json.Str(r, "name"),
                Description = Json.Str(r, "tag"),
                Author = "SpigotMC",
                Downloads = Long(r, "downloads"),
                IconUrl = string.IsNullOrEmpty(data) ? null : "data:image/jpeg;base64," + data,
                External = external,
                PageUrl = "https://www.spigotmc.org/resources/" + Long(r, "id") + "/",
                Compatibility = versions.Count > 0 ? "testé jusqu'à " + versions.Last() : null,
            };
        }

        public static async Task<AddonSearchPageVm> SpigotSearchAsync(AddonContext ctx, string query, int offset)
        {
            int pageNumber = offset / 20 + 1;
            string url = string.IsNullOrWhiteSpace(query)
                ? SpigetApi + "/resources/free?size=20&page=" + pageNumber + "&sort=-downloads"
                : SpigetApi + "/search/resources/" + Uri.EscapeDataString(query.Trim()) + "?field=name&size=20&page=" + pageNumber + "&sort=-downloads";
            var page = new AddonSearchPageVm();
            object list;
            try { list = await GetJson(url); }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return page; }
            foreach (var r in Items(list))
            {
                if (r.ContainsKey("premium") && Convert.ToBoolean(r["premium"])) continue;
                page.Results.Add(SpigotItem(r));
            }
            // Spiget ne donne pas le total : on propose « plus » tant qu'une page est pleine
            page.Total = offset + page.Results.Count + (page.Results.Count >= 15 ? 20 : 0);
            return page;
        }

        public static async Task<AddonFile> SpigotLatestAsync(string projectId)
        {
            var r = await GetJson(SpigetApi + "/resources/" + Uri.EscapeDataString(projectId)) as Dictionary<string, object>;
            if (r == null) return null;
            var item = SpigotItem(r);
            var v = await GetJson(SpigetApi + "/resources/" + Uri.EscapeDataString(projectId) + "/versions/latest") as Dictionary<string, object>;
            string versionName = Json.Str(v, "name") ?? "";
            return new AddonFile
            {
                Url = SpigetApi + "/resources/" + Uri.EscapeDataString(projectId) + "/download",
                FileName = item.Title + (versionName.Length > 0 ? "-" + versionName : "") + ".jar",
                VersionId = Long(v, "id").ToString(),
                VersionName = versionName,
                External = item.External || (r.ContainsKey("premium") && Convert.ToBoolean(r["premium"])),
                PageUrl = item.PageUrl,
            };
        }

        public static async Task<AddonRecord> SpigotInfoAsync(string projectId)
        {
            var r = await GetJson(SpigetApi + "/resources/" + Uri.EscapeDataString(projectId)) as Dictionary<string, object>;
            var item = SpigotItem(r);
            return new AddonRecord { Source = Spigot, ProjectId = projectId, Title = item.Title, IconUrl = item.IconUrl, PageUrl = item.PageUrl };
        }

        // ───────────────────────── CurseForge (clé API gratuite requise) ─────────────────────────

        /// <summary>Adresse de l'API (modifiable pour les tests).</summary>
        public static string CurseForgeApi = "https://api.curseforge.com/v1";
        private const int MinecraftGameId = 432;

        public static async Task<AddonSearchPageVm> CurseForgeSearchAsync(AddonContext ctx, string query, int offset, string apiKey)
        {
            string url = CurseForgeApi + "/mods/search?gameId=" + MinecraftGameId + "&classId=" + ctx.CurseClassId +
                         "&sortField=2&sortOrder=desc&pageSize=20&index=" + offset +
                         (string.IsNullOrEmpty(ctx.GameVersion) ? "" : "&gameVersion=" + Uri.EscapeDataString(ctx.GameVersion)) +
                         (ctx.CurseLoader > 0 ? "&modLoaderType=" + ctx.CurseLoader : "") +
                         (string.IsNullOrWhiteSpace(query) ? "" : "&searchFilter=" + Uri.EscapeDataString(query.Trim()));
            var result = await GetJson(url, apiKey) as Dictionary<string, object>;
            var page = new AddonSearchPageVm { Total = (int)Math.Min(10000, Long(Obj(result, "pagination"), "totalCount")) };
            foreach (var m in Items(result?["data"]))
            {
                var author = Items(m.ContainsKey("authors") ? m["authors"] : null).FirstOrDefault();
                page.Results.Add(new AddonSearchVm
                {
                    Source = CurseForge,
                    ProjectId = Long(m, "id").ToString(),
                    Slug = Json.Str(m, "slug"),
                    Title = Json.Str(m, "name"),
                    Description = Json.Str(m, "summary"),
                    Author = Json.Str(author, "name"),
                    Downloads = Long(m, "downloadCount"),
                    IconUrl = Json.Str(Obj(m, "logo"), "thumbnailUrl"),
                    PageUrl = Platform.WebLink.Safe(Json.Str(Obj(m, "links"), "websiteUrl")),
                    External = m.ContainsKey("allowModDistribution") && m["allowModDistribution"] != null && !Convert.ToBoolean(m["allowModDistribution"]),
                });
            }
            return page;
        }

        public static async Task<AddonFile> CurseForgeLatestAsync(AddonContext ctx, string projectId, string apiKey)
        {
            string url = CurseForgeApi + "/mods/" + Uri.EscapeDataString(projectId) + "/files?pageSize=25" +
                         (string.IsNullOrEmpty(ctx.GameVersion) ? "" : "&gameVersion=" + Uri.EscapeDataString(ctx.GameVersion)) +
                         (ctx.CurseLoader > 0 ? "&modLoaderType=" + ctx.CurseLoader : "");
            var files = Items((await GetJson(url, apiKey) as Dictionary<string, object>)?["data"]).ToList();
            // Une version stable (releaseType 1) de préférence
            var f = files.FirstOrDefault(x => Long(x, "releaseType") == 1) ?? files.FirstOrDefault();
            if (f == null) return null;
            var file = new AddonFile
            {
                Url = Json.Str(f, "downloadUrl"),
                FileName = Json.Str(f, "fileName"),
                VersionId = Long(f, "id").ToString(),
                VersionName = Json.Str(f, "displayName"),
            };
            foreach (var h in Items(f.ContainsKey("hashes") ? f["hashes"] : null))
                if (Long(h, "algo") == 1) file.Sha1 = Json.Str(h, "value");
            foreach (var d in Items(f.ContainsKey("dependencies") ? f["dependencies"] : null))
                if (Long(d, "relationType") == 3 && Long(d, "modId") > 0) file.RequiredDependencies.Add(Long(d, "modId").ToString());
            // L'auteur peut interdire le téléchargement par d'autres applications : il faut alors passer par le site
            file.External = file.Url == null;
            if (file.External) file.PageUrl = "https://www.curseforge.com/projects/" + projectId;
            return file;
        }

        /// <summary>Empreinte CurseForge d'un fichier (MurmurHash2, graine 1, sans les espaces / retours à la ligne).</summary>
        public static uint CurseForgeFingerprint(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            var data = new List<byte>(raw.Length);
            foreach (byte b in raw) if (b != 9 && b != 10 && b != 13 && b != 32) data.Add(b);
            const uint m = 0x5bd1e995;
            const int r = 24;
            int len = data.Count;
            uint h = 1u ^ (uint)len;
            int i = 0;
            while (len - i >= 4)
            {
                uint k = (uint)(data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24);
                k *= m; k ^= k >> r; k *= m;
                h *= m; h ^= k;
                i += 4;
            }
            switch (len - i)
            {
                case 3: h ^= (uint)data[i + 2] << 16; goto case 2;
                case 2: h ^= (uint)data[i + 1] << 8; goto case 1;
                case 1: h ^= data[i]; h *= m; break;
            }
            h ^= h >> 13; h *= m; h ^= h >> 15;
            return h;
        }

        /// <summary>Retrouve les mods CurseForge à partir de leurs empreintes : empreinte → (projet, fichier).</summary>
        public static async Task<Dictionary<uint, KeyValuePair<long, long>>> CurseForgeMatchAsync(IEnumerable<uint> fingerprints, string apiKey)
        {
            var result = new Dictionary<uint, KeyValuePair<long, long>>();
            var list = fingerprints.Distinct().ToList();
            if (list.Count == 0) return result;
            using (var req = new HttpRequestMessage(HttpMethod.Post, CurseForgeApi + "/fingerprints/" + MinecraftGameId))
            {
                req.Headers.Add("x-api-key", apiKey);
                req.Content = new StringContent(Json.Serialize(new Dictionary<string, object> { { "fingerprints", list } }, false), System.Text.Encoding.UTF8, "application/json");
                using (var res = await Network.Client.SendAsync(req))
                {
                    if (res.StatusCode == System.Net.HttpStatusCode.Forbidden || res.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                        throw new InvalidOperationException("La clé API CurseForge est refusée : vérifie-la dans les Paramètres.");
                    res.EnsureSuccessStatusCode();
                    var data = Obj(Json.Parse(await res.Content.ReadAsStringAsync()) as Dictionary<string, object>, "data");
                    foreach (var match in Items(data != null && data.ContainsKey("exactMatches") ? data["exactMatches"] : null))
                    {
                        var file = Obj(match, "file");
                        uint fp = (uint)Long(file, "fileFingerprint");
                        long project = Long(match, "id"), fileId = Long(file, "id");
                        if (project > 0 && fileId > 0) result[fp] = new KeyValuePair<long, long>(project, fileId);
                    }
                }
            }
            return result;
        }

        /// <summary>Recherche CurseForge pour un autre jeu que Minecraft (ARK: Survival Ascended…).</summary>
        public static async Task<AddonSearchPageVm> CurseForgeGameSearchAsync(string gameId, string query, int offset, string apiKey)
        {
            string url = CurseForgeApi + "/mods/search?gameId=" + Uri.EscapeDataString(gameId) + "&sortField=2&sortOrder=desc&pageSize=20&index=" + offset +
                         (string.IsNullOrWhiteSpace(query) ? "" : "&searchFilter=" + Uri.EscapeDataString(query.Trim()));
            var result = await GetJson(url, apiKey) as Dictionary<string, object>;
            var page = new AddonSearchPageVm { Total = (int)Math.Min(10000, Long(Obj(result, "pagination"), "totalCount")) };
            foreach (var m in Items(result?["data"]))
            {
                var author = Items(m.ContainsKey("authors") ? m["authors"] : null).FirstOrDefault();
                page.Results.Add(new AddonSearchVm
                {
                    Source = CurseForge,
                    ProjectId = Long(m, "id").ToString(),
                    Slug = Json.Str(m, "slug"),
                    Title = Json.Str(m, "name"),
                    Description = Json.Str(m, "summary"),
                    Author = Json.Str(author, "name"),
                    Downloads = Long(m, "downloadCount"),
                    IconUrl = Json.Str(Obj(m, "logo"), "thumbnailUrl"),
                    PageUrl = Platform.WebLink.Safe(Json.Str(Obj(m, "links"), "websiteUrl")),
                });
            }
            return page;
        }

        /// <summary>Identifiant d'un mod CurseForge à partir du nom dans son adresse.</summary>
        public static async Task<string> CurseForgeBySlugAsync(string gameId, string slug, string apiKey)
        {
            var result = await GetJson(CurseForgeApi + "/mods/search?gameId=" + Uri.EscapeDataString(gameId) + "&slug=" + Uri.EscapeDataString(slug), apiKey) as Dictionary<string, object>;
            var m = Items(result?["data"]).FirstOrDefault();
            return m == null ? null : Long(m, "id").ToString();
        }

        /// <summary>Vérifie qu'une clé API CurseForge fonctionne.</summary>
        public static async Task TestCurseForgeKeyAsync(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Colle d'abord ta clé.");
            await GetJson(CurseForgeApi + "/games/" + MinecraftGameId, apiKey.Trim());
        }

        public static async Task<AddonRecord> CurseForgeInfoAsync(string projectId, string apiKey)
        {
            var m = Obj(await GetJson(CurseForgeApi + "/mods/" + Uri.EscapeDataString(projectId), apiKey) as Dictionary<string, object>, "data");
            return new AddonRecord
            {
                Source = CurseForge,
                ProjectId = projectId,
                Title = Json.Str(m, "name") ?? projectId,
                IconUrl = Json.Str(Obj(m, "logo"), "thumbnailUrl"),
                PageUrl = Platform.WebLink.Safe(Json.Str(Obj(m, "links"), "websiteUrl")),
            };
        }
    }
}
