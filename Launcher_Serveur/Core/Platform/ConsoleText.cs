using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>Un morceau de ligne de console avec son style.</summary>
    public class ConsoleSpan
    {
        public string Text;
        public string Color;      // couleur CSS (#rrggbb) ou null
        public bool Bold, Italic, Underline, Strike;
        public string Link;       // adresse web si le morceau est un lien
    }

    /// <summary>
    /// Couleurs des consoles de serveurs : codes ANSI (Paper, Velocity, Node…) et codes Minecraft « § ».
    /// Détecte aussi les liens web.
    /// </summary>
    public static class ConsoleText
    {
        private static readonly Regex AnsiAny = new Regex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])", RegexOptions.Compiled);
        private static readonly Regex Url = new Regex(@"https?://[^\s<>""'§\x1B]+[^\s<>""'§\x1B.,;:!?)\]}]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Couleurs Minecraft §0 à §f
        private static readonly string[] McColors =
        {
            "#000000", "#0000AA", "#00AA00", "#00AAAA", "#AA0000", "#AA00AA", "#FFAA00", "#AAAAAA",
            "#555555", "#5555FF", "#55FF55", "#55FFFF", "#FF5555", "#FF55FF", "#FFFF55", "#FFFFFF",
        };
        // Couleurs ANSI 30–37 / 90–97 (version lisible sur fond sombre)
        private static readonly string[] Ansi16 =
        {
            "#6b7280", "#f87171", "#4ade80", "#facc15", "#60a5fa", "#e879f9", "#22d3ee", "#e5e7eb",
            "#9ca3af", "#fca5a5", "#86efac", "#fde047", "#93c5fd", "#f0abfc", "#67e8f9", "#ffffff",
        };

        /// <summary>Texte sans aucun code de couleur (pour la recherche et la détection des joueurs).</summary>
        public static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            if (text.IndexOf('\x1B') >= 0) text = AnsiAny.Replace(text, "");
            if (text.IndexOf('§') >= 0) text = Regex.Replace(text, "§[0-9a-fk-orx]", "", RegexOptions.IgnoreCase);
            return text;
        }

        public static bool HasFormatting(string text)
        {
            return text != null && (text.IndexOf('\x1B') >= 0 || text.IndexOf('§') >= 0 || text.IndexOf("://", StringComparison.Ordinal) >= 0);
        }

        /// <summary>Découpe une ligne en morceaux stylés.</summary>
        public static List<ConsoleSpan> Parse(string text)
        {
            var spans = new List<ConsoleSpan>();
            if (string.IsNullOrEmpty(text)) return spans;
            var style = new ConsoleSpan();
            var buffer = new StringBuilder();

            Action flush = () =>
            {
                if (buffer.Length == 0) return;
                AddWithLinks(spans, buffer.ToString(), style);
                buffer.Clear();
            };

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\x1B')
                {
                    var m = AnsiAny.Match(text, i);
                    if (m.Success && m.Index == i)
                    {
                        if (m.Value.Length > 2 && m.Value[1] == '[' && m.Value.EndsWith("m", StringComparison.Ordinal))
                        {
                            flush();
                            style = ApplySgr(style, m.Value.Substring(2, m.Value.Length - 3));
                        }
                        i += m.Length - 1;
                        continue;
                    }
                }
                if (c == '§' && i + 1 < text.Length)
                {
                    char code = char.ToLowerInvariant(text[i + 1]);
                    // Couleur hexadécimale : §x§R§R§G§G§B§B
                    if (code == 'x')
                    {
                        var hex = new StringBuilder();
                        bool ok = true;
                        for (int k = 0; k < 6; k++)
                        {
                            int p = i + 2 + k * 2;
                            if (p + 1 >= text.Length || text[p] != '§' || !Uri.IsHexDigit(text[p + 1])) { ok = false; break; }
                            hex.Append(text[p + 1]);
                        }
                        if (ok)
                        {
                            flush();
                            style = new ConsoleSpan { Color = "#" + hex };
                            i += 13;
                            continue;
                        }
                    }
                    int idx = "0123456789abcdef".IndexOf(code);
                    if (idx >= 0) { flush(); style = new ConsoleSpan { Color = McColors[idx] }; i++; continue; }
                    if ("klmnor".IndexOf(code) >= 0)
                    {
                        flush();
                        style = Copy(style);
                        switch (code)
                        {
                            case 'l': style.Bold = true; break;
                            case 'm': style.Strike = true; break;
                            case 'n': style.Underline = true; break;
                            case 'o': style.Italic = true; break;
                            case 'r': style = new ConsoleSpan(); break;
                        }
                        i++;
                        continue;
                    }
                }
                buffer.Append(c);
            }
            flush();
            return spans;
        }

        private static void AddWithLinks(List<ConsoleSpan> spans, string text, ConsoleSpan style)
        {
            int pos = 0;
            foreach (Match m in Url.Matches(text))
            {
                if (m.Index > pos) spans.Add(With(style, text.Substring(pos, m.Index - pos), null));
                spans.Add(With(style, m.Value, m.Value));
                pos = m.Index + m.Length;
            }
            if (pos < text.Length) spans.Add(With(style, text.Substring(pos), null));
        }

        private static ConsoleSpan With(ConsoleSpan s, string text, string link)
        {
            var c = Copy(s);
            c.Text = text;
            c.Link = link;
            return c;
        }

        private static ConsoleSpan Copy(ConsoleSpan s)
        {
            return new ConsoleSpan { Color = s.Color, Bold = s.Bold, Italic = s.Italic, Underline = s.Underline, Strike = s.Strike };
        }

        private static ConsoleSpan ApplySgr(ConsoleSpan current, string parameters)
        {
            var s = Copy(current);
            var codes = new List<int>();
            foreach (string p in (parameters.Length == 0 ? "0" : parameters).Split(';'))
            {
                int v;
                codes.Add(int.TryParse(p, out v) ? v : 0);
            }
            for (int i = 0; i < codes.Count; i++)
            {
                int c = codes[i];
                if (c == 0) s = new ConsoleSpan();
                else if (c == 1) s.Bold = true;
                else if (c == 3) s.Italic = true;
                else if (c == 4) s.Underline = true;
                else if (c == 9) s.Strike = true;
                else if (c == 22) s.Bold = false;
                else if (c == 23) s.Italic = false;
                else if (c == 24) s.Underline = false;
                else if (c == 29) s.Strike = false;
                else if (c >= 30 && c <= 37) s.Color = Ansi16[c - 30];
                else if (c >= 90 && c <= 97) s.Color = Ansi16[c - 90 + 8];
                else if (c == 39) s.Color = null;
                else if (c == 38 && i + 2 < codes.Count && codes[i + 1] == 5) { s.Color = Ansi256(codes[i + 2]); i += 2; }
                else if (c == 38 && i + 4 < codes.Count && codes[i + 1] == 2)
                {
                    s.Color = "#" + Clamp(codes[i + 2]).ToString("x2") + Clamp(codes[i + 3]).ToString("x2") + Clamp(codes[i + 4]).ToString("x2");
                    i += 4;
                }
                else if ((c == 48) && i + 1 < codes.Count) i += codes[i + 1] == 5 ? 2 : codes[i + 1] == 2 ? 4 : 0; // fond : ignoré
            }
            return s;
        }

        private static int Clamp(int v) { return Math.Max(0, Math.Min(255, v)); }

        private static string Ansi256(int n)
        {
            if (n < 16) return Ansi16[Math.Max(0, n)];
            if (n >= 232) { int g = 8 + (n - 232) * 10; return "#" + g.ToString("x2") + g.ToString("x2") + g.ToString("x2"); }
            n -= 16;
            int r = n / 36, gg = (n / 6) % 6, b = n % 6;
            Func<int, int> lvl = x => x == 0 ? 0 : 55 + x * 40;
            return "#" + lvl(r).ToString("x2") + lvl(gg).ToString("x2") + lvl(b).ToString("x2");
        }
    }
}
