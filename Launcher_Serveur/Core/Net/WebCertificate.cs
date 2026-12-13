using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Backups;
using Launcher_Serveur.Core.Platform;
using Launcher_Serveur.Core.Storage;

namespace Launcher_Serveur.Core.Net
{
    /// <summary>
    /// Vrai certificat HTTPS (Let's Encrypt) pour l'interface web : plus d'avertissement dans le navigateur.
    /// Deux façons :
    ///  - DuckDNS (adresse gratuite xxx.duckdns.org) : vérification par le DNS, aucun port en plus à ouvrir,
    ///    et l'adresse suit l'IP de la box ;
    ///  - ton propre domaine : vérification par le port 80, qui doit arriver sur cette machine.
    /// Le certificat (valable 90 jours) est renouvelé tout seul 30 jours avant la fin.
    /// </summary>
    public class WebCertificateService : IDisposable
    {
        public const string ModeDuckDns = "duckdns";
        public const string ModeDomain = "domain";

        // Réglables pour les tests
        public static string AcmeDirectory = AcmeClient.LetsEncrypt;
        public static HttpMessageHandler AcmeHandler;
        public static string DuckDnsApi = "https://www.duckdns.org/update";
        public static int HttpChallengePort = 80;
        public static int DnsWaitSeconds = 30;

        private readonly AppSettings app;
        private readonly object sync = new object();
        private Timer renewTimer, ipTimer;
        private DateTime lastAttempt = DateTime.MinValue;
        private int busy;

        public event Action Changed;

        /// <summary>Certificat valide pour le domaine réglé (null sinon).</summary>
        public X509Certificate2 Current { get; private set; }
        /// <summary>Domaine du certificat en service (null s'il n'y en a pas).</summary>
        public string ActiveDomain { get { return Current != null ? app.WebCertDomain : null; } }
        public bool Busy { get { return busy != 0; } }
        /// <summary>Dernière erreur (demande ou renouvellement), à montrer à l'utilisateur.</summary>
        public string LastError { get; private set; }
        /// <summary>DuckDNS : dernière mise à jour de l'adresse IP réussie.</summary>
        public DateTime? LastIpUpdate { get; private set; }
        public string LastIpError { get; private set; }

        private static string Folder { get { return Path.Combine(AppSettings.AppDataFolder, "certs"); } }
        private static string PfxPath { get { return Path.Combine(Folder, "web.pfx"); } }
        private static string AccountKeyPath { get { return Path.Combine(Folder, "account.key"); } }

        public WebCertificateService(AppSettings app)
        {
            this.app = app;
            Load();
        }

        // ───────── Chargement ─────────

        private void Load()
        {
            X509Certificate2 cert = null;
            try
            {
                if (!string.IsNullOrEmpty(app.WebCertMode) && File.Exists(PfxPath))
                {
                    cert = X509CertificateLoader.LoadPkcs12FromFile(PfxPath, null, X509KeyStorageFlags.Exportable);
                    if (!cert.HasPrivateKey || cert.NotAfter <= DateTime.Now || !cert.MatchesHostname(app.WebCertDomain ?? ""))
                    {
                        cert.Dispose();
                        cert = null;
                    }
                }
            }
            catch { cert = null; }
            var old = Current;
            Current = cert;
            if (old != null && old != cert) { try { old.Dispose(); } catch { } }
        }

        // ───────── Réglages ─────────

        /// <summary>« monserveur », « monserveur.duckdns.org » ou un lien → « monserveur ».</summary>
        public static string DuckDnsName(string input)
        {
            string s = (input ?? "").Trim().ToLowerInvariant();
            if (s.StartsWith("http://", StringComparison.Ordinal)) s = s.Substring(7);
            if (s.StartsWith("https://", StringComparison.Ordinal)) s = s.Substring(8);
            int slash = s.IndexOfAny(new[] { '/', ':' });
            if (slash >= 0) s = s.Substring(0, slash);
            if (s.EndsWith(".duckdns.org", StringComparison.Ordinal)) s = s.Substring(0, s.Length - ".duckdns.org".Length);
            return s;
        }

        public static bool IsValidDomain(string domain)
        {
            if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 || !domain.Contains(".")) return false;
            foreach (string label in domain.Split('.'))
            {
                if (label.Length == 0 || label.Length > 63 || label.StartsWith("-", StringComparison.Ordinal) || label.EndsWith("-", StringComparison.Ordinal)) return false;
                foreach (char c in label) if (!(char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
            }
            return true;
        }

        /// <summary>Enregistre l'adresse DuckDNS (le certificat est demandé ensuite avec ObtainAsync).</summary>
        public string ConfigureDuckDns(string name, string token)
        {
            string sub = DuckDnsName(name);
            token = (token ?? "").Trim();
            if (sub.Length == 0 || sub.Contains(".") || !IsValidDomain(sub + ".duckdns.org")) return "Nom DuckDNS invalide (ex : monserveur).";
            if (token.Length < 20) return "Le jeton DuckDNS est incomplet : copie-le depuis duckdns.org (en haut de la page, « token »).";
            ChangeDomain(ModeDuckDns, sub + ".duckdns.org");
            app.DuckDnsToken = Secrets.Protect(token);
            app.Save();
            StartIpUpdates();
            return null;
        }

        public string ConfigureDomain(string domain)
        {
            domain = (domain ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (domain.StartsWith("https://", StringComparison.Ordinal)) domain = domain.Substring(8);
            if (domain.StartsWith("http://", StringComparison.Ordinal)) domain = domain.Substring(7);
            domain = domain.Split('/', ':')[0];
            if (!IsValidDomain(domain)) return "Nom de domaine invalide (ex : serveur.mondomaine.fr).";
            ChangeDomain(ModeDomain, domain);
            app.DuckDnsToken = null;
            app.Save();
            StopIpUpdates();
            return null;
        }

        private void ChangeDomain(string mode, string domain)
        {
            bool same = app.WebCertDomain == domain;
            app.WebCertMode = mode;
            app.WebCertDomain = domain;
            LastError = null;
            if (!same) Load();
        }

        /// <summary>Revient au certificat du launcher (avertissement dans le navigateur).</summary>
        public void Disable()
        {
            StopIpUpdates();
            app.WebCertMode = null;
            app.WebCertDomain = null;
            app.DuckDnsToken = null;
            app.Save();
            try { File.Delete(PfxPath); } catch { }
            LastError = null;
            LastIpUpdate = null;
            Load();
            SafeEvents.Raise(Changed);
        }

        // ───────── Obtenir le certificat ─────────

        /// <summary>Demande (ou renouvelle) le certificat. Retourne null si tout va bien, sinon le message d'erreur.</summary>
        public async Task<string> ObtainAsync(Action<string> log, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return "Une demande de certificat est déjà en cours.";
            log = log ?? (_ => { });
            lastAttempt = DateTime.UtcNow;
            SafeEvents.Raise(Changed);
            ChallengeHttpServer httpServer = null;
            string domain = app.WebCertDomain;
            bool dns = app.WebCertMode == ModeDuckDns;
            try
            {
                if (string.IsNullOrEmpty(domain)) return "Aucun domaine n'est réglé.";
                Directory.CreateDirectory(Folder);
                Os.MakePrivate(Folder);

                if (dns)
                {
                    log("Mise à jour de l'adresse DuckDNS…");
                    string err = await DuckDnsUpdateAsync(null, false, ct);
                    if (err != null) return Fail(err);
                }

                log("Connexion à Let's Encrypt…");
                using (var key = LoadAccountKey())
                using (var acme = new AcmeClient(AcmeDirectory, key, AcmeHandler))
                {
                    await acme.ConnectAsync(ct);
                    log("Demande d'un certificat pour " + domain + "…");
                    var order = await acme.NewOrderAsync(domain, dns ? "dns-01" : "http-01", ct);
                    foreach (var ch in order.Challenges)
                    {
                        if (dns)
                        {
                            log("Vérification par le DNS (DuckDNS)…");
                            string err = await DuckDnsUpdateAsync(ch.DnsValue, false, ct);
                            if (err != null) return Fail(err);
                            log("Attente de la mise à jour du DNS (" + DnsWaitSeconds + " s)…");
                            await Task.Delay(TimeSpan.FromSeconds(DnsWaitSeconds), ct);
                        }
                        else
                        {
                            log("Vérification par le port " + HttpChallengePort + "…");
                            if (httpServer == null)
                            {
                                httpServer = new ChallengeHttpServer();
                                string err = httpServer.Start(HttpChallengePort);
                                if (err != null) return Fail(err);
                            }
                            httpServer.Add(ch.Token, ch.KeyAuthorization);
                        }
                        log("Let's Encrypt vérifie que " + ch.Domain + " t'appartient…");
                        await acme.ValidateAsync(ch, ct);
                    }
                    log("Domaine vérifié. Création du certificat…");
                    var cert = await acme.FinalizeAsync(order, domain, ct);
                    File.WriteAllBytes(PfxPath, cert.Export(X509ContentType.Pfx));
                    Os.MakePrivate(PfxPath);
                    cert.Dispose();
                }
                Load();
                if (Current == null) return Fail("Le certificat reçu n'a pas pu être chargé.");
                LastError = null;
                log("Certificat installé, valable jusqu'au " + Current.NotAfter.ToString("dd/MM/yyyy") + ". Il sera renouvelé tout seul.");
                return null;
            }
            catch (AcmeException ex) { return Fail(ex.Message); }
            catch (OperationCanceledException) { return Fail("Demande annulée."); }
            catch (HttpRequestException ex) { return Fail("Let's Encrypt est injoignable (" + ex.Message + "). Vérifie la connexion internet."); }
            catch (Exception ex) { return Fail(ex.Message); }
            finally
            {
                if (dns) { try { await DuckDnsUpdateAsync(null, true, CancellationToken.None); } catch { } }
                httpServer?.Dispose();
                Interlocked.Exchange(ref busy, 0);
                SafeEvents.Raise(Changed);
            }
        }

        private string Fail(string message)
        {
            LastError = message;
            return message;
        }

        private static ECDsa LoadAccountKey()
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                if (File.Exists(AccountKeyPath))
                {
                    key.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(AccountKeyPath).Trim()), out _);
                    return key;
                }
            }
            catch { key.Dispose(); key = ECDsa.Create(ECCurve.NamedCurves.nistP256); }
            File.WriteAllText(AccountKeyPath, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
            Os.MakePrivate(AccountKeyPath);
            return key;
        }

        // ───────── DuckDNS ─────────

        /// <summary>Met à jour l'adresse IP (txt = null) ou l'enregistrement TXT de vérification. Retourne null si OK.</summary>
        private async Task<string> DuckDnsUpdateAsync(string txt, bool clear, CancellationToken ct)
        {
            string token = Secrets.Unprotect(app.DuckDnsToken);
            string sub = DuckDnsName(app.WebCertDomain);
            if (string.IsNullOrEmpty(token)) return "Le jeton DuckDNS manque.";
            string url = DuckDnsApi + "?domains=" + Uri.EscapeDataString(sub) + "&token=" + Uri.EscapeDataString(token);
            if (clear) url += "&txt=removed&clear=true";
            else if (txt != null) url += "&txt=" + Uri.EscapeDataString(txt);
            else url += "&ip=";   // vide = l'IP publique d'où part la demande
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                string reply;
                try { reply = (await http.GetStringAsync(url, ct)).Trim(); }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { return "DuckDNS est injoignable (" + ex.Message + ")."; }
                if (reply.StartsWith("OK", StringComparison.Ordinal)) return null;
                return "DuckDNS a refusé la demande : vérifie le nom (" + sub + ") et le jeton, sur duckdns.org.";
            }
        }

        private void StartIpUpdates()
        {
            if (app.WebCertMode != ModeDuckDns) return;
            lock (sync)
            {
                ipTimer?.Dispose();
                // Toutes les 5 minutes : l'adresse suit l'IP de la box si elle change
                ipTimer = new Timer(async _ =>
                {
                    // Rappel de minuterie : une erreur ici ferait planter tout le programme
                    try
                    {
                        if (app.WebCertMode != ModeDuckDns || Busy) return;
                        string err = await DuckDnsUpdateAsync(null, false, CancellationToken.None);
                        if (err == null) { LastIpUpdate = DateTime.Now; LastIpError = null; }
                        else LastIpError = err;
                    }
                    catch (Exception ex) { LastIpError = ex.Message; }
                }, null, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
            }
        }

        private void StopIpUpdates()
        {
            lock (sync) { ipTimer?.Dispose(); ipTimer = null; }
        }

        // ───────── Renouvellement automatique ─────────

        /// <summary>Lance la mise à jour de l'IP (DuckDNS) et la vérification régulière du certificat.</summary>
        public void Start()
        {
            StartIpUpdates();
            lock (sync)
            {
                renewTimer?.Dispose();
                renewTimer = new Timer(async _ => { try { await RenewIfNeededAsync(); } catch { } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(6));
            }
        }

        public bool NeedsRenewal
        {
            get
            {
                if (string.IsNullOrEmpty(app.WebCertMode)) return false;
                return Current == null || Current.NotAfter - DateTime.Now < TimeSpan.FromDays(30);
            }
        }

        private async Task RenewIfNeededAsync()
        {
            if (!NeedsRenewal || Busy) return;
            // Après un échec, on attend 12 heures (Let's Encrypt limite les essais)
            if (DateTime.UtcNow - lastAttempt < TimeSpan.FromHours(12)) return;
            await ObtainAsync(null);
        }

        public void Dispose()
        {
            lock (sync)
            {
                renewTimer?.Dispose(); renewTimer = null;
                ipTimer?.Dispose(); ipTimer = null;
            }
        }
    }

    /// <summary>Petit serveur HTTP qui répond à Let's Encrypt sur /.well-known/acme-challenge/ pendant la vérification.</summary>
    public class ChallengeHttpServer : IDisposable
    {
        private TcpListener listener;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> tokens = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

        public string Start(int port)
        {
            try
            {
                try
                {
                    listener = new TcpListener(IPAddress.IPv6Any, port);
                    listener.Server.DualMode = true;
                    listener.Start();
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressFamilyNotSupported)
                {
                    // Machine sans IPv6
                    listener = new TcpListener(IPAddress.Any, port);
                    listener.Start();
                }
            }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                    return "Le port " + port + " est déjà utilisé par un autre programme (un serveur web ?). Arrête-le pendant la demande, puis réessaie.";
                if (ex.SocketErrorCode == SocketError.AccessDenied)
                    return Os.Windows
                        ? "Windows refuse d'ouvrir le port " + port + "."
                        : "Le port " + port + " est réservé à l'administrateur. Réinstalle lsrv avec la dernière version de install.sh (elle l'autorise).";
                return "Le port " + port + " n'a pas pu être ouvert : " + ex.Message;
            }
            Task.Run(Loop);
            return null;
        }

        public void Add(string token, string keyAuthorization) { tokens[token] = keyAuthorization; }

        private async Task Loop()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch { return; }
                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    string request = Encoding.ASCII.GetString(buffer, 0, read);
                    string firstLine = request.Split('\n')[0].Trim();
                    string[] parts = firstLine.Split(' ');
                    string body = null;
                    const string prefix = "/.well-known/acme-challenge/";
                    if (parts.Length >= 2 && parts[0] == "GET" && parts[1].StartsWith(prefix, StringComparison.Ordinal))
                        tokens.TryGetValue(parts[1].Substring(prefix.Length), out body);
                    string response = body != null
                        ? "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n" + body
                        : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    byte[] bytes = Encoding.ASCII.GetBytes(response);
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            try { listener?.Stop(); } catch { }
        }
    }
}
