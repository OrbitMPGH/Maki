using Maki.Api.Jobs;
using Maki.Core.Security;

namespace Maki.Api.Services.NeedsYou;

/// <summary>One thing a failed download can offer.</summary>
internal enum DownloadStep
{
    Retry,
    Remove,
    OpenSeries,
    ShowInQueue,
    FlareSolverrSettings,
    ProxySettings,
    FolderSettings,
    ClientSettings,
    Repairs,
}

/// <summary>What the browser check of a source depends on, from the settings and the last health check.</summary>
internal enum FlareSolverrState
{
    Working,
    NotSetUp,
    Down,
}

/// <param name="Cause">What the client words the entry after.</param>
/// <param name="OneSeries">The steps while every failure belongs to one series, the main one first.</param>
/// <param name="Several">The steps for several series, where there is no single one to open.</param>
internal sealed record DownloadFix(string Cause, DownloadStep[] OneSeries, DownloadStep[] Several);

/// <summary>
/// Which steps a failed download offers, by its reason. A retry is only ever offered for a reason the manual
/// retry picks up, and a remove only for a group that has both a reason and a source to narrow it to.
/// </summary>
internal static class DownloadFixes
{
    public const string FlareSolverrSettings = "/settings?tab=downloads&s=flaresolverr";
    public const string ProxySettings = "/settings?tab=downloads&s=source-proxy";
    public const string ClientSettings = "/settings?tab=downloads&s=downloadclient";
    public const string RateLimitedKey = "error.download.rateLimited";

    private static readonly DownloadFix NotDelivered = Fix("notDelivered", [DownloadStep.Retry, DownloadStep.OpenSeries], [DownloadStep.Retry]);
    private static readonly DownloadFix NoSource = Fix(
        "noSource", [DownloadStep.OpenSeries, DownloadStep.Remove], [DownloadStep.Retry, DownloadStep.Remove]);
    private static readonly DownloadFix CantWrite = Fix("cantWrite", DownloadStep.FolderSettings, DownloadStep.Retry);
    private static readonly DownloadFix TorrentStuck = Release("torrentStuck");
    private static readonly DownloadFix ClientProblem = Fix("clientProblem", DownloadStep.ClientSettings);
    private static readonly DownloadFix FilesDiffer = Release("filesDiffer");
    private static readonly DownloadFix Unusable = Release("releaseUnusable");
    private static readonly DownloadFix Gone = Fix("gone", DownloadStep.Remove);
    private static readonly DownloadFix Repair = Fix("repair", DownloadStep.Repairs);

    /// <summary>No reason, or one without a line below: nothing is known to help, so the rows are shown.</summary>
    public static readonly DownloadFix Unknown = Fix("unknown", DownloadStep.ShowInQueue);

    private static readonly DownloadFix ChallengeRefused = Fix("challengeRefused", DownloadStep.Retry, DownloadStep.Remove);
    private static readonly DownloadFix ChallengeWanted = Fix(
        "challengeWanted", DownloadStep.FlareSolverrSettings, DownloadStep.Remove);
    private static readonly DownloadFix ChallengeDown = Fix("challengeDown", DownloadStep.FlareSolverrSettings);

    public static readonly IReadOnlyDictionary<string, DownloadFix> ByReason = new Dictionary<string, DownloadFix>(StringComparer.Ordinal)
    {
        [DownloadFailureReason.ChallengeNotSolved] = ChallengeRefused,
        [DownloadFailureReason.Proxy] = Fix("proxy", DownloadStep.ProxySettings, DownloadStep.Retry),
        [DownloadFailureReason.Disk] = CantWrite,
        [ChapterDownloadProcessor.RootFolderUnavailableKey] = CantWrite,
        [DownloadFailureReason.NeedsPurchase] = Fix(
            "needsPurchase", [DownloadStep.OpenSeries, DownloadStep.Retry], [DownloadStep.Remove, DownloadStep.Retry]),
        [ChapterDownloadProcessor.EarlyAccessKey] = Fix("earlyAccess", DownloadStep.Retry, DownloadStep.Remove),
        [DownloadFailureReason.Network] = NotDelivered,
        [DownloadFailureReason.SourceError] = NotDelivered,
        [DownloadFailureReason.SourceRejected] = NotDelivered,
        [DownloadFailureReason.Unexpected] = NotDelivered,
        ["error.download.itemTimedOut"] = NotDelivered,
        ["error.download.resolveTimedOut"] = NotDelivered,
        ["error.download.invalidPage"] = NotDelivered,
        ["error.download.noPages"] = NotDelivered,
        [EnqueueRefusedException.NoMapping] = NoSource,
        ["error.download.noMoreSources"] = NoSource,
        ["error.download.pickedSourceUnavailable"] = NoSource,
        ["error.download.notListed"] = NoSource,
        [DownloadFailureReason.GhostChapter] = NoSource,
        ["error.download.approvedSourceNoPages"] = NoSource,
        [CompletedDownloadJob.NoPeersKey] = TorrentStuck,
        [CompletedDownloadJob.StalledKey] = TorrentStuck,
        ["error.download.torrentRemoved"] = TorrentStuck,
        ["error.download.torrentMissing"] = TorrentStuck,
        [CompletedDownloadJob.ClientErrorKey] = ClientProblem,
        [CompletedDownloadJob.HeldElsewhereKey] = ClientProblem,
        // The import review takes a parked download only, never a failed one, so the series is where to look.
        ["error.download.importRejected"] = FilesDiffer,
        ["error.download.directContentsAmbiguous"] = FilesDiffer,
        ["error.download.directContentsDiffer"] = FilesDiffer,
        [DownloadFailureReason.VolumeContentsDiffer] = FilesDiffer,
        ["error.torrentImport.noComicsEmpty"] = Unusable,
        ["error.torrentImport.noComicsOfType"] = Unusable,
        [ReleaseRefusedException.DirectGone] = Unusable,
        [ReleaseRefusedException.DirectChanged] = Unusable,
        [EnqueueRefusedException.ChapterGone] = Gone,
        ["error.download.upgradeTargetGone"] = Gone,
        ["error.download.noChapterToResolve"] = Gone,
        [EnqueueRefusedException.HealthReview] = Repair,
        ["error.download.repairNeedsReview"] = Repair,
        ["error.download.repairNotAccepting"] = Repair,
        ["error.download.repairSourceGone"] = Repair,
        ["error.download.upgradeMoveFailed"] = Fix("upgradeBlocked", DownloadStep.FolderSettings, DownloadStep.Retry),
        // Waits its turn by itself (RetryAt). One left behind as failed has nothing planned.
        [RateLimitedKey] = Unknown,
    };

    public static DownloadFix For(string? reason, FlareSolverrState flareSolverr) =>
        reason is null ? Unknown
        : reason != DownloadFailureReason.ChallengeNotSolved ? ByReason.GetValueOrDefault(reason, Unknown)
        : flareSolverr switch
        {
            FlareSolverrState.NotSetUp => ChallengeWanted,
            FlareSolverrState.Down => ChallengeDown,
            _ => ChallengeRefused,
        };

    /// <summary>A disk or folder that takes no files is one cause, whichever source the pages came from.</summary>
    public static bool OneCauseForAllSources(string? reason) =>
        reason is DownloadFailureReason.Disk or ChapterDownloadProcessor.RootFolderUnavailableKey;

    /// <param name="source">As the queue lists it, or null for a cause that spans them all.</param>
    /// <param name="seriesId">The one series the failures belong to, or null for several.</param>
    /// <param name="itemId">The failed row when it is only one.</param>
    public static NeedsYouStep[] Steps(DownloadFix fix, string? reason, string? source, int? seriesId, int? itemId)
    {
        var steps = seriesId is null ? fix.Several : fix.OneSeries;
        // The bulk retry leaves torrents alone, and one sent again only waits for the same torrent.
        if (source == DownloadQueueService.TorrentSourceName)
        {
            steps = steps.Select(s => s == DownloadStep.Retry ? DownloadStep.ShowInQueue : s).Distinct().ToArray();
        }

        return steps.Select(step => Step(step, reason, source, seriesId, itemId)).OfType<NeedsYouStep>().ToArray();
    }

    private static NeedsYouStep? Step(DownloadStep step, string? reason, string? source, int? seriesId, int? itemId) => step switch
    {
        DownloadStep.Retry when itemId is not null => new("queue.retry", new() { ["queueItemId"] = itemId }),
        DownloadStep.Retry when reason is not null => new("queue.retryFailed", new() { ["reason"] = reason, ["source"] = source }),
        // Without both, the call would take failures of another cause with it.
        DownloadStep.Remove when reason is not null && source is not null =>
            new("queue.removeFailed", new() { ["reason"] = reason, ["source"] = source }),
        DownloadStep.OpenSeries => NeedsYouStep.Open($"/series/{seriesId}"),
        DownloadStep.ShowInQueue => NeedsYouStep.Open(HeldDownloads.QueuePage),
        DownloadStep.FlareSolverrSettings => NeedsYouStep.Open(FlareSolverrSettings, MakiPermission.Admin),
        DownloadStep.ProxySettings => NeedsYouStep.Open(ProxySettings, MakiPermission.Admin),
        DownloadStep.FolderSettings => NeedsYouStep.Open(HeldDownloads.RootFolderSettings, MakiPermission.Admin),
        DownloadStep.ClientSettings => NeedsYouStep.Open(ClientSettings, MakiPermission.Admin),
        DownloadStep.Repairs => NeedsYouStep.Open(Repairs.Page, MakiPermission.Admin),
        _ => null,
    };

    private static DownloadFix Fix(string cause, params DownloadStep[] steps) => new(cause, steps, steps);

    private static DownloadFix Fix(string cause, DownloadStep[] oneSeries, DownloadStep[] several) => new(cause, oneSeries, several);

    /// <summary>Another release has to be picked on the series, and no retry changes this one.</summary>
    private static DownloadFix Release(string cause) => Fix(
        cause, [DownloadStep.OpenSeries, DownloadStep.Remove], [DownloadStep.ShowInQueue, DownloadStep.Remove]);
}
