using Maki.Api.Services.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>A GPU runtime that is only records: nothing is downloaded and no library is ever opened.</summary>
internal sealed class FakeGpuRuntime(string root) : IGpuRuntime
{
    private readonly Lock _gate = new();

    public GpuRuntimeResolved? Current { get; set; } = Folder(root, "current");

    public GpuRuntimeResolved? Candidate { get; set; }

    public List<UpscaleOptions> InstallRequests { get; } = [];

    public List<string> Promoted { get; } = [];

    public List<string> Rejected { get; } = [];

    public int Leases;

    public static GpuRuntimeResolved Folder(string root, string name, string? version = null)
    {
        var vendors = Path.Combine(root, name, "vendors");
        Directory.CreateDirectory(vendors);
        return new GpuRuntimeResolved(version is null ? GpuRuntime.SourceFolder : GpuRuntime.SourceDownload,
            version is null ? $"folder:{name}" : $"intel:{version}", version, null, vendors, Path.Combine(root, name, "libigdrcl.so"));
    }

    public GpuRuntimeResolved? Resolve() => Current;

    public GpuRuntimeLease? ResolveAndUse()
    {
        Interlocked.Increment(ref Leases);
        return Current is { } current ? new GpuRuntimeLease(current, null, null) : null;
    }

    public GpuRuntimeResolved? ResolveCandidate() => Candidate;

    public GpuRuntimeLease? ResolveCandidateAndUse() => Candidate is { } candidate ? new GpuRuntimeLease(candidate, null, null) : null;

    public bool Promote(string candidate)
    {
        lock (_gate)
        {
            Promoted.Add(candidate);
            (Current, Candidate) = (Candidate, null);
            return true;
        }
    }

    public bool Reject(string candidate)
    {
        lock (_gate)
        {
            Rejected.Add(candidate);
            Candidate = null;
            return true;
        }
    }

    public bool RequestInstall(UpscaleOptions options, IReadOnlyList<IntelGpu> gpus)
    {
        lock (_gate)
        {
            InstallRequests.Add(options);
        }

        return false;
    }
}

internal static class GpuTestKit
{
    public static readonly IntelGpu Discrete = new("/dev/dri/renderD128", "0000:03:00.0", Integrated: false, NoAccess: false);
    public static readonly IntelGpu Integrated = new("/dev/dri/renderD129", IntelGpuDevices.IntegratedAddress, Integrated: true, NoAccess: false);

    /// <summary>The built Maki.Api as the GPU worker, with ONNX Runtime (or OpenVINO on the CPU) standing in for a GPU.</summary>
    public static GpuWorkerLaunch Launch(string backend = UpscaleOptions.OnnxRuntimeEngine, int delayMs = 0, int hangAt = 0)
    {
        var (executable, prefix) = ProbeChild.Command() ?? throw new InvalidOperationException("Maki.Api is not in the test output.");
        return new GpuWorkerLaunch(backend, Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName), Lease: null,
            (executable, prefix), delayMs, hangAt);
    }

    public static GpuWorker Worker(string backend = UpscaleOptions.OnnxRuntimeEngine, int delayMs = 0, int hangAt = 0) =>
        new("CPU", Launch(backend, delayMs, hangAt), NullLogger.Instance);

    /// <summary>Waits up to <paramref name="ms"/> for process <paramref name="pid"/> to end, then whether it did.</summary>
    public static bool Gone(int pid, int ms = 10_000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            if (clock.ElapsedMilliseconds > ms)
            {
                return false;
            }

            Thread.Sleep(50);
        }
    }
}
