using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Launcher_Serveur.Core.Backups
{
    /// <summary>Un endroit où copier les sauvegardes en plus du PC.</summary>
    public class BackupDestination
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; }
        /// <summary>« folder » (dossier : réseau, disque externe, Google Drive / OneDrive / Dropbox) ou « webdav » (drive en ligne).</summary>
        public string Type { get; set; } = "folder";
        public string Path { get; set; }
        public string Url { get; set; }
        public string User { get; set; }
        /// <summary>Mot de passe chiffré pour l'utilisateur Windows (jamais en clair sur le disque).</summary>
        public string ProtectedPassword { get; set; }
        public bool Enabled { get; set; } = true;
        /// <summary>Nombre de sauvegardes gardées par serveur sur la destination (0 = toutes).</summary>
        public int KeepCount { get; set; } = 10;
        public DateTime? LastSuccess { get; set; }
        public string LastError { get; set; }

        public string Describe()
        {
            return Type == "webdav" ? Url : Path;
        }
    }

    public class RemoteBackupVm
    {
        public string Name { get; set; }
        public long Size { get; set; }
        public DateTime Date { get; set; }
    }

    /// <summary>Mots de passe des destinations : chiffrés avec le compte Windows (DPAPI).</summary>
    public static class Secrets
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Launcher_Serveur.BackupDestination");

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return null;
            if (OperatingSystem.IsWindows())
                return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));
            return "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            try
            {
                if (stored.StartsWith("dpapi:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored.Substring(6)), Entropy, DataProtectionScope.CurrentUser));
                if (stored.StartsWith("b64:", StringComparison.Ordinal)) return Encoding.UTF8.GetString(Convert.FromBase64String(stored.Substring(4)));
            }
            catch { }
            return "";
        }
    }

    /// <summary>Opérations communes aux destinations (un sous-dossier par serveur).</summary>
    public interface IBackupTarget
    {
        Task UploadAsync(string localFile, string server, Action<long, long> progress, CancellationToken token);
        Task<List<RemoteBackupVm>> ListAsync(string server);
        Task DownloadAsync(string server, string name, string localFile);
        Task DeleteAsync(string server, string name);
        /// <summary>Écrit puis efface un petit fichier : lève une erreur claire si ça ne marche pas.</summary>
        Task TestAsync();
    }

    public static class BackupTargets
    {
        public static IBackupTarget For(BackupDestination d)
        {
            if (d.Type == "webdav") return new WebDavTarget(d.Url, d.User, Secrets.Unprotect(d.ProtectedPassword));
            return new FolderTarget(d.Path);
        }

        /// <summary>Nom de dossier sûr pour un serveur.</summary>
        public static string SafeName(string server)
        {
            var sb = new StringBuilder();
            foreach (char c in server ?? "serveur") sb.Append(System.IO.Path.GetInvalidFileNameChars().Contains(c) || c == '/' || c == '\\' ? '_' : c);
            string s = sb.ToString().Trim().TrimEnd('.');
            return s.Length == 0 ? "serveur" : s;
        }

        /// <summary>Nom de fichier de sauvegarde valide (empêche « ../ » et compagnie).</summary>
        public static string CheckFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name != System.IO.Path.GetFileName(name) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Nom de sauvegarde invalide.");
            return name;
        }

        /// <summary>Dossiers synchronisés avec un drive en ligne trouvés sur ce PC (Google Drive, OneDrive, Dropbox, iCloud).</summary>
        public static List<KeyValuePair<string, string>> DetectCloudFolders()
        {
            var list = new List<KeyValuePair<string, string>>();
            Action<string, string> add = (label, path) =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(path) && Directory.Exists(path) && !list.Any(x => x.Value.Equals(path, StringComparison.OrdinalIgnoreCase)))
                        list.Add(new KeyValuePair<string, string>(label, path));
                }
                catch { }
            };
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // Google Drive pour ordinateur : lecteur virtuel « G:\Mon Drive »
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady) continue;
                    foreach (string n in new[] { "Mon Drive", "My Drive" }) add("Google Drive", System.IO.Path.Combine(drive.RootDirectory.FullName, n));
                }
            }
            catch { }
            add("Google Drive", System.IO.Path.Combine(home, "Google Drive"));
            add("OneDrive", Environment.GetEnvironmentVariable("OneDriveConsumer"));
            add("OneDrive (pro)", Environment.GetEnvironmentVariable("OneDriveCommercial"));
            add("OneDrive", Environment.GetEnvironmentVariable("OneDrive"));
            // Dropbox : son dossier est indiqué dans info.json
            foreach (string info in new[]
            {
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dropbox", "info.json"),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dropbox", "info.json"),
            })
            {
                try
                {
                    if (!File.Exists(info)) continue;
                    var root = Json.ParseObject(File.ReadAllText(info));
                    foreach (var kv in root)
                        add(kv.Key == "business" ? "Dropbox (pro)" : "Dropbox", Json.Str(kv.Value as Dictionary<string, object>, "path"));
                }
                catch { }
            }
            add("Dropbox", System.IO.Path.Combine(home, "Dropbox"));
            add("iCloud Drive", System.IO.Path.Combine(home, "iCloudDrive"));
            return list;
        }
    }

    // ───────────────────────── Dossier (réseau, disque externe, dossier synchronisé) ─────────────────────────

    public class FolderTarget : IBackupTarget
    {
        private readonly string root;

        public FolderTarget(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("Choisis un dossier.");
            this.root = root;
        }

        private string Dir(string server) { return System.IO.Path.Combine(root, BackupTargets.SafeName(server)); }

        public async Task UploadAsync(string localFile, string server, Action<long, long> progress, CancellationToken token)
        {
            string dir = Dir(server);
            Directory.CreateDirectory(dir);
            string target = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(localFile));
            string temp = target + ".partial";
            long total = new FileInfo(localFile).Length, done = 0;
            using (var input = File.OpenRead(localFile))
            using (var output = File.Create(temp))
            {
                var buffer = new byte[1024 * 1024];
                int n;
                while ((n = await input.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                {
                    await output.WriteAsync(buffer, 0, n, token);
                    done += n;
                    if (progress != null) progress(done, total);
                }
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
        }

        public Task<List<RemoteBackupVm>> ListAsync(string server)
        {
            var dir = new DirectoryInfo(Dir(server));
            var list = dir.Exists
                ? dir.GetFiles("*.zip").Select(f => new RemoteBackupVm { Name = f.Name, Size = f.Length, Date = f.LastWriteTime }).ToList()
                : new List<RemoteBackupVm>();
            return Task.FromResult(list);
        }

        public async Task DownloadAsync(string server, string name, string localFile)
        {
            string source = System.IO.Path.Combine(Dir(server), BackupTargets.CheckFileName(name));
            using (var input = File.OpenRead(source))
            using (var output = File.Create(localFile))
                await input.CopyToAsync(output);
        }

        public Task DeleteAsync(string server, string name)
        {
            string file = System.IO.Path.Combine(Dir(server), BackupTargets.CheckFileName(name));
            if (File.Exists(file)) File.Delete(file);
            return Task.CompletedTask;
        }

        public Task TestAsync()
        {
            if (!Directory.Exists(root))
            {
                try { Directory.CreateDirectory(root); }
                catch (Exception ex) { throw new InvalidOperationException("Dossier inaccessible : " + ex.Message); }
            }
            string test = System.IO.Path.Combine(root, ".test_launcher_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            try { File.WriteAllText(test, "test"); File.Delete(test); }
            catch (Exception ex) { throw new InvalidOperationException("Impossible d'écrire dans ce dossier : " + ex.Message); }
            return Task.CompletedTask;
        }
    }

    // ───────────────────────── Drive en ligne (WebDAV : Nextcloud, kDrive, pCloud, Koofr…) ─────────────────────────

    public class WebDavTarget : IBackupTarget
    {
        private static readonly HttpClient Http = CreateClient();
        private readonly Uri baseUri;
        private readonly AuthenticationHeaderValue auth;

        private static HttpClient CreateClient()
        {
            var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Launcher_Serveur");
            return c;
        }

        public WebDavTarget(string url, string user, string password)
        {
            Uri u;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out u) || (u.Scheme != "https" && u.Scheme != "http"))
                throw new InvalidOperationException("Adresse WebDAV invalide (elle commence par https://).");
            if (u.Scheme == "http" && !u.IsLoopback && !IsPrivate(u.Host))
                throw new InvalidOperationException("Par sécurité, une adresse WebDAV sur Internet doit commencer par https://.");
            baseUri = new Uri(u.AbsoluteUri.TrimEnd('/') + "/");
            if (!string.IsNullOrEmpty(user))
                auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (password ?? ""))));
        }

        private static bool IsPrivate(string host)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip)) return host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || !host.Contains(".");
            var b = ip.GetAddressBytes();
            return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168));
        }

        private Uri Folder(string server) { return new Uri(baseUri, Uri.EscapeDataString(BackupTargets.SafeName(server)) + "/"); }
        private Uri File_(string server, string name) { return new Uri(Folder(server), Uri.EscapeDataString(BackupTargets.CheckFileName(name))); }

        private async Task<HttpResponseMessage> Send(HttpMethod method, Uri uri, HttpContent content = null, Action<HttpRequestMessage> extra = null,
            CancellationToken token = default(CancellationToken), HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
        {
            var req = new HttpRequestMessage(method, uri) { Content = content };
            if (auth != null) req.Headers.Authorization = auth;
            if (extra != null) extra(req);
            var res = await Http.SendAsync(req, completion, token);
            if (res.StatusCode == HttpStatusCode.Unauthorized || res.StatusCode == HttpStatusCode.Forbidden)
                throw new InvalidOperationException("Identifiant ou mot de passe refusé par le drive (" + (int)res.StatusCode + "). Pour Nextcloud/kDrive, utilise un « mot de passe d'application ».");
            if ((int)res.StatusCode >= 300 && (int)res.StatusCode < 400)
                throw new InvalidOperationException("Le drive redirige vers une autre adresse : vérifie l'adresse WebDAV (" + res.Headers.Location + ").");
            return res;
        }

        private async Task EnsureFolder(Uri folder)
        {
            using (var res = await Send(new HttpMethod("MKCOL"), folder))
            {
                // 201 = créé ; 405 = existe déjà
                if (res.StatusCode != HttpStatusCode.Created && res.StatusCode != HttpStatusCode.MethodNotAllowed && !res.IsSuccessStatusCode)
                {
                    if (res.StatusCode == HttpStatusCode.Conflict) throw new InvalidOperationException("Le dossier parent n'existe pas sur le drive : vérifie l'adresse WebDAV.");
                    throw new InvalidOperationException("Impossible de créer le dossier sur le drive (" + (int)res.StatusCode + " " + res.ReasonPhrase + ").");
                }
            }
        }

        public async Task UploadAsync(string localFile, string server, Action<long, long> progress, CancellationToken token)
        {
            await EnsureFolder(baseUri);
            await EnsureFolder(Folder(server));
            string name = System.IO.Path.GetFileName(localFile);
            var target = File_(server, name);
            var temp = new Uri(Folder(server), Uri.EscapeDataString(name + ".partial"));
            using (var fs = File.OpenRead(localFile))
            {
                var content = new ProgressContent(fs, progress);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                using (var res = await Send(HttpMethod.Put, temp, content, null, token))
                    if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Envoi refusé par le drive (" + (int)res.StatusCode + " " + res.ReasonPhrase + ").");
            }
            // Le fichier n'apparaît sous son vrai nom qu'une fois complet
            using (var res = await Send(new HttpMethod("MOVE"), temp, null, r =>
            {
                r.Headers.Add("Destination", target.AbsoluteUri);
                r.Headers.Add("Overwrite", "T");
            }, token))
                if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Le drive n'a pas pu finaliser le fichier (" + (int)res.StatusCode + ").");
        }

        public async Task<List<RemoteBackupVm>> ListAsync(string server)
        {
            var list = new List<RemoteBackupVm>();
            const string body = "<?xml version=\"1.0\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:getcontentlength/><d:getlastmodified/><d:resourcetype/></d:prop></d:propfind>";
            using (var res = await Send(new HttpMethod("PROPFIND"), Folder(server), new StringContent(body, Encoding.UTF8, "application/xml"), r => r.Headers.Add("Depth", "1")))
            {
                if (res.StatusCode == HttpStatusCode.NotFound) return list;
                if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Lecture du drive impossible (" + (int)res.StatusCode + ").");
                XNamespace d = "DAV:";
                var xml = XDocument.Parse(await res.Content.ReadAsStringAsync());
                foreach (var r in xml.Descendants(d + "response"))
                {
                    string href = Uri.UnescapeDataString((string)r.Element(d + "href") ?? "");
                    string name = href.TrimEnd('/').Split('/').Last();
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var prop = r.Descendants(d + "prop").FirstOrDefault();
                    long size;
                    long.TryParse((string)prop?.Element(d + "getcontentlength"), out size);
                    DateTime date;
                    DateTime.TryParse((string)prop?.Element(d + "getlastmodified"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out date);
                    list.Add(new RemoteBackupVm { Name = name, Size = size, Date = date == default(DateTime) ? DateTime.MinValue : date.ToLocalTime() });
                }
            }
            return list;
        }

        public async Task DownloadAsync(string server, string name, string localFile)
        {
            using (var res = await Send(HttpMethod.Get, File_(server, name), null, null, default(CancellationToken), HttpCompletionOption.ResponseHeadersRead))
            {
                if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Téléchargement impossible (" + (int)res.StatusCode + ").");
                using (var input = await res.Content.ReadAsStreamAsync())
                using (var output = File.Create(localFile))
                    await input.CopyToAsync(output);
            }
        }

        public async Task DeleteAsync(string server, string name)
        {
            using (var res = await Send(HttpMethod.Delete, File_(server, name)))
                if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.NotFound)
                    throw new InvalidOperationException("Suppression refusée par le drive (" + (int)res.StatusCode + ").");
        }

        public async Task TestAsync()
        {
            try
            {
                await EnsureFolder(baseUri);
                var test = new Uri(baseUri, ".test_launcher_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
                using (var res = await Send(HttpMethod.Put, test, new StringContent("test")))
                    if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Écriture refusée par le drive (" + (int)res.StatusCode + " " + res.ReasonPhrase + ").");
                using (await Send(HttpMethod.Delete, test)) { }
            }
            catch (HttpRequestException ex) { throw new InvalidOperationException("Drive injoignable : " + ex.Message); }
            catch (TaskCanceledException) { throw new InvalidOperationException("Le drive ne répond pas."); }
        }

        /// <summary>Envoi d'un fichier avec suivi de la progression.</summary>
        private class ProgressContent : HttpContent
        {
            private readonly Stream source;
            private readonly Action<long, long> progress;

            public ProgressContent(Stream source, Action<long, long> progress)
            {
                this.source = source;
                this.progress = progress;
                Headers.ContentLength = source.Length;
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                var buffer = new byte[256 * 1024];
                long done = 0, total = source.Length;
                int n;
                while ((n = await source.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await stream.WriteAsync(buffer, 0, n);
                    done += n;
                    if (progress != null) progress(done, total);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = source.Length;
                return true;
            }
        }
    }

    // ───────────────────────── Envoi automatique ─────────────────────────

    /// <summary>
    /// Copie chaque nouvelle sauvegarde vers les destinations activées, l'une après l'autre, en arrière-plan.
    /// Garde un nombre limité de sauvegardes par serveur sur chaque destination.
    /// </summary>
    public class OffsiteBackupService
    {
        private readonly AppSettings app;
        private readonly ServerManager manager;
        private readonly BlockingCollection<Tuple<string, string, string>> queue = new BlockingCollection<Tuple<string, string, string>>();
        private readonly HashSet<ServerInstance> hooked = new HashSet<ServerInstance>();

        /// <summary>Envoi en cours : « Survie → Google Drive : 45 % », ou null.</summary>
        public string Current { get; private set; }
        public int Pending { get { return queue.Count; } }

        public event Action Changed;
        /// <summary>Une copie a échoué (destination, serveur, message).</summary>
        public event Action<BackupDestination, string, string> Failed;

        public OffsiteBackupService(AppSettings app, ServerManager manager)
        {
            this.app = app;
            this.manager = manager;
            manager.InstanceAdded += Hook;
            foreach (var s in manager.Servers) Hook(s);
            var worker = new Thread(Work) { IsBackground = true, Name = "Sauvegardes externes" };
            worker.Start();
        }

        public List<BackupDestination> Destinations { get { return app.BackupDestinations; } }

        private void Hook(ServerInstance s)
        {
            lock (hooked) if (!hooked.Add(s)) return;
            s.BackupCreated += (inst, file) => EnqueueAll(inst.Name, file);
        }

        private void EnqueueAll(string server, string file)
        {
            foreach (var d in Destinations.Where(d => d.Enabled).ToList())
                queue.Add(Tuple.Create(d.Id, server, file));
            Raise();
        }

        /// <summary>Envoie les sauvegardes locales qui ne sont pas encore sur cette destination.</summary>
        public async Task<int> SyncAsync(BackupDestination d)
        {
            var target = BackupTargets.For(d);
            int count = 0;
            foreach (var s in manager.Servers)
            {
                var local = s.ListBackups();
                if (local.Count == 0) continue;
                var remote = new HashSet<string>((await target.ListAsync(s.Name)).Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
                var missing = local.Where(f => !remote.Contains(f.Name)).OrderBy(f => f.CreationTime).ToList();
                if (d.KeepCount > 0) missing = missing.Skip(Math.Max(0, missing.Count - d.KeepCount)).ToList();
                foreach (var f in missing) { queue.Add(Tuple.Create(d.Id, s.Name, f.FullName)); count++; }
            }
            Raise();
            return count;
        }

        public Task<List<RemoteBackupVm>> ListAsync(BackupDestination d, string server)
        {
            return BackupTargets.For(d).ListAsync(server);
        }

        /// <summary>Rapatrie une sauvegarde depuis la destination vers le dossier des sauvegardes du serveur.</summary>
        public async Task<string> RetrieveAsync(BackupDestination d, ServerInstance s, string name)
        {
            BackupTargets.CheckFileName(name);
            Directory.CreateDirectory(s.BackupFolder);
            string dest = System.IO.Path.Combine(s.BackupFolder, name);
            if (File.Exists(dest)) return dest;
            string temp = dest + ".download";
            try
            {
                await BackupTargets.For(d).DownloadAsync(s.Name, name, temp);
                File.Move(temp, dest);
            }
            catch
            {
                try { File.Delete(temp); } catch { }
                throw;
            }
            return dest;
        }

        private void Work()
        {
            foreach (var job in queue.GetConsumingEnumerable())
            {
                var d = Destinations.FirstOrDefault(x => x.Id == job.Item1);
                if (d == null || !d.Enabled || !File.Exists(job.Item3)) { Raise(); continue; }
                string label = job.Item2 + " → " + d.Name;
                try
                {
                    var target = BackupTargets.For(d);
                    Current = label + " : 0 %";
                    Raise();
                    int lastPercent = -1;
                    target.UploadAsync(job.Item3, job.Item2, (done, total) =>
                    {
                        int p = total > 0 ? (int)(done * 100 / total) : 100;
                        if (p == lastPercent) return;
                        lastPercent = p;
                        Current = label + " : " + p + " %";
                        Raise();
                    }, CancellationToken.None).GetAwaiter().GetResult();

                    // Ménage : seulement les plus récentes sur la destination
                    if (d.KeepCount > 0)
                    {
                        var all = target.ListAsync(job.Item2).GetAwaiter().GetResult().OrderByDescending(b => b.Name).ToList();
                        foreach (var old in all.Skip(d.KeepCount)) target.DeleteAsync(job.Item2, old.Name).GetAwaiter().GetResult();
                    }
                    d.LastSuccess = DateTime.Now;
                    d.LastError = null;
                }
                catch (Exception ex)
                {
                    d.LastError = DateTime.Now.ToString("dd/MM HH:mm") + " — " + ex.Message;
                    var h = Failed;
                    if (h != null) { try { h(d, job.Item2, ex.Message); } catch { } }
                }
                finally
                {
                    Current = null;
                    try { app.Save(); } catch { }
                    Raise();
                }
            }
        }

        private void Raise()
        {
            var h = Changed;
            if (h != null) { try { h(); } catch { } }
        }
    }
}
