using System.Diagnostics;
using System.Text.Json;
using Maki.Api.Configuration;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// <c>Maki.Api --upscale-check runtime [--config-dir &lt;path&gt;]</c>: installs Intel's GPU runtime into that config
/// dir (skipping the back-off), then prints how the install went, the snapshot and the resolved runtime as one JSON
/// object. It only downloads and unpacks files; nothing loads the libraries, opens a render node or touches a GPU.
/// <see cref="GpuRuntime.GpuVariable"/> set to <c>0</c> refuses, and a set <see cref="GpuRuntime.RuntimeDirVariable"/>
/// is reported without installing anything. It refuses while another process owns the config dir's runtime store.
/// Exit codes: 0 when the install worked (or the runtime was already the latest) and a runtime resolves, 1 otherwise,
/// 2 for wrong arguments. Dispatched in <c>Program.cs</c> before logging and config, like <see cref="UpscaleProbe.Argument"/>.
/// </summary>
public static class UpscaleCheck
{
    public const string Argument = "--upscale-check";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter output) => Run(args, output, Environment.GetEnvironmentVariable, null);

    /// <param name="environment">Reads an environment variable; a test seam.</param>
    /// <param name="http">The HTTP clients; null makes the command's own.</param>
    internal static int Run(string[] args, TextWriter output, Func<string, string?> environment, IHttpClientFactory? http)
    {
        string? dir;
        switch (args)
        {
            case ["runtime"]:
                dir = null;
                break;
            case ["runtime", "--config-dir", var given] when !string.IsNullOrWhiteSpace(given):
                dir = given;
                break;
            default:
                output.WriteLine($"Usage: {Argument} runtime [--config-dir <path>]");
                return 2;
        }

        if (environment(GpuRuntime.GpuVariable)?.Trim() == "0")
        {
            output.WriteLine($"{GpuRuntime.GpuVariable} is 0, which turns the GPU path off, so nothing was installed.");
            return 1;
        }

        var configDir = dir is not null ? Path.GetFullPath(dir) : AppPaths.ResolveConfigDir();
        var root = Path.Combine(configDir, GpuRuntime.FolderName);
        using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff "));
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
        using var owner = runtime.TryTakeOwnership();
        if (owner is null)
        {
            output.WriteLine($"Another Maki process is using {root}. Stop it, or wait until it is done with Intel's GPU runtime, then run this again.");
            return 1;
        }

        runtime.InstallAsync(force: true).GetAwaiter().GetResult();
        var resolved = runtime.Resolve();
        var failure = runtime.LastFailure;
        using var self = Process.GetCurrentProcess();
        Print(output, new
        {
            configDir,
            install = new
            {
                outcome = runtime.LastOutcome,
                problem = failure?.Reason,
                detail = failure?.Detail,
                report = runtime.LastReport,
            },
            snapshot = runtime.Snapshot(),
            resolved,
            environment = resolved is null ? null : GpuRuntime.Environment(resolved, null),
            seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
            peakMemoryMb = self.PeakWorkingSet64 / 1048576,
        });
        return runtime.LastOutcome is GpuRuntime.OutcomeFailed or null || resolved is null ? 1 : 0;
    }

    private static void Print(TextWriter output, object value) => output.WriteLine(JsonSerializer.Serialize(value, Json));

    private sealed class CheckHttpClients : IHttpClientFactory, IDisposable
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
}
