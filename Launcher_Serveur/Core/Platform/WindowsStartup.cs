using System;
using Microsoft.Win32;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>
    /// « Démarrer avec Windows » : le launcher se lance en arrière-plan (icône près de l'horloge, sans fenêtre)
    /// à l'ouverture de la session. Simple valeur dans le registre de l'utilisateur : pas besoin d'être administrateur.
    /// </summary>
    public static class WindowsStartup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "Launcher_Serveur";
        public const string BackgroundArgument = "--arriere-plan";

        public static bool Supported { get { return OperatingSystem.IsWindows(); } }

        public static bool IsEnabled
        {
            get
            {
                if (!OperatingSystem.IsWindows()) return false;
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                        return k?.GetValue(ValueName) != null;
                }
                catch { return false; }
            }
        }

        /// <summary>Active ou désactive. Retourne null si c'est fait, sinon le message d'erreur.</summary>
        public static string Set(bool enabled)
        {
            if (!OperatingSystem.IsWindows()) return "Disponible seulement sous Windows.";
            try
            {
                if (enabled)
                {
                    // Le moteur et la fenêtre sont le même programme : son chemin reste le même d'une mise à jour à l'autre
                    string exe = Environment.ProcessPath;
                    using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                        k.SetValue(ValueName, "\"" + exe + "\" " + BackgroundArgument);
                }
                else
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                        k?.DeleteValue(ValueName, false);
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }
    }
}
