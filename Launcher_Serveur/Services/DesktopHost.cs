using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Launcher_Serveur.Services
{
    /// <summary>Ce que la fenêtre du launcher lit pour trouver le moteur (fichier moteur.json, dans les données du launcher).</summary>
    public class EngineEndpoint
    {
        public int Port { get; set; }
        public string Token { get; set; }
        public int Pid { get; set; }
        public string Version { get; set; }

        public static string FilePath { get { return Path.Combine(AppSettings.AppDataFolder, "moteur.json"); } }

        public static EngineEndpoint Read()
        {
            try { return Json.Load<EngineEndpoint>(FilePath); } catch { return null; }
        }
    }

    /// <summary>Fenêtre à laquelle appartient une session de l'interface (pour ses boîtes de dialogue).</summary>
    public class DesktopSession
    {
        public string ClientId { get; set; }
    }

    /// <summary>
    /// Interface du launcher servie par le moteur, pour la fenêtre du launcher sur ce PC.
    /// N'écoute que sur 127.0.0.1, et n'accepte que la fenêtre qui connaît le jeton (lu dans moteur.json,
    /// un fichier que seul l'utilisateur peut lire). La fenêtre reçoit aussi un flux d'événements :
    /// bulles de notification, demandes de boîtes de dialogue Windows (choisir un dossier…), fermeture.
    /// </summary>
    public sealed class DesktopHost
    {
        public const string CookieName = "launcher_session";
        public const string TokenHeader = "X-Launcher-Token";

        private sealed class Client
        {
            public string Id;
            public DateTime Since;
            public readonly Channel<string> Out = Channel.CreateUnbounded<string>();
            public readonly CancellationTokenSource Gone = new CancellationTokenSource();
        }

        private readonly Engine engine;
        private readonly ConcurrentDictionary<string, Client> clients = new ConcurrentDictionary<string, Client>();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement?>> pending = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement?>>();
        private WebApplication web;
        private ConnectionManager connections;

        public static DesktopHost Current { get; private set; }
        public int Port { get; private set; }
        public string Token { get; private set; }
        public string Url { get { return "http://127.0.0.1:" + Port + "/"; } }

        /// <summary>La fenêtre demande de quitter complètement le launcher (les serveurs sont arrêtés proprement).</summary>
        public event Action QuitRequested;

        /// <summary>Quitter complètement (demandé depuis l'interface).</summary>
        public void RequestQuit() { SafeEvents.Raise(QuitRequested); }

        public DesktopHost(Engine engine)
        {
            this.engine = engine;
            engine.Notifications.Popup += p => Broadcast(new { type = "notify", title = p.Title, message = p.Message, level = p.Level });
        }

        public int ClientCount { get { return clients.Count; } }

        public async Task StartAsync(int port = 0)
        {
            Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            bool debug = Environment.GetEnvironmentVariable("LAUNCHER_WEB_DEBUG") == "1";
            string appName = Assembly.GetEntryAssembly()?.GetName().Name ?? "Launcher_Serveur";
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = appName,
                EnvironmentName = Environments.Production,
            });
            builder.Logging.ClearProviders();
            if (debug) builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Information);
            builder.WebHost.UseStaticWebAssets();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                // Uniquement sur ce PC : rien n'est joignable depuis le réseau
                k.Listen(IPAddress.Loopback, port);
            });

            var s = builder.Services;
            s.AddRazorComponents().AddInteractiveServerComponents(o =>
            {
                o.DetailedErrors = debug;
                // La fenêtre peut rester cachée un moment : la session est gardée pour la retrouver telle quelle
                o.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(10);
            }).AddHubOptions(o => o.MaximumReceiveMessageSize = 4 * 1024 * 1024);
            engine.AddServices(s);
            s.AddSingleton(this);
            // Un seul utilisateur (le propriétaire, sur ce PC) : la page affichée est gardée quand la fenêtre est rouverte
            var appState = new AppState(engine.Local);
            s.AddSingleton(appState);
            // Autres machines : connexions gardées par le moteur, reconnexion automatique
            connections = new ConnectionManager(engine.App, appState, engine.Notifications);
            s.AddSingleton(connections);
            // Propre à chaque fenêtre
            s.AddScoped<DesktopSession>();
            s.AddScoped<NativeService, DesktopNativeService>();
            s.AddScoped<DialogService>();
            s.AddScoped<ToastService>();
            s.AddScoped<ShortcutService>();

            var w = builder.Build();
            w.Use(Guard);
            w.UseAntiforgery();
            if (WebInterface.EmbeddedAssets != null) w.UseStaticFiles(new StaticFileOptions { FileProvider = WebInterface.EmbeddedAssets });
            else w.MapStaticAssets();

            w.MapGet("/i18n/{lang}.json", (string lang) => Results.Content(Tr.JsonFor(Tr.Normalize(lang)), "application/json; charset=utf-8"));
            w.MapGet("/desktop/ping", () => Results.Json(new
            {
                pid = Environment.ProcessId,
                version = UpdateService.CurrentVersion,
                running = engine.RunningCount,
                windows = clients.Count,
            }));
            w.MapGet("/desktop/events", Events);
            w.MapPost("/desktop/reply/{id}", async (string id, HttpRequest req) =>
            {
                JsonElement? value = null;
                try
                {
                    using (var doc = await JsonDocument.ParseAsync(req.Body))
                        value = doc.RootElement.Clone();
                }
                catch { }
                TaskCompletionSource<JsonElement?> tcs;
                if (pending.TryRemove(id, out tcs)) tcs.TrySetResult(value);
                return Results.Ok();
            });
            w.MapPost("/desktop/stop-all", () =>
            {
                foreach (var srv in engine.Manager.Servers.Where(x => x.IsProcessAlive)) { try { srv.Stop(); } catch { } }
                return Results.Ok();
            });
            w.MapPost("/desktop/quit", () =>
            {
                SafeEvents.Raise(QuitRequested);
                return Results.Accepted();
            });
            w.MapRazorComponents<Components.Desktop.DesktopRoot>().AddInteractiveServerRenderMode();

            await w.StartAsync();
            web = w;
            connections.StartAuto();
            var addresses = w.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>();
            Port = new Uri(addresses.Addresses.First()).Port;
            Current = this;

            Json.Save(EngineEndpoint.FilePath, new EngineEndpoint
            {
                Port = Port,
                Token = Token,
                Pid = Environment.ProcessId,
                Version = UpdateService.CurrentVersion,
            });
            Os.MakePrivate(EngineEndpoint.FilePath);
        }

        // ───────── Sécurité ─────────

        private async Task Guard(HttpContext ctx, Func<Task> next)
        {
            var h = ctx.Response.Headers;
            h["X-Frame-Options"] = "DENY";
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h["Cache-Control"] = "no-store";

            // Seulement par 127.0.0.1 ou localhost (une page web ne peut pas se faire passer pour le launcher via un faux nom de domaine)
            string host = ctx.Request.Host.Host;
            if (host != "127.0.0.1" && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) { ctx.Response.StatusCode = 403; return; }
            // Une page d'un autre site ne peut rien demander au moteur
            string origin = ctx.Request.Headers.Origin;
            if (!string.IsNullOrEmpty(origin) && origin != "http://127.0.0.1:" + Port && origin != "http://localhost:" + Port) { ctx.Response.StatusCode = 403; return; }

            string path = ctx.Request.Path.Value ?? "/";
            if (path == "/desktop/login")
            {
                // La fenêtre ouvre /desktop/login?t=JETON&client=ID : on pose le cookie de session, puis on affiche l'interface
                if (!Same(ctx.Request.Query["t"], Token)) { ctx.Response.StatusCode = 403; return; }
                ctx.Response.Cookies.Append(CookieName, Token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true });
                string client = ctx.Request.Query["client"];
                ctx.Response.Redirect("/" + (string.IsNullOrEmpty(client) ? "" : "?client=" + Uri.EscapeDataString(client)));
                return;
            }
            bool ok = path.StartsWith("/desktop/", StringComparison.Ordinal)
                ? Same(ctx.Request.Headers[TokenHeader], Token)
                : Same(ctx.Request.Cookies[CookieName], Token);
            if (!ok) { ctx.Response.StatusCode = 403; return; }
            await next();
        }

        private static bool Same(string a, string b)
        {
            if (a == null || b == null) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        }

        // ───────── Flux d'événements vers les fenêtres ─────────

        private async Task Events(HttpContext ctx)
        {
            string id = ctx.Request.Query["client"];
            if (string.IsNullOrWhiteSpace(id)) { ctx.Response.StatusCode = 400; return; }
            var c = new Client { Id = id, Since = DateTime.UtcNow };
            Client old;
            if (clients.TryRemove(id, out old)) old.Gone.Cancel();
            clients[id] = c;

            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache";
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, c.Gone.Token);
            try
            {
                await Write(ctx, JsonSerializer.Serialize(new { type = "hello", pid = Environment.ProcessId }), stop.Token);
                while (!stop.IsCancellationRequested)
                {
                    // Un petit signe de vie toutes les 15 secondes, pour que la fenêtre sache que le moteur répond
                    var wait = c.Out.Reader.WaitToReadAsync(stop.Token).AsTask();
                    var done = await Task.WhenAny(wait, Task.Delay(15000, stop.Token));
                    if (done != wait) { await ctx.Response.WriteAsync(": ping\n\n", stop.Token); await ctx.Response.Body.FlushAsync(stop.Token); continue; }
                    if (!await wait) break;
                    string msg;
                    while (c.Out.Reader.TryRead(out msg)) await Write(ctx, msg, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally
            {
                Client current;
                if (clients.TryGetValue(id, out current) && current == c) clients.TryRemove(id, out current);
            }
        }

        private static async Task Write(HttpContext ctx, string json, CancellationToken token)
        {
            await ctx.Response.WriteAsync("data: " + json + "\n\n", token);
            await ctx.Response.Body.FlushAsync(token);
        }

        /// <summary>Envoie un événement à toutes les fenêtres.</summary>
        public void Broadcast(object message)
        {
            string json = JsonSerializer.Serialize(message);
            foreach (var c in clients.Values) c.Out.Writer.TryWrite(json);
        }

        private Client Find(string clientId)
        {
            Client c;
            if (clientId != null && clients.TryGetValue(clientId, out c)) return c;
            // Session ouverte sans fenêtre connue : la dernière fenêtre connectée
            return clients.Values.OrderByDescending(x => x.Since).FirstOrDefault();
        }

        /// <summary>Demande quelque chose à une fenêtre sans attendre de réponse (copier, ouvrir un dossier…).</summary>
        public bool Tell(string clientId, string op, object args)
        {
            var c = Find(clientId);
            if (c == null) return false;
            return c.Out.Writer.TryWrite(JsonSerializer.Serialize(new { type = "native", id = (string)null, op, args }));
        }

        /// <summary>
        /// Demande quelque chose à une fenêtre et attend sa réponse (une boîte de dialogue Windows : ça peut prendre du temps).
        /// Retourne null si la fenêtre n'est pas là ou se ferme entre-temps.
        /// </summary>
        public async Task<JsonElement?> AskAsync(string clientId, string op, object args)
        {
            var c = Find(clientId);
            if (c == null) return null;
            string id = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = tcs;
            using (c.Gone.Token.Register(() => tcs.TrySetResult(null)))
            {
                if (!c.Out.Writer.TryWrite(JsonSerializer.Serialize(new { type = "native", id, op, args }))) { pending.TryRemove(id, out tcs); return null; }
                // Fenêtre fermée sans répondre : on n'attend pas indéfiniment
                var done = await Task.WhenAny(tcs.Task, WaitGone(c)).ConfigureAwait(false);
                pending.TryRemove(id, out _);
                return done == tcs.Task ? tcs.Task.Result : null;
            }
        }

        private async Task WaitGone(Client c)
        {
            while (!c.Gone.IsCancellationRequested)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                Client current;
                if (!clients.TryGetValue(c.Id, out current) || current != c) return;
            }
        }

        /// <summary>Ferme toutes les fenêtres (avant une mise à jour ou quand le launcher quitte) et attend qu'elles soient parties.</summary>
        public async Task CloseClientsAsync(TimeSpan wait)
        {
            Broadcast(new { type = "exit" });
            var deadline = DateTime.UtcNow + wait;
            while (clients.Count > 0 && DateTime.UtcNow < deadline) await Task.Delay(100);
        }

        public async Task StopAsync()
        {
            var w = web;
            web = null;
            if (connections != null) connections.Dispose();
            if (Current == this) Current = null;
            foreach (var c in clients.Values) c.Gone.Cancel();
            // Le fichier n'est retiré que s'il est encore le nôtre (un nouveau moteur a pu démarrer entre-temps)
            try { if (EngineEndpoint.Read()?.Pid == Environment.ProcessId) File.Delete(EngineEndpoint.FilePath); } catch { }
            if (w == null) return;
            try { await w.StopAsync(TimeSpan.FromSeconds(3)); } catch { }
            try { await w.DisposeAsync(); } catch { }
        }
    }
}
