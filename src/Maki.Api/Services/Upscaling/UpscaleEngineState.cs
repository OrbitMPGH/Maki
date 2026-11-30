using System.Text.Json;
using Maki.Api.Configuration;

namespace Maki.Api.Services.Upscaling;

/// <summary>A probe's stored result for one engine configuration (<see cref="UpscaleEngines.ProbeKey"/>).</summary>
/// <param name="Reason">Why it failed: a <see cref="UpscaleProbe"/> reason, <see cref="UpscaleEngineState.CrashedServer"/> or <see cref="UpscaleEngineState.FailedAtRuntime"/>.</param>
public sealed record UpscaleProbeEntry(bool Ok, DateTimeOffset At, string? Reason = null, string? Detail = null);

/// <summary>One model's calibration: tiles a second per candidate (<see cref="UpscaleEngines.CandidateKey"/>) and the winner.</summary>
/// <param name="Threads">The <see cref="UpscaleOptions.Threads"/> it was measured at; another value makes it stale.</param>
/// <param name="ModelLength">The model file's length then; another file makes it stale.</param>
public sealed record UpscaleCalibrationEntry(
    int Threads, long ModelLength, string Winner, IReadOnlyDictionary<string, double> TilesPerSecond, DateTimeOffset At,
    bool Half = false);

/// <summary>An OpenVINO configuration the server process was loading and has not finished a page on yet.</summary>
/// <param name="Process">The process that wrote it, unique per start (a pid repeats across container restarts).</param>
public sealed record UpscaleLoadingEntry(string Key, int Pid, string Process, DateTimeOffset At);

/// <summary>
/// What Maki learned about the upscale engines on this machine: probe results, calibrations and the crash
/// tripwire, in <c>{ConfigDir}/upscale-engines.json</c>. It is machine state, so it sits outside <c>maki.db</c>
/// and backups. The whole file is discarded when its schema, the OpenVINO libraries or the CPU signature
/// (<see cref="CpuTopology.Snapshot.Signature"/>) differ from the running process; deleting it is always safe and
/// makes Maki probe and measure again. Read lazily on first use, so startup touches nothing. Writes go to a temp
/// file and a rename, under one lock.
/// </summary>
public sealed class UpscaleEngineState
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

    public void SetProbe(string key, UpscaleProbeEntry entry, string? openVinoBuild = null)
    {
        lock (_gate)
        {
            var file = Current();
            file.Probes[key] = entry;
            if (openVinoBuild is not null)
            {
                file.OpenVinoBuild = openVinoBuild;
            }

            Write(file);
        }
    }

    public UpscaleCalibrationEntry? Calibration(UpscaleModelId model)
    {
        lock (_gate)
        {
            return Current().Calibration.GetValueOrDefault(model.Value);
        }
    }

    public void SetCalibration(UpscaleModelId model, UpscaleCalibrationEntry entry)
    {
        lock (_gate)
        {
            var file = Current();
            file.Calibration[model.Value] = entry;
            Write(file);
        }
    }

    /// <summary>The tripwire: written before the server's first load of <paramref name="key"/> in this process.</summary>
    public void BeginLoading(string key)
    {
        lock (_gate)
        {
            var file = Current();
            if (file.Loading.Any(l => l.Key == key && l.Process == _process))
            {
                return;
            }

            file.Loading.Add(new UpscaleLoadingEntry(key, Environment.ProcessId, _process, DateTimeOffset.UtcNow));
            Write(file);
        }
    }

    /// <summary>Clears the tripwire once a page on <paramref name="key"/> completed, or once it failed in a way that was caught.</summary>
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
                $"process {entry.Pid} stopped after loading it at {entry.At:u}");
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

    private void Write(StateFile file)
    {
        var temp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(file, Indented));
            File.Move(temp, _path, overwrite: true);
            _writeFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What is in memory still holds for this process; the next write tries again.
            if (!_writeFailed)
            {
                _writeFailed = true;
                _logger.LogInformation(ex, "Could not save {Path}", _path);
            }
        }
    }

    private static readonly JsonSerializerOptions Indented = new(UpscaleProbe.Json) { WriteIndented = true };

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
