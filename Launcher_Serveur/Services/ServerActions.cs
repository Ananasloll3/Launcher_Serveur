using System;
using System.Threading.Tasks;

namespace Launcher_Serveur.Services
{
    /// <summary>Démarrage d'un serveur avec les vérifications (EULA, Java, port…) posées à l'utilisateur.</summary>
    public static class ServerActions
    {
        public static async Task<bool> StartAsync(IServerHost host, string server, DialogService dialogs, ToastService toasts)
        {
            try
            {
                var check = await host.CheckStartAsync(server);
                bool eula = false, java = false;
                if (check.NeedsEula)
                {
                    if (!await dialogs.Confirm("EULA de Minecraft",
                        "Pour lancer un serveur Minecraft, il faut accepter l'EULA de Minecraft :\nhttps://aka.ms/MinecraftEULA\n\nL'accepter maintenant ?",
                        "J'accepte")) return false;
                    eula = true;
                }
                if (check.MissingJava > 0)
                {
                    if (!await dialogs.Confirm("Java introuvable",
                        check.JavaReason + ", mais il n'est pas installé.\n\nLe télécharger automatiquement (Eclipse Temurin, environ 50 Mo) ?\n" +
                        "Il est rangé dans le dossier du launcher, sans rien installer dans Windows.",
                        "Télécharger et démarrer")) return false;
                    java = true;
                    toasts.Show("Téléchargement de Java… (suis la progression dans la console)");
                }
                if (check.Warnings.Count > 0)
                {
                    if (!await dialogs.Confirm("Avant de démarrer", string.Join("\n", check.Warnings) + "\n\nDémarrer quand même ?", "Démarrer quand même"))
                        return false;
                }
                await host.StartAsync(server, eula, java);
                return true;
            }
            catch (Exception ex)
            {
                toasts.Error(ex);
                return false;
            }
        }
    }
}
