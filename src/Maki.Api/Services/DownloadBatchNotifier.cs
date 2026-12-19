using Maki.Core.Entities;
using Maki.Api.Localization;
using Maki.Core.Inbox;
using Maki.Core.Notifications;

namespace Maki.Api.Services;

public sealed class DownloadBatchNotifier : IDisposable
{
    private const int MinBatchSize = 2;

    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    private readonly NotificationService _notifications;
    private readonly InboxService _inbox;
    private readonly IMessageCatalog _localizer;
    private readonly IUserLocaleResolver _locales;
    private readonly TimeProvider _time;
    private readonly ILogger<DownloadBatchNotifier> _logger;
    private readonly IDownloadQueueLiveness? _liveness;
    private readonly Lock _lock = new();

    // Keyed by series and by whether the batch is an upgrade run: the two summarize differently
    // (upgrades never reach chat), so one series can have both open at once.
    private readonly Dictionary<(int SeriesId, bool Upgrade), Batch> _batches = [];
    private readonly ITimer _sweeper;

    public DownloadBatchNotifier(
        NotificationService notifications,
        InboxService inbox,
        IMessageCatalog localizer,
        IUserLocaleResolver locales,
        TimeProvider time,
        ILogger<DownloadBatchNotifier> logger,
        IDownloadQueueLiveness? liveness = null)
    {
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
        int seriesId,
        string seriesTitle,
        IReadOnlyCollection<int> queueItemIds,
        DownloadOrigin origin = DownloadOrigin.Unknown,
        bool announce = true)
    {
        if (queueItemIds.Count == 0) return;

        // Joining refreshes LastActivity, so a series that keeps queueing (Smart, every few minutes)
        // would keep a batch whose pending ids stopped reporting open forever, its summary never sent,
        // and the sweep never looks at it. Once nothing in it has reported for StaleAfter, close it
        // and start over, but only on the sweep's own terms: a batch whose items are still waiting
        // in the queue is alive, and closing it hands every one of them back to per-chapter pings.
        var key = (seriesId, origin == DownloadOrigin.Upgrade);
        Batch? quiet = null;
        int[] quietPending = [];
        lock (_lock)
        {
            if (_batches.TryGetValue(key, out var existing) && existing.LastReport <= _time.GetUtcNow() - StaleAfter)
            {
                quiet = existing;
                quietPending = [.. existing.Pending];
            }
        }

        var alive = quiet is null || _liveness is null || quietPending.Length == 0
            ? null
            : await _liveness.StillActiveAsync(quietPending);

        bool opened;
        Batch? rotated = null;
        lock (_lock)
        {
            if (quiet is not null && ReferenceEquals(_batches.GetValueOrDefault(key), quiet) &&
                quiet.LastReport <= _time.GetUtcNow() - StaleAfter)
            {
                if (alive is { Count: > 0 }) quiet.LastReport = _time.GetUtcNow();
                else
                {
                    _batches.Remove(key);
                    rotated = quiet;
                }
            }

            if (!_batches.TryGetValue(key, out var batch))
            {
                if (queueItemIds.Count < MinBatchSize) return;

                batch = new Batch { Title = seriesTitle, Origin = origin, LastReport = _time.GetUtcNow() };
                _batches[key] = batch;
                opened = true;
            }
            else opened = false;

            batch.Pending.UnionWith(queueItemIds);
            batch.Queued += queueItemIds.Count;
            batch.LastActivity = _time.GetUtcNow();
        }

        if (rotated is not null)
        {
            _logger.LogWarning(
                "Download batch for series {SeriesId} went quiet with {Pending} item(s) unfinished; closing it",
                seriesId, rotated.Pending.Count);
            await SummarizeAsync(seriesId, rotated);
        }

        // Smart follows the reader, who is usually in the reader when it tops up, so a "queued" ping
        // only lands beside the summary for the same chapters. The summary says it all.
        if (!opened || !announce || origin is DownloadOrigin.Upgrade or DownloadOrigin.SmartDownload) return;

        var locale = await _locales.DefaultAsync();
        _notifications.Dispatch(NotificationEventType.ChapterDownloaded, new NotificationMessage(
            NotificationEventType.ChapterDownloaded,
            Title: _localizer.GetFor(locale, "notify.downloads.queued.title"),
            Body: _localizer.GetFor(locale, "notify.downloads.queued.body", new
            {
                series = seriesTitle,
                count = queueItemIds.Count,
            }),
            SeriesTitle: seriesTitle,
            SeriesId: seriesId));
    }

    public Task<bool> CompletedAsync(int seriesId, int queueItemId) => ReportAsync(seriesId, queueItemId, errorKey: null);

    public Task<bool> FailedAsync(int seriesId, int queueItemId, string errorKey) =>
        ReportAsync(seriesId, queueItemId, errorKey);

    public async Task DiscardAsync(int seriesId, int queueItemId)
    {
        Batch? finished;
        lock (_lock)
        {
            if (!Owner(seriesId, queueItemId, out var key, out var batch)) return;

            batch.Pending.Remove(queueItemId);
            batch.Cancelled++;
            batch.LastActivity = batch.LastReport = _time.GetUtcNow();
            finished = Close(key, batch);
        }

        if (finished is not null) await SummarizeAsync(seriesId, finished);
    }

    private async Task<bool> ReportAsync(int seriesId, int queueItemId, string? errorKey)
    {
        Batch? finished;
        lock (_lock)
        {
            if (!Owner(seriesId, queueItemId, out var key, out var batch)) return false;

            batch.Pending.Remove(queueItemId);
            if (errorKey is null) batch.Completed++;
            else
            {
                batch.Failed++;
                batch.FirstError ??= errorKey;
            }

            batch.LastActivity = batch.LastReport = _time.GetUtcNow();
            finished = Close(key, batch);
        }

        if (finished is not null) await SummarizeAsync(seriesId, finished);

        return true;
    }

    private bool Owner(int seriesId, int queueItemId, out (int SeriesId, bool Upgrade) key, out Batch batch)
    {
        foreach (var upgrade in (bool[])[false, true])
        {
            key = (seriesId, upgrade);
            if (_batches.TryGetValue(key, out batch!) && batch.Pending.Contains(queueItemId)) return true;
        }

        key = default;
        batch = null!;
        return false;
    }

    private Batch? Close((int SeriesId, bool Upgrade) key, Batch batch)
    {
        if (batch.Pending.Count > 0) return null;

        _batches.Remove(key);
        return batch;
    }

    internal async Task SweepStaleAsync()
    {
        List<((int SeriesId, bool Upgrade) Key, Batch Batch, int[] Pending)> quiet;
        lock (_lock)
        {
            var cutoff = _time.GetUtcNow() - StaleAfter;
            quiet = _batches
                .Where(kv => kv.Value.LastActivity <= cutoff)
                .Select(kv => (kv.Key, kv.Value, kv.Value.Pending.ToArray())).ToList();
        }

        foreach (var (key, batch, pending) in quiet)
        {
            var seriesId = key.SeriesId;
            var alive = _liveness is null ? new HashSet<int>() : await _liveness.StillActiveAsync(pending);

            lock (_lock)
            {
                if (!ReferenceEquals(_batches.GetValueOrDefault(key), batch)) continue;

                if (alive.Count > 0)
                {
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

    private async Task SummarizeAsync(int seriesId, Batch batch)
    {
        var unfinished = batch.Pending.Count;
        var automatic = batch.Origin is
            DownloadOrigin.SmartDownload or DownloadOrigin.MonitorRefresh or DownloadOrigin.RequestApproval or
            DownloadOrigin.Upgrade;

        // Discord and webhooks go to a channel, not to a person, so there is nobody whose language
        // to consult: they render once in the instance's own. The inbox copies below stay unrendered
        // and are worded per reader instead.
        var locale = await _locales.DefaultAsync();

        if (batch.Origin == DownloadOrigin.Upgrade)
        {
            SummarizeUpgrades(seriesId, batch, unfinished);
            return;
        }

        if (batch.Failed == 0 && unfinished == 0)
        {
            _notifications.Dispatch(NotificationEventType.ChapterDownloaded, new NotificationMessage(
                NotificationEventType.ChapterDownloaded,
                Title: _localizer.GetFor(locale, "notify.downloads.complete.title"),
                Body: _localizer.GetFor(locale, "notify.downloads.complete.body", new
                {
                    series = batch.Title,
                    count = batch.Completed,
                    queued = batch.Queued,
                }),
                SeriesTitle: batch.Title,
                SeriesId: seriesId));

            if (automatic)
            {
                _inbox.RaiseForSeries(InboxEventType.ChapterDownloaded, new InboxMessage(
                    Key: "inbox.chapters.downloaded",
                    Params: InboxMessage.Args(new { count = batch.Completed }),
                    SeriesId: seriesId,
                    Url: $"/series/{seriesId}"), seriesId);
            }

            return;
        }

        // One message with every count in it, rather than a comma list assembled here, for the
        // reason the inbox copy below already gives: a list built in this order is one no other
        // language can reorder, and each count drops itself with `=0 {}`.
        var body = _localizer.GetFor(locale, "notify.downloads.finishedWithErrors.body", new
        {
            series = batch.Title,
            completed = batch.Completed,
            failed = batch.Failed,
            cancelled = batch.Cancelled,
            unfinished,
            queued = batch.Queued,
            hasError = batch.FirstError is { Length: > 0 } ? "yes" : "no",
            error = batch.FirstError is { } firstError ? _localizer.GetFor(locale, firstError) : string.Empty,
        });

        // Routed to the failure toggle: a run that lost chapters is what that toggle is for, and it
        // replaces the per-chapter failure pings the processor would otherwise have sent.
        var level = batch.Completed > 0 ? NotificationLevel.Warning : NotificationLevel.Error;
        _notifications.Dispatch(NotificationEventType.DownloadFailed, new NotificationMessage(
            NotificationEventType.DownloadFailed,
            Title: _localizer.GetFor(locale, "notify.downloads.finishedWithErrors.title"),
            Body: body,
            Level: level,
            SeriesTitle: batch.Title,
            SeriesId: seriesId));

        if (automatic)
        {
            // Every count is a parameter and the message omits the zeroes itself with `=0 {}`,
            // rather than this assembling a comma list that no other language can reorder.
            _inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
                Key: "inbox.downloads.finishedWithErrors",
                Params: InboxMessage.Args(new
                {
                    completed = batch.Completed,
                    failed = batch.Failed,
                    cancelled = batch.Cancelled,
                    unfinished,
                    queued = batch.Queued,
                    hasError = batch.FirstError is { Length: > 0 } ? "yes" : "no",
                    error = batch.FirstError,
                }),
                Level: level,
                SeriesId: seriesId,
                Url: $"/series/{seriesId}"), seriesId);
        }
    }

    private void SummarizeUpgrades(int seriesId, Batch batch, int unfinished)
    {
        if (batch.Failed == 0 && unfinished == 0)
        {
            if (batch.Completed > 0)
            {
                _inbox.RaiseForSeries(InboxEventType.ChapterUpgraded, new InboxMessage(
                    Key: "inbox.upgrade.batch",
                    Params: InboxMessage.Args(new { count = batch.Completed }),
                    SeriesId: seriesId,
                    Url: $"/series/{seriesId}"), seriesId);
            }

            return;
        }

        _inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
            Key: "inbox.downloads.finishedWithErrors",
            Params: InboxMessage.Args(new
            {
                completed = batch.Completed,
                failed = batch.Failed,
                cancelled = batch.Cancelled,
                unfinished,
                queued = batch.Queued,
                hasError = batch.FirstError is { Length: > 0 } ? "yes" : "no",
                error = batch.FirstError,
            }),
            Level: batch.Completed > 0 ? NotificationLevel.Warning : NotificationLevel.Error,
            SeriesId: seriesId,
            Url: $"/series/{seriesId}"), seriesId);
    }

    public void Dispose() => _sweeper.Dispose();

    private sealed class Batch
    {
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
