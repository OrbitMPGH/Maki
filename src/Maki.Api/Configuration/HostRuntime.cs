namespace Maki.Api.Configuration;

public enum HostRuntimeKind { Bare, Docker, Desktop }

public static class HostRuntime
{
    public const int RestartExitCode = 10;
    public const int ApplyUpdateExitCode = 11;
    public const string UpdateReadyFile = "update-ready";

    public static HostRuntimeKind Kind { get; } = Detect(
        Environment.GetEnvironmentVariable("MAKI_RUNTIME"), File.Exists("/.dockerenv"));

    // systemd sets INVOCATION_ID for every unit it starts.
    public static bool IsSupervised { get; } = Kind != HostRuntimeKind.Bare
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID"));

    internal static HostRuntimeKind Detect(string? variable, bool dockerEnv) => variable?.Trim().ToLowerInvariant() switch
    {
        "docker" => HostRuntimeKind.Docker,
        "desktop" => HostRuntimeKind.Desktop,
        _ => dockerEnv ? HostRuntimeKind.Docker : HostRuntimeKind.Bare,
    };

    public static string Name(HostRuntimeKind kind) => kind.ToString().ToLowerInvariant();
}
