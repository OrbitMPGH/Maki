namespace Maki.Api.Services;

public static class SourceFailover {
    public const int FailuresPerSource = 3;
    public static bool CountsAgainstSource(string reasonKey) =>
        reasonKey is DownloadFailureReason.SourceRejected or DownloadFailureReason.SourceError or DownloadFailureReason.Network
            or DownloadFailureReason.Proxy;
    public static bool ShouldFailOver(string reasonKey, int failureCount, bool pinned, bool healthRepair, bool upgrade) =>
        !pinned && !healthRepair && !upgrade && CountsAgainstSource(reasonKey) && failureCount > 0 && failureCount % FailuresPerSource == 0;
}
