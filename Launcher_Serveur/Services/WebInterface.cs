using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Interface web : le launcher sert un site (HTTPS) utilisable depuis n'importe quel navigateur ou téléphone.
    /// Connexion avec un code d'accès (le même que l'accès à distance) ; mêmes rôles, mêmes vérifications, même journal.
    /// </summary>
    public class WebInterface
    {
        public const int DefaultPort = 27580;

        private readonly AppSettings app;
        private readonly LocalServerHost local;
        private readonly RemoteHost remote;
        private readonly RemoteStore store;
        private readonly TemplateManager templates;
        private readonly OffsiteBackupService offsite;
        private WebApplication web;

        public WebSessions Sessions { get; private set; }
        public bool IsRunning { get { return web != null; } }
        public int Port { get; private set; }
        public string LastError { get; private set; }

        public event Action StateChanged;

        // ───────── Version sans écran (Linux) ─────────

        /// <summary>Vrai certificat HTTPS (facultatif).</summary>
        public Core.Net.WebCertificateService Certificates { get; set; }

        /// <summary>Adresse internet avec un vrai certificat (ex : monserveur.duckdns.org), sinon null.</summary>
        public string PublicDomain { get { return Certificates?.ActiveDomain; } }

        /// <summary>Le propriétaire a l'interface complète dans son navigateur (version sans écran).</summary>
        public bool FullUi { get; set; }
        /// <summary>Services en plus pour l'interface complète (version sans écran).</summary>
        public static Action<IServiceCollection> ExtraServices;
        /// <summary>Fichiers de l'interface (CSS, JS) intégrés à l'exécutable, au lieu des fichiers publiés à côté.</summary>
        public static Microsoft.Extensions.FileProviders.IFileProvider EmbeddedAssets;
        /// <summary>Fichiers à télécharger depuis le navigateur (exports…), valables quelques minutes.</summary>
        public Downloads Downloads { get; } = new Downloads();

        public WebInterface(AppSettings app, LocalServerHost local, RemoteHost remote, RemoteStore store, TemplateManager templates, OffsiteBackupService offsite)
        {
            this.offsite = offsite;
            this.app = app;
            this.local = local;
            this.remote = remote;
            this.store = store;
            this.templates = templates;
            Sessions = new WebSessions { NeedsTwoFactor = u => TwoFactor.Required(u, app) };
        }

        public async Task<bool> StartAsync(int port)
        {
            await StopAsync();
            try
            {
                var cert = RemoteCertificate.LoadOrCreate();
                string appName = Assembly.GetEntryAssembly()?.GetName().Name ?? "Launcher_Serveur";
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
                {
                    ContentRootPath = AppContext.BaseDirectory,
                    ApplicationName = appName,
                    EnvironmentName = Environments.Production,
                });
                builder.Logging.ClearProviders();
                // Diagnostic : variable d'environnement LAUNCHER_WEB_DEBUG=1
                bool debug = Environment.GetEnvironmentVariable("LAUNCHER_WEB_DEBUG") == "1";
                if (debug) builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Information);
                // Lancé depuis Visual Studio : fichiers (CSS, JS) lus depuis le projet ; sans effet dans la version publiée
                builder.WebHost.UseStaticWebAssets();
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.AddServerHeader = false;
                    // Le vrai certificat (Let's Encrypt) quand on passe par son domaine, sinon celui du launcher.
                    // Choisi à chaque connexion : un renouvellement est pris en compte sans redémarrer.
                    k.ListenAnyIP(port, l => l.UseHttps(o => o.ServerCertificateSelector = (ctx, name) =>
                    {
                        var real = Certificates?.Current;
                        if (real != null && name != null && string.Equals(name, Certificates.ActiveDomain, StringComparison.OrdinalIgnoreCase)) return real;
                        return cert;
                    }));
                });

                var s = builder.Services;
                s.AddRazorComponents().AddInteractiveServerComponents(o => o.DetailedErrors = debug)
                    .AddHubOptions(o => o.MaximumReceiveMessageSize = 4 * 1024 * 1024);
                // Moteur partagé avec la fenêtre du launcher
                s.AddSingleton(app);
                s.AddSingleton(local);
                s.AddSingleton(remote);
                s.AddSingleton(store);
                s.AddSingleton(templates);
                s.AddSingleton(offsite);
                s.AddSingleton(new ServerPack(local.Manager, templates));
                s.AddSingleton(this);
                // Propre à chaque navigateur
                s.AddScoped(_ => AppState.ForWeb());
                s.AddScoped<NativeService, WebNativeService>();
                s.AddScoped<DialogService>();
                s.AddScoped<ToastService>();
                s.AddScoped<ShortcutService>();
                ExtraServices?.Invoke(s);

                var w = builder.Build();
                w.Use(async (ctx, next) =>
                {
                    var h = ctx.Response.Headers;
                    h["X-Frame-Options"] = "DENY";
                    h["X-Content-Type-Options"] = "nosniff";
                    h["Referrer-Policy"] = "no-referrer";
                    await next();
                });
                w.UseAntiforgery();
                if (EmbeddedAssets != null) w.UseStaticFiles(new StaticFileOptions { FileProvider = EmbeddedAssets });
                else w.MapStaticAssets();
                // Traductions de l'interface (publiques : ce sont les textes du launcher)
                w.MapGet("/i18n/{lang}.json", (string lang) => Results.Content(Core.Platform.Tr.JsonFor(Core.Platform.Tr.Normalize(lang)), "application/json; charset=utf-8"));
                // Téléchargement d'un fichier préparé par le launcher (lien secret et imprévisible, valable 10 minutes ;
                // utilisable plusieurs fois pendant ce temps pour qu'un téléchargement coupé puisse reprendre)
                w.MapGet("/download/{token}", (string token) =>
                {
                    var file = Downloads.Take(token);
                    if (file == null) return Results.NotFound();
                    return Results.File(file.Value.Key, "application/octet-stream", file.Value.Value, enableRangeProcessing: true);
                });
                w.MapRazorComponents<Components.Web.WebRoot>().AddInteractiveServerRenderMode();

                await w.StartAsync();
                web = w;
                Port = port;
                LastError = null;
                remote.Log("Interface web activée sur le port " + port + ".");
                Raise();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex is System.IO.IOException || ex.InnerException is System.Net.Sockets.SocketException
                    ? "le port " + port + " est déjà utilisé par un autre programme."
                    : ex.Message;
                web = null;
                Raise();
                return false;
            }
        }

        public async Task StopAsync()
        {
            var w = web;
            web = null;
            if (w == null) return;
            try { await w.StopAsync(TimeSpan.FromSeconds(3)); } catch { }
            try { await w.DisposeAsync(); } catch { }
            remote.Log("Interface web désactivée.");
            Raise();
        }

        private void Raise()
        {
            var h = StateChanged;
            if (h != null) { try { h(); } catch { } }
        }

        public string Url(string host)
        {
            if (host != null && host.Contains(":") && !host.StartsWith("[", StringComparison.Ordinal)) host = "[" + host + "]";
            return "https://" + host + ":" + (IsRunning ? Port : app.WebPort) + "/";
        }

        /// <summary>
        /// Lien personnel du propriétaire (rôle Propriétaire). Chaque nouveau lien remplace le précédent :
        /// les navigateurs déjà connectés avec l'ancien sont déconnectés.
        /// </summary>
        public string CreateOwnerLink(string host)
        {
            const string name = "Moi (interface web)";
            var user = store.Snapshot().FirstOrDefault(u => u.Name == name && u.RoleValue == RemoteRole.Owner);
            string token;
            if (user == null)
            {
                user = new RemoteUser { Name = name, Role = RemoteRole.Owner.ToString(), AllServers = true };
                token = store.AddUser(user);
            }
            else token = store.RegenerateToken(user.Id);
            remote.Log("Nouveau lien personnel pour l'interface web créé (l'ancien ne marche plus).");
            return LinkFor(host, token);
        }

        public string LinkFor(string host, string token)
        {
            return Url(host) + "#c=" + Uri.EscapeDataString(token);
        }
    }

    /// <summary>Liens de téléchargement secrets et temporaires (10 minutes) vers des fichiers du launcher.</summary>
    public class Downloads
    {
        private readonly Dictionary<string, Tuple<string, string, DateTime>> files = new Dictionary<string, Tuple<string, string, DateTime>>();

        /// <summary>Retourne l'adresse (relative) à ouvrir dans le navigateur.</summary>
        public string Add(string path, string name = null)
        {
            var bytes = new byte[24];
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
            string token = Convert.ToHexString(bytes).ToLowerInvariant();
            lock (files)
            {
                foreach (var old in files.Where(f => f.Value.Item3 < DateTime.UtcNow).Select(f => f.Key).ToList()) files.Remove(old);
                files[token] = Tuple.Create(path, name ?? System.IO.Path.GetFileName(path), DateTime.UtcNow.AddMinutes(10));
            }
            return "download/" + token;
        }

        /// <summary>Chemin et nom du fichier, ou null si le lien est inconnu ou expiré.</summary>
        public KeyValuePair<string, string>? Take(string token)
        {
            lock (files)
            {
                Tuple<string, string, DateTime> f;
                if (token == null || !files.TryGetValue(token, out f) || f.Item3 < DateTime.UtcNow || !System.IO.File.Exists(f.Item1)) return null;
                return new KeyValuePair<string, string>(f.Item1, f.Item2);
            }
        }
    }
}
