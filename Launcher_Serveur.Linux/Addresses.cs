using System.Linq;

namespace Launcher_Serveur.Linux
{
    /// <summary>Adresse à donner pour ouvrir l'interface depuis un autre appareil.</summary>
    public static class Addresses
    {
        /// <summary>Le domaine avec un vrai certificat s'il y en a un, sinon l'adresse sur le réseau local.</summary>
        public static string MainHost(WebInterface web)
        {
            return web.PublicDomain ?? MainHost();
        }

        /// <summary>Adresse sur le réseau local (ou un VPN), sinon « localhost ».</summary>
        public static string MainHost()
        {
            var all = ConnectionMethods.GetLocalAddresses();
            var best = all.FirstOrDefault(a => a.Method == ConnectionMethods.Lan) ?? all.FirstOrDefault();
            return best != null ? best.Address : "localhost";
        }

        public static string MainUrl(WebInterface web) { return web.Url(MainHost(web)); }
    }
}
