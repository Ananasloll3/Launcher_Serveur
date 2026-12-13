using System;
using System.Reflection;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace Launcher_Serveur.Core.Updates
{
    public enum UpdateStatus { Idle, NotInstalled, NotConfigured, Checking, UpToDate, Available, Downloading, Ready, Error }

    /// <summary>
    /// Mises à jour automatiques du launcher avec Velopack, depuis les « Releases » d'un dépôt GitHub.
    /// </summary>
    public class UpdateService
    {
        private readonly AppSettings app;
        private UpdateManager manager;
        private string managerUrl;
        private UpdateInfo pending;

        public UpdateStatus Status { get; private set; }
        public string Message { get; private set; }
        public string NewVersion { get; private set; }
        public int Progress { get; private set; }

        public event Action Changed;

        public UpdateService(AppSettings app)
        {
            this.app = app;
            Status = UpdateStatus.Idle;
        }

        public static string CurrentVersion
        {
            get
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(2, 0, 0);
                return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
            }
        }

        /// <summary>Le launcher a été installé avec Setup.exe (sinon, lancé depuis Visual Studio : pas de mise à jour).</summary>
        public bool IsInstalled
        {
            get { try { return Manager() != null && Manager().IsInstalled; } catch { return false; } }
        }

        private UpdateManager Manager()
        {
            string url = (app.UpdateRepoUrl ?? "").Trim().TrimEnd('/');
            if (url.Length == 0) url = "https://github.com/a-remplacer/Launcher_Serveur";
            if (manager == null || managerUrl != url)
            {
                manager = new UpdateManager(new GithubSource(url, null, false));
                managerUrl = url;
                pending = null;
            }
            return manager;
        }

        public bool RepoConfigured
        {
            get
            {
                Uri u;
                string url = (app.UpdateRepoUrl ?? "").Trim();
                return Uri.TryCreate(url, UriKind.Absolute, out u) && u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                       && u.AbsolutePath.Trim('/').Split('/').Length == 2 && !url.Contains("a-remplacer");
            }
        }

        private void Set(UpdateStatus status, string message)
        {
            Status = status;
            Message = message;
            var h = Changed;
            if (h != null) h();
        }

        /// <summary>Vérifie s'il y a une nouvelle version. silent = au démarrage (pas de message si rien de neuf).</summary>
        public async Task CheckAsync(bool silent)
        {
            if (Status == UpdateStatus.Checking || Status == UpdateStatus.Downloading) return;
            if (!RepoConfigured) { Set(UpdateStatus.NotConfigured, "Indique l'adresse du dépôt GitHub du launcher pour activer les mises à jour."); return; }
            if (!IsInstalled) { Set(UpdateStatus.NotInstalled, "Les mises à jour automatiques marchent quand le launcher est installé avec Setup.exe (pas depuis Visual Studio)."); return; }
            Set(UpdateStatus.Checking, "Recherche d'une mise à jour…");
            try
            {
                var info = await Manager().CheckForUpdatesAsync();
                if (info == null)
                {
                    pending = null;
                    Set(UpdateStatus.UpToDate, "Le launcher est à jour (version " + CurrentVersion + ").");
                    return;
                }
                pending = info;
                NewVersion = info.TargetFullRelease.Version.ToString();
                Set(UpdateStatus.Available, "La version " + NewVersion + " est disponible.");
                if (app.AutoDownloadUpdates) await DownloadAsync();
            }
            catch (Exception ex)
            {
                Set(silent ? UpdateStatus.Idle : UpdateStatus.Error, "Impossible de vérifier les mises à jour : " + ex.Message);
            }
        }

        public async Task DownloadAsync()
        {
            if (pending == null || Status == UpdateStatus.Downloading || Status == UpdateStatus.Ready) return;
            Progress = 0;
            Set(UpdateStatus.Downloading, "Téléchargement de la version " + NewVersion + "…");
            try
            {
                await Manager().DownloadUpdatesAsync(pending, p =>
                {
                    if (p == Progress) return;
                    Progress = p;
                    var h = Changed;
                    if (h != null) h();
                });
                Set(UpdateStatus.Ready, "La version " + NewVersion + " est prête : redémarre le launcher pour l'installer.");
            }
            catch (Exception ex)
            {
                Set(UpdateStatus.Error, "Téléchargement impossible : " + ex.Message);
            }
        }

        /// <summary>Installe la mise à jour téléchargée et relance le launcher.</summary>
        public void ApplyAndRestart()
        {
            if (Status != UpdateStatus.Ready || pending == null) return;
            Manager().ApplyUpdatesAndRestart(pending.TargetFullRelease);
        }

        /// <summary>Installe la mise à jour téléchargée en quittant (sans relancer).</summary>
        public void ApplyOnExit()
        {
            if (Status != UpdateStatus.Ready || pending == null) return;
            try { Manager().WaitExitThenApplyUpdates(pending.TargetFullRelease, true, false); } catch { }
        }
    }
}
