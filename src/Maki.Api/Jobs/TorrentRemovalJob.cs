namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class TorrentRemovalJob(
    MakiDbContext db, IAppSettings settings, TorrentClientRegistry torrentClients, ILogger<TorrentRemovalJob> logger,
    TorrentPollState? pollState = null) : IJob {
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(30);
    internal static readonly TimeSpan SeedGiveUpAfter = TimeSpan.FromDays(180);
    // Per row, so a client that stays down logs one line per torrent rather than one every run.
    internal static readonly ConcurrentDictionary<int, byte> FailureLogged = new();
    public Task Execute(IJobExecutionContext context) => RunAsync(context.CancellationToken);
    public async Task RunAsync(CancellationToken ct) {
        if (pollState?.CanSkipRemovals == true) return;
        var generation = pollState?.RemovalGeneration ?? 0;
        var pending = await db.DownloadQueue.Where(q => q.ClientRemovalPendingAt != null).OrderBy(q => q.ClientRemovalPendingAt)
            .ToListAsync(ct);
        if (pending.Count == 0) {
            pollState?.MarkRemovalsIdle(generation);
            return;
        }
        // With no client configured the fingerprint never matches, so those rows settle rather than wait.
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        var fingerprint = DownloadClientSettingsStore.Fingerprint(client);
        var pathMap = (From: await settings.GetAsync(SettingKeys.DownloadClientPathMapFrom, ct),
            To: await settings.GetAsync(SettingKeys.DownloadClientPathMapTo, ct));
        // The snapshot keeps a later setting from widening a removal, never from narrowing one: turning
        // removal or file deletion off still reaches rows that are waiting.
        var mode = TorrentRemovalModes.Parse(await settings.GetAsync(SettingKeys.DownloadClientRemoveCompleted, ct));
        var removing = TorrentRemovalModes.Removes(mode);
        var deletingData = await settings.GetAsync(SettingKeys.DownloadClientRemoveData, ct) != "false";
        var roots = await db.RootFolders.IgnoreQueryFilters().Select(r => r.Path).ToListAsync(ct);
        var driver = torrentClients.For(client.Kind);
        var targets = await TorrentSeedTargets.LoadAsync(settings, ct);
        Dictionary<string, ClientTorrent>? listed = null;
        var listFailed = false;
        foreach (var item in pending) {
            var info = ReleaseInfoOf(item);
            if (info?.TorrentHash is not { } hash || !removing || !TorrentRemovalModes.Removes(item.ClientRemovalMode)) {
                await SettleAsync(item, removed: false, ct);
                continue;
            }
            if (item.ClientRemovalClient != fingerprint) {
                logger.LogInformation("Not removing torrent '{Title}': the download client changed since it was imported", item.Title);
                await SettleAsync(item, removed: false, ct);
                continue;
            }
            // Either side asking to seed first wins: a later setting may narrow a removal, never widen it.
            var seedFirst = item.ClientRemovalMode == TorrentRemovalModes.AfterSeeding || mode == TorrentRemovalModes.AfterSeeding;
            if (DateTime.UtcNow - item.ClientRemovalPendingAt > (seedFirst ? SeedGiveUpAfter : GiveUpAfter)) {
                logger.LogWarning(
                    "Gave up removing torrent '{Title}' from {Client} after {Days} days", item.Title,
                    client.Kind.DisplayName(), (int)(seedFirst ? SeedGiveUpAfter : GiveUpAfter).TotalDays);
                await SettleAsync(item, removed: false, ct);
                continue;
            }
            // Maki checks the targets itself: a client reports a torrent it paused at its own limit the
            // same way as one the user paused by hand. One the list does not show goes on to the removal,
            // which tells a torrent that is gone from one held under another label.
            if (seedFirst) {
                // No target means keep seeding, and there is nothing to read the client for.
                if (targets.IsEmpty) continue;
                if (listed is null && !listFailed)
                    try {
                        listed = (await driver.ListAsync(client, ct)).GroupBy(t => t.Hash, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                    } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                                               (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
                        listFailed = true;
                        if (FailureLogged.TryAdd(item.Id, 0))
                            logger.LogWarning("Could not read seeding progress from {Client} ({Error}); trying again later",
                                client.Kind.DisplayName(), ex.Message);
                    }
                if (listed is null || (listed.TryGetValue(hash, out var seeding) && !targets.MetBy(seeding))) continue;
            }
            // Asked per row, just before the call, so a grab of the same release made while this run works
            // through earlier rows still holds its torrent.
            if (await StillNeededAsync(item, hash, ct)) continue;
            // Files Maki cannot see, or that share a folder with the library, are files Maki cannot vouch
            // for; the torrent still goes.
            var mapped = info.ContentPath is null ? null : PathRemapper.Map(info.ContentPath, pathMap.From, pathMap.To);
            var deleteData = item.ClientRemovalDeleteData && deletingData && mapped is not null &&
                (Directory.Exists(mapped) || File.Exists(mapped)) && !roots.Any(root => Overlaps(mapped, root));
            TorrentRemoval result;
            try { result = await driver.RemoveAsync(client, hash, deleteData, ct); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                                       (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
                if (FailureLogged.TryAdd(item.Id, 0))
                    logger.LogWarning("Could not remove torrent '{Title}' from {Client} ({Error}); trying again later",
                        item.Title, client.Kind.DisplayName(), ex.Message);
                continue;
            }
            switch (result) {
                case TorrentRemoval.Removed:
                    logger.LogInformation("Removed torrent '{Title}' from {Client}{Data}", item.Title,
                        client.Kind.DisplayName(), deleteData ? " with its files" : ", keeping its files");
                    if (deleteData) await ReleaseHardSkipsAsync(hash, ct);
                    break;
                case TorrentRemoval.HeldOutsideLabel:
                    logger.LogInformation(
                        "Left torrent '{Title}' in {Client}: it was moved out of Maki's category or label",
                        item.Title, client.Kind.DisplayName());
                    break;
            }
            await SettleAsync(item, removed: result == TorrentRemoval.Removed, ct);
        }
    }

    private Task<bool> StillNeededAsync(DownloadQueueItem item, string hash, CancellationToken ct) =>
        db.DownloadQueue.AnyAsync(
        q => q.Id != item.Id && q.Protocol == AcquisitionProtocol.Torrent && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled && q.ReleaseInfoJson != null && (EF.Functions.Like(q.ReleaseInfoJson, "%" + hash + "%") || (q.Status != QueueStatus.Failed && q.SeriesId == item.SeriesId && q.ReleaseInfoJson.Contains("\"TorrentHash\":null"))),
        ct);
    private async Task SettleAsync(DownloadQueueItem item, bool removed, CancellationToken ct) {
        FailureLogged.TryRemove(item.Id, out _);
        DateTime? removedAt = removed ? DateTime.UtcNow : null;
        await db.DownloadQueue.Where(q => q.Id == item.Id && q.ClientRemovalPendingAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.ClientRemovalPendingAt, (DateTime?)null).SetProperty(q => q.ClientRemovedAt, removedAt), ct);
    }

    private Task<int> ReleaseHardSkipsAsync(string hash, CancellationToken ct) =>
        db.ChapterFiles.Where(f => f.ReleaseHash == hash && f.CheckedWith == PlanAction.HardSkipName)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.ConversionCheckedAtUtc, (DateTime?)null).SetProperty(f => f.CheckedWith, (string?)null), ct);
    internal static bool Overlaps(string a, string b) {
        static string Norm(string p) => Path.GetFullPath(p).Replace('\\', '/').TrimEnd('/') + "/";
        try {
            var (x, y) = (Norm(a), Norm(b));
            return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
    }

    internal static ReleaseInfo? ReleaseInfoOf(DownloadQueueItem item) {
        if (item.ReleaseInfoJson is null) return null;
        try { return JsonSerializer.Deserialize<ReleaseInfo>(item.ReleaseInfoJson); } catch (JsonException) { return null; }
    }
}
