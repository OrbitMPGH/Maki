namespace Maki.Api.Services;

public sealed class DesktopParentWatcher(IHostApplicationLifetime lifetime, ILogger<DesktopParentWatcher> logger)
    : BackgroundService {
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(async () => {
        using var input = Console.OpenStandardInput();
        var buffer = new byte[64];
        try { while (await input.ReadAsync(buffer, stoppingToken) > 0) { } } catch (OperationCanceledException) { return; } catch (IOException) { }
        if (!stoppingToken.IsCancellationRequested) {
            logger.LogInformation("The desktop app closed, stopping Maki");
            lifetime.StopApplication();
        }
    }, stoppingToken);
    public static bool Applies => HostRuntime.Kind == HostRuntimeKind.Desktop
        && Environment.GetEnvironmentVariable("MAKI_DESKTOP_PARENT") == "1";
}
