using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Servers;
using Launcher_Serveur.Core.Storage;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Un mod du serveur, vu depuis le côté joueur.</summary>
    public class ClientModVm
    {
        public string FileName { get; set; }
        public string Title { get; set; }
        /// <summary>both = requis pour les joueurs, optional = facultatif, server = serveur seulement, unknown = à vérifier.</summary>
        public string Side { get; set; }
        /// <summary>D'où vient l'information (« Modrinth », « fichier du mod »…).</summary>
        public string Reason { get; set; }
        public bool Include { get; set; }
        public long Size { get; set; }
    }

    public class ClientPackPlanVm
    {
        public bool Supported { get; set; }
        public string Reason { get; set; }
        public string GameVersion { get; set; }
        /// <summary>Fabric, Quilt, Forge ou NeoForge.</summary>
        public string Loader { get; set; }
        /// <summary>Version du loader (détectée, ou à saisir).</summary>
        public string LoaderVersion { get; set; }
        public List<ClientModVm> Mods { get; set; } = new List<ClientModVm>();
        public int ConfigFiles { get; set; }
        public bool CurseForgeReady { get; set; }
        /// <summary>Port du serveur, pour proposer l'adresse.</summary>
        public int Port { get; set; }
        /// <summary>Modrinth injoignable : le tri n'a pu se faire qu'avec les fichiers des mods.</summary>
        public bool Offline { get; set; }
    }

    public class ClientPackRequest
    {
        /// <summary>mrpack, curseforge ou zip.</summary>
        public string Format { get; set; } = "mrpack";
        public string Name { get; set; }
        public string Version { get; set; } = "1.0.0";
        public string LoaderVersion { get; set; }
        public List<string> Files { get; set; } = new List<string>();
        /// <summary>Fichiers « facultatifs » pour les joueurs (l'appli propose de les décocher).</summary>
        public List<string> OptionalFiles { get; set; } = new List<string>();
        public bool IncludeConfig { get; set; }
        /// <summary>Adresse à ajouter à la liste Multijoueur des joueurs (null = aucune).</summary>
        public string ServerAddress { get; set; }
        public string ServerLabel { get; set; }
    }

    /// <summary>
    /// Crée le modpack des joueurs d'un serveur moddé : uniquement les mods dont les joueurs ont besoin,
    /// au format Modrinth (.mrpack), CurseForge (.zip) ou en simple dossier de mods.
    /// </summary>
    public static class ClientPack
    {
        // Sites dont Modrinth accepte les liens dans un .mrpack
        private static readonly string[] MrpackHosts = { "cdn.modrinth.com", "github.com", "raw.githubusercontent.com", "gitlab.com" };

        public static string SideLabel(string side)
        {
            switch (side)
            {
                case "both": return "Pour les joueurs";
                case "optional": return "Facultatifs pour les joueurs";
                case "server": return "Serveur seulement";
                default: return "À vérifier";
            }
        }

        // ───────────────────────── Analyse ─────────────────────────

        public static async Task<ClientPackPlanVm> AnalyzeAsync(ServerInstance s)
        {
            var plan = new ClientPackPlanVm();
            var ctx = ModManager.GetContext(s);
            if (!ctx.Supported || ctx.ProjectType != "mod")
            {
                plan.Reason = ctx.ProjectType == "plugin"
                    ? "Ce serveur utilise des plugins : ils ne servent qu'au serveur, les joueurs jouent avec Minecraft normal. Il n'y a pas de modpack à faire."
                    : ctx.Reason ?? "Le modpack des joueurs est disponible pour les serveurs Minecraft à mods (Fabric, Quilt, Forge, NeoForge).";
                return plan;
            }
            plan.Supported = true;
            plan.GameVersion = ctx.GameVersion;
            plan.Loader = ctx.LoaderName;
            plan.LoaderVersion = DetectLoaderVersion(s, ctx.LoaderName);
            plan.CurseForgeReady = s.App != null && !string.IsNullOrWhiteSpace(s.App.CurseForgeApiKey);
            plan.Port = ReadPort(s.WorkDir);
            string config = Path.Combine(s.WorkDir, "config");
            if (Directory.Exists(config)) plan.ConfigFiles = Directory.GetFiles(config, "*", SearchOption.AllDirectories).Length;

            string folder = Path.Combine(s.WorkDir, "mods");
            if (!Directory.Exists(folder)) return plan;
            var jars = Directory.GetFiles(folder, "*.jar").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToList();
            var registry = ModManager.InstalledSources(s);
            var hashes = jars.ToDictionary(f => f, ModManager.Sha1);

            // 1. Modrinth : chaque projet dit s'il est utile côté joueur
            Dictionary<string, Dictionary<string, object>> versions = new Dictionary<string, Dictionary<string, object>>();
            Dictionary<string, Dictionary<string, object>> projects = new Dictionary<string, Dictionary<string, object>>();
            try
            {
                versions = await ModManager.LookupHashesAsync(hashes.Values);
                projects = await ModManager.ProjectsAsync(versions.Values.Select(v => Json.Str(v, "project_id")));
            }
            catch { plan.Offline = true; }

            var metas = new Dictionary<ClientModVm, JarMeta>();
            foreach (string jar in jars)
            {
                var mod = new ClientModVm { FileName = Path.GetFileName(jar), Size = new FileInfo(jar).Length };
                var meta = ReadJarMetadata(jar);
                metas[mod] = meta;
                mod.Title = meta.Name;
                AddonRecord rec;
                if (registry.TryGetValue(mod.FileName, out rec) && !string.IsNullOrEmpty(rec.Title)) mod.Title = rec.Title;

                Dictionary<string, object> version, project = null;
                if (versions.TryGetValue(hashes[jar], out version)) projects.TryGetValue(Json.Str(version, "project_id") ?? "", out project);
                if (project != null)
                {
                    mod.Title = Json.Str(project, "title") ?? mod.Title;
                    string client = Json.Str(project, "client_side"), server = Json.Str(project, "server_side");
                    if (client == "unsupported") Set(mod, "server", "Modrinth : inutile côté joueur");
                    else if (client == "required") Set(mod, "both", "Modrinth : obligatoire pour les joueurs");
                    else if (client == "optional") Set(mod, "optional", "Modrinth : facultatif côté joueur");
                }
                if (mod.Side == null && meta.Side != null)
                    Set(mod, meta.Side, meta.Side == "server" ? "le fichier du mod dit « serveur seulement »" :
                                        meta.Side == "optional" ? "le fichier du mod dit « facultatif côté joueur »" : "le fichier du mod le demande côté joueur");
                if (mod.Side == null) Set(mod, "unknown", "information introuvable : vérifie sur la page du mod");
                if (string.IsNullOrEmpty(mod.Title)) mod.Title = Path.GetFileNameWithoutExtension(mod.FileName);
                mod.Include = mod.Side != "server";
                plan.Mods.Add(mod);
            }
            // Un mod dont un mod des joueurs a besoin devient obligatoire pour les joueurs (ex. Fabric API pour AppleSkin)
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var user in plan.Mods.Where(m => m.Side != "server").ToList())
                    foreach (string dep in metas[user].Depends)
                        foreach (var lib in plan.Mods.Where(m => m != user && m.Side != "both" && metas[m].Ids.Contains(dep)))
                        {
                            lib.Side = "both";
                            lib.Reason = "nécessaire pour " + user.Title;
                            lib.Include = true;
                            changed = true;
                        }
            }

            // Ordre d'affichage : requis, facultatifs, à vérifier, serveur
            var order = new[] { "both", "optional", "unknown", "server" };
            plan.Mods = plan.Mods.OrderBy(m => Array.IndexOf(order, m.Side)).ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToList();
            return plan;
        }

        private static void Set(ClientModVm mod, string side, string reason) { mod.Side = side; mod.Reason = reason; }

        private class JarMeta
        {
            public string Name;
            public string Side;
            /// <summary>Identifiants fournis par ce fichier (le mod, ses alias et les mods qu'il embarque).</summary>
            public HashSet<string> Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Mods dont il a besoin pour marcher.</summary>
            public HashSet<string> Depends = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        // Dépendances qui ne sont pas des mods
        private static readonly HashSet<string> NotMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "minecraft", "java", "fabricloader", "fabric-loader", "quilt_loader", "quilt_base", "forge", "neoforge", "mixinextras" };

        private static void ReadFabricIds(Dictionary<string, object> d, JarMeta meta, ZipArchive zip, int depth)
        {
            if (d == null) return;
            string id = Json.Str(d, "id");
            if (id != null) meta.Ids.Add(id);
            if (d.ContainsKey("provides") && d["provides"] is System.Collections.IEnumerable provides)
                foreach (var p in provides) if (p != null) meta.Ids.Add(p.ToString());
            // Mods embarqués (Fabric API contient des dizaines de petits modules)
            if (depth > 0 || !d.ContainsKey("jars") || !(d["jars"] is System.Collections.IEnumerable jars)) return;
            foreach (var j in jars.OfType<Dictionary<string, object>>())
            {
                var entry = zip.GetEntry(Json.Str(j, "file") ?? "");
                if (entry == null || entry.Length > 20 * 1024 * 1024) continue;
                try
                {
                    using (var ms = new MemoryStream())
                    {
                        using (var es = entry.Open()) es.CopyTo(ms);
                        ms.Position = 0;
                        using (var inner = new ZipArchive(ms, ZipArchiveMode.Read))
                        {
                            var fm = inner.GetEntry("fabric.mod.json");
                            if (fm != null) ReadFabricIds(Json.ParseObject(Read(fm)), meta, inner, depth + 1);
                        }
                    }
                }
                catch { }
            }
        }

        /// <summary>Lit le nom et le côté (client / serveur) déclarés dans le .jar du mod.</summary>
        private static JarMeta ReadJarMetadata(string jar)
        {
            var meta = new JarMeta();
            try
            {
                using (var zip = ZipFile.OpenRead(jar))
                {
                    var fabric = zip.GetEntry("fabric.mod.json");
                    if (fabric != null)
                    {
                        var d = Json.ParseObject(Read(fabric));
                        meta.Name = Json.Str(d, "name");
                        string env = Json.Str(d, "environment");
                        meta.Side = env == "server" ? "server" : env == "client" ? "both" : null;
                        ReadFabricIds(d, meta, zip, 0);
                        if (d != null && d.ContainsKey("depends") && d["depends"] is Dictionary<string, object> deps)
                            foreach (string k in deps.Keys) if (!NotMods.Contains(k)) meta.Depends.Add(k);
                        return meta;
                    }
                    var quilt = zip.GetEntry("quilt.mod.json");
                    if (quilt != null)
                    {
                        var d = Json.ParseObject(Read(quilt));
                        var loader = d != null && d.ContainsKey("quilt_loader") ? d["quilt_loader"] as Dictionary<string, object> : null;
                        var md = loader != null && loader.ContainsKey("metadata") ? loader["metadata"] as Dictionary<string, object> : null;
                        var mc = d != null && d.ContainsKey("minecraft") ? d["minecraft"] as Dictionary<string, object> : null;
                        meta.Name = Json.Str(md, "name");
                        string qid = Json.Str(loader, "id");
                        if (qid != null) meta.Ids.Add(qid);
                        if (loader != null && loader.ContainsKey("depends") && loader["depends"] is System.Collections.IEnumerable qdeps)
                            foreach (var dep in qdeps)
                            {
                                string depId = dep is Dictionary<string, object> dd ? (Json.Str(dd, "optional") == "True" ? null : Json.Str(dd, "id")) : dep?.ToString();
                                if (depId != null && !NotMods.Contains(depId)) meta.Depends.Add(depId);
                            }
                        string env = Json.Str(mc, "environment");
                        meta.Side = env == "dedicated_server" ? "server" : env == "client" ? "both" : null;
                        return meta;
                    }
                    var toml = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
                    if (toml != null)
                    {
                        string text = Read(toml);
                        var name = Regex.Match(text, @"displayName\s*=\s*""([^""]+)""");
                        if (name.Success) meta.Name = name.Groups[1].Value;
                        var display = Regex.Match(text, @"displayTest\s*=\s*""(\w+)""");
                        if (display.Success && display.Groups[1].Value == "IGNORE_SERVER_VERSION") meta.Side = "server";
                        else if (display.Success && display.Groups[1].Value == "IGNORE_ALL_VERSION") meta.Side = "optional";
                        if (Regex.IsMatch(text, @"clientSideOnly\s*=\s*true")) meta.Side = "both";
                        foreach (Match mid in Regex.Matches(text, @"^\s*modId\s*=\s*""([^""]+)""", RegexOptions.Multiline)) meta.Ids.Add(mid.Groups[1].Value);
                        // [[dependencies.xxx]] modId="yyy" mandatory=true  ou  type="required"
                        foreach (Match block in Regex.Matches(text, @"\[\[dependencies\.[^\]]+\]\]([\s\S]*?)(?=\[\[|\z)"))
                        {
                            string b = block.Groups[1].Value;
                            var depId = Regex.Match(b, @"modId\s*=\s*""([^""]+)""");
                            bool required = Regex.IsMatch(b, @"mandatory\s*=\s*true") || Regex.IsMatch(b, @"type\s*=\s*""required""");
                            bool serverSide = Regex.IsMatch(b, @"side\s*=\s*""SERVER""");
                            if (depId.Success && required && !serverSide && !NotMods.Contains(depId.Groups[1].Value)) meta.Depends.Add(depId.Groups[1].Value);
                        }
                        // Ses propres identifiants ne sont pas des dépendances
                        meta.Depends.ExceptWith(meta.Ids);
                    }
                }
            }
            catch { }
            return meta;
        }

        private static string Read(ZipArchiveEntry e)
        {
            using (var r = new StreamReader(e.Open())) return r.ReadToEnd();
        }

        private static int ReadPort(string dir)
        {
            try
            {
                string props = Path.Combine(dir, "server.properties");
                if (File.Exists(props))
                {
                    var m = Regex.Match(File.ReadAllText(props), @"^server-port\s*=\s*(\d+)", RegexOptions.Multiline);
                    if (m.Success) return int.Parse(m.Groups[1].Value);
                }
            }
            catch { }
            return 25565;
        }

        /// <summary>Version du loader, d'après le .jar du serveur ou le dossier libraries.</summary>
        public static string DetectLoaderVersion(ServerInstance s, string loader)
        {
            string dir = s.WorkDir;
            try
            {
                switch (loader)
                {
                    case "Fabric":
                        foreach (string f in Directory.GetFiles(dir, "*.jar"))
                        {
                            var m = Regex.Match(Path.GetFileName(f), @"loader\.(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
                            if (m.Success) return m.Groups[1].Value;
                        }
                        return Newest(dir, "libraries", "net", "fabricmc", "fabric-loader");
                    case "Quilt":
                        return Newest(dir, "libraries", "org", "quiltmc", "quilt-loader");
                    case "NeoForge":
                        return Newest(dir, "libraries", "net", "neoforged", "neoforge");
                    case "Forge":
                        string forge = Newest(dir, "libraries", "net", "minecraftforge", "forge");
                        // Dossier « 1.20.1-47.3.0 » : on garde la partie Forge
                        if (forge != null && forge.Contains("-")) forge = forge.Substring(forge.IndexOf('-') + 1);
                        return forge;
                }
            }
            catch { }
            return null;
        }

        private static string Newest(string dir, params string[] parts)
        {
            string folder = Path.Combine(new[] { dir }.Concat(parts).ToArray());
            if (!Directory.Exists(folder)) return null;
            return Directory.GetDirectories(folder).Select(Path.GetFileName)
                .OrderByDescending(n => n, Comparer<string>.Create(CompareVersions)).FirstOrDefault();
        }

        private static int CompareVersions(string a, string b)
        {
            var pa = Regex.Split(a, @"[^\d]+").Where(x => x.Length > 0).Select(x => long.TryParse(x, out long v) ? v : 0).ToArray();
            var pb = Regex.Split(b, @"[^\d]+").Where(x => x.Length > 0).Select(x => long.TryParse(x, out long v) ? v : 0).ToArray();
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                long x = i < pa.Length ? pa[i] : 0, y = i < pb.Length ? pb[i] : 0;
                if (x != y) return x.CompareTo(y);
            }
            return string.CompareOrdinal(a, b);
        }

        // ───────────────────────── Export ─────────────────────────

        /// <summary>Crée le modpack. Retourne un petit bilan à afficher.</summary>
        public static async Task<string> ExportAsync(ServerInstance s, ClientPackRequest req, string zipPath, Action<string> progress)
        {
            var ctx = ModManager.GetContext(s);
            if (!ctx.Supported || ctx.ProjectType != "mod") throw new InvalidOperationException("Ce serveur n'a pas de mods.");
            string format = req.Format ?? "mrpack";
            string loaderVersion = (req.LoaderVersion ?? "").Trim();
            if (format != "zip" && loaderVersion.Length == 0)
                throw new InvalidOperationException("Indique la version de " + ctx.LoaderName + " (elle est écrite dans le nom du .jar du serveur ou sur la console au démarrage).");
            string name = string.IsNullOrWhiteSpace(req.Name) ? s.Name : req.Name.Trim();
            string version = string.IsNullOrWhiteSpace(req.Version) ? "1.0.0" : req.Version.Trim();

            // Les fichiers choisis (uniquement des .jar du dossier mods, actifs)
            string modsDir = Path.Combine(s.WorkDir, "mods");
            var wanted = new HashSet<string>(req.Files ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var optional = new HashSet<string>(req.OptionalFiles ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var jars = Directory.Exists(modsDir)
                ? Directory.GetFiles(modsDir, "*.jar").Where(f => wanted.Contains(Path.GetFileName(f))).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
            if (jars.Count == 0) throw new InvalidOperationException("Aucun mod choisi pour les joueurs.");

            int downloaded = 0, embedded = 0;
            string temp = zipPath + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.Create))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    string overrides = format == "zip" ? "" : "overrides/";
                    if (format == "mrpack")
                    {
                        progress("Recherche des mods sur Modrinth…");
                        var hashes = jars.ToDictionary(f => f, ModManager.Sha1);
                        Dictionary<string, Dictionary<string, object>> versions;
                        try { versions = await ModManager.LookupHashesAsync(hashes.Values); }
                        catch { versions = new Dictionary<string, Dictionary<string, object>>(); progress("Modrinth injoignable : les mods sont mis dans le pack."); }
                        var files = new List<object>();
                        foreach (string jar in jars)
                        {
                            string fileName = Path.GetFileName(jar);
                            Dictionary<string, object> v;
                            var file = versions.TryGetValue(hashes[jar], out v) ? ModManager.FileWithHash(v, hashes[jar]) : null;
                            string url = Json.Str(file, "url");
                            Uri uri;
                            if (url != null && Uri.TryCreate(url, UriKind.Absolute, out uri) && MrpackHosts.Contains(uri.Host.ToLowerInvariant()))
                            {
                                files.Add(new Dictionary<string, object>
                                {
                                    { "path", "mods/" + fileName },
                                    { "hashes", new Dictionary<string, object> { { "sha1", hashes[jar] }, { "sha512", Hash(jar, SHA512.Create()) } } },
                                    { "env", new Dictionary<string, object> { { "client", optional.Contains(fileName) ? "optional" : "required" }, { "server", "required" } } },
                                    { "downloads", new List<string> { url } },
                                    { "fileSize", new FileInfo(jar).Length },
                                });
                                downloaded++;
                            }
                            else
                            {
                                zip.CreateEntryFromFile(jar, "overrides/mods/" + fileName, CompressionLevel.Optimal);
                                embedded++;
                            }
                        }
                        var deps = new Dictionary<string, object> { { "minecraft", ctx.GameVersion } };
                        deps[LoaderKeyMrpack(ctx.LoaderName)] = loaderVersion;
                        var index = new Dictionary<string, object>
                        {
                            { "formatVersion", 1 },
                            { "game", "minecraft" },
                            { "versionId", version },
                            { "name", name },
                            { "summary", "Modpack pour rejoindre le serveur « " + s.Name + " »" },
                            { "files", files },
                            { "dependencies", deps },
                        };
                        WriteText(zip, "modrinth.index.json", Json.Serialize(index));
                    }
                    else if (format == "curseforge")
                    {
                        progress("Recherche des mods sur CurseForge…");
                        var registry = ModManager.InstalledSources(s);
                        var ids = new Dictionary<string, KeyValuePair<long, long>>(StringComparer.OrdinalIgnoreCase);
                        foreach (string jar in jars)
                        {
                            AddonRecord rec;
                            long p, f;
                            if (registry.TryGetValue(Path.GetFileName(jar), out rec) && rec.Source == AddonSources.CurseForge &&
                                long.TryParse(rec.ProjectId, out p) && long.TryParse(rec.VersionId, out f))
                                ids[Path.GetFileName(jar)] = new KeyValuePair<long, long>(p, f);
                        }
                        string key = s.App?.CurseForgeApiKey;
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            var rest = jars.Where(j => !ids.ContainsKey(Path.GetFileName(j))).ToList();
                            var prints = rest.ToDictionary(j => j, AddonSources.CurseForgeFingerprint);
                            var found = await AddonSources.CurseForgeMatchAsync(prints.Values, key.Trim());
                            foreach (var kv in prints)
                            {
                                KeyValuePair<long, long> id;
                                if (found.TryGetValue(kv.Value, out id)) ids[Path.GetFileName(kv.Key)] = id;
                            }
                        }
                        var files = new List<object>();
                        var list = new StringBuilder("<h2>" + WebUtility.HtmlEncode(name) + " " + WebUtility.HtmlEncode(version) + "</h2>\n<ul>\n");
                        foreach (string jar in jars)
                        {
                            string fileName = Path.GetFileName(jar);
                            KeyValuePair<long, long> id;
                            if (ids.TryGetValue(fileName, out id))
                            {
                                files.Add(new Dictionary<string, object> { { "projectID", id.Key }, { "fileID", id.Value }, { "required", !optional.Contains(fileName) } });
                                list.Append("<li><a href=\"https://www.curseforge.com/projects/" + id.Key + "\">" + WebUtility.HtmlEncode(fileName) + "</a></li>\n");
                                downloaded++;
                            }
                            else
                            {
                                zip.CreateEntryFromFile(jar, "overrides/mods/" + fileName, CompressionLevel.Optimal);
                                list.Append("<li>" + WebUtility.HtmlEncode(fileName) + " (inclus dans le pack)</li>\n");
                                embedded++;
                            }
                        }
                        list.Append("</ul>\n");
                        var manifest = new Dictionary<string, object>
                        {
                            { "minecraft", new Dictionary<string, object>
                                {
                                    { "version", ctx.GameVersion },
                                    { "modLoaders", new List<object> { new Dictionary<string, object> { { "id", ctx.LoaderName.ToLowerInvariant() + "-" + loaderVersion }, { "primary", true } } } },
                                } },
                            { "manifestType", "minecraftModpack" },
                            { "manifestVersion", 1 },
                            { "name", name },
                            { "version", version },
                            { "author", Environment.UserName ?? "" },
                            { "files", files },
                            { "overrides", "overrides" },
                        };
                        WriteText(zip, "manifest.json", Json.Serialize(manifest));
                        WriteText(zip, "modlist.html", list.ToString());
                    }
                    else
                    {
                        progress("Copie des mods…");
                        foreach (string jar in jars)
                        {
                            zip.CreateEntryFromFile(jar, "mods/" + Path.GetFileName(jar), CompressionLevel.Optimal);
                            embedded++;
                        }
                        WriteText(zip, "LISEZ-MOI.txt", Readme(s, ctx, loaderVersion, req, jars.Count));
                    }

                    // Réglages des mods
                    if (req.IncludeConfig)
                    {
                        progress("Copie des réglages des mods…");
                        string config = Path.Combine(s.WorkDir, "config");
                        if (Directory.Exists(config))
                            foreach (string f in Directory.GetFiles(config, "*", SearchOption.AllDirectories))
                            {
                                string rel = Path.GetRelativePath(s.WorkDir, f).Replace('\\', '/');
                                try { zip.CreateEntryFromFile(f, overrides + rel, CompressionLevel.Optimal); } catch { }
                            }
                    }

                    // Le serveur directement dans la liste « Multijoueur » (pas dans le dossier simple : il écraserait la liste du joueur)
                    if (format != "zip" && !string.IsNullOrWhiteSpace(req.ServerAddress))
                    {
                        var entry = zip.CreateEntry(overrides + "servers.dat");
                        using (var es = entry.Open())
                        {
                            byte[] dat = ServersDat(string.IsNullOrWhiteSpace(req.ServerLabel) ? s.Name : req.ServerLabel.Trim(), req.ServerAddress.Trim());
                            es.Write(dat, 0, dat.Length);
                        }
                    }
                }
                if (File.Exists(zipPath)) File.Delete(zipPath);
                File.Move(temp, zipPath);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }

            string where = format == "mrpack" ? "Modrinth" : format == "curseforge" ? "CurseForge" : null;
            string text = "Modpack créé : " + Path.GetFileName(zipPath) + " (" + Format(new FileInfo(zipPath).Length) + ")\n" +
                          jars.Count + " mod(s) pour les joueurs";
            if (where != null) text += " : " + downloaded + " téléchargé(s) depuis " + where + " à l'installation, " + embedded + " inclus dans le pack";
            text += ".";
            if (format == "curseforge" && embedded > 0 && string.IsNullOrWhiteSpace(s.App?.CurseForgeApiKey))
                text += "\nAstuce : avec ta clé API CurseForge (Paramètres), les mods sont retrouvés sur CurseForge et le pack est plus léger.";
            return text;
        }

        private static string LoaderKeyMrpack(string loader)
        {
            switch (loader)
            {
                case "Fabric": return "fabric-loader";
                case "Quilt": return "quilt-loader";
                case "NeoForge": return "neoforge";
                default: return "forge";
            }
        }

        private static string Readme(ServerInstance s, AddonContext ctx, string loaderVersion, ClientPackRequest req, int count)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Mods pour rejoindre le serveur « " + s.Name + " »");
            sb.AppendLine(new string('=', 50));
            sb.AppendLine();
            sb.AppendLine("1. Installe " + ctx.LoaderName + (loaderVersion.Length > 0 ? " " + loaderVersion : "") + " pour Minecraft " + ctx.GameVersion + " :");
            switch (ctx.LoaderName)
            {
                case "Fabric": sb.AppendLine("   https://fabricmc.net/use/installer/"); break;
                case "Quilt": sb.AppendLine("   https://quiltmc.org/install/"); break;
                case "NeoForge": sb.AppendLine("   https://neoforged.net/"); break;
                default: sb.AppendLine("   https://files.minecraftforge.net/"); break;
            }
            sb.AppendLine("2. Appuie sur Windows + R, tape %appdata%\\.minecraft et valide.");
            sb.AppendLine("3. Copie le dossier « mods »" + (req.IncludeConfig ? " et le dossier « config »" : "") + " de ce zip dans .minecraft");
            sb.AppendLine("   (vide d'abord l'ancien dossier mods s'il contient d'autres mods).");
            sb.AppendLine("4. Lance Minecraft avec le profil " + ctx.LoaderName + ".");
            if (!string.IsNullOrWhiteSpace(req.ServerAddress))
            {
                sb.AppendLine();
                sb.AppendLine("Adresse du serveur : " + req.ServerAddress.Trim());
                sb.AppendLine("(Multijoueur → Ajouter un serveur)");
            }
            sb.AppendLine();
            sb.AppendLine(count + " mod(s). Plus simple : importe plutôt le pack Modrinth ou CurseForge dans Prism Launcher, l'appli Modrinth ou l'appli CurseForge.");
            return sb.ToString().Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
        }

        private static void WriteText(ZipArchive zip, string path, string text)
        {
            var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false))) w.Write(text);
        }

        private static string Hash(string path, HashAlgorithm algo)
        {
            using (algo)
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(algo.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        private static string Format(long bytes)
        {
            if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.#") + " Mo";
            return Math.Max(1, bytes / 1024) + " Ko";
        }

        // ───────────────────────── servers.dat (liste Multijoueur) ─────────────────────────

        /// <summary>Fichier servers.dat de Minecraft (NBT non compressé) contenant un serveur.</summary>
        public static byte[] ServersDat(string label, string address)
        {
            using (var ms = new MemoryStream())
            {
                void Name(string n)
                {
                    byte[] b = Encoding.UTF8.GetBytes(n);
                    ms.WriteByte((byte)(b.Length >> 8)); ms.WriteByte((byte)b.Length);
                    ms.Write(b, 0, b.Length);
                }
                void Str(string key, string value) { ms.WriteByte(8); Name(key); Name(value); }

                ms.WriteByte(10); Name("");                 // racine
                ms.WriteByte(9); Name("servers");           // liste
                ms.WriteByte(10);                           // … de compounds
                ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);  // 1 élément
                Str("ip", address);
                Str("name", label);
                ms.WriteByte(1); Name("acceptTextures"); ms.WriteByte(1);  // accepte le pack de ressources du serveur
                ms.WriteByte(0);                            // fin du serveur
                ms.WriteByte(0);                            // fin de la racine
                return ms.ToArray();
            }
        }
    }
}
