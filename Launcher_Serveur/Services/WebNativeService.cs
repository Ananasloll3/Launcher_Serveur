namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Interface web : aucune fenêtre ni action sur le PC qui héberge le launcher
    /// (le navigateur s'occupe des téléchargements et du presse-papiers).
    /// </summary>
    public class WebNativeService : NativeService
    {
        public override bool CanQuit { get { return false; } }

        public override bool IsDesktop { get { return false; } }
        public override string PickFolder(string description, string initial = null) { return null; }
        public override string PickFile(string title, string filter, string initialDirectory = null) { return null; }
        public override string SaveFile(string title, string fileName) { return null; }
        public override bool Copy(string text) { return false; }
        public override void OpenFolder(string path) { }
        public override void Open(string pathOrUrl) { }
    }
}
