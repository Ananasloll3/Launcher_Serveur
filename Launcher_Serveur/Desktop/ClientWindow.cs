using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Launcher_Serveur.Desktop
{
    /// <summary>Taille et position de la fenêtre, et petites préférences propres à la fenêtre (fenetre.json).</summary>
    internal sealed class WindowSettings
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }
        /// <summary>La bulle « le launcher continue en arrière-plan » a déjà été montrée.</summary>
        public bool CloseHintShown { get; set; }

        private static string FilePath { get { return Path.Combine(AppSettings.AppDataFolder, "fenetre.json"); } }

        public static WindowSettings Load()
        {
            return Json.Load<WindowSettings>(FilePath) ?? new WindowSettings();
        }

        public void Save()
        {
            try { Json.Save(FilePath, this); } catch { }
        }
    }

    /// <summary>
    /// Fenêtre du launcher : elle affiche l'interface servie par le moteur (WebView2) et ne fait tourner aucun serveur.
    /// La fermer, ou qu'elle plante, n'arrête rien.
    /// </summary>
    internal sealed class ClientWindow : Form
    {
        private static readonly Color Background = Color.FromArgb(17, 17, 21);

        private readonly WebView2 web;
        private readonly Panel overlay;
        private readonly Label overlayText;
        private bool ready;
        private string baseUrl, pendingUrl;

        public ClientWindow(WindowSettings settings)
        {
            Text = "Launcher de serveurs";
            MinimumSize = new Size(420, 500);
            BackColor = Background;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            ApplyBounds(settings);

            web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Background };
            overlayText = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(205, 205, 215),
                Font = new Font("Segoe UI", 11f),
                Text = "Chargement du launcher…",
            };
            overlay = new Panel { Dock = DockStyle.Fill, BackColor = Background };
            overlay.Controls.Add(overlayText);
            Controls.Add(web);
            Controls.Add(overlay);
            overlay.BringToFront();

            Load += async (s, e) => await InitAsync();
        }

        private void ApplyBounds(WindowSettings s)
        {
            var wanted = new Rectangle(s.X, s.Y, s.Width, s.Height);
            // Seulement si la position enregistrée est encore visible (écran débranché depuis…)
            if (s.Width >= 420 && s.Height >= 500 && Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(wanted)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = wanted;
                if (s.Maximized) WindowState = FormWindowState.Maximized;
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
                ClientSize = new Size(1400, 860);
            }
        }

        public void SaveBounds(WindowSettings s)
        {
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            s.X = b.X; s.Y = b.Y; s.Width = b.Width; s.Height = b.Height;
            s.Maximized = WindowState == FormWindowState.Maximized;
        }

        private async Task InitAsync()
        {
            try
            {
                // À part du dossier d'installation (géré par les mises à jour) : cache et cookie de l'affichage
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Launcher_Serveur_Affichage");
                var env = await CoreWebView2Environment.CreateAsync(null, data);
                await web.EnsureCoreWebView2Async(env);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                ShowMessage(Tr.T("Il manque un composant de Windows : « Microsoft Edge WebView2 Runtime ».\n\n" +
                            "Télécharge-le (gratuit) sur go.microsoft.com/fwlink/p/?LinkId=2124703, installe-le, puis rouvre le launcher.\n\n" +
                            "Tes serveurs continuent de tourner en attendant."));
                return;
            }
            catch (Exception ex)
            {
                ErrorLog.Write("Fenêtre", ex);
                ShowMessage(Tr.T("La fenêtre n'a pas pu afficher le launcher : " + ex.Message + "\n\nTes serveurs continuent de tourner."));
                return;
            }

            var core = web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
#if !DEBUG
            core.Settings.AreDevToolsEnabled = false;
            // Les raccourcis du navigateur (F5, Ctrl+F, Ctrl+P…) laissent la place à ceux du launcher
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
#endif
            // Liens « ouvrir dans un nouvel onglet » (console, aide…) : dans le navigateur de l'utilisateur
            core.NewWindowRequested += (s, e) => { e.Handled = true; OpenExternal(e.Uri); };
            core.NavigationStarting += (s, e) =>
            {
                if (baseUrl != null && e.Uri.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase)) return;
                e.Cancel = true;
                OpenExternal(e.Uri);
            };
            core.NavigationCompleted += (s, e) =>
            {
                if (e.IsSuccess) HideOverlay();
                else ShowOverlay(Tr.T("Connexion au launcher…"));
            };
            // L'affichage a planté (rare) : on recharge, le moteur et les serveurs n'en savent rien
            core.ProcessFailed += (s, e) =>
            {
                ErrorLog.Write("Fenêtre", new InvalidOperationException("WebView2 : " + e.ProcessFailedKind));
                try { BeginInvoke(new Action(() => web.Reload())); } catch { }
            };

            ready = true;
            if (pendingUrl != null)
            {
                string url = pendingUrl;
                pendingUrl = null;
                web.CoreWebView2.Navigate(url);
            }
        }

        /// <summary>Affiche l'interface d'un moteur (nouvelle connexion, ou moteur redémarré).</summary>
        public void Navigate(string url, string engineBaseUrl)
        {
            baseUrl = engineBaseUrl;
            ShowOverlay(Tr.T("Chargement du launcher…"));
            if (!ready) { pendingUrl = url; return; }
            web.CoreWebView2.Navigate(url);
        }

        public void ShowOverlay(string text)
        {
            overlayText.Text = text;
            overlay.Visible = true;
            overlay.BringToFront();
        }

        public void HideOverlay()
        {
            overlay.Visible = false;
        }

        /// <summary>Message qui reste affiché (erreur).</summary>
        public void ShowMessage(string text)
        {
            ShowOverlay(text);
        }

        private static void OpenExternal(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return;
            if (!uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return;
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
        }
    }
}
