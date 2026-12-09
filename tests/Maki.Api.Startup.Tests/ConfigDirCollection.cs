using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Maki.Api.Startup.Tests;

/// <summary>
/// Serializes isolated-host tests that each configure process-wide <c>MAKI_CONFIG_DIR</c> or
/// environment overrides with their own <see cref="WebApplicationFactory{TEntryPoint}"/>. Lives in
/// its own assembly so these isolated boots run in parallel with <c>Maki.Api.Host.Tests</c>.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfigDirCollection
{
    public const string Name = "config-dir";

    public static WebApplicationFactory<Program> CreateQuietFactory(Action<IServiceCollection>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IHostedService>();
            configure?.Invoke(s);
        }));
}
