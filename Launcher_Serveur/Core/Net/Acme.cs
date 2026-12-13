using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Net
{
    /// <summary>Erreur renvoyée par Let's Encrypt, avec un message compréhensible.</summary>
    public class AcmeException : Exception
    {
        public string Type { get; private set; }
        public AcmeException(string message, string type = null) : base(message) { Type = type; }
    }

    /// <summary>Une vérification à faire avant que Let's Encrypt délivre le certificat.</summary>
    public class AcmeChallenge
    {
        /// <summary>« dns-01 » ou « http-01 ».</summary>
        public string Type { get; set; }
        public string Domain { get; set; }
        /// <summary>http-01 : nom du fichier à servir dans /.well-known/acme-challenge/.</summary>
        public string Token { get; set; }
        /// <summary>http-01 : contenu du fichier.</summary>
        public string KeyAuthorization { get; set; }
        /// <summary>dns-01 : valeur de l'enregistrement TXT _acme-challenge.</summary>
        public string DnsValue { get; set; }
        internal string Url { get; set; }
        internal string AuthorizationUrl { get; set; }
    }

    /// <summary>
    /// Client ACME minimal (RFC 8555) pour obtenir un certificat Let's Encrypt : compte, commande,
    /// vérification (DNS ou HTTP), puis certificat. Clés et signatures avec les outils de .NET uniquement.
    /// </summary>
    public class AcmeClient : IDisposable
    {
        public const string LetsEncrypt = "https://acme-v02.api.letsencrypt.org/directory";
        public const string LetsEncryptStaging = "https://acme-staging-v02.api.letsencrypt.org/directory";

        private readonly string directoryUrl;
        private readonly HttpClient http;
        private readonly ECDsa accountKey;
        private string newNonceUrl, newAccountUrl, newOrderUrl;
        private string nonce, kid;

        /// <param name="accountKey">Clé du compte Let's Encrypt (gardée d'une fois sur l'autre).</param>
        public AcmeClient(string directoryUrl, ECDsa accountKey, HttpMessageHandler handler = null)
        {
            this.directoryUrl = directoryUrl;
            this.accountKey = accountKey;
            http = handler != null ? new HttpClient(handler) : new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(60);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Launcher_Serveur-acme/1.0");
        }

        public void Dispose() { http.Dispose(); }

        // ───────── Compte ─────────

        public async Task ConnectAsync(CancellationToken ct = default)
        {
            var dir = JsonDocument.Parse(await http.GetStringAsync(directoryUrl, ct)).RootElement;
            newNonceUrl = dir.GetProperty("newNonce").GetString();
            newAccountUrl = dir.GetProperty("newAccount").GetString();
            newOrderUrl = dir.GetProperty("newOrder").GetString();
            // Compte créé, ou retrouvé s'il existe déjà pour cette clé
            var r = await PostAsync(newAccountUrl, new Dictionary<string, object> { ["termsOfServiceAgreed"] = true }, ct, useJwk: true);
            kid = r.Location;
            if (string.IsNullOrEmpty(kid)) throw new AcmeException("Let's Encrypt n'a pas renvoyé de compte.");
        }

        // ───────── Commande ─────────

        public class Order
        {
            public string Url { get; set; }
            public string FinalizeUrl { get; set; }
            public List<AcmeChallenge> Challenges { get; set; } = new List<AcmeChallenge>();
        }

        /// <summary>Demande un certificat pour ce domaine et retourne la vérification à faire (type préféré).</summary>
        public async Task<Order> NewOrderAsync(string domain, string challengeType, CancellationToken ct = default)
        {
            var payload = new Dictionary<string, object>
            {
                ["identifiers"] = new[] { new Dictionary<string, string> { ["type"] = "dns", ["value"] = domain } },
            };
            var r = await PostAsync(newOrderUrl, payload, ct);
            var order = new Order { Url = r.Location, FinalizeUrl = r.Json.GetProperty("finalize").GetString() };
            foreach (var authUrl in r.Json.GetProperty("authorizations").EnumerateArray().Select(a => a.GetString()))
            {
                var auth = (await PostAsync(authUrl, null, ct)).Json;
                string status = auth.GetProperty("status").GetString();
                string name = auth.GetProperty("identifier").GetProperty("value").GetString();
                if (status == "valid") continue;   // déjà vérifié récemment
                var ch = auth.GetProperty("challenges").EnumerateArray().FirstOrDefault(c => c.GetProperty("type").GetString() == challengeType);
                if (ch.ValueKind != JsonValueKind.Object)
                    throw new AcmeException("Let's Encrypt ne propose pas la vérification « " + challengeType + " » pour " + name + ".");
                string token = ch.GetProperty("token").GetString();
                string keyAuth = token + "." + Thumbprint();
                order.Challenges.Add(new AcmeChallenge
                {
                    Type = challengeType,
                    Domain = name,
                    Token = token,
                    KeyAuthorization = keyAuth,
                    DnsValue = B64(SHA256.HashData(Encoding.ASCII.GetBytes(keyAuth))),
                    Url = ch.GetProperty("url").GetString(),
                    AuthorizationUrl = authUrl,
                });
            }
            return order;
        }

        /// <summary>Prévient Let's Encrypt que la vérification est prête, puis attend son résultat.</summary>
        public async Task ValidateAsync(AcmeChallenge challenge, CancellationToken ct = default)
        {
            await PostAsync(challenge.Url, new Dictionary<string, object>(), ct);
            var limit = DateTime.UtcNow.AddMinutes(3);
            while (DateTime.UtcNow < limit)
            {
                await Task.Delay(2000, ct);
                var auth = (await PostAsync(challenge.AuthorizationUrl, null, ct)).Json;
                string status = auth.GetProperty("status").GetString();
                if (status == "valid") return;
                if (status == "invalid")
                {
                    string detail = null, type = null;
                    foreach (var c in auth.GetProperty("challenges").EnumerateArray())
                        if (c.TryGetProperty("error", out var err))
                        {
                            detail = err.TryGetProperty("detail", out var d) ? d.GetString() : null;
                            type = err.TryGetProperty("type", out var t) ? t.GetString() : null;
                        }
                    throw new AcmeException(Explain(type, detail, challenge), type);
                }
            }
            throw new AcmeException("Let's Encrypt n'a pas terminé la vérification à temps. Réessaie dans quelques minutes.");
        }

        /// <summary>Termine la commande : retourne le certificat (avec sa chaîne) et sa clé privée.</summary>
        public async Task<X509Certificate2> FinalizeAsync(Order order, string domain, CancellationToken ct = default)
        {
            using (var key = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=" + domain, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(domain);
                req.CertificateExtensions.Add(san.Build());
                var csr = req.CreateSigningRequest();
                var r = await PostAsync(order.FinalizeUrl, new Dictionary<string, object> { ["csr"] = B64(csr) }, ct);

                var json = r.Json;
                var limit = DateTime.UtcNow.AddMinutes(3);
                while (json.GetProperty("status").GetString() != "valid")
                {
                    string status = json.GetProperty("status").GetString();
                    if (status == "invalid") throw new AcmeException("Let's Encrypt a refusé de délivrer le certificat.");
                    if (DateTime.UtcNow > limit) throw new AcmeException("Le certificat n'a pas été délivré à temps. Réessaie plus tard.");
                    await Task.Delay(2000, ct);
                    json = (await PostAsync(order.Url, null, ct)).Json;
                }
                string certUrl = json.GetProperty("certificate").GetString();
                string pem = (await PostAsync(certUrl, null, ct, accept: "application/pem-certificate-chain")).Text;

                // Certificat + chaîne + clé, au format PFX (accepté par Kestrel sous Windows et Linux)
                var chain = new X509Certificate2Collection();
                chain.ImportFromPem(pem);
                var leaf = chain.Cast<X509Certificate2>().First();
                using (var withKey = leaf.CopyWithPrivateKey(key))
                {
                    chain.RemoveAt(0);
                    chain.Insert(0, withKey);
                    byte[] pfx = chain.Export(X509ContentType.Pfx);
                    return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
                }
            }
        }

        // ───────── Requêtes signées (JWS) ─────────

        private class Reply
        {
            public JsonElement Json;
            public string Text;
            public string Location;
        }

        private async Task<string> NonceAsync(CancellationToken ct)
        {
            if (nonce != null) { string n = nonce; nonce = null; return n; }
            using (var r = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, newNonceUrl), ct))
                return r.Headers.GetValues("Replay-Nonce").First();
        }

        /// <param name="payload">null = « POST-as-GET » (lecture).</param>
        private async Task<Reply> PostAsync(string url, object payload, CancellationToken ct, bool useJwk = false, string accept = null, bool retried = false)
        {
            var header = new Dictionary<string, object> { ["alg"] = "ES256", ["nonce"] = await NonceAsync(ct), ["url"] = url };
            if (useJwk) header["jwk"] = Jwk(); else header["kid"] = kid;
            string protectedB64 = B64(JsonSerializer.SerializeToUtf8Bytes(header));
            string payloadB64 = payload == null ? "" : B64(JsonSerializer.SerializeToUtf8Bytes(payload));
            byte[] signature = accountKey.SignData(Encoding.ASCII.GetBytes(protectedB64 + "." + payloadB64), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            string body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["protected"] = protectedB64, ["payload"] = payloadB64, ["signature"] = B64(signature),
            });

            var msg = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/jose+json"),
            };
            msg.Content.Headers.ContentType.CharSet = null;
            if (accept != null) msg.Headers.Accept.ParseAdd(accept);
            using (var r = await http.SendAsync(msg, ct))
            {
                if (r.Headers.TryGetValues("Replay-Nonce", out var n)) nonce = n.First();
                string text = await r.Content.ReadAsStringAsync(ct);
                if (!r.IsSuccessStatusCode)
                {
                    string type = null, detail = null;
                    try
                    {
                        var e = JsonDocument.Parse(text).RootElement;
                        type = e.TryGetProperty("type", out var t) ? t.GetString() : null;
                        detail = e.TryGetProperty("detail", out var d) ? d.GetString() : null;
                    }
                    catch { }
                    // Jeton de requête périmé : on réessaie une fois avec un nouveau
                    if (type != null && type.EndsWith(":badNonce", StringComparison.Ordinal) && !retried)
                        return await PostAsync(url, payload, ct, useJwk, accept, true);
                    throw new AcmeException(Explain(type, detail, null), type);
                }
                var reply = new Reply { Text = text, Location = r.Headers.Location?.ToString() };
                if (accept == null && text.Length > 0 && text.TrimStart().StartsWith("{", StringComparison.Ordinal)) reply.Json = JsonDocument.Parse(text).RootElement.Clone();
                return reply;
            }
        }

        private Dictionary<string, string> Jwk()
        {
            var p = accountKey.ExportParameters(false);
            // Ordre alphabétique : sert aussi au calcul de l'empreinte (RFC 7638)
            return new Dictionary<string, string> { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = B64(p.Q.X), ["y"] = B64(p.Q.Y) };
        }

        private string Thumbprint()
        {
            var j = Jwk();
            string canonical = "{\"crv\":\"" + j["crv"] + "\",\"kty\":\"" + j["kty"] + "\",\"x\":\"" + j["x"] + "\",\"y\":\"" + j["y"] + "\"}";
            return B64(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }

        public static string B64(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>Les erreurs les plus courantes, expliquées simplement.</summary>
        private static string Explain(string type, string detail, AcmeChallenge ch)
        {
            string t = type ?? "";
            if (t.EndsWith(":rateLimited", StringComparison.Ordinal))
                return "Trop de demandes de certificat pour ce domaine. Let's Encrypt limite le nombre de demandes : réessaie dans quelques heures.";
            if (t.EndsWith(":dns", StringComparison.Ordinal))
                return "Le domaine est introuvable. Vérifie son nom (et, pour DuckDNS, qu'il est bien créé sur duckdns.org).";
            if (t.EndsWith(":connection", StringComparison.Ordinal))
                return ch != null && ch.Type == "http-01"
                    ? "Let's Encrypt n'a pas pu joindre cette machine sur le port 80. Redirige le port 80 (TCP) de ta box vers cette machine, puis réessaie."
                    : "Let's Encrypt n'a pas pu joindre ce domaine.";
            if (t.EndsWith(":unauthorized", StringComparison.Ordinal) || t.EndsWith(":incorrectResponse", StringComparison.Ordinal))
                return ch != null && ch.Type == "dns-01"
                    ? "Let's Encrypt n'a pas trouvé la bonne valeur dans le DNS. Vérifie le jeton DuckDNS, puis réessaie dans une minute."
                    : "Ce domaine ne pointe pas vers cette machine. Vérifie son adresse IP (enregistrement A).";
            if (t.EndsWith(":rejectedIdentifier", StringComparison.Ordinal))
                return "Let's Encrypt refuse ce nom de domaine.";
            if (t.EndsWith(":caa", StringComparison.Ordinal))
                return "Le domaine interdit Let's Encrypt (enregistrement CAA).";
            return "Let's Encrypt a refusé la demande" + (string.IsNullOrEmpty(detail) ? "." : " : " + detail);
        }
    }
}
