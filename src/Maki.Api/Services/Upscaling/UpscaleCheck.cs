using System.Diagnostics;
using System.Text.Json;
using Maki.Api.Configuration;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// <c>Maki.Api --upscale-check runtime [--config-dir &lt;path&gt;]</c>: installs Intel's GPU runtime into that config
/// dir (skipping the back-off), then prints the snapshot, the release and the resolved runtime as one JSON object. It
/// only downloads and unpacks files; nothing loads the libraries or touches a GPU. Dispatched in <c>Program.cs</c>
/// before logging and config, like <see cref="UpscaleProbe.Argument"/>.
/// </summary>
public static class UpscaleCheck
{
    public const string Argument = "--upscale-check";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter output)
    {
        if (args is not ["runtime", .. var rest])
        {
            output.WriteLine($"Usage: {Argument} runtime [--config-dir <path>]");
            return 2;
        }

        var configDir = rest is ["--config-dir", var dir] ? Path.GetFullPath(dir) : AppPaths.ResolveConfigDir();
        using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff "));
        using var http = new CheckHttpClients();
        using var runtime = new GpuRuntime(Path.Combine(configDir, GpuRuntime.FolderName), http, loggers.CreateLogger<GpuRuntime>(),
            Environment.GetEnvironmentVariable(GpuRuntime.RuntimeDirVariable));

        var clock = Stopwatch.StartNew();
        runtime.InstallAsync(force: true).GetAwaiter().GetResult();
        var resolved = runtime.Resolve();
        using var self = Process.GetCurrentProcess();
        output.WriteLine(JsonSerializer.Serialize(new
        {
            configDir,
            gpus = IntelGpuDevices.Find(),
            snapshot = runtime.Snapshot(),
            install = runtime.LastReport,
            resolved,
            environment = resolved is null ? null : GpuRuntime.Environment(resolved, null),
            seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
            peakMemoryMb = self.PeakWorkingSet64 / 1048576,
        }, Json));
        return resolved is null ? 1 : 0;
    }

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
