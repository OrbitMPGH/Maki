namespace Maki.Api.Startup.Tests;
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfigDirCollection {
    public const string Name = "config-dir";
    public static WebApplicationFactory<Program> CreateQuietFactory(Action<IServiceCollection>? configure = null) => new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s => { s.RemoveAll<IHostedService>(); configure?.Invoke(s); }));
}
