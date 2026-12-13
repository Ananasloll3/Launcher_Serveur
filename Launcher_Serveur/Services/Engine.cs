using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Le moteur du launcher : serveurs, accès à distance, interface web, bot Discord, tunnel, sauvegardes, extensions…
    /// Il tourne sans fenêtre (processus « moteur ») : fermer la fenêtre du launcher, ou qu'elle plante, n'arrête rien.
    /// La fenêtre ne fait qu'afficher l'interface, servie par le moteur.
    /// </summary>
    public sealed class Engine : IDisposable
    {
        public AppSettings App { get; }
        public ProfileManager Profiles { get; }
        public ServerManager Manager { get; }
        public RemoteStore Store { get; }
        public LocalServerHost Local { get; }
        public AlertMonitor Alerts { get; }
        public ExtensionManager Extensions { get; }
        public ExtensionCatalog Catalog { get; }
        public OffsiteBackupService Offsite { get; }
        public RemoteHost Remote { get; }
        public TemplateManager Templates { get; }
        public ServerPack Packs { get; }
        public WebInterface Web { get; }
        public Core.Net.WebCertificateService Certificates { get; }
        public Core.Discord.DiscordBot Discord { get; }
        public Core.Net.TunnelService Tunnels { get; }
        public UpdateService Updates { get; }
        public NotificationService Notifications { get; }

        private bool disposed;

        public Engine()
        {
            App = AppSettings.Load();
            Tr.Current = App.UiLanguage;
            Profiles = new ProfileManager();
            Profiles.Load();
            Manager = new ServerManager(App, Profiles);
            Store = RemoteStore.Load();
            Local = new LocalServerHost(Manager, Store);
            Alerts = new AlertMonitor(Manager, App);
            Local.Alerts = Alerts;
            // Extensions (pont Bedrock, carte du monde…) : chargées avant le démarrage automatique des serveurs
            Extensions = new ExtensionManager(App, Manager, false) { Alerts = Alerts };
            Extensions.LoadAll();
            Catalog = new ExtensionCatalog(App);
            Offsite = new OffsiteBackupService(App, Manager);
            Offsite.Failed += (dest, server, message) => Alerts.RaiseExternal(server, "offsite-" + dest.Id, "warning",
                "Copie de sauvegarde ratée", "La sauvegarde de « " + server + " » n'a pas pu être copiée vers « " + dest.Name + " » : " + message);
            Remote = new RemoteHost(App, Store, Local);
            Templates = new TemplateManager(Manager);
            Packs = new ServerPack(Manager, Templates);
            Web = new WebInterface(App, Local, Remote, Store, Templates, Offsite);
            // Vrai certificat HTTPS de l'interface web (facultatif, Let's Encrypt)
            Certificates = new Core.Net.WebCertificateService(App);
            Web.Certificates = Certificates;
            Discord = new Core.Discord.DiscordBot(App, Remote, Local);
            Tunnels = new Core.Net.TunnelService(App, Manager);
            Tunnels.Changed += () => Local.Touch(null);
            Updates = new UpdateService(App);
            Notifications = new NotificationService(App, Local);
        }

        /// <summary>Services communs à toutes les façons d'afficher l'interface complète.</summary>
        public void AddServices(IServiceCollection s)
        {
            s.AddSingleton(this);
            s.AddSingleton(App);
            s.AddSingleton(Profiles);
            s.AddSingleton(Manager);
            s.AddSingleton(Store);
            s.AddSingleton(Local);
            s.AddSingleton(Remote);
            s.AddSingleton(Notifications);
            s.AddSingleton(Updates);
            s.AddSingleton(Templates);
            s.AddSingleton(Packs);
            s.AddSingleton(Web);
            s.AddSingleton(Certificates);
            s.AddSingleton(Offsite);
            s.AddSingleton(Discord);
            s.AddSingleton(Tunnels);
            s.AddSingleton(Extensions);
            s.AddSingleton(Catalog);
            s.AddScoped<Launcher_Serveur.Sdk.IExtensionUi, ExtensionUi>();
        }

        /// <summary>
        /// Démarre tout : serveurs (reprise en main de ceux restés en route, démarrage automatique), interface web,
        /// bot Discord, tunnel, certificat, accès à distance. Un problème (port déjà pris…) devient une alerte dans l'interface.
        /// </summary>
        public void Start()
        {
            Manager.Scan();
            Manager.StartTimers();
            Manager.ResumeLeftovers();
            Manager.AutoStart();
            JavaLocator.GetAllAsyncWarmup();
            // Recherche discrète d'une nouvelle version, 5 secondes après le démarrage
            Task.Delay(5000).ContinueWith(t => Updates.CheckAsync(true));
            if (App.WebEnabled)
            {
                Web.StartAsync(App.WebPort).ContinueWith(t =>
                {
                    if (!t.Result) Warn("web", "Interface web", "L'interface web n'a pas pu démarrer : " + Web.LastError);
                });
            }
            if (App.DiscordBotEnabled) Discord.Restart();
            // Tunnel : seulement si l'utilisateur l'a activé sur au moins un serveur
            Tunnels.StartIfNeeded();
            Certificates.Start();
            if (App.RemoteEnabled && !Remote.Start(App.RemotePort))
                Warn("remote", "Accès à distance", "L'accès à distance n'a pas pu démarrer : " + Remote.LastError);
        }

        private void Warn(string key, string title, string message)
        {
            try { Alerts.RaiseExternal(null, "engine-" + key, "warning", title, message); } catch { }
        }

        /// <summary>Nombre de serveurs dont le processus tourne.</summary>
        public int RunningCount { get { return Manager.Servers.Count(s => s.IsProcessAlive); } }

        /// <summary>Arrête proprement tous les serveurs. Retourne true s'ils se sont tous arrêtés à temps.</summary>
        public async Task<bool> StopAllServersAsync()
        {
            var running = Manager.Servers.Where(s => s.IsProcessAlive).ToList();
            if (running.Count == 0) return true;
            foreach (var s in running) { try { s.Stop(); } catch { } }
            DateTime deadline = DateTime.Now.AddSeconds(running.Max(s => s.Profile.StopTimeoutSeconds) + 15);
            while (Manager.Servers.Any(s => s.IsProcessAlive) && DateTime.Now < deadline) await Task.Delay(500);
            return !Manager.Servers.Any(s => s.IsProcessAlive);
        }

        /// <summary>Tout ferme (les serveurs doivent déjà être arrêtés). Une mise à jour téléchargée s'installe à la sortie.</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { Updates.ApplyOnExit(); } catch { }
            try { Alerts.Dispose(); } catch { }
            try { Web.StopAsync().Wait(3000); } catch { }
            try { Discord.Dispose(); } catch { }
            try { Tunnels.Dispose(); } catch { }
            try { Certificates.Dispose(); } catch { }
            try { Remote.Stop(); } catch { }
            try { Manager.Dispose(); } catch { }
            try { Extensions.StopAll(); } catch { }
        }
    }
}
