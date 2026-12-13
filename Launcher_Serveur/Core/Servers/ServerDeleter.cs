using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// Suppression d'un serveur : le dossier part dans la Corbeille de Windows (récupérable).
    /// Si la Corbeille n'est pas disponible, il est déplacé dans « _Corbeille » du dossier des serveurs.
    /// </summary>
    public static class ServerDeleter
    {
        public const string FallbackTrash = "_Corbeille";

        /// <summary>Supprime le serveur. Retourne un message lisible qui dit où le dossier est parti.</summary>
        public static Task<string> DeleteAsync(ServerManager manager, ServerInstance s, bool deleteBackups)
        {
            if (s.IsProcessAlive || s.IsActive) throw new InvalidOperationException("Arrête d'abord le serveur.");
            return Task.Run(() =>
            {
                // Plus de veille ni de démarrage automatique sur ce port
                s.Settings.WakeOnConnect = false;
                s.Settings.AutoStart = false;
                s.StopSleeping();

                string where = MoveToTrash(manager, s.Folder);

                int backups = 0;
                if (deleteBackups)
                {
                    foreach (var b in s.ListBackups())
                    {
                        try { MoveToTrash(manager, b.FullName); backups++; } catch { }
                    }
                }
                manager.Scan();
                return "« " + s.Name + " » a été supprimé" + where +
                       (deleteBackups ? " " + backups + " sauvegarde(s) supprimée(s) aussi." : " Ses sauvegardes sont conservées.");
            });
        }

        private static string MoveToTrash(ServerManager manager, string path)
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    if (Directory.Exists(path))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else if (File.Exists(path))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    if (!Directory.Exists(path) && !File.Exists(path)) return " (envoyé dans la Corbeille de Windows, tu peux le récupérer).";
                }
                catch (OperationCanceledException) { throw new InvalidOperationException("Suppression annulée."); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("Impossible de supprimer : un fichier est encore utilisé (" + ex.Message + ")");
                }
                catch { /* Corbeille indisponible : solution de secours ci-dessous */ }
            }

            // Secours : déplacement dans <dossier des serveurs>\_Corbeille (ignoré par le launcher)
            string root = manager.RootFolderValid ? manager.App.RootFolder : Path.GetDirectoryName(path);
            string trash = Path.Combine(root, FallbackTrash);
            Directory.CreateDirectory(trash);
            string target = Path.Combine(trash, Path.GetFileName(path) + " (" + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ")");
            if (Directory.Exists(path)) Directory.Move(path, target);
            else File.Move(path, target + Path.GetExtension(path));
            return " (déplacé dans le dossier « " + FallbackTrash + " » du dossier des serveurs).";
        }
    }
}
