using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Games.Minecraft;
using Launcher_Serveur.Core.Net;
using Launcher_Serveur.Core.Servers;
using Launcher_Serveur.Core.Storage;

namespace Launcher_Serveur.Core.Games.Workshop
{
    /// <summary>Comment un jeu gère ses mods (dans son profil).</summary>
    public class WorkshopSettings
    {
        /// <summary>zomboid, gmod, ark-se ou ark-curseforge.</summary>
        public string Kind { get; set; }
        /// <summary>Identifiant Steam du jeu pour le Workshop (ou identifiant de jeu CurseForge).</summary>
        public string AppId { get; set; }
    }

    /// <summary>Un mod de la liste d'un serveur (enregistré dans launcher_server.json).</summary>
    public class WorkshopItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public bool Enabled { get; set; } = true;
        public long Size { get; set; }
        /// <summary>Date de dernière mise à jour du mod (secondes Unix).</summary>
        public long Updated { get; set; }
        /// <summary>Version installée par le launcher (Garry's Mod).</summary>
        public long InstalledUpdated { get; set; }
        public string Preview { get; set; }
        /// <summary>Project Zomboid : un objet du Workshop peut contenir plusieurs mods (« Mods= »).</summary>
        public List<WorkshopSubMod> SubMods { get; set; } = new List<WorkshopSubMod>();
        /// <summary>Project Zomboid : cartes fournies (« Map= »).</summary>
        public List<string> Maps { get; set; } = new List<string>();
        /// <summary>Project Zomboid : mods devinés d'après la description (à confirmer avec le contenu téléchargé).</summary>
        public bool FromDescription { get; set; }
    }

    public class WorkshopSubMod
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Enabled { get; set; } = true;
    }

    // ───────────────────────── Pour l'interface (aussi à distance) ─────────────────────────

    public class WorkshopItemVm
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public bool Enabled { get; set; } = true;
        public long Size { get; set; }
        public string Updated { get; set; }
        public string Preview { get; set; }
        public string PageUrl { get; set; }
        public bool UpdateAvailable { get; set; }
        public bool Added { get; set; }
        public string Description { get; set; }
        public long Subscribers { get; set; }
        public List<WorkshopSubMod> SubMods { get; set; } = new List<WorkshopSubMod>();
        public List<string> Maps { get; set; } = new List<string>();
        /// <summary>Project Zomboid : identifiants pas encore connus ou devinés (lus au prochain démarrage).</summary>
        public string Note { get; set; }
    }

    public class WorkshopVm
    {
        public bool Supported { get; set; }
        public string Reason { get; set; }
        public string Kind { get; set; }
        /// <summary>« Steam Workshop » ou « CurseForge ».</summary>
        public string SourceLabel { get; set; }
        public string BrowseUrl { get; set; }
        public bool CanSearch { get; set; }
        /// <summary>Ce qu'il faut savoir pour ce jeu (comment les mods sont appliqués).</summary>
        public string HowItWorks { get; set; }
        public bool OrderMatters { get; set; }
        public bool ServerRunning { get; set; }
        public List<WorkshopItemVm> Items { get; set; } = new List<WorkshopItemVm>();
    }

    /// <summary>
    /// Mods des jeux Steam : Project Zomboid, Garry's Mod, ARK (Workshop) et ARK: Survival Ascended (CurseForge).
    /// La liste est gardée dans les réglages du serveur et appliquée à chaque démarrage.
    /// </summary>
    public static class WorkshopManager
    {
        /// <summary>Adresse de l'API Steam (modifiable pour les tests).</summary>
        public static string SteamApi = "https://api.steampowered.com";

        public static WorkshopVm Get(ServerInstance s)
        {
            var w = s.Profile.Workshop;
            var vm = new WorkshopVm { ServerRunning = s.IsActive };
            string reason = Unsupported(s);
            if (reason != null) { vm.Reason = reason; return vm; }
            vm.Supported = true;
            vm.Kind = w.Kind;
            bool curse = w.Kind == "ark-curseforge";
            vm.SourceLabel = curse ? "CurseForge" : "Steam Workshop";
            vm.BrowseUrl = curse ? "https://www.curseforge.com/ark-survival-ascended" : "https://steamcommunity.com/app/" + w.AppId + "/workshop/";
            vm.CanSearch = curse ? !string.IsNullOrWhiteSpace(s.App?.CurseForgeApiKey) : !string.IsNullOrWhiteSpace(s.App?.SteamWebApiKey);
            vm.OrderMatters = w.Kind == "ark-se" || w.Kind == "ark-curseforge" || w.Kind == "zomboid";
            switch (w.Kind)
            {
                case "zomboid":
                    vm.HowItWorks = "Au démarrage, le launcher écrit la liste dans le fichier .ini du serveur (WorkshopItems, Mods et Map). Le serveur télécharge les mods lui-même, et les joueurs les reçoivent en se connectant.";
                    break;
                case "gmod":
                    vm.HowItWorks = "Le launcher télécharge les addons avec SteamCMD et les met dans garrysmod/addons. Les joueurs les téléchargent automatiquement en se connectant.";
                    break;
                case "ark-se":
                    vm.HowItWorks = "Au démarrage, le launcher écrit ActiveMods dans GameUserSettings.ini et lance le serveur avec -automanagedmods : il télécharge et met à jour les mods lui-même. Le premier mod de la liste est prioritaire.";
                    break;
                case "ark-curseforge":
                    vm.HowItWorks = "Le serveur est lancé avec -mods=… : il télécharge et met à jour les mods CurseForge lui-même. Les joueurs les reçoivent en se connectant. Le premier mod de la liste est prioritaire.";
                    break;
            }
            foreach (var it in s.Settings.Workshop ?? new List<WorkshopItem>())
                vm.Items.Add(ToVm(s, it));
            return vm;
        }

        /// <summary>Raison pour laquelle ce serveur n'a pas de mods (null = il en a).</summary>
        public static string Unsupported(ServerInstance s)
        {
            var w = s.Profile.Workshop;
            if (w == null || string.IsNullOrEmpty(w.Kind)) return "Ce jeu n'a pas de mods gérés par le launcher.";
            if (w.Kind == "gmod" && !string.Equals(s.GetValue("Game"), "garrysmod", StringComparison.OrdinalIgnoreCase))
                return "Le Workshop n'est géré que pour Garry's Mod (paramètre « Jeu » = garrysmod).";
            return null;
        }

        private static WorkshopItemVm ToVm(ServerInstance s, WorkshopItem it)
        {
            var w = s.Profile.Workshop;
            return new WorkshopItemVm
            {
                Id = it.Id,
                Title = string.IsNullOrEmpty(it.Title) ? "Mod " + it.Id : it.Title,
                Enabled = it.Enabled,
                Size = it.Size,
                Updated = it.Updated > 0 ? DateTimeOffset.FromUnixTimeSeconds(it.Updated).LocalDateTime.ToString("dd/MM/yyyy") : null,
                Preview = it.Preview,
                PageUrl = w.Kind == "ark-curseforge" ? "https://www.curseforge.com/projects/" + it.Id : "https://steamcommunity.com/sharedfiles/filedetails/?id=" + it.Id,
                UpdateAvailable = w.Kind == "gmod" && it.InstalledUpdated > 0 && it.Updated > it.InstalledUpdated,
                Added = true,
                SubMods = it.SubMods.Select(x => new WorkshopSubMod { Id = x.Id, Name = x.Name, Enabled = x.Enabled }).ToList(),
                Maps = it.Maps.ToList(),
                Note = w.Kind != "zomboid" ? null
                     : it.SubMods.Count == 0 ? "Identifiants du mod inconnus : ils seront lus au premier démarrage, redémarre alors une fois le serveur."
                     : it.FromDescription ? "D'après la description du mod : vérifié au prochain démarrage." : null,
            };
        }

        // ───────────────────────── Ajout ─────────────────────────

        /// <summary>Numéros trouvés dans un texte : liens Steam / CurseForge, numéros seuls, séparés par des espaces, virgules, points-virgules…</summary>
        public static List<string> ParseIds(string text)
        {
            var ids = new List<string>();
            foreach (Match m in Regex.Matches(text ?? "", @"(?:[?&]id=)?(\d{3,12})"))
                if (!ids.Contains(m.Groups[1].Value)) ids.Add(m.Groups[1].Value);
            return ids;
        }

        /// <summary>Ajoute des mods (liens, numéros ou collections). Retourne un message pour l'utilisateur.</summary>
        public static async Task<string> AddAsync(ServerInstance s, string text, Action<string> log)
        {
            string reason = Unsupported(s);
            if (reason != null) throw new InvalidOperationException(reason);
            var w = s.Profile.Workshop;
            var list = s.Settings.Workshop ?? (s.Settings.Workshop = new List<WorkshopItem>());
            var ids = ParseIds(text);
            // Lien CurseForge avec le nom du mod (…/mods/super-structures)
            var slug = Regex.Match(text ?? "", @"curseforge\.com/ark-survival-ascended/mods/([a-z0-9\-]+)", RegexOptions.IgnoreCase);
            if (w.Kind == "ark-curseforge" && ids.Count == 0 && slug.Success)
            {
                string key = CurseKey(s);
                var found = await AddonSources.CurseForgeBySlugAsync(w.AppId, slug.Groups[1].Value, key);
                if (found == null) throw new InvalidOperationException("Mod introuvable sur CurseForge.");
                ids.Add(found);
            }
            if (ids.Count == 0)
                throw new InvalidOperationException(w.Kind == "ark-curseforge"
                    ? "Colle le numéro du mod (« Project ID » sur sa page CurseForge) ou son lien."
                    : "Colle un lien du Workshop (…filedetails/?id=123456) ou un numéro.");

            var items = new List<WorkshopItem>();
            if (w.Kind == "ark-curseforge") items = await CurseDetailsAsync(s, ids);
            else
            {
                // Les collections sont remplacées par leur contenu
                var expanded = await ExpandCollectionsAsync(ids, log);
                items = await SteamDetailsAsync(expanded);
                var wrong = items.Where(i => i.Title == null).ToList();
                if (wrong.Count > 0 && wrong.Count == items.Count)
                    throw new InvalidOperationException("Rien trouvé sur le Workshop pour : " + string.Join(", ", wrong.Select(x => x.Id)) + " (mod supprimé ou privé ?).");
                var otherGame = items.Where(i => i.Title != null && appOf.ContainsKey(i.Id) && appOf[i.Id] != w.AppId).ToList();
                if (otherGame.Count == items.Count && items.Count > 0)
                    throw new InvalidOperationException("Ce mod est fait pour un autre jeu que " + s.Profile.Name + ".");
                items = items.Where(i => i.Title != null && (!appOf.ContainsKey(i.Id) || appOf[i.Id] == w.AppId)).ToList();
            }

            var added = new List<WorkshopItem>();
            foreach (var it in items)
            {
                if (list.Any(x => x.Id == it.Id)) continue;
                list.Add(it);
                added.Add(it);
            }
            if (added.Count == 0) return "Déjà dans la liste.";

            // Project Zomboid : il faut les identifiants des mods (« Mods= »), écrits dans leur contenu
            if (w.Kind == "zomboid")
            {
                foreach (var it in added)
                {
                    string desc;
                    lock (appOf) descriptions.TryGetValue(it.Id, out desc);
                    if (!ConfirmZomboid(s, it)) GuessFromDescription(it, desc);
                }
                var toRead = added.Where(x => x.SubMods.Count == 0 || x.FromDescription).ToList();
                long total = toRead.Sum(x => x.Size);
                if (toRead.Count > 0 && total <= ReadContentLimit)
                {
                    log("Lecture du contenu de " + toRead.Count + " mod(s) avec SteamCMD…");
                    var folders = await DownloadAsync(s, toRead.Select(x => x.Id).ToList(), log);
                    foreach (var it in toRead)
                    {
                        string folder;
                        if (!folders.TryGetValue(it.Id, out folder)) continue;
                        var guessed = it.SubMods.ToList();
                        ReadZomboidContent(it, folder);
                        if (it.SubMods.Count > 0) it.FromDescription = false;
                        else it.SubMods = guessed;
                    }
                }
                else if (toRead.Count > 0)
                    log(toRead.Count + " mod(s) (" + (total / 1048576) + " Mo) : identifiants repris de leur description, puis vérifiés au démarrage du serveur.");
            }
            s.SaveSettings();
            await ApplyIfStoppedAsync(s, log);
            string names = string.Join(", ", added.Take(5).Select(x => string.IsNullOrEmpty(x.Title) ? "mod " + x.Id : x.Title)) + (added.Count > 5 ? " et " + (added.Count - 5) + " autre(s)" : "");
            return "Ajouté : " + names + "." + (s.IsActive ? " Redémarre le serveur pour l'appliquer." : "");
        }

        // Jeu d'origine et description des objets du Workshop (refuser un mod d'un autre jeu, deviner les « Mod ID »)
        private static readonly Dictionary<string, string> appOf = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> descriptions = new Dictionary<string, string>();

        /// <summary>Au-delà, on ne télécharge pas les mods à l'ajout juste pour lire leurs identifiants.</summary>
        public const long ReadContentLimit = 300L * 1024 * 1024;

        /// <summary>Project Zomboid : « Mod ID: xxx » et « Map Folder: yyy » écrits par l'auteur dans la description.</summary>
        public static bool GuessFromDescription(WorkshopItem it, string description)
        {
            if (string.IsNullOrEmpty(description)) return false;
            string text = Regex.Replace(description, @"\[/?[a-z0-9*=]+[^\]]*\]", " ", RegexOptions.IgnoreCase);
            var ids = new List<string>();
            foreach (Match m in Regex.Matches(text, @"Mod\s*ID\s*:\s*([^\r\n]+)", RegexOptions.IgnoreCase))
                foreach (string part in m.Groups[1].Value.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string id = part.Trim();
                    if (id.Length > 0 && id.Length <= 80 && !ids.Contains(id)) ids.Add(id);
                }
            if (ids.Count == 0) return false;
            var maps = new List<string>();
            foreach (Match m in Regex.Matches(text, @"Map\s*Folder\s*:\s*([^\r\n]+)", RegexOptions.IgnoreCase))
                foreach (string part in m.Groups[1].Value.Split(';'))
                    if (part.Trim().Length > 0 && !maps.Contains(part.Trim())) maps.Add(part.Trim());
            it.SubMods = ids.Select(x => new WorkshopSubMod { Id = x, Name = x, Enabled = true }).ToList();
            it.Maps = maps;
            it.FromDescription = true;
            return true;
        }

        /// <summary>Dossiers où le contenu d'un mod peut déjà se trouver (copie du serveur ou de SteamCMD).</summary>
        private static IEnumerable<string> ContentFolders(ServerInstance s, string id)
        {
            string app = s.Profile.Workshop.AppId;
            yield return Path.Combine(s.WorkDir, "steamapps", "workshop", "content", app, id);
            string cmd = s.App?.SteamCmdPath;
            if (!string.IsNullOrEmpty(cmd)) yield return Path.Combine(Path.GetDirectoryName(cmd), "steamapps", "workshop", "content", app, id);
            yield return Path.Combine(GameInstaller.DefaultSteamCmdFolder, "steamapps", "workshop", "content", app, id);
        }

        /// <summary>Project Zomboid : lit les vrais identifiants dans le contenu déjà téléchargé, s'il existe. true si quelque chose a changé.</summary>
        private static bool ConfirmZomboid(ServerInstance s, WorkshopItem it)
        {
            if (it.SubMods.Count > 0 && !it.FromDescription) return false;
            foreach (string folder in ContentFolders(s, it.Id))
            {
                if (!Directory.Exists(Path.Combine(folder, "mods"))) continue;
                var before = it.SubMods.ToDictionary(x => x.Id, x => x.Enabled);
                ReadZomboidContent(it, folder);
                if (it.SubMods.Count == 0) continue;
                foreach (var sub in it.SubMods) { bool en; if (before.TryGetValue(sub.Id, out en)) sub.Enabled = en; }
                it.FromDescription = false;
                return true;
            }
            return false;
        }

        private static string CurseKey(ServerInstance s)
        {
            string key = s.App?.CurseForgeApiKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Pour ce lien, il faut la clé API CurseForge (Paramètres → Mods et plugins). Sinon colle le numéro du mod (« Project ID »).");
            return key.Trim();
        }

        private static async Task<List<WorkshopItem>> CurseDetailsAsync(ServerInstance s, List<string> ids)
        {
            string key = s.App?.CurseForgeApiKey;
            var result = new List<WorkshopItem>();
            foreach (string id in ids)
            {
                var it = new WorkshopItem { Id = id };
                if (!string.IsNullOrWhiteSpace(key))
                {
                    var info = await AddonSources.CurseForgeInfoAsync(id, key.Trim());
                    it.Title = info.Title != id ? info.Title : null;
                    it.Preview = info.IconUrl;
                }
                result.Add(it);
            }
            return result;
        }

        // ───────────────────────── API Steam ─────────────────────────

        private static async Task<Dictionary<string, object>> PostSteam(string path, Dictionary<string, string> form)
        {
            using (var content = new FormUrlEncodedContent(form))
            using (var res = await Network.Client.PostAsync(SteamApi + path, content))
            {
                res.EnsureSuccessStatusCode();
                var d = Json.ParseObject(await res.Content.ReadAsStringAsync());
                return d != null && d.ContainsKey("response") ? d["response"] as Dictionary<string, object> : null;
            }
        }

        private static IEnumerable<Dictionary<string, object>> Items(object list)
        {
            return (list as IEnumerable)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>();
        }

        private static long Long(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            long r;
            return long.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : 0;
        }

        /// <summary>Remplace les collections par les objets qu'elles contiennent.</summary>
        private static async Task<List<string>> ExpandCollectionsAsync(List<string> ids, Action<string> log)
        {
            var form = new Dictionary<string, string> { { "collectioncount", ids.Count.ToString() } };
            for (int i = 0; i < ids.Count; i++) form["publishedfileids[" + i + "]"] = ids[i];
            var result = new List<string>();
            Dictionary<string, object> r = null;
            try { r = await PostSteam("/ISteamRemoteStorage/GetCollectionDetails/v1/", form); } catch { }
            var details = Items(r != null && r.ContainsKey("collectiondetails") ? r["collectiondetails"] : null).ToList();
            foreach (string id in ids)
            {
                var c = details.FirstOrDefault(x => Json.Str(x, "publishedfileid") == id);
                var children = Items(c != null && c.ContainsKey("children") ? c["children"] : null).ToList();
                if (Long(c, "result") == 1 && children.Count > 0)
                {
                    log("Collection " + id + " : " + children.Count + " objet(s).");
                    foreach (var ch in children.OrderBy(x => Long(x, "sortorder")))
                    {
                        string cid = Json.Str(ch, "publishedfileid");
                        if (cid != null && !result.Contains(cid)) result.Add(cid);
                    }
                }
                else if (!result.Contains(id)) result.Add(id);
            }
            return result;
        }

        private static async Task<List<WorkshopItem>> SteamDetailsAsync(List<string> ids)
        {
            var result = new List<WorkshopItem>();
            for (int start = 0; start < ids.Count; start += 100)
            {
                var chunk = ids.Skip(start).Take(100).ToList();
                var form = new Dictionary<string, string> { { "itemcount", chunk.Count.ToString() } };
                for (int i = 0; i < chunk.Count; i++) form["publishedfileids[" + i + "]"] = chunk[i];
                var r = await PostSteam("/ISteamRemoteStorage/GetPublishedFileDetails/v1/", form);
                var details = Items(r != null && r.ContainsKey("publishedfiledetails") ? r["publishedfiledetails"] : null).ToList();
                foreach (string id in chunk)
                {
                    var d = details.FirstOrDefault(x => Json.Str(x, "publishedfileid") == id);
                    var it = new WorkshopItem { Id = id };
                    if (d != null && Long(d, "result") == 1)
                    {
                        it.Title = Json.Str(d, "title");
                        it.Size = Long(d, "file_size");
                        it.Updated = Long(d, "time_updated");
                        it.Preview = Json.Str(d, "preview_url");
                        lock (appOf) { appOf[id] = Json.Str(d, "consumer_app_id"); descriptions[id] = Json.Str(d, "description") ?? ""; }
                    }
                    result.Add(it);
                }
            }
            return result;
        }

        /// <summary>Recherche dans le Workshop (clé Steam) ou sur CurseForge (clé CurseForge).</summary>
        public static async Task<List<WorkshopItemVm>> SearchAsync(ServerInstance s, string query, int page)
        {
            string reason = Unsupported(s);
            if (reason != null) throw new InvalidOperationException(reason);
            var w = s.Profile.Workshop;
            var mine = new HashSet<string>((s.Settings.Workshop ?? new List<WorkshopItem>()).Select(x => x.Id));
            var result = new List<WorkshopItemVm>();
            if (w.Kind == "ark-curseforge")
            {
                var found = await AddonSources.CurseForgeGameSearchAsync(w.AppId, query, Math.Max(0, page - 1) * 20, CurseKey(s));
                foreach (var r in found.Results)
                    result.Add(new WorkshopItemVm
                    {
                        Id = r.ProjectId, Title = r.Title, Description = r.Description, Preview = r.IconUrl, PageUrl = Platform.WebLink.Safe(r.PageUrl),
                        Subscribers = r.Downloads, Added = mine.Contains(r.ProjectId),
                    });
                return result;
            }
            string key = s.App?.SteamWebApiKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("La recherche demande une clé Steam (gratuite) : Paramètres → Mods et plugins. Sinon, colle le lien d'un mod.");
            bool text = !string.IsNullOrWhiteSpace(query);
            string url = SteamApi + "/IPublishedFileService/QueryFiles/v1/?key=" + Uri.EscapeDataString(key.Trim()) +
                         "&appid=" + w.AppId + "&numperpage=20&page=" + Math.Max(1, page) +
                         "&return_previews=true&return_short_description=true&return_metadata=true" +
                         (text ? "&query_type=12&search_text=" + Uri.EscapeDataString(query.Trim()) : "&query_type=3&days=30");
            using (var res = await Network.Client.GetAsync(url))
            {
                if (res.StatusCode == System.Net.HttpStatusCode.Forbidden || res.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    throw new InvalidOperationException("Clé Steam refusée : vérifie-la dans les Paramètres.");
                res.EnsureSuccessStatusCode();
                var d = Json.ParseObject(await res.Content.ReadAsStringAsync());
                var r = d != null && d.ContainsKey("response") ? d["response"] as Dictionary<string, object> : null;
                foreach (var f in Items(r != null && r.ContainsKey("publishedfiledetails") ? r["publishedfiledetails"] : null))
                {
                    string id = Json.Str(f, "publishedfileid");
                    if (id == null) continue;
                    result.Add(new WorkshopItemVm
                    {
                        Id = id,
                        Title = Json.Str(f, "title"),
                        Description = Json.Str(f, "short_description"),
                        Preview = Json.Str(f, "preview_url"),
                        Size = Long(f, "file_size"),
                        Subscribers = Long(f, "lifetime_subscriptions") > 0 ? Long(f, "lifetime_subscriptions") : Long(f, "subscriptions"),
                        PageUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=" + id,
                        Added = mine.Contains(id),
                    });
                }
            }
            return result;
        }

        // ───────────────────────── Changements de la liste ─────────────────────────

        /// <summary>Enregistre l'ordre, les cases cochées et les suppressions faites dans l'interface.</summary>
        public static async Task<string> SetAsync(ServerInstance s, List<WorkshopItemVm> wanted, Action<string> log)
        {
            var old = (s.Settings.Workshop ?? new List<WorkshopItem>()).ToDictionary(x => x.Id);
            var list = new List<WorkshopItem>();
            foreach (var vm in wanted ?? new List<WorkshopItemVm>())
            {
                WorkshopItem it;
                if (vm == null || vm.Id == null || !old.TryGetValue(vm.Id, out it) || list.Contains(it)) continue;
                it.Enabled = vm.Enabled;
                foreach (var sub in it.SubMods)
                {
                    var v = vm.SubMods?.FirstOrDefault(x => x.Id == sub.Id);
                    if (v != null) sub.Enabled = v.Enabled;
                }
                list.Add(it);
            }
            s.Settings.Workshop = list;
            s.SaveSettings();
            await ApplyIfStoppedAsync(s, log);
            return s.IsActive ? "Enregistré. Redémarre le serveur pour appliquer." : "Enregistré.";
        }

        /// <summary>Recharge les infos des mods (titres, dates) et met à jour ceux qui sont gérés par le launcher.</summary>
        public static async Task<string> RefreshAsync(ServerInstance s, Action<string> log)
        {
            var list = s.Settings.Workshop ?? new List<WorkshopItem>();
            if (list.Count == 0) return "Aucun mod.";
            var w = s.Profile.Workshop;
            if (w.Kind == "ark-curseforge")
            {
                if (string.IsNullOrWhiteSpace(s.App?.CurseForgeApiKey)) return "Les mods se mettent à jour tout seuls au démarrage du serveur.";
                foreach (var it in list)
                {
                    var fresh = (await CurseDetailsAsync(s, new List<string> { it.Id })).First();
                    if (fresh.Title != null) it.Title = fresh.Title;
                    if (fresh.Preview != null) it.Preview = fresh.Preview;
                }
                s.SaveSettings();
                return "Infos mises à jour. Les mods se mettent à jour tout seuls au démarrage du serveur.";
            }
            var details = await SteamDetailsAsync(list.Select(x => x.Id).ToList());
            foreach (var it in list)
            {
                var d = details.FirstOrDefault(x => x.Id == it.Id);
                if (d == null || d.Title == null) continue;
                it.Title = d.Title; it.Size = d.Size; it.Updated = d.Updated; it.Preview = d.Preview;
            }
            s.SaveSettings();
            if (w.Kind == "gmod")
            {
                int outdated = list.Count(x => x.Enabled && x.Updated > x.InstalledUpdated);
                if (outdated == 0) return "Tout est à jour.";
                if (s.IsActive) return outdated + " mise(s) à jour disponible(s) : elles seront installées au prochain démarrage.";
                await ApplyAsync(s, log);
                return outdated + " addon(s) mis à jour.";
            }
            return "Infos mises à jour. Le serveur met ses mods à jour tout seul au démarrage.";
        }

        // ───────────────────────── Application au serveur ─────────────────────────

        private static async Task ApplyIfStoppedAsync(ServerInstance s, Action<string> log)
        {
            if (s.IsActive) return;
            try { await ApplyAsync(s, log); }
            catch (Exception ex) { log("Mods : " + ex.Message); }
        }

        /// <summary>Écrit la liste des mods dans la configuration du jeu (appelé avant chaque démarrage).</summary>
        public static async Task ApplyAsync(ServerInstance s, Action<string> log)
        {
            if (Unsupported(s) != null) return;
            var list = s.Settings.Workshop ?? new List<WorkshopItem>();
            var w = s.Profile.Workshop;
            // Rien à faire si la liste n'a jamais été utilisée : on ne touche pas aux réglages faits à la main
            if (list.Count == 0 && !s.Settings.WorkshopUsed) return;
            s.Settings.WorkshopUsed = true;
            var on = list.Where(x => x.Enabled).ToList();
            switch (w.Kind)
            {
                case "zomboid": ApplyZomboid(s, on, list, log); break;
                case "ark-se": ApplyArk(s, on, log); break;
                case "gmod": await ApplyGmodAsync(s, on, log); break;
                case "ark-curseforge": break;   // seulement l'argument -mods (voir ExtraArguments)
            }
        }

        /// <summary>Arguments de lancement à ajouter (ARK).</summary>
        public static string ExtraArguments(ServerInstance s)
        {
            var w = s.Profile.Workshop;
            if (w == null || Unsupported(s) != null) return null;
            var on = (s.Settings.Workshop ?? new List<WorkshopItem>()).Where(x => x.Enabled).ToList();
            if (w.Kind == "ark-curseforge" && on.Count > 0) return "-mods=" + string.Join(",", on.Select(x => x.Id));
            if (w.Kind == "ark-se" && on.Count > 0) return "-automanagedmods";
            return null;
        }

        private static void ApplyZomboid(ServerInstance s, List<WorkshopItem> on, List<WorkshopItem> all, Action<string> log)
        {
            // Identifiants confirmés avec la copie des mods téléchargée par le serveur
            bool changed = false;
            foreach (var it in all) changed |= ConfirmZomboid(s, it);
            if (changed) s.SaveSettings();
            int unknown = on.Count(x => x.SubMods.Count == 0);
            if (unknown > 0) log("Mods : " + unknown + " mod(s) dont les identifiants seront connus après ce démarrage (le serveur les télécharge) : redémarre une fois le serveur pour les activer.");
            string ini = In(s, s.Expand(@"%USERPROFILE%\Zomboid\Server\{ServerName}.ini"));
            var subs = on.SelectMany(x => x.SubMods.Where(m => m.Enabled).Select(m => m.Id)).Distinct().ToList();
            // Cartes : celles des mods actifs d'abord, puis les cartes non liées aux mods (« Muldraugh, KY »…)
            var modMaps = new HashSet<string>(all.SelectMany(x => x.Maps), StringComparer.OrdinalIgnoreCase);
            string currentMap = ReadIni(ini, null, "Map");
            var baseMaps = (string.IsNullOrWhiteSpace(currentMap) ? "Muldraugh, KY" : currentMap).Split(';')
                .Select(x => x.Trim()).Where(x => x.Length > 0 && !modMaps.Contains(x)).ToList();
            if (baseMaps.Count == 0) baseMaps.Add("Muldraugh, KY");
            var maps = on.SelectMany(x => x.Maps).Distinct(StringComparer.OrdinalIgnoreCase).Concat(baseMaps).ToList();

            WriteIni(ini, null, "WorkshopItems", string.Join(";", on.Select(x => x.Id)));
            WriteIni(ini, null, "Mods", string.Join(";", subs));
            WriteIni(ini, null, "Map", string.Join(";", maps));
            log("Mods : " + on.Count + " objet(s) du Workshop, " + subs.Count + " mod(s) écrits dans " + Path.GetFileName(ini) + ".");
        }

        private static void ApplyArk(ServerInstance s, List<WorkshopItem> on, Action<string> log)
        {
            string ini = In(s, @"ShooterGame\Saved\Config\WindowsServer\GameUserSettings.ini");
            WriteIni(ini, "ServerSettings", "ActiveMods", string.Join(",", on.Select(x => x.Id)));
            log("Mods : " + on.Count + " mod(s) écrits dans GameUserSettings.ini (ActiveMods).");
            if (on.Count == 0) return;
            // -automanagedmods utilise un SteamCMD placé dans le dossier du serveur
            try
            {
                string target = In(s, @"Engine\Binaries\ThirdParty\SteamCMD\Win64");
                string exe = Path.Combine(target, "steamcmd.exe");
                string source = s.App?.SteamCmdPath;
                if (!File.Exists(exe) && !string.IsNullOrEmpty(source) && File.Exists(source) && source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(target);
                    File.Copy(source, exe);
                    log("SteamCMD copié pour le téléchargement automatique des mods ARK.");
                }
            }
            catch (Exception ex) { log("Mods : SteamCMD n'a pas pu être copié (" + ex.Message + ")."); }
        }

        private static async Task ApplyGmodAsync(ServerInstance s, List<WorkshopItem> on, Action<string> log)
        {
            string game = In(s, s.GetValue("Game") ?? "garrysmod");
            string addons = Path.Combine(game, "addons");
            Directory.CreateDirectory(addons);
            // Télécharge ce qui manque ou a été mis à jour
            var needed = on.Where(x => !File.Exists(Path.Combine(addons, "launcher_" + x.Id + ".gma")) || x.Updated > x.InstalledUpdated).ToList();
            if (needed.Count > 0)
            {
                log("Téléchargement de " + needed.Count + " addon(s) avec SteamCMD…");
                var folders = await DownloadAsync(s, needed.Select(x => x.Id).ToList(), log);
                foreach (var it in needed)
                {
                    string folder;
                    if (!folders.TryGetValue(it.Id, out folder)) { log("Addon " + it.Title + " : téléchargement raté."); continue; }
                    string gma = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.gma").FirstOrDefault() : null;
                    if (gma == null)
                    {
                        log("Addon " + it.Title + " : ancien format non pris en charge (pas de fichier .gma).");
                        continue;
                    }
                    File.Copy(gma, Path.Combine(addons, "launcher_" + it.Id + ".gma"), true);
                    it.InstalledUpdated = it.Updated > 0 ? it.Updated : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                s.SaveSettings();
            }
            // Retire les addons enlevés ou désactivés
            var keep = new HashSet<string>(on.Select(x => "launcher_" + x.Id + ".gma"), StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.GetFiles(addons, "launcher_*.gma"))
                if (!keep.Contains(Path.GetFileName(f))) { try { File.Delete(f); } catch { } }
            // Les joueurs téléchargent les addons du Workshop en se connectant
            string lua = Path.Combine(game, "lua", "autorun", "server");
            Directory.CreateDirectory(lua);
            var sb = new StringBuilder("-- Créé par le launcher : les joueurs téléchargent ces addons du Workshop en se connectant.\n");
            foreach (var it in on) sb.Append("resource.AddWorkshop(\"" + it.Id + "\") -- " + (it.Title ?? "").Replace("\n", " ") + "\n");
            File.WriteAllText(Path.Combine(lua, "launcher_workshop.lua"), sb.ToString());
            log("Mods : " + on.Count + " addon(s) prêts dans garrysmod/addons.");
        }

        /// <summary>Chemin avec le séparateur du système (les profils sont écrits avec « \ »).</summary>
        private static string Local(string path) { return path.Replace('\\', Path.DirectorySeparatorChar); }

        /// <summary>Chemin d'un fichier du serveur (variables comme %USERPROFILE% remplacées).</summary>
        private static string In(ServerInstance s, string path)
        {
            path = Environment.ExpandEnvironmentVariables(Local(path ?? ""));
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(s.WorkDir, path));
        }

        // ───────────────────────── SteamCMD ─────────────────────────

        /// <summary>Télécharge des objets du Workshop. Retourne id → dossier du contenu.</summary>
        public static async Task<Dictionary<string, string>> DownloadAsync(ServerInstance s, List<string> ids, Action<string> log)
        {
            var result = new Dictionary<string, string>();
            if (ids.Count == 0) return result;
            string steamCmd = await GameInstaller.EnsureSteamCmdAsync(s.App, log);
            string appId = s.Profile.Workshop.AppId;
            for (int start = 0; start < ids.Count; start += 20)
            {
                var chunk = ids.Skip(start).Take(20).ToList();
                var psi = new ProcessStartInfo
                {
                    FileName = steamCmd,
                    Arguments = "+login anonymous " + string.Join(" ", chunk.Select(id => "+workshop_download_item " + appId + " " + id + " validate")) + " +quit",
                    WorkingDirectory = Path.GetDirectoryName(steamCmd),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                var ok = new Regex(@"Success\. Downloaded item (\d+) to ""([^""]+)""");
                var ko = new Regex(@"ERROR! Download item (\d+) failed \(([^)]*)\)");
                var output = new StringBuilder();
                using (var p = new Process { StartInfo = psi })
                {
                    DataReceivedEventHandler onLine = (o, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                    p.OutputDataReceived += onLine;
                    p.ErrorDataReceived += onLine;
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    await Task.Run(() => { if (!p.WaitForExit(30 * 60 * 1000)) { try { p.Kill(); } catch { } } });
                    p.WaitForExit();
                }
                string text = output.ToString();
                foreach (Match m in ok.Matches(text)) result[m.Groups[1].Value] = m.Groups[2].Value;
                foreach (Match m in ko.Matches(text))
                    log("Mod " + m.Groups[1].Value + " : téléchargement refusé par Steam (" + m.Groups[2].Value + ")" +
                        (m.Groups[2].Value.IndexOf("Failure", StringComparison.OrdinalIgnoreCase) >= 0 ? " — ce jeu exige peut-être un compte qui le possède." : "."));
                if (!ok.IsMatch(text) && !ko.IsMatch(text) && text.IndexOf("Connecting anonymously", StringComparison.OrdinalIgnoreCase) < 0)
                    log("SteamCMD : " + text.Trim().Split('\n').LastOrDefault());
            }
            return result;
        }

        /// <summary>Project Zomboid : lit les mods (mod.info) et les cartes d'un objet du Workshop.</summary>
        public static void ReadZomboidContent(WorkshopItem it, string folder)
        {
            var mods = Path.Combine(folder, "mods");
            if (!Directory.Exists(mods)) return;
            var found = new List<WorkshopSubMod>();
            var maps = new List<string>();
            foreach (string info in Directory.GetFiles(mods, "mod.info", SearchOption.AllDirectories))
            {
                string id = null, name = null;
                foreach (string line in File.ReadAllLines(info))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    if (k.Equals("id", StringComparison.OrdinalIgnoreCase)) id = v;
                    else if (k.Equals("name", StringComparison.OrdinalIgnoreCase)) name = v;
                }
                if (string.IsNullOrEmpty(id) || found.Any(x => x.Id == id)) continue;
                found.Add(new WorkshopSubMod { Id = id, Name = name ?? id, Enabled = true });
                string mapsDir = Path.Combine(Path.GetDirectoryName(info), "media", "maps");
                if (Directory.Exists(mapsDir))
                    foreach (string m in Directory.GetDirectories(mapsDir).Select(Path.GetFileName))
                        if (!maps.Contains(m)) maps.Add(m);
            }
            it.SubMods = found;
            it.Maps = maps;
        }

        // ───────────────────────── Fichiers .ini ─────────────────────────

        public static string ReadIni(string path, string section, string key)
        {
            if (!File.Exists(path)) return null;
            string current = null;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal)) { current = line.Substring(1, line.Length - 2); continue; }
                if (section != null && !string.Equals(current, section, StringComparison.OrdinalIgnoreCase)) continue;
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return line.Substring(eq + 1);
            }
            return null;
        }

        /// <summary>Change une valeur d'un fichier .ini en gardant tout le reste (crée la ligne, la section ou le fichier si besoin).</summary>
        public static void WriteIni(string path, string section, string key, string value)
        {
            var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
            string current = null;
            int sectionEnd = -1, found = -1;
            bool sectionSeen = section == null;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                {
                    if (sectionSeen && sectionEnd < 0 && section != null && string.Equals(current, section, StringComparison.OrdinalIgnoreCase)) sectionEnd = i;
                    current = line.Substring(1, line.Length - 2);
                    if (section != null && string.Equals(current, section, StringComparison.OrdinalIgnoreCase)) sectionSeen = true;
                    continue;
                }
                bool inSection = section == null ? current == null || true : string.Equals(current, section, StringComparison.OrdinalIgnoreCase);
                if (!inSection) continue;
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { found = i; break; }
            }
            string newLine = key + "=" + value;
            if (found >= 0) lines[found] = newLine;
            else if (section == null) lines.Add(newLine);
            else if (!sectionSeen) { if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length > 0) lines.Add(""); lines.Add("[" + section + "]"); lines.Add(newLine); }
            else
            {
                int insert = sectionEnd >= 0 ? sectionEnd : lines.Count;
                while (insert > 0 && lines[insert - 1].Trim().Length == 0) insert--;
                lines.Insert(insert, newLine);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllLines(path, lines);
        }
    }
}
