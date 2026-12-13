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
    public static class ProcessTree
    {
        /// <summary>Photo des liens parent → enfants de tous les processus du PC.</summary>
        public static Dictionary<int, List<int>> SnapshotChildren()
        {
            var map = new Dictionary<int, List<int>>();
            if (!Os.Windows) return SnapshotChildrenLinux(map);
            // Instantané natif de Windows (Toolhelp) : ~1 ms, là où une requête WMI prend 50 à 150 ms
            // et fait travailler le service WmiPrvSE en continu.
            IntPtr snap = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snap == InvalidHandle || snap == IntPtr.Zero) return map;
            try
            {
                var e = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
                for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                {
                    int pid = (int)e.ProcessId, parent = (int)e.ParentProcessId;
                    if (pid == parent) continue;
                    List<int> children;
                    if (!map.TryGetValue(parent, out children)) map[parent] = children = new List<int>();
                    children.Add(pid);
                }
            }
            catch { }
            finally { CloseHandle(snap); }
            return map;
        }

        private const uint SnapProcess = 0x00000002;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Linux : le parent de chaque processus est dans /proc/&lt;pid&gt;/stat (4e champ, après le nom entre parenthèses).</summary>
        private static Dictionary<int, List<int>> SnapshotChildrenLinux(Dictionary<int, List<int>> map)
        {
            try
            {
                foreach (string dir in Directory.GetDirectories("/proc"))
                {
                    int pid;
                    if (!int.TryParse(Path.GetFileName(dir), out pid)) continue;
                    try
                    {
                        string stat = File.ReadAllText(Path.Combine(dir, "stat"));
                        int close = stat.LastIndexOf(')');
                        if (close < 0) continue;
                        var fields = stat.Substring(close + 2).Split(' ');
                        int parent;
                        if (fields.Length < 2 || !int.TryParse(fields[1], out parent) || parent == pid) continue;
                        List<int> children;
                        if (!map.TryGetValue(parent, out children)) map[parent] = children = new List<int>();
                        children.Add(pid);
                    }
                    catch { }
                }
            }
            catch { }
            return map;
        }

        public static List<int> GetTree(int rootPid, Dictionary<int, List<int>> children)
        {
            var result = new List<int>();
            var queue = new Queue<int>();
            var seen = new HashSet<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                int pid = queue.Dequeue();
                if (!seen.Add(pid)) continue;
                result.Add(pid);
                List<int> kids;
                if (children.TryGetValue(pid, out kids))
                    foreach (int k in kids) queue.Enqueue(k);
            }
            return result;
        }

        /// <summary>Tue le processus et tous ses enfants.</summary>
        public static void KillTree(Process process)
        {
            if (process == null) return;
            int pid;
            try
            {
                if (process.HasExited) return;
                pid = process.Id;
            }
            catch { return; }

            if (!Os.Windows)
            {
                try { process.Kill(true); } catch { }
                return;
            }
            try
            {
                var psi = new ProcessStartInfo("taskkill", "/PID " + pid + " /T /F")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var tk = Process.Start(psi)) tk.WaitForExit(10000);
            }
            catch { }

            try { if (!process.HasExited) process.Kill(); } catch { }
        }
    }
}
