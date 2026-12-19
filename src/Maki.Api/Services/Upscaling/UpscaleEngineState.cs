namespace Maki.Api.Services.Upscaling;

public sealed record UpscaleProbeEntry(
    bool Ok, DateTimeOffset At, string? Reason = null, string? Detail = null, string? Model = null, DateTimeOffset? RetryAfter = null,
    int Attempts = 0);

public sealed record UpscaleCalibrationEntry(
    int Threads, string? Model, string Winner, IReadOnlyDictionary<string, double> TilesPerSecond, DateTimeOffset At,
    bool Half = false, DateTimeOffset? RetryAfter = null, int Attempts = 0);

public sealed record UpscaleGpuDevice(string Id, string Name, string Type, string? Pci = null)
{
    public const string Discrete = "discrete";
    public const string Integrated = "integrated";
}

public sealed record UpscaleGpuDevicesEntry(
    bool Ok, DateTimeOffset At, string Sysfs, IReadOnlyList<UpscaleGpuDevice> Devices, string? Reason = null, string? Detail = null,
    DateTimeOffset? RetryAfter = null, int Attempts = 0);

public sealed record UpscaleGpuCrash(DateTimeOffset At, string? Worker);

public sealed record UpscaleGpuUnusable(string Reason, DateTimeOffset At);

public sealed record UpscaleLoadingEntry(string Key, int Pid, string Process, DateTimeOffset At, string? Model = null);

// Persists machine-local probe, calibration, crash-tripwire, and GPU state in {ConfigDir}/upscale-engines.json.
public sealed class UpscaleEngineState : IDisposable
{
    public const int SchemaVersion = 1;
    public const int CpuConfigVersion = 2;
    public const string FileName = "upscale-engines.json";
    public const string CrashedServer = "crashedServer";
    public const string FailedAtRuntime = "failedAtRuntime";

    private static readonly JsonSerializerOptions Indented = new(UpscaleProbe.Json) { WriteIndented = true };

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

    internal UpscaleEngineState(string path, Func<string> openVino, Func<string> cpu, ILogger logger)
    {
        _path = path;
        _openVino = openVino;
        _cpu = cpu;
        _logger = logger;
    }

    internal string FilePath => _path;

    public string? OpenVinoBuild { get { lock (_gate) return Current().OpenVinoBuild; } }

    public UpscaleProbeEntry? Probe(string key) { lock (_gate) return Current().Probes.GetValueOrDefault(key); }

    public bool SetProbe(string key, UpscaleProbeEntry entry, string? openVinoBuild = null, string? cpu = null) =>
        UpdateCpu(cpu, file =>
        {
            file.Probes[key] = entry;
            if (openVinoBuild is not null)
                file.OpenVinoBuild = openVinoBuild;
        });

    public UpscaleCalibrationEntry? Calibration(UpscaleModelId model) { lock (_gate) return Current().Calibration.GetValueOrDefault(model.Value); }

    public bool SetCalibration(UpscaleModelId model, UpscaleCalibrationEntry entry, string? cpu = null) =>
        UpdateCpu(cpu, file => file.Calibration[model.Value] = entry);

    private bool UpdateCpu(string? cpu, Action<StateFile> change)
    {
        lock (_gate)
        {
            var file = Current();
            if (cpu is not null && file.Cpu != cpu)
                return false;
            change(file);
            Write(file);
            return true;
        }
    }

    public void ClearCpuResults()
    {
        lock (_gate)
        {
            var file = Current();
            var failed = file.Probes.Where(p => !p.Value.Ok).Select(p => p.Key).ToList();
            if (failed.Count == 0 && file.Calibration.Count == 0)
                return;
            foreach (var key in failed)
                file.Probes.Remove(key);
            file.Calibration.Clear();
            Write(file);
        }
    }

    internal GpuView Gpu(string runtime) { lock (_gate) return ViewOf(GpuFor(runtime), runtime); }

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

    internal bool SetGpuDevices(string runtime, UpscaleGpuDevicesEntry entry) => GpuChange(runtime, f => f.GpuDevices = entry);
    internal bool SetGpuProbe(string runtime, string key, UpscaleProbeEntry entry) => GpuChange(runtime, f => f.GpuProbes[key] = entry);
    internal bool SetGpuShape(string runtime, string key, UpscaleProbeEntry entry) => GpuChange(runtime, f => f.GpuShapes[key] = entry);
    internal bool SetGpuUnusable(string runtime, string device, UpscaleGpuUnusable entry) => GpuChange(runtime, f => f.GpuUnusable[device] = entry);

    internal bool ClearGpuBackoffs(string runtime) => GpuChange(runtime, file =>
    {
        if (file.GpuDevices is { Ok: false })
            file.GpuDevices = null;
        RemoveRetryable(file.GpuProbes);
        RemoveRetryable(file.GpuShapes);

        static void RemoveRetryable(Dictionary<string, UpscaleProbeEntry> map)
        {
            foreach (var key in map.Where(p => p.Value is { Ok: false, RetryAfter: not null }).Select(p => p.Key).ToList())
                map.Remove(key);
        }
    });

    internal bool ClearGpuMarks(string runtime, string device) => GpuChange(runtime, file =>
    {
        file.GpuUnusable.Remove(device);
        file.GpuCrashes.Remove(device);
    });

    internal int? AddGpuCrash(string runtime, string device, string? worker, DateTimeOffset at, TimeSpan window)
    {
        int? count = null;
        GpuChange(runtime, file =>
        {
            if (!file.GpuCrashes.TryGetValue(device, out var crashes))
                file.GpuCrashes[device] = crashes = [];
            crashes.RemoveAll(c => at - c.At > window);
            if (worker is null || crashes.TrueForAll(c => c.Worker != worker))
                crashes.Add(new UpscaleGpuCrash(at, worker));
            count = crashes.Count;
        });
        return count;
    }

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

    // Drops results for a runtime that is no longer active so stale probes never reset a newer runtime.
    private bool GpuChange(string runtime, Action<StateFile> change)
    {
        lock (_gate)
        {
            if (Current().GpuRuntime is { } held && held != runtime)
                return false;
            var file = GpuFor(runtime);
            change(file);
            return Write(file);
        }
    }

    private StateFile GpuFor(string runtime)
    {
        var file = Current();
        if (file.GpuRuntime == runtime)
            return file;

        if (file.GpuRuntime is not null)
            _logger.LogInformation("Upscale GPU measurements were reset: Intel's GPU runtime changed ({Old} to {New})", file.GpuRuntime, runtime);

        file.GpuRuntime = runtime;
        file.GpuDevices = null;
        file.GpuProbes = [];
        file.GpuShapes = [];
        file.GpuCrashes = [];
        file.GpuUnusable = [];
        return file;
    }

    internal View Snapshot()
    {
        lock (_gate)
        {
            var file = Current();
            return new View(new Dictionary<string, UpscaleProbeEntry>(file.Probes),
                new Dictionary<string, UpscaleCalibrationEntry>(file.Calibration));
        }
    }

    public bool BeginLoading(string key, string? model = null)
    {
        lock (_gate)
        {
            var file = Current();
            if (file.Loading.Any(l => l.Key == key && l.Process == _process))
                return true;

            var entry = new UpscaleLoadingEntry(key, Environment.ProcessId, _process, DateTimeOffset.UtcNow, model);
            file.Loading.Add(entry);
            if (Write(file))
                return true;
            file.Loading.Remove(entry);
            return false;
        }
    }

    public void EndLoading(string key)
    {
        lock (_gate)
        {
            var file = Current();
            if (file.Loading.RemoveAll(l => l.Key == key && l.Process == _process) > 0)
                Write(file);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_file is not null && _file.Loading.RemoveAll(l => l.Process == _process) > 0)
                Write(_file);
        }
    }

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
                file = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_path), UpscaleProbe.Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not read {Path}; starting over", _path);
        }

        if (file is null)
            return Fresh(openVino, cpu);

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

        // Keep GPU state intact when only CPU engine configuration changes.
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

    private void Trip(StateFile file)
    {
        var left = file.Loading.Where(l => l.Process != _process).ToList();
        if (left.Count == 0)
            return;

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

    internal sealed record View(
        IReadOnlyDictionary<string, UpscaleProbeEntry> Probes, IReadOnlyDictionary<string, UpscaleCalibrationEntry> Calibration);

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
        public string? GpuRuntime { get; set; }
        public UpscaleGpuDevicesEntry? GpuDevices { get; set; }
        public Dictionary<string, UpscaleProbeEntry> GpuProbes { get; set; } = [];
        public Dictionary<string, UpscaleProbeEntry> GpuShapes { get; set; } = [];
        public Dictionary<string, List<UpscaleGpuCrash>> GpuCrashes { get; set; } = [];
        public Dictionary<string, UpscaleGpuUnusable> GpuUnusable { get; set; } = [];
    }
}
