using System;
using System.Linq;
using System.Threading.Tasks;

namespace Launcher_Serveur.Services
{
    /// <summary>Installe une mise à jour du launcher en arrêtant proprement les serveurs avant.</summary>
    public static class UpdateActions
    {
        public static async Task RestartAndInstallAsync(UpdateService updates, ServerManager manager, DialogService dialogs, ToastService toasts)
        {
            var running = manager.Servers.Where(s => s.IsProcessAlive).ToList();
            if (running.Count > 0)
            {
                if (!await dialogs.Confirm("Installer la mise à jour",
                        running.Count + " serveur(s) tournent : ils vont être arrêtés proprement, puis le launcher va redémarrer sur la nouvelle version.\n" +
                        "Pense à les relancer ensuite (ou coche « Démarrer à l'ouverture du launcher » dans leur onglet Automatisation).",
                        "Arrêter et mettre à jour")) return;
                foreach (var s in running) s.Stop();
                toasts.Show("Arrêt des serveurs avant la mise à jour…");
                DateTime deadline = DateTime.Now.AddSeconds(running.Max(s => s.Profile.StopTimeoutSeconds) + 15);
                while (manager.Servers.Any(s => s.IsProcessAlive) && DateTime.Now < deadline) await Task.Delay(500);
                if (manager.Servers.Any(s => s.IsProcessAlive))
                {
                    toasts.Error("Certains serveurs ne se sont pas arrêtés : mise à jour annulée.");
                    return;
                }
            }
            // Les fenêtres du launcher se ferment d'abord : leurs fichiers ne doivent pas être utilisés pendant l'installation.
            // Le launcher se relance ensuite tout seul (fenêtre + moteur), sur la nouvelle version.
            var desktop = DesktopHost.Current;
            if (desktop != null) await desktop.CloseClientsAsync(TimeSpan.FromSeconds(5));
            try { updates.ApplyAndRestart(); }
            catch (Exception ex) { toasts.Error("Installation impossible : " + ex.Message); }
        }
    }
}
