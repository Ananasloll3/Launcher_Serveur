using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Launcher_Serveur.Desktop
{
    /// <summary>
    /// Côté fenêtre du launcher : icône près de l'horloge, fenêtre (ouverte ou fermée), lien avec le moteur.
    /// Le moteur est démarré s'il ne tourne pas, et redémarré s'il s'arrête sans qu'on l'ait demandé.
    /// </summary>
    internal sealed class ClientApp : ApplicationContext
    {
        private const string MutexName = @"Local\Launcher_Serveur_Fenetre";
        private const string ShowEventName = @"Local\Launcher_Serveur_Afficher";

        private readonly EngineLink link = new EngineLink();
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly Control ui;
        private readonly NotifyIcon tray;
        private readonly EventWaitHandle showEvent;
        private readonly WindowSettings settings;
        private readonly System.Windows.Forms.Timer statusTimer;
        private ClientWindow window;
        private string status = "Connexion au launcher…";
        private int connectedPid;
        private volatile bool quitting;
        private bool exited;

        /// <summary>Lance la fenêtre (ou montre celle déjà ouverte). showWindow = false : seulement l'icône près de l'horloge.</summary>
        public static int Run(bool showWindow)
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // Déjà ouvert : on demande à l'autre de montrer sa fenêtre (et on lui laisse passer au premier plan)
                    if (showWindow)
                    {
                        AllowSetForegroundWindow(-1);
                        try { using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) ev.Set(); } catch { }
                    }
                    return 0;
                }
                Application.Run(new ClientApp(showWindow));
                return 0;
            }
        }

        private ClientApp(bool showWindow)
        {
            ui = new Control();
            ui.CreateControl();
            var ignored = ui.Handle; // fil de l'interface, pour y revenir depuis les tâches de fond
            settings = WindowSettings.Load();

            var menu = new ContextMenuStrip();
            RefreshLanguage();
            var open = menu.Items.Add(T("Ouvrir le launcher"), null, (s, e) => ShowWindow());
            open.Font = new Font(open.Font, FontStyle.Bold);
            var stopAll = menu.Items.Add(T("Tout arrêter"), null, async (s, e) =>
            {
                if (await link.PostAsync("desktop/stop-all"))
                    tray.ShowBalloonTip(3000, T("Launcher de serveurs"), T("Arrêt des serveurs demandé."), ToolTipIcon.Info);
            });
            menu.Items.Add(new ToolStripSeparator());
            var quit = menu.Items.Add(T("Quitter le launcher"), null, (s, e) => { var t = QuitAsync(); });
            // La langue a pu changer dans les Paramètres
            menu.Opening += (s, e) =>
            {
                RefreshLanguage();
                open.Text = T("Ouvrir le launcher");
                stopAll.Text = T("Tout arrêter");
                quit.Text = T("Quitter le launcher");
            };

            Icon icon = null;
            try { icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            tray = new NotifyIcon { Icon = icon ?? SystemIcons.Application, Text = T("Launcher de serveurs"), ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            tray.BalloonTipClicked += (s, e) => ShowWindow();

            // Une deuxième ouverture du launcher montre cette fenêtre
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            new Thread(() =>
            {
                while (!quitting)
                {
                    try { if (!showEvent.WaitOne()) break; } catch { break; }
                    if (!quitting) Ui(ShowWindow);
                }
            }) { IsBackground = true, Name = "Afficher la fenêtre" }.Start();

            // Infobulle de l'icône : nombre de serveurs en marche
            statusTimer = new System.Windows.Forms.Timer { Interval = 10000 };
            statusTimer.Tick += async (s, e) =>
            {
                if (quitting) return;
                int n = await link.RunningCountAsync();
                RefreshLanguage();
                if (!quitting) tray.Text = Short(n > 0 ? T("Launcher de serveurs — " + n + " serveur" + (n > 1 ? "s" : "") + " en marche") : T("Launcher de serveurs"));
            };
            statusTimer.Start();

            if (showWindow) ShowWindow();
            Task.Run(RunAsync);
        }

        // ───────── Fenêtre ─────────

        private void ShowWindow()
        {
            if (quitting) return;
            if (window == null || window.IsDisposed)
            {
                window = new ClientWindow(settings);
                window.FormClosing += OnWindowClosing;
                window.FormClosed += (s, e) => { if (s == window) window = null; };
                window.Resize += OnWindowResize;
                if (connectedPid != 0 && link.Endpoint != null) window.Navigate(link.LoginUrl, link.BaseUrl);
                else window.ShowOverlay(status);
            }
            if (!window.Visible) window.Show();
            if (window.WindowState == FormWindowState.Minimized) window.WindowState = settings.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
            window.Activate();
        }

        private void OnWindowClosing(object sender, FormClosingEventArgs e)
        {
            var w = (ClientWindow)sender;
            w.SaveBounds(settings);
            if (!quitting && e.CloseReason == CloseReason.UserClosing && !settings.CloseHintShown)
            {
                // Fermer la fenêtre ne ferme pas le launcher : on le dit une fois
                tray.ShowBalloonTip(8000, T("Le launcher continue en arrière-plan"),
                    T("Tes serveurs continuent de tourner. Pour rouvrir le launcher ou tout arrêter : l'icône près de l'horloge."), ToolTipIcon.Info);
                settings.CloseHintShown = true;
            }
            settings.Save();
        }

        private void OnWindowResize(object sender, EventArgs e)
        {
            var w = (ClientWindow)sender;
            if (w.WindowState != FormWindowState.Minimized) return;
            var app = Json.Load<AppSettings>(AppSettings.FilePath);
            if (app == null || app.MinimizeToTray) w.Hide();
        }

        private void SetStatus(string text)
        {
            text = T(text);
            status = text;
            Ui(() => { if (window != null && !window.IsDisposed) window.ShowOverlay(text); });
        }

        // ───────── Lien avec le moteur ─────────

        private async Task RunAsync()
        {
            while (!quitting)
            {
                bool ok;
                try { ok = await link.EnsureEngineAsync(SetStatus, cts.Token); }
                catch (Exception ex) { ErrorLog.Write("Fenêtre", ex); ok = false; }
                if (quitting) break;
                if (!ok)
                {
                    SetStatus("Le launcher n'a pas pu démarrer.\n\nLe détail est noté dans le fichier erreurs.log, dans :\n" + AppSettings.AppDataFolder + "\n\nNouvel essai dans 15 secondes…");
                    await Delay(15000);
                    continue;
                }

                int pid = link.Endpoint.Pid;
                if (pid != connectedPid)
                {
                    // Nouveau moteur (premier démarrage, ou moteur redémarré) : on recharge l'interface
                    connectedPid = pid;
                    string url = link.LoginUrl, baseUrl = link.BaseUrl;
                    Ui(() => { if (window != null && !window.IsDisposed) window.Navigate(url, baseUrl); });
                }
                else Ui(() => { if (window != null && !window.IsDisposed) window.HideOverlay(); });

                try { await link.ListenAsync(OnEventAsync, cts.Token); }
                catch (Exception) { }
                if (quitting) break;

                // Liaison coupée : moteur arrêté, planté ou occupé. Il est relancé au tour suivant s'il ne tourne plus.
                SetStatus(link.EngineAlive() ? "Reconnexion au launcher…" : "Le launcher redémarre… Tes serveurs seront repris en main.");
                await Delay(1000);
            }
        }

        private async Task Delay(int ms)
        {
            try { await Task.Delay(ms, cts.Token); } catch (OperationCanceledException) { }
        }

        private Task OnEventAsync(JsonElement e)
        {
            string type = Str(e, "type");
            switch (type)
            {
                case "notify":
                    string title = Str(e, "title"), message = Str(e, "message"), level = Str(e, "level");
                    Ui(() => Notify(title, message, level));
                    break;
                case "native":
                    // Sans attendre : une boîte de dialogue ouverte ne doit pas bloquer les autres événements
                    var ignored = HandleNativeAsync(Str(e, "id"), Str(e, "op"), e.TryGetProperty("args", out var a) ? a : default);
                    break;
                case "show":
                    Ui(ShowWindow);
                    break;
                case "exit":
                    // Le launcher se ferme (on quitte, ou mise à jour) : la fenêtre aussi
                    quitting = true;
                    Ui(ExitAll);
                    break;
            }
            return Task.CompletedTask;
        }

        // ───────── Langue (celle choisie dans les Paramètres du launcher) ─────────

        private DateTime languageRead = DateTime.MinValue;

        /// <summary>Relit la langue choisie (fichier de réglages du launcher), au plus toutes les 5 secondes.</summary>
        private void RefreshLanguage()
        {
            if (DateTime.UtcNow - languageRead < TimeSpan.FromSeconds(5)) return;
            languageRead = DateTime.UtcNow;
            string lang = null;
            try
            {
                using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppSettings.FilePath)))
                    if (doc.RootElement.TryGetProperty("Language", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.String) lang = l.GetString();
            }
            catch { }
            Tr.Current = Tr.Normalize(lang) ?? Tr.SystemLanguage();
        }

        private static string T(string french) { return Tr.T(french); }

        /// <summary>Windows limite l'infobulle de l'icône à 127 caractères.</summary>
        private static string Short(string s) { return s.Length <= 127 ? s : s.Substring(0, 126) + "…"; }

        private void Notify(string title, string message, string level)
        {
            // Inutile si la fenêtre est sous les yeux de l'utilisateur
            if (window != null && !window.IsDisposed && window.Visible && window.WindowState != FormWindowState.Minimized && Form.ActiveForm == window) return;
            tray.ShowBalloonTip(5000, T(title ?? "Launcher de serveurs"), string.IsNullOrEmpty(message) ? " " : T(message),
                level == "error" ? ToolTipIcon.Error : level == "warning" ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        // ───────── Fonctions de Windows demandées par le moteur ─────────

        private async Task HandleNativeAsync(string id, string op, JsonElement args)
        {
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Ui(() =>
            {
                try { done.TrySetResult(RunNative(op, args)); }
                catch (Exception ex) { ErrorLog.Write("Fenêtre (" + op + ")", ex); done.TrySetResult(null); }
            });
            string result = await done.Task;
            if (!string.IsNullOrEmpty(id)) await link.ReplyAsync(id, result);
        }

        private string RunNative(string op, JsonElement a)
        {
            IWin32Window owner = window != null && !window.IsDisposed && window.Visible ? window : null;
            switch (op)
            {
                case "pickFolder":
                    using (var dlg = new FolderBrowserDialog { Description = Str(a, "description") ?? "", UseDescriptionForTitle = true, SelectedPath = Str(a, "initial") ?? "" })
                        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.SelectedPath : null;
                case "pickFile":
                    using (var dlg = new OpenFileDialog { Title = Str(a, "title") ?? "", InitialDirectory = Str(a, "initialDirectory") ?? "" })
                    {
                        try { dlg.Filter = Str(a, "filter") ?? ""; } catch (ArgumentException) { dlg.Filter = "Tous les fichiers|*.*"; }
                        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.FileName : null;
                    }
                case "saveFile":
                    string fileName = Str(a, "fileName") ?? "";
                    string ext = Path.GetExtension(fileName);
                    using (var dlg = new SaveFileDialog
                    {
                        Title = Str(a, "title") ?? "",
                        FileName = fileName,
                        Filter = (ext.Length > 0 ? "Fichier " + ext + "|*" + ext + "|" : "") + "Tous les fichiers|*.*",
                        InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                        OverwritePrompt = true,
                    })
                        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.FileName : null;
                case "copy":
                    try { Clipboard.SetText(string.IsNullOrEmpty(Str(a, "text")) ? " " : Str(a, "text")); } catch { }
                    return null;
                case "openFolder":
                    string path = Str(a, "path");
                    if (!string.IsNullOrWhiteSpace(path))
                        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
                    return null;
                case "open":
                    string target = Str(a, "target");
                    if (!string.IsNullOrWhiteSpace(target)) Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    return null;
            }
            return null;
        }

        private static string Str(JsonElement e, string name)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        // ───────── Quitter ─────────

        /// <summary>Quitter complètement le launcher : les serveurs sont arrêtés proprement, puis le moteur et la fenêtre se ferment.</summary>
        private async Task QuitAsync()
        {
            if (quitting) return;
            int running = await link.RunningCountAsync();
            if (running > 0)
            {
                IWin32Window owner = window != null && !window.IsDisposed && window.Visible ? window : null;
                RefreshLanguage();
                string question = running == 1
                    ? "1 serveur tourne : il va être arrêté proprement (le monde est sauvegardé), puis le launcher se fermera.\n\nContinuer ?"
                    : running + " serveurs tournent : ils vont être arrêtés proprement (les mondes sont sauvegardés), puis le launcher se fermera.\n\nContinuer ?";
                var r = MessageBox.Show(owner, T(question), T("Quitter le launcher"), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            quitting = true;
            tray.Text = Short(T("Launcher de serveurs — arrêt en cours…"));
            if (window != null && !window.IsDisposed) window.ShowOverlay(T("Arrêt des serveurs en cours…\n\nLe launcher se fermera tout seul ensuite."));
            if (!await link.PostAsync("desktop/quit")) { ExitAll(); return; }
            // Le moteur prévient quand il a fini (« exit ») ; par sécurité, on surveille aussi la fin de son processus
            await Task.Run(async () =>
            {
                var deadline = DateTime.UtcNow.AddMinutes(10);
                while (link.EngineAlive() && DateTime.UtcNow < deadline) await Task.Delay(500);
            });
            ExitAll();
        }

        private void ExitAll()
        {
            if (exited) return;
            exited = true;
            quitting = true;
            try { cts.Cancel(); } catch { }
            try { statusTimer.Stop(); } catch { }
            try { if (window != null && !window.IsDisposed) window.Close(); } catch { }
            try { tray.Visible = false; tray.Dispose(); } catch { }
            try { showEvent.Set(); } catch { }
            ExitThread();
        }

        private void Ui(Action action)
        {
            try
            {
                if (ui.IsDisposed) return;
                if (ui.InvokeRequired) ui.BeginInvoke(action);
                else action();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
