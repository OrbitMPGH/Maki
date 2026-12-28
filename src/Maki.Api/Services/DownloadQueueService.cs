using System.Collections.Concurrent;
using System.Threading.Channels;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Persists download queue items and feeds their ids to the worker via a channel.
/// Singleton; DB access goes through short-lived scopes.
/// </summary>
public class DownloadQueueService(
    IServiceScopeFactory scopeFactory,
    TimeProvider time,
    ChapterSourceResolver sourceResolver,
    ILogger<DownloadQueueService> logger,
    DownloadPauseService? pauses = null,
    DownloadDiskHold? diskHold = null) : IDownloadCooldown
{
    // A write is only a wake-up, so a full channel drops the extra rather than letting the five-second
    // poll pile signals up behind busy workers.
    private readonly Channel<int> _channel = Channel.CreateBounded<int>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropWrite });

    // Ids currently owned by a worker (claimed, not yet settled) and ids currently being resolved by
    // a detached ResolveAndActivateAsync. An in-flight *status* on a row whose id is in neither set
    // means nobody is actually working on it any more — the only way to tell a genuinely slow
    // download apart from one whose owner died, without inventing a heartbeat column. Registered
    // inside ClaimNextAsync/ResolveAndActivateAsync rather than by the caller, and *before* the
    // status flip, so there is no window for SweepOrphanedAsync to see the row unowned.
    //
    // _inFlight counts owners rather than just recording one: ClaimNextAsync registers before its
    // conditional flip, so two workers racing on one candidate both hold a registration until the
    // loser hands its back. With a presence set, that hand-back un-owned the row for the winner, and
    // the next sweep re-queued a download that was still running.
    private readonly ConcurrentDictionary<int, int> _inFlight = new();
    private readonly ConcurrentDictionary<int, byte> _resolving = new();

    /// <summary>
    /// Rows re-pinned while their previous resolve still owned them. That resolve drives them again
    /// on the way out, instead of leaving them Resolving until the orphan sweep comes round.
    /// </summary>
    private readonly ConcurrentDictionary<int, int> _resolveAgain = new();

    // A queue item can be cleared while a worker is fetching pages or a detached resolve is
    // finding a source. Its database row is cancelled or removed, but that alone cannot interrupt
    // the already-running request, which could otherwise write RateLimited or Completed back over
    // the cleared state. Each live owner shares one cancellation source per item so Clear stops
    // every local owner, including the rare two-worker 404 fallback overlap.
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _workCancellations = new();

    // Every enqueue starts a detached resolve, and a bulk enqueue (adding a series, "search missing",
    // a monitored refresh) starts one per chapter at once. Each resolve lists a source's catalog, so
    // an unbounded fan-out put hundreds of listings into one source's shared rate limiter at the same
    // instant; every one of them then aged out against its HttpClient timeout instead of returning,
    // the whole batch failed, and RetryFailedDownloadsJob re-queued it to do the same thing again.
    // SourceChapterListCache collapses the per-series duplicates; this bounds what is left, so a
    // 40-series refresh resolves a few at a time rather than all at once.
    private const int MaxConcurrentResolves = 3;
    private readonly SemaphoreSlim _resolveGate = new(MaxConcurrentResolves, MaxConcurrentResolves);

    // Answer-first batches start their resolves in the order they were queued. Side by side, a chapter of
    // the second series became claimable before the rest of the first and was downloaded ahead of it. Held
    // only until each resolve has finished or waits on a source. A batch joins the line in the caller, under
    // the queue gate: a thread pool does not start work in the order it was given.
    private readonly SemaphoreSlim _answerFirstTurn = new(1, 1);

    // A resolve that never returns is worse than one that fails: the row stays Resolving, its id
    // stays in _resolving, and SweepOrphanedAsync therefore treats it as still being worked on and
    // never re-drives it. Nothing downstream guarantees termination on its own — the per-request
    // HttpClient timeouts don't bound a source that pages through hundreds of requests — so cap the
    // whole resolve. Generous, because a legitimate multi-mapping resolve behind a 1 req/s limiter
    // is genuinely slow; the point is that it ends.
    private static readonly TimeSpan ResolveDeadline = TimeSpan.FromMinutes(15);

    // Per-tracker (source) cooldown. A rate limit on one source only backs that source off — other
    // trackers keep dispatching from the same queue in the meantime. Guarded by _cooldownLock rather
    // than made concurrent-safe per-entry, since rate limits are rare and this is never on a hot path.
    private readonly Lock _cooldownLock = new();
    private readonly Dictionary<string, TrackerCooldown> _cooldowns = new();
    internal static readonly TimeSpan MaxCooldown = TimeSpan.FromMinutes(15);

    private class TrackerCooldown
    {
        public long UntilTicks;
        public int ConsecutiveRateLimits;
    }

    public ChannelReader<int> Reader => _channel.Reader;

    // False from the start of a claim until one finds nothing to hand out, so a claim that threw
    // keeps the poll on its short interval until a clean one runs.
    private volatile bool _lastClaimEmpty;

    private TaskCompletionSource _pollWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Whether the queue may have work the cooldown poll should keep checking on: an item in flight
    /// or resolving, or a last claim that did not come back empty. False on an idle instance, where
    /// the poll can sleep until the next cooldown or pause ends.
    /// </summary>
    public bool Busy => !_lastClaimEmpty || !_inFlight.IsEmpty || !_resolving.IsEmpty;

    /// <summary>Whether any download worker or source resolve is currently active.</summary>
    public bool HasActiveWork => !_inFlight.IsEmpty || !_resolving.IsEmpty;

    private long _handedOut;

    /// <summary>How many items <see cref="ClaimNextAsync"/> has handed to a worker since startup.</summary>
    public long HandedOut => Interlocked.Read(ref _handedOut);

    /// <summary>Completes the next time <see cref="WakePoll"/> runs.</summary>
    public Task PollWake => Volatile.Read(ref _pollWake).Task;

    /// <summary>
    /// Cuts the cooldown poll's sleep short so it works out its delay again: after a settings save, so
    /// a changed worker count or item timeout applies at once; after a pause change, so a new resume
    /// time is kept; and when an idle queue hands out work, so a cooldown it hits is checked on the
    /// busy interval rather than at the end of an idle sleep.
    /// </summary>
    public void WakePoll() =>
        Interlocked.Exchange(
            ref _pollWake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();

    /// <summary>Now, by the clock cooldowns and pauses are measured against.</summary>
    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    /// <summary>When the soonest active source cooldown lifts, or null when none is cooling down.</summary>
    public DateTime? EarliestCooldownEnd()
    {
        lock (_cooldownLock)
        {
            var now = time.GetUtcNow().UtcDateTime.Ticks;
            var soonest = _cooldowns.Values.Where(c => c.UntilTicks > now).Select(c => (long?)c.UntilTicks).Min();
            return soonest is { } ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        }
    }

    /// <summary>Cancellation token shared by every local owner of a queue item.</summary>
    public CancellationToken WorkCancellationToken(int queueItemId) =>
        _workCancellations.GetOrAdd(queueItemId, _ => new CancellationTokenSource()).Token;

    /// <summary>Whether a worker or a source resolve still holds this queue item, cancelled or not.</summary>
    public bool IsOwned(int queueItemId) => _inFlight.ContainsKey(queueItemId) || _resolving.ContainsKey(queueItemId);

    /// <summary>Stops any worker or source resolution currently handling this queue item.</summary>
    public void CancelWork(int queueItemId)
    {
        if (_workCancellations.TryGetValue(queueItemId, out var cancellation))
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The worker settled between TryGetValue and Cancel, so there is nothing left to stop.
            }
        }
    }

    /// <summary>How long downloads from this source should still wait before their next attempt.</summary>
    public TimeSpan CooldownRemaining(string sourceName)
    {
        lock (_cooldownLock)
        {
            if (!_cooldowns.TryGetValue(sourceName, out var state))
            {
                return TimeSpan.Zero;
            }

            var remaining = state.UntilTicks - time.GetUtcNow().UtcDateTime.Ticks;
            return remaining > 0 ? TimeSpan.FromTicks(remaining) : TimeSpan.Zero;
        }
    }

    TimeSpan IDownloadCooldown.Remaining(string sourceName) => CooldownRemaining(sourceName);

    /// <summary>The instant this source's cooldown lifts, or null if it isn't currently cooling down.</summary>
    public DateTime? CooldownUntil(string sourceName)
    {
        lock (_cooldownLock)
        {
            if (!_cooldowns.TryGetValue(sourceName, out var state) || state.UntilTicks <= time.GetUtcNow().UtcDateTime.Ticks)
            {
                return null;
            }

            return new DateTime(state.UntilTicks, DateTimeKind.Utc);
        }
    }

    /// <summary>Waits out the given source's current cooldown, if any. Re-checks because it can be extended mid-wait.</summary>
    public async Task WaitAsync(string sourceName, CancellationToken ct = default)
    {
        TimeSpan remaining;
        while ((remaining = CooldownRemaining(sourceName)) > TimeSpan.Zero)
        {
            await Task.Delay(remaining, time, ct);
        }
    }

    /// <summary>
    /// Backs off downloads from <paramref name="sourceName"/> after a rate-limit hit. Honors the
    /// server's Retry-After when present, otherwise uses an escalating delay (30s → 15m) that grows
    /// with that source's consecutive hits. Never shortens an already-longer cooldown for it.
    /// Returns the instant downloads from this source may resume. Other sources are unaffected.
    /// </summary>
    public DateTime EnterRateLimitCooldown(string sourceName, TimeSpan? retryAfter)
    {
        lock (_cooldownLock)
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (!_cooldowns.TryGetValue(sourceName, out var state))
            {
                state = new TrackerCooldown();
                _cooldowns[sourceName] = state;
            }

            var alreadyCoolingDown = state.UntilTicks > now.Ticks;

            TimeSpan duration;
            if (retryAfter is { } ra && ra > TimeSpan.Zero)
            {
                duration = ra < MaxCooldown ? ra : MaxCooldown;
            }
            else if (alreadyCoolingDown)
            {
                // Already backing this source off and it gave no Retry-After, so this 429 came from
                // a download that was still in flight when the cooldown started — the same incident,
                // not a fresh one. Escalating on it would double the wait for every parallel page
                // that was already mid-request.
                return new DateTime(state.UntilTicks, DateTimeKind.Utc);
            }
            else
            {
                var n = ++state.ConsecutiveRateLimits;
                var seconds = Math.Min(30 * Math.Pow(2, Math.Min(n - 1, 5)), MaxCooldown.TotalSeconds);
                duration = TimeSpan.FromSeconds(seconds);
            }

            var until = now.Add(duration).Ticks;
            if (until <= state.UntilTicks)
            {
                return new DateTime(state.UntilTicks, DateTimeKind.Utc);
            }

            state.UntilTicks = until;
            return new DateTime(until, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Restores a cooldown persisted on a RateLimited row, so a restart right after a 429 doesn't
    /// send the next request straight back to the source. Never shortens a longer one.
    /// </summary>
    public void RestoreCooldown(string sourceName, DateTime until)
    {
        lock (_cooldownLock)
        {
            if (!_cooldowns.TryGetValue(sourceName, out var state))
            {
                state = new TrackerCooldown();
                _cooldowns[sourceName] = state;
            }

            if (until.Ticks > state.UntilTicks)
            {
                state.UntilTicks = until.Ticks;
            }
        }
    }

    /// <summary>
    /// Sources no new work may start on right now: paused, or cooling down after a rate limit.
    /// <see cref="ClaimNextAsync"/> skips rows already on one, and a resolve or a failover in the
    /// processor must not move a row onto one either.
    /// </summary>
    public async Task<HashSet<string>> HeldSourcesAsync(CancellationToken ct = default)
    {
        var held = CoolingDownSources().ToHashSet();
        if (pauses is not null)
        {
            held.UnionWith((await pauses.ActiveAsync(ct)).Sources.Keys);
        }

        return held;
    }

    /// <summary>
    /// Snapshot of the sources currently cooling down, for <see cref="ClaimNextAsync"/> to exclude in
    /// SQL. Usually empty, which is the case the query is optimized for.
    /// </summary>
    private List<string> CoolingDownSources()
    {
        lock (_cooldownLock)
        {
            var nowTicks = time.GetUtcNow().UtcDateTime.Ticks;
            return _cooldowns.Where(pair => pair.Value.UntilTicks > nowTicks).Select(pair => pair.Key).ToList();
        }
    }

    /// <summary>Resets the given source's escalating-backoff counter once a download from it succeeds again.</summary>
    public void ClearRateLimitBackoff(string sourceName)
    {
        lock (_cooldownLock)
        {
            if (_cooldowns.TryGetValue(sourceName, out var state))
            {
                state.ConsecutiveRateLimits = 0;
            }
        }
    }

    /// <summary>
    /// Queues a health repair's approved replacement for a chapter. Already resolved, so it goes
    /// straight to Queued with the approved mapping and source chapter.
    /// </summary>
    public async Task EnqueueRepairAsync(MakiDbContext db, int operationId, Chapter chapter,
        ResolvedChapterSource source, int userId, CancellationToken ct)
    {
        var item = new DownloadQueueItem
        {
            ChapterId = chapter.Id, SeriesId = chapter.SeriesId, SourceMappingId = source.Mapping.Id,
            SourceChapterId = source.SourceChapterId, HealthOperationId = operationId,
            Origin = DownloadOrigin.HealthRepair, Priority = QueuePriorities.For(DownloadOrigin.HealthRepair, bulk: false),
            QueuedByUserId = userId, Status = QueueStatus.Queued,
            QueuedAt = time.GetUtcNow().UtcDateTime, SortOrder = await NextSortOrderAsync(db, ct)
        };
        db.DownloadQueue.Add(item);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            db.Entry(item).State = EntityState.Detached;
            throw new InvalidOperationException("A download is already queued for this chapter");
        }
        await SignalAsync(item.Id, ct);
    }

    /// <summary>Those of the series with a file under health review, which download nothing meanwhile.</summary>
    internal static Task<List<int>> UnderReviewAsync(MakiDbContext db, IReadOnlyCollection<int> seriesIds, CancellationToken ct) =>
        db.HealthFiles
            .Where(f => f.SeriesId != null && seriesIds.Contains(f.SeriesId.Value) &&
                        db.HealthOperations.Any(o => o.FileId == f.Id && o.Status != "completed" &&
                                                     o.Status != "failed" && o.Status != "cancelled"))
            .Select(f => f.SeriesId!.Value)
            .Distinct()
            .ToListAsync(ct);

    /// <param name="Queued">New rows, in the order their chapters were given.</param>
    /// <param name="Error">
    /// A catalogue key for why some chapters were not queued (a series with no enabled mapping, or
    /// under a health review, or a chapter that no longer exists). The rest are still queued.
    /// </param>
    public sealed record BulkEnqueueResult(IReadOnlyList<DownloadQueueItem> Queued, string? Error);

    /// <summary>
    /// Queues many chapters at once with the same rules as <see cref="EnqueueChapterAsync"/>, minus the
    /// pin: one context, one query per check over the whole set and one save, rather than a scope, a
    /// handful of queries, a MAX(SortOrder) scan and a commit per chapter. Queue order follows
    /// <paramref name="chapterIds"/>. Chapters already active are skipped, apart from taking a higher
    /// <paramref name="priority"/>, and so are those a volume on the queue was taken in place of.
    /// </summary>
    /// <param name="priority">The claim class; by default the origin's, with a manual set of more than one chapter as backlog.</param>
    /// <param name="answerFirst">
    /// Resolve on another thread, for a caller somebody is waiting on. SQLite's async calls finish
    /// synchronously, so with the listing cached every resolve would run to its end before this returned.
    /// The monitored refresh leaves it off, which keeps its pace from one series' listing to the next.
    /// </param>
    public async Task<BulkEnqueueResult> EnqueueChaptersAsync(
        IReadOnlyList<int> chapterIds,
        DownloadOrigin origin,
        int? queuedByUserId,
        CancellationToken ct = default,
        QueuePriority? priority = null,
        bool answerFirst = false)
    {
        var ids = chapterIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new BulkEnqueueResult([], null);
        }

        var claimClass = priority ?? QueuePriorities.For(origin, bulk: ids.Count > 1);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var seriesOf = await db.Chapters
            .Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.SeriesId })
            .ToDictionaryAsync(c => c.Id, c => c.SeriesId, ct);

        string? error = null;
        var missing = ids.Where(id => !seriesOf.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            error = EnqueueRefusedException.ChapterGone;
        }

        var seriesIds = seriesOf.Values.Distinct().ToList();
        var archived = await db.Series
            .Where(s => seriesIds.Contains(s.Id) && s.ArchivedAt != null)
            .Select(s => s.Id)
            .ToListAsync(ct);
        var reviewed = await UnderReviewAsync(db, seriesIds, ct);
        if (reviewed.Count > 0)
        {
            error = EnqueueRefusedException.HealthReview;
        }

        var mapped = await sourceResolver.SeriesWithEnabledMappingAsync(db, seriesIds, ct);
        if (seriesIds.Any(id => !mapped.Contains(id)))
        {
            error = EnqueueRefusedException.NoMapping;
        }

        var active = (await db.DownloadQueue
                .Where(q => q.ActiveChapterId != null && ids.Contains(q.ActiveChapterId.Value))
                .Select(q => q.ActiveChapterId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        if (active.Count > 0)
        {
            await PromoteAsync(db, [.. active], claimClass, ct);
        }

        var toQueue = ids
            .Where(id => seriesOf.TryGetValue(id, out var seriesId) && !archived.Contains(seriesId) &&
                         !reviewed.Contains(seriesId) && mapped.Contains(seriesId) && !active.Contains(id))
            .ToList();
        if (toQueue.Count == 0)
        {
            return new BulkEnqueueResult([], error);
        }

        List<DownloadQueueItem> items = [];
        var raced = false;
        Task? turn = null;
        await DirectReleaseService.QueueGate.WaitAsync(ct);
        try
        {
            var covered = await DirectReleaseService.CoveredChaptersAsync(db, seriesIds, ct);
            toQueue.RemoveAll(covered.Contains);
            var now = time.GetUtcNow().UtcDateTime;
            var sortOrder = await NextSortOrderAsync(db, ct);
            items.AddRange(toQueue.Select((chapterId, i) => new DownloadQueueItem
            {
                SeriesId = seriesOf[chapterId],
                ChapterId = chapterId,
                Protocol = AcquisitionProtocol.Scraper,
                Status = QueueStatus.Resolving,
                QueuedAt = now,
                SortOrder = sortOrder + i,
                Origin = origin,
                Priority = claimClass,
                QueuedByUserId = queuedByUserId
            }));
            db.DownloadQueue.AddRange(items);
            await db.SaveChangesAsync(ct);
            turn = answerFirst ? _answerFirstTurn.WaitAsync(CancellationToken.None) : null;
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            raced = true;
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }

        if (raced)
        {
            // Something else queued one of these between the check and the insert. Rare enough that
            // falling back to the per-chapter path, which settles each race on its own, is fine.
            foreach (var item in items)
            {
                db.Entry(item).State = EntityState.Detached;
            }

            var queued = new List<DownloadQueueItem>();
            foreach (var chapterId in toQueue)
            {
                try
                {
                    if (await EnqueueChapterAsync(chapterId, ct, origin, queuedByUserId, priority: claimClass) is { } item)
                    {
                        queued.Add(item);
                    }
                }
                catch (EnqueueRefusedException ex)
                {
                    error = ex.Key;
                }
            }

            return new BulkEnqueueResult(queued, error);
        }

        // Owned from here, so the orphan sweep leaves a row alone while its batch waits for its turn.
        var owned = items.Select(item => (item.Id, ChapterId: item.ChapterId!.Value))
            .Where(row => _resolving.TryAdd(row.Id, 0)).ToList();
        if (turn is null)
        {
            ResolveAll();
        }
        else
        {
            _ = Task.Run(ResolveInTurnAsync, CancellationToken.None);
        }

        return new BulkEnqueueResult(items, error);

        async Task ResolveInTurnAsync()
        {
            await turn;
            try
            {
                ResolveAll();
            }
            finally
            {
                _answerFirstTurn.Release();
            }
        }

        void ResolveAll()
        {
            foreach (var (itemId, chapterId) in owned)
            {
                _ = ResolveOwnedAsync(itemId, chapterId, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Queues a chapter for download. Returns as soon as the row exists, because finding which mapping
    /// actually has this chapter means listing each source's catalog over the network, too slow to
    /// make "Download this chapter" or "Search missing" wait on. The item shows up immediately as
    /// <see cref="QueueStatus.Resolving"/>; <see cref="ResolveAndActivateAsync"/> fills in the real
    /// source in the background and flips it to Queued (or RateLimited) once found.
    /// </summary>
    /// <param name="origin">
    /// What triggered this. Recorded on the row because every path funnels through here and is
    /// otherwise indistinguishable afterwards, and because the in-app inbox notifies on automatic
    /// downloads only: somebody who clicked Download watched it happen.
    /// </param>
    /// <param name="queuedByUserId">
    /// Who the download is for, when that is one person. For a request approval that is the
    /// <em>requester</em>, not the admin who approved it.
    /// </param>
    /// <param name="preferMappingId">
    /// Pins the download to one of the series' enabled source mappings, e.g. a user picking a
    /// specific source copy of the chapter from the compare view. Tried first regardless of priority
    /// when this item (re-)resolves — see <see cref="ChapterSourceResolver.ResolveAsync"/>. Persisted
    /// on the row (<see cref="DownloadQueueItem.PreferredMappingId"/>) so it survives resolution
    /// happening later, possibly across a restart.
    /// <para>
    /// Also changes the dedupe outcome: a pinned request for a chapter that is already queued but not
    /// yet actively fetching (still <see cref="QueueStatus.Resolving"/>, <see cref="QueueStatus.Queued"/>,
    /// <see cref="QueueStatus.RateLimited"/> or <see cref="QueueStatus.Waiting"/>) overrides that row's preference in place and re-resolves
    /// it, rather than being dropped like a second plain enqueue is. An item already past that point
    /// (fetching pages, downloading, etc.) is not cheap to redirect mid-flight, so the existing row is
    /// returned unchanged instead.
    /// </para>
    /// </param>
    /// <param name="replaceInfo">
    /// The chapter's existing file is to be replaced through the upgrade gate rather than overwritten.
    /// Stored on the new row, and on an existing row the pin is applied to.
    /// </param>
    /// <param name="priority">
    /// The claim class; by default the origin's for a single chapter. An already active row of a lower
    /// class is raised to it, so clicking a chapter sitting in the backlog moves it up.
    /// </param>
    /// <param name="firstMappingId">
    /// Tried ahead of the chapter's own order, which still applies when it cannot serve the chapter. Unlike a
    /// pin (<paramref name="preferMappingId"/>), and for a new row only.
    /// </param>
    public async Task<DownloadQueueItem?> EnqueueChapterAsync(
        int chapterId,
        CancellationToken ct = default,
        DownloadOrigin origin = DownloadOrigin.Unknown,
        int? queuedByUserId = null,
        int? preferMappingId = null,
        Maki.Core.Quality.UpgradeInfo? replaceInfo = null,
        QueuePriority? priority = null,
        int? firstMappingId = null)
    {
        var claimClass = priority ?? QueuePriorities.For(origin, bulk: false);
        var replaceJson = replaceInfo?.Serialize();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var chapter = await db.Chapters.FirstOrDefaultAsync(c => c.Id == chapterId, ct)
            ?? throw new EnqueueRefusedException(EnqueueRefusedException.ChapterGone, $"Chapter {chapterId} not found");
        if (await db.Series.AnyAsync(s => s.Id == chapter.SeriesId && s.ArchivedAt != null, ct))
        {
            return null;
        }

        if (await db.HealthOperations.AnyAsync(o => db.HealthFiles.Any(f => f.Id == o.FileId && f.SeriesId == chapter.SeriesId)
            && o.Status != "completed" && o.Status != "failed" && o.Status != "cancelled", ct))
            throw new EnqueueRefusedException(EnqueueRefusedException.HealthReview, "A health review is active for this series");

        var existing = await db.DownloadQueue.FirstOrDefaultAsync(q => q.ActiveChapterId == chapterId, ct);
        if (existing is not null)
        {
            return await OnAlreadyActiveAsync(existing);
        }

        // Cheap, DB-only check: a series with literally no enabled mapping can be rejected
        // synchronously (same as before), without waiting on the per-chapter network lookup below.
        if (!await sourceResolver.HasEnabledMappingAsync(db, chapter.SeriesId, ct))
        {
            throw new EnqueueRefusedException(EnqueueRefusedException.NoMapping, "Series has no enabled source mappings");
        }

        var item = new DownloadQueueItem
        {
            SeriesId = chapter.SeriesId,
            ChapterId = chapterId,
            Protocol = AcquisitionProtocol.Scraper,
            Status = QueueStatus.Resolving,
            QueuedAt = time.GetUtcNow().UtcDateTime,
            SortOrder = await NextSortOrderAsync(db, ct),
            Origin = origin,
            Priority = claimClass,
            QueuedByUserId = queuedByUserId,
            PreferredMappingId = preferMappingId,
            // On a row still resolving this is only where to look first.
            SourceMappingId = firstMappingId,
            UpgradeInfoJson = replaceJson
        };
        await DirectReleaseService.QueueGate.WaitAsync(ct);
        try
        {
            // A volume on its way brings the chapter, unless one source's copy was asked for.
            if (preferMappingId is null &&
                (await DirectReleaseService.CoveredChaptersAsync(db, [chapter.SeriesId], ct)).Contains(chapterId))
            {
                return null;
            }

            db.DownloadQueue.Add(item);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            // Lost a race with another enqueue (a double click, or a manual download against
            // SmartDownloadJob) between the check above and this insert.
            db.Entry(item).State = EntityState.Detached;
            var winner = await db.DownloadQueue.FirstOrDefaultAsync(q => q.ActiveChapterId == chapterId, ct);
            if (winner is null)
            {
                throw;
            }
            return await OnAlreadyActiveAsync(winner);
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }

        // Detached from the request that enqueued it — CancellationToken.None, own scope inside —
        // since resolution can and should outlive the HTTP request that triggered it.
        _ = ResolveAndActivateAsync(item.Id, chapterId, CancellationToken.None);

        return item;

        async Task<DownloadQueueItem?> OnAlreadyActiveAsync(DownloadQueueItem active)
        {
            await PromoteAsync(db, [active.Id], claimClass, ct, byRowId: true);
            if (preferMappingId is null)
            {
                return null;
            }

            // Conditional, because a worker can claim the row between the read above and this write,
            // and a plain save would drag an active download back to Resolving. Already fetching or
            // downloading means the pin is not applied: the caller sees the row's own
            // PreferredMappingId still differs from what it asked for. A replacement also makes the row the
            // caller's own, so an automatic upgrade the user overrides stops being automatic.
            var replacing = replaceJson is not null;
            var replaced = replacing ? Maki.Core.Quality.UpgradeInfo.Parse(active.UpgradeInfoJson) : null;
            var repinned = await db.DownloadQueue
                .Where(q => q.Id == active.Id &&
                            (q.Status == QueueStatus.Resolving || q.Status == QueueStatus.Queued ||
                             q.Status == QueueStatus.RateLimited || q.Status == QueueStatus.Waiting))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(q => q.PreferredMappingId, preferMappingId)
                    .SetProperty(q => q.SourceMappingId, (int?)null)
                    .SetProperty(q => q.SourceChapterId, (string?)null)
                    .SetProperty(q => q.Status, QueueStatus.Resolving)
                    .SetProperty(q => q.ErrorKey, (string?)null)
                    .SetProperty(q => q.ErrorParamsJson, (string?)null)
                    .SetProperty(q => q.ErrorMessage, (string?)null)
                    .SetProperty(q => q.UpgradeInfoJson, q => replaceJson ?? q.UpgradeInfoJson)
                    .SetProperty(q => q.Origin, q => replacing ? origin : q.Origin)
                    .SetProperty(q => q.QueuedByUserId, q => replacing ? queuedByUserId : q.QueuedByUserId), ct);
            await db.Entry(active).ReloadAsync(ct);

            // The scan's `enqueued` memo would otherwise keep that candidate closed after the user
            // dropped it for another source.
            if (repinned > 0 && replaced is { Force: false, AttemptId: > 0 } automatic)
            {
                await db.UpgradeAttempts.Where(a => a.Id == automatic.AttemptId).ExecuteDeleteAsync(ct);
            }

            if (repinned > 0)
            {
                _resolveAgain[active.Id] = chapterId;
                _ = ResolveAndActivateAsync(active.Id, chapterId, CancellationToken.None);
            }
            return active;
        }
    }

    /// <summary>
    /// Queues a replacement for a chapter's existing file, pinned to the mapping and source chapter the
    /// upgrade scan probed. Unlike <see cref="EnqueueChapterAsync"/> it never touches an existing row:
    /// null when the chapter has any live queue row, no longer has the file the scan judged, or its
    /// series is under a health review. Sorted after everything already queued, so an upgrade never
    /// jumps ahead of a missing chapter.
    /// </summary>
    public async Task<DownloadQueueItem?> EnqueueUpgradeAsync(int chapterId, int mappingId, string sourceChapterId,
        Maki.Core.Quality.UpgradeInfo info, int? queuedByUserId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var chapter = await db.Chapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == chapterId, ct);
        if (chapter?.ChapterFileId is not { } fileId || fileId != info.ChapterFileId)
        {
            return null;
        }

        if (await db.DownloadQueue.AnyAsync(q => q.ChapterId == chapterId &&
                q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled, ct))
        {
            return null;
        }

        if (await db.Series.AnyAsync(s => s.Id == chapter.SeriesId && s.ArchivedAt != null, ct))
        {
            return null;
        }

        if (await db.HealthOperations.AnyAsync(o => db.HealthFiles.Any(f => f.Id == o.FileId && f.SeriesId == chapter.SeriesId)
            && o.Status != "completed" && o.Status != "failed" && o.Status != "cancelled", ct))
        {
            return null;
        }

        var item = new DownloadQueueItem
        {
            SeriesId = chapter.SeriesId,
            ChapterId = chapterId,
            Protocol = AcquisitionProtocol.Scraper,
            Status = QueueStatus.Queued,
            QueuedAt = time.GetUtcNow().UtcDateTime,
            SortOrder = await NextSortOrderAsync(db, ct),
            Origin = DownloadOrigin.Upgrade,
            Priority = QueuePriorities.For(DownloadOrigin.Upgrade, bulk: false),
            QueuedByUserId = queuedByUserId,
            SourceMappingId = mappingId,
            PreferredMappingId = mappingId,
            SourceChapterId = sourceChapterId,
            UpgradeInfoJson = info.Serialize()
        };
        db.DownloadQueue.Add(item);
        await db.SaveChangesAsync(ct);
        await SignalAsync(item.Id, ct);
        return item;
    }

    /// <summary>
    /// Finds which enabled mapping actually has this chapter and flips the item from Resolving into
    /// Queued, or straight into RateLimited if that source is already cooling down. Runs detached
    /// from any particular caller — also used by <c>DownloadWorkerHostedService</c> to resume items
    /// that were still Resolving when the app last stopped.
    /// <para>
    /// Every caller runs this detached, so nothing awaits it and nothing would ever observe a throw:
    /// an exception escaping here used to leave the row in Resolving forever, with only a restart to
    /// move it. The wrapper settles the row instead, and registers the id so
    /// <see cref="SweepOrphanedAsync"/> can tell a resolve still running from one that vanished.
    /// </para>
    /// </summary>
    public Task ResolveAndActivateAsync(int itemId, int chapterId, CancellationToken ct) =>
        // Also the guard against two resumes racing on the same row (startup recovery plus a sweep).
        _resolving.TryAdd(itemId, 0) ? ResolveOwnedAsync(itemId, chapterId, ct) : Task.CompletedTask;

    /// <summary><see cref="ResolveAndActivateAsync"/> for a row the caller has registered in <c>_resolving</c>.</summary>
    private async Task ResolveOwnedAsync(int itemId, int chapterId, CancellationToken ct)
    {
        _resolveAgain.TryRemove(itemId, out _);

        var workCancellation = WorkCancellationToken(itemId);

        try
        {
            // The gate is taken *after* registering in _resolving, so a row waiting its turn still
            // reads as owned and the orphan sweep leaves it alone instead of starting a second one.
            await _resolveGate.WaitAsync(workCancellation);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, workCancellation);
                deadline.CancelAfter(ResolveDeadline);
                await ResolveAndActivateCoreAsync(itemId, chapterId, deadline.Token);
            }
            finally
            {
                _resolveGate.Release();
            }
        }
        catch (OperationCanceledException) when (workCancellation.IsCancellationRequested)
        {
            // Cleared from the queue. The controller has already settled or removed the row.
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The deadline, not a shutdown. Settle the row as failed so the retry sweep can pick it
            // back up on a backoff; leaving it Resolving would strand it until the next restart.
            logger.LogWarning("Resolving queue item {Id} exceeded {Minutes} min; failing it",
                itemId, ResolveDeadline.TotalMinutes);
            await TryFailResolveAsync(itemId, "error.download.resolveTimedOut");
        }
        catch (OperationCanceledException)
        {
            // Shutdown. Startup recovery resumes the row.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Resolving queue item {Id} failed outside its own handling", itemId);
            await TryFailResolveAsync(itemId, "error.download.unexpected");
        }
        finally
        {
            _resolving.TryRemove(itemId, out _);
            ReleaseWorkCancellation(itemId);

            if (_resolveAgain.TryRemove(itemId, out var againChapterId))
            {
                _ = ResolveAndActivateAsync(itemId, againChapterId, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Last-resort settle for a resolve that blew up before it could record its own failure. Fresh
    /// scope, since the one that threw may hold a broken DbContext. Best-effort: if this fails too
    /// the DB is unreachable, and the orphan sweep will re-drive the row.
    /// </summary>
    private async Task TryFailResolveAsync(int itemId, string key)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

            var item = await db.DownloadQueue
                .Include(q => q.Chapter)
                .Include(q => q.Series)
                .FirstOrDefaultAsync(q => q.Id == itemId);
            if (item is null || item.Status != QueueStatus.Resolving)
            {
                return;
            }

            item.Status = QueueStatus.Failed;
            item.SetError(key);
            item.RetryCount++;
            item.NextAttempt = NextRetryAttempt(item.RetryCount);
            await db.SaveChangesAsync();
            await ReportFailureAsync(scope, item, key);

            // Same as every other settle path: without this the queue page keeps rendering the row
            // as Resolving until something unrelated repaints it, so the failure reads as a hang.
            if (item.Series is { } series)
            {
                var events = scope.ServiceProvider.GetRequiredService<EventBroadcaster>();
                await events.QueueUpdated(QueueItemDto.FromEntity(item, item.Chapter, series, "?"));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not mark queue item {Id} as failed after a broken resolve", itemId);
        }
    }

    private async Task ResolveAndActivateCoreAsync(int itemId, int chapterId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var events = scope.ServiceProvider.GetRequiredService<EventBroadcaster>();

        var item = await db.DownloadQueue
            .Include(q => q.Series)
            .FirstOrDefaultAsync(q => q.Id == itemId, ct);

        // Removed, or already settled by something else (e.g. a restart resuming it twice), before
        // this got a chance to run.
        if (item is null || item.Status != QueueStatus.Resolving)
        {
            return;
        }
        if (item.HealthOperationId != null)
        {
            item.Status = QueueStatus.Failed;
            item.SetError("error.download.repairNeedsReview");
            await db.SaveChangesAsync(ct);
            if (item.Series is { } repairSeries)
            {
                await events.QueueUpdated(QueueItemDto.FromEntity(item, null, repairSeries, "?"));
            }

            return;
        }

        var chapter = await db.Chapters.FirstOrDefaultAsync(c => c.Id == chapterId, ct);
        if (chapter is null)
        {
            item.Status = QueueStatus.Failed;
            item.SetError("error.download.chapterGone");
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Removed (e.g. QueueController.Remove) while this was resolving. Nothing left to update.
                return;
            }

            await ReportFailureAsync(scope, item, "error.download.chapterGone");
            if (item.Series is { } gone)
            {
                await events.QueueUpdated(QueueItemDto.FromEntity(item, null, gone, "?"));
            }

            return;
        }

        string sourceNameForBroadcast;
        var pin = item.PreferredMappingId;
        while (true)
        {
            ResolvedChapterSource? resolved = null;
            SourceRateLimitedException? rateLimited = null;
            Exception? resolveError = null;
            try
            {
                resolved = await sourceResolver.ResolveAsync(db, chapter, pin ?? item.SourceMappingId, ct, onlyPreferred: pin != null,
                    lastResortSources: await HeldSourcesAsync(ct));
            }
            catch (SourceRateLimitedException ex)
            {
                rateLimited = ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Resolving queue item {Id} failed", itemId);
                resolveError = ex;
            }

            // A pick can land while this resolve is already running, and the enqueue then leaves the
            // row to this call. The write lock makes the re-read and the save one step, so a pick
            // either shows up here and is resolved again, or lands after and re-resolves on its own.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var latestPin = await db.DownloadQueue
                .Where(q => q.Id == itemId)
                .Select(q => q.PreferredMappingId)
                .FirstOrDefaultAsync(ct);
            if (latestPin != pin)
            {
                pin = latestPin;
                continue;
            }

            if (resolved is not null)
            {
                var cooldownUntil = CooldownUntil(resolved.Mapping.SourceName);

                item.SourceMappingId = resolved.Mapping.Id;
                item.SourceChapterId = resolved.SourceChapterId;
                item.Status = cooldownUntil is null ? QueueStatus.Queued : QueueStatus.RateLimited;
                item.NextAttempt = cooldownUntil;
                if (cooldownUntil is null)
                {
                    item.ClearError();
                }
                else
                {
                    item.SetError("error.download.rateLimited", new { source = resolved.Mapping.SourceName });
                }
                sourceNameForBroadcast = resolved.Mapping.SourceName;
            }
            else if (rateLimited is not null)
            {
                // The same handling as a rate limit mid-download: back the source off and park the row
                // without spending an attempt. With no mapping set it is claimable once NextAttempt
                // passes, and the processor resolves it again then.
                var until = EnterRateLimitCooldown(rateLimited.SourceName, rateLimited.RetryAfter);
                item.Status = QueueStatus.RateLimited;
                item.NextAttempt = until;
                item.SetError("error.download.rateLimited", new { source = rateLimited.SourceName });
                sourceNameForBroadcast = rateLimited.SourceName;
                logger.LogWarning("Rate limited by {Source} resolving queue item {Id}; backing off until {Until:o}",
                    rateLimited.SourceName, itemId, until);
            }
            else
            {
                item.Status = QueueStatus.Failed;
                var (key, detail) = pin is not null ? ("error.download.pickedSourceUnavailable", null)
                    : resolveError is not null ? DownloadFailureReason.Classify(resolveError)
                    : (DownloadFailureReason.Unexpected, (string?)null);
                item.SetError(key, detail: detail);
                item.RetryCount++;
                item.NextAttempt = NextRetryAttempt(item.RetryCount);
                sourceNameForBroadcast = "?";
            }

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Removed (e.g. QueueController.Remove) while this was resolving. Nothing left to update.
                return;
            }
            break;
        }

        if (item.Status is QueueStatus.Queued or QueueStatus.RateLimited)
        {
            await _channel.Writer.WriteAsync(item.Id, ct);
        }
        else if (item.Status == QueueStatus.Failed && item.ErrorKey is { } failedKey)
        {
            await ReportFailureAsync(scope, item, failedKey);
        }

        if (item.Series is { } series)
        {
            await events.QueueUpdated(QueueItemDto.FromEntity(item, chapter, series, sourceNameForBroadcast));
        }
    }

    /// <summary>
    /// Counts a resolve failure into the series' open download batch, the way the processor does for
    /// its own failures. Unreported, the id stays pending until the stale sweep and the summary comes
    /// an hour late with the failure listed as unfinished. Resolved from the scope rather than the
    /// constructor so the tests that build this service by hand need not supply one.
    /// </summary>
    private static async Task ReportFailureAsync(IServiceScope scope, DownloadQueueItem item, string key)
    {
        if (scope.ServiceProvider.GetService<DownloadBatchNotifier>() is { } batches)
        {
            await batches.FailedAsync(item.SeriesId, item.Id, key);
        }
    }

    /// <summary>
    /// Raises active rows below <paramref name="priority"/> to it, by chapter id or by row id. Never
    /// lowers one, so a backlog enqueue leaves a chapter somebody clicked where it is.
    /// </summary>
    private static Task<int> PromoteAsync(
        MakiDbContext db, IReadOnlyList<int> ids, QueuePriority priority, CancellationToken ct, bool byRowId = false) =>
        (byRowId
            ? db.DownloadQueue.Where(q => ids.Contains(q.Id) && q.ActiveChapterId != null)
            : db.DownloadQueue.Where(q => q.ActiveChapterId != null && ids.Contains(q.ActiveChapterId.Value)))
        .Where(q => q.Priority > priority)
        .ExecuteUpdateAsync(s => s.SetProperty(q => q.Priority, priority), ct);

    /// <summary>Next-to-the-end manual position for a newly created queue item.</summary>
    public static async Task<int> NextSortOrderAsync(MakiDbContext db, CancellationToken ct = default) =>
        (await db.DownloadQueue.MaxAsync(q => (int?)q.SortOrder, ct) ?? 0) + 1;

    /// <summary>Re-signals an existing queue item (startup recovery, manual retry).</summary>
    public ValueTask SignalAsync(int queueItemId, CancellationToken ct = default) =>
        _channel.Writer.WriteAsync(queueItemId, ct);

    private const int WorkerWakeCount = 8;

    /// <summary>
    /// Wakes every worker, for a pause lifting: nothing else signals the channel when work that has
    /// been claimable all along is suddenly allowed. A full channel drops the extras.
    /// </summary>
    public async Task WakeWorkersAsync(CancellationToken ct = default)
    {
        for (var i = 0; i < WorkerWakeCount; i++)
        {
            await SignalAsync(0, ct);
        }
    }

    /// <summary>
    /// The rows a worker may take now, a pause on every download left out of it, in no order.
    /// <paramref name="withResolving"/> adds those still looking for their source.
    /// </summary>
    internal async Task<IQueryable<DownloadQueueItem>> ClaimableAsync(MakiDbContext db, CancellationToken ct, bool withResolving = false)
    {
        var pause = pauses is null ? DownloadPauseState.None : await pauses.ActiveAsync(ct);
        return Claimable(db, pause, time.GetUtcNow().UtcDateTime, withResolving);
    }

    private IQueryable<DownloadQueueItem> Claimable(MakiDbContext db, DownloadPauseState pause, DateTime now, bool withResolving = false)
    {
        // Cooling-down trackers are excluded in SQL rather than by materializing the queue and
        // filtering in memory. Every worker runs this on every wake (five seconds apart, for
        // the life of the process), so on a queue of a few thousand items the old form turned a
        // single-row pick into a repeated full scan of the table, and SQLite's writer lock made
        // that contend with the very status updates the pipeline needs to make progress.
        // NextAttempt is the persisted half of a cooldown: the in-memory one is gone after a
        // restart, and a row parked RateLimited must still wait out its own time.
        var cooling = CoolingDownSources();
        cooling.AddRange(pause.Sources.Keys);
        var rows = withResolving
            ? db.DownloadQueue.Where(q => q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited ||
                                          q.Status == QueueStatus.Waiting || q.Status == QueueStatus.Resolving)
            : db.DownloadQueue.Where(q => q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited ||
                                          q.Status == QueueStatus.Waiting);
        var claimable = rows
            .Where(q => (q.Protocol == AcquisitionProtocol.Scraper || q.Protocol == AcquisitionProtocol.Direct) &&
                        (q.NextAttempt == null || q.NextAttempt <= now) &&
                        (q.SourceMapping == null || !cooling.Contains(q.SourceMapping.SourceName)));

        // Added only when something is held, so the usual claim stays the query its index covers.
        var pausedSeries = pause.PausedSeries.Keys.ToList();
        if (pausedSeries.Count > 0)
        {
            claimable = claimable.Where(q => !pausedSeries.Contains(q.SeriesId));
        }

        var heldRoots = diskHold?.HeldRootIds.ToList() ?? [];
        if (heldRoots.Count > 0)
        {
            claimable = claimable.Where(q => !heldRoots.Contains(q.Series!.RootFolderId));
        }

        return claimable;
    }

    /// <summary>
    /// Claims the highest-priority claimable scraper item (its <see cref="DownloadQueueItem.Priority"/> class
    /// first, then lowest <see cref="DownloadQueueItem.SortOrder"/>, ties broken by
    /// <see cref="DownloadQueueItem.QueuedAt"/>) whose source isn't currently cooling down. Rows of a paused
    /// series and of series in a root folder <see cref="DownloadDiskHold"/> holds are skipped like a paused source.
    /// Claimable status means <c>Queued</c> (never attempted), <c>RateLimited</c> (a previous attempt was
    /// throttled, and its own tracker's cooldown may have lifted since) or <c>Waiting</c> once its early access
    /// should have ended. Skipping past a cooling-down tracker
    /// to the next-highest-priority item on a different one is the whole point of a per-tracker cooldown:
    /// one rate-limited source shouldn't stall everything else in the queue. A paused source is skipped
    /// the same way, and a global pause claims nothing; items already in flight are never touched. The status flip is a
    /// conditional update so two workers racing on the same candidate can't both grab it.
    /// <para>
    /// A claimable item can legitimately have no mapping: resolution failing leaves the row Failed with
    /// <c>SourceMappingId</c> still null, and <see cref="RequeueEligibleFailuresAsync"/> then flips it
    /// back to Queued. Deleting a mapping nulls the column too (the FK is <c>SetNull</c>). Such an item
    /// belongs to no tracker, so no cooldown can apply to it — it is always claimable, and
    /// <c>ChapterDownloadProcessor</c> re-resolves the mapping on dispatch. Treating the null as a
    /// dictionary key instead threw out of the worker loop and silently killed every worker.
    /// </para>
    /// </summary>
    public async Task<int?> ClaimNextAsync(CancellationToken ct = default)
    {
        var wasIdle = !Busy;
        _lastClaimEmpty = false;
        var pause = pauses is null ? DownloadPauseState.None : await pauses.ActiveAsync(ct);
        if (pause.All is not null)
        {
            _lastClaimEmpty = true;
            return null;
        }

        if (diskHold is not null)
        {
            await diskHold.RefreshAsync(ct);
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var candidate = await Claimable(db, pause, now)
                .OrderBy(q => q.Priority)
                .ThenBy(q => q.SortOrder)
                .ThenBy(q => q.QueuedAt)
                .Select(q => new { q.Id })
                .FirstOrDefaultAsync(ct);

            if (candidate is null)
            {
                // Either nothing queued, or every remaining item's tracker is cooling down.
                _lastClaimEmpty = true;
                return null;
            }

            // Registered before the flip, not after: the sweep only has the status and these two
            // dictionaries to go on, so an id registered a moment late is one it can read as an
            // orphan and re-queue out from under the worker about to run it. The cancellation source
            // is registered here too, for the same reason: a clear-queue request that lands between
            // the flip and CancelWork's TryGetValue must always find a token to cancel, never a gap.
            _inFlight.AddOrUpdate(candidate.Id, 1, (_, owners) => owners + 1);
            WorkCancellationToken(candidate.Id);

            int claimed;
            try
            {
                claimed = await db.DownloadQueue
                    .Where(q => q.Id == candidate.Id &&
                                (q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited ||
                                 q.Status == QueueStatus.Waiting))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(q => q.Status, QueueStatus.FetchingPages)
                        .SetProperty(q => q.StartedAt, now), ct);
            }
            catch
            {
                // The flip may or may not have landed, but this call owns nothing either way.
                ReleaseClaim(candidate.Id);
                throw;
            }

            if (claimed == 1)
            {
                Interlocked.Increment(ref _handedOut);
                if (wasIdle)
                {
                    WakePoll();
                }

                return candidate.Id;
            }

            // Lost the race to another worker on this candidate; hand the registration back before
            // requerying, or this id would look owned for the rest of the process's life.
            ReleaseClaim(candidate.Id);
        }

        return null;
    }

    /// <summary>
    /// Hands one claim on an item back once the worker is done with it, whatever the outcome. Must be
    /// called in a <c>finally</c> — an id left registered is one <see cref="SweepOrphanedAsync"/>
    /// will never rescue. Drops the row from the owner table only when the *last* claim on it goes,
    /// since the 404 fallback can leave two workers legitimately holding the same id.
    /// </summary>
    public void ReleaseClaim(int queueItemId)
    {
        while (_inFlight.TryGetValue(queueItemId, out var owners))
        {
            if (owners > 1)
            {
                if (_inFlight.TryUpdate(queueItemId, owners - 1, owners))
                {
                    return;
                }
            }
            // Remove-if-still-this-count, so a claim taken between the read and the removal isn't lost.
            else if (((ICollection<KeyValuePair<int, int>>)_inFlight).Remove(new(queueItemId, owners)))
            {
                ReleaseWorkCancellation(queueItemId);
                return;
            }
        }
    }

    private void ReleaseWorkCancellation(int queueItemId)
    {
        if (_inFlight.ContainsKey(queueItemId) || _resolving.ContainsKey(queueItemId))
        {
            return;
        }

        if (_workCancellations.TryRemove(queueItemId, out var cancellation))
        {
            cancellation.Dispose();
        }
    }

    /// <summary>
    /// Re-queues rows that carry an in-flight status but have no owner: the worker or the detached
    /// resolve task that held them died without settling them. Startup recovery covers the process
    /// having restarted; this covers the same thing happening while the process keeps running, which
    /// otherwise leaves an item reading "Fetching" indefinitely with nothing to move it along.
    /// Returns how many rows were moved.
    /// </summary>
    public async Task<int> SweepOrphanedAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        // Torrent items are tracked externally by CompletedDownloadJob and have no worker here, so
        // their statuses must be left alone.
        var active = await db.DownloadQueue
            .Where(q => q.Protocol != AcquisitionProtocol.Torrent &&
                        (q.Status == QueueStatus.Resolving ||
                         q.Status == QueueStatus.FetchingPages ||
                         q.Status == QueueStatus.Downloading ||
                         q.Status == QueueStatus.Validating ||
                         q.Status == QueueStatus.Packaging ||
                         q.Status == QueueStatus.Importing))
            .Select(q => new { q.Id, q.Status, q.ChapterId, q.Protocol })
            .ToListAsync(ct);

        var orphanedResolves = active
            .Where(q => q.Status == QueueStatus.Resolving && !_resolving.ContainsKey(q.Id))
            .ToList();
        var orphanedDownloads = active
            .Where(q => q.Status != QueueStatus.Resolving && !_inFlight.ContainsKey(q.Id) &&
                        !(q.Protocol == AcquisitionProtocol.Direct && q.Status == QueueStatus.Importing))
            .Select(q => q.Id)
            .ToList();

        var requeued = 0;
        // A release import may have placed some of its files, so the user decides. A request can be running one
        // as well as a worker.
        foreach (var import in active.Where(q => q is { Protocol: AcquisitionProtocol.Direct, Status: QueueStatus.Importing }))
        {
            requeued += await TorrentImportService.UnderImportGateAsync(async () => TorrentImportService.IsImportRunning(import.Id)
                ? 0
                : await db.DownloadQueue.Where(q => q.Id == import.Id && q.Status == QueueStatus.Importing)
                    .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.AwaitingImport), ct), ct);
        }

        if (orphanedDownloads.Count > 0)
        {
            // The status is re-checked in the same statement: a worker can settle a row between the
            // snapshot above and this write, and updating by id alone dragged a Completed row back
            // to Queued and downloaded it again.
            requeued += await db.DownloadQueue
                .Where(q => orphanedDownloads.Contains(q.Id) &&
                            (q.Status == QueueStatus.FetchingPages ||
                             q.Status == QueueStatus.Downloading ||
                             q.Status == QueueStatus.Validating ||
                             q.Status == QueueStatus.Packaging ||
                             q.Status == QueueStatus.Importing))
                .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Queued), ct);

            foreach (var id in orphanedDownloads)
            {
                await SignalAsync(id, ct);
            }
        }

        // A Resolving row has no mapping yet, so it isn't claimable — re-drive resolution rather than
        // flipping it to Queued. One with no chapter can never resolve against anything, so fail it
        // instead of sweeping the same row every tick forever.
        var unresolvable = orphanedResolves.Where(q => q.ChapterId is null).Select(q => q.Id).ToList();
        if (unresolvable.Count > 0)
        {
            // Counted as an attempt and given a backoff like any other failure. Failing it with
            // RetryCount 0 and no NextAttempt puts it straight back in RequeueEligibleFailuresAsync's
            // sights — the same job run would flip it to Queued again, and the row would cycle
            // between the two passes forever instead of settling.
            var rows = await db.DownloadQueue
                .Where(q => unresolvable.Contains(q.Id) && q.Status == QueueStatus.Resolving)
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                row.Status = QueueStatus.Failed;
                row.SetError("error.download.noChapterToResolve");
                row.RetryCount++;
                row.NextAttempt = NextRetryAttempt(row.RetryCount);
            }

            await db.SaveChangesAsync(ct);
        }

        foreach (var item in orphanedResolves)
        {
            if (item.ChapterId is { } chapterId)
            {
                _ = ResolveAndActivateAsync(item.Id, chapterId, CancellationToken.None);
            }
        }

        return requeued + orphanedResolves.Count;
    }

    /// <summary>
    /// Sets the manual dispatch order for a batch of active queue items. Ids not currently active
    /// (already completed/cancelled, or unknown) are ignored rather than erroring — the caller is
    /// reordering a snapshot that may have moved on since it was fetched.
    /// <para>
    /// The list is shown in claim order, class first, so a row moved across a class boundary would
    /// snap back. <paramref name="movedId"/>, the row the person moved, takes the class of the row now
    /// above it instead, or High when it went to the top: "move to top" means "next".
    /// </para>
    /// </summary>
    public async Task ReorderAsync(IReadOnlyList<int> orderedIds, CancellationToken ct = default, int? movedId = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var items = await db.DownloadQueue
            .Where(q => orderedIds.Contains(q.Id) &&
                        q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .ToDictionaryAsync(q => q.Id, ct);

        // The caller sends only the rows it shows (the first 200), so they are reordered among the places
        // they held in the whole active queue and every row is numbered again in that order. Numbering
        // the sent rows from 0 left the rest on old values that now overlapped them, and the queue
        // downloaded interleaved.
        var queue = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .OrderBy(q => q.Status == QueueStatus.AwaitingImport ? 0 : 1)
            .ThenBy(q => q.Priority)
            .ThenBy(q => q.SortOrder)
            .ThenBy(q => q.QueuedAt)
            .Select(q => new { q.Id, q.SortOrder })
            .ToListAsync(ct);
        // A row that finished between the two reads is in items but not in the queue; sending it would give it
        // a place nothing numbers.
        var active = queue.Select(q => q.Id).ToHashSet();
        var sent = new Queue<int>(orderedIds.Where(id => items.ContainsKey(id) && active.Contains(id)).Distinct());
        var order = queue.Select(q => items.ContainsKey(q.Id) ? sent.Dequeue() : q.Id).ToList();
        var current = queue.ToDictionary(q => q.Id, q => q.SortOrder);
        var renumbered = order.Select((id, index) => (Id: id, SortOrder: index))
            .Where(r => current[r.Id] != r.SortOrder)
            .ToList();
        var untracked = renumbered.Select(r => r.Id).Where(id => !items.ContainsKey(id)).ToList();
        foreach (var chunk in untracked.Chunk(500))
        {
            foreach (var row in await db.DownloadQueue.Where(q => chunk.Contains(q.Id)).ToListAsync(ct))
            {
                items[row.Id] = row;
            }
        }

        foreach (var (id, sortOrder) in renumbered)
        {
            if (items.TryGetValue(id, out var item))
            {
                item.SortOrder = sortOrder;
            }
        }

        // A moved row the caller did not send (a stale list) was not placed by this call, so it keeps its class.
        if (movedId is { } moved && orderedIds.Contains(moved) && items.TryGetValue(moved, out var movedItem))
        {
            // Parked imports list first whatever their class (QueueController.List), so they say nothing about it.
            var above = orderedIds.TakeWhile(id => id != moved)
                .Select(id => items.GetValueOrDefault(id))
                .LastOrDefault(item => item is not null && item.Status != QueueStatus.AwaitingImport);
            movedItem.Priority = above?.Priority ?? QueuePriority.High;
        }

        await db.SaveChangesAsync(ct);
    }

    private static readonly TimeSpan MaxRetryBackoff = TimeSpan.FromHours(6);

    /// <summary>
    /// Escalating backoff for the automatic Failed-item retry sweep: 5m → 10m → 20m ... capped at
    /// 6h. Mirrors the shape of <see cref="EnterRateLimitCooldown"/> but keyed per-item off
    /// <c>RetryCount</c> rather than per-tracker, since a Failed item's cause (bad chapter, dead
    /// source) isn't necessarily a rate limit.
    /// </summary>
    public DateTime NextRetryAttempt(int retryCount)
    {
        var seconds = Math.Min(
            300 * Math.Pow(2, Math.Max(retryCount - 1, 0)),
            MaxRetryBackoff.TotalSeconds);
        return time.GetUtcNow().UtcDateTime.AddSeconds(seconds);
    }

    /// <summary>Failures no retry can change, which <see cref="RequeueEligibleFailuresAsync"/> never picks up.</summary>
    public static readonly string[] PermanentErrorKeys =
    [
        "error.download.upgradeTargetGone", ReleaseRefusedException.DirectGone, ReleaseRefusedException.DirectChanged,
        "error.torrentImport.noComicsEmpty", "error.torrentImport.noComicsOfType", DownloadFailureReason.VolumeContentsDiffer,
    ];

    /// <summary>
    /// Failures the automatic retry would only repeat, but which the user can clear (logging in or buying
    /// the chapter in Suwayomi's WebView), so a retry somebody asks for still picks them up.
    /// </summary>
    public static readonly string[] ManualRetryOnlyErrorKeys = [DownloadFailureReason.NeedsPurchase];

    /// <summary>Failures that say something about the source the row was on, which another source might not repeat.</summary>
    private static readonly string[] SourceSideErrorKeys =
    [
        DownloadFailureReason.SourceRejected, DownloadFailureReason.SourceError, DownloadFailureReason.Network,
        DownloadFailureReason.ChallengeNotSolved, DownloadFailureReason.Unexpected, DownloadFailureReason.GhostChapter,
        "error.download.noPages",
        "error.download.invalidPage", "error.download.noMoreSources", "error.download.itemTimedOut",
    ];

    /// <summary>
    /// A retry somebody asks for sends a row that failed on its source back through the resolve when that
    /// source is no longer the chapter's first choice, say a source that was off when the chapter was
    /// queued is on again. Without this the row keeps the mapping it fell through to and replays the same
    /// failure. The first choice is taken among the mappings that list the chapter, so a chapter only the
    /// fallback carries keeps it. A pin, a health repair and an upgrade keep their source, and a paywall
    /// keeps its source too, since buying the chapter there is what the manual retry is for.
    /// </summary>
    /// <returns>
    /// The rows that stopped being Failed while this looked (a sweep or a worker got there first), which
    /// the caller must not retry. The release is a conditional update, so such a row is left untouched.
    /// </returns>
    public async Task<HashSet<int>> ReleaseOutrankedSourcesAsync(
        MakiDbContext db, IReadOnlyCollection<DownloadQueueItem> items, CancellationToken ct)
    {
        var candidates = items
            .Where(q => q.Protocol == AcquisitionProtocol.Scraper && q.SourceMappingId != null && q.ChapterId != null &&
                        q.PreferredMappingId == null && q.HealthOperationId == null && q.UpgradeInfoJson == null &&
                        q.Origin != DownloadOrigin.Upgrade && q.ErrorKey is { } key && SourceSideErrorKeys.Contains(key))
            .ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        var held = await HeldSourcesAsync(ct);
        var chapterIds = candidates.Select(q => q.ChapterId!.Value).Distinct().ToList();
        var listedOn = (await db.ChapterSourceLinks
                .Where(l => chapterIds.Contains(l.ChapterId))
                .Select(l => new { l.ChapterId, l.SourceMappingId })
                .ToListAsync(ct))
            .ToLookup(l => l.ChapterId, l => l.SourceMappingId);
        var chaptersOf = candidates.ToLookup(q => q.SeriesId, q => q.ChapterId!.Value);
        var orders = new Dictionary<int, ChapterSourceOrder>();
        var gone = new HashSet<int>();
        foreach (var item in candidates)
        {
            if (!orders.TryGetValue(item.SeriesId, out var seriesOrder))
            {
                seriesOrder = await sourceResolver.CandidateOrderAsync(
                    db, item.SeriesId, [.. chaptersOf[item.SeriesId].Distinct()], held, ct);
                orders[item.SeriesId] = seriesOrder;
            }

            var order = seriesOrder.For(item.ChapterId!.Value);
            var listing = listedOn[item.ChapterId.Value].ToHashSet();
            var first = order.FirstOrDefault(m => listing.Contains(m.Id)) ?? order.FirstOrDefault();
            if (first is null || first.Id == item.SourceMappingId)
            {
                continue;
            }

            var mappingId = item.SourceMappingId;
            var released = await db.DownloadQueue
                .Where(q => q.Id == item.Id && q.Status == QueueStatus.Failed && q.SourceMappingId == mappingId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(q => q.SourceMappingId, (int?)null)
                    .SetProperty(q => q.SourceChapterId, (string?)null), ct);
            if (released == 0)
            {
                gone.Add(item.Id);
                continue;
            }

            item.SourceMapping = null;
            item.SourceMappingId = null;
            item.SourceChapterId = null;
        }

        return gone;
    }

    /// <summary>The source name <see cref="QueueItemDto"/> shows for a torrent grab, which has no mapping.</summary>
    public const string TorrentSourceName = "torrent";

    /// <summary>The source name shown for a scraper row whose mapping is gone or was never resolved.</summary>
    public const string UnknownSourceName = "?";

    /// <summary>
    /// Failed rows, optionally narrowed to one failure key and/or one source as the queue lists it
    /// (a source name, <see cref="TorrentSourceName"/> or <see cref="UnknownSourceName"/>).
    /// </summary>
    public static IQueryable<DownloadQueueItem> FailedWhere(
        IQueryable<DownloadQueueItem> query, string? reasonKey, string? source)
    {
        query = query.Where(q => q.Status == QueueStatus.Failed);
        if (!string.IsNullOrEmpty(reasonKey))
        {
            query = query.Where(q => q.ErrorKey == reasonKey);
        }

        if (string.IsNullOrEmpty(source))
        {
            return query;
        }

        return source switch
        {
            TorrentSourceName => query.Where(q => q.Protocol == AcquisitionProtocol.Torrent),
            UnknownSourceName => query.Where(q => q.Protocol != AcquisitionProtocol.Torrent && q.SourceMapping == null),
            _ => query.Where(q => q.SourceMapping != null && q.SourceMapping.SourceName == source),
        };
    }

    /// <summary>
    /// Re-queues Failed scraper and direct items whose backoff has elapsed and whose attempt count is still
    /// under <paramref name="maxAttempts"/>. Torrent items are excluded — they're tracked
    /// externally by <c>CompletedDownloadJob</c> against the download client, and re-signalling one
    /// wouldn't resubmit the grab. A plain download whose chapter got a file or was removed on purpose
    /// after the row was queued is stale and stays Failed. Returns the number re-queued.
    /// </summary>
    public Task<int> RequeueEligibleFailuresAsync(int maxAttempts, CancellationToken ct = default) =>
        RequeueFailuresAsync(maxAttempts, null, null, manual: false, callerScope: null, ct);

    /// <summary>
    /// A retry somebody asked for: every Failed scraper and direct item, narrowed by failure key and/or source,
    /// whatever its attempt count or backoff, the way the single-item retry ignores both.
    /// <paramref name="callerScope"/> is the request's, so a caller limited to some root folders
    /// retries only the rows they can see.
    /// </summary>
    public Task<int> RetryFailedAsync(
        string? reasonKey, string? source, DataScope callerScope, CancellationToken ct = default) =>
        RequeueFailuresAsync(int.MaxValue, reasonKey, source, manual: true, callerScope, ct);

    private async Task<int> RequeueFailuresAsync(
        int maxAttempts, string? reasonKey, string? source, bool manual, DataScope? callerScope, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        if (callerScope is { Unrestricted: false })
        {
            db.Scope.SetUser(callerScope.UserId, callerScope.AllRootFolders);
        }
        var events = scope.ServiceProvider.GetRequiredService<EventBroadcaster>();

        var now = time.GetUtcNow().UtcDateTime;
        string[] skipped = manual ? PermanentErrorKeys : [.. PermanentErrorKeys, .. ManualRetryOnlyErrorKeys];
        var eligible = await FailedWhere(db.DownloadQueue, reasonKey, source)
            .Include(q => q.Chapter)
            .Include(q => q.Series)
            .Include(q => q.SourceMapping)
            .Where(q => q.Protocol != AcquisitionProtocol.Torrent &&
                        q.HealthOperationId == null &&
                        q.Series!.ArchivedAt == null &&
                        q.RetryCount < maxAttempts &&
                        (q.ErrorKey == null || !skipped.Contains(q.ErrorKey)) &&
                        (manual || q.NextAttempt == null || q.NextAttempt <= now) &&
                        (q.ChapterId == null || !db.DownloadQueue.Any(o => o.ActiveChapterId == q.ChapterId)) &&
                        // An archive grabbed again since is the newer row's business, however that one ended.
                        // VolumeSubstitution.RetriesAsync answers the same question for one row.
                        (q.Protocol != AcquisitionProtocol.Direct || !db.DownloadQueue.Any(o =>
                            o.Id > q.Id && o.Protocol == AcquisitionProtocol.Direct && o.SeriesId == q.SeriesId &&
                            o.SourceMappingId == q.SourceMappingId && o.SourceChapterId == q.SourceChapterId)) &&
                        (q.UpgradeInfoJson != null || q.Chapter == null || !(
                            (q.Chapter.ChapterFile != null && q.Chapter.ChapterFile.DateAdded >= q.QueuedAt) ||
                            (q.Chapter.FileRemovedAt != null && q.Chapter.FileRemovedAt >= q.QueuedAt))))
            .ToListAsync(ct);

        // A volume taken in place of chapters is of no use once they are all here, queued or no longer wanted.
        foreach (var volume in eligible.Where(q => q.Protocol == AcquisitionProtocol.Direct).ToList())
        {
            if (TorrentUpgradeService.ParseRelease(volume.ReleaseInfoJson)?.RequestedChapterIds is { } requested &&
                (await DirectReleaseService.StillNeededAsync(db, volume.SeriesId, requested, ct)).Count == 0)
            {
                eligible.Remove(volume);
            }
        }

        // A chapter can hold several failed rows from separate enqueues, and only one may go active.
        eligible = eligible
            .GroupBy(q => q.ChapterId is { } chapterId ? (long)chapterId : -q.Id)
            .Select(g => g.MaxBy(q => q.Id)!)
            .ToList();

        if (manual)
        {
            var gone = await ReleaseOutrankedSourcesAsync(db, eligible, ct);
            eligible.RemoveAll(q => gone.Contains(q.Id));
        }

        var requeued = new List<DownloadQueueItem>();
        foreach (var item in eligible)
        {
            // Land straight in RateLimited, not a "Queued" that never explains itself, if this
            // item's tracker is already cooling down from some other item's rate limit.
            var cooldownUntil = item.SourceMapping is { } mapping ? CooldownUntil(mapping.SourceName) : null;
            item.Status = cooldownUntil is null ? QueueStatus.Queued : QueueStatus.RateLimited;
            item.NextAttempt = cooldownUntil;
            if (cooldownUntil is null)
            {
                item.ClearError();
            }
            else
            {
                item.SetError("error.download.rateLimited", new { source = item.SourceMapping!.SourceName });
            }

            if (await SaveRequeueAsync(db, item, ct))
            {
                requeued.Add(item);
            }
        }

        foreach (var item in requeued)
        {
            await SignalAsync(item.Id, ct);
            if (item.Series is { } series)
            {
                await events.QueueUpdated(QueueItemDto.FromEntity(
                    item, item.Chapter, series, item.SourceMapping?.SourceName ?? "?"));
            }
        }

        return requeued.Count;
    }

    /// <summary>
    /// Writes a retried row's status, next attempt and error columns, set on <paramref name="item"/> by the
    /// caller, only while the row is still Failed: a sweep, a bulk retry or a worker may have taken it since
    /// it was read, and a plain save would hand a claimed row to a second worker. False when it is no longer
    /// Failed, or its chapter or archive went active on another row meanwhile (the one-active-row index, and
    /// <see cref="DirectReleaseService.QueueGate"/>), a volume that brings the chapter included.
    /// </summary>
    public static async Task<bool> SaveRequeueAsync(MakiDbContext db, DownloadQueueItem item, CancellationToken ct)
    {
        if (item.Protocol == AcquisitionProtocol.Torrent)
        {
            return await WriteRequeueAsync(db, item, ct);
        }

        await DirectReleaseService.QueueGate.WaitAsync(ct);
        try
        {
            var taken = item.Protocol == AcquisitionProtocol.Direct
                ? await DirectReleaseService.OnQueue(db, item.SeriesId, item.SourceMappingId, item.SourceChapterId).AnyAsync(ct)
                : await DirectReleaseService.CoversAsync(db, item, ct);
            return !taken && await WriteRequeueAsync(db, item, ct);
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }
    }

    private static async Task<bool> WriteRequeueAsync(MakiDbContext db, DownloadQueueItem item, CancellationToken ct)
    {
        var (id, status, nextAttempt) = (item.Id, item.Status, item.NextAttempt);
        var (key, args, message) = (item.ErrorKey, item.ErrorParamsJson, item.ErrorMessage);
        try
        {
            return await db.DownloadQueue
                .Where(q => q.Id == id && q.Status == QueueStatus.Failed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(q => q.Status, status)
                    .SetProperty(q => q.NextAttempt, nextAttempt)
                    .SetProperty(q => q.ErrorKey, key)
                    .SetProperty(q => q.ErrorParamsJson, args)
                    .SetProperty(q => q.ErrorMessage, message), ct) > 0;
        }
        catch (Exception ex) when (DbErrors.IsUniqueViolation(ex))
        {
            return false;
        }
    }
}

/// <summary>An enqueue refused for a reason the caller can show, with its catalogue key.</summary>
public sealed class EnqueueRefusedException(string key, string message) : InvalidOperationException(message)
{
    public const string ChapterGone = "error.download.chapterGone";
    public const string HealthReview = "error.download.healthReviewActive";
    public const string NoMapping = "error.download.noEnabledMapping";

    public string Key { get; } = key;
}
