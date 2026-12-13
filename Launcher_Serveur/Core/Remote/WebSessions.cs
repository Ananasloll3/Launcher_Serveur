using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Launcher_Serveur.Core.Remote
{
    /// <summary>
    /// Connexions à l'interface web : après avoir entré son code d'accès, le navigateur garde un jeton de session (30 jours).
    /// La session tombe dès que la personne est retirée ou que son code est régénéré.
    /// Seule l'empreinte des jetons est enregistrée sur le disque.
    /// </summary>
    public class WebSessions
    {
        private class Session
        {
            public string UserId { get; set; }
            /// <summary>Empreinte du code de la personne au moment de la connexion.</summary>
            public string UserTokenHash { get; set; }
            public DateTime Created { get; set; }
            public DateTime LastSeen { get; set; }
            public string Address { get; set; }
            /// <summary>La double authentification a été passée pour cette session.</summary>
            public bool TwoFactor { get; set; }
            /// <summary>Activation de la double authentification au moment de la connexion (si elle est réinitialisée, la session tombe).</summary>
            public long TwoFactorStamp { get; set; }
        }

        /// <summary>La personne doit passer la double authentification (réglé par l'interface web).</summary>
        public Func<RemoteUser, bool> NeedsTwoFactor { get; set; }

        private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
        private readonly Dictionary<string, Session> sessions;
        private readonly object sync = new object();
        private readonly Dictionary<string, List<DateTime>> failures = new Dictionary<string, List<DateTime>>();

        public static string FilePath { get { return Path.Combine(AppSettings.AppDataFolder, "web_sessions.json"); } }

        public WebSessions()
        {
            sessions = Json.Load<Dictionary<string, Session>>(FilePath) ?? new Dictionary<string, Session>();
        }

        private void Save()
        {
            try { Json.Save(FilePath, sessions); } catch { }
        }

        /// <summary>Trop d'essais ratés depuis cette adresse (5 en 10 minutes) ?</summary>
        public bool IsLockedOut(string address)
        {
            lock (failures)
            {
                List<DateTime> list;
                if (!failures.TryGetValue(address ?? "", out list)) return false;
                list.RemoveAll(t => (DateTime.Now - t).TotalMinutes > 10);
                return list.Count >= 5;
            }
        }

        public void RecordFailure(string address)
        {
            lock (failures)
            {
                // Ménage : les adresses sans essai raté récent sont oubliées
                if (failures.Count > 200)
                    foreach (var key in failures.Where(kv => kv.Value.All(t => (DateTime.Now - t).TotalMinutes > 10)).Select(kv => kv.Key).ToList()) failures.Remove(key);
                List<DateTime> list;
                if (!failures.TryGetValue(address ?? "", out list)) failures[address ?? ""] = list = new List<DateTime>();
                list.Add(DateTime.Now);
                if (list.Count > 20) list.RemoveRange(0, list.Count - 20);
            }
        }

        /// <summary>Accepte un code d'invitation complet (LSRV1-…), un lien, ou le jeton seul.</summary>
        public static string ExtractToken(string input)
        {
            string text = (input ?? "").Trim();
            int hash = text.IndexOf("#c=", StringComparison.Ordinal);
            if (hash >= 0) text = Uri.UnescapeDataString(text.Substring(hash + 3));
            if (text.StartsWith(InviteCode.Prefix, StringComparison.Ordinal))
            {
                try { return InviteCode.Decode(text).Token; } catch { return null; }
            }
            return text.Length >= 16 && text.Length <= 200 ? text : null;
        }

        public string Create(RemoteUser user, string address, bool twoFactor = false)
        {
            var bytes = new byte[32];
            RandomNumberGenerator.Fill(bytes);
            string token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            lock (sync)
            {
                foreach (var old in sessions.Where(kv => DateTime.Now - kv.Value.LastSeen > Lifetime).Select(kv => kv.Key).ToList()) sessions.Remove(old);
                sessions[RemoteStore.Hash(token)] = new Session
                {
                    UserId = user.Id,
                    UserTokenHash = user.TokenHash,
                    Created = DateTime.Now,
                    LastSeen = DateTime.Now,
                    Address = address,
                    TwoFactor = twoFactor,
                    TwoFactorStamp = user.TotpEnabledAt.HasValue ? user.TotpEnabledAt.Value.Ticks : 0,
                };
                Save();
            }
            return token;
        }

        /// <summary>La personne derrière ce jeton de session, ou null si la session n'est plus valable.</summary>
        public RemoteUser Validate(string token, RemoteStore store)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
            string key = RemoteStore.Hash(token);
            lock (sync)
            {
                Session s;
                if (!sessions.TryGetValue(key, out s)) return null;
                var user = store.Find(s.UserId);
                // Session ouverte sans double authentification alors qu'elle est maintenant demandée : on la refait
                bool missing2fa = user != null && NeedsTwoFactor != null && NeedsTwoFactor(user) &&
                                  (!s.TwoFactor || !user.TotpEnabledAt.HasValue || s.TwoFactorStamp != user.TotpEnabledAt.Value.Ticks);
                if (user == null || user.TokenHash != s.UserTokenHash || DateTime.Now - s.LastSeen > Lifetime || missing2fa)
                {
                    sessions.Remove(key);
                    Save();
                    return null;
                }
                if ((DateTime.Now - s.LastSeen).TotalHours > 1) { s.LastSeen = DateTime.Now; Save(); }
                return user;
            }
        }

        /// <summary>Ferme toutes les sessions d'une personne (double authentification réinitialisée…).</summary>
        public void RemoveUser(string userId)
        {
            lock (sync)
            {
                bool any = false;
                foreach (var key in sessions.Where(kv => kv.Value.UserId == userId).Select(kv => kv.Key).ToList()) { sessions.Remove(key); any = true; }
                if (any) Save();
            }
        }

        public void Remove(string token)
        {
            if (string.IsNullOrEmpty(token)) return;
            lock (sync) { if (sessions.Remove(RemoteStore.Hash(token))) Save(); }
        }
    }
}
