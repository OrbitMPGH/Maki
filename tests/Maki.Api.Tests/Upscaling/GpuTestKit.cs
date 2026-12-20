using Maki.Api.Services.Upscaling;
namespace Maki.Api.Tests.Upscaling;
internal sealed class FakeGpuRuntime(string root) : IGpuRuntime {
    private readonly Lock _gate = new();
    public GpuRuntimeResolved? Current { get; set; } = Folder(root, "current");
    public GpuRuntimeResolved? Candidate { get; set; }
    public List<UpscaleOptions> InstallRequests { get; } = [];
    public List<string> Promoted { get; } = [];
    public List<string> Rejected { get; } = [];
    public int Leases;
    public int Released;
    public GpuRuntimeResolved? LeaseInstead { get; set; }
    public static GpuRuntimeResolved Folder(string root, string name, string? version = null) {
        var vendors = Path.Combine(root, name, "vendors"); Directory.CreateDirectory(vendors);
        return new GpuRuntimeResolved(version is null ? GpuRuntime.SourceFolder : GpuRuntime.SourceDownload, version is null ? $"folder:{name}" : $"intel:{version}", version, null, vendors, Path.Combine(root, name, "libigdrcl.so"));
    }
    public GpuRuntimeResolved? Resolve() => Current;
    public GpuRuntimeLease? ResolveAndUse() {
        Interlocked.Increment(ref Leases);
        return (LeaseInstead ?? Current) is { } current ? new GpuRuntimeLease(current, null, null, () => Interlocked.Increment(ref Released)) : null;
    }
    public GpuRuntimeResolved? ResolveCandidate() => Candidate;
    public GpuRuntimeLease? ResolveCandidateAndUse() => Candidate is { } candidate ? new GpuRuntimeLease(candidate, null, null) : null;
    public bool Promote(string candidate) {
        lock (_gate) { Promoted.Add(candidate); (Current, Candidate) = (Candidate, null); return true; }
    }
    public bool Reject(string candidate) {
        lock (_gate) { Rejected.Add(candidate); Candidate = null; return true; }
    }
    public bool RequestInstall(UpscaleOptions options, IReadOnlyList<IntelGpu> gpus) {
        lock (_gate) { InstallRequests.Add(options); }
        return false;
    }
    public GpuRuntimeSnapshot? State { get; set; }
    public List<bool> SnapshotsNeeded { get; } = [];
    public int TriedAgain;
    public bool RemoveAnswer { get; set; } = true;
    public int Removed;
    public GpuRuntimeSnapshot Snapshot(bool needed = true) {
        lock (_gate) { SnapshotsNeeded.Add(needed); }
        return State ?? (Current is { } current ? new GpuRuntimeSnapshot("installed", null, current.Version, null, current.Source, null, null, null) : new GpuRuntimeSnapshot(needed ? "missing" : "notNeeded", null, null, null, null, null, null, null));
    }
    public Task TryAgain() { Interlocked.Increment(ref TriedAgain); return Task.CompletedTask; }
    public bool Remove() { Interlocked.Increment(ref Removed); return RemoveAnswer; }
}
internal static class GpuTestKit {
    public static readonly IntelGpu Discrete = new("/dev/dri/renderD128", "0000:03:00.0", Integrated: false, NoAccess: false);
    public static readonly IntelGpu Integrated = new("/dev/dri/renderD129", IntelGpuDevices.IntegratedAddress, Integrated: true, NoAccess: false);
    public static readonly UpscaleGpuDevice DiscreteDevice = new("GPU.0", "Test GPU", UpscaleGpuDevice.Discrete, Discrete.PciAddress);
    public static string DiscreteKey => UpscaleGpu.DeviceKey(DiscreteDevice);
    public static GpuWorkerLaunch Launch(string backend = UpscaleOptions.OnnxRuntimeEngine, int delayMs = 0, int hangAt = 0, Func<GpuRuntimeLease?>? lease = null, int skew = 0) {
        var (executable, prefix) = ProbeChild.Command() ?? throw new InvalidOperationException("Maki.Api is not in the test output.");
        return new GpuWorkerLaunch(backend, Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName), lease, (executable, prefix), delayMs, hangAt, Device: "CPU", TestSkew: skew);
    }
    public static GpuWorker Worker(string backend = UpscaleOptions.OnnxRuntimeEngine, int delayMs = 0, int hangAt = 0) => new("CPU", Launch(backend, delayMs, hangAt), NullLogger.Instance);
    public static bool Gone(int pid, int ms = 10_000) {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true) {
            try {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.HasExited) { return true; }
            } catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
            if (clock.ElapsedMilliseconds > ms) { return false; }
            Thread.Sleep(50);
        }
    }
}
