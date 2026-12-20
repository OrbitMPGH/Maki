using System.ComponentModel;
using System.Runtime.ExceptionServices;

namespace Maki.Api.Services.Upscaling;

internal static class GpuChildLifetime {
    const int PrSetPdeathsig = 1, Sigkill = 9, JobObjectExtendedLimitInformation = 9;
    const uint JobObjectLimitKillOnJobClose = 0x2000;
    static readonly BlockingCollection<(Process Process, TaskCompletionSource Started)> Starts = [];
    static readonly Lazy<Thread> Starter = new(() => {
        var thread = new Thread(() => {
            foreach (var (process, started) in Starts.GetConsumingEnumerable())
                try { process.Start(); started.TrySetResult(); } catch (Exception ex) { started.TrySetException(ex); }
        }) { IsBackground = true, Name = "gpu-worker-starter" };
        thread.Start();
        return thread;
    });
    static readonly Lazy<IntPtr> Job = new(CreateJob);
    public static void Start(Process process) {
        if (!OperatingSystem.IsLinux()) { process.Start(); return; }
        _ = Starter.Value;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Starts.Add((process, started));
        try { started.Task.Wait(); } catch (AggregateException ex) when (ex.InnerException is not null) { ExceptionDispatchInfo.Throw(ex.InnerException); }
    }

    public static bool Adopt(Process process) {
        if (!OperatingSystem.IsWindows() || Job.Value == IntPtr.Zero) return false;
        try { return AssignProcessToJobObject(Job.Value, process.Handle); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return false; }
    }

    public static bool TieToParent(int parentPid) {
        if (!OperatingSystem.IsLinux() || parentPid <= 0) return true;
        try { _ = Prctl(PrSetPdeathsig, Sigkill, 0, 0, 0); return Getppid() == parentPid; } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return true; }
    }

    static IntPtr CreateJob() {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var limits = new ExtendedLimitInformation { BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            return job;
        CloseHandle(job);
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimitInformation {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimitInformation {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    static extern int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
    [DllImport("libc", EntryPoint = "getppid")]
    static extern int Getppid();
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint length);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);
}
