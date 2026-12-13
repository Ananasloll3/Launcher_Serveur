using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// « Faux » serveur Minecraft Java qui occupe le port pendant que le vrai serveur dort.
    /// - Dans la liste des serveurs du jeu, il s'affiche « en veille ».
    /// - Quand un joueur essaie de se connecter, il réveille le vrai serveur et lui dit de revenir dans quelques secondes.
    /// </summary>
    public class WakeDecision
    {
        public string Message { get; set; }
        /// <summary>Réveil à lancer quand le joueur s'est déconnecté (null = pas de réveil).</summary>
        public Action Wake { get; set; }
    }

    public class SleepListener : IDisposable
    {
        private readonly int port;
        private readonly Func<string> motd;
        private readonly Func<string> favicon;
        private readonly Func<string, WakeDecision> onLogin;
        private TcpListener listener;
        private CancellationTokenSource cts;

        public int Port { get { return port; } }
        public bool Running { get { return listener != null; } }

        /// <param name="onLogin">Appelé avec le pseudo du joueur : message à lui afficher, et action de réveil
        /// lancée une fois sa connexion fermée (le port doit être entièrement libre).</param>
        public SleepListener(int port, Func<string> motd, Func<string> favicon, Func<string, WakeDecision> onLogin)
        {
            this.port = port;
            this.motd = motd;
            this.favicon = favicon;
            this.onLogin = onLogin;
        }

        public void Start()
        {
            if (listener != null) return;
            var l = new TcpListener(IPAddress.Any, port);
            l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            l.Start();
            listener = l;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Task.Run(() => AcceptLoop(l, token));
        }

        public void Stop()
        {
            var l = listener;
            listener = null;
            if (l == null) return;
            try { cts.Cancel(); } catch { }
            try { l.Stop(); } catch { }
        }

        public void Dispose() { Stop(); }

        private async Task AcceptLoop(TcpListener l, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await l.AcceptTcpClientAsync(token); }
                catch { return; }
                var ignored = Task.Run(() => Handle(client));
            }
        }

        private async Task Handle(TcpClient client)
        {
            Action afterClose = null;
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = client.SendTimeout = 5000;
                    var stream = client.GetStream();
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                    {
                        // Handshake : id 0, protocole, adresse, port, état suivant (1 = statut, 2 = connexion, 3 = transfert)
                        var hs = await ReadPacket(stream, timeout.Token);
                        if (hs == null || ReadVarInt(hs) != 0x00) return;
                        int protocol = ReadVarInt(hs);
                        ReadString(hs);
                        hs.ReadByte(); hs.ReadByte();
                        int next = ReadVarInt(hs);

                        if (next == 1)
                        {
                            // Requête de statut (liste des serveurs)
                            var req = await ReadPacket(stream, timeout.Token);
                            if (req == null || ReadVarInt(req) != 0x00) return;
                            await WritePacket(stream, 0x00, StringBytes(StatusJson(protocol)));
                            // Ping → pong (affiche la latence dans la liste)
                            var ping = await ReadPacket(stream, timeout.Token);
                            if (ping != null && ReadVarInt(ping) == 0x01)
                            {
                                var payload = new byte[8];
                                ping.Read(payload, 0, 8);
                                await WritePacket(stream, 0x01, payload);
                            }
                        }
                        else if (next == 2 || next == 3)
                        {
                            // Connexion d'un joueur : Login Start contient son pseudo
                            string player = "un joueur";
                            var login = await ReadPacket(stream, timeout.Token);
                            if (login != null && ReadVarInt(login) == 0x00)
                            {
                                try { string n = ReadString(login); if (!string.IsNullOrWhiteSpace(n) && n.Length <= 16) player = n; } catch { }
                            }
                            var decision = onLogin(player) ?? new WakeDecision();
                            afterClose = decision.Wake;
                            await WritePacket(stream, 0x00, StringBytes(Json.Serialize(new { text = decision.Message ?? "" }, false)));
                        }
                    }
                    // On laisse le joueur fermer en premier : si c'est nous, le système garde le port
                    // réservé un moment (TIME_WAIT) et le vrai serveur ne pourrait pas démarrer dessus.
                    await WaitForClientClose(stream);
                }
                catch { /* client parti ou paquet invalide : on ignore */ }
            }
            if (afterClose != null)
            {
                try { afterClose(); } catch { }
            }
        }

        private string StatusJson(int protocol)
        {
            string icon = null;
            try { icon = favicon(); } catch { }
            var status = new System.Collections.Generic.Dictionary<string, object>
            {
                { "version", new { name = "En veille", protocol = protocol } },
                { "players", new { max = 0, online = 0 } },
                { "description", new { text = motd() ?? "" } },
            };
            if (!string.IsNullOrEmpty(icon)) status["favicon"] = icon;
            return Json.Serialize(status, false);
        }

        private static async Task WaitForClientClose(Stream s)
        {
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                {
                    var buffer = new byte[256];
                    while (await s.ReadAsync(buffer, 0, buffer.Length, cts.Token) > 0) { }
                }
            }
            catch { }
        }

        // ───────────────────────── Protocole Minecraft ─────────────────────────

        private static async Task<MemoryStream> ReadPacket(Stream s, CancellationToken token)
        {
            int length = 0, shift = 0;
            var one = new byte[1];
            while (true)
            {
                if (await s.ReadAsync(one, 0, 1, token) != 1) return null;
                // Ancien ping (versions avant 1.7) : on ne répond pas
                if (shift == 0 && one[0] == 0xFE) return null;
                length |= (one[0] & 0x7F) << shift;
                if ((one[0] & 0x80) == 0) break;
                shift += 7;
                if (shift > 21) return null;
            }
            if (length <= 0 || length > 32768) return null;
            var buffer = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = await s.ReadAsync(buffer, read, length - read, token);
                if (n <= 0) return null;
                read += n;
            }
            return new MemoryStream(buffer);
        }

        private static async Task WritePacket(Stream s, int id, byte[] data)
        {
            var body = new MemoryStream();
            WriteVarInt(body, id);
            body.Write(data, 0, data.Length);
            var packet = new MemoryStream();
            WriteVarInt(packet, (int)body.Length);
            body.Position = 0;
            body.CopyTo(packet);
            var bytes = packet.ToArray();
            await s.WriteAsync(bytes, 0, bytes.Length);
            await s.FlushAsync();
        }

        private static int ReadVarInt(Stream s)
        {
            int value = 0, shift = 0, b;
            do
            {
                b = s.ReadByte();
                if (b < 0) throw new EndOfStreamException();
                value |= (b & 0x7F) << shift;
                shift += 7;
                if (shift > 35) throw new InvalidDataException();
            } while ((b & 0x80) != 0);
            return value;
        }

        private static void WriteVarInt(Stream s, int value)
        {
            uint v = (uint)value;
            do
            {
                byte b = (byte)(v & 0x7F);
                v >>= 7;
                if (v != 0) b |= 0x80;
                s.WriteByte(b);
            } while (v != 0);
        }

        private static string ReadString(Stream s)
        {
            int len = ReadVarInt(s);
            if (len < 0 || len > 32767 * 4) throw new InvalidDataException();
            var buf = new byte[len];
            if (s.Read(buf, 0, len) != len) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(buf);
        }

        private static byte[] StringBytes(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var ms = new MemoryStream();
            WriteVarInt(ms, bytes.Length);
            ms.Write(bytes, 0, bytes.Length);
            return ms.ToArray();
        }
    }
}
