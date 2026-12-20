namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class CompletedDownloadJob(
    MakiDbContext db, ReleaseService releaseService, TorrentClientRegistry torrentClients, IServiceScopeFactory scopes,
    EventBroadcaster events, ISchedulerFactory schedulerFactory, NotificationService notifications, InboxService inbox,
    IMessageCatalog localizer, IUserLocaleResolver locales, ILogger<CompletedDownloadJob> logger,
    TorrentPollState? pollState = null, IAppSettings? settings = null, IStalledDownloadResearch? research = null) : IJob {
    internal static readonly TimeSpan MissingTorrentGrace = TimeSpan.FromHours(6);
    internal static readonly TimeSpan AddedBeforeGrabMargin = TimeSpan.FromMinutes(10);
    internal const string ClientErrorKey = "error.download.torrentClientError";
    public const int DefaultStallHours = 1;
    public const int MaxStallHours = 168;
    internal static readonly TimeSpan StallClockWriteEvery = TimeSpan.FromMinutes(5);
    internal const string StalledKey = "error.download.torrentStalled";
    internal const string NoPeersKey = "error.download.torrentNoPeers";
    internal const string HeldElsewhereKey = "error.download.torrentHeldElsewhere";
    private sealed record TorrentHolder(int SeriesId, string? SeriesTitle, QueueStatus Status);
    // The job instance is created per run, so state that must outlive a poll is static. In memory
    // only: after a restart the grace period for a missing torrent starts over, which errs on waiting.
    private static readonly ConcurrentDictionary<int, DateTime> MissingSince = new();
    private static int _clientDown;
    internal static readonly ConcurrentDictionary<int, byte> ErrorLogged = new();
    internal static readonly ConcurrentDictionary<int, double> ProgressSeen = new();
    private readonly List<DownloadQueueItem> _changed = [];
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        if (pollState?.CanSkip == true) return;
        var generation = pollState?.Generation ?? 0;
        var pending = await db.DownloadQueue
            .Where(
        q => q.Protocol == AcquisitionProtocol.Torrent && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled)
            .Include(q => q.Series)!.ThenInclude(s => s!.RootFolder)
            .ToListAsync(ct);
        if (pending.Count == 0) {
            pollState?.MarkIdle(generation);
            return;
        }
        // Before anything asks the client: with it down or removed, a row stranded in Importing would
        // otherwise refuse removal and hold its series' deletes for good.
        await ReleaseOrphanedImportsAsync(pending, ct);
        TorrentClientSettings client;
        try { client = await releaseService.GetClientSettingsAsync(ct); } catch (InvalidOperationException) {
            return; // not configured; nothing to poll
        }
        var pathMap = await releaseService.GetClientPathMapAsync(ct);
        var clientName = client.Kind.DisplayName();
        IReadOnlyList<ClientTorrent> torrents;
        try { torrents = await torrentClients.For(client.Kind).ListAsync(client, ct); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            // Polled every 15 seconds: logging each failure with its stack buried the log within a
            // day of the client being down. One line when it goes, one when it comes back.
            if (Interlocked.Exchange(ref _clientDown, 1) == 0)
                logger.LogWarning("{Client} at {Url} is not answering ({Error}); torrent progress is paused until it does",
                    clientName, client.Url, ex.Message);
            return;
        }
        if (Interlocked.Exchange(ref _clientDown, 0) == 1)
            logger.LogInformation("{Client} at {Url} is answering again", clientName, client.Url);
        foreach (var gone in MissingSince.Keys.Where(id => pending.All(q => q.Id != id)).ToList())
            MissingSince.TryRemove(gone, out _);
        foreach (var gone in ErrorLogged.Keys.Where(id => pending.All(q => q.Id != id)).ToList())
            ErrorLogged.TryRemove(gone, out _);
        foreach (var gone in ProgressSeen.Keys.Where(id => pending.All(q => q.Id != id)).ToList())
            ProgressSeen.TryRemove(gone, out _);
        var stallTimeout = await StallTimeoutAsync(settings, ct);
        // Hashes already tied to any torrent item — including completed and failed ones,
        // whose torrents keep seeding in the client. Excluding only pending items let a
        // finished previous download be re-claimed by a new hashless (.torrent) item and
        // imported into the wrong series' folder.
        //
        // Only a hashless item ever consults the set, so the history is read only while one is pending
        // instead of on every poll.
        var holders = new Dictionary<string, List<TorrentHolder>>(StringComparer.OrdinalIgnoreCase);
        if (pending.Any(q => ReleaseInfoOf(q) is { TorrentHash: null })) {
            var owners = await db.DownloadQueue.Where(q => q.Protocol == AcquisitionProtocol.Torrent && q.ReleaseInfoJson != null)
                .Select(q => new { q.SeriesId, SeriesTitle = q.Series!.Title, q.Status, q.ReleaseInfoJson })
                .ToListAsync(ct);
            foreach (var owner in owners)
                if (JsonSerializer.Deserialize<ReleaseInfo>(owner.ReleaseInfoJson!)?.TorrentHash is { } hash)
                    HoldersOf(holders, hash).Add(new TorrentHolder(owner.SeriesId, owner.SeriesTitle, owner.Status));
        }
        // Release names of the rows still waiting to find their torrent. A window claim never takes a torrent
        // named like one of them: that torrent is the other row's, and taking it imported another series'
        // release into this one.
        var awaitedNames = pending.Select(q => ReleaseInfoOf(q) is { TorrentHash: null } i ? ComparableName(i.Title ?? q.Title) : "")
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        // Sent after the poll's single save, so a failed save cannot announce the same row twice.
        var announcements = new List<(DownloadQueueItem Item, bool Parked)>();
        var stalled = new List<(DownloadQueueItem Item, ClientTorrent Torrent)>();
        foreach (var item in pending) {
            var info = ReleaseInfoOf(item);
            if (info is null) continue;
            // Owned by a running import, or already handed back to the user above.
            if (item.Status == QueueStatus.Importing) continue;
            TorrentHolder? heldBy = null;
            var torrent = info.TorrentHash != null
                ? torrents.FirstOrDefault(t => t.Hash.Equals(info.TorrentHash, StringComparison.OrdinalIgnoreCase))
                : ClaimTorrent(item, info, torrents, holders, awaitedNames, out heldBy);
            if (torrent is null) {
                // Seen finished, then gone from the client before it was imported: removed there, or
                // a Failed row the user retried after the client let it go. The files are still where
                // the client left them.
                if (item.Status != QueueStatus.AwaitingImport && StoredContentPath(info, pathMap) is { } stored) {
                    MissingSince.TryRemove(item.Id, out _);
                    var statusBefore = item.Status;
                    if (!await TryImportAsync(item, stored, ct)) continue;
                    if (item.Status != statusBefore) {
                        Changed(item);
                        if (item.Status is QueueStatus.Failed or QueueStatus.AwaitingImport)
                            announcements.Add((item, item.Status == QueueStatus.AwaitingImport));
                    }
                    continue;
                }
                // Grabbed via .torrent URL and not yet visible, or removed by the user.
                if (DateTime.UtcNow - item.QueuedAt > TimeSpan.FromHours(2) && info.TorrentHash is null) {
                    item.Status = QueueStatus.Failed;
                    if (heldBy is not null) {
                        logger.LogWarning(
                            "{Client} has a torrent named '{Title}', but a {Status} download for '{Series}' owns it",
                            clientName, info.Title, heldBy.Status, heldBy.SeriesTitle);
                        item.SetError(HeldElsewhereKey, new { series = heldBy.SeriesTitle ?? string.Empty });
                    } else {
                        logger.LogWarning(
                            "No torrent named '{Title}' among the {Count} {Client} lists under '{Label}', and none added since it was grabbed",
                            info.Title, torrents.Count, clientName, client.Label);
                        item.SetError("error.download.torrentMissing");
                    }
                    Changed(item);
                    announcements.Add((item, false));
                } else if (info.TorrentHash is not null && item.Status != QueueStatus.AwaitingImport &&
                         DateTime.UtcNow - MissingSince.GetOrAdd(item.Id, DateTime.UtcNow) > MissingTorrentGrace) {
                    // Deleted in the client, moved to another category, or dropped by it. Nothing else
                    // settles a torrent row, so without this it read "Downloading" forever.
                    item.Status = QueueStatus.Failed;
                    item.SetError("error.download.torrentRemoved");
                    MissingSince.TryRemove(item.Id, out _);
                    Changed(item);
                    announcements.Add((item, false));
                }
                continue;
            }
            MissingSince.TryRemove(item.Id, out _);
            // An errored torrent keeps its row and shows the client's reason. It is never failed: the
            // usual cause is the client losing its disk for a while (a mount that came up late), and a
            // Failed row is never polled again, so the torrent would finish with nobody importing it.
            var errorChanged = false;
            if (torrent.IsErrored && item.Status != QueueStatus.AwaitingImport) {
                if (ErrorLogged.TryAdd(item.Id, 0))
                    logger.LogWarning("{Client} reports an error on torrent '{Title}' ({Message})",
                        clientName, item.Title, torrent.Message ?? "no detail");
                if (item.ErrorKey != ClientErrorKey || item.ErrorMessage != torrent.Message) {
                    item.SetError(ClientErrorKey, detail: torrent.Message);
                    errorChanged = true;
                }
            } else {
                ErrorLogged.TryRemove(item.Id, out _);
                if (item.ErrorKey == ClientErrorKey) {
                    item.ClearError();
                    errorChanged = true;
                }
            }
            if (info.TorrentHash is null) {
                info = info with { TorrentHash = torrent.Hash };
                item.ReleaseInfoJson = JsonSerializer.Serialize(info);
                HoldersOf(holders, torrent.Hash).Add(new TorrentHolder(item.SeriesId, item.Series?.Title, item.Status));
            }
            // Compared on every poll: a client with a temp folder moves the content when it finishes,
            // and a user can move a torrent's storage by hand. Never recorded mid-download, when the
            // files may be preallocated and half written.
            if (torrent.IsComplete && info.ContentPath != torrent.ContentPath) {
                info = info with { ContentPath = torrent.ContentPath };
                item.ReleaseInfoJson = JsonSerializer.Serialize(info);
            }
            // A duplicate add the client accepted, or a torrent claimed by name, was in the client before this
            // grab: Transmission and Deluge even put Maki's label on it. Removal must never reach it.
            if (info.AddedBeforeGrab is null) {
                info = info with {
                    AddedBeforeGrab = torrent.AddedAt < new DateTimeOffset(DateTime.SpecifyKind(item.QueuedAt, DateTimeKind.Utc)) - AddedBeforeGrabMargin};
                item.ReleaseInfoJson = JsonSerializer.Serialize(info);
            }
            var previousPagesDone = item.PagesDone;
            var previousStatus = item.Status;
            item.PagesTotal = 100;
            item.PagesDone = (int)(torrent.Progress * 100);
            if (StallOf(item, torrent, previousPagesDone, DateTime.UtcNow, stallTimeout) is { } stall) {
                logger.LogWarning(
                    stall == NoPeersKey ? "Torrent '{Title}' had no seed or peer connected in {Client} for {Hours} h; failing it" : "Torrent '{Title}' made no progress in {Client} for {Hours} h; failing it",
                    item.Title, clientName, (int)stallTimeout!.Value.TotalHours);
                item.Status = QueueStatus.Failed;
                item.SetError(stall);
                stalled.Add((item, torrent));
                Changed(item);
                announcements.Add((item, false));
                continue;
            }
            // The client reports the path as it sees it; rewrite it to how Maki does
            // when the two run under different mounts (e.g. the client in Docker).
            if (torrent.IsComplete && item.Status != QueueStatus.AwaitingImport &&
                !await TryImportAsync(item, PathRemapper.Map(torrent.ContentPath, pathMap.From, pathMap.To), ct))
                continue;
            // Only on a real change. A finished torrent stays finished, so keying this on
            // IsComplete pushed the same row to every client on every poll for as long as it sat
            // there — which an item parked for an import decision does indefinitely.
            if (errorChanged || item.PagesDone != previousPagesDone || item.Status != previousStatus) Changed(item);
            if (item.Status != previousStatus && item.Status is QueueStatus.Failed or QueueStatus.AwaitingImport)
                announcements.Add((item, item.Status == QueueStatus.AwaitingImport));
        }
        // A release that vanished or could not be imported would be found by the volume search again. Declined
        // only for rows whose status the save wrote, in the same transaction.
        await SaveAsync(ct, announcements.Where(a => !a.Parked && BlamesRelease(a.Item.ErrorKey)).Select(a => a.Item).ToList());
        foreach (var item in _changed.Distinct().Where(i => db.Entry(i).State != EntityState.Detached))
            await BroadcastAsync(item);
        // A row the user removed or cancelled meanwhile kept their outcome, and nothing below acts on it.
        var stalledLive = stalled.Where(s => db.Entry(s.Item).State != EntityState.Detached).ToList();
        foreach (var (item, torrent) in stalledLive)
            await RemoveStalledAsync(item, torrent, client, pathMap, ct);
        // Declined and saved above, so the search passes over the release that just stalled.
        foreach (var seriesId in stalledLive.Select(s => s.Item.SeriesId).Distinct()) research?.Request(seriesId);
        foreach (var (announced, parked) in announcements.Where(a => db.Entry(a.Item).State != EntityState.Detached))
            try { await AnnounceAsync(announced, parked, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogWarning(ex, "Could not announce torrent '{Title}'", announced.Title);
            }
    }

    internal static bool BlamesRelease(string? errorKey) =>
        errorKey is "error.download.torrentMissing" or "error.download.torrentRemoved" or StalledKey or NoPeersKey
            or "error.torrentImport.noComicsEmpty" or "error.torrentImport.noComicsOfType";
    public static int StallHours(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var hours) && hours >= 0
            ? Math.Min(hours, MaxStallHours)
            : DefaultStallHours;
    internal static async Task<TimeSpan?> StallTimeoutAsync(IAppSettings? settings, CancellationToken ct) {
        var hours = settings is null
            ? DefaultStallHours
            : StallHours(await settings.GetAsync(SettingKeys.DownloadClientStallHours, ct));
        return hours > 0 ? TimeSpan.FromHours(hours) : null;
    }

    internal static string? StallOf(DownloadQueueItem item, ClientTorrent torrent, int previousPercent, DateTime now, TimeSpan? timeout) {
        if (timeout is not { } limit || torrent.IsComplete || torrent.IsErrored || torrent.IsHeld ||
            item.Status == QueueStatus.AwaitingImport) {
            ProgressSeen.TryRemove(item.Id, out _);
            item.LastProgressAt = null;
            item.LastPeerSeenAt = null;
            return null;
        }
        var firstLook = !ProgressSeen.TryGetValue(item.Id, out var seen);
        if (firstLook) {
            item.LastProgressAt = WithinLimit(item.LastProgressAt, now, limit);
            item.LastPeerSeenAt = WithinLimit(item.LastPeerSeenAt, now, limit);
        }
        var progressed = firstLook ? (int)(torrent.Progress * 100) > previousPercent : torrent.Progress > seen;
        ProgressSeen.AddOrUpdate(item.Id, torrent.Progress, (_, previous) => Math.Max(previous, torrent.Progress));
        item.LastProgressAt = StallClock(item.LastProgressAt, progressed, now);
        // Progress is proof of peers, including progress made while Maki was down, when a first look
        // after a restart may still catch the client reconnecting with nobody connected.
        item.LastPeerSeenAt = torrent.Peers is { } peers ? StallClock(item.LastPeerSeenAt, peers > 0 || progressed, now) : null;
        var stall = torrent.Peers == 0 && now - item.LastPeerSeenAt >= limit ? NoPeersKey
            : now - item.LastProgressAt >= limit ? StalledKey : null;
        if (stall is not null) ProgressSeen.TryRemove(item.Id, out _);
        return stall;
    }

    private static DateTime? WithinLimit(DateTime? since, DateTime now, TimeSpan limit) =>
        since is { } at && now - at >= limit ? now : since;
    private static DateTime StallClock(DateTime? since, bool active, DateTime now) =>
        since is not { } at || (active && now - at >= StallClockWriteEvery) ? now : at;
    private async Task RemoveStalledAsync(DownloadQueueItem item, ClientTorrent torrent, TorrentClientSettings client,
        (string? From, string? To) pathMap, CancellationToken ct) {
        if (ReleaseInfoOf(item) is not { AddedBeforeGrab: false } ||
            await db.DownloadQueue.AnyAsync(
            q => q.Id != item.Id && q.Protocol == AcquisitionProtocol.Torrent && q.ReleaseInfoJson != null && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && EF.Functions.Like(q.ReleaseInfoJson, "%" + torrent.Hash + "%"),
            ct))
            return;
        var deleteData = false;
        if (settings is not null && await settings.GetAsync(SettingKeys.DownloadClientRemoveData, ct) != "false") {
            var mapped = PathRemapper.Map(torrent.ContentPath, pathMap.From, pathMap.To);
            var roots = await db.RootFolders.IgnoreQueryFilters().Select(r => r.Path).ToListAsync(ct);
            deleteData = !string.IsNullOrEmpty(mapped) && !roots.Any(root => TorrentRemovalJob.Overlaps(mapped, root));
        }
        try {
            if (await torrentClients.For(client.Kind).RemoveAsync(client, torrent.Hash, deleteData, ct) == TorrentRemoval.Removed) {
                item.ClientRemovedAt = DateTime.UtcNow;
                await SaveAsync(ct);
            }
        } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            logger.LogWarning("Could not remove stalled torrent '{Title}' from {Client} ({Error})",
                item.Title, client.Kind.DisplayName(), ex.Message);
        }
    }

    private async Task AnnounceAsync(DownloadQueueItem item, bool parked, CancellationToken ct) {
        var locale = await locales.DefaultAsync(ct);
        var series = item.Series?.Title ?? localizer.GetFor(locale, "inbox.unknownSeries");
        var isUpgrade = item.Origin == DownloadOrigin.Upgrade || item.UpgradeInfoJson is not null;
        var release = item.Title ?? string.Empty;
        if (parked) {
            if (!isUpgrade)
                notifications.Dispatch(
        NotificationEventType.DownloadFailed,
        new NotificationMessage(
                    NotificationEventType.DownloadFailed, Title: localizer.GetFor(locale, "notify.import.awaiting.title"),
                    Body: localizer.GetFor(locale, "notify.import.awaiting.body", new { series, release }),
                    Level: NotificationLevel.Warning, SeriesTitle: item.Series?.Title, SeriesId: item.SeriesId));
            inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
                Key: "inbox.import.awaiting", Params: InboxMessage.Args(new { release }), Level: NotificationLevel.Warning,
                SeriesId: item.SeriesId, Url: "/activity"), item.SeriesId);
            return;
        }
        var args = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(item.ErrorParamsJson))
            try {
                foreach (var (name, value) in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.ErrorParamsJson) ?? [])
                    args[name] = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
            } catch (JsonException) {
                // A reason with no values still reads better than none.
            }
        var reason = item.ErrorKey is { } key
            ? localizer.GetFor(locale, key, args) + (item.ErrorMessage is { Length: > 0 } detail ? $": {detail}" : "")
            : item.ErrorMessage ?? localizer.GetFor(locale, "error.download.unexpected");
        if (!isUpgrade)
            notifications.Dispatch(
        NotificationEventType.DownloadFailed,
        new NotificationMessage(
                NotificationEventType.DownloadFailed, Title: localizer.GetFor(locale, "notify.download.failed.title"),
                Body: localizer.GetFor(locale, "notify.download.failed.body", new { series, hasChapter = "no", chapter = string.Empty, reason, }),
                Level: NotificationLevel.Error, SeriesTitle: item.Series?.Title, SeriesId: item.SeriesId));
        if (item.IsAutomatic) {
            args["hasChapter"] = "no";
            args["chapter"] = null;
            args["error"] = item.ErrorKey ?? item.ErrorMessage;
            inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
                Key: "inbox.download.failed", Params: args, Level: NotificationLevel.Error, SeriesId: item.SeriesId,
                Url: $"/series/{item.SeriesId}"), item.SeriesId);
        }
    }

    private void Changed(DownloadQueueItem item) => _changed.Add(item);
    private async Task ApplyNamingAsync(DownloadQueueItem item, IReadOnlyList<string> paths, bool imported, CancellationToken ct) {
        try {
            await using var scope = scopes.CreateAsyncScope();
            var importDb = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (await importDb.Series.FirstOrDefaultAsync(s => s.Id == item.SeriesId, ct) is { } series)
                await scope.ServiceProvider.GetRequiredService<TorrentImportService>().ApplyNamingAsync(series, paths, ct);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not apply the naming format after importing torrent '{Title}'", item.Title);
        }
        if (imported) await ChapterFileMeasureJob.TriggerAsync(schedulerFactory, logger);
    }

    private Task BroadcastAsync(DownloadQueueItem item) =>
        events.QueueUpdated(QueueItemDto.FromEntity(item, chapter: null, item.Series!, "torrent"));
    private static ClientTorrent? ClaimTorrent(
        DownloadQueueItem item, ReleaseInfo info, IReadOnlyList<ClientTorrent> torrents,
        Dictionary<string, List<TorrentHolder>> holders, IReadOnlySet<string> awaitedNames, out TorrentHolder? heldBy) {
        heldBy = null;
        var releaseName = ComparableName(info.Title ?? item.Title);
        var sameName = releaseName.Length == 0
            ? []
            : torrents.Where(t => ComparableName(t.Name) == releaseName).OrderByDescending(t => t.AddedAt).ToList();
        foreach (var candidate in sameName)
            if (!holders.TryGetValue(candidate.Hash, out var owners) ||
                owners.All(o => o.SeriesId == item.SeriesId &&
                                o.Status is QueueStatus.Completed or QueueStatus.Failed or QueueStatus.Cancelled))
                return candidate;
        if (sameName.Count > 0) {
            heldBy = holders[sameName[0].Hash].OrderBy(o => o.SeriesId == item.SeriesId)
                .First(o => o.SeriesId != item.SeriesId ||
                            o.Status is not (QueueStatus.Completed or QueueStatus.Failed or QueueStatus.Cancelled));
            return null;
        }
        var earliest = new DateTimeOffset(item.QueuedAt).AddSeconds(-120);
        var eligible = torrents
            .Where(t => !holders.ContainsKey(t.Hash) && t.AddedAt >= earliest && !awaitedNames.Contains(ComparableName(t.Name)))
            .OrderBy(t => t.AddedAt)
            .ToList();
        if (eligible.Count == 0) return null;
        var seriesTokens = PrimaryTitleTokens(item.Series?.Title ?? info.Title);
        var named = eligible.FirstOrDefault(t => MatchesSeries(t.Name, seriesTokens));
        return named ?? eligible[0];
    }

    private static List<TorrentHolder> HoldersOf(Dictionary<string, List<TorrentHolder>> holders, string hash) {
        if (!holders.TryGetValue(hash, out var list)) holders[hash] = list = [];
        return list;
    }

    private static bool MatchesSeries(string torrentName, HashSet<string> seriesTokens) {
        if (seriesTokens.Count == 0) return false;
        var tokens = Tokenize(torrentName);
        return seriesTokens.All(tokens.Contains);
    }

    private static HashSet<string> PrimaryTitleTokens(string? title) =>
        string.IsNullOrWhiteSpace(title) ? [] : Tokenize(SearchQuery.Candidates(title).Last());
    private static readonly HashSet<string> SingleFileExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".cbr", ".cb7", ".zip", ".rar", ".7z", ".pdf", ".epub", };
    internal static string ComparableName(string? name) {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var trimmed = name.Trim();
        var extension = Path.GetExtension(trimmed);
        if (SingleFileExtensions.Contains(extension)) trimmed = trimmed[..^extension.Length];
        return string.Join(' ', Regex.Split(trimmed.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length > 0));
    }

    private static HashSet<string> Tokenize(string value) =>
        Regex.Split(value.ToLowerInvariant(), "[^a-z0-9]+").Where(t => t.Length > 0).ToHashSet();
    private async Task<bool> TryImportAsync(DownloadQueueItem item, string? contentPath, CancellationToken ct) {
        try { await ImportAsync(item, contentPath, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
            // One unimportable download must not take the pass with it. Everything above
            // this (progress, claimed hashes, the other items' statuses) is only written
            // by the single SaveChangesAsync below, so letting this escape would discard
            // the whole poll and then do it again every fifteen seconds, for as long as
            // the offending torrent sits in the queue.
            logger.LogError(ex, "Could not import torrent '{Title}'", item.Title);
            item.Status = QueueStatus.Failed;
            item.SetRawError(ex.Message);
        }
        return db.Entry(item).State != EntityState.Detached;
    }

    private static string? StoredContentPath(ReleaseInfo info, (string? From, string? To) pathMap) {
        if (info.ContentPath is null) return null;
        var mapped = PathRemapper.Map(info.ContentPath, pathMap.From, pathMap.To);
        return Directory.Exists(mapped) || File.Exists(mapped) ? mapped : null;
    }

    private async Task ImportAsync(DownloadQueueItem item, string? contentPath, CancellationToken ct) {
        TorrentImportService.BeginAutomaticImport(item.Id);
        try { await ImportRegisteredAsync(item, contentPath, ct); } finally { TorrentImportService.EndAutomaticImport(item.Id); }
    }

    private async Task ImportRegisteredAsync(DownloadQueueItem item, string? contentPath, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var importDb = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var importer = scope.ServiceProvider.GetRequiredService<TorrentImportService>();
        var series = await importDb.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == item.SeriesId, ct);
        if (series is null) {
            // Deleted since the poll read it: the row went with it.
            db.Entry(item).State = EntityState.Detached;
            return;
        }
        var plan = await importer.PlanAsync(item, series, contentPath, ct);
        if (plan.ErrorKey is not null) {
            item.Status = QueueStatus.Failed;
            item.SetError(plan.ErrorKey, plan.ErrorArgs);
            return;
        }
        var decision = await importer.DecideUnattendedAsync(item, series, contentPath!, plan, ct);
        if (decision.Guard is { } failure) {
            logger.LogInformation("Upgrade torrent '{Title}' held back for review: {File} is {Reason}", item.Title, failure.File, failure.Reason);
            return;
        }
        var skipFiles = decision.SkipFiles;
        if (decision.Park) {
            item.Status = QueueStatus.AwaitingImport;
            item.ClearError();
            item.PagesDone = item.PagesTotal;
            logger.LogInformation(
                "Torrent '{Title}' is waiting for an import decision: it covers {Files} file(s) " + "'{Series}' already has and brings {New} new chapter(s)",
                item.Title, plan.ReplacedFileCount, series.Title, plan.NewChapterCount);
            return;
        }
        var statusBefore = item.Status;
        if (!await ClaimAsync(item, ct)) return;
        // The plan just built, handed over rather than left to be rebuilt: PlanAsync reads the page
        // names out of every volume archive in the download, and the answer cannot have changed
        // between the conflict check above and this line.
        TorrentImportOutcome outcome;
        try { outcome = await importer.ImportAsync(item, series, contentPath, TorrentImportMode.Replace, ct, plan, skipFiles); } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogError(ex, "Could not import torrent '{Title}'", item.Title);
            item.Status = QueueStatus.Failed;
            item.SetRawError(ex.Message);
            await SettleClaimedAsync(item);
            return;
        }
        if (outcome.ErrorKey == TorrentImportService.NoLongerImportingKey) {
            // Settled by something else while this waited on the series lock; that outcome stands.
            db.Entry(item).State = EntityState.Detached;
            return;
        }
        if (outcome.ErrorKey == TorrentImportService.SeriesChangedKey) {
            // Deleted: the row went with the series and the write finds nothing. Moved: the next poll loads the
            // series afresh.
            item.Status = statusBefore;
            await SettleClaimedAsync(item);
            return;
        }
        if (outcome.ErrorKey == TorrentImportService.SeriesArchivedKey) {
            // The archive already cancelled this row. Cancelled is not announced and blames no release.
            item.Status = QueueStatus.Cancelled;
            return;
        }
        if (!outcome.Applied) {
            item.Status = QueueStatus.Failed;
            if (outcome.ErrorKey is not null) item.SetError(outcome.ErrorKey, outcome.ErrorArgs, outcome.Error);
            else item.SetRawError(outcome.Error);
            await SettleClaimedAsync(item);
            return;
        }
        item.Status = QueueStatus.Completed;
        item.CompletedAt = DateTime.UtcNow;
        item.PagesDone = item.PagesTotal;
        await importer.TryMarkForClientRemovalAsync(item, outcome, settledByUser: false);
        if (!await SettleClaimedAsync(item)) return;
        if (item.ClientRemovalPendingAt is not null) pollState?.RemovalMarked();
        await BroadcastAsync(item);
        // Torrent files keep their release name until now: the rename's in-flight check reads the row.
        await ApplyNamingAsync(item, outcome.ImportedPaths, outcome.Imported > 0, ct);
        if (outcome.Imported > 0 || outcome.Linked > 0 || outcome.Deleted > 0)
            await events.ChapterImported(series.Id, 0, series.RootFolderId);
    }

    private async Task<bool> SettleClaimedAsync(DownloadQueueItem item) {
        var ct = CancellationToken.None;
        var written = await db.DownloadQueue.Where(q => q.Id == item.Id && q.Status == QueueStatus.Importing)
            .ExecuteUpdateAsync(
        s => s.SetProperty(q => q.Status, item.Status).SetProperty(q => q.CompletedAt, item.CompletedAt).SetProperty(q => q.PagesTotal, item.PagesTotal).SetProperty(q => q.PagesDone, item.PagesDone).SetProperty(q => q.ErrorKey, item.ErrorKey).SetProperty(q => q.ErrorParamsJson, item.ErrorParamsJson).SetProperty(q => q.ErrorMessage, item.ErrorMessage).SetProperty(q => q.ReleaseInfoJson, item.ReleaseInfoJson).SetProperty(q => q.UpgradeInfoJson, item.UpgradeInfoJson).SetProperty(q => q.LastProgressAt, item.LastProgressAt).SetProperty(q => q.LastPeerSeenAt, item.LastPeerSeenAt).SetProperty(q => q.ClientRemovalPendingAt, item.ClientRemovalPendingAt).SetProperty(q => q.ClientRemovalMode, item.ClientRemovalMode).SetProperty(q => q.ClientRemovalDeleteData, item.ClientRemovalDeleteData).SetProperty(q => q.ClientRemovalClient, item.ClientRemovalClient),
        ct);
        if (written == 0) {
            logger.LogInformation("Torrent '{Title}' was imported or attempted, but its queue item was changed meanwhile; leaving it as it is",
                item.Title);
            db.Entry(item).State = EntityState.Detached;
            return false;
        }
        var entry = db.Entry(item);
        entry.OriginalValues.SetValues(entry.CurrentValues);
        entry.State = EntityState.Unchanged;
        return true;
    }

    private async Task ReleaseOrphanedImportsAsync(List<DownloadQueueItem> pending, CancellationToken ct) {
        foreach (var item in pending.Where(q => q.Status == QueueStatus.Importing))
            if (await TorrentImportService.UnderImportGateAsync(
        async () => !TorrentImportService.IsImportRunning(item.Id) && await db.DownloadQueue.Where(q => q.Id == item.Id && q.Status == QueueStatus.Importing).ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.AwaitingImport), ct) > 0,
        ct)) {
                db.Entry(item).Property(q => q.Status).OriginalValue = QueueStatus.AwaitingImport;
                item.Status = QueueStatus.AwaitingImport;
                await BroadcastAsync(item);
            }
    }

    private async Task<bool> ClaimAsync(DownloadQueueItem item, CancellationToken ct) {
        var read = db.Entry(item).Property(q => q.Status).OriginalValue;
        var claimed = await TorrentImportService.UnderImportGateAsync(() => db.DownloadQueue.Where(q => q.Id == item.Id && q.Status == read)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Importing), ct), ct);
        if (claimed == 0) {
            logger.LogInformation("Not importing torrent '{Title}': its queue item was removed or changed meanwhile", item.Title);
            db.Entry(item).State = EntityState.Detached;
            return false;
        }
        // The tracked copy has to agree with the row, or putting the old status back would read as no change.
        db.Entry(item).Property(q => q.Status).OriginalValue = QueueStatus.Importing;
        item.Status = QueueStatus.Importing;
        return true;
    }

    private async Task SaveAsync(CancellationToken ct, IReadOnlyList<DownloadQueueItem>? decline = null) {
        while (true) {
            var written = new List<(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<DownloadQueueItem> Entry, QueueStatus Read)>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            try {
                foreach (var entry in db.ChangeTracker.Entries<DownloadQueueItem>()
                             .Where(e => e.State == EntityState.Modified && e.Property(q => q.Status).IsModified)
                             .ToList()) {
                    var (id, read, to) = (entry.Entity.Id, entry.Property(q => q.Status).OriginalValue, entry.Entity.Status);
                    if (await db.DownloadQueue.Where(q => q.Id == id && q.Status == read)
                            .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, to), ct) == 0) {
                        logger.LogInformation("Queue item {Id} was removed or changed during the poll; leaving it as it is", id);
                        entry.State = EntityState.Detached;
                        continue;
                    }
                    entry.Property(q => q.Status).OriginalValue = to;
                    written.Add((entry, read));
                }
                // Progress, clocks and paths are no reason to write over a row the user cancelled or deleted.
                var others = db.ChangeTracker.Entries<DownloadQueueItem>()
                    .Where(e => e.State == EntityState.Modified && !e.Property(q => q.Status).IsModified)
                    .ToList();
                if (others.Count > 0) {
                    var ids = others.Select(e => e.Entity.Id).ToList();
                    var now = await db.DownloadQueue.IgnoreQueryFilters().Where(q => ids.Contains(q.Id)).Select(q => new { q.Id, q.Status }).ToDictionaryAsync(q => q.Id, q => q.Status, ct);
                    foreach (var entry in others.Where(e => !now.TryGetValue(e.Entity.Id, out var status) || status != e.Property(q => q.Status).OriginalValue)) {
                        logger.LogInformation("Queue item {Id} was removed or changed during the poll; leaving it as it is", entry.Entity.Id);
                        entry.State = EntityState.Detached;
                    }
                }
                foreach (var item in (decline ?? []).Where(i => db.Entry(i).State != EntityState.Detached))
                    await TorrentUpgradeService.DeclineAsync(db, item.SeriesId, item.ReleaseInfoJson, null, DateTime.UtcNow, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            } catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is DownloadQueueItem)) {
                // Rolled back with the transaction: the statuses are written again on the next try.
                foreach (var (entry, read) in written.Where(w => w.Entry.State != EntityState.Detached))
                    entry.Property(q => q.Status).OriginalValue = read;
                // Declined again on the next try, for the rows still here.
                foreach (var proposal in db.ChangeTracker.Entries<TorrentProposal>().Where(e => e.State is EntityState.Added or EntityState.Modified).ToList())
                    if (proposal.State == EntityState.Modified) {
                        proposal.CurrentValues.SetValues(proposal.OriginalValues);
                        proposal.State = EntityState.Unchanged;
                    } else proposal.State = EntityState.Detached;
                foreach (var entry in ex.Entries) {
                    logger.LogDebug("Queue item {Id} was removed during the poll; dropping its changes",
                        ((DownloadQueueItem)entry.Entity).Id);
                    entry.State = EntityState.Detached;
                }
            }
        }
    }

    private static ReleaseInfo? ReleaseInfoOf(DownloadQueueItem item) =>
        item.ReleaseInfoJson is null ? null : JsonSerializer.Deserialize<ReleaseInfo>(item.ReleaseInfoJson);
}
