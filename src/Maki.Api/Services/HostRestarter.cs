namespace Maki.Api.Services;

public class HostRestarter(IHostApplicationLifetime lifetime, AppPaths paths, ILogger<HostRestarter> logger) {
    public void Restart(string reason) => Stop(HostRuntime.RestartExitCode, reason);
    public bool TryRestartForUpdate() {
        if (ReadyUpdateVersion() is not { } version) return false;
        Stop(HostRuntime.ApplyUpdateExitCode, $"applying the update to {version}");
        return true;
    }

    public string? ReadyUpdateVersion() {
        if (HostRuntime.Kind != HostRuntimeKind.Desktop) return null;
        try {
            var file = Path.Combine(paths.ConfigDir, HostRuntime.UpdateReadyFile);
            if (!File.Exists(file)) return null;
            var version = File.ReadAllText(file).Trim();
            return UpdateCheckService.IsNewer(version, VersionInfo.Version) ? version : null;
        } catch (IOException) { return null; }
    }

    void Stop(int exitCode, string reason) {
        logger.LogWarning("Stopping Maki ({Reason}) so it starts again", reason);
        Environment.ExitCode = exitCode;
        _ = Task.Run(async () => {

            await Task.Delay(Ms(500));
            lifetime.StopApplication();
        });
    }
}
