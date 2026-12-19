using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Maki.Api.Services.Upscaling;

// CLI entry for `Maki.Api --upscale-check <mode> [options]`. Exit codes: 0 passed/skipped, 1 failed, 2 bad args.
public static partial class UpscaleCheck
{
    public const string Argument = "--upscale-check";
    internal const string Runtime = "runtime";
    internal const string RuntimeOffline = "runtime-offline";
    internal const string RuntimeUpdate = "runtime-update";
    internal const string RuntimeLibraries = "runtime-libraries";
    internal const string Devices = "devices";
    internal const string Compare = "compare";
    internal const string Bench = "bench";
    internal const string Lifecycle = "lifecycle";
    internal const string Mixed = "mixed";
    internal const string Calibrate = "calibrate";
    internal const string MarkerFile = ".maki-upscale-check";

    internal static readonly string[] Modes = [Runtime, RuntimeOffline, RuntimeUpdate, Devices, Compare, Bench, Lifecycle, Mixed, Calibrate];
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromMinutes(60);
    internal static readonly JsonSerializerOptions Line = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private const string MarkerContent = "Made by Maki.Api --upscale-check. Safe to delete.\n";
    private const string Usage =
        "Usage: --upscale-check runtime|runtime-offline|runtime-update|devices|compare|bench|lifecycle|mixed|calibrate " +
        "[--config-dir <path>] [--pages <folder, image or .cbz>] [--models <id,id>] [--threads <n>] [--max-pages <n>] " +
        "[--rounds <n>] [--count <n>] [--engine <ort|ovcpu|ovcpu-pin|gpu>] [--deadline <unix seconds>] [--prepare]";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter output) => Run(args, output, Environment.GetEnvironmentVariable, null);

    internal static int Run(string[] args, TextWriter output, Func<string, string?> environment, IHttpClientFactory? http,
        CheckHooks? hooks = null)
    {
        if (CheckArgs.Parse(args) is not { } parsed)
        {
            output.WriteLine(Usage);
            return 2;
        }

        if (parsed.Mode == RuntimeLibraries) return OpenLibraries(parsed.ConfigDir!, output);
        if (parsed.Mode == Runtime) return RunRuntime(parsed.ConfigDir, output, environment, http);

        if (environment(GpuRuntime.GpuVariable)?.Trim() == "0" && parsed.Mode is RuntimeOffline or RuntimeUpdate or Devices or Compare or Mixed)
        {
            Emit(output, new { mode = parsed.Mode, step = "refused", detail = $"{GpuRuntime.GpuVariable} is 0, which turns the GPU path off." });
            return 1;
        }

        using var stop = new CancellationTokenSource(Budget(parsed.Deadline));
        var temporary = parsed.ConfigDir is null;
        if (!temporary && ClaimConfigDir(parsed.ConfigDir!) is { } refused)
        {
            Emit(output, new { mode = parsed.Mode, step = "refused", detail = refused });
            return 2;
        }

        var configDir = temporary ? TemporaryConfigDir() : Path.GetFullPath(parsed.ConfigDir!);
        try
        {
            using var check = new UpscaleCheckEngines(parsed with { ConfigDir = configDir }, output, environment, http, hooks, stop.Token);
            var task = parsed.Mode switch
            {
                RuntimeOffline => check.RuntimeOfflineAsync(),
                RuntimeUpdate => check.RuntimeUpdateAsync(),
                Devices => check.DevicesAsync(),
                Compare => check.CompareAsync(),
                Bench => check.BenchAsync(),
                Lifecycle => check.LifecycleAsync(),
                Mixed => check.MixedAsync(),
                Calibrate => check.CalibrateAsync(),
                _ => null,
            };
            return task is null ? 2 : task.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Emit(output, new { mode = parsed.Mode, step = "error", error = ex.GetType().Name, detail = ex.Message });
            return 1;
        }
        finally
        {
            if (temporary) DeleteTemporary(configDir);
        }
    }

    internal static TimeSpan Budget(long? deadline) =>
        deadline is not { } at ? DefaultBudget
        : DateTimeOffset.FromUnixTimeSeconds(at) - DateTimeOffset.UtcNow is var left && left > TimeSpan.Zero ? left
        : TimeSpan.Zero;

    internal static string? ClaimConfigDir(string path)
    {
        var full = Path.GetFullPath(path);
        var marker = Path.Combine(full, MarkerFile);
        if (File.Exists(marker)) return null;

        if (File.Exists(full) || Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any())
            return $"{full} is not empty and was not made by {Argument} (it has no {MarkerFile}). Give a new or empty folder: a check never works in a Maki config dir.";

        Directory.CreateDirectory(full);
        File.WriteAllText(marker, MarkerContent);
        return null;
    }

    private static string TemporaryConfigDir()
    {
        var dir = Directory.CreateTempSubdirectory("maki-upscale-check-").FullName;
        File.WriteAllText(Path.Combine(dir, MarkerFile), MarkerContent);
        return dir;
    }

    private static void DeleteTemporary(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void Emit(TextWriter output, object value)
    {
        lock (output)
        {
            output.WriteLine(JsonSerializer.Serialize(value, Line));
            output.Flush();
        }
    }

    private static int RunRuntime(string? dir, TextWriter output, Func<string, string?> environment, IHttpClientFactory? http)
    {
        if (environment(GpuRuntime.GpuVariable)?.Trim() == "0")
        {
            output.WriteLine($"{GpuRuntime.GpuVariable} is 0, which turns the GPU path off, so nothing was installed.");
            return 1;
        }

        if (dir is not null && ClaimConfigDir(dir) is { } refused)
        {
            output.WriteLine(refused);
            return 2;
        }

        var configDir = dir is not null ? Path.GetFullPath(dir) : TemporaryConfigDir();
        try { return RunRuntimeIn(configDir, output, environment, http); }
        finally { if (dir is null) DeleteTemporary(configDir); }
    }

    private static int RunRuntimeIn(string configDir, TextWriter output, Func<string, string?> environment, IHttpClientFactory? http)
    {
        var root = Path.Combine(configDir, GpuRuntime.FolderName);
        using var loggers = Loggers();
        var logger = loggers.CreateLogger<GpuRuntime>();
        var clock = Stopwatch.StartNew();

        if (environment(GpuRuntime.RuntimeDirVariable) is { } folder && !string.IsNullOrWhiteSpace(folder))
        {
            using var given = new GpuRuntime(root, null, logger, folder);
            var found = given.Resolve();
            Print(output, new
            {
                configDir,
                runtimeDir = folder,
                install = new { outcome = "skipped", detail = $"{GpuRuntime.RuntimeDirVariable} is set, so nothing is installed." },
                resolved = found,
                environment = found is null ? null : GpuRuntime.Environment(found, null),
            });
            return found is null ? 1 : 0;
        }

        using var clients = http is null ? new CheckHttpClients() : null;
        using var runtime = new GpuRuntime(root, http ?? clients, logger, null);
        int code;
        GpuRuntimeResolved? resolved;
        using (var owner = runtime.TryTakeOwnership())
        {
            if (owner is null)
            {
                output.WriteLine($"Another Maki process is using {root}. Stop it, or wait until it is done with Intel's GPU runtime, then run this again.");
                return 1;
            }

            runtime.InstallAsync(force: true).GetAwaiter().GetResult();
            resolved = runtime.Resolve();
            var failure = runtime.LastFailure;
            using var self = Process.GetCurrentProcess();
            Print(output, new
            {
                configDir,
                install = new { outcome = runtime.LastOutcome, problem = failure?.Reason, detail = failure?.Detail, report = runtime.LastReport },
                snapshot = runtime.Snapshot(),
                resolved,
                environment = resolved is null ? null : GpuRuntime.Environment(resolved, null),
                seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
                peakMemoryMb = self.PeakWorkingSet64 / 1048576,
            });
            code = runtime.LastOutcome is GpuRuntime.OutcomeFailed or null || resolved is null ? 1 : 0;
        }

        if (code == 0 && resolved?.LibraryFolder is { } libraries && IntelGpuDevices.Find().Count > 0)
            code = RunLibrariesChild(resolved, libraries, output) ? 0 : 1;

        return code;
    }

    private static bool RunLibrariesChild(GpuRuntimeResolved runtime, string libraries, TextWriter output)
    {
        if (UpscaleProbe.DefaultCommand(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location) is not { } command)
        {
            Emit(output, new { mode = Runtime, step = "libraries", ok = false, detail = "This process cannot start a child." });
            return false;
        }

        var start = new ProcessStartInfo(command.Executable) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in command.Prefix.Concat([Argument, RuntimeLibraries, "--config-dir", libraries]))
            start.ArgumentList.Add(arg);
        foreach (var (name, value) in GpuRuntime.Environment(runtime, Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")))
            start.Environment[name] = value;

        using var child = Process.Start(start)!;
        var text = child.StandardOutput.ReadToEndAsync();
        if (!child.WaitForExit(60_000))
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
        }

        output.Write(text.GetAwaiter().GetResult());
        output.Flush();
        return child.ExitCode == 0;
    }

    private static int OpenLibraries(string folder, TextWriter output)
    {
        var results = new List<object>();
        var failed = 0;
        foreach (var path in Directory.GetFiles(folder).Order(StringComparer.Ordinal))
        {
            if (NativeLibrary.TryLoad(path, out _))
            {
                results.Add(new { library = Path.GetFileName(path), ok = true });
                continue;
            }

            failed++;
            string? error = null;
            try { NativeLibrary.Load(path); }
            catch (Exception ex) { error = ex.Message; }
            results.Add(new { library = Path.GetFileName(path), ok = false, error });
        }

        Emit(output, new { mode = Runtime, step = "libraries", ok = failed == 0, folder, libraries = results });
        return failed == 0 ? 0 : 1;
    }

    private static void Print(TextWriter output, object value) => output.WriteLine(JsonSerializer.Serialize(value, Json));

    // Logs go to stderr so stdout contains only JSON.
    internal static ILoggerFactory Loggers() => LoggerFactory.Create(b => b
        .SetMinimumLevel(LogLevel.Information)
        .AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff ")
        .AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace));

    internal sealed class CheckHttpClients : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client = Create();

        private static HttpClient Create()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
            return client;
        }

        public HttpClient CreateClient(string name) => _client;
        public void Dispose() => _client.Dispose();
    }

    internal sealed class CheckSettings : IAppSettings
    {
        private readonly Dictionary<string, string?> _values = [];
        private readonly Lock _gate = new();

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            lock (_gate) return Task.FromResult(_values.GetValueOrDefault(key));
        }

        public Task SetAsync(string key, string? value, CancellationToken ct = default)
        {
            lock (_gate) _values[key] = value;
            return Task.CompletedTask;
        }

        public CheckSettings Set(string key, string? value)
        {
            SetAsync(key, value);
            return this;
        }
    }

    internal static async Task<IReadOnlyList<object>> DownloadPackagesAsync(
        GpuRuntimeRelease release, HttpClient client, string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var sums = new StringBuilder();
        var written = new List<object>();
        var buffer = new byte[81920];
        foreach (var package in release.Packages)
        {
            var allowed = package.Kind is GpuRuntimePackageKind.IgcCore or GpuRuntimePackageKind.IgcOpenCl
                ? GpuRuntimeReleases.CompilerDownloads
                : GpuRuntimeReleases.ComputeRuntimeDownloads;
            if (!GpuRuntimeReleases.IsDownloadUrl(package.Url, allowed))
                throw new GpuRuntimeException(GpuRuntime.DownloadFailed, $"{package.Name} is listed at an unexpected address.");

            var path = Path.Combine(folder, package.Name);
            using (var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(path);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) > 0)
                {
                    if ((total += read) > package.Size)
                        throw new GpuRuntimeException(GpuRuntime.Checksum, $"{package.Name} is larger than Intel lists.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(sha, package.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new GpuRuntimeException(GpuRuntime.Checksum, $"{package.Name} has SHA-256 {sha}, Intel lists {package.Sha256}.");
            }

            sums.Append(package.Sha256.ToLowerInvariant()).Append("  ").Append(package.Name).Append('\n');
            written.Add(new { package = package.Name, bytes = package.Size, sha256 = package.Sha256 });
        }

        await File.WriteAllTextAsync(Path.Combine(folder, GpuRuntime.SumsFileName), sums.ToString(), ct);
        return written;
    }

    internal static string OlderVersion(string version)
    {
        var dot = version.IndexOf('.', StringComparison.Ordinal);
        var first = int.Parse(version[..dot], CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, first - 1)}{version[dot..]}");
    }
}

internal sealed record CheckArgs(
    string Mode,
    string? ConfigDir = null,
    string? Pages = null,
    IReadOnlyList<UpscaleModelId>? Models = null,
    int? Threads = null,
    int MaxPages = 6,
    int Rounds = 1,
    int Count = 0,
    string? Engine = null,
    bool Prepare = false,
    long? Deadline = null)
{
    public static CheckArgs? Parse(string[] args)
    {
        if (args.Length == 0 || !(UpscaleCheck.Modes.Contains(args[0]) || args[0] == UpscaleCheck.RuntimeLibraries))
            return null;

        var parsed = new CheckArgs(args[0]);
        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--prepare" && parsed.Mode == UpscaleCheck.RuntimeOffline)
            {
                parsed = parsed with { Prepare = true };
                continue;
            }

            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                return null;

            var value = args[++i];
            if (name == "--config-dir") { parsed = parsed with { ConfigDir = value }; continue; }
            if (name == "--deadline" && parsed.Mode != UpscaleCheck.RuntimeLibraries)
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var deadline) || deadline < 1 || deadline > 99_999_999_999)
                    return null;
                parsed = parsed with { Deadline = deadline };
                continue;
            }

            if (parsed.Mode is UpscaleCheck.Runtime or UpscaleCheck.RuntimeLibraries)
                return null;

            switch (name)
            {
                case "--pages": parsed = parsed with { Pages = value }; break;
                case "--models":
                    var models = new List<UpscaleModelId>();
                    foreach (var id in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!UpscaleModelId.TryParse(id, out var model)) return null;
                        models.Add(model);
                    }
                    parsed = parsed with { Models = models };
                    break;
                case "--threads" when Number(value, 1, 256) is { } threads: parsed = parsed with { Threads = threads }; break;
                case "--max-pages" when Number(value, 1, 1000) is { } pages: parsed = parsed with { MaxPages = pages }; break;
                case "--rounds" when Number(value, 1, 20) is { } rounds: parsed = parsed with { Rounds = rounds }; break;
                case "--count" when Number(value, 1, 1000) is { } count: parsed = parsed with { Count = count }; break;
                case "--engine" when UpscaleCheckEngines.EngineNames.Contains(value): parsed = parsed with { Engine = value }; break;
                default: return null;
            }
        }

        return parsed.Mode == UpscaleCheck.RuntimeLibraries && parsed.ConfigDir is null ? null : parsed;
    }

    private static int? Number(string value, int min, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : null;
}

internal sealed record CheckHooks(
    UpscaleGpuDevice? GpuDevice = null,
    GpuWorkerLaunch? GpuLaunch = null,
    (string Executable, IReadOnlyList<string> Prefix)? ChildCommand = null,
    IReadOnlyList<(string Name, Maki.Core.Images.Raster Source)>? SyntheticPages = null,
    IReadOnlyList<(int Width, int Height)>? MixedSizes = null);
