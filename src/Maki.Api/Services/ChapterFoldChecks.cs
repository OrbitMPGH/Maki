using System.Collections.Concurrent;
using Maki.Api.Jobs;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Services;

/// <summary>Live progress of the post-match split-chapter fold check for one series.</summary>
/// <param name="Phase">"counting", "comparing", "folding", or "done".</param>
public sealed record FoldCheckSnapshot(
    bool Running,
    string Phase,
    int Counted,
    int Hashed,
    int Folded,
    DateTime StartedAtUtc,
    DateTime? FinishedAtUtc);

/// <summary>
/// The fold check for one series, right after it is matched: counts the pages its split floors wait
/// on, hashes the pages the merges those counts nominate wait on, and folds what the pages confirm,
/// instead of leaving that to the two-hourly job. Smart Download
/// waits for it like it waits for the source scout (<see cref="SmartDownloadJob.WaitsForMeasurementAsync"/>),
/// so the first batch already knows which part rows are part of a whole and which source is best for it.
/// A check never holds a series past <see cref="Deadline"/>: whatever is still open then (a failing
/// source) downloads as it would without folds, and the job picks it up later.
/// </summary>
public sealed class ChapterFoldChecks(IServiceScopeFactory scopes, ILogger<ChapterFoldChecks> logger)
{
    public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(15);

    /// <summary>Chapters counted, and chapters hashed, per round; rounds repeat while they make progress.</summary>
    public const int ChaptersPerRound = 40;

    private readonly ConcurrentDictionary<int, byte> _running = new();

    private readonly ConcurrentDictionary<int, byte> _expected = new();

    private readonly ConcurrentDictionary<int, FoldCheckSnapshot> _snapshots = new();

    public bool Running(int seriesId) => _running.ContainsKey(seriesId) || _expected.ContainsKey(seriesId);

    public FoldCheckSnapshot? Snapshot(int seriesId) => _snapshots.GetValueOrDefault(seriesId);

    /// <summary>
    /// Holds Smart for a series whose check starts once its match sync is saved, so a Smart tick between
    /// that save and <see cref="Start"/> cannot queue the parts. <see cref="Forget"/> lets go without one.
    /// </summary>
    public void Expect(int seriesId) => _expected.TryAdd(seriesId, 0);

    public void Forget(int seriesId) => _expected.TryRemove(seriesId, out _);

    public void Start(int seriesId)
    {
        if (_running.TryAdd(seriesId, 0))
        {
            _snapshots[seriesId] = new FoldCheckSnapshot(true, "counting", 0, 0, 0, DateTime.UtcNow, null);
            _ = Task.Run(() => RunAsync(seriesId));
        }

        _expected.TryRemove(seriesId, out _);
    }

    private void UpdateSnapshot(int seriesId, Func<FoldCheckSnapshot, FoldCheckSnapshot> update)
    {
        _snapshots.AddOrUpdate(
            seriesId,
            _ => update(new FoldCheckSnapshot(true, "counting", 0, 0, 0, DateTime.UtcNow, null)),
            (_, existing) => update(existing));
    }

    private async Task RunAsync(int seriesId)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        try
        {
            await CheckAsync(seriesId, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            logger.LogInformation("The fold check of series {SeriesId} ran out of time; the rest waits for the page hash job", seriesId);
            try
            {
                // What the rounds so far settled still folds now, not at the job's next run.
                using var last = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await FoldAsync(seriesId, last.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not fold the checked chapters of series {SeriesId}", seriesId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The fold check of series {SeriesId} failed", seriesId);
        }
        finally
        {
            // Marked done while this run still holds the series, so a check started right after cannot
            // have its fresh snapshot overwritten.
            UpdateSnapshot(seriesId, s => s with { Running = false, Phase = "done", FinishedAtUtc = DateTime.UtcNow });
            _running.TryRemove(seriesId, out _);
            await TriggerSmartAsync(seriesId);
        }
    }

    /// <summary>The check itself, awaited; also what tests call.</summary>
    internal async Task CheckAsync(int seriesId, CancellationToken ct)
    {
        // Each round folds what it settled, so a slow source (one browser page per chapter) holds back
        // only the floors it has not reached yet.
        while (true)
        {
            int progress;
            using (var scope = scopes.CreateScope())
            {
                UpdateSnapshot(seriesId, s => s with { Phase = "counting" });
                var counts = await scope.ServiceProvider.GetRequiredService<ChapterPageCountService>()
                    .RunAsync(ChaptersPerRound, ct, seriesId);
                if (counts.Counted > 0)
                {
                    UpdateSnapshot(seriesId, s => s with { Counted = s.Counted + counts.Counted });
                }

                UpdateSnapshot(seriesId, s => s with { Phase = "comparing" });
                var hashes = await scope.ServiceProvider.GetRequiredService<ChapterPageHashService>()
                    .RunAsync(ChaptersPerRound, ct, seriesId);
                if (hashes.Hashed > 0)
                {
                    UpdateSnapshot(seriesId, s => s with { Hashed = s.Hashed + hashes.Hashed });
                }

                progress = counts.Counted + hashes.Hashed;
            }

            UpdateSnapshot(seriesId, s => s with { Phase = "folding" });
            await FoldAsync(seriesId, ct);
            if (progress == 0)
            {
                break;
            }
        }
    }

    private async Task FoldAsync(int seriesId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var newlyWanted = new List<(int SeriesId, int ChapterId)>();
        var folded = await scope.ServiceProvider.GetRequiredService<ChapterFoldService>()
            .ApplyAsync(seriesId, ct, newlyWanted: newlyWanted);
        await RefreshMonitoredSeriesJob.QueueJoinedAsync(
            scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<MakiDbContext>(), newlyWanted, logger, ct);
        if (folded > 0)
        {
            UpdateSnapshot(seriesId, s => s with { Folded = s.Folded + folded });
            logger.LogInformation("Folded {Count} split chapter(s) of series {SeriesId} after matching", folded, seriesId);
        }
    }

    private async Task TriggerSmartAsync(int seriesId)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (await db.Series.AnyAsync(s => s.Id == seriesId && s.MonitorNewItems == NewChapterMonitorMode.Smart) &&
                scope.ServiceProvider.GetService<ISchedulerFactory>() is { } schedulers)
            {
                await SmartDownloadJob.TriggerAsync(schedulers, logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not trigger Smart Download after the fold check of series {SeriesId}", seriesId);
        }
    }
}
