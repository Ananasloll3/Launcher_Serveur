using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Remote
{
    /// <summary>
    /// Message échangé avec un launcher distant (une ligne JSON).
    /// Requête : Id + Cmd (+ Server, Args). Réponse : Id + Ok (+ Error, Data). Événement : Event (+ Server, Data).
    /// </summary>
    public class RemoteMessage
    {
        public int Id { get; set; }
        public string Cmd { get; set; }
        public string Server { get; set; }
        public RemoteArgs Args { get; set; }
        public bool Ok { get; set; }
        public string Error { get; set; }
        public string Event { get; set; }
        /// <summary>À l'envoi : n'importe quel objet. À la réception : JsonElement.</summary>
        public object Data { get; set; }

        public T DataAs<T>()
        {
            if (Data is JsonElement) return Json.Deserialize<T>((JsonElement)Data);
            if (Data is T) return (T)Data;
            return default(T);
        }
    }

    /// <summary>Paramètres possibles d'une commande (seuls ceux utiles sont remplis).</summary>
    public class RemoteArgs
    {
        public string Path { get; set; }
        public long Offset { get; set; }
        public int Count { get; set; }
        public string Data { get; set; }
        public bool Final { get; set; }
        public bool Enabled { get; set; }
        public bool Check { get; set; }
        public string ProjectId { get; set; }
        public Dictionary<string, string> ServerRoles { get; set; }
        /// <summary>Catalogue de mods : modrinth, hangar, spigot, curseforge.</summary>
        public string Source { get; set; }
        public List<Games.Workshop.WorkshopItemVm> Workshop { get; set; }
        public List<string> AllowedCommands { get; set; }
        public string Token { get; set; }
        public string Text { get; set; }
        public string Action { get; set; }
        public string Player { get; set; }
        public string Key { get; set; }
        public string Value { get; set; }
        public int Index { get; set; }
        public string File { get; set; }
        public bool AcceptEula { get; set; }
        public bool DownloadJava { get; set; }
        public string ProfileId { get; set; }
        public string UserId { get; set; }
        public string Name { get; set; }
        public string Role { get; set; }
        public bool AllServers { get; set; }
        public List<string> Servers { get; set; }
        public Hosts.AutoVm Auto { get; set; }
        public int Cpu { get; set; }
        public int Memory { get; set; }
        public Games.Minecraft.ZoneVm Zone { get; set; }
        public Games.Minecraft.PregenRequestVm Pregen { get; set; }
        public Games.Minecraft.AddonPlanVm Plan { get; set; }
    }

    /// <summary>
    /// Canal de messages JSON (un message par ligne) au-dessus d'un flux chiffré (TLS).
    /// Les envois passent par une file d'attente : un client lent ne bloque jamais les serveurs de jeu.
    /// </summary>
    public class JsonChannel : IDisposable
    {
        public const int MaxMessageBytes = 8 * 1024 * 1024;
        private readonly Stream stream;
        private readonly BlockingCollection<byte[]> outgoing = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), 20000);
        private readonly byte[] readBuffer = new byte[16384];
        private readonly MemoryStream pending = new MemoryStream();
        private volatile bool closed;

        public event Action Closed;

        public JsonChannel(Stream stream)
        {
            this.stream = stream;
            var writer = new Thread(WriterLoop) { IsBackground = true, Name = "Remote writer" };
            writer.Start();
        }

        public bool IsClosed { get { return closed; } }

        public void Send(RemoteMessage message)
        {
            if (closed) return;
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(message, false) + "\n");
            // File pleine (client qui ne lit plus) : on abandonne le message plutôt que de bloquer
            outgoing.TryAdd(bytes);
        }

        private void WriterLoop()
        {
            try
            {
                foreach (var bytes in outgoing.GetConsumingEnumerable())
                {
                    stream.Write(bytes, 0, bytes.Length);
                    if (outgoing.Count == 0) stream.Flush();
                }
            }
            catch { }
            Close();
        }

        /// <summary>Lit le prochain message (null si la connexion est fermée).</summary>
        public async Task<RemoteMessage> ReadAsync()
        {
            while (!closed)
            {
                byte[] data = pending.GetBuffer();
                int length = (int)pending.Length;
                int newline = Array.IndexOf(data, (byte)'\n', 0, length);
                if (newline >= 0)
                {
                    string line = Encoding.UTF8.GetString(data, 0, newline);
                    int rest = length - newline - 1;
                    var remaining = new byte[rest];
                    Buffer.BlockCopy(data, newline + 1, remaining, 0, rest);
                    pending.SetLength(0);
                    pending.Write(remaining, 0, rest);
                    if (line.Trim().Length == 0) continue;
                    return Json.Deserialize<RemoteMessage>(line);
                }
                if (length > MaxMessageBytes) throw new InvalidDataException("Message trop grand.");

                int n;
                try { n = await stream.ReadAsync(readBuffer, 0, readBuffer.Length); }
                catch { n = 0; }
                if (n <= 0) { Close(); return null; }
                pending.Write(readBuffer, 0, n);
            }
            return null;
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            try { outgoing.CompleteAdding(); } catch { }
            try { stream.Dispose(); } catch { }
            var h = Closed;
            if (h != null) { try { h(); } catch { } }
        }

        public void Dispose() { Close(); }
    }

    /// <summary>
    /// Certificat TLS de l'hôte : créé une seule fois et rangé dans le magasin de certificats de l'utilisateur Windows.
    /// Son empreinte est dans le code d'invitation : le client refuse tout autre certificat (protection contre l'interception).
    /// </summary>
    public static class RemoteCertificate
    {
        private static string ThumbprintFile { get { return Path.Combine(AppSettings.AppDataFolder, "remote_cert.txt"); } }

        /// <summary>Permet de fournir un certificat existant (tests).</summary>
        public static X509Certificate2 Override;

        public static X509Certificate2 LoadOrCreate()
        {
            if (Override != null) return Override;
            try
            {
                if (File.Exists(ThumbprintFile))
                {
                    string thumb = File.ReadAllText(ThumbprintFile).Trim();
                    using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
                    {
                        store.Open(OpenFlags.ReadOnly);
                        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false);
                        if (found.Count > 0 && found[0].HasPrivateKey && found[0].NotAfter > DateTime.Now) return found[0];
                    }
                }
            }
            catch { }
            return Create();
        }

        private static X509Certificate2 Create()
        {
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=Launcher de serveurs (" + Environment.MachineName + ")", rsa,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var temp = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(20)))
                {
                    // Réimport avec une clé persistante (nécessaire à SslStream sous .NET Framework)
                    string password = RemoteStore.NewToken();
                    var cert = X509CertificateLoader.LoadPkcs12(temp.Export(X509ContentType.Pfx, password), password,
                        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                    using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
                    {
                        store.Open(OpenFlags.ReadWrite);
                        store.Add(cert);
                    }
                    Directory.CreateDirectory(AppSettings.AppDataFolder);
                    File.WriteAllText(ThumbprintFile, cert.Thumbprint);
                    return cert;
                }
            }
        }

        /// <summary>Empreinte SHA-256 du certificat (comparée par le client).</summary>
        public static string Fingerprint(X509Certificate cert)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "").ToLowerInvariant();
        }
    }
}
