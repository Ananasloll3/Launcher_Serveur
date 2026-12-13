using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>
    /// Windows : groupe de processus fermés avec le launcher (même s'il plante), avec une limite de mémoire.
    /// Ailleurs : ne fait rien (les extensions s'arrêtent seules quand le canal se ferme).
    /// </summary>
    public sealed class JobObject : IDisposable
    {
        private IntPtr handle;

        public JobObject(long memoryLimitBytes)
        {
            if (!Os.Windows) return;
            try
            {
                handle = CreateJobObject(IntPtr.Zero, null);
                if (handle == IntPtr.Zero) return;
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | (memoryLimitBytes > 0 ? JOB_OBJECT_LIMIT_PROCESS_MEMORY : 0);
                info.ProcessMemoryLimit = (UIntPtr)(ulong)Math.Max(0, memoryLimitBytes);
                int size = Marshal.SizeOf(info);
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(handle, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { handle = IntPtr.Zero; }
        }

        /// <summary>Ajoute un processus au groupe (faux si ce n'est pas possible).</summary>
        public bool Add(Process p)
        {
            if (handle == IntPtr.Zero) return false;
            try { return AssignProcessToJobObject(handle, p.Handle); }
            catch { return false; }
        }

        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            CloseHandle(handle);
            handle = IntPtr.Zero;
        }

        private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x100;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
