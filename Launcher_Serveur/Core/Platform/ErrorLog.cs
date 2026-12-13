using System;
using System.IO;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Storage;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>
    /// Journal des erreurs inattendues (erreurs.log, à côté de settings.json). Il sert à comprendre un problème
    /// après coup : le launcher continue de tourner, mais on garde la trace de ce qui s'est mal passé.
    /// </summary>
    public static class ErrorLog
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object sync = new object();
        private static string lastKey;
        private static DateTime lastTime;

        public static string FilePath { get { return Path.Combine(AppSettings.AppDataFolder, "erreurs.log"); } }

        public static void Write(string where, Exception ex)
        {
            if (ex == null) return;
            try
            {
                lock (sync)
                {
                    // La même erreur répétée en rafale (ex : à chaque ligne de console) n'est notée qu'une fois par minute
                    string key = where + "|" + ex.GetType().FullName + "|" + ex.Message;
                    if (key == lastKey && DateTime.Now - lastTime < TimeSpan.FromMinutes(1)) return;
                    lastKey = key;
                    lastTime = DateTime.Now;

                    Directory.CreateDirectory(AppSettings.AppDataFolder);
                    var file = new FileInfo(FilePath);
                    if (file.Exists && file.Length > MaxBytes)
                    {
                        // On garde la fin du fichier (les erreurs récentes)
                        string text = File.ReadAllText(file.FullName);
                        File.WriteAllText(file.FullName, text.Substring(text.Length / 2));
                    }
                    File.AppendAllText(file.FullName,
                        "──── " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                        + " · " + where + Environment.NewLine + ex + Environment.NewLine + Environment.NewLine);
                }
            }
            catch { }
        }

        /// <summary>Branche le journal sur les erreurs qui, sinon, passeraient inaperçues ou fermeraient le programme.</summary>
        public static void InstallGlobalHandlers()
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Write("Erreur fatale", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                Write("Tâche en arrière-plan", e.Exception);
                e.SetObserved();
            };
            SafeEvents.Error = ex => Write("Événement", ex);
        }
    }
}
