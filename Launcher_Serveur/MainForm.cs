using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Launcher_Serveur.Components;
using Launcher_Serveur.Desktop;
using Microsoft.AspNetCore.Components.WebView.WindowsForms;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher_Serveur
{
    /// <summary>
    /// Mode de secours (Launcher_Serveur.exe --secours) : l'ancien fonctionnement, où le moteur tourne dans la fenêtre.
    /// Fermer la fenêtre arrête alors le launcher. À utiliser seulement si la fenêtre habituelle pose problème.
    /// </summary>
    public class MainForm : Form
    {
        private readonly Engine engine;
        private readonly NotifyIcon tray;
        private readonly Mutex engineLock;
        private bool closingAllowed;

        public MainForm()
        {
            Text = "Launcher de serveurs (mode de secours)";
            ClientSize = new Size(1400, 860);
            MinimumSize = new Size(420, 500);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(17, 17, 21);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // Un seul moteur à la fois : la fenêtre habituelle ne pourra pas en démarrer un autre pendant ce temps
            bool created;
            engineLock = new Mutex(true, EngineApp.MutexName, out created);

            engine = new Engine();
            var services = new ServiceCollection();
            services.AddWindowsFormsBlazorWebView();
#if DEBUG
            services.AddBlazorWebViewDeveloperTools();
#endif
            engine.AddServices(services);
            services.AddSingleton(new NativeService { Owner = this });
            services.AddSingleton(new AppState(engine.Local));
            services.AddSingleton<DialogService>();
            services.AddSingleton<ToastService>();
            services.AddSingleton<ShortcutService>();

            var web = new BlazorWebView
            {
                Dock = DockStyle.Fill,
                HostPage = "wwwroot\\index.html",
                Services = services.BuildServiceProvider(),
            };
            web.RootComponents.Add<App>("#app");
            Controls.Add(web);

            // ── Zone de notification ──
            var menu = new ContextMenuStrip();
            menu.Items.Add("Ouvrir le launcher", null, (s, e) => RestoreFromTray());
            menu.Items.Add("Tout arrêter", null, (s, e) => { foreach (var x in engine.Manager.Servers.Where(v => v.IsProcessAlive)) x.Stop(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quitter", null, (s, e) => { RestoreFromTray(); Close(); });
            tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "Launcher de serveurs", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (s, e) => RestoreFromTray();
            tray.BalloonTipClicked += (s, e) => RestoreFromTray();
            engine.Notifications.Popup += p =>
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (Visible && WindowState != FormWindowState.Minimized) return;
                        tray.ShowBalloonTip(5000, p.Title, string.IsNullOrEmpty(p.Message) ? " " : p.Message,
                            p.Level == "error" ? ToolTipIcon.Error : p.Level == "warning" ? ToolTipIcon.Warning : ToolTipIcon.Info);
                    }));
                }
                catch { }
            };

            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized && engine.App.MinimizeToTray)
                {
                    Hide();
                    int running = engine.RunningCount;
                    if (running > 0) tray.ShowBalloonTip(2000, "Launcher de serveurs", running + " serveur(s) tournent toujours en arrière-plan.", ToolTipIcon.Info);
                }
            };

            Shown += (s, e) => engine.Start();
            FormClosing += OnFormClosing;
            FormClosed += (s, e) =>
            {
                engine.Dispose();
                tray.Visible = false;
                tray.Dispose();
                try { engineLock.ReleaseMutex(); } catch { }
                engineLock.Dispose();
            };
        }

        private void RestoreFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (closingAllowed) return;
            int running = engine.RunningCount;
            if (running == 0) return;

            var r = MessageBox.Show(this,
                running + " serveur(s) tournent encore.\n\n" +
                "Oui : les arrêter proprement, puis quitter\n" +
                "Non : quitter en les laissant tourner (ils seront repris en main au prochain lancement du launcher)\n" +
                "Annuler : rester dans le launcher",
                "Quitter", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.No) return;
            e.Cancel = true;
            if (r == DialogResult.Cancel) return;

            Text = "Launcher de serveurs — arrêt des serveurs en cours…";
            engine.StopAllServersAsync().ContinueWith(t => BeginInvoke(new Action(() =>
            {
                closingAllowed = true;
                Close();
            })));
        }
    }
}
