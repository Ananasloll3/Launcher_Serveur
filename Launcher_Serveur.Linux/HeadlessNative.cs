using System.Threading.Tasks;
using Microsoft.JSInterop;

namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Version sans écran : pas de fenêtres Windows. Les fichiers se téléchargent dans le navigateur,
    /// copier et ouvrir un lien passent aussi par le navigateur.
    /// </summary>
    public class NativeService
    {
        public virtual bool IsDesktop { get { return false; } }
        public virtual Task DeliverAsync(string path) { return Task.CompletedTask; }
        public virtual string PickFolder(string description, string initial = null) { return null; }
        public virtual string PickFile(string title, string filter, string initialDirectory = null) { return null; }
        public virtual string SaveFile(string title, string fileName)
        {
            // Les exports sont préparés dans un dossier temporaire du launcher, puis envoyés au navigateur
            string folder = System.IO.Path.Combine(AppSettings.AppDataFolder, "exports");
            System.IO.Directory.CreateDirectory(folder);
            foreach (var old in new System.IO.DirectoryInfo(folder).GetFiles())
                if (old.LastWriteTimeUtc < System.DateTime.UtcNow.AddDays(-1)) { try { old.Delete(); } catch { } }
            return System.IO.Path.Combine(folder, fileName);
        }
        public virtual bool Copy(string text) { return false; }
        public virtual void OpenFolder(string path) { }
        public virtual void Open(string pathOrUrl) { }
        /// <summary>Peut-on quitter complètement le launcher depuis l'interface ? (pas ici : lsrv s'arrête avec « lsrv down »)</summary>
        public virtual bool CanQuit { get { return false; } }
        public virtual void Quit() { }
    }

    /// <summary>Navigateur connecté au launcher sans écran.</summary>
    public class BrowserNativeService : NativeService
    {
        private readonly IJSRuntime js;
        private readonly WebInterface web;

        public BrowserNativeService(IJSRuntime js, WebInterface web)
        {
            this.js = js;
            this.web = web;
        }

        public override async Task DeliverAsync(string path)
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
            string url = web.Downloads.Add(path);
            await js.InvokeVoidAsync("launcher.downloadUrl", url, System.IO.Path.GetFileName(path));
        }

        public override bool Copy(string text)
        {
            _ = js.InvokeAsync<bool>("launcher.copyText", text ?? "").AsTask();
            return true;
        }

        public override void Open(string pathOrUrl)
        {
            if (pathOrUrl != null && (pathOrUrl.StartsWith("http://", StringComparison.Ordinal) || pathOrUrl.StartsWith("https://", StringComparison.Ordinal)))
                _ = js.InvokeVoidAsync("launcher.openUrl", pathOrUrl).AsTask();
        }
    }
}
