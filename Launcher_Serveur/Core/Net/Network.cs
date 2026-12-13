using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Net
{
    public static class Network
    {
        // L'API de PaperMC exige un User-Agent avec un contact (e-mail ou URL) : remplace l'adresse par la tienne.
        public const string UserAgent = "Launcher_Serveur/1.0 (contact: zekromlebon@gmail.com)";

        private static readonly HttpClient Http = CreateClient();
        private static string publicIpCache;
        private static DateTime publicIpTime;

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            return c;
        }

        public static HttpClient Client { get { return Http; } }

        /// <summary>Adresse IP du PC sur le réseau local (box), ex : 192.168.1.20.</summary>
        public static string GetLocalIp()
        {
            try
            {
                // Interface active avec une passerelle (= celle qui va vers la box)
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    var props = ni.GetIPProperties();
                    if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    var addr = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (addr != null) return addr.Address.ToString();
                }
            }
            catch { }
            return "127.0.0.1";
        }

        /// <summary>Adresse IP publique (celle que les amis utilisent depuis Internet). Mise en cache 10 minutes.</summary>
        public static async Task<string> GetPublicIpAsync()
        {
            if (publicIpCache != null && (DateTime.Now - publicIpTime).TotalMinutes < 10) return publicIpCache;
            foreach (string url in new[] { "https://api.ipify.org", "https://icanhazip.com", "https://ifconfig.me/ip" })
            {
                try
                {
                    string ip = (await Http.GetStringAsync(url)).Trim();
                    IPAddress parsed;
                    if (IPAddress.TryParse(ip, out parsed))
                    {
                        publicIpCache = ip;
                        publicIpTime = DateTime.Now;
                        return ip;
                    }
                }
                catch { }
            }
            return null;
        }

        /// <summary>Envoie un message sur un salon Discord via un webhook.</summary>
        public static async Task<bool> SendDiscordAsync(string webhookUrl, string message)
        {
            if (string.IsNullOrWhiteSpace(webhookUrl)) return false;
            try
            {
                var payload = new Dictionary<string, object>
                {
                    { "username", "Launcher de serveurs" },
                    { "content", message.Length > 1900 ? message.Substring(0, 1900) : message },
                };
                string json = Json.Serialize(payload, false);
                using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                using (var response = await Http.PostAsync(webhookUrl.Trim(), content))
                    return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }
    }
}
