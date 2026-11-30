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

/// <summary>An OpenVINO configuration the server process was loading or running a first page on.</summary>
/// <param name="Process">The process that wrote it, unique per start (a pid repeats across container restarts).</param>
/// <param name="Model">The model file's <see cref="ModelFingerprint"/>, carried into a <see cref="UpscaleEngineState.CrashedServer"/> entry.</param>
public sealed record UpscaleLoadingEntry(string Key, int Pid, string Process, DateTimeOffset At, string? Model = null);

/// <summary>
/// What Maki learned about the upscale engines on this machine: probe results, calibrations and the crash
/// tripwire, in <c>{ConfigDir}/upscale-engines.json</c>. It is machine state, so it sits outside <c>maki.db</c>
/// and backups. The whole file is discarded when its schema, the OpenVINO libraries or the CPU signature
/// (<see cref="CpuTopology.Snapshot.Signature"/>) differ from the running process; deleting it is always safe and
/// makes Maki probe and measure again. Read lazily on first use, so startup touches nothing. Writes go to a temp
/// file, flushed to disk, and a rename, under one lock. Disposing it (a clean shutdown) clears this process's
/// tripwire entries; a native crash never gets there.
/// </summary>
public sealed class UpscaleEngineState : IDisposable
{
    public const int SchemaVersion = 1;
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

    private static StateFile Fresh(string openVino, string cpu) => new() { Version = SchemaVersion, OpenVino = openVino, Cpu = cpu };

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

    private sealed class StateFile
    {
        public int Version { get; set; }
        public string? OpenVino { get; set; }
        public string? OpenVinoBuild { get; set; }
        public string? Cpu { get; set; }
        public Dictionary<string, UpscaleProbeEntry> Probes { get; set; } = [];
        public Dictionary<string, UpscaleCalibrationEntry> Calibration { get; set; } = [];
        public List<UpscaleLoadingEntry> Loading { get; set; } = [];
    }
}
