using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Net;
using Launcher_Serveur.Core.Storage;
using Launcher_Serveur.Sdk;

namespace Launcher_Serveur.Core.Extensions
{
    /// <summary>Une extension du catalogue (catalogue.json).</summary>
    public class CatalogEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Author { get; set; }
        public string Version { get; set; }
        public int Api { get; set; } = 1;
        /// <summary>« code » ou « theme ».</summary>
        public string Type { get; set; } = "code";
        public string Icon { get; set; }
        /// <summary>Dépôt GitHub (page de l'extension).</summary>
        public string Repo { get; set; }
        /// <summary>Lien direct vers le .lsx de cette version.</summary>
        public string Download { get; set; }
        /// <summary>Empreinte SHA-256 du .lsx : le fichier téléchargé doit avoir exactement celle-ci.</summary>
        public string Sha256 { get; set; }
        /// <summary>Faite par l'équipe du launcher.</summary>
        public bool Official { get; set; }
        public List<string> Games { get; set; } = new List<string>();

        public bool IsTheme { get { return string.Equals(Type, "theme", StringComparison.OrdinalIgnoreCase); } }
    }

    public class Catalog
    {
        public int Format { get; set; } = 1;
        public List<CatalogEntry> Extensions { get; set; } = new List<CatalogEntry>();
    }

    /// <summary>Un .lsx trouvé dans la dernière version d'un dépôt GitHub.</summary>
    public class GitHubPackage
    {
        public string Repo { get; set; }
        public string Tag { get; set; }
        public string FileName { get; set; }
        public string Url { get; set; }
        public long Size { get; set; }
    }

    /// <summary>Catalogue d'extensions (fichier JSON sur GitHub) et téléchargements.</summary>
    public class ExtensionCatalog
    {
        public const string CatalogRepoName = "Launcher_Serveur_Extensions";

        /// <summary>Compte utilisé quand l'adresse du dépôt de mises à jour n'est pas renseignée.</summary>
        public const string DefaultOwner = "Ananasloll3";
        public static string GitHubApi = "https://api.github.com";

        private readonly AppSettings app;
        private Catalog cached;
        private DateTime cachedAt;

        public ExtensionCatalog(AppSettings app) { this.app = app; }

        /// <summary>Dernière erreur de chargement du catalogue (à afficher), null si tout va bien.</summary>
        public string LastError { get; private set; }

        private static string CacheFile { get { return Path.Combine(ExtensionManager.Folder, ".catalogue-cache.json"); } }

        /// <summary>
        /// Adresse du catalogue : réglée à la main, sinon celle du compte GitHub du launcher
        /// (https://github.com/&lt;compte&gt;/Launcher_Serveur → dépôt &lt;compte&gt;/Launcher_Serveur_Extensions).
        /// </summary>
        public string CatalogUrl
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(app.ExtensionCatalogUrl)) return app.ExtensionCatalogUrl.Trim();
                string owner = GitHubOwner(app.UpdateRepoUrl);
                if (owner == null || owner == "a-remplacer" || owner == "TON-PSEUDO") owner = DefaultOwner;
                return "https://raw.githubusercontent.com/" + owner + "/" + CatalogRepoName + "/main/catalogue.json";
            }
        }

        private static string GitHubOwner(string url)
        {
            var m = Regex.Match(url ?? "", @"github\.com/([A-Za-z0-9-]+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>Le catalogue (en cache 10 minutes ; hors ligne : la dernière copie).</summary>
        public async Task<Catalog> GetAsync(bool refresh = false)
        {
            if (!refresh && cached != null && DateTime.UtcNow - cachedAt < TimeSpan.FromMinutes(10)) return cached;
            string url = CatalogUrl;
            if (url == null)
            {
                LastError = "Le catalogue n'est pas encore configuré (dépôt GitHub du launcher à régler dans les Paramètres).";
                return cached = new Catalog();
            }
            try
            {
                string json = File.Exists(url) ? File.ReadAllText(url) : await Network.Client.GetStringAsync(url);
                var c = JsonSerializer.Deserialize<Catalog>(json, ExtensionManifest.JsonOptions) ?? new Catalog();
                c.Extensions = c.Extensions.Where(e => e != null && !string.IsNullOrEmpty(e.Id) && !string.IsNullOrEmpty(e.Name)).ToList();
                Directory.CreateDirectory(ExtensionManager.Folder);
                File.WriteAllText(CacheFile, json);
                LastError = null;
                cachedAt = DateTime.UtcNow;
                return cached = c;
            }
            catch (Exception ex)
            {
                LastError = "Catalogue injoignable (" + Short(ex) + "). Liste de la dernière visite.";
                try
                {
                    if (File.Exists(CacheFile))
                        return cached = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(CacheFile), ExtensionManifest.JsonOptions) ?? new Catalog();
                }
                catch { }
                return cached = new Catalog();
            }
        }

        private static string Short(Exception ex)
        {
            if (ex is HttpRequestException h && h.StatusCode == System.Net.HttpStatusCode.NotFound) return "fichier introuvable";
            return ex.Message;
        }

        /// <summary>Version plus récente dans le catalogue pour cette extension installée, sinon null.</summary>
        public static CatalogEntry UpdateFor(Catalog catalog, InstalledExtension ext)
        {
            var entry = catalog?.Extensions.FirstOrDefault(e => e.Id == ext.Manifest.Id);
            if (entry == null || entry.Api > SdkInfo.ApiVersion) return null;
            var latest = ExtensionManifest.ParseVersion(entry.Version);
            var current = ExtensionManifest.ParseVersion(ext.PendingVersion ?? ext.Manifest.Version);
            return latest != null && current != null && latest > current ? entry : null;
        }

        /// <summary>Télécharge l'extension du catalogue et vérifie son empreinte. Retourne le chemin du .lsx temporaire.</summary>
        public async Task<string> DownloadAsync(CatalogEntry entry)
        {
            if (string.IsNullOrEmpty(entry.Download)) throw new InvalidOperationException("Pas de lien de téléchargement pour « " + entry.Name + " ».");
            string path = await DownloadToTempAsync(entry.Download);
            if (string.IsNullOrEmpty(entry.Sha256) || !string.Equals(ExtensionManager.Sha256(path), entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
                throw new InvalidOperationException("Le fichier téléchargé ne correspond pas au catalogue (empreinte différente) : installation annulée par sécurité.");
            }
            var m = ExtensionManager.ReadPackage(path);
            if (m.Id != entry.Id)
            {
                File.Delete(path);
                throw new InvalidOperationException("Le fichier téléchargé ne contient pas « " + entry.Name + " ».");
            }
            return path;
        }

        /// <summary>Où les extensions téléchargées attendent leur installation (dossier du launcher, à lui seul).</summary>
        public static string TempFolder { get { return Platform.Os.PrivateTemp("extensions"); } }

        public static async Task<string> DownloadToTempAsync(string url)
        {
            string folder = TempFolder;
            string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ExtensionManager.PackageExtension);
            if (File.Exists(url)) { File.Copy(url, path); return path; }
            using (var r = await Network.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                if (r.StatusCode == System.Net.HttpStatusCode.NotFound) throw new InvalidOperationException("Fichier introuvable : " + url);
                r.EnsureSuccessStatusCode();
                if (r.Content.Headers.ContentLength > 200L * 1024 * 1024) throw new InvalidOperationException("Extension trop grosse (plus de 200 Mo).");
                using (var input = await r.Content.ReadAsStreamAsync())
                using (var output = File.Create(path))
                    await input.CopyToAsync(output);
            }
            return path;
        }

        // ───────── Lien GitHub ─────────

        /// <summary>
        /// « https://github.com/auteur/depot » (ou un lien direct vers un .lsx) → les .lsx de sa dernière version.
        /// </summary>
        public static async Task<List<GitHubPackage>> FindOnGitHubAsync(string link)
        {
            link = (link ?? "").Trim();
            if (link.EndsWith(ExtensionManager.PackageExtension, StringComparison.OrdinalIgnoreCase) && (link.StartsWith("https://", StringComparison.Ordinal) || File.Exists(link)))
                return new List<GitHubPackage> { new GitHubPackage { Url = link, FileName = Path.GetFileName(new Uri(link, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(link).AbsolutePath : link) } };

            var m = Regex.Match(link, @"^(?:https?://)?(?:www\.)?github\.com/([A-Za-z0-9-]+)/([A-Za-z0-9._-]+?)(?:\.git)?(?:/.*)?$", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                m = Regex.Match(link, @"^([A-Za-z0-9-]+)/([A-Za-z0-9._-]+)$");
                if (!m.Success) throw new ArgumentException("Colle le lien d'un dépôt GitHub, par exemple https://github.com/auteur/mon-extension");
            }
            string repo = m.Groups[1].Value + "/" + m.Groups[2].Value;

            var req = new HttpRequestMessage(HttpMethod.Get, GitHubApi + "/repos/" + repo + "/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using (var r = await Network.Client.SendAsync(req))
            {
                if (r.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new InvalidOperationException("Aucune version publiée sur " + repo + " (ou dépôt introuvable / privé). L'auteur doit créer une « Release » avec le fichier .lsx.");
                if ((int)r.StatusCode == 403 || (int)r.StatusCode == 429)
                {
                    IEnumerable<string> left;
                    bool limited = (int)r.StatusCode == 429 || (r.Headers.TryGetValues("X-RateLimit-Remaining", out left) && left.FirstOrDefault() == "0");
                    throw new InvalidOperationException(limited
                        ? "GitHub limite le nombre de demandes : réessaie dans une heure."
                        : "GitHub a refusé l'accès à " + repo + " (code " + (int)r.StatusCode + ").");
                }
                r.EnsureSuccessStatusCode();
                var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
                string tag = doc.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                var list = new List<GitHubPackage>();
                if (doc.TryGetProperty("assets", out var assets))
                    foreach (var a in assets.EnumerateArray())
                    {
                        string name = a.GetProperty("name").GetString();
                        if (!name.EndsWith(ExtensionManager.PackageExtension, StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add(new GitHubPackage
                        {
                            Repo = repo, Tag = tag, FileName = name,
                            Url = a.GetProperty("browser_download_url").GetString(),
                            Size = a.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0,
                        });
                    }
                if (list.Count == 0) throw new InvalidOperationException("La dernière version de " + repo + " ne contient pas de fichier .lsx.");
                return list;
            }
        }
    }
}
