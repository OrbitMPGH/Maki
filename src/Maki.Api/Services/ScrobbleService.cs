using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Maki.Api.Localization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Ratings;
using Maki.Core.Scrobbling;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class ScrobbleService(
    IServiceScopeFactory scopeFactory,
    SettingsService settings,
    IUserSettingsStore userSettings,
    KavitaUserResolver kavitaUser,
    KavitaClient kavita,
    VolumeBoundaryService volumeBoundaries,
    AniListTracker anilist,
    MalTracker mal,
    MangaBakaTracker mangaBaka,
    KitsuTracker kitsu,
    MangaUpdatesTracker mangaUpdates,
    ILogger<ScrobbleService> logger,
    KavitaLiveCoverage? liveCoverage = null)
{
    public const int DefaultIntervalMinutes = 30;
    public const string BackedOffErrorKey = "scrobble.error.backedOff";
    public const string RemoteGoneErrorKey = "scrobble.error.remoteGone";
    private const string RemoteGonePrefix = "remote-gone:";
    private const string SearchFailedPrefix = "search failed: ";

    private static readonly TimeSpan ReadingToggleRefresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan AniListPace = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan UnmatchedRetry = TimeSpan.FromDays(7);

    private static readonly string[] LazyCredentialKeys =
        [SettingKeys.ScrobbleMangaBakaToken, SettingKeys.ScrobbleKitsuEmail, SettingKeys.ScrobbleMangaUpdatesUsername];

    internal TimeSpan MaxBatchWait { get; set; } = TimeSpan.FromSeconds(60);
    internal static TimeSpan? DefaultPaceOverride { get; set; }
    internal TimeSpan? PaceOverride { get; set; }
    internal TimeSpan RatingPushDebounce { get; set; } = TimeSpan.FromSeconds(3);

    private TimeSpan PaceFor(IScrobbleTracker tracker) =>
        PaceOverride ?? DefaultPaceOverride ?? (tracker is AniListTracker ? AniListPace : Pace);

    private TimeSpan AniListPaceDelay => PaceOverride ?? DefaultPaceOverride ?? AniListPace;

    private readonly IScrobbleTracker[] _trackers = [anilist, mal, mangaBaka, kitsu, mangaUpdates];
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private (DateTime CheckedAt, bool Ok)? _kavitaPing;
    // Keyed (userId, service) so multiple users can connect the same tracker concurrently.
    private readonly ConcurrentDictionary<(int UserId, string Service), OAuthSession> _oauthSessions = new();
    private readonly ConcurrentDictionary<(int UserId, int SeriesId), long> _ratingPushTickets = new();
    private readonly ConcurrentDictionary<(int UserId, string Service), RatingImportState> _ratingImports = new();
    private long _ratingPushTicket;

    // UserId is load-bearing: provider callback routes are unauthenticated, so state identifies the owner.
    public record OAuthSession(
        int UserId, string Service, string State, string CodeVerifier, string RedirectUri, DateTime CreatedAt);

    public record RatingImportItem(int SeriesId, string Title, double? LocalRating, double RemoteScore);
    public record CandidateDto(string Id, string Title, string Url);

    public sealed class RatingImportState
    {
        public bool Running { get; set; }
        public DateTime? ComputedAt { get; set; }
        // Replaced with fresh snapshots while running so concurrent readers never race List.Add.
        public IReadOnlyList<RatingImportItem> Items { get; set; } = [];
        public string? Error { get; set; }
    }

    public bool Running { get; private set; }
    public AniListTracker AniList => anilist;
    public MalTracker Mal => mal;
    public MangaBakaTracker MangaBaka => mangaBaka;
    public KitsuTracker Kitsu => kitsu;
    public MangaUpdatesTracker MangaUpdates => mangaUpdates;
    public IReadOnlyList<IScrobbleTracker> Trackers => _trackers;

    public IScrobbleTracker? FindTracker(string service) => _trackers.FirstOrDefault(t => t.Name == service);

    public OAuthSession StartOAuthSession(int userId, string service, string redirectUri)
    {
        var session = new OAuthSession(
            userId, service,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(40)),
            redirectUri, DateTime.UtcNow);
        _oauthSessions[(userId, service)] = session;
        return session;
    }

    // Matches callback by state across users (state authenticates the callback).
    public OAuthSession? TakeOAuthSession(string service, string state)
    {
        foreach (var (key, session) in _oauthSessions)
        {
            if (key.Service == service && session.State == state &&
                DateTime.UtcNow - session.CreatedAt < TimeSpan.FromMinutes(15))
            {
                _oauthSessions.TryRemove(key, out _);
                return session;
            }
        }
        return null;
    }

    public async Task<bool> KavitaConnectedAsync(CancellationToken ct = default)
    {
        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey)) return false;
        if (_kavitaPing is { } cached && DateTime.UtcNow - cached.CheckedAt < TimeSpan.FromSeconds(60)) return cached.Ok;
        var ok = await kavita.PingAsync(url, apiKey, ct);
        _kavitaPing = (DateTime.UtcNow, ok);
        return ok;
    }

    public async Task<DateTime?> LastSyncAtAsync(CancellationToken ct = default) =>
        DateTime.TryParse(await settings.GetAsync(SettingKeys.ScrobbleLastSyncAt, ct), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    public async Task<bool> SyncReadingEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleReadingKey(service), ct) != "false";

    public async Task<bool> SyncRatingsEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleRatingsKey(service), ct) != "false";

    public async Task<bool> SyncSoFarEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleSoFarKey(service), ct) == "true";

    public async Task<IReadOnlyList<(string Service, string Label)>> SoFarAskAsync(
        MakiDbContext db, int userId, CancellationToken ct = default)
    {
        var services = (await db.ScrobbleTokens.Where(t => t.UserId == userId).Select(t => t.Service).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        (string Key, string Service)[] lazy =
        [
            (SettingKeys.ScrobbleMangaBakaToken, "mangabaka"),
            (SettingKeys.ScrobbleKitsuEmail, "kitsu"),
            (SettingKeys.ScrobbleMangaUpdatesUsername, "mangaupdates"),
        ];
        var rows = await db.UserSettings
            .Where(s => s.UserId == userId && (LazyCredentialKeys.Contains(s.Key) || s.Key.StartsWith("scrobble.")))
            .Select(s => new { s.Key, s.Value })
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        foreach (var (key, service) in lazy)
            if (rows.TryGetValue(key, out var value) && value.Length > 0) services.Add(service);

        if (services.Count == 0) return [];
        return _trackers
            .Where(t => services.Contains(t.Name) &&
                rows.GetValueOrDefault(SettingKeys.ScrobbleRatingsKey(t.Name)) != "false" &&
                !rows.ContainsKey(SettingKeys.ScrobbleSoFarKey(t.Name)))
            .Select(t => (t.Name, t.Label))
            .ToList();
    }

    public async Task<int> IntervalMinutesAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(SettingKeys.ScrobbleIntervalMinutes, ct), out var m) && m >= 5
            ? m : DefaultIntervalMinutes;

    public async Task TickAsync(bool force, CancellationToken ct = default)
    {
        if (!force)
        {
            var last = await LastSyncAtAsync(ct);
            var interval = TimeSpan.FromMinutes(await IntervalMinutesAsync(ct));
            if (last is { } at && DateTime.UtcNow - at < interval) return;

            var kavitaConfigured =
                !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaApiKey, ct));
            if (!kavitaConfigured && (await ConnectedUserIdsAsync(ct)).Count == 0) return;
        }
        await SyncAsync(ct);
    }

    public async Task<List<IScrobbleTracker>> ActiveTrackersAsync(int userId, CancellationToken ct)
    {
        var active = new List<IScrobbleTracker>();
        foreach (var tracker in _trackers)
            if (await tracker.ConfiguredAsync(ct) && await tracker.AuthenticatedAsync(userId, ct))
                active.Add(tracker);
        return active;
    }

    private Task<List<int>> ConnectedUserIdsAsync(CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            var fromTokens = await db.ScrobbleTokens.Select(t => t.UserId).Distinct().ToListAsync(ct);
            var fromSettings = await db.UserSettings
                .Where(x => LazyCredentialKeys.Contains(x.Key) && x.Value.Length > 0)
                .Select(x => x.UserId).Distinct().ToListAsync(ct);
            return fromTokens.Union(fromSettings).Where(id => id != 0).Order().ToList();
        });

    public async Task<string> SyncAsync(CancellationToken ct = default)
    {
        if (!await _syncLock.WaitAsync(0, ct)) return "sync already running";
        Running = true;
        try
        {
            return await SyncInnerAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Scrobble sync crashed");
            await AddKeyedLogAsync(0, "error", "", "", "scrobble.log.syncCrashed", null, ct);
            return $"sync crashed: {ex.Message}";
        }
        finally
        {
            Running = false;
            try
            {
                await settings.SetAsync(SettingKeys.ScrobbleLastSyncAt,
                    DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not record the scrobble sync time");
            }
            finally
            {
                _syncLock.Release();
            }
        }
    }

    private async Task<string> SyncInnerAsync(CancellationToken ct)
    {
        var kavitaUrl = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var kavitaKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        var kavitaConfigured = !string.IsNullOrWhiteSpace(kavitaUrl) && !string.IsNullOrWhiteSpace(kavitaKey);
        var kavitaUserId = kavitaConfigured ? await kavitaUser.ResolveAsync(ct) : null;

        var connected = await ConnectedUserIdsAsync(ct);
        var users = kavitaUserId is { } bound && !connected.Contains(bound) ? [.. connected, bound] : connected;
        if (users.Count == 0)
        {
            await AddKeyedLogAsync(0, "info", "", "", "scrobble.log.nothingToSync", null, ct);
            return "nothing to sync";
        }

        var summaries = new List<string>();
        foreach (var userId in users.Order())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                summaries.Add(await SyncUserAsync(userId, kavitaUrl, kavitaKey, userId == kavitaUserId, ct));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(e, "Scrobble sync failed for user {UserId}", userId);
                await AddKeyedLogAsync(userId, "error", "", "", "scrobble.log.syncCrashed", null, ct);
                summaries.Add($"user {userId}: failed");
            }
        }

        var summary = string.Join(" | ", summaries);
        logger.LogInformation("{Summary}", summary);
        return summary;
    }

    internal readonly record struct PassCounts(int Updated, int Skipped, int Errors, int NoProgress = 0)
    {
        public override string ToString() =>
            $"{Updated} updated, {Skipped} up-to-date, {Errors} errors" +
            (NoProgress > 0 ? $", {NoProgress} with pages read but no fully-read chapter" : "");
    }

    private async Task<string> SyncUserAsync(
        int userId, string? kavitaUrl, string? kavitaKey, bool ownsKavita, CancellationToken ct)
    {
        var trackers = await ActiveTrackersAsync(userId, ct);
        var pushEnabled = trackers.Count > 0;
        if (!pushEnabled) await AddKeyedLogAsync(userId, "info", "", "", "scrobble.log.noTracker", null, ct);

        var parts = new List<string>();
        var oneShots = pushEnabled
            ? await FinishedOneShotsAsync(userId, await AllRootFoldersAsync(userId, ct), ct)
            : new Dictionary<int, bool>();
        var blocked = new HashSet<string>(StringComparer.Ordinal);

        if (pushEnabled)
        {
            var native = await NativePassAsync(userId, trackers, ownsKavita, ct, oneShots, blocked);
            await LogPassAsync(userId, "scrobble.log.readerPass", native, ct);
            parts.Add($"reader: {native}");
        }

        if (ownsKavita)
        {
            var kavitaCounts = await KavitaPassAsync(
                userId, kavitaUrl!, kavitaKey!, trackers, pushEnabled, oneShots, blocked, ct);
            await LogPassAsync(userId, "scrobble.log.kavitaPass", kavitaCounts, ct);
            parts.Add($"kavita: {kavitaCounts}");
        }

        return $"user {userId}: {string.Join("; ", parts)}";
    }

    private Task LogPassAsync(int userId, string key, PassCounts counts, CancellationToken ct) =>
        AddKeyedLogAsync(userId, "info", "", "", key, new
        {
            updated = counts.Updated, skipped = counts.Skipped, errors = counts.Errors, noProgress = counts.NoProgress,
        }, ct);

    private async Task<PassCounts> KavitaPassAsync(
        int userId, string kavitaUrl, string kavitaKey, List<IScrobbleTracker> trackers, bool pushEnabled,
        Dictionary<int, bool> oneShots, HashSet<string> blocked, CancellationToken ct)
    {
        List<KavitaClient.KavitaSeriesSummary> seriesList;
        try { seriesList = await kavita.GetAllSeriesAsync(kavitaUrl, kavitaKey, ct); }
        catch (Exception e)
        {
            await AddLogAsync(userId, "error", "kavita", "", e.Message, ct);
            return new PassCounts(0, 0, 1);
        }

        var allRootFolders = await AllRootFoldersAsync(userId, ct);
        var libraryFilter = ParseLibraryIds(await settings.GetAsync(SettingKeys.ScrobbleLibraryIds, ct));
        var planToRead = await userSettings.GetAsync(userId, SettingKeys.ScrobblePlanToRead, ct) == "true";
        var libraryIndex = await BuildLibraryIndexAsync(userId, allRootFolders, ct);
        var matchedIds = seriesList.Select(s => MatchLocal(libraryIndex, s)?.Id).OfType<int>().ToHashSet();
        var boundarySource = await volumeBoundaries.LoadAsync(userId, allRootFolders, matchedIds, ct);
        var coverage = liveCoverage?.Begin();
        var heldStatuses = await HeldStatusesAsync(userId, ct);

        int updates = 0, errors = 0, skipped = 0, noProgress = 0;
        var batcher = new WriteBatcher(userId, MaxBatchWait, logger, ct);
        var readingEnabled = new ReadingToggles(this, userId, trackers);
        var states = await LoadStatesAsync(userId, kavita: true, ct);

        foreach (var series in seriesList)
        {
            ct.ThrowIfCancellationRequested();
            await batcher.FlushStaleAsync();
            await readingEnabled.RefreshAsync(ct);
            if ((libraryFilter.Count > 0 && !libraryFilter.Contains(series.LibraryId)) || series.Pages <= 0) continue;

            var title = series.Name ?? "";
            List<KavitaProgress.KavitaVolumeDto> volumesRaw;
            try
            {
                if (coverage?.Reuse(series) is { } reused) volumesRaw = reused;
                else
                {
                    volumesRaw = await kavita.GetVolumesAsync(kavitaUrl, kavitaKey, series.Id, ct);
                    coverage?.Fetched(series, volumesRaw);
                }
            }
            catch (Exception e)
            {
                coverage?.Failed(series.Id);
                logger.LogWarning("Failed to read progress for '{Title}': {Error}", title, e.Message);
                await AddKeyedLogAsync(userId, "error", "kavita", title,
                    "scrobble.log.progressReadFailed", new { detail = e.Message }, ct);
                errors++;
                continue;
            }

            var localSeries = MatchLocal(libraryIndex, series);
            var progress = KavitaProgress.Compute(volumesRaw,
                localSeries is null ? null : volumeBoundaries.For(boundarySource, localSeries.Id));
            var maxChapter = (decimal)progress.MaxChapter;

            if (localSeries is not null)
            {
                try
                {
                    var marked = await scopeFactory.WithScopedServiceAsync<ExternalReadSyncService, int>(
                        svc => svc.MarkAsync(userId, localSeries.Id, progress, ct));
                    if (marked > 0)
                        logger.LogInformation("Marked {Count} chapter(s) read from Kavita for '{Title}'", marked, title);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Could not record Kavita read state for '{Title}': {Error}", title, e.Message);
                }
            }

            // Merge with built-in reader marks (Math.Max) so forward-only pushes see reader progress ahead of Kavita.
            var merged = new ReadingProgressService.Marks((double)maxChapter, progress.MaxVolume);
            try
            {
                merged = await scopeFactory.WithScopedServiceAsync<ReadingProgressService, ReadingProgressService.Marks>(
                    rp => rp.TrackKavitaAsync(userId, series.Id, title, localSeries?.Id, (double)maxChapter, progress.MaxVolume, ct));
            }
            catch (Exception e)
            {
                logger.LogWarning("Reading-stats tracking failed for '{Title}': {Error}", title, e.Message);
            }

            var chapter = (int)Math.Floor(merged.MaxChapter);
            var volume = (int)Math.Floor(merged.MaxVolume);
            var completedLocally = false;
            var finished = localSeries is not null && oneShots.TryGetValue(localSeries.Id, out completedLocally);

            ScrobbleStatus? fallbackStatus = null;
            if (chapter <= 0 && volume <= 0)
            {
                if (!finished)
                {
                    if (progress.ReadPages > 0)
                    {
                        noProgress++;
                        logger.LogInformation("'{Title}': {Pages} pages read but no fully-read chapter/volume",
                            title, progress.ReadPages);
                    }
                    if (!planToRead) continue;
                }
                if (planToRead)
                    fallbackStatus = progress.ReadPages > 0 ? ScrobbleStatus.Reading : ScrobbleStatus.PlanToRead;
            }

            // Incognito only withholds tracker push; TrackKavitaAsync above already recorded stats.
            if (!pushEnabled || localSeries is { Incognito: not IncognitoMode.Off }) continue;

            var held = localSeries is null ? null : heldStatuses.GetValueOrDefault(localSeries.Id);
            var pending = new List<IScrobbleTracker>();
            foreach (var tracker in trackers)
            {
                if (!readingEnabled.Enabled(tracker.Name) || blocked.Contains(tracker.Name)) continue;
                var state = states.Kavita.GetValueOrDefault((series.Id, tracker.Name));
                if (state is not null && string.IsNullOrEmpty(state.Error) &&
                    state.Chapter >= (finished ? Math.Max(chapter, 1) : chapter) && state.Volume >= volume &&
                    HeldSettled(state.Status, held))
                {
                    skipped++;
                    continue;
                }
                pending.Add(tracker);
            }
            if (pending.Count == 0) continue;

            List<string> webLinks;
            try { webLinks = await kavita.GetWebLinksAsync(kavitaUrl, kavitaKey, series.Id, ct); }
            catch { webLinks = []; }

            Dictionary<string, string> mappings;
            try
            {
                mappings = await ResolveAsync(userId, series.Id, title, series.LocalizedName, webLinks,
                    pending.Select(t => t.Name).ToList(), libraryIndex, ct);
            }
            catch (Exception e)
            {
                errors++;
                logger.LogWarning("Matching failed for '{Title}': {Error}", title, e.Message);
                await AddKeyedLogAsync(userId, "error", "", title,
                    "scrobble.log.matchingFailed", new { detail = e.Message }, ct);
                continue;
            }

            foreach (var tracker in pending)
            {
                if (blocked.Contains(tracker.Name) || !mappings.TryGetValue(tracker.Name, out var remoteId)) continue;

                var target = new PushTarget(series.Id, localSeries?.Id, title, states);
                async Task FailedAsync(Exception e)
                {
                    if (e is TrackerEntryNotFoundException)
                    {
                        await DeleteMappingAsync(userId, series.Id, tracker.Name, ct);
                        states.Kavita.Remove((series.Id, tracker.Name));
                        await AddKeyedLogAsync(userId, "info", tracker.Name, title,
                            "scrobble.log.remoteEntryGone", new { remote = remoteId }, ct);
                        logger.LogInformation(
                            "Cleared stale {Service} mapping for '{Title}' (remote id {RemoteId} not found)",
                            tracker.Name, title, remoteId);
                        return;
                    }
                    if (e is TrackerBackOffException)
                    {
                        if (await BlockForPassAsync(userId, tracker, blocked, batcher, ct)) errors++;
                        return;
                    }
                    errors++;
                    logger.LogWarning("Update failed for '{Title}' on {Service}: {Error}", title, tracker.Name, e.Message);
                    await RecordFailureAsync(userId, target, tracker, title, e, ct);
                }

                try
                {
                    var changed = await PushAsync(userId, tracker, remoteId, target, chapter, volume,
                        fallbackStatus, ct, finished, completedLocally, batcher,
                        async error => { if (error is null) updates++; else await FailedAsync(error); }, held);
                    if (changed) updates++;
                }
                catch (Exception e) { await FailedAsync(e); }

                if (!blocked.Contains(tracker.Name)) await Task.Delay(PaceFor(tracker), ct);
            }
        }

        await batcher.FlushAsync();
        coverage?.Complete();
        return new PassCounts(updates, skipped, errors, noProgress);
    }

    // Internal so ScrobbleServiceTests can exercise DataScope narrowing directly.
    // Excludes Kavita-adopted rows only when ownsKavita is true so unconfiguring Kavita never orphans them.
    internal async Task<PassCounts> NativePassAsync(
        int userId, List<IScrobbleTracker> trackers, bool ownsKavita, CancellationToken ct,
        Dictionary<int, bool>? oneShots = null, HashSet<string>? blocked = null)
    {
        blocked ??= new HashSet<string>(StringComparer.Ordinal);
        var (rows, zeroProgress, archived) = await scopeFactory.WithScopedDbAsync(async db =>
        {
            db.Scope.SetUser(userId, await AllRootFoldersAsync(userId, ct));
            var activeRows = await db.ReadingStates
                .Where(r => r.UserId == userId && r.SeriesId != null && (r.MaxChapter > 0 || r.MaxVolume > 0) &&
                    (!ownsKavita || r.KavitaSeriesId == null))
                .Join(db.Series, r => r.SeriesId, s => s.Id, (r, s) => new { r, s })
                .Where(x => x.s.Incognito == IncognitoMode.Off)
                .Select(x => new NativeProgress(
                    x.s.Id, x.s.Title, x.r.MaxChapter, x.r.MaxVolume,
                    x.s.MalId, x.s.AniListId, x.s.MangaBakaId, x.s.KitsuId, x.s.MangaUpdatesId))
                .ToListAsync(ct);

            var trackedIds = activeRows.Select(r => r.SeriesId).ToHashSet();
            var kavitaTrackedIds = ownsKavita
                ? await db.ReadingStates
                    .Where(r => r.UserId == userId && r.SeriesId != null && r.KavitaSeriesId != null)
                    .Select(r => r.SeriesId!.Value).ToListAsync(ct)
                : [];

            // Archived series stay in so finished one-shots among them still report completion.
            var candidates = await db.Series
                .Where(s => s.Incognito == IncognitoMode.Off &&
                    (s.MalId != null || s.AniListId != null || s.MangaBakaId != null || s.KitsuId != null ||
                        s.MangaUpdatesId != null))
                .Select(s => new
                {
                    Row = new NativeProgress(
                        s.Id, s.Title, 0, 0, s.MalId, s.AniListId, s.MangaBakaId, s.KitsuId, s.MangaUpdatesId),
                    Archived = s.ArchivedAt != null,
                })
                .ToListAsync(ct);
            var archivedIds = candidates.Where(c => c.Archived).Select(c => c.Row.SeriesId).ToHashSet();
            var zero = candidates.Select(c => c.Row)
                .Where(s => !trackedIds.Contains(s.SeriesId) && !kavitaTrackedIds.Contains(s.SeriesId)).ToList();
            return (activeRows, zero, archivedIds);
        });

        oneShots ??= await FinishedOneShotsAsync(userId, await AllRootFoldersAsync(userId, ct), ct);
        var held = await HeldStatusesAsync(userId, ct);

        int updates = 0, errors = 0, skipped = 0;
        var batcher = new WriteBatcher(userId, MaxBatchWait, logger, ct);
        var pass = new NativePass(
            trackers, blocked, batcher, new ReadingToggles(this, userId, trackers),
            await LoadStatesAsync(userId, kavita: false, ct));

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            await batcher.FlushStaleAsync();
            var finished = oneShots.TryGetValue(row.SeriesId, out var completedLocally);
            await PushNativeRowAsync(userId, row, (int)Math.Floor(row.MaxChapter), (int)Math.Floor(row.MaxVolume),
                null, pass, ct, Counters, finished, completedLocally, held.GetValueOrDefault(row.SeriesId));
        }

        var planToRead = await userSettings.GetAsync(userId, SettingKeys.ScrobblePlanToRead, ct) == "true";
        foreach (var row in zeroProgress)
        {
            ct.ThrowIfCancellationRequested();
            await batcher.FlushStaleAsync();
            var planToReadRow = planToRead && !archived.Contains(row.SeriesId);
            if (oneShots.TryGetValue(row.SeriesId, out var completedLocally))
                await PushNativeRowAsync(userId, row, 0, 0, planToReadRow ? ScrobbleStatus.PlanToRead : null,
                    pass, ct, Counters, finished: true, completedLocally);
            else if (planToReadRow)
                await PushNativeRowAsync(userId, row, 0, 0, ScrobbleStatus.PlanToRead, pass, ct, Counters);
        }

        await batcher.FlushAsync();
        return new PassCounts(updates, skipped, errors);

        void Counters(bool wasUpdate, bool wasSkipped, bool wasError)
        {
            if (wasUpdate) updates++;
            if (wasSkipped) skipped++;
            if (wasError) errors++;
        }
    }

    private async Task PushNativeRowAsync(
        int userId, NativeProgress row, int chapter, int volume, ScrobbleStatus? fallbackStatus,
        NativePass pass, CancellationToken ct, Action<bool, bool, bool> report, bool finished = false,
        bool completedLocally = false, ScrobbleStatus? held = null)
    {
        var (trackers, blocked, batcher, toggles, states) = pass;
        await toggles.RefreshAsync(ct);
        foreach (var tracker in trackers)
        {
            if (blocked.Contains(tracker.Name) || !toggles.Enabled(tracker.Name)) continue;

            var remoteId = RemoteIdFor(tracker.Name, row.MalId, row.AniListId, row.MangaBakaId, row.KitsuId, row.MangaUpdatesId);
            if (string.IsNullOrEmpty(remoteId)) continue;

            var state = states.Native.GetValueOrDefault((row.SeriesId, tracker.Name));
            if (state?.RemoteId is { } pushedTo && pushedTo != remoteId) state = null;
            if (state?.Error == RemoteGonePrefix + remoteId) continue;
            if (state is not null && string.IsNullOrEmpty(state.Error) &&
                state.Chapter >= (finished ? Math.Max(chapter, 1) : chapter) && state.Volume >= volume &&
                HeldSettled(state.Status, held))
            {
                report(false, true, false);
                continue;
            }

            var target = new PushTarget(null, row.SeriesId, row.Title, states, remoteId);
            async Task FailedAsync(Exception e)
            {
                if (e is TrackerBackOffException)
                {
                    if (await BlockForPassAsync(userId, tracker, blocked, batcher, ct)) report(false, false, true);
                    return;
                }
                report(false, false, true);
                if (e is TrackerEntryNotFoundException)
                {
                    await MarkRemoteGoneAsync(userId, target, tracker, remoteId, ct);
                    return;
                }
                logger.LogWarning("Native update failed for '{Title}' on {Service}: {Error}", row.Title, tracker.Name, e.Message);
                await RecordFailureAsync(userId, target, tracker, row.Title, e, ct);
            }

            try
            {
                if (await PushAsync(userId, tracker, remoteId, target, chapter, volume, fallbackStatus, ct, finished,
                        completedLocally, batcher,
                        async error => { if (error is null) report(true, false, false); else await FailedAsync(error); },
                        held))
                    report(true, false, false);
            }
            catch (Exception e) { await FailedAsync(e); }

            if (!blocked.Contains(tracker.Name)) await Task.Delay(PaceFor(tracker), ct);
        }
    }

    private Task<Dictionary<int, ScrobbleStatus?>> HeldStatusesAsync(int userId, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(db =>
            db.UserSeriesStates.IgnoreQueryFilters()
                .Where(s => s.UserId == userId &&
                    (s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped || s.Status == ReadingStatus.Completed))
                .ToDictionaryAsync(s => s.SeriesId, s => HeldAs(s.Status), ct));

    public static ScrobbleStatus? HeldAs(ReadingStatus status) => status switch
    {
        ReadingStatus.OnHold => ScrobbleStatus.Paused,
        ReadingStatus.Dropped => ScrobbleStatus.Dropped,
        ReadingStatus.Completed => ScrobbleStatus.Completed,
        _ => null,
    };

    private static bool HeldSettled(string? recorded, ScrobbleStatus? held) =>
        held is not { } status || recorded == StatusName(status) || recorded == StatusName(ScrobbleStatus.Completed);

    private static string? RemoteIdFor(
        string service, int? malId, int? aniListId, int? mangaBakaId, int? kitsuId, string? mangaUpdatesId) => service switch
    {
        "mal" => malId?.ToString(),
        "anilist" => aniListId?.ToString(),
        "mangabaka" => mangaBakaId?.ToString(),
        "kitsu" => kitsuId?.ToString(),
        "mangaupdates" => mangaUpdatesId,
        _ => null,
    };

    private static Series SnapshotSeries(Series s) => new()
    {
        Id = s.Id, Title = s.Title, MalId = s.MalId, AniListId = s.AniListId,
        MangaBakaId = s.MangaBakaId, KitsuId = s.KitsuId, MangaUpdatesId = s.MangaUpdatesId,
    };

    private sealed record NativeProgress(
        int SeriesId, string Title, double MaxChapter, double MaxVolume,
        int? MalId, int? AniListId, int? MangaBakaId, int? KitsuId, string? MangaUpdatesId);

    private sealed record NativePass(
        List<IScrobbleTracker> Trackers, HashSet<string> Blocked, WriteBatcher Batcher,
        ReadingToggles Toggles, PassStates States);

    private sealed class ReadingToggles(ScrobbleService owner, int userId, IReadOnlyList<IScrobbleTracker> trackers)
    {
        private readonly Dictionary<string, bool> _enabled = [];
        private DateTime _readAt = DateTime.MinValue;

        public async Task RefreshAsync(CancellationToken ct)
        {
            if (DateTime.UtcNow - _readAt <= ReadingToggleRefresh) return;
            foreach (var tracker in trackers)
                _enabled[tracker.Name] = await owner.SyncReadingEnabledAsync(userId, tracker.Name, ct);
            _readAt = DateTime.UtcNow;
        }

        public bool Enabled(string service) => _enabled[service];
    }

    private sealed class PassStates
    {
        public Dictionary<(int KavitaSeriesId, string Service), ScrobbleSyncState> Kavita { get; init; } = [];
        public Dictionary<(int SeriesId, string Service), SeriesScrobbleState> Native { get; init; } = [];
    }

    private Task<PassStates> LoadStatesAsync(int userId, bool kavita, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db => kavita
            ? new PassStates
            {
                Kavita = await db.ScrobbleSyncStates.AsNoTracking().Where(s => s.UserId == userId)
                    .ToDictionaryAsync(s => (s.KavitaSeriesId, s.Service), ct),
            }
            : new PassStates
            {
                Native = await db.SeriesScrobbleStates.AsNoTracking().Where(s => s.UserId == userId)
                    .ToDictionaryAsync(s => (s.SeriesId, s.Service), ct),
            });

    private readonly record struct PushTarget(
        int? KavitaSeriesId, int? SeriesId, string Title, PassStates? States = null, string? RemoteId = null);

    private async Task<bool> PushAsync(
        int userId, IScrobbleTracker tracker, string remoteId, PushTarget target,
        int chapter, int volume, ScrobbleStatus? fallbackStatus, CancellationToken ct, bool finished = false,
        bool completedLocally = false, WriteBatcher? batcher = null, Func<Exception?, Task>? onQueued = null,
        ScrobbleStatus? held = null)
    {
        var entry = await tracker.GetEntryAsync(userId, remoteId, ct);
        var plan = ScrobblePlanner.Decide(entry, chapter, volume, fallbackStatus, finished, completedLocally, held);
        if (!plan.Write)
        {
            await SaveStateAsync(userId, target, tracker.Name, plan.Chapter, plan.Volume, StatusName(plan.RecordStatus), null, ct);
            return false;
        }

        if (tracker is AniListTracker) await Task.Delay(AniListPaceDelay, ct);

        // A re-read stays a re-read: only progress is written, not the Reading status it maps to.
        var keepStatus = entry.Repeating && plan.PushStatus == ScrobbleStatus.Reading;
        if (batcher is not null && onQueued is not null && tracker is IBatchScrobbleTracker batchTracker)
        {
            await batcher.QueueAsync(batchTracker,
                new ScrobbleWrite(remoteId, plan.Chapter, plan.Volume, plan.PushStatus, keepStatus),
                async error =>
                {
                    if (error is null)
                    {
                        try { await CompletePushAsync(userId, tracker, target, plan, ct); }
                        catch (Exception e) { error = e; }
                    }
                    await onQueued(error);
                });
            return false;
        }

        await tracker.UpdateAsync(userId, remoteId, plan.Chapter, plan.Volume, plan.PushStatus, ct, keepStatus);
        await CompletePushAsync(userId, tracker, target, plan, ct);
        return true;
    }

    private async Task CompletePushAsync(
        int userId, IScrobbleTracker tracker, PushTarget target, ScrobblePlan plan, CancellationToken ct)
    {
        var title = target.Title;
        await SaveStateAsync(userId, target, tracker.Name, plan.Chapter, plan.Volume, StatusName(plan.RecordStatus), null, ct);

        var status = StatusName(plan.PushStatus);
        if (plan.Chapter <= 0 && plan.Volume <= 0)
            await AddKeyedLogAsync(userId, "info", tracker.Name, title, "scrobble.log.addedToList", new { status }, ct);
        else
            await AddKeyedLogAsync(userId, "info", tracker.Name, title,
                plan.Volume > 0 ? "scrobble.log.pushedWithVolume" : "scrobble.log.pushed",
                new { chapter = plan.Chapter, volume = plan.Volume, status }, ct);
        logger.LogInformation("Updated '{Title}' on {Service}: ch {Chapter} vol {Volume} ({Status})",
            title, tracker.Name, plan.Chapter, plan.Volume, status);
    }

    private sealed class WriteBatcher(int userId, TimeSpan maxWait, ILogger logger, CancellationToken ct)
    {
        private readonly Dictionary<IBatchScrobbleTracker, List<(ScrobbleWrite Write, Func<Exception?, Task> Complete)>> _queues = [];
        private readonly Dictionary<IBatchScrobbleTracker, long> _oldest = [];

        public async Task QueueAsync(IBatchScrobbleTracker tracker, ScrobbleWrite write, Func<Exception?, Task> complete)
        {
            if (!_queues.TryGetValue(tracker, out var queue)) _queues[tracker] = queue = [];
            if (queue.Count == 0) _oldest[tracker] = Stopwatch.GetTimestamp();
            queue.Add((write, complete));
            if (queue.Count >= tracker.MaxBatch) await FlushAsync(tracker);
        }

        public void Drop(IBatchScrobbleTracker tracker)
        {
            if (_queues.TryGetValue(tracker, out var queue)) queue.Clear();
        }

        public async Task FlushAsync()
        {
            foreach (var tracker in _queues.Keys.ToList()) await FlushAsync(tracker);
        }

        public async Task FlushStaleAsync()
        {
            foreach (var (tracker, queue) in _queues.ToList())
                if (queue.Count > 0 && Stopwatch.GetElapsedTime(_oldest[tracker]) >= maxWait)
                    await FlushAsync(tracker);
        }

        private async Task FlushAsync(IBatchScrobbleTracker tracker)
        {
            var batch = _queues[tracker].ToList();
            _queues[tracker].Clear();
            if (batch.Count == 0) return;

            IReadOnlyList<Exception?> results;
            try { results = await tracker.UpdateManyAsync(userId, batch.Select(b => b.Write).ToList(), ct); }
            catch (Exception e) when (e is not OperationCanceledException) { results = batch.Select(_ => (Exception?)e).ToList(); }

            for (var i = 0; i < batch.Count; i++)
            {
                try { await batch[i].Complete(results[i]); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Recording a {Service} update failed: {Error}", tracker.Name, e.Message);
                }
            }
        }
    }

    public void QueueRatingPush(int userId, Series series, double score, bool soFar = false)
    {
        if (series.Incognito != IncognitoMode.Off) return;

        // Debounce rapid score nudges: only the latest ticket pushes.
        var key = (userId, series.Id);
        var ticket = Interlocked.Increment(ref _ratingPushTicket);
        _ratingPushTickets[key] = ticket;
        var snapshot = SnapshotSeries(series);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RatingPushDebounce, CancellationToken.None);
                if (!_ratingPushTickets.TryRemove(new KeyValuePair<(int, int), long>(key, ticket))) return;
                await PushRatingAsync(userId, snapshot, score, CancellationToken.None, soFar);
            }
            catch (Exception e)
            {
                logger.LogWarning("Background rating push crashed for '{Title}': {Error}", snapshot.Title, e.Message);
            }
        });
    }

    public async Task<IReadOnlyList<string>> PushRatingAsync(
        int userId, Series series, double score, CancellationToken ct = default, bool soFar = false)
    {
        var synced = new List<string>();
        foreach (var tracker in await ActiveTrackersAsync(userId, ct))
        {
            if (!await SyncRatingsEnabledAsync(userId, tracker.Name, ct) ||
                soFar && !await SyncSoFarEnabledAsync(userId, tracker.Name, ct)) continue;

            var remoteId = RemoteIdFor(tracker.Name, series.MalId, series.AniListId, series.MangaBakaId, series.KitsuId, series.MangaUpdatesId);
            if (string.IsNullOrEmpty(remoteId)) continue;

            try
            {
                await tracker.UpdateRatingAsync(userId, remoteId, score, ct);
                synced.Add(tracker.Label);
                await AddKeyedLogAsync(userId, "info", tracker.Name, series.Title,
                    "scrobble.log.rated", new { score = TrackerScore.ToStep(score, tracker.ScoreStep) }, ct);
            }
            catch (Exception e)
            {
                logger.LogWarning("Rating push failed for '{Title}' on {Service}: {Error}", series.Title, tracker.Name, e.Message);
                await AddKeyedLogAsync(userId, "error", tracker.Name, series.Title,
                    "scrobble.log.ratingPushFailed", new { detail = e.Message }, ct);
            }
            await Task.Delay(PaceFor(tracker), ct);
        }
        return synced;
    }

    public void QueueStatusPush(int userId, IReadOnlyList<Series> series, ReadingStatus status)
    {
        var snapshots = series
            .Where(s => s.Incognito == IncognitoMode.Off &&
                (s.MalId != null || s.AniListId != null || s.MangaBakaId != null || s.KitsuId != null || s.MangaUpdatesId != null))
            .Select(SnapshotSeries).ToList();
        if (snapshots.Count == 0) return;

        _ = Task.Run(async () =>
        {
            foreach (var snapshot in snapshots)
            {
                try { await PushStatusAsync(userId, snapshot, status, CancellationToken.None); }
                catch (Exception e)
                {
                    logger.LogWarning("Background status push crashed for '{Title}': {Error}", snapshot.Title, e.Message);
                }
            }
        });
    }

    public async Task<IReadOnlyList<string>> PushStatusAsync(
        int userId, Series series, ReadingStatus status, CancellationToken ct = default)
    {
        var synced = new List<string>();
        if (series.Incognito != IncognitoMode.Off) return synced;

        foreach (var tracker in await ActiveTrackersAsync(userId, ct))
        {
            if (!await SyncReadingEnabledAsync(userId, tracker.Name, ct)) continue;
            var remoteId = RemoteIdFor(tracker.Name, series.MalId, series.AniListId, series.MangaBakaId, series.KitsuId, series.MangaUpdatesId);
            if (string.IsNullOrEmpty(remoteId)) continue;

            try
            {
                var entry = await tracker.GetEntryAsync(userId, remoteId, ct);
                var push = HeldAs(status) ??
                    (status == ReadingStatus.Reading && entry.Status is ScrobbleStatus.Paused or ScrobbleStatus.Dropped
                        ? ScrobbleStatus.Reading : null);
                if (push is not { } next || entry.Status is null or ScrobbleStatus.Completed || entry.Status == next)
                    continue;

                if (tracker is AniListTracker) await Task.Delay(AniListPaceDelay, ct);
                var plan = ScrobblePlanner.Decide(entry, 0, 0, held: next);
                await tracker.UpdateAsync(userId, remoteId, plan.Chapter, plan.Volume, next, ct);
                await RecordStatusAsync(userId, series.Id, tracker.Name, StatusName(next), ct);
                synced.Add(tracker.Label);
                await AddKeyedLogAsync(userId, "info", tracker.Name, series.Title,
                    "scrobble.log.statusPushed", new { status = StatusName(next) }, ct);
            }
            catch (Exception e)
            {
                logger.LogWarning("Status push failed for '{Title}' on {Service}: {Error}", series.Title, tracker.Name, e.Message);
                await AddKeyedLogAsync(userId, "error", tracker.Name, series.Title,
                    "scrobble.log.statusPushFailed", new { detail = e.Message }, ct);
            }
            await Task.Delay(PaceFor(tracker), ct);
        }
        return synced;
    }

    private Task RecordStatusAsync(int userId, int seriesId, string service, string status, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            await db.SeriesScrobbleStates.IgnoreQueryFilters()
                .Where(s => s.UserId == userId && s.SeriesId == seriesId && s.Service == service)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, status), ct);
            var kavitaIds = await db.ReadingStates.IgnoreQueryFilters()
                .Where(r => r.UserId == userId && r.SeriesId == seriesId && r.KavitaSeriesId != null)
                .Select(r => r.KavitaSeriesId!.Value).ToListAsync(ct);
            if (kavitaIds.Count > 0)
                await db.ScrobbleSyncStates.IgnoreQueryFilters()
                    .Where(s => s.UserId == userId && kavitaIds.Contains(s.KavitaSeriesId) && s.Service == service)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, status), ct);
        });

    public RatingImportState GetRatingImport(int userId, string service) =>
        _ratingImports.GetValueOrDefault((userId, service)) ?? new RatingImportState();

    public void QueueRatingImportPreview(int userId, bool allRootFolders, string service)
    {
        if (FindTracker(service) is not { } tracker) return;

        var state = new RatingImportState { Running = true };
        _ratingImports[(userId, service)] = state;
        _ = Task.Run(async () =>
        {
            var local = new List<RatingImportItem>();
            try
            {
                foreach (var (seriesId, title, localRating, remoteId) in
                    await LibraryRemoteIdsAsync(userId, allRootFolders, service, CancellationToken.None))
                {
                    try
                    {
                        var entry = await tracker.GetEntryWithScoreAsync(userId, remoteId, CancellationToken.None);
                        if (entry.Score is { } score && TrackerScore.Differs(localRating, score, tracker.ScoreStep))
                        {
                            local.Add(new RatingImportItem(seriesId, title, localRating, RatingScale.Round(score)));
                            state.Items = local.ToArray();
                        }
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning("Rating import: fetch failed for '{Title}' on {Service}: {Error}", title, service, e.Message);
                    }
                    await Task.Delay(PaceFor(tracker), CancellationToken.None);
                }
            }
            catch (Exception e)
            {
                state.Error = e.Message;
                logger.LogWarning("Rating import preview crashed for {Service}: {Error}", service, e.Message);
            }
            finally
            {
                state.Running = false;
                state.ComputedAt = DateTime.UtcNow;
            }
        });
    }

    public async Task<int> ApplyRatingImportAsync(
        int userId, bool allRootFolders, string service, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var wanted = new HashSet<int>(seriesIds);
        var scores = GetRatingImport(userId, service).Items
            .Where(i => wanted.Contains(i.SeriesId))
            .ToDictionary(i => i.SeriesId, i => RatingScale.Round(i.RemoteScore));
        if (scores.Count == 0) return 0;

        return await scopeFactory.WithScopedDbAsync(async db =>
        {
            db.Scope.SetUser(userId, allRootFolders);
            var ids = await db.Series.Where(s => scores.Keys.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct);
            var existing = await db.UserSeriesStates
                .Where(x => x.UserId == userId && ids.Contains(x.SeriesId))
                .ToDictionaryAsync(x => x.SeriesId, ct);

            foreach (var seriesId in ids)
            {
                if (!existing.TryGetValue(seriesId, out var state))
                    db.UserSeriesStates.Add(state = new UserSeriesState { UserId = userId, SeriesId = seriesId });

                state.Rating = scores[seriesId];
                db.RatingSnapshots.Add(new RatingSnapshot
                {
                    UserId = userId, SeriesId = seriesId, Rating = scores[seriesId], Final = true,
                    BreakdownJson = state.RatingBreakdownJson, Origin = RatingSnapshotOrigin.Import, CreatedAt = DateTime.UtcNow,
                });
                state.ProvisionalRating = null;
                state.ProvisionalRatedAt = null;
                state.ProvisionalAtChapter = null;
                state.UpdatedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);
            if (ids.Count > 0) await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);
            return ids.Count;
        });
    }

    private Task<List<(int SeriesId, string Title, double? LocalRating, string RemoteId)>> LibraryRemoteIdsAsync(
        int userId, bool allRootFolders, string service, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            db.Scope.SetUser(userId, allRootFolders);
            var rows = await db.Series.AsNoTracking()
                .Select(s => new
                {
                    s.Id, s.Title,
                    Rating = db.UserSeriesStates
                        .Where(u => u.UserId == userId && u.SeriesId == s.Id)
                        .Select(u => u.Rating ?? u.ProvisionalRating).FirstOrDefault(),
                    s.MalId, s.AniListId, s.MangaBakaId, s.KitsuId, s.MangaUpdatesId,
                })
                .ToListAsync(ct);

            return rows
                .Select(s => (s.Id, s.Title, s.Rating,
                    RemoteId: RemoteIdFor(service, s.MalId, s.AniListId, s.MangaBakaId, s.KitsuId, s.MangaUpdatesId)))
                .Where(x => !string.IsNullOrEmpty(x.RemoteId))
                .Select(x => (x.Id, x.Title, x.Rating, x.RemoteId!))
                .ToList();
        });

    internal sealed record LibraryIds(
        int Id, int? MangaBakaId, int? AniListId, int? MalId, int? KitsuId, string? MangaUpdatesId,
        IncognitoMode Incognito);

    private Task<bool> AllRootFoldersAsync(int userId, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(db =>
            db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.AllRootFolders).FirstOrDefaultAsync(ct));

    internal Task<Dictionary<string, LibraryIds>> BuildLibraryIndexAsync(
        int userId, bool allRootFolders, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            db.Scope.SetUser(userId, allRootFolders);
            var rows = await db.Series.AsNoTracking()
                .Select(s => new
                {
                    s.Id, s.Title, s.FolderName, s.MangaBakaId, s.AniListId, s.MalId, s.KitsuId, s.MangaUpdatesId, s.Incognito
                })
                .ToListAsync(ct);

            return LibraryNameIndex.Build(rows, r => r.Id, r => [r.Title, r.FolderName],
                    key => logger.LogDebug(
                        "More than one library series is named '{Name}'; none will match a Kavita series of that name", key))
                .ToDictionary(kv => kv.Key, kv => new LibraryIds(
                    kv.Value.Id, kv.Value.MangaBakaId, kv.Value.AniListId, kv.Value.MalId,
                    kv.Value.KitsuId, kv.Value.MangaUpdatesId, kv.Value.Incognito));
        });

    private static LibraryIds? MatchLocal(
        Dictionary<string, LibraryIds> libraryIndex, KavitaClient.KavitaSeriesSummary series)
    {
        if (!libraryIndex.TryGetValue(ScrobbleMatching.NormalizeTitle(series.Name ?? ""), out var local) &&
            series.LocalizedName is { } alt)
            libraryIndex.TryGetValue(ScrobbleMatching.NormalizeTitle(alt), out local);
        return local;
    }

    // One-shots never raise MaxChapter, so detect completed all-one-shot series directly in SQL.
    private Task<Dictionary<int, bool>> FinishedOneShotsAsync(int userId, bool allRootFolders, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            db.Scope.SetUser(userId, allRootFolders);
            var rows = await db.Series.AsNoTracking()
                .Where(s => (s.TotalChapters == null || s.TotalChapters <= 1)
                    && s.Status != SeriesStatus.Ongoing && s.Status != SeriesStatus.Hiatus
                    && db.ChapterProgress.Any(p => p.UserId == userId && p.SeriesId == s.Id && p.Completed)
                    && db.Chapters.Any(c => c.SeriesId == s.Id && c.ChapterFileId != null)
                    && !db.Chapters.Any(c => c.SeriesId == s.Id && c.ChapterFileId != null
                        && (!c.IsOneShot || !db.ChapterProgress.Any(p => p.UserId == userId && p.ChapterId == c.Id && p.Completed))))
                .Select(s => new { s.Id, Completed = s.Status == SeriesStatus.Completed })
                .ToListAsync(ct);
            return rows.ToDictionary(r => r.Id, r => r.Completed);
        });

    // Precedence: saved mapping (incl. ignored) -> Maki library cross-ids -> Kavita web links -> cross-derivation -> title search.
    internal async Task<Dictionary<string, string>> ResolveAsync(
        int userId, int kavitaSeriesId, string title, string? altTitle, List<string> webLinks,
        List<string> services, Dictionary<string, LibraryIds> libraryIndex, CancellationToken ct)
    {
        var result = new Dictionary<string, string>();
        var missing = new List<string>();
        foreach (var service in services)
        {
            var mapping = await GetMappingAsync(userId, kavitaSeriesId, service, ct);
            if (mapping is not null)
            {
                if (mapping.RemoteId.Length > 0) result[service] = mapping.RemoteId;
                continue;
            }
            missing.Add(service);
        }
        if (missing.Count == 0) return result;

        var libraryIds = new Dictionary<string, string>();
        foreach (var name in new[] { title, altTitle })
        {
            var key = ScrobbleMatching.NormalizeTitle(name ?? "");
            if (key.Length > 0 && libraryIndex.TryGetValue(key, out var found))
            {
                if (found.MangaBakaId is { } mb) libraryIds.TryAdd("mangabaka", mb.ToString());
                if (found.AniListId is { } al) libraryIds.TryAdd("anilist", al.ToString());
                if (found.MalId is { } malId) libraryIds.TryAdd("mal", malId.ToString());
                if (found.KitsuId is { } kitsuId) libraryIds.TryAdd("kitsu", kitsuId.ToString());
                if (!string.IsNullOrEmpty(found.MangaUpdatesId)) libraryIds.TryAdd("mangaupdates", found.MangaUpdatesId.ToLowerInvariant());
                break;
            }
        }

        var webLinkIds = ScrobbleMatching.ParseWebLinks(webLinks);
        var ids = MergeIdsForDerivation(result, libraryIds, webLinkIds);
        await DeriveIdsAsync(ids, ct);

        foreach (var service in missing.ToList())
        {
            if (!ids.TryGetValue(service, out var id)) continue;
            var method = libraryIds.ContainsKey(service) ? "library" : webLinkIds.ContainsKey(service) ? "weblink" : "derived";
            await SaveMappingAsync(userId, kavitaSeriesId, service, id, method, title, ct);
            result[service] = id;
            missing.Remove(service);
            logger.LogInformation("Matched '{Title}' on {Service} via ids -> {RemoteId}", title, service, id);
        }

        var searchedLately = await SearchedLatelyAsync(userId, kavitaSeriesId, title, missing, ct);
        foreach (var service in missing)
        {
            if (searchedLately.Contains(service)) continue;
            var tracker = FindTracker(service)!;
            var remoteId = await MatchByTitleAsync(userId, kavitaSeriesId, title, altTitle, tracker, ct);
            await Task.Delay(PaceFor(tracker), ct);
            if (remoteId is not null)
            {
                result[service] = remoteId;
                ids[service] = remoteId;
            }
        }
        return result;
    }

    // Precedence: savedMappings win conflicts; libraryIds then webLinkIds fill remaining gaps.
    internal static Dictionary<string, string> MergeIdsForDerivation(
        IReadOnlyDictionary<string, string> savedMappings,
        IReadOnlyDictionary<string, string> libraryIds,
        IReadOnlyDictionary<string, string> webLinkIds)
    {
        var ids = new Dictionary<string, string>(savedMappings);
        foreach (var (service, id) in libraryIds) ids.TryAdd(service, id);
        foreach (var (service, id) in webLinkIds) ids.TryAdd(service, id);
        return ids;
    }

    internal async Task DeriveIdsAsync(Dictionary<string, string> ids, CancellationToken ct)
    {
        JsonElement? series = null;
        if (ids.ContainsKey("anilist") &&
            (!ids.ContainsKey("mangabaka") || !ids.ContainsKey("mal") || !ids.ContainsKey("kitsu") || !ids.ContainsKey("mangaupdates")))
            series = await mangaBaka.ResolveFromSourceAsync("anilist", ids["anilist"], ct);
        else if (ids.ContainsKey("mal") &&
            (!ids.ContainsKey("mangabaka") || !ids.ContainsKey("anilist") || !ids.ContainsKey("kitsu") || !ids.ContainsKey("mangaupdates")))
            series = await mangaBaka.ResolveFromSourceAsync("my-anime-list", ids["mal"], ct);

        if (series is { ValueKind: JsonValueKind.Object } s)
        {
            if (s.TryGetProperty("id", out var mbId) && mbId.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                ids.TryAdd("mangabaka", mbId.GetRawText().Trim('"'));

            if (s.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
            {
                if (SourceId(source, "anilist") is { } anilistId) ids.TryAdd("anilist", anilistId);
                if (SourceId(source, "my_anime_list") is { } malId) ids.TryAdd("mal", malId);
                if (SourceId(source, "kitsu") is { } kitsuId) ids.TryAdd("kitsu", kitsuId);
                if (SourceId(source, "manga_updates") is { Length: > 0 } muId) ids.TryAdd("mangaupdates", muId.ToLowerInvariant());
            }
        }

        if (ids.ContainsKey("anilist") && !ids.ContainsKey("mal") &&
            await anilist.GetMalIdAsync(ids["anilist"], ct) is { } derivedMal)
            ids["mal"] = derivedMal;

        static string? SourceId(JsonElement source, string service)
        {
            if (!source.TryGetProperty(service, out var entry) || entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("id", out var id)) return null;
            return id.ValueKind switch
            {
                JsonValueKind.Number => ((long)id.GetDouble()).ToString(),
                JsonValueKind.String => id.GetString(),
                _ => null,
            };
        }
    }

    private Task<HashSet<string>> SearchedLatelyAsync(
        int userId, int kavitaSeriesId, string title, List<string> services, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            var since = DateTime.UtcNow - UnmatchedRetry;
            var rows = await db.ScrobbleUnmatched.AsNoTracking()
                .Where(u => u.UserId == userId && u.KavitaSeriesId == kavitaSeriesId &&
                    services.Contains(u.Service) && u.Title == title && u.UpdatedAt > since)
                .Select(u => new { u.Service, u.Reason }).ToListAsync(ct);
            return rows.Where(r => !r.Reason.StartsWith(SearchFailedPrefix, StringComparison.Ordinal))
                .Select(r => r.Service).ToHashSet(StringComparer.Ordinal);
        });

    internal async Task<string?> MatchByTitleAsync(
        int userId, int kavitaSeriesId, string title, string? altTitle, IScrobbleTracker tracker, CancellationToken ct)
    {
        var service = tracker.Name;
        IReadOnlyList<ScrobbleCandidate> candidates;
        try
        {
            candidates = await tracker.SearchAsync(userId, title, ct);
            if (!string.IsNullOrEmpty(altTitle) &&
                !string.Equals(ScrobbleMatching.NormalizeTitle(altTitle), ScrobbleMatching.NormalizeTitle(title), StringComparison.Ordinal) &&
                (candidates.Count == 0 || ScrobbleMatching.BestCandidate(title, altTitle, candidates) is null))
            {
                var altCandidates = await tracker.SearchAsync(userId, altTitle, ct);
                if (altCandidates.Count > 0)
                {
                    var seen = candidates.Select(c => c.Id).ToHashSet();
                    candidates = [.. candidates, .. altCandidates.Where(c => seen.Add(c.Id))];
                }
            }
        }
        catch (TrackerException e)
        {
            logger.LogWarning("Search on {Service} for '{Title}' failed: {Error}", service, title, e.Message);
            await SaveUnmatchedAsync(userId, kavitaSeriesId, service, title, $"{SearchFailedPrefix}{e.Message}", [], ct);
            return null;
        }

        if (ScrobbleMatching.BestCandidate(title, altTitle, candidates) is { } match)
        {
            await SaveMappingAsync(userId, kavitaSeriesId, service, match.Id, "search", title, ct);
            logger.LogInformation("Matched '{Title}' on {Service} via title search -> {RemoteId} ({MatchTitle})",
                title, service, match.Id, match.Title);
            return match.Id;
        }

        await SaveUnmatchedAsync(userId, kavitaSeriesId, service, title,
            candidates.Count > 0 ? "no confident title match" : "no search results",
            candidates.Take(5).Select(c => new CandidateDto(c.Id, c.Title, c.Url)).ToList(), ct);
        logger.LogInformation("No confident match for '{Title}' on {Service} ({Count} candidates)",
            title, service, candidates.Count);
        return null;
    }

    // Explicit UserId predicates throughout: fresh background scopes are unrestricted by global query filters.
    private Task<ScrobbleMapping?> GetMappingAsync(int userId, int kavitaSeriesId, string service, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(db =>
            db.ScrobbleMappings.AsNoTracking()
                .FirstOrDefaultAsync(m => m.UserId == userId && m.KavitaSeriesId == kavitaSeriesId && m.Service == service, ct));

    public Task SaveMappingAsync(
        int userId, int kavitaSeriesId, string service, string remoteId, string method, string title, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            var existing = await db.ScrobbleMappings
                .FirstOrDefaultAsync(m => m.UserId == userId && m.KavitaSeriesId == kavitaSeriesId && m.Service == service, ct);
            if (existing is null)
            {
                db.ScrobbleMappings.Add(new ScrobbleMapping
                {
                    UserId = userId, KavitaSeriesId = kavitaSeriesId, Service = service,
                    RemoteId = remoteId, Method = method, Title = title, UpdatedAt = DateTime.UtcNow,
                });
            }
            else
            {
                if (existing.RemoteId != remoteId)
                    await db.ScrobbleSyncStates
                        .Where(s => s.UserId == userId && s.KavitaSeriesId == kavitaSeriesId && s.Service == service)
                        .ExecuteDeleteAsync(ct);
                existing.RemoteId = remoteId;
                existing.Method = method;
                existing.Title = title;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            await db.ScrobbleUnmatched
                .Where(u => u.UserId == userId && u.KavitaSeriesId == kavitaSeriesId && u.Service == service)
                .ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
        });

    private Task SaveUnmatchedAsync(
        int userId, int kavitaSeriesId, string service, string title, string reason,
        List<CandidateDto> candidates, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            var existing = await db.ScrobbleUnmatched
                .FirstOrDefaultAsync(u => u.UserId == userId && u.KavitaSeriesId == kavitaSeriesId && u.Service == service, ct);
            var json = JsonSerializer.Serialize(candidates);
            if (existing is null)
                db.ScrobbleUnmatched.Add(new ScrobbleUnmatched
                {
                    UserId = userId, KavitaSeriesId = kavitaSeriesId, Service = service,
                    Title = title, Reason = reason, CandidatesJson = json, UpdatedAt = DateTime.UtcNow,
                });
            else
            {
                existing.Title = title;
                existing.Reason = reason;
                existing.CandidatesJson = json;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
        });

    public static string? RenderError(string? error, string trackerLabel, ILocalizer localizer) =>
        error == BackedOffErrorKey ? localizer.Get(BackedOffErrorKey, new { service = trackerLabel })
        : error is not null && error.StartsWith(RemoteGonePrefix, StringComparison.Ordinal)
            ? localizer.Get(RemoteGoneErrorKey, new { service = trackerLabel, remote = error[RemoteGonePrefix.Length..] })
        : error;

    private async Task MarkRemoteGoneAsync(
        int userId, PushTarget target, IScrobbleTracker tracker, string remoteId, CancellationToken ct)
    {
        var seriesId = target.SeriesId!.Value;
        await scopeFactory.WithScopedDbAsync(async db =>
        {
            var existing = await db.SeriesScrobbleStates.FirstOrDefaultAsync(
                s => s.UserId == userId && s.SeriesId == seriesId && s.Service == tracker.Name, ct);
            if (existing is null)
                db.SeriesScrobbleStates.Add(existing = new SeriesScrobbleState
                    { UserId = userId, SeriesId = seriesId, Service = tracker.Name });
            existing.Error = RemoteGonePrefix + remoteId;
            existing.RemoteId = remoteId;
            existing.SyncedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            target.States?.Native[(seriesId, tracker.Name)] = existing;
        });

        logger.LogInformation("{Service} has no entry {RemoteId} for '{Title}'; skipped until the series is matched again",
            tracker.Name, remoteId, target.Title);
        await AddKeyedLogAsync(userId, "error", tracker.Name, target.Title, RemoteGoneErrorKey,
            new { service = tracker.Label, remote = remoteId }, ct);
    }

    private async Task<bool> BlockForPassAsync(
        int userId, IScrobbleTracker tracker, HashSet<string> blocked, WriteBatcher batcher, CancellationToken ct)
    {
        if (!blocked.Add(tracker.Name)) return false;
        if (tracker is IBatchScrobbleTracker batchTracker) batcher.Drop(batchTracker);
        logger.LogWarning("{Service} is backing off, skipped for the rest of this sync", tracker.Name);
        await AddKeyedLogAsync(userId, "error", tracker.Name, "", BackedOffErrorKey, new { service = tracker.Label }, ct);
        return true;
    }

    private async Task RecordFailureAsync(
        int userId, PushTarget target, IScrobbleTracker tracker, string title, Exception e, CancellationToken ct)
    {
        await AddLogAsync(userId, "error", tracker.Name, title, e.Message, ct);
        await SaveStateAsync(userId, target, tracker.Name, 0, 0, "", e.Message, ct);
    }

    private Task SaveStateAsync(
        int userId, PushTarget target, string service, int chapter, int volume, string status,
        string? error, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            if (target.KavitaSeriesId is int kavitaSeriesId)
            {
                var existing = await db.ScrobbleSyncStates
                    .FirstOrDefaultAsync(s => s.UserId == userId && s.KavitaSeriesId == kavitaSeriesId && s.Service == service, ct);
                if (existing is null)
                    db.ScrobbleSyncStates.Add(existing = new ScrobbleSyncState
                        { UserId = userId, KavitaSeriesId = kavitaSeriesId, Service = service });
                existing.Chapter = chapter;
                existing.Volume = volume;
                existing.Status = status;
                existing.Title = target.Title;
                existing.SyncedAt = DateTime.UtcNow;
                existing.Error = error;
                await db.SaveChangesAsync(ct);
                target.States?.Kavita[(kavitaSeriesId, service)] = existing;
            }
            else if (target.SeriesId is int seriesId)
            {
                var existing = await db.SeriesScrobbleStates
                    .FirstOrDefaultAsync(s => s.UserId == userId && s.SeriesId == seriesId && s.Service == service, ct);
                if (existing is null)
                    db.SeriesScrobbleStates.Add(existing = new SeriesScrobbleState
                        { UserId = userId, SeriesId = seriesId, Service = service });
                existing.Chapter = chapter;
                existing.Volume = volume;
                existing.Status = status;
                existing.SyncedAt = DateTime.UtcNow;
                existing.Error = error;
                existing.RemoteId = target.RemoteId ?? existing.RemoteId;
                await db.SaveChangesAsync(ct);
                target.States?.Native[(seriesId, service)] = existing;
            }
        });

    public Task DeleteMappingAsync(int userId, int kavitaSeriesId, string service, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            await db.ScrobbleMappings
                .Where(m => m.UserId == userId && m.KavitaSeriesId == kavitaSeriesId && m.Service == service)
                .ExecuteDeleteAsync(ct);
            await db.ScrobbleSyncStates
                .Where(s => s.UserId == userId && s.KavitaSeriesId == kavitaSeriesId && s.Service == service)
                .ExecuteDeleteAsync(ct);
        });

    public Task AddLogAsync(int userId, string level, string service, string title, string message, CancellationToken ct) =>
        WriteLogAsync(userId, level, service, title, message, key: null, args: null, ct);

    public Task AddKeyedLogAsync(int userId, string level, string service, string title, string key, object? args, CancellationToken ct) =>
        WriteLogAsync(userId, level, service, title, message: string.Empty, key, args, ct);

    private Task WriteLogAsync(
        int userId, string level, string service, string title, string message, string? key, object? args, CancellationToken ct) =>
        scopeFactory.WithScopedDbAsync(async db =>
        {
            db.ScrobbleLog.Add(new ScrobbleLogEntry
            {
                UserId = userId, Timestamp = DateTime.UtcNow, Level = level, Service = service, Title = title,
                MessageKey = key, ParamsJson = args is null ? null : JsonSerializer.Serialize(args), Message = message,
            });
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                "DELETE FROM ScrobbleLog WHERE UserId = {0} AND Id NOT IN " +
                "(SELECT Id FROM ScrobbleLog WHERE UserId = {0} ORDER BY Id DESC LIMIT 500)", [userId], ct);
        });

    public static readonly IReadOnlyDictionary<string, string> StatusKeys =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["reading"] = "scrobble.status.reading",
            ["completed"] = "scrobble.status.completed",
            ["plan_to_read"] = "scrobble.status.plan_to_read",
            ["other"] = "scrobble.status.other",
            ["paused"] = "scrobble.status.paused",
            ["dropped"] = "scrobble.status.dropped",
        };

    public static string StatusName(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => "reading",
        ScrobbleStatus.Completed => "completed",
        ScrobbleStatus.PlanToRead => "plan_to_read",
        ScrobbleStatus.Paused => "paused",
        ScrobbleStatus.Dropped => "dropped",
        _ => "other",
    };

    private static HashSet<int> ParseLibraryIds(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(x => int.TryParse(x, out _)).Select(int.Parse).ToHashSet();
}
