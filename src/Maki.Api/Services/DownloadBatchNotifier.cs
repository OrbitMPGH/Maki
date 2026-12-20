namespace Maki.Api.Services;

public sealed class DownloadBatchNotifier : IDisposable {
    const int MinBatchSize = 2;
    static readonly TimeSpan StaleAfter = Hours(1);
    static readonly TimeSpan SweepInterval = Mins(5);
    readonly NotificationService _notifications;
    readonly InboxService _inbox;
    readonly IMessageCatalog _localizer;
    readonly IUserLocaleResolver _locales;
    readonly TimeProvider _time;
    readonly ILogger<DownloadBatchNotifier> _logger;
    readonly IDownloadQueueLiveness? _liveness;
    readonly Lock _lock = new();

    readonly Dictionary<(int SeriesId, bool Upgrade), Batch> _batches = [];
    readonly ITimer _sweeper;
    public DownloadBatchNotifier(
        NotificationService notifications, InboxService inbox, IMessageCatalog localizer, IUserLocaleResolver locales,
        TimeProvider time, ILogger<DownloadBatchNotifier> logger, IDownloadQueueLiveness? liveness = null) {
        _notifications = notifications;
        _inbox = inbox;
        _localizer = localizer;
        _locales = locales;
        _time = time;
        _logger = logger;
        _liveness = liveness;
        _sweeper = time.CreateTimer(_ => _ = SweepStaleAsync(), null, SweepInterval, SweepInterval);
    }

    public async Task QueuedAsync(
        int seriesId, string seriesTitle, IReadOnlyCollection<int> queueItemIds, DownloadOrigin origin = DownloadOrigin.Unknown,
        bool announce = true) {
        if (queueItemIds.Count == 0) return;

        var key = (seriesId, origin == DownloadOrigin.Upgrade);
        Batch? quiet = null;
        int[] quietPending = [];
        lock (_lock)
            if (_batches.TryGetValue(key, out var existing) && existing.LastReport <= _time.GetUtcNow() - StaleAfter) {
                quiet = existing;
                quietPending = [.. existing.Pending];
            }
        var alive = quiet is null || _liveness is null || quietPending.Length == 0
            ? null
            : await _liveness.StillActiveAsync(quietPending);
        bool opened;
        Batch? rotated = null;
        lock (_lock) {
            if (quiet is not null && ReferenceEquals(_batches.GetValueOrDefault(key), quiet) &&
                quiet.LastReport <= _time.GetUtcNow() - StaleAfter)
                if (alive is { Count: > 0 }) quiet.LastReport = _time.GetUtcNow();
                else {
                    _batches.Remove(key);
                    rotated = quiet;
                }
            if (!_batches.TryGetValue(key, out var batch)) {
                if (queueItemIds.Count < MinBatchSize) return;
                batch = new Batch { Title = seriesTitle, Origin = origin, LastReport = _time.GetUtcNow() };
                _batches[key] = batch;
                opened = true;
            } else opened = false;
            batch.Pending.UnionWith(queueItemIds);
            batch.Queued += queueItemIds.Count;
            batch.LastActivity = _time.GetUtcNow();
        }
        if (rotated is not null) {
            _logger.LogWarning(
                "Download batch for series {SeriesId} went quiet with {Pending} item(s) unfinished; closing it",
                seriesId, rotated.Pending.Count);
            await SummarizeAsync(seriesId, rotated);
        }

        if (!opened || !announce || origin is DownloadOrigin.Upgrade or DownloadOrigin.SmartDownload) return;
        var locale = await _locales.DefaultAsync();
        _notifications.Dispatch(
        NotificationEventType.ChapterDownloaded,
        new NotificationMessage(
            NotificationEventType.ChapterDownloaded, Title: _localizer.GetFor(locale, "notify.downloads.queued.title"),
            Body: _localizer.GetFor(locale, "notify.downloads.queued.body", new { series = seriesTitle, count = queueItemIds.Count, }),
            SeriesTitle: seriesTitle, SeriesId: seriesId));
    }

    public Task<bool> CompletedAsync(int seriesId, int queueItemId) => ReportAsync(seriesId, queueItemId, errorKey: null);
    public Task<bool> FailedAsync(int seriesId, int queueItemId, string errorKey) => ReportAsync(seriesId, queueItemId, errorKey);
    public async Task DiscardAsync(int seriesId, int queueItemId) {
        Batch? finished;
        lock (_lock) {
            if (!Owner(seriesId, queueItemId, out var key, out var batch)) return;
            batch.Pending.Remove(queueItemId);
            batch.Cancelled++;
            batch.LastActivity = batch.LastReport = _time.GetUtcNow();
            finished = Close(key, batch);
        }
        if (finished is not null) await SummarizeAsync(seriesId, finished);
    }

    async Task<bool> ReportAsync(int seriesId, int queueItemId, string? errorKey) {
        Batch? finished;
        lock (_lock) {
            if (!Owner(seriesId, queueItemId, out var key, out var batch)) return false;
            batch.Pending.Remove(queueItemId);
            if (errorKey is null) batch.Completed++;
            else {
                batch.Failed++;
                batch.FirstError ??= errorKey;
            }
            batch.LastActivity = batch.LastReport = _time.GetUtcNow();
            finished = Close(key, batch);
        }
        if (finished is not null) await SummarizeAsync(seriesId, finished);
        return true;
    }

    bool Owner(int seriesId, int queueItemId, out (int SeriesId, bool Upgrade) key, out Batch batch) {
        foreach (var upgrade in (bool[])[false, true]) {
            key = (seriesId, upgrade);
            if (_batches.TryGetValue(key, out batch!) && batch.Pending.Contains(queueItemId)) return true;
        }
        key = default;
        batch = null!;
        return false;
    }

    Batch? Close((int SeriesId, bool Upgrade) key, Batch batch) {
        if (batch.Pending.Count > 0) return null;
        _batches.Remove(key);
        return batch;
    }

    internal async Task SweepStaleAsync() {
        List<((int SeriesId, bool Upgrade) Key, Batch Batch, int[] Pending)> quiet;
        lock (_lock) {
            var cutoff = _time.GetUtcNow() - StaleAfter;
            quiet = _batches.Where(kv => kv.Value.LastActivity <= cutoff)
                .Select(kv => (kv.Key, kv.Value, kv.Value.Pending.ToArray())).ToList();
        }
        foreach (var (key, batch, pending) in quiet) {
            var seriesId = key.SeriesId;
            var alive = _liveness is null ? new HashSet<int>() : await _liveness.StillActiveAsync(pending);
            lock (_lock) {
                if (!ReferenceEquals(_batches.GetValueOrDefault(key), batch)) continue;
                if (alive.Count > 0) {
                    batch.LastActivity = batch.LastReport = _time.GetUtcNow();
                    continue;
                }
                _batches.Remove(key);
            }
            _logger.LogWarning(
                "Download batch for series {SeriesId} went quiet with {Pending} item(s) unfinished; closing it",
                seriesId, batch.Pending.Count);
            await SummarizeAsync(seriesId, batch);
        }
    }

    async Task SummarizeAsync(int seriesId, Batch batch) {
        var unfinished = batch.Pending.Count;
        var automatic = batch.Origin is
            DownloadOrigin.SmartDownload or DownloadOrigin.MonitorRefresh or DownloadOrigin.RequestApproval or
            DownloadOrigin.Upgrade;

        var locale = await _locales.DefaultAsync();
        if (batch.Origin == DownloadOrigin.Upgrade) {
            SummarizeUpgrades(seriesId, batch, unfinished);
            return;
        }
        if (batch.Failed == 0 && unfinished == 0) {
            _notifications.Dispatch(
        NotificationEventType.ChapterDownloaded,
        new NotificationMessage(
                NotificationEventType.ChapterDownloaded, Title: _localizer.GetFor(locale, "notify.downloads.complete.title"),
                Body: _localizer.GetFor(locale, "notify.downloads.complete.body", new { series = batch.Title, count = batch.Completed, queued = batch.Queued, }),
                SeriesTitle: batch.Title, SeriesId: seriesId));
            if (automatic)
                _inbox.RaiseForSeries(InboxEventType.ChapterDownloaded, new InboxMessage(
                    Key: "inbox.chapters.downloaded", Params: InboxMessage.Args(new { count = batch.Completed }),
                    SeriesId: seriesId, Url: $"/series/{seriesId}"), seriesId);
            return;
        }

        var body = _localizer.GetFor(
        locale, "notify.downloads.finishedWithErrors.body",
        new { series = batch.Title, completed = batch.Completed, failed = batch.Failed, cancelled = batch.Cancelled, unfinished, queued = batch.Queued, hasError = batch.FirstError is { Length: > 0 } ? "yes" : "no", error = batch.FirstError is { } firstError ? _localizer.GetFor(locale, firstError) : ""});

        var level = batch.Completed > 0 ? NotificationLevel.Warning : NotificationLevel.Error;
        _notifications.Dispatch(NotificationEventType.DownloadFailed, new NotificationMessage(
            NotificationEventType.DownloadFailed, Title: _localizer.GetFor(locale, "notify.downloads.finishedWithErrors.title"),
            Body: body, Level: level, SeriesTitle: batch.Title, SeriesId: seriesId));
        if (automatic) {

            _inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
        Key: "inbox.downloads.finishedWithErrors",
        Params: InboxMessage.Args(new { completed = batch.Completed, failed = batch.Failed, cancelled = batch.Cancelled, unfinished, queued = batch.Queued, hasError = batch.FirstError is { Length: > 0 } ? "yes" : "no", error = batch.FirstError}),
        Level: level, SeriesId: seriesId, Url: $"/series/{seriesId}"), seriesId);
        }
    }

    void SummarizeUpgrades(int seriesId, Batch batch, int unfinished) {
        if (batch.Failed == 0 && unfinished == 0) {
            if (batch.Completed > 0)
                _inbox.RaiseForSeries(InboxEventType.ChapterUpgraded, new InboxMessage(
                    Key: "inbox.upgrade.batch", Params: InboxMessage.Args(new { count = batch.Completed }), SeriesId: seriesId,
                    Url: $"/series/{seriesId}"), seriesId);
            return;
        }
        _inbox.RaiseForSeries(
        InboxEventType.DownloadFailed,
        new InboxMessage(
            Key: "inbox.downloads.finishedWithErrors",
            Params: InboxMessage.Args(new { completed = batch.Completed, failed = batch.Failed, cancelled = batch.Cancelled, unfinished, queued = batch.Queued, hasError = batch.FirstError is { Length: > 0 } ? "yes" : "no", error = batch.FirstError}),
            Level: batch.Completed > 0 ? NotificationLevel.Warning : NotificationLevel.Error, SeriesId: seriesId,
            Url: $"/series/{seriesId}"),
        seriesId);
    }

    public void Dispose() => _sweeper.Dispose();
    class Batch {
        public required string Title { get; init; }
        public DownloadOrigin Origin { get; init; }
        public HashSet<int> Pending { get; } = [];
        public int Queued { get; set; }
        public int Completed { get; set; }
        public int Failed { get; set; }
        public int Cancelled { get; set; }
        public string? FirstError { get; set; }
        public DateTimeOffset LastActivity { get; set; }
        public DateTimeOffset LastReport { get; set; }
    }
}
