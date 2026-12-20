namespace Maki.Api.Services;

public sealed record UpgradeCandidateOutcome(int MappingId, string SourceName, string SourceChapterId,
    string Reason, bool Probed, int? PageCount, int? MedianWidth, int? Score);

public sealed record UpgradeScanResult(int SeriesScanned, int ChaptersChecked, int CandidatesProbed, int Enqueued,
    IReadOnlyDictionary<string, int> Skipped, IReadOnlyList<UpgradeCandidateOutcome> Candidates,
    int? QueuedFromMappingId);

public sealed class UpgradeScanBusyException() : Exception("An upgrade scan is already running");

public static class UpgradeAttempts {
    public static async Task<UpgradeAttempt> UpsertAsync(MakiDbContext db, int chapterId, int seriesId, int mappingId,
        string sourceChapterId, int profileId, int profileVersion, string reason, bool probed, int? pageCount,
        int? width, int? score, CancellationToken ct) {
        var row = db.UpgradeAttempts.Local.FirstOrDefault(Match)
                  ?? await db.UpgradeAttempts.IgnoreQueryFilters().FirstOrDefaultAsync(a =>
                      a.ChapterId == chapterId && a.SourceMappingId == mappingId && a.SourceChapterId == sourceChapterId &&
                      a.ProfileId == profileId && a.ProfileVersion == profileVersion, ct);
        return Fill(db, row, chapterId, seriesId, mappingId, sourceChapterId, profileId, profileVersion, reason, probed,
            pageCount, width, score);
        bool Match(UpgradeAttempt a) =>
            a.ChapterId == chapterId && a.SourceMappingId == mappingId && a.SourceChapterId == sourceChapterId &&
            a.ProfileId == profileId && a.ProfileVersion == profileVersion;
    }

    public static UpgradeAttempt Upsert(MakiDbContext db,
        Dictionary<(int ChapterId, int MappingId, string SourceChapterId), UpgradeAttempt> loaded, int chapterId,
        int seriesId, int mappingId, string sourceChapterId, int profileId, int profileVersion, string reason,
        bool probed, int? pageCount, int? width, int? score) {
        var row = Fill(db, loaded.GetValueOrDefault((chapterId, mappingId, sourceChapterId)), chapterId, seriesId,
            mappingId, sourceChapterId, profileId, profileVersion, reason, probed, pageCount, width, score);
        loaded[(chapterId, mappingId, sourceChapterId)] = row;
        return row;
    }

    static UpgradeAttempt Fill(MakiDbContext db, UpgradeAttempt? row, int chapterId, int seriesId,
        int mappingId, string sourceChapterId, int profileId, int profileVersion, string reason, bool probed,
        int? pageCount, int? width, int? score) {
        if (row is null) {
            row = new UpgradeAttempt {
                ChapterId = chapterId, SourceMappingId = mappingId, SourceChapterId = sourceChapterId, ProfileId = profileId,
                ProfileVersion = profileVersion};
            db.UpgradeAttempts.Add(row);
        }
        row.SeriesId = seriesId;
        row.Reason = reason;
        row.Probed = probed;
        row.CandidatePageCount = pageCount;
        row.CandidateWidth = width;
        row.CandidateScore = score;
        row.CreatedAtUtc = UtcNow;
        return row;
    }
}

public class UpgradeScanService(MakiDbContext db, UpgradeEvaluationService evaluation, SourceRegistry registry,
    SourceAvailability availability, SourceProbeService probes, DownloadQueueService queue,
    DownloadBatchNotifier batches, IAppSettings settings, TimeProvider time, ILogger<UpgradeScanService> logger) {
    public const int SampleCount = 6;
    static readonly SemaphoreSlim Gate = new(1, 1);
    public static bool IsRunning => Gate.CurrentCount == 0;
    public Task<UpgradeScanResult> ScanAllAsync(CancellationToken ct, bool ignoreGlobalSwitch = false) =>
        RunAsync(null, ignoreGlobalSwitch, ct);
    public Task<UpgradeScanResult> ScanSeriesAsync(int seriesId, CancellationToken ct) => RunAsync(seriesId, true, ct);
    public async Task<UpgradeScanResult> ScanChapterAsync(int chapterId, int? userId, CancellationToken ct) {
        var seriesId = await db.Chapters.AsNoTracking().Where(c => c.Id == chapterId && c.ChapterFileId != null).Select(c => (int?)c.SeriesId)
            .FirstOrDefaultAsync(ct);
        return seriesId is { } id ? await RunAsync(id, true, ct, chapterId, userId) : new Run(0, chapterId).Result();
    }

    async Task<UpgradeScanResult> RunAsync(int? onlySeries, bool ignoreGlobalSwitch, CancellationToken ct, int? onlyChapter = null, int? userId = null) {
        if (!await Gate.WaitAsync(0, ct)) throw new UpgradeScanBusyException();
        try {
            var options = await UpgradeOptions.LoadAsync(settings, ct);
            var run = new Run(options.MaxProbesPerRun, onlyChapter) { Targeted = onlySeries is not null, UserId = userId };
            if (!ignoreGlobalSwitch && !options.Enabled) return run.Result();
            var today = time.GetUtcNow().UtcDateTime.Date;
            run.EnqueuedToday = await db.DownloadQueue.IgnoreQueryFilters()
                .CountAsync(q => q.Origin == DownloadOrigin.Upgrade && q.QueuedAt >= today, ct);
            var disabled = (await availability.DisabledAsync(ct)).ToHashSet(OrdIgnoreCase);
            var seriesIds = onlySeries is { } id ? [id] : await db.Series.Active().OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
            foreach (var seriesId in seriesIds) {
                ct.ThrowIfCancellationRequested();
                if (onlySeries is not null) {
                    await ScanSeriesCoreAsync(seriesId, options, disabled, run, ct);
                    continue;
                }

                try { await ScanSeriesCoreAsync(seriesId, options, disabled, run, ct); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                    logger.LogWarning(ex, "Upgrade scan of series {SeriesId} failed", seriesId);
                } finally {

                    db.ChangeTracker.Clear();
                }
            }
            if (onlySeries is null)
                await settings.SetAsync(UpgradesLastScanDate, UpgradeOptions.MarkerDate(UpgradeOptions.LocalNow(time)), ct);
            var result = run.Result();
            logger.LogInformation(
                "Upgrade scan: {Series} series, {Chapters} chapters, {Probed} probed, {Enqueued} queued",
                result.SeriesScanned, result.ChaptersChecked, result.CandidatesProbed, result.Enqueued);
            return result;
        } finally { Gate.Release(); }
    }

    class Run(int probeBudget, int? onlyChapter) {
        public int? OnlyChapter { get; } = onlyChapter;
        public bool Targeted { get; init; }
        public bool ByHand => Targeted && OnlyChapter is null;
        public int? UserId { get; init; }
        public List<UpgradeCandidateOutcome>? Outcomes { get; } = onlyChapter is null ? null : [];
        public int? QueuedFromMappingId { get; set; }
        public int ProbesLeft { get; set; } = probeBudget;
        public int SeriesScanned { get; set; }
        public int ChaptersChecked { get; set; }
        public int CandidatesProbed { get; set; }
        public int Enqueued { get; set; }
        public int EnqueuedToday { get; set; }
        public Dictionary<string, int> Skipped { get; } = new(Ord);
        public void Skip(string reason) => Skipped[reason] = Skipped.GetValueOrDefault(reason) + 1;
        public void Outcome(SourceMapping mapping, string sourceChapterId, string reason, bool probed, int? pageCount, int? width, int? score) =>
            Outcomes?.Add(new UpgradeCandidateOutcome(mapping.Id, mapping.SourceName, sourceChapterId, reason, probed, pageCount, width, score));
        public UpgradeScanResult Result() =>
            new(SeriesScanned, ChaptersChecked, CandidatesProbed, Enqueued, new Dictionary<string, int>(Skipped),
                Outcomes is null ? [] : [.. Outcomes], QueuedFromMappingId);
    }

    record Survivor(
        Chapter Chapter, ChapterFile File, QualityScore Current, SourceMapping Mapping, ISource Source,
        ChapterSourceLink Link, string? Group, QualityScore Optimistic);
    record Winner(Survivor Survivor, QualityScore Score, ProbeResult Probe, long? SizeBytes);
    async Task ScanSeriesCoreAsync(int seriesId, UpgradeOptions options, HashSet<string> disabled, Run run, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => new { s.Id, s.Title, s.Incognito })
            .FirstOrDefaultAsync(ct);
        if (series is null) return;
        var evaluator = await evaluation.ForSeriesAsync(seriesId, ct);
        var skip = evaluator is null ? "no_profile"
            : !evaluator.Profile.UpgradesEnabled ? "upgrades_disabled"
            : series.Incognito != IncognitoMode.Off && !options.ScanIncognito ? "incognito" : null;
        if (skip is not null) {
            if (run.Targeted) run.Skip(skip);
            return;
        }
        run.SeriesScanned++;
        var probedBefore = run.CandidatesProbed;
        var enqueuedBefore = run.Enqueued;
        var checkedBefore = run.ChaptersChecked;
        var skippedBefore = new Dictionary<string, int>(run.Skipped);
        var profile = evaluator!.Profile;
        var now = time.GetUtcNow().UtcDateTime;
        var chapters = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null && (run.OnlyChapter == null || c.Id == run.OnlyChapter))
            .Include(c => c.ChapterFile).Include(c => c.SourceLinks).ThenInclude(l => l.SourceMapping)
            .ToListAsync(ct);
        var fileUse = (await db.Chapters.AsNoTracking().Where(c => c.SeriesId == seriesId && c.ChapterFileId != null).Select(c => c.ChapterFileId!.Value)
                .ToListAsync(ct))
            .GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        var active = (await db.DownloadQueue
                .Where(q => q.SeriesId == seriesId && q.ChapterId != null && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                            q.Status != QueueStatus.Cancelled)
                .Select(q => q.ChapterId!.Value)
                .ToListAsync(ct))
            .ToHashSet();

        var lastUpgrade = (await db.DownloadQueue
                .Where(q => q.SeriesId == seriesId && q.ChapterId != null && q.Origin == DownloadOrigin.Upgrade)
                .Select(q => new { ChapterId = q.ChapterId!.Value, q.Id, q.Status })
                .ToListAsync(ct))
            .GroupBy(q => q.ChapterId).ToDictionary(g => g.Key, g => (QueueStatus?)g.MaxBy(q => q.Id)!.Status);
        var memo = (await db.UpgradeAttempts
                .Where(a => a.SeriesId == seriesId && a.ProfileId == profile.Id && a.ProfileVersion == profile.Version)
                .ToListAsync(ct))
            .ToDictionary(a => (a.ChapterId, a.SourceMappingId, a.SourceChapterId));

        var reverted = (await db.UpgradeAttempts.AsNoTracking()
                .Where(a => a.SeriesId == seriesId && a.Reason == UpgradeReasons.RevertedByUser)
                .ToListAsync(ct))
            .DistinctBy(a => (a.ChapterId, a.SourceMappingId, a.SourceChapterId))
            .ToDictionary(a => (a.ChapterId, a.SourceMappingId, a.SourceChapterId));

        var failedCopies = (await db.DownloadQueue.AsNoTracking()
                .Where(q => q.SeriesId == seriesId && q.ChapterId != null && q.Origin == DownloadOrigin.Upgrade &&
                            q.Status == QueueStatus.Failed && q.SourceMappingId != null && q.SourceChapterId != null)
                .Select(q => new { ChapterId = q.ChapterId!.Value, MappingId = q.SourceMappingId!.Value, q.SourceChapterId })
                .ToListAsync(ct))
            .GroupBy(q => (q.ChapterId, q.MappingId, SourceChapterId: q.SourceChapterId!))
            .ToDictionary(g => g.Key, g => g.Count());
        var estimates = await SourceQualitySamples.EstimatesAsync(db, seriesId, ct);
        var removing = chapters.Count == 0 ? [] : await ReadFileCleanupService.PendingAsync(db, settings, seriesId, ct);

        var read = chapters.Count == 0 || run.OnlyChapter is not null || !options.UnreadOnly
            ? []
            : await UpgradeReadChapters.FinishedByEveryoneAsync(db, seriesId, ct);
        List<Survivor> survivors = [];
        foreach (var chapter in chapters) {
            run.ChaptersChecked++;
            var file = chapter.ChapterFile!;
            if (removing.ContainsKey(chapter.Id)) {
                run.Skip(UpgradeReasons.RemovalScheduled);
                continue;
            }
            if (read.Contains(chapter.Id)) {
                run.Skip(UpgradeReasons.AlreadyRead);
                continue;
            }
            if (file.MeasuredAtUtc is null) {
                run.Skip("unmeasured");
                continue;
            }
            if (file.Trusted) {
                run.Skip("trusted");
                continue;
            }
            if (!UpgradeTrash.IsReplaceable(file.RelativePath)) {
                run.Skip(UpgradeReasons.UnsupportedFile);
                continue;
            }

            if (!fileUse.TryGetValue(file.Id, out var uses)) continue;
            if (UpgradeCandidateRules.SharedFile(uses)) {
                run.Skip(UpgradeReasons.SharedFile);
                continue;
            }
            var current = evaluator.Evaluate(file, chapter.Language)!.Value;
            if (current.CutoffMet) {
                run.Skip("cutoff_met");
                continue;
            }
            var settled = file.ReplacedAtUtc is { } replaced && replaced > file.DateAdded ? replaced : file.DateAdded;

            if (run.OnlyChapter is null && !run.ByHand && settled.AddDays(options.QuietPeriodDays) > now) {
                run.Skip(UpgradeReasons.QuietPeriod);
                continue;
            }
            if (active.Contains(chapter.Id)) {
                run.Skip("queued");
                continue;
            }
            var fileName = Path.GetFileName(file.RelativePath);
            var anyOtherSource = false;
            foreach (var link in chapter.SourceLinks) {
                if (link.SourceMapping is not { Enabled: true } mapping || disabled.Contains(mapping.SourceName) ||
                    registry.Find(mapping.SourceName) is not { } source)
                    continue;

                if (link.Parts is not null || UpgradeCandidateRules.SameCopy(file, mapping.SourceName, link.SourceChapterId))
                    continue;
                anyOtherSource = true;
                if (reverted.TryGetValue((chapter.Id, mapping.Id, link.SourceChapterId), out var undone)) {
                    run.Skip("memoised");
                    run.Outcome(mapping, link.SourceChapterId, UpgradeReasons.RevertedByUser, undone.Probed,
                        undone.CandidatePageCount, undone.CandidateWidth, undone.CandidateScore);
                    continue;
                }
                if (!run.Targeted && memo.TryGetValue((chapter.Id, mapping.Id, link.SourceChapterId), out var tried) &&
                    tried.Reason == UpgradeReasons.Enqueued &&
                    lastUpgrade.GetValueOrDefault(chapter.Id) is QueueStatus.Failed or QueueStatus.Cancelled &&
                    UpgradeCandidateRules.GivenUp(failedCopies.GetValueOrDefault((chapter.Id, mapping.Id, link.SourceChapterId)))) {
                    UpgradeAttempts.Upsert(db, memo, chapter.Id, seriesId, mapping.Id, link.SourceChapterId, profile.Id,
                        profile.Version, UpgradeReasons.RepeatedFailure, tried.Probed, tried.CandidatePageCount,
                        tried.CandidateWidth, tried.CandidateScore);
                    run.Skip("memoised");
                    run.Outcome(mapping, link.SourceChapterId, UpgradeReasons.RepeatedFailure, tried.Probed,
                        tried.CandidatePageCount, tried.CandidateWidth, tried.CandidateScore);
                    continue;
                }

                if (memo.TryGetValue((chapter.Id, mapping.Id, link.SourceChapterId), out var seen) &&
                    (seen.Reason == UpgradeReasons.Enqueued
                        ? lastUpgrade.GetValueOrDefault(chapter.Id) is not (null or QueueStatus.Failed or QueueStatus.Cancelled)
                        : !run.ByHand &&
                          !(seen.Reason is UpgradeReasons.ProbeFailed or UpgradeReasons.SourceCooldown &&
                            seen.CreatedAtUtc < now.AddDays(-1)) &&
                          !(seen.Reason == UpgradeReasons.EstimateNotHigher &&
                            seen.CreatedAtUtc < now - UpgradeReasons.EstimateMemoLifetime))) {
                    run.Skip("memoised");
                    run.Outcome(mapping, link.SourceChapterId, seen.Reason, seen.Probed, seen.CandidatePageCount,
                        seen.CandidateWidth, seen.CandidateScore);
                    continue;
                }
                var group = link.Group ?? ChapterFileQualityService.SiteGroup(source);
                var listing = evaluator.CandidateFor(mapping.SourceName, group, fileName, null, null, null, null, chapter.Language);
                if (!QualityScorer.Allows(profile, listing.Tier)) {
                    Record(memo, chapter, mapping, link, profile, UpgradeReasons.TierNotAllowed, false, null, null, null, run);
                    continue;
                }
                if (!evaluator.CouldUpgrade(current.Score, file.PageCount, file.Trusted, listing)) {
                    Record(memo, chapter, mapping, link, profile, UpgradeReasons.ScoreNotHigher, false, null, null, null, run);
                    continue;
                }

                if (estimates.GetValueOrDefault(mapping.Id) is { } estimate && estimate.IsReliable(now)) {
                    listing = estimate.Apply(listing);
                    if (!evaluator.CouldUpgrade(current.Score, file.PageCount, file.Trusted, listing)) {
                        Record(memo, chapter, mapping, link, profile, UpgradeReasons.EstimateNotHigher, false, null,
                            estimate.MedianWidth, evaluator.Score(listing).Score, run);
                        continue;
                    }
                }
                survivors.Add(new Survivor(chapter, file, current.Score, mapping, source, link, group, evaluator.OptimisticScore(listing)));
            }
            if (!anyOtherSource) run.Skip(UpgradeReasons.NoOtherSource);
        }
        await db.SaveChangesAsync(ct);
        Dictionary<int, Winner> winners = [];
        List<Winner> outranked = [];
        foreach (var s in survivors.OrderByDescending(s => QualityScorer.Rank(profile, s.Optimistic.Tier))
                     .ThenByDescending(s => s.Optimistic.Score)) {
            if (run.ProbesLeft <= 0) {
                run.Skip("probe_budget");
                run.Outcome(s.Mapping, s.Link.SourceChapterId, "probe_budget", false, null, null, null);
                continue;
            }
            var sourceName = s.Mapping.SourceName;
            if (queue.CooldownRemaining(sourceName) > TimeSpan.Zero) {
                Record(memo, s.Chapter, s.Mapping, s.Link, profile, UpgradeReasons.SourceCooldown, false, null, null, null, run);
                continue;
            }
            run.ProbesLeft--;
            run.CandidatesProbed++;
            var chapter = s.Chapter;
            var probe = await probes.ProbeAsync(s.Source, sourceName, new SourceChapter(
                sourceName, s.Mapping.SourceSeriesId, s.Link.SourceChapterId, chapter.NumberRaw, chapter.Number,
                chapter.Volume, chapter.Title, chapter.Language, chapter.ReleaseDate), SampleCount, ct);
            if (probe is null) {
                var reason = queue.CooldownRemaining(sourceName) > TimeSpan.Zero
                    ? UpgradeReasons.SourceCooldown
                    : UpgradeReasons.ProbeFailed;
                Record(memo, chapter, s.Mapping, s.Link, profile, reason, true, null, null, null, run);
                continue;
            }
            var size = probe.SizeBytes;
            await SourceQualitySamples.RecordAsync(db, s.Mapping, chapter.Id, SourceQualityOrigin.Probe, probe.PageCount,
                probe.MedianWidth, probe.MedianHeight, size, probe.ImageFormat, now, ct, probe.UpscaleFactor);
            var score = evaluator.Score(
                evaluator.CandidateFor(
                sourceName, s.Group, Path.GetFileName(s.File.RelativePath), probe.PageCount, probe.MedianWidth, probe.ImageFormat,
                size, chapter.Language, probe.MedianHeight, probe.UpscaleFactor));
            if (!QualityScorer.IsUpgrade(profile, s.Current, s.File.PageCount, s.File.Trusted, score, probe.MedianWidth, probe.PageCount)) {
                var reason = UpgradeReasons.Explain(profile, s.File.PageCount, score, probe.MedianWidth, probe.PageCount);
                Record(memo, chapter, s.Mapping, s.Link, profile, reason, true, probe.PageCount, probe.MedianWidth,
                    score.Score, run);
                continue;
            }
            var winner = new Winner(s, score, probe, size);
            if (!winners.TryGetValue(chapter.Id, out var best)) winners[chapter.Id] = winner;
            else if (Beats(profile, winner.Score, winner.Probe, best.Score, best.Probe)) {
                outranked.Add(best);
                winners[chapter.Id] = winner;
            } else outranked.Add(winner);
        }
        await db.SaveChangesAsync(ct);

        foreach (var w in outranked)
            run.Outcome(w.Survivor.Mapping, w.Survivor.Link.SourceChapterId, UpgradeReasons.ScoreNotHigher, true,
                w.Probe.PageCount, w.Probe.MedianWidth, w.Score.Score);
        List<int> queued = [];
        foreach (var w in winners.Values) {
            if (run.OnlyChapter is null && options.MaxPerDay > 0 && run.EnqueuedToday >= options.MaxPerDay) {
                run.Skip("daily_cap");
                continue;
            }
            var s = w.Survivor;
            var attempt = UpgradeAttempts.Upsert(db, memo, s.Chapter.Id, seriesId, s.Mapping.Id,
                s.Link.SourceChapterId, profile.Id, profile.Version, UpgradeReasons.Enqueued, true, w.Probe.PageCount,
                w.Probe.MedianWidth, w.Score.Score);
            await db.SaveChangesAsync(ct);
            var info = new UpgradeInfo {
        ChapterFileId = s.File.Id, AttemptId = attempt.Id, ProfileId = profile.Id, ProfileVersion = profile.Version,
        Requested = run.OnlyChapter is not null, Before = UpgradeEvaluator.Snapshot(s.File, s.Current.Score),
        Predicted = new QualitySnapshot {
                Tier = QualitySnapshot.TierName(w.Score.Tier), SourceName = s.Mapping.SourceName,
                SourceChapterId = s.Link.SourceChapterId, Group = s.Group, PageCount = w.Probe.PageCount,
                MedianWidth = w.Probe.MedianWidth, MedianHeight = w.Probe.MedianHeight, UpscaleFactor = w.Probe.UpscaleFactor,
                ImageFormat = w.Probe.ImageFormat, SizeBytes = w.SizeBytes, Score = w.Score.Score}};
            var item = await queue.EnqueueUpgradeAsync(s.Chapter.Id, s.Mapping.Id, s.Link.SourceChapterId, info, run.UserId, ct);
            if (item is null) {
                db.UpgradeAttempts.Remove(attempt);
                memo.Remove((s.Chapter.Id, s.Mapping.Id, s.Link.SourceChapterId));
                await db.SaveChangesAsync(ct);
                run.Skip("queued");
                run.Outcome(s.Mapping, s.Link.SourceChapterId, "queued", true, w.Probe.PageCount, w.Probe.MedianWidth, w.Score.Score);
                continue;
            }
            run.Enqueued++;
            run.EnqueuedToday++;
            queued.Add(item.Id);
            run.Outcome(s.Mapping, s.Link.SourceChapterId, UpgradeReasons.Enqueued, true, w.Probe.PageCount,
                w.Probe.MedianWidth, w.Score.Score);
            if (run.OnlyChapter is not null) run.QueuedFromMappingId = s.Mapping.Id;
        }
        if (queued.Count > 0) await batches.QueuedAsync(series.Id, series.Title, queued, DownloadOrigin.Upgrade, announce: false);
        var probed = run.CandidatesProbed - probedBefore;
        var enqueued = run.Enqueued - enqueuedBefore;
        var skips = run.Skipped.Select(kv => (kv.Key, Count: kv.Value - skippedBefore.GetValueOrDefault(kv.Key))).Where(x => x.Count > 0)
            .ToDictionary(x => x.Key, x => x.Count);
        var skipsJson = JsonSerializer.Serialize(skips);
        var checkedCount = run.ChaptersChecked - checkedBefore;
        await db.Series.IgnoreQueryFilters().Where(x => x.Id == seriesId)
            .ExecuteUpdateAsync(
        u => u.SetProperty(x => x.LastUpgradeScanUtc, now).SetProperty(x => x.LastUpgradeScanProbed, probed).SetProperty(x => x.LastUpgradeScanQueued, enqueued).SetProperty(x => x.LastUpgradeScanChecked, checkedCount).SetProperty(x => x.LastUpgradeScanSkipsJson, skipsJson),
        ct);
    }

    internal static bool Beats(UpgradeProfile profile, QualityScore a, ProbeResult aProbe, QualityScore b, ProbeResult bProbe) {
        var rank = QualityScorer.Rank(profile, a.Tier).CompareTo(QualityScorer.Rank(profile, b.Tier));
        if (rank != 0) return rank > 0;
        if (a.Score != b.Score) return a.Score > b.Score;
        return (MeasuredQuality.EffectiveWidth(aProbe.MedianWidth, aProbe.UpscaleFactor) ?? 0) >
               (MeasuredQuality.EffectiveWidth(bProbe.MedianWidth, bProbe.UpscaleFactor) ?? 0);
    }

    void Record(Dictionary<(int ChapterId, int MappingId, string SourceChapterId), UpgradeAttempt> memo,
        Chapter chapter, SourceMapping mapping, ChapterSourceLink link, UpgradeProfile profile, string reason,
        bool probed, int? pageCount, int? width, int? score, Run run) {
        UpgradeAttempts.Upsert(db, memo, chapter.Id, chapter.SeriesId, mapping.Id, link.SourceChapterId, profile.Id,
            profile.Version, reason, probed, pageCount, width, score);
        run.Skip(reason);
        run.Outcome(mapping, link.SourceChapterId, reason, probed, pageCount, width, score);
    }
}

public static class UpgradeReadChapters {
    public static async Task<HashSet<int>> HeldBackAsync(MakiDbContext db, IAppSettings settings, int seriesId, CancellationToken ct) =>
        await settings.GetAsync(UpgradesUnreadOnly, ct) == "true"
            ? await FinishedByEveryoneAsync(db, seriesId, ct)
            : [];
    public static async Task<HashSet<int>> FinishedByEveryoneAsync(MakiDbContext db, int seriesId, CancellationToken ct) {
        var progress = await db.ChapterProgress.IgnoreQueryFilters().AsNoTracking().Where(p => p.SeriesId == seriesId)
            .Select(p => new { p.UserId, p.ChapterId, Read = p.Completed && !p.Watched })
            .ToListAsync(ct);
        var readers = progress.Select(p => p.UserId).Distinct().Count();
        return progress.Where(p => p.Read).GroupBy(p => p.ChapterId)
            .Where(g => g.Select(p => p.UserId).Distinct().Count() == readers).Select(g => g.Key).ToHashSet();
    }
}

public sealed record SeriesScanStatus(
    string State, DateTime QueuedAtUtc, DateTime? FinishedAtUtc, int ChaptersChecked, int Probed, int Queued,
    IReadOnlyDictionary<string, int>? Skipped = null);

public sealed class UpgradeScanTracker {
    readonly ConcurrentDictionary<int, SeriesScanStatus> _series = new();
    public SeriesScanStatus? Status(int seriesId) => _series.GetValueOrDefault(seriesId);
    public void Queued(int seriesId) => _series[seriesId] = new SeriesScanStatus("queued", UtcNow, null, 0, 0, 0);
    public void Running(int seriesId) => Update(seriesId, s => s with { State = "running" });
    public void Finished(int seriesId, UpgradeScanResult result) => Update(
        seriesId,
        s => s with {
        State = "done", FinishedAtUtc = UtcNow, ChaptersChecked = result.ChaptersChecked,
        Probed = result.CandidatesProbed, Queued = result.Enqueued, Skipped = result.Skipped});
    public void Ended(int seriesId, string state) =>
        Update(seriesId, s => s with { State = state, FinishedAtUtc = UtcNow });
    void Update(int seriesId, Func<SeriesScanStatus, SeriesScanStatus> change) =>
        _series.AddOrUpdate(seriesId, _ => change(new SeriesScanStatus("queued", UtcNow, null, 0, 0, 0)), (_, current) => change(current));
}

public sealed record UpgradeOptions(bool Enabled, int? DefaultProfileId, int ScanHour, int MaxPerDay,
    int MaxProbesPerRun, int QuietPeriodDays, int TrashRetentionDays, bool ScanIncognito, bool VolumeSearch = true,
    long TorrentAutoGrabMaxBytes = UpgradeOptions.DefaultAutoGrabMaxBytes, int VolumeMissingTolerance = 3,
    int VolumeSearchesPerRun = 10, int ProposalExpiryDays = 30, bool AutoApprove = false,
    long AutoApproveMaxBytes = ProposalAutoApproval.DefaultMaxBytes, bool MissingSearch = true,
    int TorrentMinSeeders = UpgradeOptions.DefaultMinSeeders, bool UnreadOnly = false) {
    public const long DefaultAutoGrabMaxBytes = 524288000;
    public const int DefaultMinSeeders = 1;
    public const int MaxMinSeeders = 10000;
    public static readonly UpgradeOptions Defaults = new(false, null, 4, 25, 50, 7, 14, true);
    public static DateTime LocalNow(TimeProvider time) =>
        TimeZoneInfo.ConvertTimeFromUtc(time.GetUtcNow().UtcDateTime, TimeZoneInfo.Local);
    public static string MarkerDate(DateTime local) => local.ToString("yyyy-MM-dd", Inv);
    public static async Task<UpgradeOptions> LoadAsync(IAppSettings settings, CancellationToken ct) {
        async Task<int> Int(string key, int fallback, int min, int max) =>
            int.TryParse(await settings.GetAsync(key, ct), Integer, Inv, out var value)
                ? Clamp(value, min, max)
                : fallback;
        var maxBytes = long.TryParse(await settings.GetAsync(UpgradesTorrentAutoGrabMaxBytes, ct),
            Integer, Inv, out var bytes) && bytes >= 0
            ? bytes
            : Defaults.TorrentAutoGrabMaxBytes;
        return new UpgradeOptions(
            await settings.GetAsync(UpgradesEnabled, ct) == "true",
            UpgradeEvaluationService.ParseId(await settings.GetAsync(UpgradesDefaultProfileId, ct)),
            await Int(UpgradesScanHour, Defaults.ScanHour, 0, 23),
            await Int(UpgradesMaxPerDay, Defaults.MaxPerDay, 0, 1000),
            await Int(UpgradesMaxProbesPerRun, Defaults.MaxProbesPerRun, 1, 500),
            await Int(UpgradesQuietPeriodDays, Defaults.QuietPeriodDays, 0, 365),
            await Int(UpgradesTrashRetentionDays, Defaults.TrashRetentionDays, 0, 365),
            await settings.GetAsync(UpgradesScanIncognito, ct) != "false",
            await settings.GetAsync(UpgradesVolumeSearch, ct) != "false", maxBytes,
            await Int(UpgradesVolumeMissingTolerance, Defaults.VolumeMissingTolerance, 0, 50),
            await Int(UpgradesVolumeSearchesPerRun, Defaults.VolumeSearchesPerRun, 1, 200),
            await Int(UpgradesProposalExpiryDays, Defaults.ProposalExpiryDays, 1, 365),
            await settings.GetAsync(UpgradesAutoApprove, ct) == "true",
            long.TryParse(await settings.GetAsync(UpgradesAutoApproveMaxBytes, ct), Integer, Inv, out var approveBytes) ? ProposalAutoApproval.ClampMaxBytes(approveBytes) : ProposalAutoApproval.DefaultMaxBytes,
            await settings.GetAsync(UpgradesMissingSearch, ct) != "false",
            await Int(UpgradesTorrentMinSeeders, DefaultMinSeeders, 1, MaxMinSeeders),
            await settings.GetAsync(UpgradesUnreadOnly, ct) == "true");
    }
}
