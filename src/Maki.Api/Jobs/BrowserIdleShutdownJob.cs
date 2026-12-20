namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class BrowserIdleShutdownJob(IEnumerable<IIdleBrowser> browsers, ILogger<BrowserIdleShutdownJob> logger) : IJob {
    public static readonly JobKey Key = new("browser-idle-shutdown");
    public const string IdleMinutesVariable = "MAKI_BROWSER_IDLE_MINUTES";
    private const int DefaultIdleMinutes = 1;
    public async Task Execute(IJobExecutionContext context) {
        var minutes = Resolve(Environment.GetEnvironmentVariable(IdleMinutesVariable));
        if (minutes <= 0) return;
        var idleFor = TimeSpan.FromMinutes(minutes);
        var closed = false;
        foreach (var browser in browsers)
            try { closed |= await browser.ReleaseIfEvictedAsync() | await browser.ReleaseIfIdleAsync(idleFor); } catch (Exception ex) {
                // A browser that will not close is a reason to leave it alone, not to skip the
                // others. It stays resident until the next pass or a restart.
                logger.LogWarning(ex, "Could not close the idle {Browser} browser", browser.BrowserName);
            }
        if (closed) NativeHeap.Trim();
    }

    internal static int Resolve(string? value) => IdleWindow.Resolve(value, DefaultIdleMinutes);
}
