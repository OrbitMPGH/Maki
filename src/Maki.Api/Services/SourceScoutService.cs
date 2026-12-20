namespace Maki.Api.Services;

public sealed record ScoutSourceProgress(int MappingId, string State, int Planned, int Done, int Measured, string? Problem);

public sealed record ScoutSnapshot(
    bool Running, int Probes, int Done, int Measured, DateTime StartedAtUtc, DateTime? FinishedAtUtc,
    IReadOnlyList<string> Chapters, IReadOnlyList<ScoutSourceProgress> Sources);

public sealed class SourceScoutService(
    IServiceScopeFactory scopes, SourceRegistry registry, SourceAvailability availability, SourceProbeService probes,
    IDownloadCooldown cooldowns, ILogger<SourceScoutService> logger, ISchedulerFactory? schedulers = null) {
    public const int ChaptersPerSource = 3;
    const int MaxConcurrentSeries = 2;
    const int MaxParallelSources = 3;
    static readonly TimeSpan Deadline = Mins(15);
    readonly ConcurrentDictionary<int, Job> _jobs = new();
    readonly SemaphoreSlim _gate = new(MaxConcurrentSeries);
    class SourceState(int mappingId, int planned) {
        public int MappingId { get; } = mappingId;
        public int Planned { get; } = planned;
        public int Done;
        public int Measured;
        public volatile bool Started;
        public volatile string? Problem;
        public ScoutSourceProgress Snapshot() {
            var state = Planned == 0 ? "skipped"
                : Done >= Planned ? (Measured > 0 ? "done" : "failed") : Started ? "measuring" : "waiting";
            return new ScoutSourceProgress(MappingId, state, Planned, Done, Measured, Problem);
        }
    }

    class Job {
        public required DateTime StartedAtUtc { get; init; }
        public volatile IReadOnlyList<SourceState> Sources = [];
        public volatile IReadOnlyList<string> Chapters = [];
        public volatile bool Running = true;
        public DateTime? FinishedAtUtc;
        public ScoutSnapshot Snapshot() {
            var sources = Sources;
            return new ScoutSnapshot(Running, sources.Sum(s => s.Planned), sources.Sum(s => s.Done),
                sources.Sum(s => s.Measured), StartedAtUtc, FinishedAtUtc, Chapters,
                [.. sources.Select(s => s.Snapshot())]);
        }
    }

    public ScoutSnapshot? Snapshot(int seriesId) => _jobs.TryGetValue(seriesId, out var job) ? job.Snapshot() : null;
    public ScoutSnapshot Start(int seriesId) {
        var fresh = new Job { StartedAtUtc = UtcNow };
        var job = _jobs.AddOrUpdate(seriesId, fresh, (_, existing) => existing.Running ? existing : fresh);
        if (ReferenceEquals(job, fresh)) _ = Task.Run(() => RunAsync(seriesId, fresh));
        return job.Snapshot();
    }

    public async Task<bool> StartIfEnabledAsync(MakiDbContext db, int seriesId, CancellationToken ct) {
        var enabled = await db.AppConfig.AsNoTracking().AnyAsync(c => c.Key == SourcesScoutOnMatch && c.Value == "true", ct);
        if (!enabled || await db.Series.AnyAsync(s => s.Id == seriesId && s.ArchivedAt != null, ct)) return false;
        Start(seriesId);
        return true;
    }

    internal async Task RunNowAsync(int seriesId, CancellationToken ct) {
        var job = new Job { StartedAtUtc = UtcNow };
        _jobs[seriesId] = job;
        try { await ScoutAsync(seriesId, job, ct); } finally {
            job.FinishedAtUtc = UtcNow;
            job.Running = false;
        }
    }

    async Task RunAsync(int seriesId, Job job) {
        try {
            await _gate.WaitAsync();
            try {
                using var cts = new CancellationTokenSource(Deadline);
                await ScoutAsync(seriesId, job, cts.Token);
            } finally { _gate.Release(); }
        } catch (Exception ex) { logger.LogWarning(ex, "Measuring the sources of series {SeriesId} stopped early", seriesId); } finally {
            job.FinishedAtUtc = UtcNow;
            job.Running = false;
        }
        if (schedulers is not null) await SmartDownloadJob.TriggerAsync(schedulers, logger);
    }

    async Task ScoutAsync(int seriesId, Job job, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var disabled = await availability.DisabledAsync(ct);
        var mappings = (await db.SourceMappings.AsNoTracking().Where(m => m.SeriesId == seriesId && m.Enabled).OrderBy(m => m.Priority)
                .ThenBy(m => m.Id)
                .ToListAsync(ct))
            .Where(m => !disabled.Contains(m.SourceName) && registry.Find(m.SourceName) is not null)
            .ToList();
        var mappingIds = mappings.Select(m => m.Id).ToList();

        var links = await db.ChapterSourceLinks.AsNoTracking().Where(l => mappingIds.Contains(l.SourceMappingId) && l.Parts == null)
            .Include(l => l.Chapter)
            .ToListAsync(ct);
        var picks = ScoutChapters.Pick(
            [.. links.GroupBy(l => l.ChapterId).Select(g => new ScoutChapters.Candidate(g.Key, g.First().Chapter!.Number, g.Select(l => l.SourceMappingId).Distinct().Count()))],
            ChaptersPerSource, Random.Shared).ToHashSet();

        var plan = mappings
            .Select(m => {
                var own = links.Where(l => l.SourceMappingId == m.Id).DistinctBy(l => l.ChapterId).ToList();
                var shared = own.Where(l => picks.Contains(l.ChapterId)).ToList();
                if (shared.Count > 0) return (Mapping: m, Links: shared);
                var solo = ScoutChapters.Pick(
                    [.. own.Select(l => new ScoutChapters.Candidate(l.ChapterId, l.Chapter!.Number, 1))],
                    ChaptersPerSource, Random.Shared).ToHashSet();
                return (Mapping: m, Links: own.Where(l => solo.Contains(l.ChapterId)).ToList());
            })
            .ToList();
        var states = plan.ToDictionary(p => p.Mapping.Id, p => new SourceState(p.Mapping.Id, p.Links.Count));
        job.Chapters = [.. plan.SelectMany(p => p.Links).DistinctBy(l => l.ChapterId).OrderBy(l => l.Chapter!.Number ?? decimal.MaxValue)
            .Select(l => l.Chapter!.NumberRaw ?? l.Chapter.Number?.ToString(Inv) ?? "?")];
        job.Sources = [.. states.Values];
        using var writes = new SemaphoreSlim(1);
        await Parallel.ForEachAsync(plan.Where(p => p.Links.Count > 0),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelSources, CancellationToken = ct },
            async (entry, token) => {
                var state = states[entry.Mapping.Id];
                state.Started = true;
                var source = registry.Find(entry.Mapping.SourceName)!;
                foreach (var link in entry.Links) {
                    var chapter = link.Chapter!;
                    ProbeResult? probe = null;
                    try {
                        probe = await probes.ProbeAsync(source, entry.Mapping.SourceName, new SourceChapter(
                            entry.Mapping.SourceName, entry.Mapping.SourceSeriesId, link.SourceChapterId, chapter.NumberRaw,
                            chapter.Number, chapter.Volume, chapter.Title, chapter.Language, chapter.ReleaseDate),
                            UpgradeScanService.SampleCount, token);
                    } catch (Exception ex) when (ex is not OperationCanceledException) {
                        logger.LogDebug(ex, "Sampling {Source} chapter {Chapter} failed", entry.Mapping.SourceName, chapter.NumberRaw);
                    }
                    if (probe is null)
                        state.Problem = cooldowns.Remaining(entry.Mapping.SourceName) > TimeSpan.Zero ? "cooldown" : "failed";
                    else {
                        await writes.WaitAsync(token);
                        try {
                            await SourceQualitySamples.RecordAsync(db, entry.Mapping, chapter.Id, SourceQualityOrigin.Probe,
                                probe.PageCount, probe.MedianWidth, probe.MedianHeight, probe.SizeBytes, probe.ImageFormat,
                                UtcNow, token, probe.UpscaleFactor);
                            await db.SaveChangesAsync(token);
                        } finally { writes.Release(); }
                        Interlocked.Increment(ref state.Measured);
                    }
                    Interlocked.Increment(ref state.Done);
                }
            });
        var snapshot = job.Snapshot();
        logger.LogInformation("Measured {Measured} of {Probes} chapter samples across {Sources} sources of series {SeriesId}",
            snapshot.Measured, snapshot.Probes, plan.Count, seriesId);
    }
}
