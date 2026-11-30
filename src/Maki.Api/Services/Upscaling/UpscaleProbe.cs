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
    string? OpenVinoFolder = null)
{
    public const string RunKind = "run";
}

/// <summary>The one JSON line a probe child writes.</summary>
/// <param name="MaxDifference">The largest difference in 8-bit levels from ONNX Runtime on the same tiles; OpenVINO only.</param>
/// <param name="FirstPassSeconds">The first whole pass, which warms the engine up and is not timed.</param>
/// <param name="TilesPerSecond">Inferred tiles a second over the passes after the first, when timing was asked for.</param>
/// <param name="Effective">OpenVINO's properties read back after the compile.</param>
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
    IReadOnlyDictionary<string, string>? Effective = null);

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

    /// <summary>The CPU engine may differ from ONNX Runtime by this many 8-bit levels on the same tiles.</summary>
    internal const int CpuLevels = 2;

    internal const int ExitPassed = 0;
    internal const int ExitFailed = 1;
    internal const int ExitWrongOutput = 2;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly TimeSpan BaseTimeout = TimeSpan.FromSeconds(60);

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

    /// <summary>How long a child may take: 60 s plus the request's timed seconds. Tests replace it.</summary>
    internal Func<UpscaleProbeRequest, TimeSpan> TimeoutOf { get; set; } =
        static request => BaseTimeout + TimeSpan.FromSeconds(Math.Max(0, request.Seconds));

    public async Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            return await RunOneAsync(request, ct);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<UpscaleProbeResult> RunOneAsync(UpscaleProbeRequest request, CancellationToken ct)
    {
        var start = StartInfo();
        if (start is null)
        {
            return UpscaleProbeResult.Fail(Failed, "the running executable is unknown");
        }

        start.ArgumentList.Add(Argument);
        start.ArgumentList.Add(JsonSerializer.Serialize(request, Json));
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
        var parsed = Parse(output);
        var code = process.ExitCode;
        _logger.LogDebug("An upscale probe ({Engine}, {Model}) exited with {Code} after {Seconds:F1} s: {Output} {Error}",
            request.Engine, request.Model, code, clock.Elapsed.TotalSeconds, LastLine(output), LastLine(error));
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

    private ProcessStartInfo? StartInfo()
    {
        var executable = _executable ?? Environment.ProcessPath;
        if (executable is null)
        {
            return null;
        }

        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in _prefix)
        {
            start.ArgumentList.Add(argument);
        }

        if (_executable is null && Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (Assembly.GetEntryAssembly()?.Location is not { Length: > 0 } entry)
            {
                return null;
            }

            start.ArgumentList.Add(entry);
        }

        return start;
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

    internal static UpscaleProbeOutput? Parse(string stdout)
    {
        if (LastLine(stdout) is not { } line)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UpscaleProbeOutput>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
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
            if (request.Kind != UpscaleProbeRequest.RunKind)
            {
                throw new InvalidDataException($"Unknown probe request '{request.Kind}'.");
            }

            result = Run(request);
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
        var info = new UpscaleModelCatalog().Get(UpscaleModelId.Parse(request.Model));
        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"The model file {request.Path} is not there.", request.Path);
        }

        var source = SamplePage(request.Half);
        var luma = source.Bands == 1 || UpscalePixels.IsExactGrey(source.Pixels);
        var openVino = string.Equals(request.Engine, UpscaleOptions.OpenVinoEngine, StringComparison.OrdinalIgnoreCase);
        var plan = EngineChoice.OnnxRuntime with { TileSize = request.TileSize, SquareContext = request.Square };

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

        using var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance,
            request.OpenVinoFolder ?? System.IO.Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName));
        var choice = new EngineChoice(UpscaleEngineKind.OpenVinoCpu, request.Device, request.TileSize, request.Square,
            request.InFlight, request.Streams, request.Pinned);
        var pass = new Pass();
        UpscaleProbeOutput result;
        using (var ov = Upscaler(info, request.Path, choice, runtime, pass))
        {
            var max = MaxDifference(expected.Pixels, pass.Run(ov, source, info, request.Threads, luma).Pixels);
            var effective = ((OpenVinoTileModel)ov.LoadedModelOf(info.Id, UpscaleEngineKind.OpenVinoCpu)!).EffectiveProperties;
            var version = OpenVinoNative.Version();
            if (max > CpuLevels)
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
                : (model, c, file) => OpenVinoTileModel.Load(runtime, file, model, c, NullLogger.Instance),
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
