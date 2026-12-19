using System.Reflection;

namespace Maki.Api;

public static class VersionInfo
{
    static VersionInfo()
    {
        var informational = typeof(VersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational)) { Version = "0.0.0-dev"; return; }
        var plus = informational.IndexOf('+');
        Version = plus < 0 ? informational : informational[..plus];
        Commit = plus < 0 || plus == informational.Length - 1 ? null : informational[(plus + 1)..];
    }

    public static string Version { get; }
    public static string? Commit { get; }
    public static bool IsDevBuild => Version.EndsWith("-dev", StringComparison.Ordinal);
}
