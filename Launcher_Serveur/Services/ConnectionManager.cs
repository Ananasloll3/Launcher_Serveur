using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Les autres machines (launchers d'amis, ou tes propres machines comme un serveur Linux) :
    /// connexion, et pour celles marquées « garder connecté », connexion au démarrage et reconnexion automatique.
    /// Vit dans le moteur : les connexions restent ouvertes quand la fenêtre est fermée.
    /// </summary>
    public class ConnectionManager : IDisposable
    {
        private readonly AppSettings app;
        private readonly AppState state;
        private readonly NotificationService notifications;
        private readonly ConcurrentDictionary<string, CancellationTokenSource> loops = new ConcurrentDictionary<string, CancellationTokenSource>();
        private readonly ConcurrentDictionary<string, bool> hooked = new ConcurrentDictionary<string, bool>();
        private bool disposed;

        /// <summary>Message pour la fenêtre (toast) : texte, niveau (« info », « success », « warning »).</summary>
        public event Action<string, string> Notice;

        public ConnectionManager(AppSettings app, AppState state, NotificationService notifications)
        {
            this.app = app;
            this.state = state;
            this.notifications = notifications;
        }

        /// <summary>Au démarrage : les machines « garder connecté » apparaissent tout de suite et se connectent.</summary>
        public void StartAuto()
        {
            foreach (var c in app.SavedConnections.Where(x => x.KeepConnected).ToList()) Keep(c);
        }

        /// <summary>Connexion demandée par la personne. Lève une exception si elle échoue.</summary>
        public async Task<RemoteServerHost> ConnectAsync(SavedConnection c, Action<string> status)
        {
            var host = state.FindRemote(c.Id);
            if (host != null && host.Connected) return host;
            if (host != null) StopLoop(host.Id);

            var client = await OpenAsync(c, status);
            if (host == null)
            {
                host = new RemoteServerHost(client, c);
                await host.RefreshAsync();
                Watch(host);
                state.AddHost(host);
            }
            else await host.SwapAsync(client);
            Remember(c, client);
            if (c.KeepConnected) StartLoop(host);
            return host;
        }

        /// <summary>« Se déconnecter » : la machine disparaît jusqu'à la prochaine connexion (ou au prochain démarrage si elle est gardée).</summary>
        public void Disconnect(RemoteServerHost host)
        {
            StopLoop(host.Id);
            bool ignored;
            hooked.TryRemove(host.Id, out ignored);
            state.RemoveHost(host);
        }

        /// <summary>Réessayer tout de suite (bouton ↻).</summary>
        public void RetryNow(RemoteServerHost host)
        {
            if (host.Connected) return;
            StartLoop(host, true);
        }

        /// <summary>Change l'option « garder connecté » et l'applique tout de suite.</summary>
        public void SetKeep(SavedConnection c, bool keep)
        {
            c.KeepConnected = keep;
            app.Save();
            var host = state.FindRemote(c.Id);
            if (keep)
            {
                if (host == null) Keep(c);
                else if (!host.Connected) StartLoop(host, true);
            }
            else if (host != null && !host.Connected)
            {
                // Plus gardée et pas connectée : elle n'a plus rien à faire dans la liste
                Disconnect(host);
            }
            else if (host != null) StopLoop(host.Id);
        }

        /// <summary>La connexion est supprimée de la liste.</summary>
        public void Forget(SavedConnection c)
        {
            var host = state.FindRemote(c.Id);
            if (host != null) Disconnect(host);
        }

        // ───────────────────────── Interne ─────────────────────────

        private void Keep(SavedConnection c)
        {
            var host = state.FindRemote(c.Id);
            if (host == null)
            {
                InviteCode invite;
                try { invite = InviteCode.Decode(c.Code); }
                catch { return; }
                // Pas encore connectée : elle est affichée « Connexion… » en attendant
                host = new RemoteServerHost(new RemoteClient(invite), c);
                host.SetStatus("Connexion…");
                Watch(host);
                state.AddHost(host);
            }
            StartLoop(host, true);
        }

        private static async Task<RemoteClient> OpenAsync(SavedConnection c, Action<string> status)
        {
            var invite = InviteCode.Decode(c.Code);
            var client = new RemoteClient(invite);
            try
            {
                await client.ConnectAsync(c.PreferredMethod, c.ExtraAddress, status);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private void Remember(SavedConnection c, RemoteClient client)
        {
            c.LastConnected = DateTime.Now;
            c.LastRole = client.Role.ToString();
            try { app.Save(); } catch { }
        }

        private void Watch(RemoteServerHost host)
        {
            if (!hooked.TryAdd(host.Id, true)) return;
            host.Disconnected += () => OnDisconnected(host);
            host.Alert += a =>
            {
                if (notifications == null || a == null) return;
                string title = host.Title + " · " + a.Title + (a.Server != null ? " — " + a.Server : "");
                notifications.ShowPopup(title, a.Message, a.Level == "critical" ? "error" : "warning");
            };
        }

        private void OnDisconnected(RemoteServerHost host)
        {
            if (disposed || !state.Hosts.Contains(host)) return;
            if (host.Connection.KeepConnected)
            {
                host.SetStatus("Connexion perdue · reconnexion…");
                // La page d'un de ses serveurs ne peut plus rien afficher : retour au tableau de bord
                if (state.SelectedHost == host && state.View == View.Server) state.Show(View.Home);
                SafeEvents.Raise(Notice, "Connexion perdue avec « " + host.Title + " » : reconnexion automatique…", "warning");
                if (notifications != null) notifications.ShowPopup(host.Title, "Connexion perdue : reconnexion automatique…", "warning");
                StartLoop(host);
            }
            else
            {
                SafeEvents.Raise(Notice, "Connexion perdue avec « " + host.Title + " ».", "warning");
                bool ignored;
                hooked.TryRemove(host.Id, out ignored);
                state.RemoveHost(host);
            }
        }

        private void StopLoop(string id)
        {
            CancellationTokenSource cts;
            if (loops.TryRemove(id, out cts)) { try { cts.Cancel(); } catch { } }
        }

        /// <summary>Essaie de (re)connecter la machine jusqu'à ce que ça marche : 5 s, 10 s, 20 s, 30 s puis toutes les minutes.</summary>
        private void StartLoop(RemoteServerHost host, bool now = false)
        {
            StopLoop(host.Id);
            var cts = new CancellationTokenSource();
            loops[host.Id] = cts;
            var token = cts.Token;
            Task.Run(async () =>
            {
                int[] delays = { 5, 10, 20, 30, 60 };
                int attempt = 0;
                bool wasLost = !now;
                if (!now)
                {
                    try { await Task.Delay(2000, token); } catch { return; }
                }
                while (!token.IsCancellationRequested && !disposed)
                {
                    if (host.Connected) break;
                    if (!state.Hosts.Contains(host)) break;
                    host.SetStatus("Connexion…");
                    try
                    {
                        var client = await OpenAsync(host.Connection, null);
                        if (token.IsCancellationRequested) { client.Dispose(); break; }
                        await host.SwapAsync(client);
                        Remember(host.Connection, client);
                        if (wasLost)
                        {
                            SafeEvents.Raise(Notice, "Reconnecté à « " + host.Title + " ».", "success");
                            if (notifications != null) notifications.ShowPopup(host.Title, "Connexion retrouvée.", "info");
                        }
                        break;
                    }
                    catch (AuthRefusedException ex)
                    {
                        // Code retiré ou changé : inutile d'insister
                        host.SetStatus("Accès refusé : " + ex.Message);
                        break;
                    }
                    catch (Exception)
                    {
                        int wait = delays[Math.Min(attempt, delays.Length - 1)];
                        attempt++;
                        wasLost = true;
                        host.SetStatus("Hors ligne · nouvel essai dans " + wait + " s");
                        try { await Task.Delay(wait * 1000, token); } catch { break; }
                    }
                }
                CancellationTokenSource mine;
                if (loops.TryGetValue(host.Id, out mine) && mine == cts) loops.TryRemove(host.Id, out mine);
            });
        }

        public void Dispose()
        {
            disposed = true;
            foreach (var id in loops.Keys.ToList()) StopLoop(id);
        }
    }
}
