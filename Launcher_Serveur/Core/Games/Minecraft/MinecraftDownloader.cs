using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Games.Minecraft
{
    /// <summary>Dernière version d'un serveur pour une version de Minecraft : build, lien et nom du fichier.</summary>
    public class ServerBuild
    {
        public string Type { get; set; }
        public string Version { get; set; }
        /// <summary>Numéro de build (Paper, Purpur) ou version du loader (Fabric). Vide pour Vanilla.</summary>
        public string Build { get; set; }
        /// <summary>Version de test (bêta, alpha, snapshot, pre-release…).</summary>
        public bool Unstable { get; set; }
        public string Url { get; set; }
        public string FileName { get; set; }
    }

    /// <summary>Télécharge les .jar de serveurs Minecraft : Paper (fill.papermc.io), Purpur, Vanilla (Mojang) et Fabric (meta.fabricmc.net).</summary>
    public static class MinecraftDownloader
    {
        public static readonly string[] Types = { "Paper", "Purpur", "Vanilla", "Fabric" };

        private const string MojangManifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
        private const string PaperApi = "https://fill.papermc.io/v3/projects/paper";
        private const string FabricMeta = "https://meta.fabricmc.net/v2/versions";
        private const string PurpurApi = "https://api.purpurmc.org/v2/purpur";

        private static async Task<object> GetJsonAsync(string url)
        {
            string text = await Network.Client.GetStringAsync(url);
            return Json.Parse(text);
        }

        private static IEnumerable<Dictionary<string, object>> Objects(object o)
        {
            var list = o as IEnumerable;
            if (list == null) yield break;
            foreach (var item in list)
            {
                var d = item as Dictionary<string, object>;
                if (d != null) yield return d;
            }
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : null;
        }

        /// <summary>Version de Minecraft de test d'après son nom (snapshot 25w45a, 1.21.9-pre1, 26.4-rc-1…).</summary>
        public static bool IsTestVersion(string version)
        {
            string v = (version ?? "").ToLowerInvariant();
            return v.Contains("-") || v.Contains("pre") || v.Contains("rc") || System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d\dw\d\d");
        }

        /// <summary>
        /// Versions de Minecraft disponibles, la plus récente en premier.
        /// unstable : ajoute les versions de test (snapshots, pre-releases, release candidates).
        /// </summary>
        public static async Task<List<string>> GetVersionsAsync(string type, bool unstable = false)
        {
            switch (type)
            {
                case "Paper":
                {
                    var project = (Dictionary<string, object>)await GetJsonAsync(PaperApi);
                    var groups = project["versions"] as Dictionary<string, object>;
                    var result = new List<string>();
                    if (groups != null)
                        foreach (var g in groups.Values)
                            foreach (var v in (IEnumerable)g) result.Add(Convert.ToString(v));
                    // Versions finales seulement, sauf si les versions de test sont demandées
                    var list = result.Where(v => unstable || !IsTestVersion(v)).ToList();
                    if (!unstable)
                    {
                        // Une toute nouvelle version de Minecraft n'a souvent que des builds de test chez Paper :
                        // on retire du haut de la liste celles qui n'ont encore aucune build stable
                        for (int i = 0; i < 6 && list.Count > 0; i++)
                        {
                            bool stable;
                            try
                            {
                                var builds = await GetJsonAsync(PaperApi + "/versions/" + Uri.EscapeDataString(list[0]) + "/builds");
                                stable = Objects(builds).Any(x => Str(x, "channel") == "STABLE");
                            }
                            catch { break; }
                            if (stable) break;
                            list.RemoveAt(0);
                        }
                    }
                    return list;
                }
                case "Purpur":
                {
                    var project = (Dictionary<string, object>)await GetJsonAsync(PurpurApi);
                    var list = ((IEnumerable)project["versions"]).Cast<object>().Select(v => Convert.ToString(v)).ToList();
                    list.Reverse();   // l'API donne la plus ancienne en premier
                    return list.Where(v => unstable || !IsTestVersion(v)).ToList();
                }
                case "Fabric":
                {
                    var games = await GetJsonAsync(FabricMeta + "/game");
                    return Objects(games).Where(d => unstable || Convert.ToBoolean(d["stable"])).Select(d => Str(d, "version")).ToList();
                }
                default:
                {
                    var manifest = (Dictionary<string, object>)await GetJsonAsync(MojangManifest);
                    return Objects(manifest["versions"]).Where(d => Str(d, "type") == "release" || (unstable && Str(d, "type") == "snapshot")).Select(d => Str(d, "id")).ToList();
                }
            }
        }

        /// <summary>Télécharge le .jar et retourne son nom de fichier.</summary>
        public static async Task<string> DownloadServerAsync(string type, string version, string folder, Action<string> log, bool unstable = false)
        {
            var build = await LatestBuildAsync(type, version, unstable);
            if (type == "Paper") log("Paper " + version + " build " + build.Build + (build.Unstable ? " (version de test)" : ""));
            else if (type == "Purpur") log("Purpur " + version + " build " + build.Build);
            else if (type == "Fabric") log("Fabric loader " + build.Build + (build.Unstable ? " (version de test)" : ""));
            return await DownloadAsync(build, folder, log);
        }

        /// <summary>
        /// Dernière version du serveur pour cette version de Minecraft (sans rien télécharger).
        /// unstable : accepte aussi les builds de test (Paper ALPHA/BETA, loader Fabric bêta).
        /// </summary>
        public static async Task<ServerBuild> LatestBuildAsync(string type, string version, bool unstable = false)
        {
            string url, fileName, buildId = "";
            bool test = IsTestVersion(version);
            switch (type)
            {
                case "Paper":
                {
                    var builds = await GetJsonAsync(PaperApi + "/versions/" + Uri.EscapeDataString(version) + "/builds");
                    var stable = Objects(builds).FirstOrDefault(b => Str(b, "channel") == "STABLE");
                    if (unstable) stable = Objects(builds).FirstOrDefault() ?? stable;
                    if (stable == null) throw new Exception("Paper n'a pas de version stable pour Minecraft " + version + " (seulement des versions de test). Coche « versions bêta et de test » pour l'installer quand même.");
                    if (Str(stable, "channel") != "STABLE") test = true;
                    var downloads = stable["downloads"] as Dictionary<string, object>;
                    var server = downloads != null && downloads.ContainsKey("server:default") ? downloads["server:default"] as Dictionary<string, object> : null;
                    url = Str(server, "url");
                    buildId = Str(stable, "id") ?? "";
                    fileName = Str(server, "name") ?? ("paper-" + version + "-" + buildId + ".jar");
                    break;
                }
                case "Purpur":
                {
                    var info = (Dictionary<string, object>)await GetJsonAsync(PurpurApi + "/" + Uri.EscapeDataString(version));
                    var builds = info["builds"] as Dictionary<string, object>;
                    buildId = Str(builds, "latest");
                    if (string.IsNullOrEmpty(buildId)) throw new Exception("Aucune version de Purpur pour Minecraft " + version + ".");
                    url = PurpurApi + "/" + Uri.EscapeDataString(version) + "/" + buildId + "/download";
                    fileName = "purpur-" + version + "-" + buildId + ".jar";
                    break;
                }
                case "Fabric":
                {
                    var loaders = await GetJsonAsync(FabricMeta + "/loader/" + Uri.EscapeDataString(version));
                    var all = Objects(loaders).Select(l => l["loader"] as Dictionary<string, object>).Where(l => l != null).ToList();
                    var loader = unstable ? all.FirstOrDefault() : all.FirstOrDefault(l => Convert.ToBoolean(l["stable"])) ?? all.FirstOrDefault();
                    if (loader != null && !Convert.ToBoolean(loader["stable"])) test = true;
                    var installers = await GetJsonAsync(FabricMeta + "/installer");
                    var installer = Objects(installers).FirstOrDefault(i => Convert.ToBoolean(i["stable"])) ?? Objects(installers).FirstOrDefault();
                    if (loader == null || installer == null) throw new Exception("Fabric n'est pas disponible pour Minecraft " + version + ".");
                    string lv = Str(loader, "version"), iv = Str(installer, "version");
                    url = FabricMeta + "/loader/" + version + "/" + lv + "/" + iv + "/server/jar";
                    fileName = "fabric-server-mc." + version + "-loader." + lv + "-launcher." + iv + ".jar";
                    buildId = lv;
                    break;
                }
                default:
                {
                    var manifest = (Dictionary<string, object>)await GetJsonAsync(MojangManifest);
                    var entry = Objects(manifest["versions"]).FirstOrDefault(d => Str(d, "id") == version);
                    if (entry == null) throw new Exception("Version " + version + " introuvable chez Mojang.");
                    var details = (Dictionary<string, object>)await GetJsonAsync(Str(entry, "url"));
                    var downloads = details["downloads"] as Dictionary<string, object>;
                    if (downloads == null || !downloads.ContainsKey("server")) throw new Exception("Pas de serveur officiel pour " + version + ".");
                    url = Str(downloads["server"] as Dictionary<string, object>, "url");
                    fileName = "server.jar";
                    break;
                }
            }

            if (string.IsNullOrEmpty(url)) throw new Exception("Lien de téléchargement introuvable.");
            return new ServerBuild { Type = type, Version = version, Build = buildId, Url = url, FileName = fileName, Unstable = test };
        }

        /// <summary>Télécharge une version trouvée par LatestBuildAsync dans le dossier, et retourne le nom du fichier.</summary>
        public static async Task<string> DownloadAsync(ServerBuild build, string folder, Action<string> log)
        {
            string url = build.Url, fileName = build.FileName;
            log("Téléchargement de " + fileName + "…");
            string path = Path.Combine(folder, fileName);
            using (var response = await Network.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                using (var input = await response.Content.ReadAsStreamAsync())
                using (var output = File.Create(path))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int read, lastStep = -1;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await output.WriteAsync(buffer, 0, read);
                        done += read;
                        if (total > 0 && (int)(done * 10 / total) != lastStep)
                        {
                            lastStep = (int)(done * 10 / total);
                            log("Téléchargement : " + (done * 100 / total) + " %");
                        }
                    }
                }
            }
            return fileName;
        }
    }
}
