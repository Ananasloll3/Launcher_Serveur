using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Launcher_Serveur.Desktop
{
    /// <summary>
    /// Processus « moteur » (Launcher_Serveur.exe --moteur) : fait tourner les serveurs et tous les services, sans fenêtre.
    /// Il continue quand la fenêtre du launcher est fermée ; il s'arrête quand on quitte le launcher, ou quand Windows s'éteint
    /// (les serveurs sont alors arrêtés proprement, le monde est sauvegardé).
    /// </summary>
    internal static class EngineApp
    {
        public const string MutexName = @"Local\Launcher_Serveur_Moteur";

        /// <summary>Un moteur tourne-t-il déjà (ou est-il en train de démarrer) dans cette session ?</summary>
        public static bool IsRunning()
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(MutexName, out m)) return false;
            m.Dispose();
            return true;
        }

        /// <summary>
        /// « --suivre PID » (versions Debug, lancées depuis Visual Studio) : quand ce processus disparaît, le moteur
        /// arrête proprement les serveurs et se ferme, pour libérer les fichiers du programme avant la compilation suivante.
        /// </summary>
        private static void FollowParent(string[] args, EngineContext context)
        {
            int i = Array.FindIndex(args, a => string.Equals(a, "--suivre", StringComparison.OrdinalIgnoreCase));
            int pid;
            if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out pid)) return;
            new Thread(() =>
            {
                try
                {
                    using (var parent = System.Diagnostics.Process.GetProcessById(pid)) parent.WaitForExit();
                }
                catch (ArgumentException) { } // déjà parti
                context.QuitAsync().Wait();
            }) { IsBackground = true, Name = "Suivre la fenêtre" }.Start();
        }

        public static int Run(string[] args)
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) return 0; // déjà lancé : la fenêtre s'y connectera

                Engine engine;
                DesktopHost host;
                try
                {
                    engine = new Engine();
                    host = new DesktopHost(engine);
                    // L'interface est prête avant le démarrage des serveurs : la fenêtre peut se connecter tout de suite
                    Task.Run(() => host.StartAsync()).GetAwaiter().GetResult();
                    engine.Start();
                }
                catch (Exception ex)
                {
                    ErrorLog.Write("Démarrage du moteur", ex);
                    return 1;
                }
                var context = new EngineContext(engine, host);
                FollowParent(args, context);
                Application.Run(context);
                return 0;
            }
        }
    }

    /// <summary>Boucle du moteur : attend la demande de quitter, et la fin de session Windows.</summary>
    internal sealed class EngineContext : ApplicationContext
    {
        private readonly Engine engine;
        private readonly DesktopHost host;
        private readonly SessionWindow session;
        private int quitting;

        public EngineContext(Engine engine, DesktopHost host)
        {
            this.engine = engine;
            this.host = host;
            session = new SessionWindow(this);
            host.QuitRequested += () => { var ignored = Task.Run(QuitAsync); };
        }

        /// <summary>Quitter le launcher : les serveurs sont arrêtés proprement, les fenêtres fermées, puis le moteur s'arrête.</summary>
        public async Task QuitAsync()
        {
            if (Interlocked.Exchange(ref quitting, 1) == 1) return;
            try
            {
                await engine.StopAllServersAsync();
                await host.CloseClientsAsync(TimeSpan.FromSeconds(5));
                await host.StopAsync();
                engine.Dispose();
            }
            catch (Exception ex) { ErrorLog.Write("Arrêt du moteur", ex); }
            session.Invoke(ExitThread);
        }

        /// <summary>Windows s'éteint ou la session se ferme : arrêt propre des serveurs avant de laisser partir Windows.</summary>
        internal void OnSessionEnding(IntPtr hwnd)
        {
            if (Interlocked.Exchange(ref quitting, 1) == 1) return;
            bool blocked = false;
            try
            {
                if (engine.RunningCount > 0)
                    blocked = ShutdownBlockReasonCreate(hwnd, "Arrêt propre des serveurs de jeu (sauvegarde des mondes)…");
                // Hors du fil de la fenêtre : ces tâches ne doivent pas avoir besoin de lui pendant qu'il attend
                Task.Run(async () =>
                {
                    await engine.StopAllServersAsync();
                    await host.CloseClientsAsync(TimeSpan.FromSeconds(2));
                    await host.StopAsync();
                    engine.Dispose();
                }).GetAwaiter().GetResult();
            }
            catch (Exception ex) { ErrorLog.Write("Fin de session Windows", ex); }
            finally
            {
                if (blocked) ShutdownBlockReasonDestroy(hwnd);
            }
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) session.DestroyHandle();
            base.Dispose(disposing);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string reason);

        [DllImport("user32.dll")]
        private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

        /// <summary>
        /// Fenêtre invisible : Windows prévient les fenêtres (pas les processus) qu'il va s'éteindre.
        /// Elle sert aussi à revenir sur le fil principal du moteur.
        /// </summary>
        private sealed class SessionWindow : NativeWindow
        {
            private const int WM_QUERYENDSESSION = 0x0011;
            private const int WM_ENDSESSION = 0x0016;
            private const int WM_APP_INVOKE = 0x8000 + 1;
            private readonly EngineContext owner;
            private readonly System.Collections.Concurrent.ConcurrentQueue<Action> queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();

            public SessionWindow(EngineContext owner)
            {
                this.owner = owner;
                // Fenêtre de premier niveau (jamais affichée) : seules celles-ci reçoivent les messages de fin de session
                CreateHandle(new CreateParams { Caption = "Launcher_Serveur_Moteur" });
            }

            public void Invoke(Action action)
            {
                queue.Enqueue(action);
                PostMessage(Handle, WM_APP_INVOKE, IntPtr.Zero, IntPtr.Zero);
            }

            protected override void WndProc(ref Message m)
            {
                switch (m.Msg)
                {
                    case WM_QUERYENDSESSION:
                        m.Result = new IntPtr(1); // d'accord pour s'éteindre… après l'arrêt propre (WM_ENDSESSION)
                        return;
                    case WM_ENDSESSION:
                        if (m.WParam != IntPtr.Zero) owner.OnSessionEnding(Handle);
                        m.Result = IntPtr.Zero;
                        return;
                    case WM_APP_INVOKE:
                        Action a;
                        while (queue.TryDequeue(out a)) { try { a(); } catch (Exception ex) { ErrorLog.Write("Moteur", ex); } }
                        return;
                }
                base.WndProc(ref m);
            }

            [DllImport("user32.dll")]
            private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        }
    }
}
