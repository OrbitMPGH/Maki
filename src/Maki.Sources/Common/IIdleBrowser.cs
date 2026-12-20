namespace Maki.Sources.Common;

public interface IIdleBrowser {
    string BrowserName { get; }
    bool IsRunning { get; }
    Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor);
    Task<bool> ReleaseIfEvictedAsync() => Task.FromResult(false);
}
