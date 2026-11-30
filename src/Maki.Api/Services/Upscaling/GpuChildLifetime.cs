using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Ties the GPU worker's life to the server's at the OS level, so a server that dies however it dies takes the
/// worker with it, hung driver call or not. On Linux the child asks for <c>SIGKILL</c> when its parent goes
/// (<see cref="TieToParent"/>). The kernel sends it when the thread that started the child ends, not the process,
/// so children start from one thread that lives as long as the server (<see cref="Start"/>). On Windows the server puts
/// each child in a job object it never closes, set to kill everything in it when its last handle closes, which
/// happens when the server ends.
/// </summary>
internal static class GpuChildLifetime
{
    private const int PrSetPdeathsig = 1;
    private const int Sigkill = 9;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private static readonly BlockingCollection<(Process Process, TaskCompletionSource Started)> Starts = [];
    private static readonly Lazy<Thread> Starter = new(() =>
    {
        var thread = new Thread(() =>
        {
            foreach (var (process, started) in Starts.GetConsumingEnumerable())
            {
                try
                {
                    process.Start();
                    started.TrySetResult();
                }
                catch (Exception ex)
                {
                    started.TrySetException(ex);
                }
            }
        })
        {
            IsBackground = true,
            Name = "gpu-worker-starter",
        };
        thread.Start();
        return thread;
    });

    private static readonly Lazy<IntPtr> Job = new(CreateJob);

    /// <summary>Starts <paramref name="process"/>: on Linux from the long-lived thread its death signal is tied to.</summary>
    public static void Start(Process process)
    {
        if (!OperatingSystem.IsLinux())
        {
            process.Start();
            return;
        }

        _ = Starter.Value;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Starts.Add((process, started));
        try
        {
            started.Task.Wait();
        }
        catch (AggregateException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
        }
    }

    /// <summary>Windows: the child joins the server's kill-on-close job. False when it could not.</summary>
    public static bool Adopt(Process process)
    {
        if (!OperatingSystem.IsWindows() || Job.Value == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return AssignProcessToJobObject(Job.Value, process.Handle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// In the child, first thing: Linux sends it <c>SIGKILL</c> when its parent ends. False when the parent
    /// (<paramref name="parentPid"/>) has already gone, before the request took effect; the child exits then.
    /// </summary>
    public static bool TieToParent(int parentPid)
    {
        if (!OperatingSystem.IsLinux() || parentPid <= 0)
        {
            return true;
        }

        try
        {
            _ = Prctl(PrSetPdeathsig, Sigkill, 0, 0, 0);
            return Getppid() == parentPid;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    private static IntPtr CreateJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var limits = new ExtendedLimitInformation { BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }

        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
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
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libc", EntryPoint = "getppid")]
    private static extern int Getppid();

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint length);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
