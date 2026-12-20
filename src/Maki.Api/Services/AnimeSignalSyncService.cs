namespace Maki.Api.Services;

public record AnimeSignalSyncSummary(int Fetched, int Matched, int Removed, int Looked, string? Error = null, int LookupFailures = 0);
public record AnimeSignalSyncProgress(int Looked, int Total);

public class AnimeSignalSyncService(
    IServiceScopeFactory scopeFactory, AnimeSignalSources animeSources, MangaBakaLocalStore store, IAppSettings settings,
    IUserSettingsStore userSettings, ILogger<AnimeSignalSyncService> logger) {
    public const int DefaultIntervalHours = 24;
    static TimeSpan LookupDelayFor(string service) => Ms(service == "mal" ? 1000 : 400);
    const int MaxLookupsPerPass = 300;
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly HashSet<int> _running = [];
    readonly ConcurrentDictionary<int, AnimeSignalSyncProgress> _progress = new();
    public bool IsRunning(int userId) {
        lock (_running) return _running.Contains(userId);
    }

    public AnimeSignalSyncProgress? Progress(int userId) => _progress.GetValueOrDefault(userId);
    public async Task<bool> EnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(RecommendationsAnimeSignals, ct) != "false";
    public async Task<bool> EnabledForAsync(int userId, CancellationToken ct = default) =>
        await EnabledAsync(ct) &&
        await userSettings.GetAsync(userId, RecommendationsAnimeSignalsEnabled, ct) == "true";
    public async Task<DateTime?> LastSyncAtAsync(int userId, CancellationToken ct = default) =>
        ParseUtc(await userSettings.GetAsync(userId, RecommendationsAnimeSignalsLastSync, ct));
    public async Task<int> IntervalHoursAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(RecommendationsAnimeSignalsIntervalHours, ct),
            Integer, Inv, out var h) && h >= 1
            ? h
            : DefaultIntervalHours;
    public async Task TickAsync(bool force, CancellationToken ct = default) {
        if (!await EnabledAsync(ct)) return;
        if (!force) {
            var last = ParseUtc(await settings.GetAsync(RecommendationsAnimeSignalsLastSyncAt, ct));
            if (last is { } at && UtcNow - at < Hours(await IntervalHoursAsync(ct))) return;
        }
        if (!await _lock.WaitAsync(0, ct)) return;
        try {
            var users = await OptedInUserIdsAsync(ct);
            var completed = 0;
            foreach (var userId in users)
                try {
                    var summary = await SyncUserAsync(userId, ct);

                    if (summary.Error is null) completed++;
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (Exception ex) { logger.LogWarning(ex, "Anime signal sync failed for user {UserId}", userId); }

            if (users.Count == 0 || completed > 0)
                await settings.SetAsync(RecommendationsAnimeSignalsLastSyncAt,
                    UtcNow.ToString("O", Inv), ct);
        } finally { _lock.Release(); }
    }

    async Task<List<int>> OptedInUserIdsAsync(CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.UserSettings.Where(x => x.Key == RecommendationsAnimeSignalsEnabled && x.Value == "true")
            .Select(x => x.UserId)
            .Distinct()
            .Where(id => id != 0)
            .Order()
            .ToListAsync(ct);
    }

    public async Task<AnimeSignalSyncSummary> SyncUserAsync(int userId, CancellationToken ct = default) {
        lock (_running)
            if (!_running.Add(userId)) return new AnimeSignalSyncSummary(0, 0, 0, 0, "already running");
        try { return await RunAsync(userId, ct); } finally {
            lock (_running) _running.Remove(userId);
            _progress.TryRemove(userId, out _);
        }
    }

    async Task<AnimeSignalSyncSummary> RunAsync(int userId, CancellationToken ct) {
        if (!await EnabledForAsync(userId, ct)) return new AnimeSignalSyncSummary(0, 0, 0, 0, "disabled");
        var sources = await animeSources.EnabledAsync(userId, ct);
        if (sources.Count == 0) return new AnimeSignalSyncSummary(0, 0, 0, 0, "no connected tracker");
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, true);

        var enabledNames = sources.Select(AnimeSignalSources.NameOf).ToHashSet(Ord);
        var orphaned = await db.AnimeSignals.Where(x => x.UserId == userId && !enabledNames.Contains(x.Service)).ToListAsync(ct);
        if (orphaned.Count > 0) {
            db.AnimeSignals.RemoveRange(orphaned);
            await db.SaveChangesAsync(ct);
        }
        var now = UtcNow;
        var fetched = 0;
        var removed = orphaned.Count;
        var looked = 0;
        var lookupFailures = 0;
        var failed = false;
        var fetchedAny = false;
        var progressLooked = 0;
        var progressTotal = 0;
        foreach (var source in sources) {
            var service = AnimeSignalSources.NameOf(source);
            AnimeListResult result;
            try { result = await source.ListAnimeAsync(userId, ct); } catch (TrackerException ex) {
                logger.LogWarning(ex, "Could not read the {Service} anime list for user {UserId}", service, userId);
                failed = true;
                continue;
            } catch (Exception ex) when (IsTransportFailure(ex, ct)) {
                logger.LogWarning(ex, "Could not read the {Service} anime list for user {UserId}: {Message}", service, userId, ex.Message);
                failed = true;
                continue;
            }
            fetchedAny = true;
            var entries = result.Entries;
            fetched += entries.Count;

            if (!await animeSources.EnabledForAsync(userId, service, ct)) {
                var stale = await db.AnimeSignals.Where(x => x.UserId == userId && x.Service == service).ToListAsync(ct);
                if (stale.Count > 0) {
                    db.AnimeSignals.RemoveRange(stale);
                    await db.SaveChangesAsync(ct);
                    removed += stale.Count;
                }
                continue;
            }
            var existing = await db.AnimeSignals.Where(x => x.UserId == userId && x.Service == service).ToDictionaryAsync(x => x.AnimeId, ct);
            foreach (var entry in entries) {
                if (!Worth(entry)) continue;
                if (!existing.TryGetValue(entry.AnimeId, out var row)) {
                    row = new AnimeSignal { UserId = userId, Service = service, AnimeId = entry.AnimeId };
                    db.AnimeSignals.Add(row);
                    existing[entry.AnimeId] = row;
                }
                row.Title = entry.Title;
                row.Score = entry.Score;
                row.Status = entry.Status;
                row.UpdatedAtUtc = now;

                row.MalAnimeId = entry.MalAnimeId ?? row.MalAnimeId;
                row.Format = entry.Format;
                row.StartDate = entry.StartDate;
                row.EndDate = entry.EndDate;
                row.Episodes = entry.Episodes;
                row.Progress = entry.Progress;
                row.ListUpdatedAtUtc = entry.ListUpdatedAtUtc ?? row.ListUpdatedAtUtc;
                if (entry.RelationsResolved) {
                    row.AniListMangaId = entry.AniListMangaId;
                    row.MalMangaId = entry.MalMangaId;
                    row.MatchAttemptedAtUtc = now;
                }
            }

            if (!result.Truncated) {
                var listed = entries.Where(Worth).Select(e => e.AnimeId).ToHashSet();
                foreach (var row in existing.Where(x => !listed.Contains(x.Key)).Select(x => x.Value))
                    if (row.Id != 0) {
                        db.AnimeSignals.Remove(row);
                        removed++;
                    }
            }
            await db.SaveChangesAsync(ct);

            var unresolved = await db.AnimeSignals.Where(x => x.UserId == userId && x.Service == service && x.MatchAttemptedAtUtc == null)
                .OrderBy(x => x.AnimeId)
                .Take(MaxLookupsPerPass)
                .ToListAsync(ct);
            progressTotal += unresolved.Count;
            if (unresolved.Count > 0) _progress[userId] = new AnimeSignalSyncProgress(progressLooked, progressTotal);
            var consecutiveLookupFailures = 0;
            for (var i = 0; i < unresolved.Count; i++) {
                var row = unresolved[i];
                ct.ThrowIfCancellationRequested();
                if (i > 0) await Task.Delay(LookupDelayFor(service), ct);
                try {
                    var related = await source.RelatedMangaAsync(userId, row.AnimeId, ct);
                    row.AniListMangaId = related?.AniListMangaId;
                    row.MalMangaId = related?.MalMangaId;
                } catch (TrackerException ex) {
                    logger.LogDebug(ex, "No manga relation for {Service} anime {AnimeId}", service, row.AnimeId);
                    row.MatchAttemptedAtUtc = UtcNow;
                    looked++;
                    await FinishLookupAsync();
                    continue;
                } catch (Exception ex) when (IsTransportFailure(ex, ct)) {

                    logger.LogWarning("No manga relation for {Service} anime {AnimeId}: {Message}", service, row.AnimeId, ex.Message);
                    lookupFailures++;
                    consecutiveLookupFailures++;
                    if (consecutiveLookupFailures >= 3) {
                        logger.LogInformation("Stopping {Service} relation lookups for user {UserId} after 3 consecutive failures", service, userId);
                        await FinishLookupAsync();
                        break;
                    }
                    await FinishLookupAsync();
                    continue;
                }
                consecutiveLookupFailures = 0;
                row.MatchAttemptedAtUtc = UtcNow;
                looked++;
                await FinishLookupAsync();

                async Task FinishLookupAsync() {
                    await db.SaveChangesAsync(ct);
                    progressLooked++;
                    _progress[userId] = new AnimeSignalSyncProgress(progressLooked, progressTotal);
                    if (progressLooked % 10 == 0) await ResolveCatalogueIdsAsync(db, userId, ct, unresolved.Take(i + 1).ToList());
                }
            }
        }
        var matched = await ResolveCatalogueIdsAsync(db, userId, ct);

        if (fetchedAny || removed > 0)
            await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);

        if (fetchedAny && !failed)
            await userSettings.SetAsync(userId, RecommendationsAnimeSignalsLastSync,
                UtcNow.ToString("O", Inv), ct);
        logger.LogInformation(
            "Anime signals for user {UserId}: {Fetched} entries, {Matched} matched, {Removed} removed, " + "{Looked} lookups, {LookupFailures} lookup failures",
            userId, fetched, matched, removed, looked, lookupFailures);
        return new AnimeSignalSyncSummary(fetched, matched, removed, looked, failed ? "one or more lists could not be read" : null, lookupFailures);
    }

    static bool Worth(AnimeListEntry entry) =>
        entry.Score is not null || entry.Status is AnimeWatchStatus.Completed or AnimeWatchStatus.Watching;
    static bool IsTransportFailure(Exception ex, CancellationToken ct) =>
        ex switch {
            HttpRequestException => true,
            OperationCanceledException => !ct.IsCancellationRequested,
            _ => false,
        };
    async Task<int> ResolveCatalogueIdsAsync(MakiDbContext db, int userId, CancellationToken ct, IReadOnlyList<AnimeSignal>? only = null) {
        var rows = only is null
            ? await db.AnimeSignals.Where(x => x.UserId == userId && (x.AniListMangaId != null || x.MalMangaId != null))
                .ToListAsync(ct)
            : only.Where(x => x.AniListMangaId != null || x.MalMangaId != null).ToList();
        if (rows.Count == 0) return 0;

        if (!await store.IsAvailableAsync(ct)) return rows.Count(x => x.MangaBakaId != null);
        var byAniList = await store.GetIdsByExternalIdsAsync(
            MangaBakaLocalStore.ExternalSource.AniList,
            rows.Where(x => x.AniListMangaId is > 0).Select(x => x.AniListMangaId!.Value).ToList(), ct);
        var byMal = await store.GetIdsByExternalIdsAsync(
            MangaBakaLocalStore.ExternalSource.MyAnimeList,
            rows.Where(x => x.MalMangaId is > 0).Select(x => x.MalMangaId!.Value).ToList(), ct);
        var matched = 0;
        foreach (var row in rows) {
            long? resolved = null;
            if (row.AniListMangaId is { } al && byAniList.TryGetValue(al, out var fromAniList)) resolved = fromAniList;
            else if (row.MalMangaId is { } mal && byMal.TryGetValue(mal, out var fromMal)) resolved = fromMal;
            if (row.MangaBakaId != resolved) row.MangaBakaId = resolved;
            if (resolved is not null) matched++;
        }
        await db.SaveChangesAsync(ct);
        return matched;
    }

    static DateTime? ParseUtc(string? raw) =>
        DateTime.TryParse(raw, Inv, AdjustToUniversal | AssumeUniversal, out var at)
            ? at
            : null;
}
