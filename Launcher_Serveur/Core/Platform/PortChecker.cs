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
    public static class PortChecker
    {
        public static bool IsInUse(int port)
        {
            try
            {
                var props = IPGlobalProperties.GetIPGlobalProperties();
                return props.GetActiveTcpListeners().Any(e => e.Port == port)
                    || props.GetActiveUdpListeners().Any(e => e.Port == port);
            }
            catch
            {
                return false;
            }
        }
    }
}
