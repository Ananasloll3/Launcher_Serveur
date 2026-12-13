using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Net
{
    public class AddressInfo
    {
        public string Method { get; set; }
        public string Address { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// Les différentes façons de joindre ce PC : Internet direct (box), VPN de jeu (Hamachi, Radmin, ZeroTier, Tailscale…),
    /// réseau local, ou adresse personnalisée (tunnel playit.gg / ngrok, nom de domaine…).
    /// </summary>
    public static class ConnectionMethods
    {
        public const string Auto = "Automatique";
        public const string Direct = "Direct (Internet)";
        public const string Lan = "Réseau local";
        public const string Custom = "Personnalisée";

        public static readonly string[] All = { Auto, Direct, "Hamachi", "Radmin VPN", "ZeroTier", "Tailscale", "VPN", Lan, Custom };

        /// <summary>Adresses de ce PC sur chaque réseau (local et VPN).</summary>
        public static List<AddressInfo> GetLocalAddresses()
        {
            var result = new List<AddressInfo>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string label = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        string method = Classify(label, ip);
                        if (method == null) continue;
                        result.Add(new AddressInfo { Method = method, Address = ip, Detail = ni.Name });
                    }
                }
            }
            catch { }
            return result.OrderBy(a => Order(a.Method)).ToList();
        }

        private static string Classify(string label, string ip)
        {
            if (label.Contains("hamachi")) return "Hamachi";
            if (label.Contains("radmin")) return "Radmin VPN";
            if (label.Contains("zerotier")) return "ZeroTier";
            if (label.Contains("tailscale")) return "Tailscale";
            if (label.Contains("wireguard") || label.Contains("openvpn") || label.Contains("tap-windows") || label.Contains("nordlynx")) return "VPN";
            if (label.Contains("vethernet") || label.Contains("virtualbox") || label.Contains("vmware") || label.Contains("wsl")) return null;
            // Linux : réseaux internes de Docker, LXC, machines virtuelles…
            if (label.StartsWith("docker", StringComparison.Ordinal) || label.StartsWith("br-", StringComparison.Ordinal) || label.StartsWith("veth", StringComparison.Ordinal) || label.StartsWith("virbr", StringComparison.Ordinal)
                || label.StartsWith("lxc", StringComparison.Ordinal) || label.StartsWith("lxd", StringComparison.Ordinal) || label.StartsWith("cni", StringComparison.Ordinal) || label.StartsWith("flannel", StringComparison.Ordinal) || label.StartsWith("podman", StringComparison.Ordinal)) return null;
            if (ip.StartsWith("192.168.", StringComparison.Ordinal) || ip.StartsWith("10.", StringComparison.Ordinal) || IsRange172(ip)) return Lan;
            if (ip.StartsWith("25.", StringComparison.Ordinal)) return "Hamachi";
            if (ip.StartsWith("26.", StringComparison.Ordinal)) return "Radmin VPN";
            if (ip.StartsWith("100.", StringComparison.Ordinal)) return "Tailscale";
            return Direct;
        }

        private static bool IsRange172(string ip)
        {
            var parts = ip.Split('.');
            int second;
            return parts.Length == 4 && parts[0] == "172" && int.TryParse(parts[1], out second) && second >= 16 && second <= 31;
        }

        public static int Order(string method)
        {
            // Ordre d'essai côté client : réseaux rapides et sans configuration d'abord
            switch (method)
            {
                case Lan: return 0;
                case "Hamachi": return 1;
                case "Radmin VPN": return 2;
                case "ZeroTier": return 3;
                case "Tailscale": return 4;
                case "VPN": return 5;
                case Custom: return 6;
                case Direct: return 7;
                default: return 8;
            }
        }

        /// <summary>Toutes les adresses à mettre dans une invitation.</summary>
        public static async Task<List<AddressInfo>> GetAllAsync(IEnumerable<string> customAddresses)
        {
            var list = GetLocalAddresses();
            string pub = await Network.GetPublicIpAsync();
            if (pub != null && !list.Any(a => a.Address == pub))
                list.Add(new AddressInfo { Method = Direct, Address = pub, Detail = "Nécessite la redirection du port sur la box" });
            foreach (string c in customAddresses ?? new string[0])
                if (!string.IsNullOrWhiteSpace(c)) list.Add(new AddressInfo { Method = Custom, Address = c.Trim(), Detail = "Adresse ajoutée à la main" });
            return list.OrderBy(a => Order(a.Method)).ToList();
        }

        // ───────────────────────── Box (UPnP) ─────────────────────────

        /// <summary>Demande à la box d'ouvrir un port (UPnP). Retourne null si c'est fait, sinon le message d'erreur.</summary>
        public static Task<string> OpenPortUpnpAsync(int port, string protocol, string description)
        {
            var tcs = new TaskCompletionSource<string>();
            // Le composant UPnP de Windows est un objet COM : on l'utilise depuis un thread STA dédié
            var thread = new Thread(() =>
            {
                try
                {
                    Type t = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
                    if (t == null) { tcs.SetResult("UPnP n'est pas disponible sur ce PC."); return; }
                    dynamic nat = Activator.CreateInstance(t);
                    dynamic mappings = nat.StaticPortMappingCollection;
                    if (mappings == null)
                    {
                        tcs.SetResult("La box ne répond pas en UPnP (option souvent désactivée dans l'interface de la box).");
                        return;
                    }
                    try { mappings.Remove(port, protocol); } catch { }
                    mappings.Add(port, protocol, port, Network.GetLocalIp(), true, description);
                    tcs.SetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.SetResult("Échec UPnP : " + ex.Message);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return tcs.Task;
        }

        // ───────────────────────── Pare-feu Windows ─────────────────────────

        /// <summary>Ajoute une règle d'entrée dans le pare-feu (demande l'autorisation administrateur).</summary>
        public static string AddFirewallRule(int port, string protocol, string name)
        {
            try
            {
                var psi = new ProcessStartInfo("netsh",
                    "advfirewall firewall add rule name=\"" + name + "\" dir=in action=allow protocol=" + protocol + " localport=" + port)
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit(20000);
                    return p.ExitCode == 0 ? null : "netsh a échoué (code " + p.ExitCode + ").";
                }
            }
            catch (Win32Exception)
            {
                return "Autorisation administrateur refusée.";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Découpe « hote:port » (le port est optionnel).</summary>
        public static void SplitHostPort(string value, int defaultPort, out string host, out int port)
        {
            host = value.Trim();
            port = defaultPort;
            int colon = host.LastIndexOf(':');
            int p;
            if (colon > 0 && host.IndexOf(':') == colon && int.TryParse(host.Substring(colon + 1), out p))
            {
                port = p;
                host = host.Substring(0, colon);
            }
        }
    }
}
