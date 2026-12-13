using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>
    /// Limite le processeur et la mémoire d'un serveur, tous ses processus compris.
    /// Windows : un « Job Object » (le serveur continue de tourner si le launcher se ferme).
    /// Linux : un groupe de processus (cgroup v2, ou v1 sur les vieux systèmes).
    /// </summary>
    public sealed class ProcessLimits : IDisposable
    {
        private IntPtr job;
        private readonly List<string> groups = new List<string>();
        private readonly HashSet<int> added = new HashSet<int>();

        public int CpuPercent { get; private set; }
        public int MemoryMb { get; private set; }

        /// <summary>Nombre de cœurs vus par le système (pour expliquer « 50 % = 4 cœurs sur 8 »).</summary>
        public static int Cores { get { return Math.Max(1, Environment.ProcessorCount); } }

        private ProcessLimits() { }

        /// <summary>
        /// Crée les limites et y place le processus. Retourne null si aucune limite n'est demandée,
        /// ou si elles n'ont pas pu être posées (error dit pourquoi).
        /// </summary>
        public static ProcessLimits Apply(string name, Process p, int cpuPercent, int memoryMb, out string error)
        {
            error = null;
            cpuPercent = Math.Max(0, Math.Min(100, cpuPercent));
            memoryMb = Math.Max(0, memoryMb);
            if (cpuPercent == 0 && memoryMb == 0) return null;
            var l = new ProcessLimits { CpuPercent = cpuPercent, MemoryMb = memoryMb };
            try
            {
                error = Os.Windows ? l.CreateJob() : l.CreateGroups(name);
                if (error == null && !l.Add(p.Id)) error = "le processus du serveur n'a pas pu être placé dans le groupe";
            }
            catch (Exception ex) { error = ex.Message; }
            if (error != null) { l.Dispose(); return null; }
            return l;
        }

        /// <summary>Ajoute les processus enfants lancés par le serveur (scripts .bat / .sh qui lancent Java…).</summary>
        public void AddTree(int rootPid)
        {
            try
            {
                var tree = ProcessTree.GetTree(rootPid, ProcessTree.SnapshotChildren());
                foreach (int pid in tree) Add(pid);
            }
            catch { }
        }

        private bool Add(int pid)
        {
            lock (added) if (added.Contains(pid)) return true;
            bool ok = Os.Windows ? AddToJob(pid) : AddToGroups(pid);
            if (ok) lock (added) added.Add(pid);
            return ok;
        }

        public void Dispose()
        {
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
            // Le groupe ne peut être supprimé qu'une fois vide : on réessaie un peu plus tard si besoin
            foreach (string g in groups.ToList())
            {
                if (TryRemoveGroup(g)) continue;
                string dir = g;
                System.Threading.Tasks.Task.Delay(3000).ContinueWith(_ => TryRemoveGroup(dir));
            }
            groups.Clear();
        }

        private static bool TryRemoveGroup(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir); return true; } catch { return false; }
        }

        // ───────────────────────── Windows ─────────────────────────

        private string CreateJob()
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return "Windows a refusé de créer le groupe de processus (code " + Marshal.GetLastWin32Error() + ")";
            if (MemoryMb > 0)
            {
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                // Pas de « fermer avec le launcher » : le serveur doit survivre à la fermeture de la fenêtre
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_JOB_MEMORY;
                info.JobMemoryLimit = (UIntPtr)((ulong)MemoryMb * 1024 * 1024);
                if (!SetInfo(job, 9 /* JobObjectExtendedLimitInformation */, info))
                    return "la limite de mémoire n'a pas pu être posée (code " + Marshal.GetLastWin32Error() + ")";
            }
            if (CpuPercent > 0)
            {
                var cpu = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
                {
                    ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                    CpuRate = (uint)(CpuPercent * 100),   // en centièmes de pourcent de toute la machine
                };
                if (!SetInfo(job, 15 /* JobObjectCpuRateControlInformation */, cpu))
                    return "la limite du processeur n'a pas pu être posée (code " + Marshal.GetLastWin32Error() + ")";
            }
            return null;
        }

        private static bool SetInfo<T>(IntPtr handle, int infoClass, T info) where T : struct
        {
            int size = Marshal.SizeOf(info);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                return SetInformationJobObject(handle, infoClass, ptr, (uint)size);
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }

        private bool AddToJob(int pid)
        {
            if (job == IntPtr.Zero) return false;
            IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE, false, pid);
            if (h == IntPtr.Zero) return false;
            try { return AssignProcessToJobObject(job, h); }
            finally { CloseHandle(h); }
        }

        private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x200;
        private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
        private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;
        private const uint PROCESS_TERMINATE = 0x0001;
        private const uint PROCESS_SET_QUOTA = 0x0100;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            public uint ControlFlags;
            public uint CpuRate;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        // ───────────────────────── Linux (cgroups) ─────────────────────────

        private const string Root = "/sys/fs/cgroup";
        private static readonly object setupLock = new object();
        private static string v2Parent;      // dossier où créer les groupes des serveurs (cgroup v2)
        private static string setupError;
        private static bool setupDone;

        /// <summary>Raison pour laquelle les limites ne marchent pas sur cette machine (null si elles marchent).</summary>
        public static string Unavailable()
        {
            if (Os.Windows) return null;
            lock (setupLock)
            {
                if (!setupDone) Setup();
                return setupError;
            }
        }

        private static void Setup()
        {
            setupDone = true;
            try
            {
                if (File.Exists(Path.Combine(Root, "cgroup.controllers"))) SetupV2();
                else if (Directory.Exists(Path.Combine(Root, "cpu")) || Directory.Exists(Path.Combine(Root, "memory"))) SetupV1Check();
                else setupError = "ce système n'a pas de groupes de processus (cgroups)";
            }
            catch (Exception ex) { setupError = ex.Message; }
        }

        /// <summary>cgroup v2 : le launcher se range dans un sous-groupe « lsrv », les serveurs à côté.</summary>
        private static void SetupV2()
        {
            string own = OwnGroup("");
            if (own == null) { setupError = "groupe de processus du launcher introuvable"; return; }
            string dir = Root + own;
            string parent = dir;
            if (own == "/")
            {
                // Racine (conteneur…) : pas de contrainte sur les processus déjà présents
            }
            else
            {
                if (!CanWrite(dir))
                {
                    setupError = "le launcher n'a pas le droit de créer des groupes de processus. " +
                                 "Installe lsrv comme service avec install.sh (il donne ce droit), ou lance-le en root";
                    return;
                }
                // Un groupe qui contient des processus ne peut pas activer de limites pour ses sous-groupes :
                // on déplace le launcher (et ce qu'il a déjà lancé) dans « lsrv »
                string self = Path.Combine(dir, "lsrv");
                Directory.CreateDirectory(self);
                foreach (string pid in File.ReadAllLines(Path.Combine(dir, "cgroup.procs")).Where(x => x.Trim().Length > 0))
                {
                    try { File.WriteAllText(Path.Combine(self, "cgroup.procs"), pid.Trim()); } catch { }
                }
            }
            string available = File.ReadAllText(Path.Combine(parent, "cgroup.controllers"));
            var want = new List<string>();
            if (available.Split(' ', '\n').Contains("cpu")) want.Add("+cpu");
            if (available.Split(' ', '\n').Contains("memory")) want.Add("+memory");
            if (want.Count == 0)
            {
                setupError = "les limites de processeur et de mémoire ne sont pas activées pour le launcher. " +
                             "Avec le service installé par install.sh (Delegate=yes), c'est réglé";
                return;
            }
            try { File.WriteAllText(Path.Combine(parent, "cgroup.subtree_control"), string.Join(" ", want)); }
            catch (Exception ex) { setupError = "impossible d'activer les limites (" + ex.Message + ")"; return; }
            v2Parent = parent;
        }

        private static void SetupV1Check()
        {
            string cpu = V1Dir("cpu"), mem = V1Dir("memory");
            if ((cpu == null || !CanWrite(cpu)) && (mem == null || !CanWrite(mem)))
                setupError = "le launcher n'a pas le droit de créer des groupes de processus (lance-le en root, ou passe à cgroup v2)";
        }

        /// <summary>Dossier du groupe du launcher pour un contrôleur cgroup v1 (cpu, memory), ou null.</summary>
        private static string V1Dir(string controller)
        {
            string path = OwnGroup(controller);
            if (path == null) return null;
            foreach (string mount in new[] { controller, controller == "cpu" ? "cpu,cpuacct" : null, controller == "cpu" ? "cpuacct,cpu" : null })
            {
                if (mount == null) continue;
                string dir = Path.Combine(Root, mount) + path;
                if (Directory.Exists(dir)) return dir.TrimEnd('/');
            }
            return null;
        }

        /// <summary>Chemin du groupe du launcher dans /proc/self/cgroup (contrôleur vide = cgroup v2).</summary>
        private static string OwnGroup(string controller)
        {
            foreach (string line in File.ReadAllLines("/proc/self/cgroup"))
            {
                var parts = line.Split(new[] { ':' }, 3);
                if (parts.Length < 3) continue;
                bool match = controller == "" ? parts[0] == "0" && parts[1] == "" : parts[1].Split(',').Contains(controller);
                if (match)
                {
                    string p = parts[2];
                    // cgroup v2 : le launcher a été déplacé dans « lsrv » ; les serveurs vont à côté
                    if (controller == "" && p.EndsWith("/lsrv", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 5);
                    return p.Length == 0 ? "/" : p;
                }
            }
            return null;
        }

        private static bool CanWrite(string dir)
        {
            try
            {
                string test = Path.Combine(dir, "lsrv-test-" + Environment.ProcessId);
                Directory.CreateDirectory(test);
                Directory.Delete(test);
                return true;
            }
            catch { return false; }
        }

        private static string GroupName(string name)
        {
            var clean = new string((name ?? "serveur").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
            return "lsrv-" + clean;
        }

        private string CreateGroups(string name)
        {
            string reason = Unavailable();
            if (reason != null) return reason;
            long periodUs = 100000;
            long quotaUs = Math.Max(1000, CpuPercent * Cores * periodUs / 100);
            long bytes = (long)MemoryMb * 1024 * 1024;

            if (v2Parent != null)
            {
                string dir = Path.Combine(v2Parent, GroupName(name));
                Directory.CreateDirectory(dir);
                groups.Add(dir);
                File.WriteAllText(Path.Combine(dir, "cpu.max"), CpuPercent > 0 ? quotaUs + " " + periodUs : "max " + periodUs);
                if (File.Exists(Path.Combine(dir, "memory.max")))
                {
                    File.WriteAllText(Path.Combine(dir, "memory.max"), MemoryMb > 0 ? bytes.ToString() : "max");
                    // Pas de mémoire d'échange : sinon le serveur rame au lieu de respecter la limite
                    try { if (MemoryMb > 0) File.WriteAllText(Path.Combine(dir, "memory.swap.max"), "0"); } catch { }
                }
                else if (MemoryMb > 0) return "la limite de mémoire n'est pas disponible sur ce système";
                return null;
            }

            // cgroup v1 : un groupe par contrôleur
            if (CpuPercent > 0)
            {
                string cpuRoot = V1Dir("cpu");
                if (cpuRoot == null) return "la limite du processeur n'est pas disponible sur ce système";
                string dir = Path.Combine(cpuRoot, GroupName(name));
                Directory.CreateDirectory(dir);
                groups.Add(dir);
                File.WriteAllText(Path.Combine(dir, "cpu.cfs_period_us"), periodUs.ToString());
                File.WriteAllText(Path.Combine(dir, "cpu.cfs_quota_us"), quotaUs.ToString());
            }
            if (MemoryMb > 0)
            {
                string memRoot = V1Dir("memory");
                if (memRoot == null) return "la limite de mémoire n'est pas disponible sur ce système";
                string dir = Path.Combine(memRoot, GroupName(name));
                Directory.CreateDirectory(dir);
                groups.Add(dir);
                File.WriteAllText(Path.Combine(dir, "memory.limit_in_bytes"), bytes.ToString());
                try { File.WriteAllText(Path.Combine(dir, "memory.memsw.limit_in_bytes"), bytes.ToString()); } catch { }
            }
            return null;
        }

        private bool AddToGroups(int pid)
        {
            bool ok = groups.Count > 0;
            foreach (string g in groups)
            {
                try { File.WriteAllText(Path.Combine(g, "cgroup.procs"), pid.ToString()); }
                catch { ok = false; }
            }
            return ok;
        }
    }
}
