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
    public static class Format
    {
        public static string Bytes(long bytes)
        {
            if (bytes < 0) return "-";
            if (bytes < 1024) return bytes + " o";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString(kb < 10 ? "0.#" : "0") + " Ko";
            double mb = kb / 1024.0;
            if (mb >= 1024) return (mb / 1024.0).ToString("0.00") + " Go";
            return mb.ToString(mb < 10 ? "0.#" : "0") + " Mo";
        }

        /// <summary>Grand nombre lisible : « 12 500 » en français, « 12,500 » en anglais et en chinois.</summary>
        public static string Count(long n)
        {
            string s = n.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture);
            return (Tr.Current ?? Tr.French) == Tr.French ? s.Replace(',', '\u00A0') : s;
        }

        public static string Duration(TimeSpan t)
        {
            if (t.TotalDays >= 1) return string.Format("{0}j {1:00}h{2:00}", (int)t.TotalDays, t.Hours, t.Minutes);
            return string.Format("{0:00}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds);
        }

        /// <summary>Découpe une ligne de commande en conservant les guillemets.</summary>
        public static string JoinArgs(IEnumerable<string> parts)
        {
            var sb = new StringBuilder();
            foreach (string p in parts)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(p.Trim());
            }
            return sb.ToString();
        }
    }
}
