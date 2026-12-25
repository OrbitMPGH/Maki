using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// One <c>run</c> request for <see cref="UpscaleProbe"/>: the built-in sample page through one engine configuration.
/// </summary>
/// <param name="Engine"><see cref="UpscaleOptions.OpenVinoEngine"/> or <see cref="UpscaleOptions.OnnxRuntimeEngine"/>.</param>
/// <param name="Model">The model id; <paramref name="Path"/> is its file.</param>
/// <param name="Threads">The server's <see cref="UpscaleOptions.Threads"/>: workers for ONNX Runtime and for the stitch.</param>
/// <param name="Seconds">How long to time whole passes after the first. 0 times nothing.</param>
/// <param name="Half">Only the top half of the sample page, for a very slow machine.</param>
/// <param name="OpenVinoFolder">Where the libraries are; null for <c>openvino/</c> beside the app.</param>
/// <param name="SampleTiles">
/// More than 0: only time this many inferred tiles on ONNX Runtime and report seconds a tile and the page's
/// inferred tiles, a cheap first measurement that sizes the rest.
/// </param>
/// <param name="ExpectedSeconds">The parent's estimate of one pass over the page asked for, which sets the child's timeout.</param>
/// <param name="Device">The OpenVINO device: <c>CPU</c>, or a GPU such as <c>GPU.1</c> for a GPU <c>run</c> or <c>verify</c>.</param>
/// <param name="ContextWidth">For <c>verify</c>: the one GPU shape to compile and compare.</param>
/// <param name="ExpectedGpus">For <c>devices</c>: the Intel GPUs sysfs lists; OpenVINO may not show more.</param>
public sealed record UpscaleProbeRequest(
    string Engine,
    string Model,
    string Path,
    int Threads,
    int TileSize = UpscaleTiling.TileSize,
    bool Square = false,
    int Streams = 0,
    bool Pinned = false,
    int InFlight = 0,
    double Seconds = 0,
    bool Half = false,
    string Device = "CPU",
    string Kind = UpscaleProbeRequest.RunKind,
    string? OpenVinoFolder = null,
    int SampleTiles = 0,
    double ExpectedSeconds = 0,
    int ContextWidth = 0,
    int ContextHeight = 0,
    int ExpectedGpus = 0,
    IReadOnlyList<int[]>? Shapes = null,
    int InferenceThreads = 0,
    string? CacheDir = null)
{
    public const string RunKind = "run";
    public const string DevicesKind = "devices";
    public const string VerifyKind = "verify";

    /// <summary>A request that opens a GPU, and so runs with Intel's runtime in its environment.</summary>
    public bool OnGpu => Kind == DevicesKind || Device.StartsWith("GPU", StringComparison.Ordinal);
}

/// <summary>The one JSON line a probe child writes.</summary>
/// <param name="MaxDifference">The largest difference in 8-bit levels from ONNX Runtime on the same tiles; OpenVINO only.</param>
/// <param name="FirstPassSeconds">The first whole pass, which warms the engine up and is not timed.</param>
/// <param name="TilesPerSecond">Inferred tiles a second over the passes after the first, when timing was asked for.</param>
/// <param name="Effective">OpenVINO's properties read back after the compile.</param>
/// <param name="SecondsPerTile">For a <see cref="UpscaleProbeRequest.SampleTiles"/> request: wall seconds a tile at the request's threads.</param>
/// <param name="PageTiles">For a <see cref="UpscaleProbeRequest.SampleTiles"/> request: the inferred tiles of the whole sample page.</param>
public sealed record UpscaleProbeOutput(
    bool Ok,
    string? Reason = null,
    string? Error = null,
    int? MaxDifference = null,
    double FirstPassSeconds = 0,
    double TilesPerSecond = 0,
    int Tiles = 0,
    int Passes = 0,
    string? OpenVino = null,
    IReadOnlyDictionary<string, string>? Effective = null,
    double SecondsPerTile = 0,
    int PageTiles = 0,
    IReadOnlyList<UpscaleGpuDevice>? Devices = null,
    IReadOnlyList<UpscaleShapeCheck>? ShapeChecks = null);

/// <summary>One context shape a <c>verify</c> probe checked: the largest difference from ONNX Runtime in 8-bit levels.</summary>
public sealed record UpscaleShapeCheck(int Width, int Height, int MaxDifference);

/// <param name="Reason">Null when passed, else one of the <see cref="UpscaleProbe"/> reason codes.</param>
/// <param name="Detail">What the child said, or its exit code, for a log line.</param>
public sealed record UpscaleProbeResult(bool Passed, string? Reason, UpscaleProbeOutput? Output, string? Detail)
{
    public static UpscaleProbeResult Fail(string reason, string? detail, UpscaleProbeOutput? output = null) =>
        new(false, reason, output, detail);
}

/// <summary>Runs an engine configuration in a child process. Tests use a fake.</summary>
public interface IUpscaleProbe
{
    /// <summary>Never throws for a failed or crashed child. Throws <see cref="OperationCanceledException"/> (the child killed) when cancelled.</summary>
    Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, CancellationToken ct);

    /// <summary>As <see cref="RunAsync(UpscaleProbeRequest, CancellationToken)"/>, with these variables added to the child's environment.</summary>
    Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, IReadOnlyDictionary<string, string>? environment, CancellationToken ct) =>
        RunAsync(request, ct);
}

/// <summary>
/// Runs an upscale engine configuration in a child copy of this process before the server trusts it. A
/// native abort cannot be caught in process, and OpenVINO 2026.4.1 aborted or corrupted its heap under a sparse
/// container cpuset, sometimes only at exit. The child (<see cref="Argument"/>, dispatched in <c>Program.cs</c>
/// before logging or config) runs the whole sample page at full concurrency, compares it with ONNX Runtime,
/// optionally times passes, frees everything, writes one JSON line and exits 0 only when all of that worked.
/// One probe runs at a time.
/// </summary>
public sealed class UpscaleProbe : IUpscaleProbe, IDisposable
{
    public const string Argument = "--upscale-probe";

    public const string Crashed = "crashed";
    public const string TimedOut = "timedOut";
    public const string WrongOutput = "wrongOutput";
    public const string Failed = "failed";

    /// <summary>OpenVINO listed a GPU that is not Intel's, or more than sysfs did.</summary>
    public const string UnexpectedDevice = "unexpectedDevice";

    /// <summary>The CPU engine may differ from ONNX Runtime by this many 8-bit levels on the same tiles.</summary>
    internal const int CpuLevels = 2;

    /// <summary>
    /// The GPU at f16 may differ by this many: the NAS measured 1 between the Arc and ONNX Runtime on the same grid, so
    /// this is loose for honest arithmetic and tight for corruption.
    /// </summary>
    internal const int GpuLevels = 4;

    internal const int ExitPassed = 0;
    internal const int ExitFailed = 1;
    internal const int ExitWrongOutput = 2;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly TimeSpan BaseTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GpuBaseTimeout = TimeSpan.FromSeconds(240);

    private readonly ILogger _logger;
    private readonly string? _executable;
    private readonly IReadOnlyList<string> _prefix;
    private readonly SemaphoreSlim _one = new(1);

    public UpscaleProbe(ILogger<UpscaleProbe> logger)
        : this(logger, executable: null, prefix: null)
    {
    }

    /// <param name="executable">The program to start; null for this process's own (with the entry assembly under <c>dotnet</c>).</param>
    /// <param name="prefix">Arguments before <see cref="Argument"/>, such as an assembly for <c>dotnet</c>.</param>
    internal UpscaleProbe(ILogger logger, string? executable, IReadOnlyList<string>? prefix)
    {
        _logger = logger;
        _executable = executable;
        _prefix = prefix ?? [];
    }

    /// <summary>Called with each child once it started. Tests only.</summary>
    internal Action<Process>? Started { get; set; }

    /// <summary>How long a child may take (<see cref="DefaultTimeout"/>). Tests replace it.</summary>
    internal Func<UpscaleProbeRequest, TimeSpan> TimeoutOf { get; set; } = DefaultTimeout;

    /// <summary>
    /// 60 s (240 s for a GPU, whose first compile of a large model can take minutes on top of a slow CPU's reference
    /// pass), plus the timed seconds, plus four passes at the parent's estimate: a reference pass, the engine's own, and
    /// the last timed pass running over.
    /// </summary>
    internal static TimeSpan DefaultTimeout(UpscaleProbeRequest request) =>
        (request.OnGpu ? GpuBaseTimeout : BaseTimeout)
        + TimeSpan.FromSeconds(Math.Max(0, request.Seconds) + 4 * Math.Max(0, request.ExpectedSeconds));

    public Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, CancellationToken ct) => RunAsync(request, null, ct);

    public async Task<UpscaleProbeResult> RunAsync(
        UpscaleProbeRequest request, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            return await RunOneAsync(request, environment, ct);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<UpscaleProbeResult> RunOneAsync(
        UpscaleProbeRequest request, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        var command = _executable is not null
            ? (_executable, _prefix)
            : DefaultCommand(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location);
        if (command is not { } found)
        {
            return UpscaleProbeResult.Fail(Failed, "the running executable is unknown");
        }

        var start = StartInfo(found.Executable, found.Prefix, request);
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[key] = value;
        }

        var clock = Stopwatch.StartNew();
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return UpscaleProbeResult.Fail(Failed, $"the child could not start: {ex.Message}");
        }

        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        PreferForOom(process);
        Started?.Invoke(process);
        using var timeout = new CancellationTokenSource(TimeoutOf(request));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            ct.ThrowIfCancellationRequested();
            _logger.LogDebug("An upscale probe ({Engine}, {Model}) was killed after {Seconds:F0} s", request.Engine, request.Model,
                clock.Elapsed.TotalSeconds);
            return UpscaleProbeResult.Fail(TimedOut, $"no answer in {clock.Elapsed.TotalSeconds:F0} s");
        }

        var output = await Read(stdout);
        var error = await Read(stderr);
        var code = process.ExitCode;
        _logger.LogDebug("An upscale probe ({Engine}, {Model}) exited with {Code} after {Seconds:F1} s: {Output} {Error}",
            request.Engine, request.Model, code, clock.Elapsed.TotalSeconds, LastLine(output), LastLine(error));
        return Interpret(code, output, error);
    }

    /// <summary>What a child that exited with <paramref name="code"/> and wrote <paramref name="output"/> means.</summary>
    internal static UpscaleProbeResult Interpret(int code, string output, string error)
    {
        var parsed = Parse(output);
        return code switch
        {
            ExitPassed when parsed is { Ok: true } => new UpscaleProbeResult(true, null, parsed, null),
            ExitWrongOutput when parsed is not null =>
                UpscaleProbeResult.Fail(WrongOutput, $"{parsed.MaxDifference} levels from ONNX Runtime", parsed),
            ExitFailed or ExitPassed when parsed is not null => UpscaleProbeResult.Fail(Failed, parsed.Error, parsed),
            ExitPassed or ExitFailed => UpscaleProbeResult.Fail(Failed, $"exit code {code}, no result: {LastLine(error)}"),
            _ => UpscaleProbeResult.Fail(Crashed, $"exit code {code}{(LastLine(error) is { } said ? $": {said}" : "")}", parsed),
        };
    }

    /// <summary>
    /// How to start this program again: its own executable (the apphost), or under <c>dotnet</c> the host with the entry
    /// assembly first. Null when either is unknown.
    /// </summary>
    internal static (string Executable, IReadOnlyList<string> Prefix)? DefaultCommand(string? processPath, string? entryAssembly)
    {
        if (string.IsNullOrEmpty(processPath))
        {
            return null;
        }

        if (!Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, []);
        }

        return string.IsNullOrEmpty(entryAssembly) ? null : (processPath, [entryAssembly]);
    }

    internal static ProcessStartInfo StartInfo(string executable, IReadOnlyList<string> prefix, UpscaleProbeRequest request)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in prefix)
        {
            start.ArgumentList.Add(argument);
        }

        start.ArgumentList.Add(Argument);
        start.ArgumentList.Add(JsonSerializer.Serialize(request, Json));
        return start;
    }

    /// <summary>
    /// Under a tight container memory limit the kernel should kill the child, not the server. Raising a process's own
    /// child's score needs no privilege; a child that already exited, or a kernel without the file, changes nothing.
    /// </summary>
    internal static void PreferForOom(Process process)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            File.WriteAllText($"/proc/{process.Id}/oom_score_adj", "1000");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static async Task<string> Read(Task<string> stream)
    {
        try
        {
            return await stream.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    /// <summary>The last line that is a JSON result, so anything a library prints after it changes nothing.</summary>
    internal static UpscaleProbeOutput? Parse(string stdout)
    {
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (!lines[i].StartsWith('{'))
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<UpscaleProbeOutput>(lines[i], Json) is { } output)
                {
                    return output;
                }
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }

    public void Dispose() => _one.Dispose();

    /// <summary>The child: runs <paramref name="requestJson"/>, writes one JSON line to standard output and returns the exit code.</summary>
    public static int RunChild(string requestJson) => RunChild(requestJson, Console.Out);

    internal static int RunChild(string requestJson, TextWriter output)
    {
        UpscaleProbeOutput result;
        int code;
        try
        {
            var request = JsonSerializer.Deserialize<UpscaleProbeRequest>(requestJson, Json)
                ?? throw new InvalidDataException("The probe request is empty.");
            result = request.Kind switch
            {
                UpscaleProbeRequest.RunKind => Run(request),
                UpscaleProbeRequest.DevicesKind => Devices(request),
                UpscaleProbeRequest.VerifyKind => Verify(request),
                _ => throw new InvalidDataException($"Unknown probe request '{request.Kind}'."),
            };
            code = result.Ok ? ExitPassed : result.Reason == WrongOutput ? ExitWrongOutput : ExitFailed;
        }
        catch (Exception ex)
        {
            result = new UpscaleProbeOutput(false, Failed, $"{ex.GetType().Name}: {ex.Message}");
            code = ExitFailed;
        }

        output.WriteLine(JsonSerializer.Serialize(result, Json));
        output.Flush();
        return code;
    }

    private static UpscaleProbeOutput Run(UpscaleProbeRequest request)
    {
        var info = new UpscaleModelCatalog().ResolveRuntimeKey(request.Model);
        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"The model file {request.Path} is not there.", request.Path);
        }

        var source = SamplePage(request.Half);
        var luma = source.Bands == 1 || UpscalePixels.IsExactGrey(source.Pixels);
        var openVino = string.Equals(request.Engine, UpscaleOptions.OpenVinoEngine, StringComparison.OrdinalIgnoreCase);
        var plan = OnnxPageUpscaler.TuneOnnxCpuChoice(
            EngineChoice.OnnxRuntime with { TileSize = request.TileSize, SquareContext = request.Square },
            info,
            request.Threads);
        if (request.SampleTiles > 0)
        {
            return Sample(info, request, source, luma, plan);
        }

        // Every inferred tile once on ONNX Runtime, as the server runs it: the reference, and for ONNX Runtime the warm-up.
        var reference = new Pass();
        OnnxPageUpscaler.StitchedPage expected;
        using (var ort = Upscaler(info, request.Path, plan, null, reference))
        {
            expected = reference.Run(ort, source, info, request.Threads, luma);
            if (!openVino)
            {
                return reference.Timed(ort, source, info, request.Threads, luma, request.Seconds);
            }
        }

        using var runtime = Runtime(request);
        var gpu = request.Device.StartsWith("GPU", StringComparison.Ordinal);
        var kind = gpu ? UpscaleEngineKind.OpenVinoGpu : UpscaleEngineKind.OpenVinoCpu;
        var choice = new EngineChoice(kind, request.Device, request.TileSize, request.Square, request.InFlight, request.Streams,
            request.Pinned, request.Device, InferenceThreads: request.InferenceThreads, CacheDir: request.CacheDir);
        var pass = new Pass();
        UpscaleProbeOutput result;
        using (var ov = Upscaler(info, request.Path, choice, runtime, pass))
        {
            var max = MaxDifference(expected.Pixels, pass.Run(ov, source, info, request.Threads, luma).Pixels);
            var effective = ((OpenVinoTileModel)ov.LoadedModelOf(info.RuntimeKey, kind)!).EffectiveProperties;
            var version = OpenVinoNative.Version();
            if (max > (gpu ? GpuLevels : CpuLevels))
            {
                return new UpscaleProbeOutput(false, WrongOutput, $"{max} levels from ONNX Runtime", max, pass.FirstPassSeconds,
                    OpenVino: version, Effective: effective);
            }

            // A pinned candidate is only worth its name when OpenVINO kept the pinning.
            if (request.Pinned && effective.GetValueOrDefault("ENABLE_CPU_PINNING") != "YES")
            {
                return new UpscaleProbeOutput(false, Failed, "OpenVINO did not keep CPU pinning", max, pass.FirstPassSeconds,
                    OpenVino: version, Effective: effective);
            }

            // On untimed CPU safety probes with persistent CACHE_DIR, drop working memory and re-import from disk
            // inside the isolated probe child so the cached-blob import path is validated before the server runs it.
            if (!gpu && request.Seconds <= 0 && !string.IsNullOrEmpty(request.CacheDir))
            {
                ov.ReleaseWorkingMemory();
                var reloaded = MaxDifference(expected.Pixels, pass.Run(ov, source, info, request.Threads, luma).Pixels);
                max = Math.Max(max, reloaded);
                if (max > CpuLevels)
                {
                    return new UpscaleProbeOutput(false, WrongOutput, $"{max} levels from ONNX Runtime after cache reload", max,
                        pass.FirstPassSeconds, OpenVino: version, Effective: effective);
                }
            }

            result = pass.Timed(ov, source, info, request.Threads, luma, request.Seconds) with
            {
                MaxDifference = max,
                OpenVino = version,
                Effective = effective,
            };
        }

        // Each page freed its requests; disposing the upscaler freed the compile and the parsed model. The core goes last.
        runtime.ReleaseCoreIfUnused();
        return runtime.HasCore ? result with { Ok = false, Reason = Failed, Error = "OpenVINO's core was still held" } : result;
    }

    private static OpenVinoRuntime Runtime(UpscaleProbeRequest request) =>
        new(NullLogger<OpenVinoRuntime>.Instance,
            request.OpenVinoFolder ?? System.IO.Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName));

    /// <summary>
    /// The Intel GPUs OpenVINO lists through the GPU plugin alone (never <c>ov_core_get_available_devices</c>, which
    /// loads every plugin), with their names and types. Anything not Intel's, or more than sysfs listed, fails.
    /// </summary>
    private static UpscaleProbeOutput Devices(UpscaleProbeRequest request)
    {
        using var runtime = Runtime(request);
        var core = runtime.AcquireCore();
        List<UpscaleGpuDevice> devices = [];
        string version;
        try
        {
            OpenVinoNative.Check(OpenVinoNative.ov_core_get_property(core, "GPU", "AVAILABLE_DEVICES", out var listed),
                "listing the GPUs");
            string ids;
            try
            {
                ids = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(listed) ?? "";
            }
            finally
            {
                OpenVinoNative.ov_free(listed);
            }

            foreach (var id in ids.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var device = $"GPU.{id}";
                var name = OpenVinoNative.CoreProperty(core, device, "FULL_DEVICE_NAME") ?? "";
                var type = OpenVinoNative.CoreProperty(core, device, "DEVICE_TYPE");
                devices.Add(new UpscaleGpuDevice(device, name.Trim(), DeviceType(type),
                    PciAddress(OpenVinoNative.CoreProperty(core, device, "DEVICE_PCI_INFO"))));
            }

            version = OpenVinoNative.Version();
        }
        finally
        {
            runtime.ReleaseCore();
            runtime.ReleaseCoreIfUnused();
        }

        var foreign = devices.FirstOrDefault(d => !d.Name.StartsWith("Intel", StringComparison.OrdinalIgnoreCase));
        if (foreign is not null)
        {
            return new UpscaleProbeOutput(false, UnexpectedDevice, $"OpenVINO lists {foreign.Name}", OpenVino: version, Devices: devices);
        }

        if (request.ExpectedGpus > 0 && devices.Count > request.ExpectedGpus)
        {
            return new UpscaleProbeOutput(false, UnexpectedDevice, $"OpenVINO lists {devices.Count} GPUs, the system {request.ExpectedGpus}",
                OpenVino: version, Devices: devices);
        }

        return new UpscaleProbeOutput(true, OpenVino: version, Devices: devices);
    }

    /// <summary>Only an explicit <c>discrete</c> is discrete; anything else, unknown included, counts as integrated, which Automatic never takes.</summary>
    internal static string DeviceType(string? reported) =>
        string.Equals(reported?.Trim(), UpscaleGpuDevice.Discrete, StringComparison.OrdinalIgnoreCase)
            ? UpscaleGpuDevice.Discrete
            : UpscaleGpuDevice.Integrated;

    /// <summary>
    /// The GPU plugin's <c>DEVICE_PCI_INFO</c> (<c>{domain: 0 bus: 3 device: 0x0 function: 0}</c> in 2026.4.1: decimal
    /// but for the device) as sysfs writes the address, such as <c>0000:03:00.0</c>; null when absent or unreadable.
    /// </summary>
    internal static string? PciAddress(string? info)
    {
        if (string.IsNullOrWhiteSpace(info))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(info,
            @"domain\W*(?<domain>0x[0-9a-f]+|\d+).*?bus\W*(?<bus>0x[0-9a-f]+|\d+).*?device\W*(?<device>0x[0-9a-f]+|\d+).*?function\W*(?<function>0x[0-9a-f]+|\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return null;
        }

        static uint? Number(string text) =>
            text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var hex) ? hex : null
                : uint.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var dec) ? dec : null;

        return (Number(match.Groups["domain"].Value), Number(match.Groups["bus"].Value), Number(match.Groups["device"].Value),
                Number(match.Groups["function"].Value)) is ({ } domain, { } bus, { } slot, { } function)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{domain:x4}:{bus:x2}:{slot:x2}.{function:x}")
            : null;
    }

    /// <summary>
    /// Compiles each GPU shape asked for (<see cref="UpscaleProbeRequest.Shapes"/>, or the one context shape) and compares
    /// four tiles with ONNX Runtime at it: the sample page, a dark ramp (levels 0 to 32), a black and white 2 px checker and
    /// seeded noise, at most <see cref="GpuLevels"/> apart. One process loads both engines once for every shape, which is
    /// what makes checking them all at once cheap. The ONNX Runtime tiles run on up to
    /// <see cref="UpscaleProbeRequest.Threads"/> workers, one tile each. Every shape is checked even after one fails.
    /// </summary>
    private static UpscaleProbeOutput Verify(UpscaleProbeRequest request)
    {
        var info = new UpscaleModelCatalog().ResolveRuntimeKey(request.Model);
        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"The model file {request.Path} is not there.", request.Path);
        }

        var shapes = request.Shapes is { Count: > 0 } asked
            ? asked.Select(s => s.Length == 2 ? (s[0], s[1]) : throw new InvalidDataException("A shape is two numbers.")).ToList()
            : [(request.ContextWidth, request.ContextHeight)];
        foreach (var (width, height) in shapes)
        {
            if (width is <= 0 or > GpuTileMap.MaxContext || height is <= 0 or > GpuTileMap.MaxContext)
            {
                throw new InvalidDataException($"{width}x{height} is not a GPU shape.");
            }
        }

        using var runtime = Runtime(request);
        var checks = new List<UpscaleShapeCheck>();
        string version;
        IReadOnlyDictionary<string, string> effective;
        var choice = EngineChoice.Gpu(request.Device, request.Device) with { InFlight = 1, Streams = 1 };
        using (var ort = OnnxTileModel.Load(request.Path, info.InputName, maxPad: info.ContextPad))
        using (var ov = OpenVinoTileModel.Load(runtime, request.Path, info, choice, NullLogger.Instance))
        {
            foreach (var (width, height) in shapes)
            {
                var inputs = VerifyInputs(width, height);
                var expected = RunTiles(ort, inputs, width, height, info.ModelScale, workers: request.Threads);
                var actual = RunTiles(ov, inputs, width, height, info.ModelScale);
                checks.Add(new UpscaleShapeCheck(width, height, expected.Zip(actual, MaxDifference).Max()));
            }

            effective = ov.EffectiveProperties;
            version = OpenVinoNative.Version();
        }

        runtime.ReleaseCoreIfUnused();
        var max = checks.Max(c => c.MaxDifference);
        var wrong = checks.Where(c => c.MaxDifference > GpuLevels).ToList();
        return wrong.Count > 0
            ? new UpscaleProbeOutput(false, WrongOutput,
                string.Join(", ", wrong.Select(c => $"{c.Width}x{c.Height} {c.MaxDifference} levels from ONNX Runtime")), max,
                Tiles: 4 * checks.Count, OpenVino: version, Effective: effective, ShapeChecks: checks)
            : new UpscaleProbeOutput(true, MaxDifference: max, Tiles: 4 * checks.Count, OpenVino: version, Effective: effective,
                ShapeChecks: checks);
    }

    /// <param name="workers">Tiles run at once, each on its own buffers and runner; one for a device with one request.</param>
    private static List<byte[]> RunTiles(TileModel model, IReadOnlyList<byte[]> inputs, int width, int height, int scale, int workers = 1)
    {
        workers = Math.Clamp(workers, 1, inputs.Count);
        using var page = model.Prepare(width, height, scale, workers);
        var outputs = new byte[inputs.Count][];
        var next = -1;

        void Work()
        {
            var buffers = new PinnedTileBuffers(model, width, height, scale, scale);
            using var runner = page.CreateRunner(buffers, CancellationToken.None);
            for (var i = Interlocked.Increment(ref next); i < inputs.Count; i = Interlocked.Increment(ref next))
            {
                buffers.FillInterleaved(inputs[i]);
                runner.Run(CancellationToken.None);
                outputs[i] = new byte[buffers.OutputLength];
                buffers.ReadInto(outputs[i]);
            }
        }

        var helpers = Enumerable.Range(1, workers - 1)
            .Select(_ => Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToList();
        Exception? failure = null;
        try
        {
            Work();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            Task.WaitAll([.. helpers]);
        }
        catch (AggregateException) when (failure is not null)
        {
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        return [.. outputs];
    }

    internal static IReadOnlyList<byte[]> VerifyInputs(int width, int height)
    {
        var length = width * height * 3;
        var page = SamplePage(false);
        var sample = new byte[length];
        var (left, top) = ((page.Width - width) / 2, (page.Height - height) / 2);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var p = Math.Clamp(top + y, 0, page.Height - 1) * page.Stride + Math.Clamp(left + x, 0, page.Width - 1) * page.Bands;
            for (var c = 0; c < 3; c++)
            {
                sample[(y * width + x) * 3 + c] = page.Pixels[p + (page.Bands == 1 ? 0 : c)];
            }
        }

        var ramp = new byte[length];
        var checker = new byte[length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var o = (y * width + x) * 3;
            var level = (byte)((x + y) * 32 / Math.Max(1, width + height - 2));
            var check = (byte)((x / 2 + y / 2) % 2 == 0 ? 0 : 255);
            for (var c = 0; c < 3; c++)
            {
                ramp[o + c] = level;
                checker[o + c] = check;
            }
        }

        var noise = new byte[length];
        new Random(1234).NextBytes(noise);
        return [sample, ramp, checker, noise];
    }

    /// <summary>
    /// The first <see cref="UpscaleProbeRequest.SampleTiles"/> inferred tiles on ONNX Runtime, timed from the first
    /// worker's start (the session load is left out), and the page's inferred tiles to scale them by.
    /// </summary>
    private static UpscaleProbeOutput Sample(UpscaleModelInfo info, UpscaleProbeRequest request, Raster source, bool luma, EngineChoice plan)
    {
        var pass = new Pass();
        using var ort = Upscaler(info, request.Path, plan, null, pass);
        var total = ort.InferredTiles(source, info, plan);
        var wanted = Math.Min(total, request.SampleTiles);
        if (wanted == 0)
        {
            return new UpscaleProbeOutput(true, PageTiles: 0);
        }

        using var enough = new CancellationTokenSource();
        var clock = new Stopwatch();
        var done = 0;
        var elapsed = 0d;
        ort.WorkerStarted = _ =>
        {
            if (!clock.IsRunning)
            {
                clock.Start();
            }
        };
        ort.TileSkipped = _ => pass.Skipped++;
        ort.TileCompleted = _ =>
        {
            pass.Completed++;
            if (pass.Completed - pass.Skipped == wanted)
            {
                done = wanted;
                elapsed = clock.Elapsed.TotalSeconds;
                enough.Cancel();
            }
        };
        try
        {
            ort.Run(source, info, request.Threads, luma, enough.Token);
        }
        catch (OperationCanceledException) when (enough.IsCancellationRequested)
        {
        }

        if (done == 0)
        {
            done = pass.Completed - pass.Skipped;
            elapsed = clock.Elapsed.TotalSeconds;
        }

        return new UpscaleProbeOutput(true, SecondsPerTile: Math.Round(elapsed / Math.Max(1, done), 6), Tiles: done, Passes: 1,
            PageTiles: total);
    }

    private static OnnxPageUpscaler Upscaler(
        UpscaleModelInfo info, string path, EngineChoice choice, OpenVinoRuntime? runtime, Pass pass)
    {
        // Run reads neither the store nor the settings: the model path and the engine come from the seams below.
        var upscaler = new OnnxPageUpscaler(new UpscaleModelCatalog(), null!, null!, NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => choice,
            ModelPathOf = _ => path,
            LoadEngine = runtime is null
                ? null
                : (model, c, file) => OpenVinoTileModel.Load(runtime, file, model, c, NullLogger.Instance, yieldToRequests: false),
        };
        upscaler.TileCompleted = _ => pass.Completed++;
        upscaler.TileSkipped = _ => pass.Skipped++;
        return upscaler;
    }

    /// <summary>The sample page as the server would decode it, or its top half.</summary>
    internal static Raster SamplePage(bool half)
    {
        var (page, skip) = ImageCodec.DecodeForUpscale(UpscaleSamplePage.Create(), preserveGrey: true);
        if (page is null)
        {
            throw new InvalidDataException($"The sample page did not decode: {skip}.");
        }

        if (!half)
        {
            return page;
        }

        var top = new Raster(page.Width, page.Height / 2, page.Bands);
        page.Pixels.AsSpan(0, top.Pixels.Length).CopyTo(top.Pixels);
        return top;
    }

    private static int MaxDifference(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
        {
            return 255;
        }

        var max = 0;
        for (var i = 0; i < a.Length; i++)
        {
            max = Math.Max(max, Math.Abs(a[i] - b[i]));
        }

        return max;
    }

    /// <summary>Counts one engine's tiles (the hooks fire under the upscaler's lock) and times its passes.</summary>
    private sealed class Pass
    {
        public int Completed;
        public int Skipped;
        public double FirstPassSeconds;

        public OnnxPageUpscaler.StitchedPage Run(OnnxPageUpscaler upscaler, Raster source, UpscaleModelInfo info, int threads, bool luma)
        {
            var clock = Stopwatch.StartNew();
            var page = upscaler.Run(source, info, threads, luma, CancellationToken.None);
            FirstPassSeconds = clock.Elapsed.TotalSeconds;
            return page;
        }

        public UpscaleProbeOutput Timed(
            OnnxPageUpscaler upscaler, Raster source, UpscaleModelInfo info, int threads, bool luma, double seconds)
        {
            if (seconds <= 0)
            {
                return new UpscaleProbeOutput(true, FirstPassSeconds: FirstPassSeconds, Tiles: Completed - Skipped, Passes: 1);
            }

            Completed = Skipped = 0;
            var passes = 0;
            var clock = Stopwatch.StartNew();
            while (passes == 0 || clock.Elapsed.TotalSeconds < seconds)
            {
                upscaler.Run(source, info, threads, luma, CancellationToken.None);
                passes++;
            }

            var elapsed = clock.Elapsed.TotalSeconds;
            var tiles = Completed - Skipped;
            return new UpscaleProbeOutput(true, FirstPassSeconds: FirstPassSeconds, TilesPerSecond: Math.Round(tiles / elapsed, 2),
                Tiles: tiles / passes, Passes: passes);
        }
    }
}
