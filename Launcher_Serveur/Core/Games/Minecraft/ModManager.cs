using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Ce qu'un serveur Minecraft peut recevoir : des mods (Fabric, Forge…) ou des plugins (Paper, Spigot…).</summary>
    public class AddonContext
    {
        public bool Supported { get; set; }
        /// <summary>« mod » ou « plugin » (type de projet Modrinth).</summary>
        public string ProjectType { get; set; }
        /// <summary>« Mods » ou « Plugins » (pour l'affichage).</summary>
        public string Label { get; set; }
        public string FolderName { get; set; }
        public string LoaderName { get; set; }
        public List<string> Loaders { get; set; } = new List<string>();
        public string GameVersion { get; set; }
        public string Reason { get; set; }
        /// <summary>Catalogues utilisables pour ce serveur : modrinth, hangar, spigot, curseforge.</summary>
        public List<string> Sources { get; set; } = new List<string>();
        /// <summary>Plateforme Hangar (PAPER, VELOCITY, WATERFALL) ou null.</summary>
        public string HangarPlatform { get; set; }
        /// <summary>CurseForge : 6 = mods, 5 = plugins Bukkit ; type de loader (1 Forge, 4 Fabric, 5 Quilt, 6 NeoForge).</summary>
        public int CurseClassId { get; set; }
        public int CurseLoader { get; set; }
        /// <summary>Une clé API CurseForge est configurée.</summary>
        public bool CurseForgeReady { get; set; }
    }

    public class AddonVm
    {
        public string FileName { get; set; }
        public bool Enabled { get; set; }
        public long Size { get; set; }
        public string ProjectId { get; set; }
        public string Slug { get; set; }
        public string Title { get; set; }
        public string IconUrl { get; set; }
        public string VersionNumber { get; set; }
        public bool UpdateAvailable { get; set; }
        public string UpdateVersionNumber { get; set; }
        /// <summary>D'où vient le fichier : modrinth, hangar, spigot, curseforge, ou null (ajouté à la main).</summary>
        public string Source { get; set; }
        public string PageUrl { get; set; }
    }

    public class AddonsVm
    {
        public AddonContext Context { get; set; } = new AddonContext();
        public List<AddonVm> Installed { get; set; } = new List<AddonVm>();
        public bool UpdatesChecked { get; set; }
    }

    public class AddonSearchVm
    {
        public string ProjectId { get; set; }
        public string Slug { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string Author { get; set; }
        public long Downloads { get; set; }
        public string IconUrl { get; set; }
        public bool Installed { get; set; }
        public string Source { get; set; } = "modrinth";
        /// <summary>Pas téléchargeable automatiquement (site de l'auteur, plugin payant…) : on propose d'ouvrir sa page.</summary>
        public bool External { get; set; }
        public string PageUrl { get; set; }
        /// <summary>Indication de compatibilité (« testé jusqu'à 1.20 »), si la source ne filtre pas par version.</summary>
        public string Compatibility { get; set; }
    }

    public class AddonSearchPageVm
    {
        public List<AddonSearchVm> Results { get; set; } = new List<AddonSearchVm>();
        public int Total { get; set; }
    }

    /// <summary>
    /// Mods et plugins via Modrinth (https://modrinth.com) : recherche, installation avec dépendances,
    /// identification des fichiers déjà présents, activation, mises à jour.
    /// </summary>
    public static partial class ModManager
    {
        private const string Api = "https://api.modrinth.com/v2";
        public const string DisabledSuffix = ".disabled";

        // Fichier (sha1) → projet / version Modrinth, pour ne pas redemander à chaque affichage
        private static readonly ConcurrentDictionary<string, Dictionary<string, object>> versionByHash = new ConcurrentDictionary<string, Dictionary<string, object>>();
        private static readonly ConcurrentDictionary<string, Dictionary<string, object>> projectById = new ConcurrentDictionary<string, Dictionary<string, object>>();

        // ───────────────────────── Contexte ─────────────────────────

        public static AddonContext GetContext(ServerInstance s)
        {
            var ctx = new AddonContext();
            bool isMinecraftJava = s.Profile.UsesJava && string.Equals(s.Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase);
            if (!isMinecraftJava)
            {
                ctx.Reason = "Le gestionnaire de mods et plugins est disponible pour les serveurs Minecraft Java.";
                return ctx;
            }
            var info = s.GetMinecraftInfo();
            ctx.GameVersion = info.Version;
            ctx.LoaderName = string.IsNullOrEmpty(info.Loader) ? "Vanilla" : info.Loader;
            switch (ctx.LoaderName)
            {
                case "Paper": Plugins(ctx, "paper", "spigot", "bukkit"); break;
                case "Purpur": Plugins(ctx, "purpur", "paper", "spigot", "bukkit"); break;
                case "Folia": Plugins(ctx, "folia"); break;
                case "Spigot": Plugins(ctx, "spigot", "bukkit"); break;
                case "Velocity": Plugins(ctx, "velocity"); break;
                case "BungeeCord": Plugins(ctx, "bungeecord", "waterfall"); break;
                case "Fabric": Mods(ctx, "fabric"); break;
                case "Quilt": Mods(ctx, "quilt", "fabric"); break;
                case "Forge": Mods(ctx, "forge"); break;
                case "NeoForge": Mods(ctx, "neoforge"); break;
                default:
                    ctx.Reason = "Ce serveur est en Vanilla : il ne peut pas recevoir de mods ni de plugins.\n" +
                                 "Crée un serveur Paper (plugins) ou Fabric (mods) avec « Nouveau serveur ».";
                    return ctx;
            }
            if (string.IsNullOrEmpty(ctx.GameVersion))
            {
                ctx.Supported = false;
                ctx.Reason = "Version de Minecraft inconnue : démarre le serveur une première fois pour qu'elle soit détectée.";
            }

            // Catalogues compatibles avec ce serveur
            ctx.Sources.Add(AddonSources.Modrinth);
            switch (ctx.LoaderName)
            {
                case "Paper": case "Purpur": case "Folia": ctx.HangarPlatform = "PAPER"; break;
                case "Velocity": ctx.HangarPlatform = "VELOCITY"; break;
                case "BungeeCord": ctx.HangarPlatform = "WATERFALL"; break;
            }
            if (ctx.HangarPlatform != null) ctx.Sources.Add(AddonSources.Hangar);
            bool bukkit = ctx.LoaderName == "Paper" || ctx.LoaderName == "Purpur" || ctx.LoaderName == "Spigot";
            if (bukkit) ctx.Sources.Add(AddonSources.Spigot);
            switch (ctx.LoaderName)
            {
                case "Forge": ctx.CurseClassId = 6; ctx.CurseLoader = 1; break;
                case "Fabric": ctx.CurseClassId = 6; ctx.CurseLoader = 4; break;
                case "Quilt": ctx.CurseClassId = 6; ctx.CurseLoader = 5; break;
                case "NeoForge": ctx.CurseClassId = 6; ctx.CurseLoader = 6; break;
                default: if (bukkit) ctx.CurseClassId = 5; break;
            }
            if (ctx.CurseClassId > 0) ctx.Sources.Add(AddonSources.CurseForge);
            ctx.CurseForgeReady = s.App != null && !string.IsNullOrWhiteSpace(s.App.CurseForgeApiKey);
            return ctx;
        }

        // ───────────────────────── Fichiers installés depuis Hangar / SpigotMC / CurseForge ─────────────────────────

        private const string RegistryFile = ".launcher_sources.json";

        private static string RegistryKey(string fileName)
        {
            return fileName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) ? fileName.Substring(0, fileName.Length - DisabledSuffix.Length) : fileName;
        }

        private static Dictionary<string, AddonRecord> LoadRegistry(string folder)
        {
            var d = Json.Load<Dictionary<string, AddonRecord>>(Path.Combine(folder, RegistryFile));
            return d == null ? new Dictionary<string, AddonRecord>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, AddonRecord>(d, StringComparer.OrdinalIgnoreCase);
        }

        private static void SaveRegistry(string folder, Dictionary<string, AddonRecord> registry)
        {
            // On oublie les fichiers qui n'existent plus
            foreach (var key in registry.Keys.ToList())
                if (!File.Exists(Path.Combine(folder, key)) && !File.Exists(Path.Combine(folder, key + DisabledSuffix))) registry.Remove(key);
            Directory.CreateDirectory(folder);
            Json.Save(Path.Combine(folder, RegistryFile), registry);
        }

        private static string ApiKey(ServerInstance s)
        {
            string key = s.App?.CurseForgeApiKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Ajoute ta clé API CurseForge dans les Paramètres (elle est gratuite).");
            return key.Trim();
        }

        private static Task<AddonFile> LatestFrom(ServerInstance s, AddonContext ctx, string source, string projectId)
        {
            switch (source)
            {
                case AddonSources.Hangar: return AddonSources.HangarLatestAsync(ctx, projectId);
                case AddonSources.Spigot: return AddonSources.SpigotLatestAsync(projectId);
                case AddonSources.CurseForge: return AddonSources.CurseForgeLatestAsync(ctx, projectId, ApiKey(s));
            }
            throw new InvalidOperationException("Source inconnue.");
        }

        private static async Task<AddonRecord> InfoFrom(ServerInstance s, string source, string projectId)
        {
            try
            {
                switch (source)
                {
                    case AddonSources.Hangar: return await AddonSources.HangarInfoAsync(projectId);
                    case AddonSources.Spigot: return await AddonSources.SpigotInfoAsync(projectId);
                    case AddonSources.CurseForge: return await AddonSources.CurseForgeInfoAsync(projectId, ApiKey(s));
                }
            }
            catch { }
            return new AddonRecord { Source = source, ProjectId = projectId, Title = projectId };
        }

        private static async Task InstallOtherRecursive(ServerInstance s, AddonContext ctx, string folder, string source, string projectId,
            Dictionary<string, AddonRecord> registry, List<string> done, Action<string> log, int depth)
        {
            if (depth > 6 || registry.Values.Any(r => r.Source == source && r.ProjectId == projectId)) return;
            var file = await LatestFrom(s, ctx, source, projectId);
            var info = await InfoFrom(s, source, projectId);
            if (file == null)
            {
                if (depth == 0) throw new InvalidOperationException("Aucune version de « " + info.Title + " » compatible avec " + ctx.LoaderName + " " + ctx.GameVersion + ".");
                log("Dépendance ignorée (pas de version compatible) : " + info.Title);
                return;
            }
            if (file.External)
            {
                string page = file.PageUrl ?? info.PageUrl;
                if (depth == 0) throw new InvalidOperationException("« " + info.Title + " » ne peut pas être installé automatiquement (téléchargement sur le site de l'auteur" +
                                                                    (page != null ? " : " + page : "") + ").");
                log("Dépendance à installer à la main : " + info.Title + (page != null ? " (" + page + ")" : ""));
                return;
            }
            string name = await AddonSources.DownloadAsync(file, folder);
            info.VersionId = file.VersionId;
            info.VersionName = file.VersionName;
            registry[name] = info;
            SaveRegistry(folder, registry);
            done.Add(info.Title);
            log((depth == 0 ? "Installé : " : "Dépendance installée : ") + info.Title + " " + file.VersionName + " (" + AddonSources.Label(source) + ", " + name + ")");
            foreach (string dep in file.RequiredDependencies)
                await InstallOtherRecursive(s, ctx, folder, source, dep, registry, done, log, depth + 1);
        }

        private static void Plugins(AddonContext c, params string[] loaders)
        {
            c.Supported = true;
            c.ProjectType = "plugin";
            c.Label = "Plugins";
            c.FolderName = "plugins";
            c.Loaders = loaders.ToList();
        }

        private static void Mods(AddonContext c, params string[] loaders)
        {
            c.Supported = true;
            c.ProjectType = "mod";
            c.Label = "Mods";
            c.FolderName = "mods";
            c.Loaders = loaders.ToList();
        }

        private static string Folder(ServerInstance s, AddonContext ctx)
        {
            return Path.Combine(s.WorkDir, ctx.FolderName);
        }

        // ───────────────────────── Liste des fichiers installés ─────────────────────────

        public static async Task<AddonsVm> ListAsync(ServerInstance s, bool checkUpdates)
        {
            var vm = new AddonsVm { Context = GetContext(s) };
            if (!vm.Context.Supported) return vm;
            string folder = Folder(s, vm.Context);
            if (!Directory.Exists(folder)) return vm;

            var files = Directory.GetFiles(folder)
                .Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jar" + DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var hashes = new Dictionary<string, string>();
            foreach (string f in files)
            {
                var info = new FileInfo(f);
                bool enabled = !f.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
                var addon = new AddonVm
                {
                    FileName = info.Name,
                    Enabled = enabled,
                    Size = info.Length,
                    Title = CleanName(info.Name),
                };
                vm.Installed.Add(addon);
                try { hashes[Sha1(f)] = info.Name; } catch { }
            }

            // Identification des fichiers sur Modrinth (titre, icône, version)
            try
            {
                var unknown = hashes.Keys.Where(h => !versionByHash.ContainsKey(h)).ToList();
                if (unknown.Count > 0)
                {
                    var found = await PostJson(Api + "/version_files", new Dictionary<string, object> { { "hashes", unknown }, { "algorithm", "sha1" } }) as Dictionary<string, object>;
                    if (found != null)
                        foreach (var kv in found)
                            if (kv.Value is Dictionary<string, object>) versionByHash[kv.Key] = (Dictionary<string, object>)kv.Value;
                }
                var projectIds = hashes.Keys.Where(versionByHash.ContainsKey).Select(h => Json.Str(versionByHash[h], "project_id"))
                    .Where(id => id != null && !projectById.ContainsKey(id)).Distinct().ToList();
                if (projectIds.Count > 0)
                {
                    var projects = await GetJson(Api + "/projects?ids=" + Uri.EscapeDataString(Json.Serialize(projectIds, false))) as IEnumerable;
                    if (projects != null)
                        foreach (var p in projects.OfType<Dictionary<string, object>>()) projectById[Json.Str(p, "id")] = p;
                }
                foreach (var kv in hashes)
                {
                    var addon = vm.Installed.First(a => a.FileName == kv.Value);
                    Dictionary<string, object> version;
                    if (!versionByHash.TryGetValue(kv.Key, out version)) continue;
                    addon.ProjectId = Json.Str(version, "project_id");
                    addon.VersionNumber = Json.Str(version, "version_number");
                    Dictionary<string, object> project;
                    if (addon.ProjectId != null && projectById.TryGetValue(addon.ProjectId, out project))
                    {
                        addon.Title = Json.Str(project, "title") ?? addon.Title;
                        addon.IconUrl = Json.Str(project, "icon_url");
                        addon.Slug = Json.Str(project, "slug");
                    }
                }

                // Mises à jour disponibles pour cette version de Minecraft et ce loader
                if (checkUpdates && hashes.Count > 0)
                {
                    var updates = await PostJson(Api + "/version_files/update", new Dictionary<string, object>
                    {
                        { "hashes", hashes.Keys.ToList() }, { "algorithm", "sha1" },
                        { "loaders", vm.Context.Loaders }, { "game_versions", new List<string> { vm.Context.GameVersion } },
                    }) as Dictionary<string, object>;
                    if (updates != null)
                    {
                        foreach (var kv in updates)
                        {
                            var latest = kv.Value as Dictionary<string, object>;
                            string fileName;
                            Dictionary<string, object> current;
                            if (latest == null || !hashes.TryGetValue(kv.Key, out fileName)) continue;
                            if (versionByHash.TryGetValue(kv.Key, out current) && Json.Str(current, "id") == Json.Str(latest, "id")) continue;
                            // Une version stable installée n'est pas « à mettre à jour » vers une bêta : l'installation choisit la stable
                            if (current != null && Json.Str(current, "version_type") == "release" && Json.Str(latest, "version_type") != "release")
                            {
                                var stable = await LatestCompatible(vm.Context, Json.Str(current, "project_id"));
                                if (stable == null || Json.Str(stable, "id") == Json.Str(current, "id")) continue;
                                latest = stable;
                            }
                            var addon = vm.Installed.First(a => a.FileName == fileName);
                            addon.UpdateAvailable = true;
                            addon.UpdateVersionNumber = Json.Str(latest, "version_number");
                        }
                    }
                    vm.UpdatesChecked = true;
                }
            }
            catch { /* Modrinth injoignable : on affiche quand même les fichiers */ }

            // Fichiers venus de Hangar, SpigotMC ou CurseForge
            var registry = LoadRegistry(folder);
            foreach (var addon in vm.Installed)
            {
                AddonRecord rec;
                if (!registry.TryGetValue(RegistryKey(addon.FileName), out rec))
                {
                    if (addon.ProjectId != null) { addon.Source = AddonSources.Modrinth; if (addon.Slug != null) addon.PageUrl = "https://modrinth.com/project/" + addon.Slug; }
                    continue;
                }
                // Installé depuis une autre source : c'est elle qui décide (même si Modrinth connaît aussi le fichier)
                addon.UpdateAvailable = false;
                addon.UpdateVersionNumber = null;
                addon.Slug = null;
                addon.Source = rec.Source;
                addon.ProjectId = rec.ProjectId;
                addon.Title = rec.Title ?? addon.Title;
                addon.IconUrl = rec.IconUrl;
                addon.VersionNumber = rec.VersionName;
                addon.PageUrl = Platform.WebLink.Safe(rec.PageUrl);
                if (!checkUpdates) continue;
                try
                {
                    var latest = await LatestFrom(s, vm.Context, rec.Source, rec.ProjectId);
                    if (latest != null && !latest.External && latest.VersionId != rec.VersionId)
                    {
                        addon.UpdateAvailable = true;
                        addon.UpdateVersionNumber = latest.VersionName;
                    }
                }
                catch { }
            }
            return vm;
        }

        // ───────────────────────── Recherche ─────────────────────────

        public static async Task<AddonSearchPageVm> SearchAsync(ServerInstance s, string query, int offset, string source = AddonSources.Modrinth)
        {
            var ctx = GetContext(s);
            var page = new AddonSearchPageVm();
            if (!ctx.Supported) return page;
            source = string.IsNullOrEmpty(source) ? AddonSources.Modrinth : source;
            if (!ctx.Sources.Contains(source)) throw new InvalidOperationException(AddonSources.Label(source) + " ne propose rien pour ce serveur.");
            if (source != AddonSources.Modrinth)
            {
                if (source == AddonSources.Hangar) page = await AddonSources.HangarSearchAsync(ctx, query, Math.Max(0, offset));
                else if (source == AddonSources.Spigot) page = await AddonSources.SpigotSearchAsync(ctx, query, Math.Max(0, offset));
                else page = await AddonSources.CurseForgeSearchAsync(ctx, query, Math.Max(0, offset), ApiKey(s));
                var mine = LoadRegistry(Folder(s, ctx)).Values.Where(r => r.Source == source).Select(r => r.ProjectId);
                var installed = new HashSet<string>(mine);
                foreach (var r in page.Results) r.Installed = installed.Contains(r.ProjectId);
                return page;
            }
            var facets = new List<List<string>>
            {
                new List<string> { "project_type:" + ctx.ProjectType },
                ctx.Loaders.Select(l => "categories:" + l).ToList(),
                new List<string> { "versions:" + ctx.GameVersion },
            };
            // Mods : on exclut ceux qui ne marchent que côté joueur (shaders, minimap…)
            if (ctx.ProjectType == "mod") facets.Add(new List<string> { "server_side:required", "server_side:optional" });
            string url = Api + "/search?limit=20&offset=" + Math.Max(0, offset) +
                         "&index=" + (string.IsNullOrWhiteSpace(query) ? "downloads" : "relevance") +
                         "&query=" + Uri.EscapeDataString(query ?? "") +
                         "&facets=" + Uri.EscapeDataString(Json.Serialize(facets, false));
            var result = await GetJson(url) as Dictionary<string, object>;
            if (result == null) return page;
            page.Total = (int)Convert.ToInt64(result.ContainsKey("total_hits") ? result["total_hits"] : 0);

            var installedIds = new HashSet<string>((await ListAsync(s, false)).Installed.Where(a => a.ProjectId != null).Select(a => a.ProjectId));
            foreach (var hit in ((IEnumerable)result["hits"]).OfType<Dictionary<string, object>>())
            {
                string id = Json.Str(hit, "project_id");
                page.Results.Add(new AddonSearchVm
                {
                    ProjectId = id,
                    Slug = Json.Str(hit, "slug"),
                    Title = Json.Str(hit, "title"),
                    Description = Json.Str(hit, "description"),
                    Author = Json.Str(hit, "author"),
                    Downloads = hit.ContainsKey("downloads") ? Convert.ToInt64(hit["downloads"]) : 0,
                    IconUrl = Json.Str(hit, "icon_url"),
                    Installed = installedIds.Contains(id),
                    PageUrl = "https://modrinth.com/project/" + Json.Str(hit, "slug"),
                });
            }
            return page;
        }

        // ───────────────────────── Installation ─────────────────────────

        /// <summary>Installe la dernière version compatible d'un projet, et ses dépendances obligatoires.</summary>
        public static async Task<List<string>> InstallAsync(ServerInstance s, string projectId, Action<string> log, string source = AddonSources.Modrinth)
        {
            var ctx = GetContext(s);
            if (!ctx.Supported) throw new InvalidOperationException(ctx.Reason);
            string folder = Folder(s, ctx);
            Directory.CreateDirectory(folder);
            if (!string.IsNullOrEmpty(source) && source != AddonSources.Modrinth)
            {
                if (!ctx.Sources.Contains(source)) throw new InvalidOperationException(AddonSources.Label(source) + " ne propose rien pour ce serveur.");
                var registry = LoadRegistry(folder);
                var installed = new List<string>();
                await InstallOtherRecursive(s, ctx, folder, source, projectId, registry, installed, log, 0);
                return installed;
            }
            var installedIds = new HashSet<string>((await ListAsync(s, false)).Installed.Where(a => a.ProjectId != null).Select(a => a.ProjectId));
            var done = new List<string>();
            await InstallRecursive(ctx, folder, projectId, installedIds, done, log, 0);
            return done;
        }

        private static async Task InstallRecursive(AddonContext ctx, string folder, string projectId, HashSet<string> installed,
            List<string> done, Action<string> log, int depth)
        {
            if (depth > 6 || installed.Contains(projectId)) return;
            var version = await LatestCompatible(ctx, projectId);
            if (version == null)
            {
                if (depth == 0) throw new InvalidOperationException("Aucune version compatible avec " + ctx.LoaderName + " " + ctx.GameVersion + ".");
                log("Dépendance ignorée (pas de version compatible) : " + projectId);
                return;
            }
            var file = PrimaryFile(version);
            string name = await DownloadFile(file, folder);
            installed.Add(projectId);
            string title = await ProjectTitle(projectId);
            done.Add(title);
            log((depth == 0 ? "Installé : " : "Dépendance installée : ") + title + " " + Json.Str(version, "version_number") + " (" + name + ")");

            object deps;
            if (version.TryGetValue("dependencies", out deps) && deps is IEnumerable)
            {
                foreach (var d in ((IEnumerable)deps).OfType<Dictionary<string, object>>())
                {
                    if (Json.Str(d, "dependency_type") != "required") continue;
                    string depProject = Json.Str(d, "project_id");
                    if (depProject == null && Json.Str(d, "version_id") != null)
                    {
                        var depVersion = await GetJson(Api + "/version/" + Json.Str(d, "version_id")) as Dictionary<string, object>;
                        depProject = Json.Str(depVersion, "project_id");
                    }
                    if (depProject != null) await InstallRecursive(ctx, folder, depProject, installed, done, log, depth + 1);
                }
            }
        }

        private static async Task<Dictionary<string, object>> LatestCompatible(AddonContext ctx, string projectId)
        {
            string url = Api + "/project/" + Uri.EscapeDataString(projectId) + "/version" +
                         "?loaders=" + Uri.EscapeDataString(Json.Serialize(ctx.Loaders, false)) +
                         "&game_versions=" + Uri.EscapeDataString(Json.Serialize(new[] { ctx.GameVersion }, false));
            var versions = (await GetJson(url) as IEnumerable)?.OfType<Dictionary<string, object>>().ToList() ?? new List<Dictionary<string, object>>();
            // Une version stable de préférence, sinon la plus récente (bêta)
            return versions.FirstOrDefault(v => Json.Str(v, "version_type") == "release") ?? versions.FirstOrDefault();
        }

        private static Dictionary<string, object> PrimaryFile(Dictionary<string, object> version)
        {
            var files = ((IEnumerable)version["files"]).OfType<Dictionary<string, object>>().ToList();
            return files.FirstOrDefault(f => f.ContainsKey("primary") && Convert.ToBoolean(f["primary"])) ?? files.First();
        }

        /// <summary>Identifie des fichiers sur Modrinth par leur empreinte SHA-1 : empreinte → version Modrinth.</summary>
        public static async Task<Dictionary<string, Dictionary<string, object>>> LookupHashesAsync(IEnumerable<string> sha1s)
        {
            var wanted = sha1s.Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList();
            var unknown = wanted.Where(h => !versionByHash.ContainsKey(h)).ToList();
            for (int i = 0; i < unknown.Count; i += 500)
            {
                var found = await PostJson(Api + "/version_files", new Dictionary<string, object> { { "hashes", unknown.Skip(i).Take(500).ToList() }, { "algorithm", "sha1" } }) as Dictionary<string, object>;
                if (found != null)
                    foreach (var kv in found)
                        if (kv.Value is Dictionary<string, object>) versionByHash[kv.Key] = (Dictionary<string, object>)kv.Value;
            }
            var result = new Dictionary<string, Dictionary<string, object>>();
            foreach (string h in wanted)
            {
                Dictionary<string, object> v;
                if (versionByHash.TryGetValue(h, out v)) result[h] = v;
            }
            return result;
        }

        /// <summary>Le fichier d'une version Modrinth qui a cette empreinte (adresse de téléchargement…).</summary>
        public static Dictionary<string, object> FileWithHash(Dictionary<string, object> version, string sha1)
        {
            object files;
            if (version == null || !version.TryGetValue("files", out files) || !(files is IEnumerable)) return null;
            return ((IEnumerable)files).OfType<Dictionary<string, object>>().FirstOrDefault(f =>
                string.Equals(Json.Str(f.ContainsKey("hashes") ? f["hashes"] as Dictionary<string, object> : null, "sha1"), sha1, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Télécharge un fichier depuis le CDN de Modrinth et vérifie son empreinte avant de le mettre en place.</summary>
        public static async Task DownloadVerifiedAsync(string url, string sha1, string target)
        {
            if (url == null || !url.StartsWith("https://cdn.modrinth.com/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Adresse refusée : " + url);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temp = target + ".download";
            using (var response = await Network.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                using (var input = await response.Content.ReadAsStreamAsync())
                using (var output = File.Create(temp))
                    await input.CopyToAsync(output);
            }
            if (!string.IsNullOrEmpty(sha1) && !string.Equals(Sha1(temp), sha1, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temp);
                throw new InvalidOperationException("Téléchargement corrompu : " + Path.GetFileName(target));
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
        }

        private static async Task<string> DownloadFile(Dictionary<string, object> file, string folder)
        {
            string url = Json.Str(file, "url");
            string name = Path.GetFileName(Json.Str(file, "filename") ?? "");
            // Sécurité : seulement des .jar depuis le CDN de Modrinth
            if (url == null || !url.StartsWith("https://cdn.modrinth.com/", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("Fichier refusé : " + name);
            string target = Path.Combine(folder, name);
            string temp = target + ".download";
            using (var response = await Network.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                using (var input = await response.Content.ReadAsStreamAsync())
                using (var output = File.Create(temp))
                    await input.CopyToAsync(output);
            }
            // Vérification de l'empreinte fournie par Modrinth
            var hashes = file.ContainsKey("hashes") ? file["hashes"] as Dictionary<string, object> : null;
            string expected = Json.Str(hashes, "sha1");
            if (expected != null && !string.Equals(Sha1(temp), expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temp);
                throw new InvalidOperationException("Téléchargement corrompu : " + name);
            }
            if (File.Exists(target)) File.Delete(target);
            if (File.Exists(target + DisabledSuffix)) File.Delete(target + DisabledSuffix);
            File.Move(temp, target);
            return name;
        }

        private static async Task<string> ProjectTitle(string projectId)
        {
            Dictionary<string, object> p;
            if (projectById.TryGetValue(projectId, out p)) return Json.Str(p, "title") ?? projectId;
            try
            {
                p = await GetJson(Api + "/project/" + Uri.EscapeDataString(projectId)) as Dictionary<string, object>;
                if (p != null) { projectById[projectId] = p; return Json.Str(p, "title") ?? projectId; }
            }
            catch { }
            return projectId;
        }

        // ───────────────────────── Fichiers installés ─────────────────────────

        private static string SafeFile(ServerInstance s, string fileName)
        {
            var ctx = GetContext(s);
            if (!ctx.Supported) throw new InvalidOperationException(ctx.Reason);
            if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName) ||
                !(fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".jar" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Nom de fichier invalide.");
            string path = Path.Combine(Folder(s, ctx), fileName);
            if (!File.Exists(path)) throw new InvalidOperationException("Fichier introuvable : " + fileName);
            return path;
        }

        public static void SetEnabled(ServerInstance s, string fileName, bool enabled)
        {
            string path = SafeFile(s, fileName);
            bool isEnabled = !path.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
            if (isEnabled == enabled) return;
            string target = enabled ? path.Substring(0, path.Length - DisabledSuffix.Length) : path + DisabledSuffix;
            try
            {
                if (File.Exists(target)) File.Delete(target);
                File.Move(path, target);
            }
            catch (IOException ex) when (s.IsActive)
            {
                throw new IOException("Le serveur utilise ce fichier : arrête le serveur pour " + (enabled ? "l'activer" : "le désactiver") + ".", ex);
            }
        }

        public static void Delete(ServerInstance s, string fileName)
        {
            try { File.Delete(SafeFile(s, fileName)); }
            catch (IOException ex) when (s.IsActive)
            {
                throw new IOException("Le serveur utilise ce fichier : arrête le serveur pour le supprimer.", ex);
            }
            var ctx = GetContext(s);
            string folder = Folder(s, ctx);
            var registry = LoadRegistry(folder);
            if (registry.Remove(RegistryKey(fileName))) SaveRegistry(folder, registry);
        }

        /// <summary>Met à jour un fichier (ou tous si fileName est null). Retourne les noms mis à jour.</summary>
        public static async Task<List<string>> UpdateAsync(ServerInstance s, string fileName, Action<string> log)
        {
            var list = await ListAsync(s, true);
            var ctx = list.Context;
            var targets = list.Installed.Where(a => a.UpdateAvailable && a.ProjectId != null && (fileName == null || a.FileName == fileName)).ToList();
            var done = new List<string>();
            foreach (var addon in targets)
            {
                try
                {
                    if (addon.Source != null && addon.Source != AddonSources.Modrinth)
                    {
                        // Hangar / SpigotMC / CurseForge
                        string folder = Folder(s, ctx);
                        var registry = LoadRegistry(folder);
                        AddonRecord rec;
                        if (!registry.TryGetValue(RegistryKey(addon.FileName), out rec)) continue;
                        var latest = await LatestFrom(s, ctx, rec.Source, rec.ProjectId);
                        if (latest == null || latest.External) continue;
                        string oldFile = SafeFile(s, addon.FileName);
                        string name = await AddonSources.DownloadAsync(latest, folder);
                        if (!string.Equals(Path.GetFileName(oldFile), name, StringComparison.OrdinalIgnoreCase) && File.Exists(oldFile)) File.Delete(oldFile);
                        registry.Remove(RegistryKey(addon.FileName));
                        rec.VersionId = latest.VersionId;
                        rec.VersionName = latest.VersionName;
                        registry[name] = rec;
                        SaveRegistry(folder, registry);
                        if (!addon.Enabled) SetEnabled(s, name, false);
                        done.Add(addon.Title);
                        log("Mis à jour : " + addon.Title + " → " + latest.VersionName);
                        continue;
                    }
                    var version = await LatestCompatible(ctx, addon.ProjectId);
                    if (version == null) continue;
                    // Déjà la version choisie (même fichier) : rien à retélécharger
                    string currentSha = Sha1(SafeFile(s, addon.FileName));
                    if (string.Equals(Json.Str(PrimaryFile(version).ContainsKey("hashes") ? PrimaryFile(version)["hashes"] as Dictionary<string, object> : null, "sha1"), currentSha, StringComparison.OrdinalIgnoreCase)) continue;
                    string oldPath = SafeFile(s, addon.FileName);
                    string newName = await DownloadFile(PrimaryFile(version), Folder(s, ctx));
                    string newPath = Path.Combine(Folder(s, ctx), newName);
                    if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) && File.Exists(oldPath)) File.Delete(oldPath);
                    if (!addon.Enabled) SetEnabled(s, newName, false);
                    done.Add(addon.Title);
                    log("Mis à jour : " + addon.Title + " → " + Json.Str(version, "version_number"));
                }
                catch (Exception ex)
                {
                    log("Échec de la mise à jour de " + addon.Title + " : " + ex.Message);
                }
            }
            return done;
        }

        // ───────────────────────── Outils ─────────────────────────

        private static string CleanName(string fileName)
        {
            string n = fileName;
            if (n.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - DisabledSuffix.Length);
            if (n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            return n;
        }

        // Empreintes déjà calculées : un fichier qui n'a pas changé (même taille, même date) n'est pas relu
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<long, DateTime, string>> sha1Cache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<long, DateTime, string>>(StringComparer.OrdinalIgnoreCase);

        public static string Sha1(string path)
        {
            var info = new FileInfo(path);
            Tuple<long, DateTime, string> cached;
            if (info.Exists && sha1Cache.TryGetValue(info.FullName, out cached) && cached.Item1 == info.Length && cached.Item2 == info.LastWriteTimeUtc)
                return cached.Item3;
            string hash;
            using (var sha = SHA1.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                hash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            info.Refresh();
            if (sha1Cache.Count > 5000) sha1Cache.Clear();
            sha1Cache[info.FullName] = Tuple.Create(info.Length, info.LastWriteTimeUtc, hash);
            return hash;
        }

        /// <summary>Fiches de projets Modrinth (titre, côté client / serveur…), par identifiant.</summary>
        public static async Task<Dictionary<string, Dictionary<string, object>>> ProjectsAsync(IEnumerable<string> ids)
        {
            var result = new Dictionary<string, Dictionary<string, object>>();
            var list = ids.Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
            for (int i = 0; i < list.Count; i += 100)
            {
                string url = Api + "/projects?ids=" + Uri.EscapeDataString(Json.Serialize(list.Skip(i).Take(100).ToList(), false));
                foreach (var p in ((await GetJson(url)) as IEnumerable ?? new object[0]).OfType<Dictionary<string, object>>())
                {
                    string id = Json.Str(p, "id");
                    if (id != null) result[id] = p;
                }
            }
            return result;
        }

        /// <summary>Ce que le launcher sait des fichiers installés depuis Hangar / SpigotMC / CurseForge (clé = nom du fichier).</summary>
        public static Dictionary<string, AddonRecord> InstalledSources(ServerInstance s)
        {
            var ctx = GetContext(s);
            return ctx.FolderName == null ? new Dictionary<string, AddonRecord>(StringComparer.OrdinalIgnoreCase) : LoadRegistry(Folder(s, ctx));
        }

        private static async Task<object> GetJson(string url)
        {
            return Json.Parse(await Network.Client.GetStringAsync(url));
        }

        private static async Task<object> PostJson(string url, object body)
        {
            using (var content = new StringContent(Json.Serialize(body, false), Encoding.UTF8, "application/json"))
            using (var response = await Network.Client.PostAsync(url, content))
            {
                response.EnsureSuccessStatusCode();
                return Json.Parse(await response.Content.ReadAsStringAsync());
            }
        }

        public static string FormatDownloads(long n)
        {
            if (n >= 1000000) return (n / 1000000.0).ToString("0.#", CultureInfo.GetCultureInfo("fr-FR")) + " M";
            if (n >= 1000) return (n / 1000.0).ToString("0.#", CultureInfo.GetCultureInfo("fr-FR")) + " k";
            return n.ToString();
        }
    }
}
