using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Launcher_Serveur.Core.Platform
{
    public static class ConfigFileHelper
    {
        /// <summary>Lit la valeur d'une clé dans un fichier .properties, .ini, .cfg ou JSON.</summary>
        public static string ReadValue(string path, string key)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path);
                string k = Regex.Escape(key);
                // JSON : "Clé": valeur
                var m = Regex.Match(text, "\"" + k + "\"\\s*:\\s*\"?([^\",}\\r\\n]+)", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value.Trim();
                // properties / ini / Palworld : Clé=valeur
                m = Regex.Match(text, @"(?:^|[\s,(])" + k + "\\s*=\\s*\"?([^\",)\\r\\n]*)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                if (m.Success) return m.Groups[1].Value.Trim();
            }
            catch { }
            return null;
        }
    }
}
