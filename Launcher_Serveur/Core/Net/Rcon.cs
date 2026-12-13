using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Net
{
    /// <summary>
    /// Client de console à distance. Beaucoup de serveurs ne lisent pas leur console (Palworld, ARK, jeux Source…)
    /// mais acceptent des commandes via RCON : c'est ce qui permet la liste des joueurs, les annonces et l'arrêt propre.
    /// </summary>
    public abstract class RconClient : IDisposable
    {
        protected readonly string Host;
        protected readonly int Port;
        protected readonly string Password;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        protected RconClient(string host, int port, string password)
        {
            Host = host;
            Port = port;
            Password = password ?? "";
        }

        /// <summary>source (Valve RCON : ARK, Palworld, Source, Minecraft…), webrcon (Rust) ou telnet (7 Days to Die).</summary>
        public static RconClient Create(string type, string host, int port, string password)
        {
            switch ((type ?? "").ToLowerInvariant())
            {
                case "webrcon": return new WebRconClient(host, port, password);
                case "telnet": return new TelnetRconClient(host, port, password);
                default: return new SourceRconClient(host, port, password);
            }
        }

        /// <summary>Envoie une commande et retourne la réponse. Se (re)connecte automatiquement.</summary>
        public async Task<string> ExecuteAsync(string command, int timeoutMs = 5000)
        {
            await gate.WaitAsync();
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        if (!IsConnected) await ConnectAsync(timeoutMs);
                        return await SendAsync(command, timeoutMs);
                    }
                    catch (RconAuthException) { Close(); throw; }
                    catch
                    {
                        Close();
                        if (attempt == 1) throw;
                    }
                }
                return "";
            }
            finally
            {
                gate.Release();
            }
        }

        protected abstract bool IsConnected { get; }
        protected abstract Task ConnectAsync(int timeoutMs);
        protected abstract Task<string> SendAsync(string command, int timeoutMs);
        protected abstract void Close();

        public void Dispose()
        {
            try { Close(); } catch { }
        }

        protected static async Task<T> WithTimeout<T>(Task<T> task, int timeoutMs)
        {
            if (await Task.WhenAny(task, Task.Delay(timeoutMs)) != task) throw new TimeoutException("Pas de réponse du serveur (RCON).");
            return await task;
        }

        protected static async Task WithTimeout(Task task, int timeoutMs)
        {
            if (await Task.WhenAny(task, Task.Delay(timeoutMs)) != task) throw new TimeoutException("Pas de réponse du serveur (RCON).");
            await task;
        }
    }

    public class RconAuthException : Exception
    {
        public RconAuthException() : base("Mot de passe RCON refusé.") { }
    }

    // ─────────────────────────────── RCON Source (Valve) ───────────────────────────────

    public class SourceRconClient : RconClient
    {
        private TcpClient tcp;
        private NetworkStream stream;
        private int nextId = 1;

        private const int Auth = 3, AuthResponse = 2, ExecCommand = 2;

        public SourceRconClient(string host, int port, string password) : base(host, port, password) { }

        protected override bool IsConnected { get { return tcp != null && tcp.Connected && stream != null; } }

        protected override async Task ConnectAsync(int timeoutMs)
        {
            Close();
            tcp = new TcpClient();
            await WithTimeout(tcp.ConnectAsync(Host, Port), timeoutMs);
            stream = tcp.GetStream();

            int id = nextId++;
            await WritePacket(id, Auth, Password);
            // Le serveur peut d'abord renvoyer un paquet vide, puis la réponse d'authentification
            for (int i = 0; i < 3; i++)
            {
                var p = await WithTimeout(NextPacket(), timeoutMs);
                if (p.Type == AuthResponse)
                {
                    if (p.Id == -1) throw new RconAuthException();
                    return;
                }
            }
            throw new IOException("Réponse d'authentification RCON invalide.");
        }

        protected override async Task<string> SendAsync(string command, int timeoutMs)
        {
            int id = nextId++;
            await WritePacket(id, ExecCommand, command);
            var sb = new StringBuilder();
            Packet first;
            // Ignore les éventuels restes d'une commande précédente
            do { first = await WithTimeout(NextPacket(), timeoutMs); } while (first.Id != id && first.Id != 0 && first.Id < id);
            sb.Append(first.Body);
            // Les grosses réponses arrivent en plusieurs paquets : on lit tant qu'il en arrive rapidement
            while (true)
            {
                var more = NextPacket();
                if (await Task.WhenAny(more, Task.Delay(250)) != more)
                {
                    // Plus rien pour l'instant : cette lecture servira pour la prochaine réponse
                    pendingRead = more;
                    break;
                }
                sb.Append((await more).Body);
            }
            return sb.ToString();
        }

        private Task<Packet> pendingRead;

        private Task<Packet> NextPacket()
        {
            var t = pendingRead ?? ReadPacket();
            pendingRead = null;
            return t;
        }

        private async Task WritePacket(int id, int type, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body ?? "");
            int size = 4 + 4 + payload.Length + 2;
            var buffer = new byte[4 + size];
            BitConverter.GetBytes(size).CopyTo(buffer, 0);
            BitConverter.GetBytes(id).CopyTo(buffer, 4);
            BitConverter.GetBytes(type).CopyTo(buffer, 8);
            payload.CopyTo(buffer, 12);
            await stream.WriteAsync(buffer, 0, buffer.Length);
        }

        private struct Packet
        {
            public int Id, Type;
            public string Body;
        }

        private async Task<Packet> ReadPacket()
        {
            byte[] header = await ReadExactly(4);
            int size = BitConverter.ToInt32(header, 0);
            if (size < 10 || size > 1024 * 1024) throw new IOException("Paquet RCON invalide.");
            byte[] data = await ReadExactly(size);
            int bodyLength = Math.Max(0, size - 10);
            return new Packet
            {
                Id = BitConverter.ToInt32(data, 0),
                Type = BitConverter.ToInt32(data, 4),
                Body = Encoding.UTF8.GetString(data, 8, bodyLength),
            };
        }

        private async Task<byte[]> ReadExactly(int count)
        {
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(buffer, read, count - read);
                if (n == 0) throw new IOException("Connexion RCON fermée.");
                read += n;
            }
            return buffer;
        }

        protected override void Close()
        {
            pendingRead = null;
            try { if (stream != null) stream.Dispose(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
            stream = null;
            tcp = null;
        }
    }

    // ─────────────────────────────── WebRCON (Rust) ───────────────────────────────

    public class WebRconClient : RconClient
    {
        private ClientWebSocket socket;
        private int nextId = 1000;

        public WebRconClient(string host, int port, string password) : base(host, port, password) { }

        protected override bool IsConnected { get { return socket != null && socket.State == WebSocketState.Open; } }

        protected override async Task ConnectAsync(int timeoutMs)
        {
            Close();
            socket = new ClientWebSocket();
            var uri = new Uri("ws://" + Host + ":" + Port + "/" + Uri.EscapeDataString(Password));
            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                try { await socket.ConnectAsync(uri, cts.Token); }
                catch (WebSocketException) { throw new RconAuthException(); }
            }
        }

        protected override async Task<string> SendAsync(string command, int timeoutMs)
        {
            int id = nextId++;
            string msg = Json.Serialize(new Dictionary<string, object> { { "Identifier", id }, { "Message", command }, { "Name", "Launcher" } }, false);
            var bytes = Encoding.UTF8.GetBytes(msg);
            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);
                // Rust envoie aussi ses logs sur la même connexion : on attend la réponse qui porte notre identifiant
                while (true)
                {
                    string text = await ReceiveText(cts.Token);
                    var data = Json.ParseObject(text);
                    if (data == null) continue;
                    object ident;
                    if (data.TryGetValue("Identifier", out ident) && Convert.ToInt32(ident) == id)
                    {
                        object m;
                        return data.TryGetValue("Message", out m) ? Convert.ToString(m) : "";
                    }
                }
            }
        }

        private async Task<string> ReceiveText(CancellationToken token)
        {
            var buffer = new byte[16384];
            using (var ms = new MemoryStream())
            {
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                    if (result.MessageType == WebSocketMessageType.Close) throw new IOException("WebRCON fermé.");
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        protected override void Close()
        {
            try { if (socket != null) socket.Abort(); } catch { }
            try { if (socket != null) socket.Dispose(); } catch { }
            socket = null;
        }
    }

    // ─────────────────────────────── Telnet (7 Days to Die) ───────────────────────────────

    public class TelnetRconClient : RconClient
    {
        private TcpClient tcp;
        private NetworkStream stream;
        private readonly byte[] buffer = new byte[8192];

        public TelnetRconClient(string host, int port, string password) : base(host, port, password) { }

        protected override bool IsConnected { get { return tcp != null && tcp.Connected && stream != null; } }

        protected override async Task ConnectAsync(int timeoutMs)
        {
            Close();
            tcp = new TcpClient();
            await WithTimeout(tcp.ConnectAsync(Host, Port), timeoutMs);
            stream = tcp.GetStream();
            string welcome = await ReadUntilIdle(timeoutMs, 400);
            if (welcome.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                await WriteLine(Password);
                string answer = await ReadUntilIdle(timeoutMs, 400);
                if (Regex.IsMatch(answer, "incorrect|wrong|failed", RegexOptions.IgnoreCase)) throw new RconAuthException();
            }
        }

        protected override async Task<string> SendAsync(string command, int timeoutMs)
        {
            // Vide ce qui est déjà arrivé (les logs du serveur défilent aussi sur le telnet)
            if (pending != null && pending.IsCompleted) { try { await pending; } catch { } pending = null; }
            await WriteLine(command);
            return await ReadUntilIdle(timeoutMs, 500);
        }

        private async Task WriteLine(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text + "\r\n");
            await stream.WriteAsync(bytes, 0, bytes.Length);
        }

        /// <summary>Lit jusqu'à ce que plus rien n'arrive pendant idleMs.</summary>
        private async Task<string> ReadUntilIdle(int timeoutMs, int idleMs)
        {
            var sb = new StringBuilder();
            DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < deadline)
            {
                var read = pending ?? stream.ReadAsync(buffer, 0, buffer.Length);
                pending = null;
                int wait = sb.Length > 0 ? idleMs : Math.Max(1, (int)(deadline - DateTime.Now).TotalMilliseconds);
                if (await Task.WhenAny(read, Task.Delay(wait)) != read)
                {
                    pending = read; // sera réutilisée à la prochaine lecture
                    break;
                }
                int n = await read;
                if (n == 0) throw new IOException("Telnet fermé.");
                sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
            return sb.ToString();
        }

        private Task<int> pending;

        protected override void Close()
        {
            pending = null;
            try { if (stream != null) stream.Dispose(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
            stream = null;
            tcp = null;
        }
    }
}
