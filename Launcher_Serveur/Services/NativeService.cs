using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace Launcher_Serveur.Services
{
    /// <summary>Fonctions de Windows utilisées par l'interface : choisir un dossier / fichier, presse-papiers, explorateur.</summary>
    public class NativeService
    {
        public Form Owner { get; set; }

        /// <summary>Fenêtre du launcher sur ce PC (false dans un navigateur : pas de « Parcourir » ni d'explorateur).</summary>
        public virtual bool IsDesktop { get { return true; } }

        /// <summary>Remet un fichier créé à l'utilisateur : rien à faire ici (il l'a enregistré où il voulait) ; téléchargement dans la version sans écran.</summary>
        public virtual System.Threading.Tasks.Task DeliverAsync(string path) { return System.Threading.Tasks.Task.CompletedTask; }

        /// <summary>Peut-on quitter complètement le launcher depuis l'interface (serveurs arrêtés, plus rien en arrière-plan) ?</summary>
        public virtual bool CanQuit { get { return Owner != null; } }

        /// <summary>Quitte complètement le launcher (mode de secours : ferme la fenêtre, qui demande quoi faire des serveurs).</summary>
        public virtual void Quit()
        {
            var form = Owner;
            if (form != null) form.BeginInvoke(new Action(form.Close));
        }

        private T OnUi<T>(Func<T> action)
        {
            if (Owner != null && Owner.InvokeRequired) return (T)Owner.Invoke(action);
            return action();
        }

        public virtual string PickFolder(string description, string initial = null)
        {
            return OnUi(() =>
            {
                using (var dlg = new FolderBrowserDialog { Description = description, UseDescriptionForTitle = true, SelectedPath = initial ?? "" })
                    return dlg.ShowDialog(Owner) == DialogResult.OK ? dlg.SelectedPath : null;
            });
        }

        public virtual string PickFile(string title, string filter, string initialDirectory = null)
        {
            return OnUi(() =>
            {
                using (var dlg = new OpenFileDialog { Title = title, Filter = filter, InitialDirectory = initialDirectory ?? "" })
                    return dlg.ShowDialog(Owner) == DialogResult.OK ? dlg.FileName : null;
            });
        }

        /// <summary>Fenêtre « Enregistrer sous » ; retourne le chemin choisi ou null.</summary>
        public virtual string SaveFile(string title, string fileName)
        {
            return OnUi(() =>
            {
                string ext = Path.GetExtension(fileName ?? "");
                using (var dlg = new SaveFileDialog
                {
                    Title = title,
                    FileName = fileName ?? "",
                    Filter = (ext.Length > 0 ? "Fichier " + ext + "|*" + ext + "|" : "") + "Tous les fichiers|*.*",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\Downloads",
                    OverwritePrompt = true,
                })
                    return dlg.ShowDialog(Owner) == DialogResult.OK ? dlg.FileName : null;
            });
        }

        public virtual bool Copy(string text)
        {
            return OnUi(() =>
            {
                try { Clipboard.SetText(text); return true; } catch { return false; }
            });
        }

        public virtual void OpenFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }

        public virtual void Open(string pathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(pathOrUrl)) return;
            Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true });
        }
    }
}
