using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Launcher_Serveur.Core.Backups;

namespace Launcher_Serveur.Core.Remote
{
    /// <summary>
    /// Double authentification de l'interface web : codes à 6 chiffres d'une appli (Google Authenticator,
    /// Microsoft Authenticator, Aegis, 2FAS…), selon la norme TOTP (RFC 6238), plus des codes de secours.
    /// </summary>
    public static class TwoFactor
    {
        public const string Issuer = "Launcher de serveurs";
        private const int Step = 30;
        private const int Digits = 6;
        private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        /// <summary>La personne doit-elle passer la double authentification sur l'interface web ?</summary>
        public static bool Required(RemoteUser u, AppSettings app)
        {
            if (u == null || app == null || !app.WebTwoFactorRequired) return false;
            if (u.RoleValue >= RemoteRole.Admin) return true;
            // Admin d'un seul serveur : un plugin peut aussi faire tourner du code sur la machine
            return u.ServerRoles != null && u.ServerRoles.Values.Any(v => v != RemoteUser.NoAccess && Roles.Parse(v) >= RemoteRole.Admin);
        }

        public static bool IsSetUp(RemoteUser u) { return u != null && u.TotpEnabledAt.HasValue && !string.IsNullOrEmpty(u.TotpSecret); }

        // ───────────────────────── Mise en place ─────────────────────────

        /// <summary>Nouvelle clé secrète, à scanner dans l'appli (en Base32, sans espaces).</summary>
        public static string NewSecret()
        {
            var bytes = new byte[20];
            RandomNumberGenerator.Fill(bytes);
            return ToBase32(bytes);
        }

        /// <summary>Lien otpauth:// mis dans le QR code.</summary>
        public static string Uri(string account, string secret, string host)
        {
            string label = Issuer + " (" + host + "):" + account;
            return "otpauth://totp/" + System.Uri.EscapeDataString(label) + "?secret=" + secret +
                   "&issuer=" + System.Uri.EscapeDataString(Issuer) + "&algorithm=SHA1&digits=" + Digits + "&period=" + Step;
        }

        /// <summary>Clé en groupes de 4 pour la taper à la main.</summary>
        public static string Pretty(string secret)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < secret.Length; i++)
            {
                if (i > 0 && i % 4 == 0) sb.Append(' ');
                sb.Append(secret[i]);
            }
            return sb.ToString();
        }

        /// <summary>Active la double authentification une fois que la personne a tapé un bon code. Retourne les codes de secours.</summary>
        public static List<string> Enable(RemoteUser u, string secret, string code)
        {
            long step;
            if (!Check(secret, code, 0, out step)) return null;
            var recovery = NewRecoveryCodes();
            u.TotpSecret = Secrets.Protect(secret);
            u.TotpEnabledAt = DateTime.Now;
            u.TotpLastStep = step;
            u.RecoveryHashes = recovery.Select(c => RemoteStore.Hash(Normalize(c))).ToList();
            return recovery;
        }

        /// <summary>Retire la double authentification (le propriétaire, pour quelqu'un qui a perdu son téléphone).</summary>
        public static void Reset(RemoteUser u)
        {
            u.TotpSecret = null;
            u.TotpEnabledAt = null;
            u.TotpLastStep = 0;
            u.RecoveryHashes = new List<string>();
        }

        private static List<string> NewRecoveryCodes()
        {
            const string chars = "abcdefghjkmnpqrstuvwxyz23456789";
            var list = new List<string>();
            for (int n = 0; n < 8; n++)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < 8; i++)
                {
                    if (i == 4) sb.Append('-');
                    sb.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]);
                }
                list.Add(sb.ToString());
            }
            return list;
        }

        private static string Normalize(string code)
        {
            return new string((code ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        // ───────────────────────── Connexion ─────────────────────────

        /// <summary>
        /// Vérifie un code de l'appli (ou un code de secours, qui ne marche qu'une fois).
        /// Un même code ne peut pas servir deux fois. recoveryUsed : c'était un code de secours.
        /// </summary>
        public static bool Verify(RemoteUser u, string code, out bool recoveryUsed)
        {
            recoveryUsed = false;
            if (!IsSetUp(u)) return false;
            string digits = new string((code ?? "").Where(char.IsDigit).ToArray());
            if (digits.Length == Digits && Normalize(code).Length == Digits)
            {
                long step;
                if (!Check(Secrets.Unprotect(u.TotpSecret), digits, u.TotpLastStep, out step)) return false;
                u.TotpLastStep = step;
                return true;
            }
            // Code de secours
            string hash = RemoteStore.Hash(Normalize(code));
            if (u.RecoveryHashes != null && u.RecoveryHashes.Remove(hash))
            {
                recoveryUsed = true;
                return true;
            }
            return false;
        }

        /// <summary>Code bon pour l'instant présent (±30 s pour une horloge un peu décalée) et plus récent que le dernier utilisé.</summary>
        private static bool Check(string secret, string code, long lastStep, out long step)
        {
            step = 0;
            code = new string((code ?? "").Where(char.IsDigit).ToArray());
            if (code.Length != Digits || string.IsNullOrEmpty(secret)) return false;
            byte[] key;
            try { key = FromBase32(secret); } catch { return false; }
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Step;
            for (long s = now - 1; s <= now + 1; s++)
            {
                if (s <= lastStep) continue;
                if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, s)), Encoding.ASCII.GetBytes(code)))
                {
                    step = s;
                    return true;
                }
            }
            return false;
        }

        /// <summary>Code à 6 chiffres pour une tranche de 30 s (RFC 6238 / 4226).</summary>
        public static string Code(byte[] key, long step)
        {
            var counter = BitConverter.GetBytes(step);
            if (BitConverter.IsLittleEndian) Array.Reverse(counter);
            byte[] hash;
            using (var hmac = new HMACSHA1(key)) hash = hmac.ComputeHash(counter);
            int offset = hash[hash.Length - 1] & 0x0F;
            int binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
            return (binary % 1000000).ToString("D6");
        }

        /// <summary>Code actuel (pour les tests).</summary>
        public static string CurrentCode(string secret)
        {
            return Code(FromBase32(secret), DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Step);
        }

        public static string ToBase32(byte[] data)
        {
            var sb = new StringBuilder();
            int buffer = 0, bits = 0;
            foreach (byte b in data)
            {
                buffer = (buffer << 8) | b;
                bits += 8;
                while (bits >= 5)
                {
                    sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                    bits -= 5;
                }
            }
            if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
            return sb.ToString();
        }

        public static byte[] FromBase32(string text)
        {
            text = (text ?? "").Replace(" ", "").TrimEnd('=').ToUpperInvariant();
            var bytes = new List<byte>();
            int buffer = 0, bits = 0;
            foreach (char c in text)
            {
                int v = Alphabet.IndexOf(c);
                if (v < 0) throw new FormatException("Clé invalide.");
                buffer = (buffer << 5) | v;
                bits += 5;
                if (bits >= 8)
                {
                    bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                    bits -= 8;
                }
            }
            return bytes.ToArray();
        }
    }
}
