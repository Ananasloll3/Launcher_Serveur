using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Fonctions de Windows pour l'interface servie par le moteur : la fenêtre du launcher les exécute
    /// (boîtes « Parcourir… », presse-papiers, explorateur) et renvoie le résultat au moteur.
    /// </summary>
    public class DesktopNativeService : NativeService
    {
        private readonly DesktopHost host;
        private readonly DesktopSession session;

        public DesktopNativeService(DesktopHost host, DesktopSession session)
        {
            this.host = host;
            this.session = session;
        }

        public override bool IsDesktop { get { return true; } }

        public override bool CanQuit { get { return true; } }

        /// <summary>Comme « Quitter » de l'icône près de l'horloge : serveurs arrêtés proprement, fenêtres fermées, moteur arrêté.</summary>
        public override void Quit() { host.RequestQuit(); }

        public override Task DeliverAsync(string path) { return Task.CompletedTask; }

        /// <summary>
        /// Attend la réponse de la fenêtre. L'attente se fait hors du fil de l'interface (Task.Run) :
        /// la réponse arrive par une autre requête, qui ne doit pas attendre ce fil.
        /// </summary>
        private string Ask(string op, object args)
        {
            JsonElement? r = Task.Run(() => host.AskAsync(session.ClientId, op, args)).GetAwaiter().GetResult();
            if (r == null || r.Value.ValueKind != JsonValueKind.Object) return null;
            JsonElement v;
            return r.Value.TryGetProperty("value", out v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        public override string PickFolder(string description, string initial = null)
        {
            return Ask("pickFolder", new { description, initial });
        }

        public override string PickFile(string title, string filter, string initialDirectory = null)
        {
            return Ask("pickFile", new { title, filter, initialDirectory });
        }

        public override string SaveFile(string title, string fileName)
        {
            return Ask("saveFile", new { title, fileName });
        }

        public override bool Copy(string text)
        {
            return host.Tell(session.ClientId, "copy", new { text = text ?? "" });
        }

        public override void OpenFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { Directory.CreateDirectory(path); } catch { }
            host.Tell(session.ClientId, "openFolder", new { path });
        }

        public override void Open(string pathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(pathOrUrl)) return;
            host.Tell(session.ClientId, "open", new { target = pathOrUrl });
        }
    }
}
