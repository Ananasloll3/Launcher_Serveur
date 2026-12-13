using System;
using System.Linq;
using System.Windows.Forms;
using Launcher_Serveur.Desktop;

namespace Launcher_Serveur
{
    /// <summary>
    /// Un seul programme, trois façons de le lancer :
    ///   (rien)            la fenêtre du launcher ; elle démarre le moteur s'il ne tourne pas
    ///   --arriere-plan    seulement l'icône près de l'horloge (démarrage avec Windows)
    ///   --moteur          le moteur, sans fenêtre : serveurs, interface, bot Discord… (lancé par la fenêtre)
    ///   --secours         ancien fonctionnement, tout dans la fenêtre (si la nouvelle fenêtre pose problème)
    ///   --extension-host  une extension isolée (lancé par le moteur, une fois par extension)
    /// </summary>
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // Processus d'une extension isolée (lancé par le moteur) : rien d'autre à préparer
            if (args.Length >= 2 && args[0] == Core.Extensions.Isolation.ExtensionProcess.Argument)
                return Core.Extensions.Isolation.ExtensionProcess.Run(args[1]);
            // Doit être la toute première ligne : gère l'installation et les mises à jour (Velopack)
            Velopack.VelopackApp.Build()
                .OnBeforeUninstallFastCallback(v => WindowsStartup.Set(false))
                .Run();
            // Erreurs imprévues : notées dans erreurs.log ; une erreur de l'interface ne ferme plus le launcher
            ErrorLog.InstallGlobalHandlers();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ErrorLog.Write("Fenêtre", e.Exception);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool Has(string a) => args.Any(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));
            if (Has("--moteur")) return EngineApp.Run(args);
            if (Has("--secours"))
            {
                if (EngineApp.IsRunning())
                {
                    MessageBox.Show("Le launcher tourne déjà en arrière-plan.\n\nPour utiliser le mode de secours, quitte-le d'abord : " +
                                    "clic droit sur son icône près de l'horloge, puis « Quitter le launcher ».",
                                    "Mode de secours", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }
                Application.Run(new MainForm());
                return 0;
            }
            return ClientApp.Run(showWindow: !Has(WindowsStartup.BackgroundArgument));
        }
    }
}
