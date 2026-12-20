namespace Maki.Api.Services;

public record AnimeSignalSyncSummary(int Fetched, int Matched, int Removed, int Looked, string? Error = null, int LookupFailures = 0);
public record AnimeSignalSyncProgress(int Looked, int Total);

public class AnimeSignalSyncService(
    IServiceScopeFactory scopeFactory, AnimeSignalSources animeSources, MangaBakaLocalStore store, IAppSettings settings,
    IUserSettingsStore userSettings, ILogger<AnimeSignalSyncService> logger) {
    public const int DefaultIntervalHours = 24;
    private static TimeSpan LookupDelayFor(string service) => TimeSpan.FromMilliseconds(service == "mal" ? 1000 : 400);
    private const int MaxLookupsPerPass = 300;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly HashSet<int> _running = [];
    private readonly ConcurrentDictionary<int, AnimeSignalSyncProgress> _progress = new();
    public bool IsRunning(int userId) {
        lock (_running) return _running.Contains(userId);
    }

    public AnimeSignalSyncProgress? Progress(int userId) => _progress.GetValueOrDefault(userId);
    public async Task<bool> EnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsAnimeSignals, ct) != "false";
    public async Task<bool> EnabledForAsync(int userId, CancellationToken ct = default) =>
        await EnabledAsync(ct) &&
        await userSettings.GetAsync(userId, SettingKeys.RecommendationsAnimeSignalsEnabled, ct) == "true";
    public async Task<DateTime?> LastSyncAtAsync(int userId, CancellationToken ct = default) =>
        ParseUtc(await userSettings.GetAsync(userId, SettingKeys.RecommendationsAnimeSignalsLastSync, ct));
    public async Task<int> IntervalHoursAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(SettingKeys.RecommendationsAnimeSignalsIntervalHours, ct),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) && h >= 1
            ? h
            : DefaultIntervalHours;
    public async Task TickAsync(bool force, CancellationToken ct = default) {
        if (!await EnabledAsync(ct)) return;
        if (!force) {
            var last = ParseUtc(await settings.GetAsync(SettingKeys.RecommendationsAnimeSignalsLastSyncAt, ct));
            if (last is { } at && DateTime.UtcNow - at < TimeSpan.FromHours(await IntervalHoursAsync(ct))) return;
        }
        if (!await _lock.WaitAsync(0, ct)) return;
        try {
            var users = await OptedInUserIdsAsync(ct);
            var completed = 0;
            foreach (var userId in users)
                try {
                    var summary = await SyncUserAsync(userId, ct);
                    // RunAsync reports a tracker failure in summary.Error rather than throwing, so a
                    // non-throwing call is not the same as a completed sync - counting it here would
                    // advance the 24-hour gate on the strength of an outage.
                    if (summary.Error is null) completed++;
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (Exception ex) { logger.LogWarning(ex, "Anime signal sync failed for user {UserId}", userId); }
            // Only when something actually ran. Stamping after a pass where every user threw would
            // put the whole instance behind a 24-hour gate on the strength of an outage, and the
            // retry nobody asked for would be a day away.
            if (users.Count == 0 || completed > 0)
                await settings.SetAsync(SettingKeys.RecommendationsAnimeSignalsLastSyncAt,
                    DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ct);
        } finally { _lock.Release(); }
    }

    private async Task<List<int>> OptedInUserIdsAsync(CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.UserSettings.Where(x => x.Key == SettingKeys.RecommendationsAnimeSignalsEnabled && x.Value == "true")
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

    private async Task<AnimeSignalSyncSummary> RunAsync(int userId, CancellationToken ct) {
        if (!await EnabledForAsync(userId, ct)) return new AnimeSignalSyncSummary(0, 0, 0, 0, "disabled");
        var sources = await animeSources.EnabledAsync(userId, ct);
        if (sources.Count == 0) return new AnimeSignalSyncSummary(0, 0, 0, 0, "no connected tracker");
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, true);
        // A tracker the reader switched off takes its rows with it, the same way opting out of the
        // whole feature does. Grouping would otherwise keep averaging a list they asked to stop
        // using, and the panel would keep listing it, until they happened to reconnect.
        var enabledNames = sources.Select(AnimeSignalSources.NameOf).ToHashSet(StringComparer.Ordinal);
        var orphaned = await db.AnimeSignals.Where(x => x.UserId == userId && !enabledNames.Contains(x.Service)).ToListAsync(ct);
        if (orphaned.Count > 0) {
            db.AnimeSignals.RemoveRange(orphaned);
            await db.SaveChangesAsync(ct);
        }
        var now = DateTime.UtcNow;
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
            // The fetch above can take a while, and the reader can switch this tracker off while it
            // is in flight. Re-checking here, right before anything is written, is what keeps a
            // disabled tracker from being re-added for up to a day (ScrobbleController.SetPreferences
            // deletes its rows the moment the reader flips the switch).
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
                // Outside the RelationsResolved branch: this is the anime's own cross-reference,
                // not a manga relation, and an existing row from before the column existed has to
                // pick it up on an ordinary refresh or it never dedupes against the other tracker.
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
            // A row the tracker no longer lists, or now lists in a way Worth rejects, is treated the
            // same way: not stored. An empty or failed fetch threw above rather than reaching this.
            // Skipped entirely when the read was truncated: a row missing from a page that stopped
            // short of the provider's own cap is not evidence the reader removed it, and pruning on
            // that would delete rows that just sort past the cut.
            if (!result.Truncated) {
                var listed = entries.Where(Worth).Select(e => e.AnimeId).ToHashSet();
                foreach (var row in existing.Where(x => !listed.Contains(x.Key)).Select(x => x.Value))
                    if (row.Id != 0) {
                        db.AnimeSignals.Remove(row);
                        removed++;
                    }
            }
            await db.SaveChangesAsync(ct);
            // Only rows nobody has asked about yet. A re-sync of a list whose entries were all
            // looked up last week costs one list call and no lookups at all, which is the whole
            // point of storing MatchAttemptedAtUtc.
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
                    row.MatchAttemptedAtUtc = DateTime.UtcNow;
                    looked++;
                    await FinishLookupAsync();
                    continue;
                } catch (Exception ex) when (IsTransportFailure(ex, ct)) {
                    // A slow or unreachable provider, not "this anime has no manga". Leaving
                    // MatchAttemptedAtUtc unset means the next pass tries this row again instead of
                    // silently giving up on it for good.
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
                row.MatchAttemptedAtUtc = DateTime.UtcNow;
                looked++;
                await FinishLookupAsync();
                // Saves the row, advances the progress counter, and resolves catalogue ids every 10
                // lookups so a matched title shows up in the panel while the pass is still running -
                // otherwise a 300-lookup pass looks frozen for as long as it takes.
                //
                // Scoped to the rows this pass has looked up, not the whole stored set. Only those
                // can have gained a provider manga id since the last time round, and a 2,000-entry
                // first sync spends its whole 300-lookup budget here: unscoped, the same matched
                // rows were re-read, re-resolved against the dump and re-saved thirty times over to
                // show a progress number. The full pass still runs once at the end.
                async Task FinishLookupAsync() {
                    await db.SaveChangesAsync(ct);
                    progressLooked++;
                    _progress[userId] = new AnimeSignalSyncProgress(progressLooked, progressTotal);
                    if (progressLooked % 10 == 0) await ResolveCatalogueIdsAsync(db, userId, ct, unresolved.Take(i + 1).ToList());
                }
            }
        }
        var matched = await ResolveCatalogueIdsAsync(db, userId, ct);
        // The seed snapshot is cached per signal revision, so the revision moves on every sync that read
        // a list or removed rows, whether or not the stored rows ended up different.
        if (fetchedAny || removed > 0)
            await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);
        // A failed list fetch leaves the stored rows untouched and unrefreshed, so calling that a
        // sync would hide a broken token behind a fresh-looking timestamp on the panel.
        if (fetchedAny && !failed)
            await userSettings.SetAsync(userId, SettingKeys.RecommendationsAnimeSignalsLastSync,
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ct);
        logger.LogInformation(
            "Anime signals for user {UserId}: {Fetched} entries, {Matched} matched, {Removed} removed, " + "{Looked} lookups, {LookupFailures} lookup failures",
            userId, fetched, matched, removed, looked, lookupFailures);
        return new AnimeSignalSyncSummary(fetched, matched, removed, looked, failed ? "one or more lists could not be read" : null, lookupFailures);
    }

    private static bool Worth(AnimeListEntry entry) =>
        entry.Score is not null || entry.Status is AnimeWatchStatus.Completed or AnimeWatchStatus.Watching;
    private static bool IsTransportFailure(Exception ex, CancellationToken ct) =>
        ex switch {
            HttpRequestException => true,
            OperationCanceledException => !ct.IsCancellationRequested,
            _ => false,
        };
    private async Task<int> ResolveCatalogueIdsAsync(MakiDbContext db, int userId, CancellationToken ct, IReadOnlyList<AnimeSignal>? only = null) {
        var rows = only is null
            ? await db.AnimeSignals.Where(x => x.UserId == userId && (x.AniListMangaId != null || x.MalMangaId != null))
                .ToListAsync(ct)
            : only.Where(x => x.AniListMangaId != null || x.MalMangaId != null).ToList();
        if (rows.Count == 0) return 0;
        // An unavailable dump answers every lookup with nothing, which would read as "no match" and
        // wipe ids a working dump resolved earlier.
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

    private static DateTime? ParseUtc(string? raw) =>
        DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
}
