using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Launcher_Serveur.Core.Remote
{
    /// <summary>Droits d'un utilisateur à distance (du plus faible au plus fort).</summary>
    public enum RemoteRole { Viewer = 0, Moderator = 1, Admin = 2, Owner = 3 }

    public static class Roles
    {
        public static readonly RemoteRole[] All = { RemoteRole.Viewer, RemoteRole.Moderator, RemoteRole.Admin, RemoteRole.Owner };

        public static string Label(RemoteRole r)
        {
            switch (r)
            {
                case RemoteRole.Moderator: return "Modérateur";
                case RemoteRole.Admin: return "Admin";
                case RemoteRole.Owner: return "Propriétaire";
                default: return "Lecteur";
            }
        }

        public static string Description(RemoteRole r)
        {
            switch (r)
            {
                case RemoteRole.Moderator:
                    return "Tout ce que fait le Lecteur + démarrer, arrêter, redémarrer, commandes console, actions sur les joueurs, annonces, sauvegardes.";
                case RemoteRole.Admin:
                    return "Tout ce que fait le Modérateur + kill, paramètres de lancement, fichiers du serveur, mods et plugins, restauration de sauvegardes, mises à jour, automatisation. " +
                           "Un plugin ou un mod peut faire tourner n'importe quel programme sur ce PC : ne donne ce rôle qu'à quelqu'un en qui tu as entièrement confiance.";
                case RemoteRole.Owner:
                    return "Tous les droits, y compris inviter des personnes, changer leurs rôles et les retirer.";
                default:
                    return "Voir l'état des serveurs, la console, les joueurs et les statistiques. Aucune action.";
            }
        }

        public static RemoteRole Parse(string s)
        {
            RemoteRole r;
            return Enum.TryParse(s ?? "", true, out r) ? r : RemoteRole.Viewer;
        }
    }

    /// <summary>Personne autorisée à administrer à distance.</summary>
    public class RemoteUser
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Role { get; set; }
        /// <summary>SHA-256 du jeton : le jeton lui-même n'est jamais stocké chez l'hôte.</summary>
        public string TokenHash { get; set; }
        public bool AllServers { get; set; }
        public List<string> Servers { get; set; }
        public DateTime Created { get; set; }
        public DateTime? LastSeen { get; set; }
        public string LastAddress { get; set; }

        /// <summary>Double authentification (interface web) : clé secrète protégée, date d'activation, dernier code utilisé, codes de secours (empreintes).</summary>
        public string TotpSecret { get; set; }
        public DateTime? TotpEnabledAt { get; set; }
        public long TotpLastStep { get; set; }
        public List<string> RecoveryHashes { get; set; } = new List<string>();

        public RemoteUser()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = "";
            Role = RemoteRole.Viewer.ToString();
            Servers = new List<string>();
            AllServers = true;
            Created = DateTime.Now;
        }

        /// <summary>
        /// Exceptions par serveur : nom du serveur → rôle (Viewer, Moderator, Admin) ou « None » (pas d'accès).
        /// Les autres serveurs suivent la règle générale (Role + AllServers / Servers).
        /// </summary>
        public Dictionary<string, string> ServerRoles { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Commandes de console autorisées (« say », « kick », « whitelist add »…). Vide = toutes, selon le rôle.</summary>
        public List<string> AllowedCommands { get; set; } = new List<string>();

        public const string NoAccess = "None";

        [JsonIgnore]
        public RemoteRole RoleValue { get { return Roles.Parse(Role); } }

        /// <summary>Rôle de cette personne sur un serveur, ou null si elle n'y a pas accès.</summary>
        public RemoteRole? RoleFor(string serverName)
        {
            var main = RoleValue;
            if (main == RemoteRole.Owner) return RemoteRole.Owner;
            string specific = serverName == null || ServerRoles == null ? null
                : ServerRoles.Where(kv => kv.Key.Equals(serverName, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Value).FirstOrDefault();
            if (specific != null)
            {
                if (specific == NoAccess) return null;
                var r = Roles.Parse(specific);
                // Une exception ne peut pas donner plus que Admin
                return r > RemoteRole.Admin ? RemoteRole.Admin : r;
            }
            bool listed = AllServers || (Servers != null && Servers.Any(s => s.Equals(serverName, StringComparison.OrdinalIgnoreCase)));
            return listed ? (RemoteRole?)main : null;
        }

        public bool CanAccess(string serverName)
        {
            return RoleFor(serverName).HasValue;
        }

        /// <summary>Le plus haut rôle que la personne a sur au moins un serveur (pour l'affichage).</summary>
        public RemoteRole HighestRole(IEnumerable<string> servers)
        {
            var best = RoleValue;
            foreach (string s in servers)
            {
                var r = RoleFor(s);
                if (r.HasValue && r.Value > best) best = r.Value;
            }
            return best;
        }

        /// <summary>La commande est-elle dans la liste autorisée ? (toujours oui si la liste est vide ou pour le propriétaire)</summary>
        public bool IsCommandAllowed(string command)
        {
            if (RoleValue == RemoteRole.Owner || AllowedCommands == null || AllowedCommands.Count == 0) return true;
            string c = (command ?? "").Trim().TrimStart('/').ToLowerInvariant();
            foreach (string allowed in AllowedCommands)
            {
                string a = (allowed ?? "").Trim().TrimStart('/').ToLowerInvariant();
                if (a.Length == 0) continue;
                if (c == a || c.StartsWith(a + " ", StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }

    /// <summary>Liste des utilisateurs autorisés (%AppData%\Launcher_Serveur\remote_users.json).</summary>
    public class RemoteStore
    {
        public static string FilePath { get { return Path.Combine(AppSettings.AppDataFolder, "remote_users.json"); } }
        public static string AuditPath { get { return Path.Combine(AppSettings.AppDataFolder, "remote_journal.log"); } }

        public List<RemoteUser> Users { get; set; }
        private readonly object sync = new object();

        public RemoteStore() { Users = new List<RemoteUser>(); }

        public static RemoteStore Load()
        {
            var s = Json.Load<RemoteStore>(FilePath) ?? new RemoteStore();
            if (s.Users == null) s.Users = new List<RemoteUser>();
            foreach (var u in s.Users) if (u.Servers == null) u.Servers = new List<string>();
            return s;
        }

        public void Save()
        {
            lock (sync) Json.Save(FilePath, this);
        }

        public List<RemoteUser> Snapshot()
        {
            lock (sync) return Users.ToList();
        }

        /// <summary>Crée un utilisateur et retourne son jeton secret (à mettre dans le code d'invitation).</summary>
        public string AddUser(RemoteUser user)
        {
            string token = NewToken();
            user.TokenHash = Hash(token);
            lock (sync) Users.Add(user);
            Save();
            return token;
        }

        public string RegenerateToken(string userId)
        {
            string token = NewToken();
            lock (sync)
            {
                var u = Users.FirstOrDefault(x => x.Id == userId);
                if (u == null) return null;
                u.TokenHash = Hash(token);
            }
            Save();
            return token;
        }

        public bool Remove(string userId)
        {
            bool removed;
            lock (sync) removed = Users.RemoveAll(x => x.Id == userId) > 0;
            if (removed) Save();
            return removed;
        }

        public RemoteUser FindByToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            byte[] hash = Encoding.ASCII.GetBytes(Hash(token));
            lock (sync)
            {
                foreach (var u in Users)
                {
                    // Comparaison en temps constant
                    byte[] other = Encoding.ASCII.GetBytes(u.TokenHash ?? "");
                    if (other.Length != hash.Length) continue;
                    int diff = 0;
                    for (int i = 0; i < hash.Length; i++) diff |= hash[i] ^ other[i];
                    if (diff == 0) return u;
                }
            }
            return null;
        }

        public RemoteUser Find(string id)
        {
            lock (sync) return Users.FirstOrDefault(x => x.Id == id);
        }

        public static string NewToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Base64Url(bytes);
        }

        public static string Hash(string token)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(token))).Replace("-", "").ToLowerInvariant();
        }

        public static string Base64Url(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static byte[] FromBase64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
            return Convert.FromBase64String(s);
        }
    }

    public class InviteAddress
    {
        /// <summary>Direct (Internet), Hamachi, Radmin VPN, ZeroTier, Tailscale, Réseau local, Personnalisée…</summary>
        public string Method { get; set; }
        /// <summary>IP ou nom de domaine, avec éventuellement :port.</summary>
        public string Host { get; set; }
    }

    /// <summary>
    /// Code d'invitation : tout ce qu'il faut pour se connecter (adresses, port, empreinte du certificat, jeton).
    /// C'est l'équivalent d'un mot de passe : il ne doit être donné qu'à la personne invitée.
    /// </summary>
    public class InviteCode
    {
        public const string Prefix = "LSRV1-";

        public string HostName { get; set; }
        public string UserName { get; set; }
        public int Port { get; set; }
        public string Fingerprint { get; set; }
        public string Token { get; set; }
        public List<InviteAddress> Addresses { get; set; }

        public InviteCode() { Addresses = new List<InviteAddress>(); }

        public string Encode()
        {
            var json = Json.Serialize(this, false);
            return Prefix + RemoteStore.Base64Url(Encoding.UTF8.GetBytes(json));
        }

        public static InviteCode Decode(string code)
        {
            if (code == null) throw new FormatException("Code vide.");
            code = new string(code.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (!code.StartsWith(Prefix, StringComparison.Ordinal)) throw new FormatException("Ce n'est pas un code d'invitation du Launcher de serveurs.");
            string json = Encoding.UTF8.GetString(RemoteStore.FromBase64Url(code.Substring(Prefix.Length)));
            var invite = Json.Deserialize<InviteCode>(json);
            if (invite == null || string.IsNullOrEmpty(invite.Token) || string.IsNullOrEmpty(invite.Fingerprint))
                throw new FormatException("Code d'invitation incomplet.");
            if (invite.Addresses == null) invite.Addresses = new List<InviteAddress>();
            return invite;
        }
    }

    /// <summary>Connexion enregistrée côté ami.</summary>
    public class SavedConnection
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Code { get; set; }
        public string PreferredMethod { get; set; }
        public string ExtraAddress { get; set; }
        public DateTime? LastConnected { get; set; }
        public string LastRole { get; set; }
        /// <summary>Se connecter au démarrage du launcher et se reconnecter tout seul (ses propres machines).</summary>
        public bool KeepConnected { get; set; }

        public SavedConnection()
        {
            Id = Guid.NewGuid().ToString("N");
            PreferredMethod = "Automatique";
            ExtraAddress = "";
        }
    }
}
