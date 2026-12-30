using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Wtop;

// The hidden worker owns this unnamed job, never the manager or a pre-existing console.
// Kernel handle cleanup also covers a worker crash or a forced tab close.
internal static class WorkspaceJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr handle, int info, ref Limits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static void BindCurrentWorker()
    {
        var job = CreateJobObjectW(IntPtr.Zero,IntPtr.Zero);
        if (job == IntPtr.Zero) throw new Win32Exception();
        const int extendedLimitInformation = 9;
        const uint killOnClose = 0x2000;
        var limits = new Limits { Flags = killOnClose };
        if (!SetInformationJobObject(job,extendedLimitInformation,ref limits,(uint)Marshal.SizeOf<Limits>())
            || !AssignProcessToJobObject(job,GetCurrentProcess()))
        {
            int code = Marshal.GetLastWin32Error();
            Native.CloseHandle(job);
            throw new Win32Exception(code);
        }
        // Deliberately keep the non-inheritable handle until worker exit.
    }
}
