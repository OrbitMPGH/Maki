namespace Maki.Api.Services;

public sealed record FoldCheckSnapshot(bool Running, string Phase, int Counted, int Hashed, int Folded, DateTime StartedAtUtc, DateTime? FinishedAtUtc);

public sealed class ChapterFoldChecks(IServiceScopeFactory scopes, ILogger<ChapterFoldChecks> logger) {
    public static readonly TimeSpan Deadline = Mins(15);
    public const int ChaptersPerRound = 40;
    readonly ConcurrentDictionary<int, byte> _running = new();
    readonly ConcurrentDictionary<int, byte> _expected = new();
    readonly ConcurrentDictionary<int, FoldCheckSnapshot> _snapshots = new();
    public bool Running(int seriesId) => _running.ContainsKey(seriesId) || _expected.ContainsKey(seriesId);
    public FoldCheckSnapshot? Snapshot(int seriesId) => _snapshots.GetValueOrDefault(seriesId);
    public void Expect(int seriesId) => _expected.TryAdd(seriesId, 0);
    public void Forget(int seriesId) => _expected.TryRemove(seriesId, out _);
    public void Start(int seriesId) {
        if (_running.TryAdd(seriesId, 0)) {
            _snapshots[seriesId] = new FoldCheckSnapshot(true, "counting", 0, 0, 0, UtcNow, null);
            _ = Task.Run(() => RunAsync(seriesId));
        }
        _expected.TryRemove(seriesId, out _);
    }

    void UpdateSnapshot(int seriesId, Func<FoldCheckSnapshot, FoldCheckSnapshot> update) => _snapshots.AddOrUpdate(
        seriesId, _ => update(new FoldCheckSnapshot(true, "counting", 0, 0, 0, UtcNow, null)),
        (_, existing) => update(existing));
    async Task RunAsync(int seriesId) {
        using var deadline = new CancellationTokenSource(Deadline);
        try { await CheckAsync(seriesId, deadline.Token); } catch (OperationCanceledException) when (deadline.IsCancellationRequested) {
            logger.LogInformation("The fold check of series {SeriesId} ran out of time; the rest waits for the page hash job", seriesId);
            try {

                using var last = new CancellationTokenSource(Mins(2));
                await FoldAsync(seriesId, last.Token);
            } catch (Exception ex) { logger.LogWarning(ex, "Could not fold the checked chapters of series {SeriesId}", seriesId); }
        } catch (Exception ex) { logger.LogWarning(ex, "The fold check of series {SeriesId} failed", seriesId); } finally {

            UpdateSnapshot(seriesId, s => s with { Running = false, Phase = "done", FinishedAtUtc = UtcNow });
            _running.TryRemove(seriesId, out _);
            await TriggerSmartAsync(seriesId);
        }
    }

    internal async Task CheckAsync(int seriesId, CancellationToken ct) {

        while (true) {
            int progress;
            using (var scope = scopes.CreateScope()) {
                UpdateSnapshot(seriesId, s => s with { Phase = "counting" });
                var counts = await scope.ServiceProvider.GetRequiredService<ChapterPageCountService>().RunAsync(ChaptersPerRound, ct, seriesId);
                if (counts.Counted > 0) UpdateSnapshot(seriesId, s => s with { Counted = s.Counted + counts.Counted });
                UpdateSnapshot(seriesId, s => s with { Phase = "comparing" });
                var hashes = await scope.ServiceProvider.GetRequiredService<ChapterPageHashService>().RunAsync(ChaptersPerRound, ct, seriesId);
                if (hashes.Hashed > 0) UpdateSnapshot(seriesId, s => s with { Hashed = s.Hashed + hashes.Hashed });
                progress = counts.Counted + hashes.Hashed;
            }
            UpdateSnapshot(seriesId, s => s with { Phase = "folding" });
            await FoldAsync(seriesId, ct);
            if (progress == 0) break;
        }
    }

    async Task FoldAsync(int seriesId, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var folded = await scope.ServiceProvider.GetRequiredService<ChapterFoldService>().ApplyAsync(seriesId, ct);
        if (folded > 0) {
            UpdateSnapshot(seriesId, s => s with { Folded = s.Folded + folded });
            logger.LogInformation("Folded {Count} split chapter(s) of series {SeriesId} after matching", folded, seriesId);
        }
    }

    async Task TriggerSmartAsync(int seriesId) {
        try {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (await db.Series.AnyAsync(s => s.Id == seriesId && s.MonitorNewItems == NewChapterMonitorMode.Smart) &&
                scope.ServiceProvider.GetService<ISchedulerFactory>() is { } schedulers)
                await SmartDownloadJob.TriggerAsync(schedulers, logger);
        } catch (Exception ex) {
            logger.LogDebug(ex, "Could not trigger Smart Download after the fold check of series {SeriesId}", seriesId);
        }
    }
}
