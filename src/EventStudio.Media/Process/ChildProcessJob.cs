using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EventStudio.Media.Process;

/// <summary>
/// Windows job object with "kill on job close": a child process added here ends when EventStudio ends — normal exit,
/// crash or Task Manager — so the phone relay never keeps the ports after the app is gone (D-056). Windows closes the
/// job handle when the process ends; the handle is held for the whole app lifetime on purpose.
/// </summary>
public static class ChildProcessJob
{
    private static readonly Lock Gate = new();
    private static IntPtr _job;

    /// <summary>Adds the process to the app's job. No-op (false) on other operating systems or if Windows refuses.</summary>
    public static bool Attach(System.Diagnostics.Process process)
    {
        if (!OperatingSystem.IsWindows()) return false;
        return AttachWindows(process);
    }

    [SupportedOSPlatform("windows")]
    private static bool AttachWindows(System.Diagnostics.Process process)
    {
        lock (Gate)
        {
            if (_job == IntPtr.Zero)
            {
                var job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return false;
                var info = new JobObjectExtendedLimitInformation
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
                };
                var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
                var ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ptr, (uint)size))
                    {
                        CloseHandle(job);
                        return false;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                _job = job;
            }
            return AssignProcessToJobObject(_job, process.Handle);
        }
    }

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
