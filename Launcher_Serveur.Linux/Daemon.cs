using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher_Serveur.Linux
{
    /// <summary>
    /// Le launcher sans écran : même moteur que la version Windows (serveurs, sauvegardes, accès à distance,
    /// bot Discord, tunnel), avec l'interface complète dans un navigateur et une commande « lsrv » pour le terminal.
    /// </summary>
    public class Daemon
    {
        public AppSettings App { get; private set; }
        public ServerManager Manager { get; private set; }
        public LocalServerHost Local { get; private set; }
        public RemoteHost Remote { get; private set; }
        public WebInterface Web { get; private set; }
        public RemoteStore Store { get; private set; }
        public WebCertificateService Certificates { get; private set; }
        public ExtensionManager Extensions { get; private set; }
        public ExtensionCatalog Catalog { get; private set; }

        private AlertMonitor alerts;
        private OffsiteBackupService offsite;
        private Core.Discord.DiscordBot discord;
        private TunnelService tunnels;
        private UpdateService updates;
        private ControlServer control;
        private readonly ManualResetEventSlim exit = new ManualResetEventSlim();

        /// <summary>Lance tout et attend l'arrêt (Ctrl+C, « lsrv down », systemd). Retourne le code de sortie.</summary>
        public int Run()
        {
            if (ControlClient.IsDaemonRunning())
            {
                Out.Error("lsrv est déjà en marche. Tape « lsrv » pour voir l'état, ou « lsrv down » pour l'arrêter.");
                return 1;
            }
            // Erreurs imprévues : notées dans $LSRV_HOME/erreurs.log
            ErrorLog.InstallGlobalHandlers();

            System.IO.Directory.CreateDirectory(AppSettings.AppDataFolder);
            Os.MakePrivate(AppSettings.AppDataFolder);

            // Fichiers envoyés ou exportés depuis le navigateur, oubliés depuis plus d'un jour
            foreach (string temp in new[] { "imports", "exports" })
            {
                var dir = new System.IO.DirectoryInfo(System.IO.Path.Combine(AppSettings.AppDataFolder, temp));
                if (!dir.Exists) continue;
                foreach (var f in dir.GetFiles()) if (f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) { try { f.Delete(); } catch { } }
            }

            App = AppSettings.Load();
            Tr.Current = App.UiLanguage;
            bool firstRun = !System.IO.File.Exists(AppSettings.FilePath);
            if (string.IsNullOrWhiteSpace(App.RootFolder))
            {
                // Premier lancement : un dossier « servers » à côté des données, prêt à l'emploi
                App.RootFolder = System.IO.Path.Combine(AppSettings.AppDataFolder, "servers");
                System.IO.Directory.CreateDirectory(App.RootFolder);
            }
            App.WebEnabled = true;
            if (App.WebPort <= 0) App.WebPort = WebInterface.DefaultPort;
            App.Save();

            var profiles = new ProfileManager();
            profiles.Load();
            Manager = new ServerManager(App, profiles);
            Store = RemoteStore.Load();
            Local = new LocalServerHost(Manager, Store);
            alerts = new AlertMonitor(Manager, App);
            Local.Alerts = alerts;
            // Extensions : chargées avant le démarrage automatique des serveurs
            Extensions = new ExtensionManager(App, Manager, true) { Alerts = alerts };
            Extensions.LoadAll();
            Catalog = new ExtensionCatalog(App);
            offsite = new OffsiteBackupService(App, Manager);
            offsite.Failed += (dest, server, message) => alerts.RaiseExternal(server, "offsite-" + dest.Id, "warning",
                "Copie de sauvegarde ratée", "La sauvegarde de « " + server + " » n'a pas pu être copiée vers « " + dest.Name + " » : " + message);
            Remote = new RemoteHost(App, Store, Local);
            var templates = new TemplateManager(Manager);
            Web = new WebInterface(App, Local, Remote, Store, templates, offsite) { FullUi = true };
            TestOverrides();
            Certificates = new WebCertificateService(App);
            Web.Certificates = Certificates;
            discord = new Core.Discord.DiscordBot(App, Remote, Local);
            tunnels = new TunnelService(App, Manager);
            tunnels.Changed += () => Local.Touch(null);
            updates = new UpdateService(App);

            // Services de l'interface complète (le reste est déjà fourni par l'interface web)
            WebInterface.EmbeddedAssets = new Microsoft.Extensions.FileProviders.EmbeddedFileProvider(typeof(Daemon).Assembly, "lsrv.web");
            WebInterface.ExtraServices = s =>
            {
                s.AddSingleton(profiles);
                s.AddSingleton(Manager);
                s.AddSingleton(updates);
                s.AddSingleton(tunnels);
                s.AddSingleton(discord);
                s.AddSingleton(Certificates);
                s.AddSingleton(Extensions);
                s.AddSingleton(Catalog);
                s.AddScoped<Launcher_Serveur.Sdk.IExtensionUi, ExtensionUi>();
                s.AddScoped<Services.NativeService, BrowserNativeService>();
            };

            Manager.Scan();
            Manager.StartTimers();

            if (!Web.StartAsync(App.WebPort).GetAwaiter().GetResult())
            {
                Out.Error("L'interface web n'a pas pu démarrer : " + Web.LastError);
                Out.Hint("Change le port avec « lsrv port <numéro> », puis relance.");
                Manager.Dispose();
                return 1;
            }

            control = new ControlServer(this);
            try { control.Start(); }
            catch (Exception ex) { Out.Warn("Les commandes « lsrv » ne pourront pas joindre le launcher : " + ex.Message); }

            Manager.AutoStart();
            JavaLocator.GetAllAsyncWarmup();
            if (App.DiscordBotEnabled) discord.Restart();
            tunnels.StartIfNeeded();
            Certificates.Start();
            if (App.RemoteEnabled && !Remote.Start(App.RemotePort))
                Out.Warn("L'accès à distance n'a pas pu démarrer : " + Remote.LastError);

            Out.Ok("lsrv est en marche (version " + UpdateService.CurrentVersion + ").");
            Out.Line("  Serveurs : " + App.RootFolder + " (" + Manager.Servers.Count + ")");
            Out.Line("  Données  : " + AppSettings.AppDataFolder);
            var loaded = Extensions.Installed.Where(e => e.Loaded).Select(e => e.Manifest.Name).ToList();
            if (loaded.Count > 0) Out.Line("  Extensions : " + string.Join(", ", loaded));
            foreach (var e in Extensions.Installed.Where(e => e.Error != null)) Out.Warn("Extension « " + e.Manifest.Name + " » : " + e.Error);
            Out.Line("  Interface web : " + Addresses.MainUrl(Web));
            if (Certificates.ActiveDomain != null) Out.Line("  Certificat    : Let's Encrypt, jusqu'au " + Certificates.Current.NotAfter.ToString("dd/MM/yyyy"));
            bool hasOwnerLink = Store.Snapshot().Any(u => u.RoleValue == RemoteRole.Owner);
            // Le lien n'est affiché que dans un terminal : jamais dans un journal (systemd), qui peut être lu par d'autres
            if ((firstRun || !hasOwnerLink) && !Console.IsOutputRedirected)
            {
                Out.Line("");
                Out.Line("Ton lien personnel (il donne tous les droits, ne le partage pas) :");
                Commands.PrintLink(Web.CreateOwnerLink(Addresses.MainHost(Web)), true, Web.PublicDomain != null);
            }
            else Out.Hint("Pour ouvrir l'interface depuis un autre appareil : « lsrv link ».");
            Out.Line("");
            Out.Line("Ctrl+C pour arrêter (les serveurs sont arrêtés proprement).");

            using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal))
            using (PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal))
            using (PosixSignalRegistration.Create(PosixSignal.SIGQUIT, OnSignal))
            {
                exit.Wait();
            }
            Shutdown();
            return 0;
        }

        /// <summary>Tests uniquement : autre serveur Let's Encrypt (Pebble), autre adresse DuckDNS…</summary>
        private static void TestOverrides()
        {
            string v = Environment.GetEnvironmentVariable("LSRV_ACME_DIRECTORY");
            if (!string.IsNullOrEmpty(v)) WebCertificateService.AcmeDirectory = v;
            if (Environment.GetEnvironmentVariable("LSRV_ACME_INSECURE") == "1")
                WebCertificateService.AcmeHandler = new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (a, b, c, d) => true };
            v = Environment.GetEnvironmentVariable("LSRV_DUCKDNS_API");
            if (!string.IsNullOrEmpty(v)) WebCertificateService.DuckDnsApi = v;
            int n;
            if (int.TryParse(Environment.GetEnvironmentVariable("LSRV_ACME_HTTP_PORT"), out n)) WebCertificateService.HttpChallengePort = n;
            if (int.TryParse(Environment.GetEnvironmentVariable("LSRV_DNS_WAIT"), out n)) WebCertificateService.DnsWaitSeconds = n;
            v = Environment.GetEnvironmentVariable("LSRV_GITHUB_API");
            if (!string.IsNullOrEmpty(v)) ExtensionCatalog.GitHubApi = v;
        }

        private void OnSignal(PosixSignalContext ctx)
        {
            ctx.Cancel = true;
            RequestExit();
        }

        public void RequestExit() { exit.Set(); }

        private bool stopping;

        private void Shutdown()
        {
            if (stopping) return;
            stopping = true;
            Out.Line("");
            var running = Manager.Servers.Where(s => s.IsProcessAlive).ToList();
            if (running.Count > 0)
            {
                Out.Line("Arrêt de " + running.Count + " serveur" + (running.Count > 1 ? "s" : "") + "…");
                foreach (var s in running) { try { s.Stop(); } catch { } }
                // Les serveurs ont le temps de sauvegarder le monde ; au-delà, ils sont arrêtés de force
                var limit = DateTime.UtcNow.AddSeconds(75);
                while (DateTime.UtcNow < limit && Manager.Servers.Any(s => s.IsProcessAlive)) Thread.Sleep(250);
                foreach (var s in Manager.Servers.Where(s => s.IsProcessAlive))
                {
                    Out.Warn("« " + s.Name + " » ne répond pas : arrêt forcé.");
                    try { s.Kill(); } catch { }
                }
            }
            try { control?.Stop(); } catch { }
            try { Web.StopAsync().Wait(3000); } catch { }
            try { discord.Dispose(); } catch { }
            try { tunnels.Dispose(); } catch { }
            try { Certificates.Dispose(); } catch { }
            try { Remote.Stop(); } catch { }
            try { alerts.Dispose(); } catch { }
            try { Manager.Dispose(); } catch { }
            try { Extensions.StopAll(); } catch { }
            Out.Ok("lsrv est arrêté.");
        }
    }
}
