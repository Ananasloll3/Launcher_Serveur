using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Launcher_Serveur.Core.Storage
{
    /// <summary>
    /// JSON (System.Text.Json). Relit aussi les fichiers écrits par l'ancienne version du launcher
    /// (dates au format « /Date(…)/ »), pour ne perdre aucun réglage.
    /// </summary>
    public static class Json
    {
        public static readonly JsonSerializerOptions Options = CreateOptions(true);
        public static readonly JsonSerializerOptions Compact = CreateOptions(false);

        private static JsonSerializerOptions CreateOptions(bool indented)
        {
            var o = new JsonSerializerOptions
            {
                WriteIndented = indented,
                PropertyNameCaseInsensitive = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                NumberHandling = JsonNumberHandling.AllowReadingFromString,
            };
            o.Converters.Add(new LegacyDateTimeConverter());
            return o;
        }

        public static string Serialize(object obj, bool indented = true)
        {
            return JsonSerializer.Serialize(obj, obj == null ? typeof(object) : obj.GetType(), indented ? Options : Compact);
        }

        public static T Deserialize<T>(string json)
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }

        public static T Deserialize<T>(JsonElement element)
        {
            return element.Deserialize<T>(Options);
        }

        public static T Load<T>(string path) where T : class
        {
            string text;
            try
            {
                if (!File.Exists(path)) return null;
                text = ReadShared(path);
            }
            catch
            {
                return null;
            }
            try
            {
                return Deserialize<T>(text);
            }
            catch
            {
                // Fichier abîmé (modifié à la main, disque plein…) : on en garde une copie avant qu'il soit remplacé
                // par des réglages neufs, pour pouvoir récupérer ce qu'il contenait.
                try
                {
                    string copy = path + ".abime-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                    File.Copy(path, copy, true);
                    Platform.ErrorLog.Write("Fichier illisible, copie gardée : " + Path.GetFileName(copy), new InvalidDataException(path));
                }
                catch { }
                return null;
            }
        }

        private static readonly object saveLock = new object();

        public static void Save(string path, object obj)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // Si une autre partie du launcher modifie une liste pendant la lecture (« Collection was modified »), on recommence
            string json = null;
            for (int attempt = 1; json == null; attempt++)
            {
                try { json = Serialize(obj); }
                catch (InvalidOperationException) when (attempt < 4) { System.Threading.Thread.Sleep(20 * attempt); }
            }
            // Un seul enregistrement à la fois : ils passent tous par le même fichier temporaire
            lock (saveLock)
            {
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        // Écriture dans un fichier temporaire puis remplacement : un plantage n'abîme jamais le fichier
                        string temp = path + ".tmp";
                        File.WriteAllText(temp, json, new UTF8Encoding(false));
                        if (File.Exists(path)) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                        return;
                    }
                    // Windows : un antivirus ou OneDrive peut tenir le fichier quelques instants
                    catch (IOException) when (attempt < 5) { System.Threading.Thread.Sleep(100 * attempt); }
                    catch (UnauthorizedAccessException) when (attempt < 5) { System.Threading.Thread.Sleep(100 * attempt); }
                }
            }
        }

        /// <summary>Lit un fichier même s'il est ouvert ailleurs (antivirus, autre programme).</summary>
        private static string ReadShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
                return reader.ReadToEnd();
        }

        /// <summary>JSON libre → Dictionary&lt;string, object&gt; / List&lt;object&gt; / string / long / double / bool.</summary>
        public static object Parse(string json)
        {
            using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
                return ToObject(doc.RootElement);
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            return Parse(json) as Dictionary<string, object>;
        }

        public static object ToObject(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var d = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var p in e.EnumerateObject()) d[p.Name] = ToObject(p.Value);
                    return d;
                case JsonValueKind.Array:
                    var l = new List<object>();
                    foreach (var x in e.EnumerateArray()) l.Add(ToObject(x));
                    return l;
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number:
                    long n;
                    return e.TryGetInt64(out n) ? (object)n : e.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        }
    }

    /// <summary>Lit les dates ISO et l'ancien format « /Date(1700000000000)/ ».</summary>
    public class LegacyDateTimeConverter : JsonConverter<DateTime>
    {
        private static readonly Regex Legacy = new Regex(@"^/Date\((-?\d+)(?:[+-]\d{4})?\)/$");

        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number) return DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64()).LocalDateTime;
            string s = reader.GetString();
            if (string.IsNullOrEmpty(s)) return default(DateTime);
            var m = Legacy.Match(s);
            if (m.Success) return DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(m.Groups[1].Value)).LocalDateTime;
            DateTime d;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out d) ? d : default(DateTime);
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.ToString("o", CultureInfo.InvariantCulture));
        }
    }
}
