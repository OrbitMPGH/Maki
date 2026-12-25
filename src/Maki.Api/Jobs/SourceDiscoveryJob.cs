using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Sources.Suwayomi;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Looks for sources that library series are not linked to yet: sources added since a series was
/// matched, and sites that have picked it up since. Matching at add time asks every source once; this
/// asks again on a schedule per (series, source) pair (<see cref="SourceDiscoverySchedule"/>), a few
/// pairs per source per run (<see cref="SourceDiscoveryPlanner"/>), so the load on any one site stays
/// small however big the library is. A source with no search state for a series has never been asked
/// about it, which is how a new source gets searched without any hook on adding or enabling one.
/// <para>
/// A link it makes lists that mapping's chapters and queues only the newly created wanted ones,
/// through the monitored refresh's own rules (bulk hold, Smart, volume holds). It never sets
/// <c>SourceMatchPending</c>, so the series page shows no spinner and nothing asks the user to link
/// by hand.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public sealed class SourceDiscoveryJob(
    IServiceScopeFactory scopeFactory,
    SourceRegistry registry,
    SourceAvailability availability,
    SourceMatchQueue matchQueue,
    DownloadQueueService downloads,
    SourceDiscoveryGovernor governor,
    IAppSettings settings,
    InboxService inbox,
    EventBroadcaster events,
    TimeProvider time,
    ILogger<SourceDiscoveryJob> logger,
    ArtifactBuildGate? artifacts = null) : IJob
{
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(30);

    /// <summary>A run stops starting new series after this long; what it did not reach stays due.</summary>
    internal static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);

    /// <summary>Sources searched at once for one series. Add-time matching keeps its six.</summary>
    internal const int MaxParallelSources = 2;

    /// <summary>First-listing retries per run.</summary>
    internal const int MaxListingRetries = 5;

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        if (await settings.GetAsync(SettingKeys.SourcesDiscovery, ct) == "false")
        {
            return;
        }

        // Never beside the monitored refresh or a startup artifact build: both are the heaviest work an
        // instance does, and the refresh talks to the same sites. Checked again before each series,
        // since the refresh's own schedule can start it while a run is under way.
        async Task<bool> HeavyWorkRunning(CancellationToken token) =>
            artifacts is { IsIdle: false } ||
            (await context.Scheduler.GetCurrentlyExecutingJobs(token))
                .Any(job => job.JobDetail.JobType == typeof(RefreshMonitoredSeriesJob));

        if (await HeavyWorkRunning(ct))
        {
            logger.LogDebug("Source discovery skipped this run: other heavy work is running");
            return;
        }

        await RunAsync(ct, HeavyWorkRunning);
    }

    /// <param name="yieldNow">Asked before each series; true ends the run, and what it did not reach stays due.</param>
    internal async Task RunAsync(CancellationToken ct, Func<CancellationToken, Task<bool>>? yieldNow = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        var token = deadline.Token;

        var run = governor.NextRun();
        var now = time.GetUtcNow().UtcDateTime;
        // Items in flight, not Busy: Busy reads true until the worker's first empty claim after a start.
        var busy = downloads.HasActiveWork;
        var disabled = await availability.DisabledAsync(ct);
        var languages = await SourceLanguagePreference.LoadAsync(settings, ct);
        var ordered = SourceLanguagePreference.Rank(
            SourceMatchService.OrderSources(registry.All, await settings.GetAsync(SettingKeys.SourcePriorityOrder, ct)),
            languages);
        foreach (var source in ordered)
        {
            if (await SourceAvailability.LacksLoginAsync(source, ct))
            {
                disabled.Add(source.Name);
            }
        }

        var sources = ordered
            .Where(s => !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase)
                        && SourceMatchService.IsSearchable(s)
                        && downloads.CooldownRemaining(s.Name) <= TimeSpan.Zero)
            .Select(s => new DiscoverySource(s.Name, s.SearchIsCostly, s is SuwayomiSource, governor.Cap(s.Name)))
            .ToList();
        if (sources.Count == 0)
        {
            return;
        }

        var byName = sources.ToDictionary(s => SourceDiscoveryPlanner.Key(s.Name));
        var spent = new Dictionary<string, int>();
        var usedCostly = false;

        try
        {
            usedCostly |= await RetryFirstListingsAsync(byName, spent, busy, now, token);

            List<DiscoveryPair> pairs;
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var (series, mapped, states) = await LoadAsync(db, disabled, ct);
                pairs = SourceDiscoveryPlanner.Plan(
                    sources, series, mapped, states, spent, now, run, governor.Rotation(run), busy);
            }

            if (pairs.Count == 0)
            {
                return;
            }

            usedCostly |= pairs.Any(p => byName[SourceDiscoveryPlanner.Key(p.SourceName)].Costly);
            var linked = 0;
            var searched = 0;
            foreach (var group in pairs.GroupBy(p => p.SeriesId))
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                if (yieldNow is not null && await yieldNow(token))
                {
                    logger.LogInformation("Source discovery stopped early: the monitored refresh or an artifact build started");
                    break;
                }

                var pairsOfSeries = group.ToList();
                searched += pairsOfSeries.Count;
                linked += await DiscoverForSeriesAsync(group.Key, pairsOfSeries, token);
            }

            logger.LogInformation(
                "Source discovery searched {Pairs} source(s) across {Series} series and linked {Linked}",
                searched, pairs.Select(p => p.SeriesId).Distinct().Count(), linked);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Source discovery reached its {Minutes}-minute limit; the rest stays due", Deadline.TotalMinutes);
        }
        finally
        {
            if (usedCostly)
            {
                // A costly search may have started a headless browser; hand it back the way the
                // monitored refresh does once nothing else needs it.
                using var scope = scopeFactory.CreateScope();
                await ActivatorUtilities.CreateInstance<RefreshMonitoredSeriesJob>(scope.ServiceProvider)
                    .ReleaseBrowsersIfIdleAsync();
            }
        }
    }

    /// <summary>Eligible series with their rank, every (series, source) pair that has a mapping, and every search state.</summary>
    internal async Task<(List<DiscoveryCandidate> Series, HashSet<(int, string)> Mapped, Dictionary<(int, string), DiscoveryState> States)>
        LoadAsync(MakiDbContext db, List<string> disabled, CancellationToken ct)
    {
        var registered = registry.All.Select(s => s.Name).ToList();
        var rows = await db.Series.AsNoTracking()
            .Active()
            .Where(s => !s.SourceMatchPending && s.PendingImportLink == PendingImportLink.None)
            .Select(s => new
            {
                s.Id,
                Live = s.SourceMappings.Any(m =>
                    m.Enabled && !disabled.Contains(m.SourceName) && registered.Contains(m.SourceName)),
                Erroring = s.SourceMappings.Any(m =>
                    m.Enabled && m.LastError != null && !disabled.Contains(m.SourceName) && registered.Contains(m.SourceName)),
                Missing = db.Chapters.Any(c =>
                    c.SeriesId == s.Id && c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null),
                Unfinished = s.Status != SeriesStatus.Completed
                             || s.TotalChapters == null
                             || !db.Chapters.Any(c => c.SeriesId == s.Id && c.Number >= s.TotalChapters)
            })
            // A finished series with everything it wants on disk has nothing a new source could give,
            // even when none of its own sources work any more.
            .Where(s => s.Unfinished || s.Missing)
            .ToListAsync(ct);
        var series = rows
            .Select(s => new DiscoveryCandidate(s.Id, !s.Live ? 0 : s.Missing || s.Erroring ? 1 : 2))
            .ToList();

        var mapped = (await db.SourceMappings.AsNoTracking()
                .Select(m => new { m.SeriesId, m.SourceName })
                .ToListAsync(ct))
            .Select(m => (m.SeriesId, SourceDiscoveryPlanner.Key(m.SourceName)))
            .ToHashSet();

        var states = new Dictionary<(int, string), DiscoveryState>();
        foreach (var s in await db.SourceSearchStates.AsNoTracking()
                     .Select(s => new { s.SeriesId, s.SourceName, s.NextSearchAt, s.NoMatchStreak })
                     .ToListAsync(ct))
        {
            states[(s.SeriesId, SourceDiscoveryPlanner.Key(s.SourceName))] = new DiscoveryState(s.NextSearchAt, s.NoMatchStreak);
        }

        return (series, mapped, states);
    }

    /// <returns>How many sources it linked.</returns>
    private async Task<int> DiscoverForSeriesAsync(int seriesId, List<DiscoveryPair> pairs, CancellationToken ct)
    {
        // A source paused since the plan was made (it failed on an earlier series of this run) is left alone.
        pairs = [.. pairs.Where(p => governor.Cap(p.SourceName) != 0)];
        if (pairs.Count == 0)
        {
            return 0;
        }

        // The same claim the match worker takes, so a manual Auto-match and discovery never run one
        // series side by side; whichever comes second waits or, here, skips.
        var claim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!matchQueue.TryBeginMatch(seriesId, claim.Task))
        {
            return 0;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var series = await db.Series.Include(s => s.SourceMappings).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
            if (series is null || series.ArchivedAt is not null || series.SourceMatchPending ||
                series.PendingImportLink != PendingImportLink.None)
            {
                return 0;
            }

            var matcher = scope.ServiceProvider.GetRequiredService<SourceMatchService>();
            var result = await matcher.MatchAsync(series, new SourceMatchService.MatchScope
            {
                Only = pairs.Select(p => p.SourceName).ToHashSet(StringComparer.OrdinalIgnoreCase),
                MainTitleOnly = pairs.Where(p => !p.FullSearch).Select(p => p.SourceName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                Discovery = true,
                MaxParallel = MaxParallelSources
            }, null, ct);

            foreach (var name in result.Failed)
            {
                governor.Failed(name);
            }

            foreach (var name in result.Answered)
            {
                governor.Answered(name);
            }

            if (result.Added.Count > 0)
            {
                await LinkedAsync(scope.ServiceProvider, db, series, result.Added, ct);
            }

            return result.Added.Count;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Source discovery failed for series {SeriesId}", seriesId);
            return 0;
        }
        finally
        {
            matchQueue.EndMatch(seriesId);
            claim.SetResult();
        }
    }

    /// <summary>
    /// Lists the new mappings' chapters, queues the newly created wanted ones, and tells the series'
    /// trackers. A listing that fails is retried by a later run (<see cref="RetryFirstListingsAsync"/>).
    /// </summary>
    private async Task LinkedAsync(
        IServiceProvider services, MakiDbContext db, Series series, List<SourceMapping> added, CancellationToken ct)
    {
        var ids = added.Select(m => m.Id).ToList();
        logger.LogInformation("Source discovery linked {Title} to {Sources}",
            series.Title, string.Join(", ", added.Select(m => m.SourceName)));

        var newChapterIds = await ListAsync(services, series.Id, ids, ct);

        try
        {
            await events.SourcesDiscovered(series.Id, series.RootFolderId);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not push sourcesDiscovered for series {SeriesId}", series.Id);
        }

        var names = string.Join(", ", added.Select(m => registry.Find(m.SourceName)?.DisplayName ?? m.SourceName));
        inbox.Raise(InboxEventType.SourceMatchFinished, new InboxMessage(
                Key: "inbox.sourceMatch.discovered",
                // Source names are product names and are never translated, so joining them here is safe.
                Params: InboxMessage.Args(new { sources = names }),
                Level: NotificationLevel.Info,
                SeriesId: series.Id,
                Url: $"/series/{series.Id}"),
            InboxAudience.SeriesTrackers(series.Id, series.RootFolderId));

        await QueueAsync(services, db, series.Id, newChapterIds, ct);
    }

    /// <summary>
    /// Lists <paramref name="mappingIds"/> and returns the chapters that created. A mapping still without
    /// a snapshot afterwards gets its next try planned: one hour, then about as long again as it has
    /// been waiting, up to a day.
    /// </summary>
    private async Task<List<int>> ListAsync(
        IServiceProvider services, int seriesId, List<int> mappingIds, CancellationToken ct)
    {
        List<int> created = [];
        try
        {
            created = await services.GetRequiredService<ChapterSyncService>().SyncMappingsAsync(seriesId, mappingIds, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Listing the chapters of discovered source(s) for series {SeriesId} failed", seriesId);
        }

        // A successful listing clears the retry time itself (ChapterSyncService). The rest get their next
        // try, written through a fresh context: a sync that failed mid-save can leave the shared one
        // holding rows that would fail again.
        try
        {
            using var scope = scopeFactory.CreateScope();
            var fresh = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var mapping in await fresh.SourceMappings
                         .Where(m => mappingIds.Contains(m.Id) && m.ChapterSnapshotAt == null)
                         .ToListAsync(CancellationToken.None))
            {
                var waited = now - (mapping.DiscoveredAt ?? now);
                mapping.ListingRetryAt = now + TimeSpan.FromTicks(
                    Math.Clamp(waited.Ticks, TimeSpan.FromHours(1).Ticks, TimeSpan.FromDays(1).Ticks));
            }

            await fresh.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not plan the next listing of discovered source(s) for series {SeriesId}", seriesId);
        }

        return created;
    }

    private async Task QueueAsync(
        IServiceProvider services, MakiDbContext db, int seriesId, List<int> newChapterIds, CancellationToken ct)
    {
        if (newChapterIds.Count == 0)
        {
            return;
        }

        try
        {
            await ActivatorUtilities.CreateInstance<RefreshMonitoredSeriesJob>(services)
                .QueueNewChaptersAsync(services, db, seriesId, newChapterIds, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Queueing chapters from discovered source(s) for series {SeriesId} failed", seriesId);
        }
    }

    /// <summary>
    /// Retries the first listing of discovered mappings that never got one, before any new search, and
    /// counts each against its source's allowance. Bounded, gated like a search, and paced per mapping
    /// by <see cref="SourceMapping.ListingRetryAt"/>, so a site that keeps failing is not asked every run.
    /// </summary>
    /// <returns>Whether a costly source was asked.</returns>
    private async Task<bool> RetryFirstListingsAsync(
        Dictionary<string, DiscoverySource> sources, Dictionary<string, int> spent, bool busy, DateTime now, CancellationToken ct)
    {
        // Only sources this run may use, so retries owed to a switched-off or paused source cannot
        // fill the window and starve everyone else's.
        var usable = sources.Values
            .Where(s => SourceDiscoveryPlanner.Allowance(s, busy) > 0)
            .Select(s => s.Name)
            .ToList();
        List<(int Id, int SeriesId, string SourceName)> due;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            due = (await db.SourceMappings.AsNoTracking()
                    .Where(m => usable.Contains(m.SourceName))
                    .Where(m => m.DiscoveredAt != null && m.ChapterSnapshotAt == null && m.Enabled &&
                                m.ListingRetryAt != null && m.ListingRetryAt <= now &&
                                m.Series!.ArchivedAt == null && m.Series.PendingImportLink == PendingImportLink.None)
                    .OrderBy(m => m.ListingRetryAt)
                    .Select(m => new { m.Id, m.SeriesId, m.SourceName })
                    .Take(MaxListingRetries * 4)
                    .ToListAsync(ct))
                .Select(m => (m.Id, m.SeriesId, m.SourceName))
                .ToList();
        }

        var usedCostly = false;
        var tried = 0;
        var suwayomi = 0;
        foreach (var (id, seriesId, sourceName) in due)
        {
            var key = SourceDiscoveryPlanner.Key(sourceName);
            if (tried >= MaxListingRetries || ct.IsCancellationRequested ||
                !sources.TryGetValue(key, out var source) ||
                SourceDiscoveryPlanner.Allowance(source, busy) - spent.GetValueOrDefault(key) <= 0 ||
                (source.Suwayomi && suwayomi >= SourceDiscoveryPlanner.SuwayomiPerRun))
            {
                continue;
            }

            var claim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!matchQueue.TryBeginMatch(seriesId, claim.Task))
            {
                continue;
            }

            try
            {
                tried++;
                suwayomi += source.Suwayomi ? 1 : 0;
                spent[key] = spent.GetValueOrDefault(key) + 1;
                usedCostly |= source.Costly;
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var created = await ListAsync(scope.ServiceProvider, seriesId, [id], ct);
                await QueueAsync(scope.ServiceProvider, db, seriesId, created, ct);
            }
            finally
            {
                matchQueue.EndMatch(seriesId);
                claim.SetResult();
            }
        }

        return usedCostly;
    }
}
