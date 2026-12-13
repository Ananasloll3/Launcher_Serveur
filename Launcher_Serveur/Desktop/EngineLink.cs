using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Desktop
{
    /// <summary>
    /// Lien entre la fenêtre du launcher et son moteur : trouver le moteur (ou le démarrer), écouter ses événements,
    /// lui répondre. Tout passe par 127.0.0.1, avec le jeton lu dans moteur.json.
    /// </summary>
    internal sealed class EngineLink
    {
        private static readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        /// <summary>Identifiant de cette fenêtre auprès du moteur.</summary>
        public string ClientId { get; } = Guid.NewGuid().ToString("N");

        public EngineEndpoint Endpoint { get; private set; }
        public string BaseUrl { get { return "http://127.0.0.1:" + Endpoint.Port + "/"; } }

        /// <summary>Adresse à ouvrir dans la fenêtre : pose le cookie de session, puis affiche l'interface.</summary>
        public string LoginUrl
        {
            get { return BaseUrl + "desktop/login?t=" + Uri.EscapeDataString(Endpoint.Token) + "&client=" + ClientId; }
        }

        private HttpRequestMessage Request(HttpMethod method, string path, EngineEndpoint ep = null)
        {
            ep = ep ?? Endpoint;
            var req = new HttpRequestMessage(method, "http://127.0.0.1:" + ep.Port + "/" + path);
            req.Headers.Add(DesktopHost.TokenHeader, ep.Token);
            return req;
        }

        /// <summary>Le moteur indiqué par moteur.json répond-il ? (et est-ce bien lui : même numéro de processus)</summary>
        public async Task<bool> PingAsync()
        {
            var ep = EngineEndpoint.Read();
            if (ep == null || ep.Port <= 0 || string.IsNullOrEmpty(ep.Token)) return false;
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                using (var resp = await http.SendAsync(Request(HttpMethod.Get, "desktop/ping", ep), cts.Token))
                {
                    if (!resp.IsSuccessStatusCode) return false;
                    using (var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token)))
                    {
                        if (doc.RootElement.GetProperty("pid").GetInt32() != ep.Pid) return false;
                    }
                }
                Endpoint = ep;
                return true;
            }
            catch { return false; }
        }

        /// <summary>Nombre de serveurs qui tournent (-1 si le moteur ne répond pas).</summary>
        public async Task<int> RunningCountAsync()
        {
            if (Endpoint == null) return -1;
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                using (var resp = await http.SendAsync(Request(HttpMethod.Get, "desktop/ping"), cts.Token))
                using (var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token)))
                    return doc.RootElement.GetProperty("running").GetInt32();
            }
            catch { return -1; }
        }

        /// <summary>
        /// Trouve le moteur, ou le démarre, et attend qu'il réponde (jusqu'à 90 secondes : un premier démarrage
        /// peut être lent, extensions et serveurs compris).
        /// </summary>
        public async Task<bool> EnsureEngineAsync(Action<string> status, CancellationToken token)
        {
            if (await PingAsync()) return true;
            if (!EngineApp.IsRunning())
            {
                status?.Invoke("Démarrage du launcher…");
                StartEngine();
            }
            else status?.Invoke("Connexion au launcher…");
            var started = DateTime.UtcNow;
            while (DateTime.UtcNow - started < TimeSpan.FromSeconds(90) && !token.IsCancellationRequested)
            {
                await Task.Delay(300, token).ContinueWith(_ => { });
                if (await PingAsync()) return true;
                // Le moteur s'est arrêté pendant son démarrage (erreur notée dans erreurs.log) : inutile d'attendre
                if (!EngineApp.IsRunning() && DateTime.UtcNow - started > TimeSpan.FromSeconds(5)) return false;
            }
            return false;
        }

        public static void StartEngine()
        {
            string args = "--moteur";
#if DEBUG
            // Lancé depuis Visual Studio : le moteur suit la fenêtre (arrêt du débogage = arrêt propre du moteur),
            // sinon il garderait les fichiers du programme ouverts et la compilation suivante échouerait.
            args += " --suivre " + Environment.ProcessId;
#endif
            Process.Start(new ProcessStartInfo(Environment.ProcessPath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            });
        }

        /// <summary>
        /// Écoute les événements du moteur jusqu'à ce que la liaison soit coupée. Le moteur envoie un signe de vie
        /// toutes les 15 secondes : sans nouvelles pendant 40 secondes, la liaison est considérée comme coupée.
        /// </summary>
        public async Task ListenAsync(Func<JsonElement, Task> onEvent, CancellationToken token)
        {
            using (var resp = await http.SendAsync(Request(HttpMethod.Get, "desktop/events?client=" + ClientId), HttpCompletionOption.ResponseHeadersRead, token))
            {
                resp.EnsureSuccessStatusCode();
                using (var stream = await resp.Content.ReadAsStreamAsync(token))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    while (!token.IsCancellationRequested)
                    {
                        using (var silence = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            silence.CancelAfter(TimeSpan.FromSeconds(40));
                            string line = await reader.ReadLineAsync(silence.Token);
                            if (line == null) return;
                            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                            JsonElement e;
                            using (var doc = JsonDocument.Parse(line.Substring(6))) e = doc.RootElement.Clone();
                            await onEvent(e);
                        }
                    }
                }
            }
        }

        public async Task ReplyAsync(string id, string value)
        {
            try
            {
                var req = Request(HttpMethod.Post, "desktop/reply/" + id);
                req.Content = new StringContent(JsonSerializer.Serialize(new { value }), Encoding.UTF8, "application/json");
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (await http.SendAsync(req, cts.Token)) { }
            }
            catch { }
        }

        public async Task<bool> PostAsync(string path)
        {
            if (Endpoint == null) return false;
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var resp = await http.SendAsync(Request(HttpMethod.Post, path), cts.Token))
                    return resp.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        /// <summary>Le processus du moteur tourne-t-il encore ?</summary>
        public bool EngineAlive()
        {
            if (Endpoint == null) return false;
            try
            {
                using (var p = Process.GetProcessById(Endpoint.Pid)) return !p.HasExited;
            }
            catch { return false; }
        }
    }
}
