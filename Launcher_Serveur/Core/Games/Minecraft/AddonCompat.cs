using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Platform;
using Launcher_Serveur.Core.Servers;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Un plugin ou un mod face à une nouvelle version de Minecraft.</summary>
    public class CompatItemVm
    {
        public string FileName { get; set; }
        public string Title { get; set; }
        public string IconUrl { get; set; }
        public string PageUrl { get; set; }
        /// <summary>
        /// « update » : une version pour la nouvelle version de Minecraft existe (elle sera installée) ;
        /// « ok » : le fichier actuel la supporte déjà ;
        /// « none » : rien pour cette version pour l'instant ;
        /// « manual » : pas sur Modrinth (ajouté à la main, Hangar, SpigotMC, CurseForge…) : à vérifier soi-même.
        /// </summary>
        public string Status { get; set; }
        public string CurrentVersion { get; set; }
        public string NewVersion { get; set; }
        /// <summary>La version proposée est une bêta (aucune version stable pour cette version de Minecraft).</summary>
        public bool NewIsBeta { get; set; }
        /// <summary>Ce qui sera fait par défaut pour « none » : « disable » (mods) ou « keep » (plugins).</summary>
        public string DefaultAction { get; set; }
        public string Source { get; set; }
        internal string ProjectId;
        internal Dictionary<string, object> NewVersionData;
    }

    public class CompatReportVm
    {
        public string Target { get; set; }
        /// <summary>« Plugins » ou « Mods ».</summary>
        public string Label { get; set; }
        /// <summary>« plugin » ou « mod ».</summary>
        public string Kind { get; set; }
        public bool Supported { get; set; }
        public string Error { get; set; }
        public List<CompatItemVm> Items { get; set; } = new List<CompatItemVm>();
        /// <summary>Fichiers déjà désactivés : laissés de côté.</summary>
        public int DisabledCount { get; set; }

        public int Count(string status) { return Items.Count(i => i.Status == status); }
    }

    /// <summary>Choix faits avant la mise à jour : fichier → « update », « keep » ou « disable ».</summary>
    public class AddonPlanVm
    {
        /// <summary>Mettre à jour les plugins/mods en même temps que le serveur.</summary>
        public bool UpdateAddons { get; set; } = true;
        public Dictionary<string, string> Actions { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Plugin/mod désactivé à une mise à jour, en attendant une version compatible.</summary>
    public class WaitingAddon
    {
        public string FileName { get; set; }
        public string ProjectId { get; set; }
        public string Title { get; set; }
        public string GameVersion { get; set; }
        /// <summary>Une version compatible existe (vu à la dernière vérification).</summary>
        public bool Available { get; set; }
        public string AvailableVersion { get; set; }
        public bool Notified { get; set; }
        public DateTime LastCheck { get; set; }
    }

    public static partial class ModManager
    {
        private static readonly ConcurrentDictionary<string, Tuple<DateTime, CompatReportVm>> compatCache = new ConcurrentDictionary<string, Tuple<DateTime, CompatReportVm>>();

        private static AddonContext For(AddonContext ctx, string gameVersion)
        {
            return new AddonContext
            {
                Supported = ctx.Supported, ProjectType = ctx.ProjectType, Label = ctx.Label, FolderName = ctx.FolderName,
                LoaderName = ctx.LoaderName, Loaders = ctx.Loaders, GameVersion = gameVersion, Sources = ctx.Sources,
                HangarPlatform = ctx.HangarPlatform, CurseClassId = ctx.CurseClassId, CurseLoader = ctx.CurseLoader, CurseForgeReady = ctx.CurseForgeReady,
            };
        }

        private static List<string> GameVersions(Dictionary<string, object> version)
        {
            object v;
            if (version == null || !version.TryGetValue("game_versions", out v) || !(v is IEnumerable)) return new List<string>();
            return ((IEnumerable)v).OfType<object>().Select(o => o.ToString()).ToList();
        }

        /// <summary>
        /// Bilan des plugins/mods face à une version de Minecraft : lesquels ont une version pour elle,
        /// lesquels la supportent déjà, lesquels n'ont encore rien.
        /// </summary>
        public static async Task<CompatReportVm> CompatAsync(ServerInstance s, string target, bool useCache = true)
        {
            string key = s.Name + "|" + target;
            Tuple<DateTime, CompatReportVm> hit;
            if (useCache && compatCache.TryGetValue(key, out hit) && DateTime.Now - hit.Item1 < TimeSpan.FromMinutes(10)) return hit.Item2;

            var ctx = GetContext(s);
            var report = new CompatReportVm { Target = target, Label = ctx.Label, Kind = ctx.ProjectType, Supported = ctx.Supported };
            if (!ctx.Supported || ctx.LoaderName == "Vanilla") { report.Supported = false; return report; }
            var target_ = For(ctx, target);
            string folder = Folder(s, ctx);
            if (!Directory.Exists(folder)) return report;

            var files = Directory.GetFiles(folder, "*.jar").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            report.DisabledCount = Directory.GetFiles(folder, "*.jar" + DisabledSuffix).Length;
            var registry = LoadRegistry(folder);
            var hashes = new Dictionary<string, string>();
            foreach (string f in files)
            {
                var item = new CompatItemVm { FileName = Path.GetFileName(f), Title = CleanName(Path.GetFileName(f)), Status = "manual" };
                report.Items.Add(item);
                AddonRecord rec;
                if (registry.TryGetValue(RegistryKey(item.FileName), out rec))
                {
                    item.Source = rec.Source;
                    item.Title = rec.Title ?? item.Title;
                    item.IconUrl = rec.IconUrl;
                    item.PageUrl = WebLink.Safe(rec.PageUrl);
                    item.CurrentVersion = rec.VersionName;
                    continue;
                }
                try { hashes[Sha1(f)] = item.FileName; } catch { }
            }

            try
            {
                var known = await LookupHashesAsync(hashes.Keys);
                var ids = known.Values.Select(v => Json.Str(v, "project_id")).Where(id => id != null).Distinct().ToList();
                if (ids.Count > 0)
                {
                    var missing = ids.Where(id => !projectById.ContainsKey(id)).ToList();
                    if (missing.Count > 0)
                    {
                        var projects = await GetJson(Api + "/projects?ids=" + Uri.EscapeDataString(Json.Serialize(missing, false))) as IEnumerable;
                        if (projects != null)
                            foreach (var p in projects.OfType<Dictionary<string, object>>()) projectById[Json.Str(p, "id")] = p;
                    }
                }

                // La version la plus récente de chaque fichier pour la version de Minecraft visée
                var updates = known.Count == 0 ? new Dictionary<string, object>() : await PostJson(Api + "/version_files/update", new Dictionary<string, object>
                {
                    { "hashes", known.Keys.ToList() }, { "algorithm", "sha1" },
                    { "loaders", ctx.Loaders }, { "game_versions", new List<string> { target } },
                }) as Dictionary<string, object> ?? new Dictionary<string, object>();

                foreach (var kv in known)
                {
                    var item = report.Items.First(i => i.FileName == hashes[kv.Key]);
                    var current = kv.Value;
                    item.Source = AddonSources.Modrinth;
                    item.ProjectId = Json.Str(current, "project_id");
                    item.CurrentVersion = Json.Str(current, "version_number");
                    Dictionary<string, object> project;
                    if (item.ProjectId != null && projectById.TryGetValue(item.ProjectId, out project))
                    {
                        item.Title = Json.Str(project, "title") ?? item.Title;
                        item.IconUrl = Json.Str(project, "icon_url");
                        string slug = Json.Str(project, "slug");
                        if (slug != null) item.PageUrl = "https://modrinth.com/project/" + slug;
                    }

                    object latestObj;
                    var latest = updates.TryGetValue(kv.Key, out latestObj) ? latestObj as Dictionary<string, object> : null;
                    if (latest == null)
                    {
                        item.Status = GameVersions(current).Contains(target) ? "ok" : "none";
                    }
                    else if (Json.Str(latest, "id") == Json.Str(current, "id"))
                    {
                        item.Status = "ok";
                    }
                    else
                    {
                        // Une version stable de préférence
                        if (Json.Str(latest, "version_type") != "release")
                        {
                            var stable = await LatestCompatible(target_, item.ProjectId);
                            if (stable != null) latest = stable;
                        }
                        if (Json.Str(latest, "id") == Json.Str(current, "id")) { item.Status = "ok"; continue; }
                        item.Status = "update";
                        item.NewVersion = Json.Str(latest, "version_number");
                        item.NewIsBeta = Json.Str(latest, "version_type") != "release";
                        item.NewVersionData = latest;
                    }
                }
            }
            catch (Exception ex)
            {
                report.Error = ctx.ProjectType == "plugin"
                    ? "Modrinth ne répond pas : impossible de vérifier les plugins (" + ex.Message + ")."
                    : "Modrinth ne répond pas : impossible de vérifier les mods (" + ex.Message + ").";
            }

            // Un mod sans version pour la nouvelle version de Minecraft empêche presque toujours le serveur de démarrer ;
            // un plugin, lui, marche souvent encore (l'API de Paper change peu).
            foreach (var i in report.Items.Where(i => i.Status == "none"))
                i.DefaultAction = ctx.ProjectType == "mod" ? "disable" : "keep";

            report.Items = report.Items.OrderBy(i => i.Status == "none" ? 0 : i.Status == "manual" ? 1 : i.Status == "update" ? 2 : 3)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToList();
            if (report.Error == null) compatCache[key] = Tuple.Create(DateTime.Now, report);
            return report;
        }

        /// <summary>Copie tous les plugins/mods de côté (pour le retour arrière). Retourne le dossier de la copie.</summary>
        public static string Snapshot(ServerInstance s, string intoDir)
        {
            var ctx = GetContext(s);
            if (!ctx.Supported) return null;
            string folder = Folder(s, ctx);
            if (!Directory.Exists(folder)) return null;
            string copy = Path.Combine(intoDir, ctx.FolderName);
            Directory.CreateDirectory(copy);
            foreach (string f in Directory.GetFiles(folder))
            {
                string n = Path.GetFileName(f);
                if (n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".jar" + DisabledSuffix, StringComparison.OrdinalIgnoreCase) || n == RegistryFile)
                    File.Copy(f, Path.Combine(copy, n), true);
            }
            return copy;
        }

        /// <summary>Remet les plugins/mods copiés par Snapshot (retire ceux installés depuis).</summary>
        public static void RestoreSnapshot(string snapshotDir, string folder)
        {
            if (string.IsNullOrEmpty(snapshotDir) || !Directory.Exists(snapshotDir) || string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            foreach (string f in Directory.GetFiles(folder))
            {
                string n = Path.GetFileName(f);
                if (n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".jar" + DisabledSuffix, StringComparison.OrdinalIgnoreCase) || n == RegistryFile)
                    File.Delete(f);
            }
            foreach (string f in Directory.GetFiles(snapshotDir))
                File.Copy(f, Path.Combine(folder, Path.GetFileName(f)), true);
        }

        public static string AddonFolder(ServerInstance s)
        {
            var ctx = GetContext(s);
            return ctx.Supported ? Folder(s, ctx) : null;
        }

        /// <summary>
        /// Après le changement de .jar : met à jour les plugins/mods qui ont une version pour la nouvelle version de Minecraft,
        /// et désactive ceux choisis. Retourne les plugins/mods désactivés en attente d'une version compatible.
        /// </summary>
        public static async Task<List<WaitingAddon>> ApplyPlanAsync(ServerInstance s, CompatReportVm report, AddonPlanVm plan, Action<string> log, Action<string> warn)
        {
            var waiting = new List<WaitingAddon>();
            if (report == null || !report.Supported) return waiting;
            plan = plan ?? new AddonPlanVm();
            var ctx = For(GetContext(s), report.Target);
            string folder = Folder(s, ctx);
            var installedIds = new HashSet<string>(report.Items.Where(i => i.ProjectId != null).Select(i => i.ProjectId));
            int updated = 0;
            foreach (var item in report.Items)
            {
                string action;
                if (!plan.Actions.TryGetValue(item.FileName, out action)) action = item.Status == "update" ? "update" : item.DefaultAction ?? "keep";
                try
                {
                    if (item.Status == "update" && plan.UpdateAddons && action != "keep" && item.NewVersionData != null)
                    {
                        string oldPath = Path.Combine(folder, item.FileName);
                        string newName = await DownloadFile(PrimaryFile(item.NewVersionData), folder);
                        if (!string.Equals(newName, item.FileName, StringComparison.OrdinalIgnoreCase) && File.Exists(oldPath)) File.Delete(oldPath);
                        updated++;
                        log("Mis à jour pour Minecraft " + report.Target + " : " + item.Title + " " + item.CurrentVersion + " → " + item.NewVersion);
                        // Nouvelles dépendances obligatoires
                        object deps;
                        if (item.NewVersionData.TryGetValue("dependencies", out deps) && deps is IEnumerable)
                        {
                            foreach (var d in ((IEnumerable)deps).OfType<Dictionary<string, object>>())
                            {
                                string dep = Json.Str(d, "project_id");
                                if (Json.Str(d, "dependency_type") != "required" || dep == null || installedIds.Contains(dep)) continue;
                                try { await InstallRecursive(ctx, folder, dep, installedIds, new List<string>(), log, 1); }
                                catch (Exception ex) { warn("Dépendance de " + item.Title + " non installée : " + ex.Message); }
                            }
                        }
                    }
                    else if ((item.Status == "none" || item.Status == "manual") && action == "disable")
                    {
                        SetEnabled(s, item.FileName, false);
                        log("Désactivé en attendant une version pour Minecraft " + report.Target + " : " + item.Title);
                        waiting.Add(new WaitingAddon { FileName = item.FileName + DisabledSuffix, ProjectId = item.ProjectId, Title = item.Title, GameVersion = report.Target });
                    }
                }
                catch (Exception ex)
                {
                    warn("Problème avec " + item.Title + " : " + ex.Message);
                }
            }
            compatCache.Clear();
            return waiting;
        }

        /// <summary>Regarde si les plugins/mods en attente ont maintenant une version compatible.</summary>
        public static async Task<List<WaitingAddon>> CheckWaitingAsync(ServerInstance s)
        {
            var list = s.Settings.WaitingAddons;
            var newlyAvailable = new List<WaitingAddon>();
            if (list == null || list.Count == 0) return newlyAvailable;
            var ctx = GetContext(s);
            if (!ctx.Supported) return newlyAvailable;
            string folder = Folder(s, ctx);
            bool changed = false;
            foreach (var w in list.ToList())
            {
                // Réactivé ou supprimé à la main entre-temps
                if (!File.Exists(Path.Combine(folder, w.FileName))) { list.Remove(w); changed = true; continue; }
                if (w.ProjectId == null || w.Available) continue;
                try
                {
                    var v = await LatestCompatible(ctx, w.ProjectId);
                    w.LastCheck = DateTime.Now;
                    changed = true;
                    if (v != null)
                    {
                        w.Available = true;
                        w.AvailableVersion = Json.Str(v, "version_number");
                        newlyAvailable.Add(w);
                    }
                }
                catch { }
            }
            if (changed) s.SaveSettings();
            return newlyAvailable;
        }

        /// <summary>Installe la version compatible d'un plugin/mod en attente et le réactive.</summary>
        public static async Task<string> ResumeWaitingAsync(ServerInstance s, string fileName, Action<string> log)
        {
            var list = s.Settings.WaitingAddons ?? new List<WaitingAddon>();
            var w = list.FirstOrDefault(x => string.Equals(x.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            if (w == null) throw new InvalidOperationException("Ce fichier n'est plus en attente.");
            if (s.IsActive) throw new InvalidOperationException("Arrête le serveur pour installer la nouvelle version.");
            var ctx = GetContext(s);
            string folder = Folder(s, ctx);
            var v = w.ProjectId == null ? null : await LatestCompatible(ctx, w.ProjectId);
            if (v == null) throw new InvalidOperationException("Toujours pas de version de " + w.Title + " pour Minecraft " + ctx.GameVersion + ".");
            string newName = await DownloadFile(PrimaryFile(v), folder);
            string old = Path.Combine(folder, w.FileName);
            if (File.Exists(old) && !string.Equals(Path.GetFileName(old), newName + DisabledSuffix, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
            list.Remove(w);
            s.SaveSettings();
            string msg = w.Title + " " + Json.Str(v, "version_number") + " est installé et réactivé.";
            log(msg);
            return msg;
        }

        /// <summary>Retire un plugin/mod de la liste d'attente (il reste désactivé).</summary>
        public static void ForgetWaiting(ServerInstance s, string fileName)
        {
            var list = s.Settings.WaitingAddons;
            if (list == null) return;
            list.RemoveAll(x => string.Equals(x.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            s.SaveSettings();
        }
    }
}
