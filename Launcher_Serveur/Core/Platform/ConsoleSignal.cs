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
    public static class ConsoleSignal
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

        private const uint CTRL_C_EVENT = 0;
        private static readonly object Sync = new object();

        public static bool SendCtrlC(int processId)
        {
            // Linux : le même effet que Ctrl+C est le signal SIGINT
            if (!Os.Windows) return Os.Signal(processId, 2);
            lock (Sync)
            {
                FreeConsole();
                if (!AttachConsole((uint)processId)) return false;
                // Le launcher ignore lui-même le Ctrl+C pendant qu'il est attaché à la console du serveur
                SetConsoleCtrlHandler(IntPtr.Zero, true);
                bool ok = GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
                Thread.Sleep(300);
                FreeConsole();
                Thread.Sleep(200);
                SetConsoleCtrlHandler(IntPtr.Zero, false);
                return ok;
            }
        }
    }
}
