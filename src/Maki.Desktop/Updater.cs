using Velopack;
using Velopack.Sources;

namespace Maki.Desktop;

internal sealed class Updater
{
    private const string Repository = "https://github.com/OrbitMPGH/Maki";
    private readonly UpdateManager? _manager;

    public Updater()
    {
        try
        {
            var manager = new UpdateManager(Source());
            _manager = manager.IsInstalled ? manager : null;
        }
        catch (Exception) { _manager = null; }
    }

    public bool Enabled => _manager is not null;
    public string? ReadyVersion => _manager?.UpdatePendingRestart?.Version.ToString();

    private static IUpdateSource Source() =>
        Environment.GetEnvironmentVariable("MAKI_DESKTOP_UPDATE_FEED") is { Length: > 0 } feed
            ? Directory.Exists(feed) ? new SimpleFileSource(new DirectoryInfo(feed)) : new SimpleWebSource(feed)
            : new GithubSource(Repository, accessToken: null, prerelease: false);

    public async Task<string?> CheckAndDownloadAsync()
    {
        if (_manager is null) return null;
        if (_manager.UpdatePendingRestart is { } pending) return pending.Version.ToString();

        var update = await _manager.CheckForUpdatesAsync();
        if (update is null) return null;

        await _manager.DownloadUpdatesAsync(update);
        return update.TargetFullRelease.Version.ToString();
    }

    public void ApplyAndRestart()
    {
        if (_manager?.UpdatePendingRestart is { } pending)
            _manager.ApplyUpdatesAndRestart(pending);
    }
}
