using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>
    /// Traductions du launcher (français → anglais, chinois). Source unique : Traductions/textes.tsv, intégré au programme.
    /// L'interface est traduite dans la page (js/i18n.js) ; ce qui s'affiche hors de la page (icône près de l'horloge,
    /// notifications Windows…) passe par Tr.T.
    /// Les textes avec {0}, {1}… sont des modèles : « « {0} » a planté » traduit aussi « « Survie » a planté ».
    /// </summary>
    public static class Tr
    {
        public const string French = "fr", English = "en", Chinese = "zh";
        public static readonly string[] Languages = { French, English, Chinese };

        private sealed class Table
        {
            public Dictionary<string, string> Exact = new Dictionary<string, string>(StringComparer.Ordinal);
            public List<KeyValuePair<Regex, string>> Patterns = new List<KeyValuePair<Regex, string>>();
            public List<KeyValuePair<string, string>> RawPatterns = new List<KeyValuePair<string, string>>();
            public string Json;
        }

        private static readonly object sync = new object();
        private static Dictionary<string, Table> tables;

        /// <summary>Langue de ce qui est affiché hors de la page (null : celle du système).</summary>
        public static string Current { get; set; }

        /// <summary>Langue du système : français, chinois, sinon anglais.</summary>
        public static string SystemLanguage()
        {
            string two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return two == "fr" ? French : two == "zh" ? Chinese : English;
        }

        public static string Normalize(string lang)
        {
            return Languages.Contains(lang) ? lang : null;
        }

        /// <summary>Nom de la langue, écrit dans la langue elle-même.</summary>
        public static string NativeName(string lang)
        {
            switch (lang)
            {
                case English: return "English";
                case Chinese: return "中文";
                default: return "Français";
            }
        }

        /// <summary>Traduit un texte français dans la langue choisie (le texte tel quel s'il n'est pas connu).</summary>
        public static string T(string french, string lang = null)
        {
            lang = lang ?? Current ?? French;
            if (string.IsNullOrEmpty(french) || lang == French) return french;
            var t = Get(lang);
            if (t == null) return french;
            string key = Clean(french);
            string found;
            if (t.Exact.TryGetValue(key, out found)) return found;
            string byPattern = ByPattern(t, key);
            if (byPattern != null) return byPattern;
            // Texte sur plusieurs lignes : ligne par ligne
            if (key.IndexOf('\n') > 0)
            {
                bool any = false;
                var lines = key.Split('\n').Select(line =>
                {
                    string l = line.Trim(), x;
                    if (l.Length == 0) return line;
                    if (t.Exact.TryGetValue(l, out x) || (x = ByPattern(t, l)) != null) { any = true; return x; }
                    return line;
                }).ToList();
                if (any) return string.Join("\n", lines);
            }
            return french;
        }

        private static string ByPattern(Table t, string key)
        {
            foreach (var p in t.Patterns)
            {
                var m = p.Key.Match(key);
                if (!m.Success) continue;
                return Regex.Replace(p.Value, @"\{(\d+)\}", h =>
                {
                    int i = int.Parse(h.Groups[1].Value) + 1;
                    if (i >= m.Groups.Count) return "";
                    string part = m.Groups[i].Value;
                    string inner;
                    return t.Exact.TryGetValue(part.Trim(), out inner) ? part.Replace(part.Trim(), inner) : part;
                });
            }
            return null;
        }

        /// <summary>Le dictionnaire d'une langue, pour la page : {"exact":{…},"patterns":[[fr,traduction]…]}.</summary>
        public static string JsonFor(string lang)
        {
            var t = lang == null ? null : Get(lang);
            return t == null ? "{\"exact\":{},\"patterns\":[]}" : t.Json;
        }

        private static string Clean(string s)
        {
            s = Regex.Replace(s, @"[ \t]*\n[ \t]*", "\n");
            return Regex.Replace(s, @"[ \t]+", " ").Trim();
        }

        private static Table Get(string lang)
        {
            lock (sync)
            {
                if (tables == null) tables = Load();
                Table t;
                return tables.TryGetValue(lang, out t) ? t : null;
            }
        }

        private static Dictionary<string, Table> Load()
        {
            var result = new Dictionary<string, Table> { { English, new Table() }, { Chinese, new Table() } };
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Traductions.textes.tsv"))
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string line;
                    string[] header = null;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                        string[] cols = line.Split('\t');
                        if (header == null) { header = cols; continue; }
                        if (cols.Length < 2) continue;
                        string fr = Clean(Unescape(cols[0]));
                        if (fr.Length == 0) continue;
                        for (int c = 1; c < cols.Length && c < header.Length; c++)
                        {
                            Table t;
                            string text = Unescape(cols[c]);
                            if (text.Length == 0 || !result.TryGetValue(header[c], out t)) continue;
                            if (Regex.IsMatch(fr, @"\{\d+\}"))
                            {
                                t.RawPatterns.Add(new KeyValuePair<string, string>(fr, text));
                                t.Patterns.Add(new KeyValuePair<Regex, string>(new Regex("^" + Regex.Replace(Regex.Escape(fr), @"\\\{\d+}", "([\\s\\S]*?)") + "$", RegexOptions.CultureInvariant), text));
                            }
                            else t.Exact[fr] = text;
                        }
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("Traductions illisibles : " + ex.Message); }
            foreach (var t in result.Values)
            {
                AddBoldFragments(t);
                // Les modèles les plus précis d'abord (le plus de texte fixe)
                t.Patterns = t.Patterns.OrderByDescending(p => Regex.Replace(p.Key.ToString(), @"\(\[\\s\\S\]\*\?\)", "").Length).ToList();
                t.Json = JsonSerializer.Serialize(new
                {
                    exact = t.Exact,
                    patterns = t.RawPatterns.Select(p => new[] { p.Key, p.Value }).ToList(),
                });
            }
            return result;
        }

        /// <summary>
        /// Les vues des extensions écrivent **gras** : la phrase s'affiche alors en morceaux (avant, gras, après).
        /// Chaque morceau devient une entrée à part, d'après la traduction de la phrase entière.
        /// </summary>
        private static void AddBoldFragments(Table t)
        {
            var all = t.Exact.ToList().Concat(t.RawPatterns).Where(kv => kv.Key.Contains("**")).ToList();
            foreach (var kv in all)
            {
                string[] fr = kv.Key.Split(new[] { "**" }, StringSplitOptions.None);
                string[] tr = kv.Value.Split(new[] { "**" }, StringSplitOptions.None);
                if (fr.Length != tr.Length) continue;
                for (int i = 0; i < fr.Length; i++)
                {
                    string f = fr[i].Trim(), x = tr[i].Trim();
                    if (f.Length < 2 || !Regex.IsMatch(f, "[A-Za-zÀ-ÿ]{2}") || t.Exact.ContainsKey(f)) continue;
                    if (Regex.IsMatch(f, @"\{\d+\}"))
                    {
                        if (Regex.IsMatch(f, @"^\{\d+\}$")) continue;
                        t.RawPatterns.Add(new KeyValuePair<string, string>(f, x));
                        t.Patterns.Add(new KeyValuePair<Regex, string>(new Regex("^" + Regex.Replace(Regex.Escape(f), @"\\\{\d+}", "([\\s\\S]*?)") + "$", RegexOptions.CultureInvariant), x));
                    }
                    else t.Exact[f] = x;
                }
            }
        }

        private static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n);
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
