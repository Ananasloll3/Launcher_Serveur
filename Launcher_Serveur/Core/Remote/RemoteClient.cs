using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Remote
{
    public class RemoteException : Exception
    {
        public RemoteException(string message) : base(message) { }
    }

    /// <summary>L'hôte a refusé le code : inutile d'essayer d'autres adresses.</summary>
    public class AuthRefusedException : RemoteException
    {
        public AuthRefusedException(string message) : base(message) { }
    }

    /// <summary>
    /// Connexion à un launcher ami. Essaie chaque adresse de l'invitation (réseau local, Hamachi, VPN, Internet…)
    /// et vérifie que le certificat est bien celui de l'hôte (empreinte contenue dans le code).
    /// </summary>
    public class RemoteClient : IDisposable
    {
        public InviteCode Invite { get; private set; }
        public string ConnectedAddress { get; private set; }
        public string ConnectedMethod { get; private set; }
        public RemoteRole Role { get; private set; }
        public string HostName { get; private set; }
        public string UserName { get; private set; }

        public event Action<RemoteMessage> EventReceived;
        public event Action Disconnected;

        private TcpClient tcp;
        private JsonChannel channel;
        private int nextId = 1;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<RemoteMessage>> waiting =
            new ConcurrentDictionary<int, TaskCompletionSource<RemoteMessage>>();
        private volatile bool disposed;
        private volatile bool connected;

        public RemoteClient(InviteCode invite)
        {
            Invite = invite;
        }

        public bool IsConnected { get { return connected && channel != null && !channel.IsClosed; } }

        /// <summary>Adresses à essayer, dans l'ordre, selon la méthode choisie.</summary>
        public static List<InviteAddress> Candidates(InviteCode invite, string method, string extraAddress)
        {
            var list = new List<InviteAddress>();
            if (!string.IsNullOrWhiteSpace(extraAddress))
                list.Add(new InviteAddress { Method = ConnectionMethods.Custom, Host = extraAddress.Trim() });
            var fromInvite = invite.Addresses.OrderBy(a => ConnectionMethods.Order(a.Method)).ToList();
            if (string.IsNullOrEmpty(method) || method == ConnectionMethods.Auto) list.AddRange(fromInvite);
            else list.AddRange(fromInvite.Where(a => a.Method == method));
            return list;
        }

        public async Task ConnectAsync(string method, string extraAddress, Action<string> status)
        {
            var candidates = Candidates(Invite, method, extraAddress);
            if (candidates.Count == 0) throw new RemoteException("Aucune adresse pour la méthode « " + method + " ». Choisis « Automatique » ou ajoute une adresse.");

            var errors = new List<string>();
            foreach (var c in candidates)
            {
                string host;
                int port;
                ConnectionMethods.SplitHostPort(c.Host, Invite.Port, out host, out port);
                if (status != null) status("Connexion via " + c.Method + " (" + host + ":" + port + ")…");
                try
                {
                    await ConnectToAsync(host, port);
                    ConnectedAddress = host + ":" + port;
                    ConnectedMethod = c.Method;
                    return;
                }
                catch (AuthRefusedException) { Close(); throw; }
                catch (Exception ex)
                {
                    Close();
                    errors.Add(c.Method + " (" + host + ") : " + (ex is TimeoutException ? "pas de réponse" : ex.Message));
                }
            }
            throw new RemoteException("Impossible de joindre l'hôte :\n• " + string.Join("\n• ", errors) +
                "\n\nVérifie que l'accès à distance est activé chez lui, que vous êtes sur le même réseau VPN (Hamachi…), ou que le port " + Invite.Port + " est ouvert sur sa box.");
        }

        private async Task ConnectToAsync(string host, int port)
        {
            tcp = new TcpClient { NoDelay = true };
            var connect = tcp.ConnectAsync(host, port);
            if (await Task.WhenAny(connect, Task.Delay(5000)) != connect) throw new TimeoutException();
            await connect;

            string expected = Invite.Fingerprint.ToLowerInvariant();
            var ssl = new SslStream(tcp.GetStream(), false, (sender, cert, chain, errors) =>
                cert != null && RemoteCertificate.Fingerprint(cert) == expected);
            var auth = ssl.AuthenticateAsClientAsync("launcher-serveurs", null, SslProtocols.Tls12 | SslProtocols.Tls13, false);
            if (await Task.WhenAny(auth, Task.Delay(8000)) != auth) throw new TimeoutException();
            try { await auth; }
            catch (AuthenticationException) { throw new Exception("certificat inattendu (ce n'est pas le bon PC, ou l'hôte a réinstallé le launcher : demande un nouveau code)"); }

            channel = new JsonChannel(ssl);
            channel.Closed += OnChannelClosed;
            var readLoop = Task.Run(ReadLoop);

            var hello = await RequestRaw(new RemoteMessage { Cmd = "auth", Args = new RemoteArgs { Token = Invite.Token } }, 10000);
            if (!hello.Ok) throw new AuthRefusedException(hello.Error ?? "Connexion refusée.");
            var info = hello.DataAs<Dictionary<string, string>>() ?? new Dictionary<string, string>();
            string v;
            Role = Roles.Parse(info.TryGetValue("role", out v) ? v : null);
            HostName = info.TryGetValue("host", out v) ? v : Invite.HostName;
            UserName = info.TryGetValue("user", out v) ? v : Invite.UserName;
            connected = true;
        }

        private async Task ReadLoop()
        {
            var ch = channel;
            try
            {
                while (ch != null && !ch.IsClosed)
                {
                    var msg = await ch.ReadAsync();
                    if (msg == null) break;
                    if (!string.IsNullOrEmpty(msg.Event))
                    {
                        var h = EventReceived;
                        if (h != null) { try { h(msg); } catch { } }
                        continue;
                    }
                    TaskCompletionSource<RemoteMessage> tcs;
                    if (waiting.TryRemove(msg.Id, out tcs)) tcs.TrySetResult(msg);
                }
            }
            catch { }
            if (ch != null) ch.Close();
        }

        private void OnChannelClosed()
        {
            foreach (var kv in waiting.ToArray())
            {
                TaskCompletionSource<RemoteMessage> tcs;
                if (waiting.TryRemove(kv.Key, out tcs)) tcs.TrySetException(new RemoteException("Connexion perdue."));
            }
            if (!disposed && connected)
            {
                connected = false;
                var h = Disconnected;
                if (h != null) { try { h(); } catch { } }
            }
        }

        private async Task<RemoteMessage> RequestRaw(RemoteMessage msg, int timeoutMs)
        {
            var ch = channel;
            if (ch == null || ch.IsClosed) throw new RemoteException("Pas connecté.");
            msg.Id = Interlocked.Increment(ref nextId);
            var tcs = new TaskCompletionSource<RemoteMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting[msg.Id] = tcs;
            ch.Send(msg);
            if (await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)) != tcs.Task)
            {
                waiting.TryRemove(msg.Id, out tcs);
                throw new RemoteException("L'hôte ne répond pas.");
            }
            return await tcs.Task;
        }

        /// <summary>Envoie une commande. Lève RemoteException avec le message de l'hôte en cas de refus.</summary>
        private static readonly HashSet<string> SlowCommands = new HashSet<string> { "addons", "addonsearch", "addoninstall", "addonupdate" };

        public async Task<RemoteMessage> RequestAsync(string cmd, string server = null, RemoteArgs args = null, int timeoutMs = 0)
        {
            if (timeoutMs <= 0) timeoutMs = SlowCommands.Contains(cmd) ? 300000 : 30000;
            var answer = await RequestRaw(new RemoteMessage { Cmd = cmd, Server = server, Args = args }, timeoutMs);
            if (!answer.Ok) throw new RemoteException(answer.Error ?? "Refusé.");
            return answer;
        }

        public async Task<T> RequestAsync<T>(string cmd, string server = null, RemoteArgs args = null)
        {
            return (await RequestAsync(cmd, server, args)).DataAs<T>();
        }

        private void Close()
        {
            try { if (channel != null) channel.Close(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
            channel = null;
            tcp = null;
        }

        public void Dispose()
        {
            disposed = true;
            connected = false;
            Close();
        }
    }
}
