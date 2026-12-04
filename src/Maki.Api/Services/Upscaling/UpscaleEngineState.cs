using System.Text.Json;
using Maki.Api.Configuration;

namespace Maki.Api.Services.Upscaling;

/// <summary>A probe's stored result for one engine configuration (<see cref="UpscaleEngines.ProbeKey"/>).</summary>
/// <param name="Reason">Why it failed: a <see cref="UpscaleProbe"/> reason, <see cref="UpscaleEngineState.CrashedServer"/> or <see cref="UpscaleEngineState.FailedAtRuntime"/>.</param>
/// <param name="Model">The model file's <see cref="ModelFingerprint"/>; another file makes the entry unknown.</param>
/// <param name="RetryAfter">A failure that is not lasting (a timeout) counts as unknown from then on.</param>
/// <param name="Attempts">How many such failures came in a row, which sets the next back-off.</param>
public sealed record UpscaleProbeEntry(
    bool Ok, DateTimeOffset At, string? Reason = null, string? Detail = null, string? Model = null, DateTimeOffset? RetryAfter = null,
    int Attempts = 0);

/// <summary>One model's calibration: tiles a second per candidate (<see cref="UpscaleEngines.CandidateKey"/>) and the winner.</summary>
/// <param name="Threads">The <see cref="UpscaleOptions.Threads"/> it was measured at; another value makes it stale.</param>
/// <param name="Model">The model file's <see cref="ModelFingerprint"/> then; another file makes it stale.</param>
/// <param name="RetryAfter">
/// Set when ONNX Runtime itself could not be measured: the entry keeps the model on ONNX Runtime until then and is
/// stale after, so the calibration does not run again after every quiet spell.
/// </param>
public sealed record UpscaleCalibrationEntry(
    int Threads, string? Model, string Winner, IReadOnlyDictionary<string, double> TilesPerSecond, DateTimeOffset At,
    bool Half = false, DateTimeOffset? RetryAfter = null, int Attempts = 0);

/// <summary>An Intel GPU as OpenVINO lists it in the <c>devices</c> probe.</summary>
/// <param name="Id">The OpenVINO device, such as <c>GPU.1</c>; the order can change between starts.</param>
/// <param name="Type"><c>discrete</c> or <c>integrated</c>.</param>
/// <param name="Pci">Its PCI address from <c>DEVICE_PCI_INFO</c> as sysfs writes it, such as <c>0000:03:00.0</c>; null when the plugin does not say.</param>
public sealed record UpscaleGpuDevice(string Id, string Name, string Type, string? Pci = null)
{
    public const string Discrete = "discrete";
    public const string Integrated = "integrated";
}

/// <summary>The last <c>devices</c> probe.</summary>
/// <param name="Sysfs">The sysfs GPU list it ran for (<see cref="UpscaleGpu.SysfsSignature"/>); another list makes it stale.</param>
/// <param name="RetryAfter">A failure is listed again from then on.</param>
/// <param name="Attempts">Failures in a row, which set the next back-off.</param>
public sealed record UpscaleGpuDevicesEntry(
    bool Ok, DateTimeOffset At, string Sysfs, IReadOnlyList<UpscaleGpuDevice> Devices, string? Reason = null, string? Detail = null,
    DateTimeOffset? RetryAfter = null, int Attempts = 0);

/// <summary>One GPU worker that died, counted once however many pages saw it.</summary>
/// <param name="Worker">The child's own id (<see cref="GpuWorkerException.Worker"/>).</param>
public sealed record UpscaleGpuCrash(DateTimeOffset At, string? Worker);

/// <summary>A GPU device Maki stopped using, until the state file is discarded or the runtime changes.</summary>
/// <param name="Reason"><see cref="UpscaleGpu.Crashed"/> or <see cref="UpscaleProbe.WrongOutput"/>.</param>
public sealed record UpscaleGpuUnusable(string Reason, DateTimeOffset At);

/// <summary>An OpenVINO configuration the server process was loading or running a first page on.</summary>
/// <param name="Process">The process that wrote it, unique per start (a pid repeats across container restarts).</param>
/// <param name="Model">The model file's <see cref="ModelFingerprint"/>, carried into a <see cref="UpscaleEngineState.CrashedServer"/> entry.</param>
public sealed record UpscaleLoadingEntry(string Key, int Pid, string Process, DateTimeOffset At, string? Model = null);

/// <summary>
/// What Maki learned about the upscale engines on this machine: probe results, calibrations, the crash
/// tripwire and the GPU's devices, probes, verified shapes and worker crashes, in <c>{ConfigDir}/upscale-engines.json</c>.
/// The GPU entries belong to one GPU runtime and are dropped when it changes. It is machine state, so it sits outside <c>maki.db</c>
/// and backups. The whole file is discarded when its schema, the OpenVINO libraries or the CPU signature
/// (<see cref="CpuTopology.Snapshot.Signature"/>) differ from the running process; deleting it is always safe and
/// makes Maki probe and measure again. Read lazily on first use, so startup touches nothing. Writes go to a temp
/// file, flushed to disk, and a rename, under one lock. Disposing it (a clean shutdown) clears this process's
/// tripwire entries; a native crash never gets there.
/// </summary>
public sealed class UpscaleEngineState : IDisposable
{
    public const int SchemaVersion = 1;
    public const int CpuConfigVersion = 2;
    public const string FileName = "upscale-engines.json";

    /// <summary>The server process died between loading the configuration and finishing a page on it.</summary>
    public const string CrashedServer = "crashedServer";

    /// <summary>OpenVINO threw while loading, compiling or running a page in the server.</summary>
    public const string FailedAtRuntime = "failedAtRuntime";

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Func<string> _openVino;
    private readonly Func<string> _cpu;
    private readonly ILogger _logger;
    private readonly string _process = Guid.NewGuid().ToString("N");
    private StateFile? _file;
    private bool _writeFailed;

    public UpscaleEngineState(AppPaths paths, OpenVinoRuntime runtime, ILogger<UpscaleEngineState> logger)
        : this(Path.Combine(paths.ConfigDir, FileName), () => runtime.Identity, static () => CpuTopology.Current.Signature, logger)
    {
    }

    /// <param name="openVino">The libraries' identity, compared with the file's.</param>
    /// <param name="cpu">The CPU signature, read on every use, so a cpuset change is seen.</param>
    internal UpscaleEngineState(string path, Func<string> openVino, Func<string> cpu, ILogger logger)
    {
        _path = path;
        _openVino = openVino;
        _cpu = cpu;
        _logger = logger;
    }

    internal string FilePath => _path;

    /// <summary>The OpenVINO build the last probe reported, for Health.</summary>
    public string? OpenVinoBuild
    {
        get
        {
            lock (_gate)
            {
                return Current().OpenVinoBuild;
            }
        }
    }

    public UpscaleProbeEntry? Probe(string key)
    {
        lock (_gate)
        {
            return Current().Probes.GetValueOrDefault(key);
        }
    }

    /// <param name="cpu">
    /// The CPU signature the probe started under. When the CPUs are not those now, the result is dropped and false is
    /// returned: it describes a configuration this process no longer has.
    /// </param>
    public bool SetProbe(string key, UpscaleProbeEntry entry, string? openVinoBuild = null, string? cpu = null)
    {
        lock (_gate)
        {
            var file = Current();
            if (cpu is not null && file.Cpu != cpu)
            {
                return false;
            }

            file.Probes[key] = entry;
            if (openVinoBuild is not null)
            {
                file.OpenVinoBuild = openVinoBuild;
            }

            Write(file);
            return true;
        }
    }

    public UpscaleCalibrationEntry? Calibration(UpscaleModelId model)
    {
        lock (_gate)
        {
            return Current().Calibration.GetValueOrDefault(model.Value);
        }
    }

    /// <param name="cpu">As for <see cref="SetProbe"/>: the signature the calibration started under.</param>
    public bool SetCalibration(UpscaleModelId model, UpscaleCalibrationEntry entry, string? cpu = null)
    {
        lock (_gate)
        {
            var file = Current();
            if (cpu is not null && file.Cpu != cpu)
            {
                return false;
            }

            file.Calibration[model.Value] = entry;
            Write(file);
            return true;
        }
    }

    /// <summary>
    /// Forgets every failed CPU probe (a crash or the tripwire included) and every calibration, so the CPU engines are
    /// probed and measured again. Passed probes and the GPU's entries stay.
    /// </summary>
    public void ClearCpuResults()
    {
        lock (_gate)
        {
            var file = Current();
            var failed = file.Probes.Where(p => !p.Value.Ok).Select(p => p.Key).ToList();
            if (failed.Count == 0 && file.Calibration.Count == 0)
            {
                return;
            }

            foreach (var key in failed)
            {
                file.Probes.Remove(key);
            }

            file.Calibration.Clear();
            Write(file);
        }
    }

    /// <summary>
    /// The GPU entries as they hold for the runtime <paramref name="runtime"/> (its <see cref="GpuRuntimeResolved.Identity"/>),
    /// the one in use now. Entries written for another runtime are dropped first, with one Information line, so a new
    /// driver is probed and its shapes verified afresh.
    /// </summary>
    internal GpuView Gpu(string runtime)
    {
        lock (_gate)
        {
            return ViewOf(GpuFor(runtime), runtime);
        }
    }

    /// <summary>The GPU entries when they were written for <paramref name="runtime"/>, else none; never drops anything.</summary>
    internal GpuView GpuIfCurrent(string runtime)
    {
        lock (_gate)
        {
            var file = Current();
            return ViewOf(file.GpuRuntime == runtime ? file : new StateFile(), runtime);
        }
    }

    private static GpuView ViewOf(StateFile file, string runtime) =>
        new(runtime, file.GpuDevices, new Dictionary<string, UpscaleProbeEntry>(file.GpuProbes),
            new Dictionary<string, UpscaleProbeEntry>(file.GpuShapes),
            file.GpuCrashes.ToDictionary(c => c.Key, c => (IReadOnlyList<UpscaleGpuCrash>)[.. c.Value]),
            new Dictionary<string, UpscaleGpuUnusable>(file.GpuUnusable));

    internal bool SetGpuDevices(string runtime, UpscaleGpuDevicesEntry entry) =>
        GpuChange(runtime, file => file.GpuDevices = entry);

    /// <summary>A GPU engine probe, keyed by <see cref="UpscaleGpu.ProbeKey"/>.</summary>
    internal bool SetGpuProbe(string runtime, string key, UpscaleProbeEntry entry) =>
        GpuChange(runtime, file => file.GpuProbes[key] = entry);

    /// <summary>A verified (or failed) shape, keyed by <see cref="UpscaleGpu.ShapeKey"/>.</summary>
    internal bool SetGpuShape(string runtime, string key, UpscaleProbeEntry entry) =>
        GpuChange(runtime, file => file.GpuShapes[key] = entry);

    /// <summary>
    /// Forgets the back-offs of runtime <paramref name="runtime"/>: a failed device list, and engine probes and shapes that
    /// failed for a reason that is not lasting (a timeout), so they are tried again at once. Crashes, the unusable mark and
    /// lasting failures stay, since pages rely on them. For an admin's Check again.
    /// </summary>
    internal bool ClearGpuBackoffs(string runtime) =>
        GpuChange(runtime, file =>
        {
            if (file.GpuDevices is { Ok: false })
            {
                file.GpuDevices = null;
            }

            foreach (var key in file.GpuProbes.Where(p => p.Value is { Ok: false, RetryAfter: not null }).Select(p => p.Key).ToList())
            {
                file.GpuProbes.Remove(key);
            }

            foreach (var key in file.GpuShapes.Where(p => p.Value is { Ok: false, RetryAfter: not null }).Select(p => p.Key).ToList())
            {
                file.GpuShapes.Remove(key);
            }
        });

    /// <summary>
    /// Clears <paramref name="device"/>'s crashes and unusable mark once setup's own probes passed on it: the admin asked for
    /// the test and the device passed it now.
    /// </summary>
    internal bool ClearGpuMarks(string runtime, string device) =>
        GpuChange(runtime, file =>
        {
            file.GpuUnusable.Remove(device);
            file.GpuCrashes.Remove(device);
        });

    /// <param name="device">The device's key (<see cref="UpscaleGpu.DeviceKey"/>).</param>
    internal bool SetGpuUnusable(string runtime, string device, UpscaleGpuUnusable entry) =>
        GpuChange(runtime, file => file.GpuUnusable[device] = entry);

    /// <summary>
    /// Records that worker <paramref name="worker"/> died on <paramref name="device"/> and returns how many workers died
    /// there within <paramref name="window"/>; a worker already counted is not counted again. Null when the GPU entries
    /// belong to another runtime by now, and nothing is recorded.
    /// </summary>
    internal int? AddGpuCrash(string runtime, string device, string? worker, DateTimeOffset at, TimeSpan window)
    {
        int? count = null;
        GpuChange(runtime, file =>
        {
            if (!file.GpuCrashes.TryGetValue(device, out var crashes))
            {
                file.GpuCrashes[device] = crashes = [];
            }

            crashes.RemoveAll(c => at - c.At > window);
            if (worker is null || crashes.TrueForAll(c => c.Worker != worker))
            {
                crashes.Add(new UpscaleGpuCrash(at, worker));
            }

            count = crashes.Count;
        });
        return count;
    }

    /// <summary>
    /// Replaces every GPU entry with <paramref name="view"/>, written for its runtime: a newer runtime that passed the GPU
    /// probe keeps what it was probed and verified with.
    /// </summary>
    internal bool ReplaceGpu(GpuView view)
    {
        lock (_gate)
        {
            var file = Current();
            file.GpuRuntime = view.Runtime;
            file.GpuDevices = view.Devices;
            file.GpuProbes = new Dictionary<string, UpscaleProbeEntry>(view.Probes);
            file.GpuShapes = new Dictionary<string, UpscaleProbeEntry>(view.Shapes);
            file.GpuCrashes = view.Crashes.ToDictionary(c => c.Key, c => c.Value.ToList());
            file.GpuUnusable = new Dictionary<string, UpscaleGpuUnusable>(view.Unusable);
            return Write(file);
        }
    }

    /// <summary>
    /// Changes the GPU entries of <paramref name="runtime"/>. A result for a runtime that is no longer the one in use (a
    /// probe or a worker that started before a promotion) is dropped, so it never resets the newer runtime's entries.
    /// </summary>
    private bool GpuChange(string runtime, Action<StateFile> change)
    {
        lock (_gate)
        {
            if (Current().GpuRuntime is { } held && held != runtime)
            {
                return false;
            }

            var file = GpuFor(runtime);
            change(file);
            return Write(file);
        }
    }

    /// <summary>Under the lock: the file, with its GPU entries dropped when they were written for another runtime.</summary>
    private StateFile GpuFor(string runtime)
    {
        var file = Current();
        if (file.GpuRuntime == runtime)
        {
            return file;
        }

        if (file.GpuRuntime is not null)
        {
            _logger.LogInformation("Upscale GPU measurements were reset: Intel's GPU runtime changed ({Old} to {New})", file.GpuRuntime,
                runtime);
        }

        file.GpuRuntime = runtime;
        file.GpuDevices = null;
        file.GpuProbes = [];
        file.GpuShapes = [];
        file.GpuCrashes = [];
        file.GpuUnusable = [];
        return file;
    }

    /// <summary>The probes and calibrations as one consistent reading.</summary>
    internal View Snapshot()
    {
        lock (_gate)
        {
            var file = Current();
            return new View(new Dictionary<string, UpscaleProbeEntry>(file.Probes),
                new Dictionary<string, UpscaleCalibrationEntry>(file.Calibration));
        }
    }

    /// <summary>
    /// The tripwire: written before the server loads <paramref name="key"/> or runs a first page on it in this
    /// process. False when it could not be saved: nothing is kept then, and OpenVINO must not be entered.
    /// </summary>
    public bool BeginLoading(string key, string? model = null)
    {
        lock (_gate)
        {
            var file = Current();
            if (file.Loading.Any(l => l.Key == key && l.Process == _process))
            {
                return true;
            }

            var entry = new UpscaleLoadingEntry(key, Environment.ProcessId, _process, DateTimeOffset.UtcNow, model);
            file.Loading.Add(entry);
            if (Write(file))
            {
                return true;
            }

            file.Loading.Remove(entry);
            return false;
        }
    }

    /// <summary>Clears the tripwire once the page on <paramref name="key"/> ended without taking the process down.</summary>
    public void EndLoading(string key)
    {
        lock (_gate)
        {
            var file = Current();
            if (file.Loading.RemoveAll(l => l.Key == key && l.Process == _process) > 0)
            {
                Write(file);
            }
        }
    }

    /// <summary>A clean shutdown: this process's tripwire entries go, so the next start does not read them as a crash.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_file is not null && _file.Loading.RemoveAll(l => l.Process == _process) > 0)
            {
                Write(_file);
            }
        }
    }

    /// <summary>The file as this process sees it, read on first use and discarded when it no longer describes this machine.</summary>
    private StateFile Current()
    {
        var openVino = _openVino();
        var cpu = _cpu();
        if (_file is null)
        {
            _file = Read(openVino, cpu);
            Trip(_file);
        }
        else if (_file.OpenVino != openVino || _file.Cpu != cpu)
        {
            _logger.LogInformation("Upscale engine measurements were reset: {Why}", Why(_file, openVino, cpu));
            _file = Fresh(openVino, cpu);
            Write(_file);
        }

        return _file;
    }

    private StateFile Read(string openVino, string cpu)
    {
        StateFile? file = null;
        try
        {
            if (File.Exists(_path))
            {
                file = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_path), UpscaleProbe.Json);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not read {Path}; starting over", _path);
        }

        if (file is null)
        {
            return Fresh(openVino, cpu);
        }

        if (file.Version != SchemaVersion || file.OpenVino != openVino || file.Cpu != cpu)
        {
            _logger.LogInformation("Upscale engine measurements were reset: {Why}", Why(file, openVino, cpu));
            return Fresh(openVino, cpu);
        }

        file.Probes ??= [];
        file.Calibration ??= [];
        file.Loading ??= [];
        file.GpuProbes ??= [];
        file.GpuShapes ??= [];
        file.GpuCrashes ??= [];
        file.GpuUnusable ??= [];

        // Keep GPU state intact when only the CPU engine configuration changes (e.g., stream/thread split or denormals).
        if (file.CpuConfigVersion != CpuConfigVersion)
        {
            _logger.LogInformation(
                "CPU upscale engine measurements were reset: CPU configuration version changed ({From} to {To})",
                file.CpuConfigVersion, CpuConfigVersion);
            file.CpuConfigVersion = CpuConfigVersion;
            file.Probes.Clear();
            file.Calibration.Clear();
            file.Loading.Clear();
            Write(file);
        }

        return file;
    }

    /// <summary>A loading entry another process left means it died between the load and its first page.</summary>
    private void Trip(StateFile file)
    {
        var left = file.Loading.Where(l => l.Process != _process).ToList();
        if (left.Count == 0)
        {
            return;
        }

        foreach (var entry in left)
        {
            file.Probes[entry.Key] = new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, CrashedServer,
                $"process {entry.Pid} stopped after loading it at {entry.At:u}", entry.Model);
            file.Loading.Remove(entry);
            _logger.LogInformation(
                "The server stopped while loading upscale engine {Key} (process {Pid}, {At:u}) and before a page finished on it; it stays off",
                entry.Key, entry.Pid, entry.At);
        }

        Write(file);
    }

    private static string Why(StateFile file, string openVino, string cpu) =>
        file.Version != SchemaVersion ? $"the file's version is {file.Version}, not {SchemaVersion}"
        : file.OpenVino != openVino ? $"the OpenVINO libraries changed ({file.OpenVino} to {openVino})"
        : $"the CPUs changed ({file.Cpu} to {cpu})";

    private static StateFile Fresh(string openVino, string cpu) =>
        new() { Version = SchemaVersion, CpuConfigVersion = CpuConfigVersion, OpenVino = openVino, Cpu = cpu };

    /// <summary>False when the file could not be saved. What is in memory still holds for this process; the next write tries again.</summary>
    private bool Write(StateFile file)
    {
        var temp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, file, Indented);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _path, overwrite: true);
            _writeFailed = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_writeFailed)
            {
                _writeFailed = true;
                _logger.LogInformation(ex, "Could not save {Path}", _path);
            }

            return false;
        }
    }

    private static readonly JsonSerializerOptions Indented = new(UpscaleProbe.Json) { WriteIndented = true };

    internal sealed record View(
        IReadOnlyDictionary<string, UpscaleProbeEntry> Probes, IReadOnlyDictionary<string, UpscaleCalibrationEntry> Calibration);

    /// <summary>The GPU entries for one runtime.</summary>
    internal sealed record GpuView(
        string Runtime,
        UpscaleGpuDevicesEntry? Devices,
        IReadOnlyDictionary<string, UpscaleProbeEntry> Probes,
        IReadOnlyDictionary<string, UpscaleProbeEntry> Shapes,
        IReadOnlyDictionary<string, IReadOnlyList<UpscaleGpuCrash>> Crashes,
        IReadOnlyDictionary<string, UpscaleGpuUnusable> Unusable);

    private sealed class StateFile
    {
        public int Version { get; set; }
        public int CpuConfigVersion { get; set; }
        public string? OpenVino { get; set; }
        public string? OpenVinoBuild { get; set; }
        public string? Cpu { get; set; }
        public Dictionary<string, UpscaleProbeEntry> Probes { get; set; } = [];
        public Dictionary<string, UpscaleCalibrationEntry> Calibration { get; set; } = [];
        public List<UpscaleLoadingEntry> Loading { get; set; } = [];

        /// <summary>The GPU runtime's identity the GPU entries below were written for.</summary>
        public string? GpuRuntime { get; set; }
        public UpscaleGpuDevicesEntry? GpuDevices { get; set; }
        public Dictionary<string, UpscaleProbeEntry> GpuProbes { get; set; } = [];
        public Dictionary<string, UpscaleProbeEntry> GpuShapes { get; set; } = [];
        public Dictionary<string, List<UpscaleGpuCrash>> GpuCrashes { get; set; } = [];
        public Dictionary<string, UpscaleGpuUnusable> GpuUnusable { get; set; } = [];
    }
}
