using System.Text.Json.Nodes;
using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public sealed class UpscaleCheckTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("maki-upscale-check-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private (int Code, string Output) Run(string[] args, Dictionary<string, string>? environment = null)
    {
        var output = new StringWriter();
        var code = UpscaleCheck.Run(args, output, name => environment?.GetValueOrDefault(name), new NoHttp());
        return (code, output.ToString());
    }

    [Theory]
    [InlineData]
    [InlineData("devices")]
    [InlineData("runtime", "--config-dir")]
    [InlineData("runtime", "--config-dir", "a", "b")]
    [InlineData("runtime", "--other", "a")]
    [InlineData("runtime", "extra")]
    public void Anything_else_prints_the_usage(params string[] args)
    {
        var (code, output) = Run(args);
        Assert.Equal(2, code);
        Assert.StartsWith("Usage: --upscale-check runtime", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Gpu_off_refuses()
    {
        var (code, output) = Run(["runtime", "--config-dir", _temp], new() { [GpuRuntime.GpuVariable] = "0" });
        Assert.Equal(1, code);
        Assert.Contains(GpuRuntime.GpuVariable, output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_temp));
    }

    [Fact]
    public void A_runtime_folder_is_reported_and_nothing_is_installed()
    {
        var folder = Path.Combine(_temp, "baked");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "lib", GpuRuntime.DriverName), "driver");
        var config = Path.Combine(_temp, "config");

        var (code, output) = Run(["runtime", "--config-dir", config], new() { [GpuRuntime.RuntimeDirVariable] = folder });
        Assert.Equal(0, code);
        var json = JsonNode.Parse(output)!;
        Assert.Equal("skipped", json["install"]!["outcome"]!.GetValue<string>());
        Assert.Equal(GpuRuntime.SourceFolder, json["resolved"]!["source"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(config, GpuRuntime.FolderName, "intel")));

        var (missing, _) = Run(["runtime", "--config-dir", config], new() { [GpuRuntime.RuntimeDirVariable] = Path.Combine(_temp, "none") });
        Assert.Equal(1, missing);
    }

    [Fact]
    public void Another_owner_refuses()
    {
        var root = Path.Combine(_temp, GpuRuntime.FolderName);
        using var server = new GpuRuntime(root, null, new OpenVinoTests.ListLogger<GpuRuntime>(), null);
        using var hold = server.TryTakeOwnership();
        Assert.NotNull(hold);

        var (code, output) = Run(["runtime", "--config-dir", _temp]);
        Assert.Equal(1, code);
        Assert.Contains("Another Maki process", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(root, "intel")));
    }

    [Fact]
    public void A_failed_install_exits_non_zero()
    {
        var (code, output) = Run(["runtime", "--config-dir", _temp]);
        Assert.Equal(1, code);
        var json = JsonNode.Parse(output[output.IndexOf('{', StringComparison.Ordinal)..])!;
        Assert.Equal(GpuRuntime.OutcomeFailed, json["install"]!["outcome"]!.GetValue<string>());
        Assert.Equal(GpuRuntime.ReleaseUnavailable, json["install"]!["problem"]!.GetValue<string>());
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Refuse());

        private sealed class Refuse : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }
}
