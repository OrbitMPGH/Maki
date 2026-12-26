using Maki.Core.Entities;
using Maki.Api.Localization;
using Maki.Core.Inbox;
using Maki.Core.Notifications;

namespace Maki.Api.Services;

/// <summary>
/// Collapses a burst of chapter downloads for one series into two notifications instead of one
/// per chapter: a "queued" ping carrying the count, and a summary once every item in the batch has
/// settled (including how many failed). Adding a series with 200 chapters otherwise sent 200 pings.
/// <para>
/// A batch is opened by whoever enqueues (<see cref="Queued"/>) and owns the queue item ids it was
/// given; <see cref="ChapterDownloadProcessor"/> reports each item's terminal outcome back and
/// suppresses its own per-chapter notification when the batch claims the item. Anything outside a
/// batch — a single manual chapter search, a retry of an item whose batch already closed — still
/// notifies per chapter, which is why a batch needs at least <see cref="MinBatchSize"/> items.
/// </para>
/// <para>
/// State is in-memory and per-process: a restart mid-batch loses the summary (the download itself
/// is recovered by <c>DownloadWorkerHostedService</c>). <see cref="SweepStaleAsync"/> closes batches
/// that stopped reporting so a leaked one can't silence a series' notifications forever.
/// </para>
/// </summary>
public sealed class DownloadBatchNotifier : IDisposable
{
    /// <summary>Below this, notify per chapter as before — one chapter needs no summary.</summary>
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

    /// <summary>
    /// Opens a batch over the queue items just enqueued for a series, announcing the count. If a
    /// batch of the same kind is already open for the series the items join it silently, since a second
    /// "queued" ping for the same download run is noise, and the summary counts everything either way.
    /// </summary>
    /// <param name="origin">
    /// What queued these. Recorded on the batch so the summary knows whether an in-app notification
    /// is warranted: an automatic download is news, one somebody clicked is not. A batch that is
    /// joined by items of another non-upgrade origin keeps the origin it opened with. Upgrades are
    /// never mixed in with downloads, because the two are summarized and routed differently.
    /// </param>
    /// <param name="announce">
    /// False when the caller already sent its own "queued" message (see
    /// <c>RefreshMonitoredSeriesJob</c>, which announces new chapters under
    /// <see cref="NotificationEventType.NewChapterAvailable"/>).
    /// </param>
    /// <param name="chaptersIn">How many chapters an item stands for, for a volume taken in place of several; one otherwise.</param>
    public async Task QueuedAsync(
        int seriesId,
        string seriesTitle,
        IReadOnlyCollection<int> queueItemIds,
        DownloadOrigin origin = DownloadOrigin.Unknown,
        bool announce = true,
        IReadOnlyDictionary<int, int>? chaptersIn = null)
    {
        if (queueItemIds.Count == 0)
        {
            return;
        }

        var chapters = queueItemIds.Sum(id => chaptersIn?.GetValueOrDefault(id, 1) ?? 1);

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
                quietPending = [.. existing.Pending.Keys];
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
                if (alive is { Count: > 0 })
                {
                    quiet.LastReport = _time.GetUtcNow();
                }
                else
                {
                    _batches.Remove(key);
                    rotated = quiet;
                }
            }

            if (!_batches.TryGetValue(key, out var batch))
            {
                if (chapters < MinBatchSize)
                {
                    return;
                }

                batch = new Batch { Title = seriesTitle, Origin = origin, LastReport = _time.GetUtcNow() };
                _batches[key] = batch;
                opened = true;
            }
            else
            {
                opened = false;
            }

            foreach (var id in queueItemIds)
            {
                batch.Pending[id] = chaptersIn?.GetValueOrDefault(id, 1) ?? 1;
            }

            batch.Queued += chapters;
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
        if (!opened || !announce || origin is DownloadOrigin.Upgrade or DownloadOrigin.SmartDownload)
        {
            return;
        }

        var locale = await _locales.DefaultAsync();
        _notifications.Dispatch(NotificationEventType.ChapterDownloaded, new NotificationMessage(
            NotificationEventType.ChapterDownloaded,
            Title: _localizer.GetFor(locale, "notify.downloads.queued.title"),
            Body: _localizer.GetFor(locale, "notify.downloads.queued.body", new
            {
                series = seriesTitle,
                count = chapters,
            }),
            SeriesTitle: seriesTitle,
            SeriesId: seriesId));
    }

    /// <summary>Records a finished download. True if a batch owns the item and the caller should stay quiet.</summary>
    public Task<bool> CompletedAsync(int seriesId, int queueItemId) => ReportAsync(seriesId, queueItemId, errorKey: null);

    /// <summary>
    /// Records a failed download. True if a batch owns the item and the caller should stay quiet.
    /// </summary>
    /// <param name="errorKey">
    /// A catalogue key, not a sentence: a batch keeps one reason for the whole series and it is
    /// rendered when the summary is written, not here.
    /// </param>
    public Task<bool> FailedAsync(int seriesId, int queueItemId, string errorKey) =>
        ReportAsync(seriesId, queueItemId, errorKey);

    /// <summary>
    /// Drops an item that will never report an outcome (cancelled or removed from the queue) so it
    /// can't hold its batch open. Closes and summarizes the batch if it was the last one pending.
    /// </summary>
    public async Task DiscardAsync(int seriesId, int queueItemId)
    {
        Batch? finished;
        lock (_lock)
        {
            if (!Owner(seriesId, queueItemId, out var key, out var batch))
            {
                return;
            }

            batch.Pending.Remove(queueItemId, out var chapters);
            batch.Cancelled += chapters;
            batch.LastActivity = batch.LastReport = _time.GetUtcNow();
            finished = Close(key, batch);
        }

        if (finished is not null)
        {
            await SummarizeAsync(seriesId, finished);
        }
    }

    /// <summary>Adds <paramref name="chapters"/> to what an item stands for, asked for since it was queued.</summary>
    public void Extend(int seriesId, int queueItemId, int chapters)
    {
        lock (_lock)
        {
            if (Owner(seriesId, queueItemId, out _, out var batch))
            {
                batch.Pending[queueItemId] += chapters;
                batch.Queued += chapters;
            }
        }
    }

    /// <summary>
    /// Takes <paramref name="chapters"/> off what an item stands for, because they were queued again as items of
    /// their own: the caller hands those to <see cref="QueuedAsync"/> next. Never closes the batch, which stays
    /// open for them.
    /// </summary>
    public void Withdraw(int seriesId, int queueItemId, int chapters)
    {
        lock (_lock)
        {
            if (!Owner(seriesId, queueItemId, out _, out var batch))
            {
                return;
            }

            var left = Math.Max(0, batch.Pending[queueItemId] - chapters);
            batch.Queued -= batch.Pending[queueItemId] - left;
            if (left == 0)
            {
                batch.Pending.Remove(queueItemId);
            }
            else
            {
                batch.Pending[queueItemId] = left;
            }
        }
    }

    private async Task<bool> ReportAsync(int seriesId, int queueItemId, string? errorKey)
    {
        Batch? finished;
        lock (_lock)
        {
            if (!Owner(seriesId, queueItemId, out var key, out var batch))
            {
                return false;
            }

            batch.Pending.Remove(queueItemId, out var chapters);
            if (errorKey is null)
            {
                batch.Completed += chapters;
            }
            else
            {
                batch.Failed += chapters;
                batch.FirstError ??= errorKey;
            }

            batch.LastActivity = batch.LastReport = _time.GetUtcNow();
            finished = Close(key, batch);
        }

        if (finished is not null)
        {
            await SummarizeAsync(seriesId, finished);
        }

        return true;
    }

    /// <summary>The open batch of <paramref name="seriesId"/> that is waiting on this item, if any. Caller must hold the lock.</summary>
    private bool Owner(int seriesId, int queueItemId, out (int SeriesId, bool Upgrade) key, out Batch batch)
    {
        foreach (var upgrade in (bool[])[false, true])
        {
            key = (seriesId, upgrade);
            if (_batches.TryGetValue(key, out batch!) && batch.Pending.ContainsKey(queueItemId))
            {
                return true;
            }
        }

        key = default;
        batch = null!;
        return false;
    }

    /// <summary>Removes the batch if nothing is left pending. Caller must hold the lock.</summary>
    private Batch? Close((int SeriesId, bool Upgrade) key, Batch batch)
    {
        if (batch.Pending.Count > 0)
        {
            return null;
        }

        _batches.Remove(key);
        return batch;
    }

    /// <summary>
    /// Closes batches that stopped reporting outcomes. Every terminal state reports immediately
    /// (a failure is reported when it fails, not when its retries run out), so an hour of silence
    /// from a batch whose items are all settled means it leaked.
    /// <para>
    /// Silence alone is not enough, though: the queue is FIFO across series, so a series queued
    /// behind a long backlog legitimately reports nothing for hours. Closing such a batch would
    /// hand every one of its chapters back to per-chapter notifications, the flood this class
    /// exists to stop. A quiet batch is therefore closed only once none of its pending ids is still
    /// active in the queue; while any is, the batch counts as alive and its clocks move on, which
    /// also keeps the rotation in <see cref="QueuedAsync"/> from cutting it.
    /// </para>
    /// </summary>
    internal async Task SweepStaleAsync()
    {
        List<((int SeriesId, bool Upgrade) Key, Batch Batch, int[] Pending)> quiet;
        lock (_lock)
        {
            var cutoff = _time.GetUtcNow() - StaleAfter;
            quiet = _batches
                .Where(kv => kv.Value.LastActivity <= cutoff)
                .Select(kv => (kv.Key, kv.Value, kv.Value.Pending.Keys.ToArray()))
                .ToList();
        }

        foreach (var (key, batch, pending) in quiet)
        {
            var seriesId = key.SeriesId;
            var alive = _liveness is null
                ? new HashSet<int>()
                : await _liveness.StillActiveAsync(pending);

            lock (_lock)
            {
                if (!ReferenceEquals(_batches.GetValueOrDefault(key), batch))
                {
                    continue;
                }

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
        var unfinished = batch.Pending.Values.Sum();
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
                    Key: InboxEventTypes.ChaptersDownloadedKey,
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

    /// <summary>
    /// Upgrades replace files the library already has, so they never reach chat channels or webhooks,
    /// whatever the outcome. The inbox still hears about replaced files and about failures; rejected
    /// candidates count as cancelled and are not news.
    /// </summary>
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

        /// <summary>What opened the batch. Decides whether the summary is inbox-worthy.</summary>
        public DownloadOrigin Origin { get; init; }

        /// <summary>Items yet to settle, with how many chapters each stands for.</summary>
        public Dictionary<int, int> Pending { get; } = [];
        public int Queued { get; set; }
        public int Completed { get; set; }
        public int Failed { get; set; }
        public int Cancelled { get; set; }
        public string? FirstError { get; set; }
        public DateTimeOffset LastActivity { get; set; }

        /// <summary>When an item last settled, or the batch opened. Joins do not move it.</summary>
        public DateTimeOffset LastReport { get; set; }
    }
}
