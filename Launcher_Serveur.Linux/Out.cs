using System;
using System.Linq;

namespace Launcher_Serveur.Linux
{
    /// <summary>Affichage dans le terminal : sobre, avec des couleurs seulement si le terminal les gère.</summary>
    public static class Out
    {
        public static readonly bool Color = !Console.IsOutputRedirected
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))
            && Environment.GetEnvironmentVariable("TERM") != "dumb";

        public const string Reset = "\x1b[0m", Bold = "\x1b[1m", Dim = "\x1b[2m",
            Red = "\x1b[31m", Green = "\x1b[32m", Yellow = "\x1b[33m", Blue = "\x1b[34m", Cyan = "\x1b[36m";

        public static string Paint(string text, string style) { return Color ? style + text + Reset : text; }

        public static void Line(string text) { Console.WriteLine(text); }
        public static void Ok(string text) { Console.WriteLine(Paint("✓ ", Green) + text); }
        public static void Warn(string text) { Console.WriteLine(Paint("! ", Yellow) + text); }
        public static void Error(string text) { Console.Error.WriteLine(Paint("✗ ", Red) + text); }
        public static void Hint(string text) { Console.WriteLine(Paint(text, Dim)); }

        /// <summary>Question oui/non. En dehors d'un terminal, la réponse par défaut est prise.</summary>
        public static bool Ask(string question, bool byDefault)
        {
            if (Console.IsInputRedirected) return byDefault;
            Console.Write(question + (byDefault ? " [O/n] " : " [o/N] "));
            string answer = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            if (answer.Length == 0) return byDefault;
            return answer.StartsWith("o", StringComparison.Ordinal) || answer.StartsWith("y", StringComparison.Ordinal);
        }

        /// <summary>Tableau simple aligné sur des colonnes.</summary>
        public static void Table(string[] headers, System.Collections.Generic.List<string[]> rows)
        {
            int[] widths = headers.Select((h, i) => Math.Max(Visible(h), rows.Count == 0 ? 0 : rows.Max(r => Visible(r[i])))).ToArray();
            Console.WriteLine(Paint(string.Join("  ", headers.Select((h, i) => Pad(h, widths[i]))).TrimEnd(), Dim));
            foreach (var r in rows) Console.WriteLine(string.Join("  ", r.Select((c, i) => Pad(c, widths[i]))).TrimEnd());
        }

        // Longueur affichée (sans les codes couleur)
        private static int Visible(string s)
        {
            return System.Text.RegularExpressions.Regex.Replace(s ?? "", "\x1b\\[[0-9;]*m", "").Length;
        }

        private static string Pad(string s, int width) { return (s ?? "") + new string(' ', Math.Max(0, width - Visible(s))); }

        public static string Size(long bytes)
        {
            if (bytes <= 0) return "—";
            double gb = bytes / 1024.0 / 1024 / 1024;
            if (gb >= 1) return gb.ToString("0.0") + " Go";
            return (bytes / 1024 / 1024) + " Mo";
        }

        public static string Duration(long seconds)
        {
            if (seconds <= 0) return "—";
            var t = TimeSpan.FromSeconds(seconds);
            if (t.TotalDays >= 1) return (int)t.TotalDays + " j " + t.Hours + " h";
            if (t.TotalHours >= 1) return (int)t.TotalHours + " h " + t.Minutes.ToString("00");
            return t.Minutes + " min";
        }

        /// <summary>QR code dans le terminal (deux lignes du code par ligne de texte).</summary>
        public static void Qr(string text)
        {
            using (var gen = new QRCoder.QRCodeGenerator())
            using (var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.L))
            {
                var m = data.ModuleMatrix;
                int n = m.Count;
                // Fond clair autour (zone de silence déjà incluse dans la matrice)
                for (int y = 0; y < n; y += 2)
                {
                    var sb = new System.Text.StringBuilder("  ");
                    for (int x = 0; x < n; x++)
                    {
                        bool top = m[y][x], bottom = y + 1 < n && m[y + 1][x];
                        // Modules sombres = espaces, clairs = blocs (lisible sur un terminal à fond sombre)
                        sb.Append(!top && !bottom ? '█' : !top ? '▀' : !bottom ? '▄' : ' ');
                    }
                    Console.WriteLine(sb.ToString());
                }
            }
        }
    }
}
