using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Localization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Parsing;
using Maki.Core.Ratings;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The scrobble sync engine: polls Kavita for reading progress, resolves each Kavita
/// series to remote ids on the connected trackers, and pushes forward-only progress
/// updates. Native port of MangaScrobbler, better integrated: Kavita connection
/// settings are shared with the scan/metadata push, and series in Maki's own
/// library match instantly via their stored MangaBaka/AniList/MAL cross-ids.
/// </summary>
public partial class ScrobbleService(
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
    KavitaLiveCoverage? liveCoverage = null,
    TrackerProgressImportService? progressImport = null)
{
    public const int DefaultIntervalMinutes = 30;

    private static readonly TimeSpan ReadingToggleRefresh = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a batched write may wait for its batch to fill. The write's plan comes from an entry
    /// read when it was queued, so this bounds how stale that read is when the write goes out.
    /// </summary>
    internal TimeSpan MaxBatchWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Polite pacing between remote API calls.</summary>
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(1.2);

    /// <summary>AniList is the strictest, at about 30 calls a minute.</summary>
    private static readonly TimeSpan AniListPace = TimeSpan.FromSeconds(2);

    internal static TimeSpan? DefaultPaceOverride { get; set; }

    internal TimeSpan? PaceOverride { get; set; }

    private TimeSpan PaceFor(IScrobbleTracker tracker) =>
        PaceOverride ?? DefaultPaceOverride ?? (tracker is AniListTracker ? AniListPace : Pace);

    private TimeSpan AniListPaceDelay => PaceOverride ?? DefaultPaceOverride ?? AniListPace;

    private readonly IScrobbleTracker[] _trackers = [anilist, mal, mangaBaka, kitsu, mangaUpdates];
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private (DateTime CheckedAt, bool Ok)? _kavitaPing;

    /// <summary>
    /// In-flight OAuth sessions: state → (verifier, redirect URI), plus the user who started the flow.
    /// <para>
    /// Carrying <see cref="OAuthSession.UserId"/> is load-bearing. The provider's callback route is
    /// exempt from authentication — the redirect arrives from AniList or MyAnimeList, not from the
    /// SPA — so the only thing that identifies the flow is the random state. Without the id baked into
    /// the session, the callback would have to guess whose account to store the token under.
    /// </para>
    /// </summary>
    public record OAuthSession(
        int UserId, string Service, string State, string CodeVerifier, string RedirectUri, DateTime CreatedAt);

    /// <summary>Keyed <c>(userId, service)</c> so two people can connect the same tracker at once.</summary>
    private readonly ConcurrentDictionary<(int UserId, string Service), OAuthSession> _oauthSessions = new();

    public bool Running { get; private set; }

    public AniListTracker AniList => anilist;
    public MalTracker Mal => mal;
    public MangaBakaTracker MangaBaka => mangaBaka;
    public KitsuTracker Kitsu => kitsu;
    public MangaUpdatesTracker MangaUpdates => mangaUpdates;
    public IReadOnlyList<IScrobbleTracker> Trackers => _trackers;

    public IScrobbleTracker? FindTracker(string service) =>
        _trackers.FirstOrDefault(t => t.Name == service);

    // ---- OAuth session memory ----

    public OAuthSession StartOAuthSession(int userId, string service, string redirectUri)
    {
        var session = new OAuthSession(
            userId,
            service,
            State: Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
            CodeVerifier: Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(40)),
            redirectUri,
            DateTime.UtcNow);
        _oauthSessions[(userId, service)] = session;
        return session;
    }

    /// <summary>
    /// Matches a callback to its session by state alone, across users, then returns the session that
    /// names its owner. Scanning is fine: there are at most a handful of flows in flight, each living
    /// fifteen minutes. The state comparison is what authenticates the callback, so it is the only
    /// thing consulted — a caller cannot ask for somebody else's session by claiming to be them.
    /// </summary>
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

    // ---- status ----

    public async Task<bool> KavitaConnectedAsync(CancellationToken ct = default)
    {
        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
        {
            return false;
        }

        if (_kavitaPing is { } cached && DateTime.UtcNow - cached.CheckedAt < TimeSpan.FromSeconds(60))
        {
            return cached.Ok;
        }

        var ok = await kavita.PingAsync(url, apiKey, ct);
        _kavitaPing = (DateTime.UtcNow, ok);
        return ok;
    }

    public async Task<DateTime?> LastSyncAtAsync(CancellationToken ct = default)
    {
        var raw = await settings.GetAsync(SettingKeys.ScrobbleLastSyncAt, ct);
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
    }

    /// <summary>Per-user, per-tracker toggle: push reading progress to this service? Unset = on.</summary>
    public async Task<bool> SyncReadingEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleReadingKey(service), ct) != "false";

    /// <summary>Per-user, per-tracker toggle: push ratings to this service? Unset = on.</summary>
    public async Task<bool> SyncRatingsEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleRatingsKey(service), ct) != "false";

    /// <summary>Per-user, per-tracker toggle: also push "so far" scores? Unset = off.</summary>
    public async Task<bool> SyncSoFarEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleSoFarKey(service), ct) == "true";

    /// <summary>Per-user, per-tracker toggle: mark chapters read up to this service's number? Unset = off.</summary>
    public async Task<bool> ImportProgressEnabledAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleImportProgressKey(service), ct) == "true";

    /// <summary>
    /// The trackers to ask "send so-far scores here too?": this reader holds sign-in details for them,
    /// syncs ratings to them, and has never answered for them. Reads stored credentials only, never a
    /// tracker, because it runs inside a rating write. <paramref name="db"/> is the caller's scoped context.
    /// </summary>
    public async Task<IReadOnlyList<(string Service, string Label)>> SoFarAskAsync(
        MakiDbContext db, int userId, CancellationToken ct = default)
    {
        var services = (await db.ScrobbleTokens.Where(t => t.UserId == userId && t.AccessToken != "").Select(t => t.Service).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var lazy = new Dictionary<string, string>
        {
            [SettingKeys.ScrobbleMangaBakaToken] = "mangabaka",
            [SettingKeys.ScrobbleKitsuEmail] = "kitsu",
            [SettingKeys.ScrobbleMangaUpdatesUsername] = "mangaupdates",
        };
        var lazyKeys = lazy.Keys.ToList();
        var rows = await db.UserSettings
            .Where(s => s.UserId == userId && (lazyKeys.Contains(s.Key) || s.Key.StartsWith("scrobble.")))
            .Select(s => new { s.Key, s.Value })
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        foreach (var (key, service) in lazy)
        {
            if (rows.TryGetValue(key, out var value) && value.Length > 0)
            {
                services.Add(service);
            }
        }

        if (services.Count == 0)
        {
            return [];
        }

        return _trackers
            .Where(t => services.Contains(t.Name) &&
                rows.GetValueOrDefault(SettingKeys.ScrobbleRatingsKey(t.Name)) != "false" &&
                !rows.ContainsKey(SettingKeys.ScrobbleSoFarKey(t.Name)))
            .Select(t => (t.Name, t.Label))
            .ToList();
    }

    public async Task<int> IntervalMinutesAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(SettingKeys.ScrobbleIntervalMinutes, ct), out var m) && m >= 5
            ? m
            : DefaultIntervalMinutes;

    // ---- scheduled tick ----

    /// <summary>
    /// Runs a sync when forced, or when the interval has elapsed and there is something to sync
    /// (a silent no-op otherwise so the log isn't spammed). "Something to sync" is Kavita being
    /// configured — its scan feeds ReadingState/StatsEvents for Rewind — or a tracker being
    /// connected, which the built-in reader's own progress is pushed to.
    /// </summary>
    public async Task TickAsync(bool force, CancellationToken ct = default)
    {
        if (!force)
        {
            var last = await LastSyncAtAsync(ct);
            var interval = TimeSpan.FromMinutes(await IntervalMinutesAsync(ct));
            if (last is { } at && DateTime.UtcNow - at < interval)
            {
                return;
            }

            var kavitaConfigured =
                !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaApiKey, ct));

            // Cheap to evaluate: the token lookup is one query, no network.
            if (!kavitaConfigured && (await ConnectedUserIdsAsync(ct)).Count == 0)
            {
                return;
            }
        }

        await SyncAsync(ct);
    }

    public async Task<List<IScrobbleTracker>> ActiveTrackersAsync(int userId, CancellationToken ct)
    {
        var active = new List<IScrobbleTracker>();
        foreach (var tracker in _trackers)
        {
            if (await tracker.ConfiguredAsync(ct) && await tracker.AuthenticatedAsync(userId, ct))
            {
                active.Add(tracker);
            }
        }

        return active;
    }

    /// <summary>
    /// Users who hold at least one tracker token, plus every user with per-user tracker credentials
    /// that are exchanged lazily rather than stored (Kitsu's and MangaUpdates' password logins, MangaBaka's PAT). One
    /// query over the token table and one over the settings table, not a probe per user per tracker.
    /// </summary>
    private async Task<List<int>> ConnectedUserIdsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var fromTokens = await db.ScrobbleTokens.Where(t => t.AccessToken != "").Select(t => t.UserId).Distinct().ToListAsync(ct);
        var lazyKeys = new[]
        {
            SettingKeys.ScrobbleMangaBakaToken, SettingKeys.ScrobbleKitsuEmail,
            SettingKeys.ScrobbleMangaUpdatesUsername,
        };
        var fromSettings = await db.UserSettings
            .Where(x => lazyKeys.Contains(x.Key) && x.Value.Length > 0)
            .Select(x => x.UserId)
            .Distinct()
            .ToListAsync(ct);

        return fromTokens.Union(fromSettings).Where(id => id != 0).Order().ToList();
    }

    // ---- the sync pass ----

    /// <summary>Runs one full sync pass. Returns a human-readable summary.</summary>
    public async Task<string> SyncAsync(CancellationToken ct = default)
    {
        if (!await _syncLock.WaitAsync(0, ct))
        {
            return "sync already running";
        }

        Running = true;
        try
        {
            return await SyncInnerAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Scrobble sync crashed");
            // The exception went to the logger on the line above. What a user needs from this row
            // is that the run died, not the stack it died on.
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
                // Skipped, every later pass would answer "sync already running" until a restart.
                _syncLock.Release();
            }
        }
    }

    /// <summary>
    /// One sync pass, over both progress sources, for every user who has something to sync.
    /// <para>
    /// The two passes keep their original division of labour. The Kavita pass reads Kavita's marks,
    /// feeds them into <see cref="ReadingProgressService"/> and pushes the merged result; it runs for
    /// exactly one user, because Kavita is one server behind one API key and everything it reports is
    /// that person's reading. The native pass covers the remainder — series the built-in reader tracks
    /// that Kavita has never reported — resolving remote ids straight from the local cross-ids, and it
    /// runs once per user with a connected tracker.
    /// </para>
    /// <para>
    /// A user is included if they have a tracker connected, and the Kavita-bound user is included even
    /// without one: the Kavita scan is what feeds <c>ReadingState</c>/<c>StatsEvents</c>, so Rewind
    /// works with no tracker at all.
    /// </para>
    /// </summary>
    private async Task<string> SyncInnerAsync(CancellationToken ct)
    {
        var kavitaUrl = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var kavitaKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        var kavitaConfigured = !string.IsNullOrWhiteSpace(kavitaUrl) && !string.IsNullOrWhiteSpace(kavitaKey);
        var kavitaUserId = kavitaConfigured ? await kavitaUser.ResolveAsync(ct) : null;

        var connected = await ConnectedUserIdsAsync(ct);
        var users = kavitaUserId is { } bound && !connected.Contains(bound)
            ? [.. connected, bound]
            : connected;

        if (users.Count == 0)
        {
            // Info, not error: with the built-in reader this is an ordinary configuration, and a
            // red log line every forced run would be noise rather than a problem to fix. Logged
            // against no user (0) — nobody is involved, so nobody's log should own it.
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
                // One user's bad data or a tracker's timeout must not stop everybody else's scrobbling
                // until the next tick.
                logger.LogError(e, "Scrobble sync failed for user {UserId}", userId);
                await AddKeyedLogAsync(userId, "error", "", "", "scrobble.log.syncCrashed", null, ct);
                summaries.Add($"user {userId}: failed");
            }
        }

        var summary = string.Join(" | ", summaries);
        logger.LogInformation("{Summary}", summary);
        return summary;
    }

    /// <summary>
    /// What a pass did. A record rather than a sentence, because the two passes used to be joined
    /// into one line ("Native: ...; Kavita: ...") whose every separator was English word order.
    /// Each pass now writes its own log row from these counts.
    /// </summary>
    /// <param name="NoProgress">
    /// Kavita only: series with pages read but no chapter finished, which is not an error and not a
    /// skip. Zero for the reader pass, where it cannot happen.
    /// </param>
    internal readonly record struct PassCounts(int Updated, int Skipped, int Errors, int NoProgress = 0)
    {
        /// <summary>For the developer log line only. No user reads this.</summary>
        public override string ToString() =>
            $"{Updated} updated, {Skipped} up-to-date, {Errors} errors" +
            (NoProgress > 0 ? $", {NoProgress} with pages read but no fully-read chapter" : "");
    }

    /// <summary>One user's share of a sync pass. Their trackers, their marks, their log lines.</summary>
    private async Task<string> SyncUserAsync(
        int userId, string? kavitaUrl, string? kavitaKey, bool ownsKavita, CancellationToken ct)
    {
        var trackers = await ActiveTrackersAsync(userId, ct);
        var pushEnabled = trackers.Count > 0;

        if (!pushEnabled)
        {
            await AddKeyedLogAsync(userId, "info", "", "", "scrobble.log.noTracker", null, ct);
        }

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

        var kavitaUnread = new HashSet<int>();
        if (ownsKavita)
        {
            var kavitaCounts = await KavitaPassAsync(
                userId, kavitaUrl!, kavitaKey!, trackers, pushEnabled, oneShots, blocked, ct, kavitaUnread);
            await LogPassAsync(userId, "scrobble.log.kavitaPass", kavitaCounts, ct);
            parts.Add($"kavita: {kavitaCounts}");
        }

        if (progressImport is not null)
        {
            // Last, so reading Kavita reports has already been counted: the import raises the same mark
            // silently, and would leave the Kavita pass nothing to record.
            var imported = await ImportPassAsync(
                userId, trackers, ownsKavita, progressImport, blocked, ct, kavitaUnread);
            if (imported > 0)
            {
                parts.Add($"imported: {imported} chapters");
            }
        }

        return $"user {userId}: {string.Join("; ", parts)}";
    }

    /// <summary>Imports progress from every tracker the user switched it on for. Returns the chapters marked read.</summary>
    internal async Task<int> ImportPassAsync(
        int userId, IReadOnlyList<IScrobbleTracker> trackers, bool ownsKavita, TrackerProgressImportService importer,
        HashSet<string> blocked, CancellationToken ct, IReadOnlySet<int>? skip = null)
    {
        var chapters = 0;
        Dictionary<bool, PassStates> states = [];
        foreach (var tracker in trackers)
        {
            if (blocked.Contains(tracker.Name) || !await ImportProgressEnabledAsync(userId, tracker.Name, ct))
            {
                continue;
            }

            try
            {
                var imported = await importer.ImportAsync(
                    userId, await AllRootFoldersAsync(userId, ct), ownsKavita, tracker,
                    () => ImportProgressEnabledAsync(userId, tracker.Name, ct), ct, skip);
                foreach (var series in imported)
                {
                    chapters += series.Marked;
                    await RecordImportedAsync(userId, tracker, series, states, ct);
                    await AddKeyedLogAsync(userId, "info", tracker.Name, series.Title, "scrobble.log.imported",
                        new { count = series.Marked, chapter = series.Chapter.ToString("0.###", CultureInfo.InvariantCulture) },
                        ct);
                }
            }
            catch (TrackerBackOffException)
            {
                logger.LogWarning("{Service} is backing off, progress not imported", tracker.Name);
                await AddKeyedLogAsync(
                    userId, "error", tracker.Name, "", BackedOffErrorKey, new { service = tracker.Label }, ct);
            }
            catch (TrackerSignInRefusedException e)
            {
                logger.LogWarning("{Service} progress not imported for user {UserId}: {Error}", tracker.Name, userId, e.Message);
                await AddKeyedLogAsync(
                    userId, "error", tracker.Name, "", SignInRefusedErrorKey, new { service = tracker.Label }, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Could not import {Service} progress for user {UserId}: {Error}",
                    tracker.Name, userId, e.Message);
                await AddKeyedLogAsync(userId, "error", tracker.Name, "", "scrobble.log.importFailed",
                    new { detail = e.Message }, ct);
            }
        }

        return chapters;
    }

    /// <summary>
    /// Records the entry an import just read as this series' sync state. Without it the next push pass finds
    /// the mark ahead of that state and asks the tracker about every imported series, one paced call each.
    /// </summary>
    private async Task RecordImportedAsync(
        int userId, IScrobbleTracker tracker, TrackerProgressImportService.ImportedSeries series,
        Dictionary<bool, PassStates> states, CancellationToken ct)
    {
        var entry = series.Entry;
        if (entry.Status != ScrobbleStatus.Completed && entry.TotalChapters is { } total && entry.Chapters >= total)
        {
            // Read to the end but not completed there: the push still has that to say.
            return;
        }

        var kavitaSeriesId = series.KavitaSeriesId;
        var byKavita = kavitaSeriesId is not null;
        if (!states.TryGetValue(byKavita, out var known))
        {
            states[byKavita] = known = await LoadStatesAsync(userId, byKavita, ct);
        }

        // The list carries no volumes, so what was recorded stays.
        var volume = kavitaSeriesId is { } id
            ? known.Kavita.GetValueOrDefault((id, tracker.Name))?.Volume
            : known.Native.GetValueOrDefault((series.SeriesId, tracker.Name))?.Volume;
        await SaveStateAsync(
            userId, new PushTarget(kavitaSeriesId, series.SeriesId, series.Title, known, entry.RemoteId), tracker.Name,
            entry.Chapters ?? 0, volume ?? 0, StatusName(entry.Status), null, ct);
    }

    private Task LogPassAsync(int userId, string key, PassCounts counts, CancellationToken ct) =>
        AddKeyedLogAsync(userId, "info", "", "", key, new
        {
            updated = counts.Updated,
            skipped = counts.Skipped,
            errors = counts.Errors,
            noProgress = counts.NoProgress,
        }, ct);

    /// <summary>The Kavita-driven pass: read progress from Kavita, merge it, push the result.</summary>
    /// <param name="unread">
    /// Filled with the library series whose Kavita progress was not recorded this time. The progress import
    /// leaves them alone, or it would raise their mark first and Rewind would never see that reading.
    /// </param>
    private async Task<PassCounts> KavitaPassAsync(
        int userId, string kavitaUrl, string kavitaKey, List<IScrobbleTracker> trackers, bool pushEnabled,
        Dictionary<int, bool> oneShots, HashSet<string> blocked, CancellationToken ct, HashSet<int> unread)
    {
        List<KavitaClient.KavitaSeriesSummary> seriesList;
        try
        {
            seriesList = await kavita.GetAllSeriesAsync(kavitaUrl, kavitaKey, ct);
        }
        catch (Exception e)
        {
            // Kavita's own words, so the row above passes them through untranslated. The pass
            // itself just counts as one failure.
            await AddLogAsync(userId, "error", "kavita", "", e.Message, ct);
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            unread.UnionWith(await db.ReadingStates
                .Where(r => r.UserId == userId && r.KavitaSeriesId != null && r.SeriesId != null)
                .Select(r => r.SeriesId!.Value)
                .ToListAsync(ct));
            return new PassCounts(0, 0, 1);
        }

        var allRootFolders = await AllRootFoldersAsync(userId, ct);
        var libraryFilter = ParseLibraryIds(await settings.GetAsync(SettingKeys.ScrobbleLibraryIds, ct));
        var planToRead = await userSettings.GetAsync(userId, SettingKeys.ScrobblePlanToRead, ct) == "true";
        var libraryIndex = await BuildLibraryIndexAsync(userId, allRootFolders, ct);

        var matchedIds = seriesList
            .Select(s => MatchLocal(libraryIndex, s)?.Id)
            .OfType<int>()
            .ToHashSet();
        var boundarySource = await volumeBoundaries.LoadAsync(userId, allRootFolders, matchedIds, ct);
        var coverage = liveCoverage?.Begin();
        var heldStatuses = await HeldStatusesAsync(userId, ct);
        var (oldNumbers, adopted) = await OldNumbersAsync(userId, ct);

        int updates = 0, errors = 0, skipped = 0, noProgress = 0;
        var batcher = new WriteBatcher(userId, MaxBatchWait, logger, ct);
        var readingEnabled = new ReadingToggles(this, userId, trackers);
        var states = await LoadStatesAsync(userId, kavita: true, ct);

        foreach (var series in seriesList)
        {
            ct.ThrowIfCancellationRequested();
            await batcher.FlushStaleAsync();
            await readingEnabled.RefreshAsync(ct);

            if (libraryFilter.Count > 0 && !libraryFilter.Contains(series.LibraryId))
            {
                continue;
            }

            if (series.Pages <= 0)
            {
                continue;
            }

            var title = series.Name ?? "";

            // Always read chapter-level progress: Kavita's series-level pagesRead
            // aggregate can be stale (often stuck at 0).
            List<KavitaProgress.KavitaVolumeDto> volumesRaw;
            try
            {
                if (coverage?.Reuse(series) is { } reused)
                {
                    volumesRaw = reused;
                }
                else
                {
                    volumesRaw = await kavita.GetVolumesAsync(kavitaUrl, kavitaKey, series.Id, ct);
                    coverage?.Fetched(series, volumesRaw);
                }
            }
            catch (Exception e)
            {
                coverage?.Failed(series.Id);
                if (MatchLocal(libraryIndex, series) is { } unreadSeries)
                {
                    unread.Add(unreadSeries.Id);
                }

                logger.LogWarning("Failed to read progress for '{Title}': {Error}", title, e.Message);
                await AddKeyedLogAsync(userId, "error", "kavita", title,
                    "scrobble.log.progressReadFailed", new { detail = e.Message }, ct);
                errors++;
                continue;
            }

            // When a Kavita "volume" is actually one of Maki's own multi-chapter
            // archives (import/rescan grouped several Chapters under one ChapterFile),
            // Kavita only reports one pagesRead counter for the whole thing. The page
            // positions where each chapter starts inside that archive let a partially-read
            // volume still count the chapters already finished, for the trackers and for
            // the per-chapter read marks alike.
            var localSeries = MatchLocal(libraryIndex, series);
            var progress = KavitaProgress.Compute(volumesRaw,
                localSeries is null ? null : volumeBoundaries.For(boundarySource, localSeries.Id));
            if (localSeries is not null && oldNumbers.Contains(localSeries.Id))
            {
                unread.Add(localSeries.Id);
                if (!adopted.Contains(series.Id))
                {
                    continue;
                }

                // Only what Maki has recorded itself goes on to the trackers.
                progress = KavitaProgress.Compute([]);
            }

            var maxChapter = (decimal)progress.MaxChapter;

            if (localSeries is not null)
            {
                // Per-chapter read state is what the UI counts, so it has to be written here and
                // not only by the one-off import — otherwise reading done in Kavita after an import
                // never shows up as read. Uses the payload already fetched above; failure is
                // non-fatal, the next tick retries.
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var externalReads = scope.ServiceProvider.GetRequiredService<ExternalReadSyncService>();
                    var marked = await externalReads.MarkAsync(userId, localSeries.Id, progress, ct);
                    if (marked > 0)
                    {
                        logger.LogInformation(
                            "Marked {Count} chapter(s) read from Kavita for '{Title}'", marked, title);
                    }
                }
                catch (Exception e)
                {
                    logger.LogWarning(
                        "Could not record Kavita read state for '{Title}': {Error}", title, e.Message);
                }
            }

            // Scrobble the MERGED marks, not Kavita's raw numbers: a series read in Maki's own
            // reader can be well ahead of what Kavita reports, and the trackers would otherwise
            // never hear about it (ScrobblePlanner is forward-only, so nothing would push). The
            // merge is a Math.Max, so for a Kavita-only series this is exactly Kavita's number.
            var merged = new ReadingProgressService.Marks((double)maxChapter, progress.MaxVolume);
            try
            {
                using var scope = scopeFactory.CreateScope();
                if (localSeries is not null)
                {
                    maxChapter = (decimal)await KavitaNumberHold.HighestReadAsync(
                        scope.ServiceProvider.GetRequiredService<MakiDbContext>(), userId, localSeries.Id, progress.MaxChapter, ct);
                }

                var readingProgress = scope.ServiceProvider.GetRequiredService<ReadingProgressService>();
                merged = await readingProgress.TrackKavitaAsync(
                    userId, series.Id, title, localSeries?.Id, (double)maxChapter, progress.MaxVolume, ct);
            }
            catch (Exception e)
            {
                logger.LogWarning("Reading-stats tracking failed for '{Title}': {Error}", title, e.Message);
                if (localSeries is not null)
                {
                    unread.Add(localSeries.Id);
                }
            }

            var chapter = (int)Math.Floor(merged.MaxChapter);
            var volume = (int)Math.Floor(merged.MaxVolume);
            var completedLocally = false;
            var finished = localSeries is not null && oneShots.TryGetValue(localSeries.Id, out completedLocally);

            ScrobbleStatus? fallbackStatus = null;
            if (chapter <= 0 && volume <= 0)
            {
                if (!finished && progress.ReadPages > 0)
                {
                    noProgress++;
                    logger.LogInformation("'{Title}': {Pages} pages read but no fully-read chapter/volume",
                        title, progress.ReadPages);
                }

                // nothing scrobbable yet — list the series as planning/reading
                if (planToRead)
                {
                    fallbackStatus = progress.ReadPages > 0 ? ScrobbleStatus.Reading : ScrobbleStatus.PlanToRead;
                }
            }

            // Reading stats above (TrackKavitaAsync) already ran, this only withholds the tracker push.
            if (!pushEnabled || !SendsFromKavita(
                    chapter, volume, finished, planToRead, localSeries is { Incognito: not IncognitoMode.Off }))
            {
                continue;
            }

            // figure out which trackers actually need an update before doing any
            // remote matching/lookups
            var held = localSeries is null ? null : heldStatuses.GetValueOrDefault(localSeries.Id);
            var pending = new List<IScrobbleTracker>();
            foreach (var tracker in trackers)
            {
                // Per-tracker "scrobble reading" toggle — skip pushing progress to a tracker the
                // user turned reading off for (local Rewind stats above are unaffected).
                if (!readingEnabled.Enabled(tracker.Name) || blocked.Contains(tracker.Name))
                {
                    continue;
                }

                var state = states.Kavita.GetValueOrDefault((series.Id, tracker.Name));
                if (state is not null &&
                    Settled(state.Chapter, state.Volume, state.Status, state.Error, chapter, volume, finished, held))
                {
                    skipped++;
                    continue;
                }

                pending.Add(tracker);
            }

            if (pending.Count == 0)
            {
                continue;
            }

            List<string> webLinks;
            try
            {
                webLinks = await kavita.GetWebLinksAsync(kavitaUrl, kavitaKey, series.Id, ct);
            }
            catch
            {
                webLinks = [];
            }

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
                if (blocked.Contains(tracker.Name) || !mappings.TryGetValue(tracker.Name, out var remoteId))
                {
                    continue;
                }

                var target = new PushTarget(series.Id, localSeries?.Id, title, states);
                async Task FailedAsync(Exception e)
                {
                    if (e is TrackerEntryNotFoundException)
                    {
                        // The remote id is dead (AniList entry deleted/merged). Drop the stale mapping so
                        // the next sync re-matches by title, instead of hard-erroring on it every pass.
                        await DeleteMappingAsync(userId, series.Id, tracker.Name, ct);
                        states.Kavita.Remove((series.Id, tracker.Name));
                        await AddKeyedLogAsync(userId, "info", tracker.Name, title,
                            "scrobble.log.remoteEntryGone", new { remote = remoteId }, ct);
                        logger.LogInformation(
                            "Cleared stale {Service} mapping for '{Title}' (remote id {RemoteId} not found)",
                            tracker.Name, title, remoteId);
                        return;
                    }

                    if (e is TrackerBackOffException or TrackerSignInRefusedException)
                    {
                        if (await BlockForPassAsync(userId, tracker, blocked, batcher, e, ct))
                        {
                            errors++;
                        }

                        return;
                    }

                    errors++;
                    logger.LogWarning("Update failed for '{Title}' on {Service}: {Error}",
                        title, tracker.Name, e.Message);
                    await RecordFailureAsync(userId, target, tracker, title, e, ct);
                }

                try
                {
                    var changed = await PushAsync(userId, tracker, remoteId, target, chapter, volume,
                        fallbackStatus, ct, finished, completedLocally,
                        batcher, async error =>
                        {
                            if (error is null)
                            {
                                updates++;
                            }
                            else
                            {
                                await FailedAsync(error);
                            }
                        },
                        held);
                    if (changed)
                    {
                        updates++;
                    }
                }
                catch (Exception e)
                {
                    await FailedAsync(e);
                }

                if (!blocked.Contains(tracker.Name))
                {
                    await Task.Delay(PaceFor(tracker), ct);
                }
            }
        }

        await batcher.FlushAsync();
        coverage?.Complete();
        return new PassCounts(updates, skipped, errors, noProgress);
    }

    /// <summary>
    /// The built-in reader's pass: pushes progress for series that have a native
    /// <see cref="ReadingState"/> row that the Kavita pass above did not already cover this tick.
    /// <para>
    /// A row's <see cref="ReadingState.KavitaSeriesId"/> is a one-way adoption stamp — once Kavita
    /// reports a series it is set forever, even after Kavita is unconfigured — so excluding every
    /// adopted row unconditionally would silently orphan it: the Kavita pass stops running the
    /// moment <c>ownsKavita</c> is false, and nothing else would ever push that series again even
    /// as the built-in reader keeps advancing it. So the exclusion only applies when
    /// <paramref name="ownsKavita"/> is true for this tick (the Kavita pass just handled those rows);
    /// otherwise every row with progress is fair game here, adopted or not.
    /// </para>
    /// <para>
    /// Remote ids come straight off the series' own MangaBaka/AniList/MAL/Kitsu/MangaUpdates columns, the same
    /// resolution <see cref="PushRatingAsync"/> uses. There is deliberately no title-search
    /// fallback and no unmatched-review queue here: a series without cross-ids simply isn't
    /// pushed, and the user fixes that through the existing metadata match UI, which is where
    /// those ids come from in the first place.
    /// </para>
    /// <para>
    /// Internal rather than private so <c>ScrobbleServiceTests</c> can exercise the cross-user
    /// <c>DataScope</c> narrowing directly, without wiring up every remote tracker.
    /// </para>
    /// </summary>
    internal async Task<PassCounts> NativePassAsync(
        int userId, List<IScrobbleTracker> trackers, bool ownsKavita, CancellationToken ct,
        Dictionary<int, bool>? oneShots = null, HashSet<string>? blocked = null)
    {
        blocked ??= new HashSet<string>(StringComparer.Ordinal);
        var work = await NativeWorkAsync(userId, ownsKavita, oneShots, ct);

        int updates = 0, errors = 0, skipped = 0;
        var batcher = new WriteBatcher(userId, MaxBatchWait, logger, ct);
        var pass = new NativePass(
            trackers, blocked, batcher, new ReadingToggles(this, userId, trackers),
            await LoadStatesAsync(userId, kavita: false, ct));

        foreach (var item in work)
        {
            ct.ThrowIfCancellationRequested();
            await batcher.FlushStaleAsync();
            await PushNativeRowAsync(userId, item, pass, ct, Counters);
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

    /// <summary>
    /// What the reader pass has to say to the trackers for this user, before any of them is asked. The
    /// Scrobble page counts from the same list (<see cref="StandingAsync"/>).
    /// </summary>
    private async Task<List<NativeWork>> NativeWorkAsync(
        int userId, bool ownsKavita, Dictionary<int, bool>? oneShots, CancellationToken ct)
    {
        List<NativeProgress> rows;
        List<NativeProgress> zeroProgress;
        HashSet<int> archived;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(userId, await AllRootFoldersAsync(userId, ct));
            rows = await db.ReadingStates
                .Where(r => r.UserId == userId && r.SeriesId != null && (r.MaxChapter > 0 || r.MaxVolume > 0) &&
                    (!ownsKavita || r.KavitaSeriesId == null))
                .Join(db.Series, r => r.SeriesId, s => s.Id, (r, s) => new { r, s })
                .Where(x => x.s.Incognito == IncognitoMode.Off)
                .Select(x => new NativeProgress(
                    x.s.Id, x.s.Title, x.r.MaxChapter, x.r.MaxVolume,
                    x.s.MalId, x.s.AniListId, x.s.MangaBakaId, x.s.KitsuId, x.s.MangaUpdatesId))
                .ToListAsync(ct);

            // Series a tracker has never heard of yet — no ReadingState row at all, or one still at
            // zero. Mirrors the Kavita pass's fallbackStatus: nothing scrobbable yet, but worth
            // listing as plan-to-read so a newly added series shows up on the tracker immediately
            // instead of only once the user starts reading it. Only skip a Kavita-adopted zero-progress
            // row when the Kavita pass is actually covering it this tick, same reasoning as above.
            var trackedSeriesIds = rows.Select(r => r.SeriesId).ToHashSet();
            var kavitaTrackedSeriesIds = ownsKavita
                ? await db.ReadingStates
                    .Where(r => r.UserId == userId && r.SeriesId != null && r.KavitaSeriesId != null)
                    .Select(r => r.SeriesId!.Value)
                    .ToListAsync(ct)
                : [];

            // Archived series stay in: a finished one-shot among them still reports its completion.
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
            archived = candidates.Where(c => c.Archived).Select(c => c.Row.SeriesId).ToHashSet();
            zeroProgress = candidates
                .Select(c => c.Row)
                .Where(s => !trackedSeriesIds.Contains(s.SeriesId) && !kavitaTrackedSeriesIds.Contains(s.SeriesId))
                .ToList();
        }

        oneShots ??= await FinishedOneShotsAsync(userId, await AllRootFoldersAsync(userId, ct), ct);
        var held = await HeldStatusesAsync(userId, ct);

        var work = new List<NativeWork>(rows.Count);
        foreach (var row in rows)
        {
            var finished = oneShots.TryGetValue(row.SeriesId, out var completedLocally);
            work.Add(new NativeWork(
                row, (int)Math.Floor(row.MaxChapter), (int)Math.Floor(row.MaxVolume), null, finished, completedLocally,
                held.GetValueOrDefault(row.SeriesId)));
        }

        // A one-shot never raises MaxChapter, so a finished one sits here with the unstarted series.
        var planToRead = await userSettings.GetAsync(userId, SettingKeys.ScrobblePlanToRead, ct) == "true";
        foreach (var row in zeroProgress)
        {
            var finished = oneShots.TryGetValue(row.SeriesId, out var completedLocally);
            var planToReadRow = planToRead && !archived.Contains(row.SeriesId);
            if (finished || planToReadRow)
            {
                work.Add(new NativeWork(
                    row, 0, 0, planToReadRow ? ScrobbleStatus.PlanToRead : null, finished, completedLocally, null));
            }
        }

        return work;
    }

    /// <summary>Pushes one native-pass row to every eligible tracker; reports outcomes via <paramref name="report"/>.</summary>
    private async Task PushNativeRowAsync(
        int userId, NativeWork work, NativePass pass, CancellationToken ct, Action<bool, bool, bool> report)
    {
        var (row, chapter, volume, fallbackStatus, finished, completedLocally, held) = work;
        var (trackers, blocked, batcher, toggles, states) = pass;
        await toggles.RefreshAsync(ct);
        foreach (var tracker in trackers)
        {
            if (blocked.Contains(tracker.Name) || !toggles.Enabled(tracker.Name))
            {
                continue;
            }

            var remoteId = row.RemoteId(tracker.Name);
            if (string.IsNullOrEmpty(remoteId))
            {
                continue;
            }

            var state = NativeStateFor(states, row.SeriesId, tracker.Name, remoteId);
            if (state?.Error == RemoteGonePrefix + remoteId)
            {
                continue;
            }

            if (state is not null &&
                Settled(state.Chapter, state.Volume, state.Status, state.Error, chapter, volume, finished, held))
            {
                report(false, true, false);
                continue;
            }

            var target = new PushTarget(null, row.SeriesId, row.Title, states, remoteId);
            async Task FailedAsync(Exception e)
            {
                if (e is TrackerBackOffException or TrackerSignInRefusedException)
                {
                    if (await BlockForPassAsync(userId, tracker, blocked, batcher, e, ct))
                    {
                        report(false, false, true);
                    }

                    return;
                }

                report(false, false, true);
                if (e is TrackerEntryNotFoundException)
                {
                    await MarkRemoteGoneAsync(userId, target, tracker, remoteId, ct);
                    return;
                }

                logger.LogWarning("Native update failed for '{Title}' on {Service}: {Error}",
                    row.Title, tracker.Name, e.Message);
                await RecordFailureAsync(userId, target, tracker, row.Title, e, ct);
            }

            try
            {
                if (await PushAsync(
                        userId, tracker, remoteId, target, chapter, volume, fallbackStatus, ct, finished,
                        completedLocally, batcher,
                        async error =>
                        {
                            if (error is null)
                            {
                                report(true, false, false);
                            }
                            else
                            {
                                await FailedAsync(error);
                            }
                        },
                        held))
                {
                    report(true, false, false);
                }
            }
            catch (Exception e)
            {
                await FailedAsync(e);
            }

            if (!blocked.Contains(tracker.Name))
            {
                await Task.Delay(PaceFor(tracker), ct);
            }
        }
    }

    /// <summary>
    /// The series <see cref="KavitaNumberHold"/> holds, and which Kavita series already have a reading state for them.
    /// </summary>
    private async Task<(HashSet<int> Held, HashSet<int> Adopted)> OldNumbersAsync(int userId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var held = await KavitaNumberHold.HeldAsync(db, ct);
        return (held, held.Count == 0
            ? []
            : (await db.ReadingStates
                .Where(r => r.UserId == userId && r.KavitaSeriesId != null && r.SeriesId != null && held.Contains(r.SeriesId.Value))
                .Select(r => r.KavitaSeriesId!.Value)
                .ToListAsync(ct)).ToHashSet());
    }

    /// <summary>
    /// The series this reader holds at On hold, Dropped or Completed in Maki, as the tracker status each
    /// one is pushed as. Everything else is pushed from reading progress alone.
    /// </summary>
    private async Task<Dictionary<int, ScrobbleStatus?>> HeldStatusesAsync(int userId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == userId &&
                        (s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped ||
                         s.Status == ReadingStatus.Completed))
            .ToDictionaryAsync(s => s.SeriesId, s => HeldAs(s.Status), ct);
    }

    /// <summary>The tracker status a Maki reading status holds a series at, or null for none.</summary>
    public static ScrobbleStatus? HeldAs(ReadingStatus status) => status switch
    {
        ReadingStatus.OnHold => ScrobbleStatus.Paused,
        ReadingStatus.Dropped => ScrobbleStatus.Dropped,
        ReadingStatus.Completed => ScrobbleStatus.Completed,
        _ => null,
    };

    /// <summary>
    /// Whether the last recorded push already carries the held status, so a series whose progress
    /// was pushed before it was put on hold is visited again to move it.
    /// </summary>
    private static bool HeldSettled(string? recorded, ScrobbleStatus? held) =>
        held is not { } status || recorded == StatusName(status) || recorded == StatusName(ScrobbleStatus.Completed);

    /// <summary>
    /// Whether the Kavita pass has anything to tell the trackers about a series it read. A finished one-shot
    /// has no chapter mark by nature; the planner decides what it means.
    /// </summary>
    private static bool SendsFromKavita(int chapter, int volume, bool finished, bool planToRead, bool incognito) =>
        !incognito && (chapter > 0 || volume > 0 || finished || planToRead);

    /// <summary>
    /// Whether what a tracker was last sent already covers the present progress, so a sync leaves the
    /// series alone and the Scrobble page counts it as in step.
    /// </summary>
    private static bool Settled(
        int sentChapter, int sentVolume, string? sentStatus, string? error,
        int chapter, int volume, bool finished, ScrobbleStatus? held) =>
        string.IsNullOrEmpty(error) && sentChapter >= (finished ? Math.Max(chapter, 1) : chapter) &&
        sentVolume >= volume && HeldSettled(sentStatus, held);

    /// <summary>
    /// The recorded state for the entry the series is matched to now. One for another entry says nothing
    /// about this one.
    /// </summary>
    private static SeriesScrobbleState? NativeStateFor(PassStates states, int seriesId, string service, string remoteId)
    {
        var state = states.Native.GetValueOrDefault((seriesId, service));
        return state?.RemoteId is { } pushedTo && pushedTo != remoteId ? null : state;
    }

    private sealed record NativeProgress(
        int SeriesId, string Title, double MaxChapter, double MaxVolume,
        int? MalId, int? AniListId, int? MangaBakaId, int? KitsuId, string? MangaUpdatesId)
    {
        public string? RemoteId(string service) => service switch
        {
            "mal" => MalId?.ToString(),
            "anilist" => AniListId?.ToString(),
            "mangabaka" => MangaBakaId?.ToString(),
            "kitsu" => KitsuId?.ToString(),
            "mangaupdates" => MangaUpdatesId,
            _ => null,
        };
    }

    private sealed record NativeWork(
        NativeProgress Row, int Chapter, int Volume, ScrobbleStatus? Fallback, bool Finished, bool CompletedLocally,
        ScrobbleStatus? Held);

    private sealed record NativePass(
        List<IScrobbleTracker> Trackers, HashSet<string> Blocked, WriteBatcher Batcher, ReadingToggles Toggles,
        PassStates States);

    /// <summary>
    /// The per-tracker "scrobble reading" switches, read once and refreshed every 30 s, so switching one
    /// off mid-pass stops its pushes within that window without a settings read per series.
    /// </summary>
    private sealed class ReadingToggles(ScrobbleService owner, int userId, IReadOnlyList<IScrobbleTracker> trackers)
    {
        private readonly Dictionary<string, bool> _enabled = [];
        private DateTime _readAt = DateTime.MinValue;

        public async Task RefreshAsync(CancellationToken ct)
        {
            if (DateTime.UtcNow - _readAt <= ReadingToggleRefresh)
            {
                return;
            }

            foreach (var tracker in trackers)
            {
                _enabled[tracker.Name] = await owner.SyncReadingEnabledAsync(userId, tracker.Name, ct);
            }

            _readAt = DateTime.UtcNow;
        }

        public bool Enabled(string service) => _enabled[service];
    }

    /// <summary>
    /// A pass's copy of the user's recorded sync states, read in one query before the loop and kept in
    /// step by every save that names it, so the per-series check costs no query.
    /// </summary>
    private sealed class PassStates
    {
        public Dictionary<(int KavitaSeriesId, string Service), ScrobbleSyncState> Kavita { get; init; } = [];
        public Dictionary<(int SeriesId, string Service), SeriesScrobbleState> Native { get; init; } = [];
    }

    private async Task<PassStates> LoadStatesAsync(int userId, bool kavita, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return kavita
            ? new PassStates
            {
                Kavita = await db.ScrobbleSyncStates.AsNoTracking()
                    .Where(s => s.UserId == userId)
                    .ToDictionaryAsync(s => (s.KavitaSeriesId, s.Service), ct),
            }
            : new PassStates
            {
                Native = await db.SeriesScrobbleStates.AsNoTracking()
                    .Where(s => s.UserId == userId)
                    .ToDictionaryAsync(s => (s.SeriesId, s.Service), ct),
            };
    }

    /// <summary>
    /// Where a push records its result. A Kavita-driven push writes the Kavita-keyed
    /// <see cref="ScrobbleSyncState"/>; a reader-driven one writes <see cref="SeriesScrobbleState"/>.
    /// Kept as two tables because the Kavita key space is shared with ScrobbleMapping and
    /// ScrobbleUnmatched and is reverse-derived by title elsewhere.
    /// </summary>
    private readonly record struct PushTarget(
        int? KavitaSeriesId, int? SeriesId, string Title, PassStates? States = null, string? RemoteId = null);

    /// <summary>Forward-only update of one tracker. Returns true when a write happened.</summary>
    private async Task<bool> PushAsync(
        int userId, IScrobbleTracker tracker, string remoteId, PushTarget target,
        int chapter, int volume, ScrobbleStatus? fallbackStatus, CancellationToken ct, bool finished = false,
        bool completedLocally = false, WriteBatcher? batcher = null, Func<Exception?, Task>? onQueued = null,
        ScrobbleStatus? held = null)
    {
        var title = target.Title;
        var entry = await tracker.GetEntryAsync(userId, remoteId, ct);
        var plan = ScrobblePlanner.Decide(entry, chapter, volume, fallbackStatus, finished, completedLocally, held);

        if (!plan.Write)
        {
            await SaveStateAsync(userId, target, tracker.Name, plan.Chapter, plan.Volume,
                StatusName(plan.RecordStatus), null, ct);
            return false;
        }

        // A write is a second call right after the read; the other trackers tolerate that.
        if (tracker is AniListTracker)
        {
            await Task.Delay(AniListPaceDelay, ct);
        }

        // A re-read stays a re-read: only progress is written, not the Reading status it maps to.
        var keepStatus = entry.Repeating && plan.PushStatus == ScrobbleStatus.Reading;
        if (batcher is not null && onQueued is not null && tracker is IBatchScrobbleTracker batchTracker)
        {
            await batcher.QueueAsync(batchTracker,
                new ScrobbleWrite(remoteId, plan.Chapter, plan.Volume, plan.PushStatus, keepStatus),
                async (sent, error) =>
                {
                    if (error is null)
                    {
                        try
                        {
                            await CompletePushAsync(userId, tracker, remoteId, target, entry, plan, sent.Chapter, ct);
                        }
                        catch (Exception e)
                        {
                            error = e;
                        }
                    }

                    await onQueued(error);
                });
            return false;
        }

        await tracker.UpdateAsync(userId, remoteId, plan.Chapter, plan.Volume, plan.PushStatus, ct, keepStatus);
        await CompletePushAsync(userId, tracker, remoteId, target, entry, plan, plan.Chapter, ct);
        return true;
    }

    private async Task CompletePushAsync(
        int userId, IScrobbleTracker tracker, string remoteId, PushTarget target, RemoteEntry entry,
        ScrobblePlan plan, int sentChapter, CancellationToken ct)
    {
        var title = target.Title;
        await RecordPushAsync(userId, tracker.Name, remoteId, entry, sentChapter, ct);
        await SaveStateAsync(userId, target, tracker.Name, plan.Chapter, plan.Volume,
            StatusName(plan.RecordStatus), null, ct, pushed: true);

        // Three shapes rather than one string glued together, because where the status goes and
        // whether a volume is named at all differ per language.
        var status = StatusName(plan.PushStatus);
        if (plan.Chapter <= 0 && plan.Volume <= 0)
        {
            await AddKeyedLogAsync(userId, "info", tracker.Name, title,
                "scrobble.log.addedToList", new { status }, ct);
        }
        else
        {
            await AddKeyedLogAsync(userId, "info", tracker.Name, title,
                plan.Volume > 0 ? "scrobble.log.pushedWithVolume" : "scrobble.log.pushed",
                new { chapter = plan.Chapter, volume = plan.Volume, status }, ct);
        }
        logger.LogInformation("Updated '{Title}' on {Service}: ch {Chapter} vol {Volume} ({Status})",
            title, tracker.Name, plan.Chapter, plan.Volume, StatusName(plan.PushStatus));
    }

    /// <summary>
    /// Remembers a number Maki raised a tracker entry to, and the last one there that was not Maki's, for the
    /// progress import. A write that kept the tracker's own number is not one.
    /// </summary>
    /// <param name="sentChapter">What the tracker got, which is another series' number when two share the entry.</param>
    private async Task RecordPushAsync(
        int userId, string service, string remoteId, RemoteEntry entry, int sentChapter, CancellationToken ct)
    {
        if (sentChapter <= entry.ProgressChapter)
        {
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "TrackerPushes" ("UserId", "Service", "RemoteId", "Chapter", "Before")
            VALUES ({userId}, {service}, {remoteId}, {sentChapter}, {entry.ProgressChapter})
            ON CONFLICT ("UserId", "Service", "RemoteId") DO UPDATE SET
                "Before" = CASE WHEN "Chapter" = excluded."Before" THEN "Before" ELSE excluded."Before" END,
                "Chapter" = excluded."Chapter"
            """, ct);
    }

    /// <summary>
    /// Holds a pass's writes for trackers that take them in bulk and sends them <c>MaxBatch</c> at a
    /// time, when the oldest has waited <c>maxWait</c> (checked by the pass between series), and once
    /// more at the end of the pass. Each write's continuation runs after its batch, with the reason it
    /// failed or null, so state and counts are only recorded for what was actually sent.
    /// </summary>
    private sealed class WriteBatcher(int userId, TimeSpan maxWait, ILogger logger, CancellationToken ct)
    {
        private readonly Dictionary<IBatchScrobbleTracker, List<(ScrobbleWrite Write, Func<ScrobbleWrite, Exception?, Task> Complete)>> _queues = [];
        private readonly Dictionary<IBatchScrobbleTracker, long> _oldest = [];

        public async Task QueueAsync(IBatchScrobbleTracker tracker, ScrobbleWrite write, Func<ScrobbleWrite, Exception?, Task> complete)
        {
            if (!_queues.TryGetValue(tracker, out var queue))
            {
                _queues[tracker] = queue = [];
            }

            if (queue.Count == 0)
            {
                _oldest[tracker] = Stopwatch.GetTimestamp();
            }

            queue.Add((write, complete));
            if (queue.Count >= tracker.MaxBatch)
            {
                await FlushAsync(tracker);
            }
        }

        /// <summary>Forgets the tracker's queued writes without sending them or running their continuations.</summary>
        public void Drop(IBatchScrobbleTracker tracker)
        {
            if (_queues.TryGetValue(tracker, out var queue))
            {
                queue.Clear();
            }
        }

        public async Task FlushAsync()
        {
            foreach (var tracker in _queues.Keys.ToList())
            {
                await FlushAsync(tracker);
            }
        }

        public async Task FlushStaleAsync()
        {
            foreach (var (tracker, queue) in _queues.ToList())
            {
                if (queue.Count > 0 && Stopwatch.GetElapsedTime(_oldest[tracker]) >= maxWait)
                {
                    await FlushAsync(tracker);
                }
            }
        }

        private async Task FlushAsync(IBatchScrobbleTracker tracker)
        {
            var batch = _queues[tracker].ToList();
            _queues[tracker].Clear();
            if (batch.Count == 0)
            {
                return;
            }

            // Two series on one entry both read it before either was written, so the one further along decides.
            // Sent apart, the lower one could land last.
            var writes = batch.GroupBy(b => b.Write.RemoteId)
                .Select(g => g.Select(b => b.Write).OrderByDescending(w => w.Status == ScrobbleStatus.Completed).ThenByDescending(w => w.Chapter).First()
                    with { Chapter = g.Max(b => b.Write.Chapter), Volume = g.Max(b => b.Write.Volume) })
                .ToList();

            IReadOnlyList<Exception?> results;
            try
            {
                var sent = await tracker.UpdateManyAsync(userId, writes, ct);
                var byId = writes.Select((w, i) => (w.RemoteId, Result: sent[i])).ToDictionary(x => x.RemoteId, x => x.Result);
                results = batch.Select(b => byId[b.Write.RemoteId]).ToList();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                results = batch.Select(_ => (Exception?)e).ToList();
            }

            for (var i = 0; i < batch.Count; i++)
            {
                try
                {
                    await batch[i].Complete(writes.First(w => w.RemoteId == batch[i].Write.RemoteId), results[i]);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Recording a {Service} update failed: {Error}", tracker.Name, e.Message);
                }
            }
        }
    }

    /// <summary>
    /// Fire-and-forget rating push: rating the series shouldn't block the HTTP response on several
    /// seconds of tracker auth-checks, network calls and inter-call pacing. Snapshots the ids it
    /// needs and runs <see cref="PushRatingAsync"/> detached on <see cref="CancellationToken.None"/>
    /// (so the request ending doesn't cancel it); the scrobble log records the outcome. Failures are
    /// swallowed here — PushRatingAsync already logs per-tracker.
    /// </summary>
    /// <param name="soFar">A "so far" score: only trackers with that switch on as well as "Sync ratings" get it.</param>
    public void QueueRatingPush(int userId, Series series, double score, bool soFar = false)
    {
        if (series.Incognito != IncognitoMode.Off)
        {
            return;
        }

        // A burst of nudges (7.6, 7.7, 7.8) sends one push: each queue takes a ticket, and only the
        // latest ticket for this series pushes once the debounce has passed. "So far" and final share
        // the key, so a final score set right after a "so far" one is the one that lands.
        var key = (userId, series.Id);
        var ticket = Interlocked.Increment(ref _ratingPushTicket);
        _ratingPushTickets[key] = ticket;

        // Snapshot the scalar ids so the detached task never touches the request-scoped entity after
        // its DbContext is disposed.
        var snapshot = new Series
        {
            Id = series.Id,
            Title = series.Title,
            MalId = series.MalId,
            AniListId = series.AniListId,
            MangaBakaId = series.MangaBakaId,
            KitsuId = series.KitsuId,
            MangaUpdatesId = series.MangaUpdatesId,
        };
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RatingPushDebounce, CancellationToken.None);
                if (!_ratingPushTickets.TryRemove(new KeyValuePair<(int, int), long>(key, ticket)))
                {
                    return;
                }

                await PushRatingAsync(userId, snapshot, score, CancellationToken.None, soFar);
            }
            catch (Exception e)
            {
                logger.LogWarning("Background rating push crashed for '{Title}': {Error}", snapshot.Title, e.Message);
            }
        });
    }

    /// <summary>How long a queued rating push waits for a newer score on the same series.</summary>
    internal TimeSpan RatingPushDebounce { get; set; } = TimeSpan.FromSeconds(3);

    private long _ratingPushTicket;
    private readonly ConcurrentDictionary<(int UserId, int SeriesId), long> _ratingPushTickets = new();

    /// <summary>
    /// Best-effort push of a user rating (1–10, or 0 to clear) to every connected tracker,
    /// resolving the remote id from the series' own stored cross-ids rather than the Kavita
    /// mapping — so rating works even without Kavita. Returns the labels of the trackers that
    /// accepted the write; a per-tracker failure is logged and skipped, never thrown.
    /// </summary>
    public async Task<IReadOnlyList<string>> PushRatingAsync(
        int userId, Series series, double score, CancellationToken ct = default, bool soFar = false)
    {
        var synced = new List<string>();
        foreach (var tracker in await ActiveTrackersAsync(userId, ct))
        {
            // Per-tracker "sync ratings" toggle, and the "so far" one under it.
            if (!await SyncRatingsEnabledAsync(userId, tracker.Name, ct) ||
                soFar && !await SyncSoFarEnabledAsync(userId, tracker.Name, ct))
            {
                continue;
            }

            var remoteId = tracker.Name switch
            {
                "mal" => series.MalId?.ToString(),
                "anilist" => series.AniListId?.ToString(),
                "mangabaka" => series.MangaBakaId?.ToString(),
                "kitsu" => series.KitsuId?.ToString(),
                "mangaupdates" => series.MangaUpdatesId,
                _ => null,
            };
            if (string.IsNullOrEmpty(remoteId))
            {
                continue;
            }

            try
            {
                await tracker.UpdateRatingAsync(userId, remoteId, score, ct);
                synced.Add(tracker.Label);
                await AddKeyedLogAsync(userId, "info", tracker.Name, series.Title,
                    "scrobble.log.rated", new { score = TrackerScore.ToStep(score, tracker.ScoreStep) }, ct);
            }
            catch (Exception e)
            {
                logger.LogWarning("Rating push failed for '{Title}' on {Service}: {Error}",
                    series.Title, tracker.Name, e.Message);
                await AddKeyedLogAsync(userId, "error", tracker.Name, series.Title,
                    "scrobble.log.ratingPushFailed", new { detail = e.Message }, ct);
            }

            await Task.Delay(PaceFor(tracker), ct);
        }

        return synced;
    }

    /// <summary>
    /// <see cref="PushStatusAsync"/> for each series, one after another, detached from the request the
    /// same way <see cref="QueueRatingPush"/> is. The scrobble log records what synced.
    /// </summary>
    public void QueueStatusPush(int userId, IReadOnlyList<Series> series, ReadingStatus status)
    {
        var snapshots = series
            .Where(s => s.Incognito == IncognitoMode.Off &&
                        (s.MalId != null || s.AniListId != null || s.MangaBakaId != null || s.KitsuId != null ||
                         s.MangaUpdatesId != null))
            .Select(s => new Series
            {
                Id = s.Id,
                Title = s.Title,
                MalId = s.MalId,
                AniListId = s.AniListId,
                MangaBakaId = s.MangaBakaId,
                KitsuId = s.KitsuId,
                MangaUpdatesId = s.MangaUpdatesId,
            })
            .ToList();
        if (snapshots.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (var snapshot in snapshots)
            {
                try
                {
                    await PushStatusAsync(userId, snapshot, status, CancellationToken.None);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Background status push crashed for '{Title}': {Error}", snapshot.Title, e.Message);
                }
            }
        });
    }

    /// <summary>
    /// Best-effort push of a reading status the reader set in Maki to every connected tracker that
    /// already lists the series. On hold and Dropped move the entry to paused and dropped; Reading
    /// moves a paused or dropped entry back. Progress is left as the tracker has it (the scrobble
    /// tick pushes reading on its own), except that Completed fills it to the tracker's own total,
    /// as <see cref="ScrobblePlanner"/> does. Completed entries are never touched, and a series not on
    /// the list is not added. Returns the labels of the trackers that accepted the write.
    /// </summary>
    public async Task<IReadOnlyList<string>> PushStatusAsync(
        int userId, Series series, ReadingStatus status, CancellationToken ct = default)
    {
        var synced = new List<string>();
        if (series.Incognito != IncognitoMode.Off)
        {
            return synced;
        }

        foreach (var tracker in await ActiveTrackersAsync(userId, ct))
        {
            if (!await SyncReadingEnabledAsync(userId, tracker.Name, ct))
            {
                continue;
            }

            var remoteId = tracker.Name switch
            {
                "mal" => series.MalId?.ToString(),
                "anilist" => series.AniListId?.ToString(),
                "mangabaka" => series.MangaBakaId?.ToString(),
                "kitsu" => series.KitsuId?.ToString(),
                "mangaupdates" => series.MangaUpdatesId,
                _ => null,
            };
            if (string.IsNullOrEmpty(remoteId))
            {
                continue;
            }

            try
            {
                var entry = await tracker.GetEntryAsync(userId, remoteId, ct);
                var push = HeldAs(status) ??
                           (status == ReadingStatus.Reading &&
                            entry.Status is ScrobbleStatus.Paused or ScrobbleStatus.Dropped
                               ? ScrobbleStatus.Reading
                               : null);
                if (push is not { } next || entry.Status is null or ScrobbleStatus.Completed || entry.Status == next)
                {
                    continue;
                }

                if (tracker is AniListTracker)
                {
                    await Task.Delay(AniListPaceDelay, ct);
                }

                var plan = ScrobblePlanner.Decide(entry, 0, 0, held: next);
                await tracker.UpdateAsync(userId, remoteId, plan.Chapter, plan.Volume, next, ct);
                await RecordPushAsync(userId, tracker.Name, remoteId, entry, plan.Chapter, ct);
                await RecordStatusAsync(userId, series.Id, tracker.Name, StatusName(next), ct);
                synced.Add(tracker.Label);
                await AddKeyedLogAsync(userId, "info", tracker.Name, series.Title,
                    "scrobble.log.statusPushed", new { status = StatusName(next) }, ct);
            }
            catch (Exception e)
            {
                logger.LogWarning("Status push failed for '{Title}' on {Service}: {Error}",
                    series.Title, tracker.Name, e.Message);
                await AddKeyedLogAsync(userId, "error", tracker.Name, series.Title,
                    "scrobble.log.statusPushFailed", new { detail = e.Message }, ct);
            }

            await Task.Delay(PaceFor(tracker), ct);
        }

        return synced;
    }

    /// <summary>
    /// Writes a pushed status onto the series' recorded sync state, both the reader-driven row and
    /// any Kavita-keyed one, so the scrobble page and the tick's held check see it at once.
    /// </summary>
    private async Task RecordStatusAsync(int userId, int seriesId, string service, string status, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.SeriesScrobbleStates.IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.SeriesId == seriesId && s.Service == service)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, status).SetProperty(s => s.Pushed, true), ct);
        var kavitaIds = await db.ReadingStates.IgnoreQueryFilters()
            .Where(r => r.UserId == userId && r.SeriesId == seriesId && r.KavitaSeriesId != null)
            .Select(r => r.KavitaSeriesId!.Value)
            .ToListAsync(ct);
        if (kavitaIds.Count > 0)
        {
            await db.ScrobbleSyncStates.IgnoreQueryFilters()
                .Where(s => s.UserId == userId && kavitaIds.Contains(s.KavitaSeriesId) && s.Service == service)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, status).SetProperty(s => s.Pushed, true), ct);
        }
    }

    // ---- rating import (preview → apply) ----

    public record RatingImportItem(int SeriesId, string Title, double? LocalRating, double RemoteScore);

    public sealed class RatingImportState
    {
        public bool Running { get; set; }
        public DateTime? ComputedAt { get; set; }

        /// <summary>
        /// Read by <c>GetRatingImport</c>/<c>ApplyRatingImportAsync</c> while the background preview
        /// below may still be adding to it. Never appended to directly: the builder appends to a
        /// private list and swaps this reference to a fresh snapshot, so a concurrent read always sees
        /// a complete, un-mutating array instead of racing an in-progress <c>List&lt;T&gt;.Add</c>.
        /// </summary>
        public IReadOnlyList<RatingImportItem> Items { get; set; } = [];
        public string? Error { get; set; }
    }

    /// <summary>
    /// Last/in-flight rating-import preview per <c>(userId, service)</c> (in-memory, like the OAuth
    /// sessions). Keyed by user as well as service because the preview holds the scores read off one
    /// person's remote list and compares them against that person's local ratings — a single-slot
    /// cache would offer one reader another reader's scores to import.
    /// </summary>
    private readonly ConcurrentDictionary<(int UserId, string Service), RatingImportState> _ratingImports = new();

    public RatingImportState GetRatingImport(int userId, string service) =>
        _ratingImports.GetValueOrDefault((userId, service)) ?? new RatingImportState();

    /// <summary>
    /// Kicks off a detached preview of the scores the user holds on <paramref name="service"/>:
    /// for every library series carrying that service's remote id, fetch the remote entry and
    /// collect the ones whose score differs from the local rating. Results land in
    /// <see cref="GetRatingImport"/> for the UI to poll, then apply.
    /// </summary>
    public void QueueRatingImportPreview(int userId, bool allRootFolders, string service)
    {
        var tracker = FindTracker(service);
        if (tracker is null)
        {
            return;
        }

        var state = new RatingImportState { Running = true };
        _ratingImports[(userId, service)] = state;
        _ = Task.Run(async () =>
        {
            var local = new List<RatingImportItem>();
            try
            {
                var targets = await LibraryRemoteIdsAsync(userId, allRootFolders, service, CancellationToken.None);
                foreach (var (seriesId, title, localRating, remoteId) in targets)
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
                        logger.LogWarning("Rating import: fetch failed for '{Title}' on {Service}: {Error}",
                            title, service, e.Message);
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

    /// <summary>Writes the previewed remote scores for the chosen series to local ratings.</summary>
    public async Task<int> ApplyRatingImportAsync(
        int userId, bool allRootFolders, string service, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var wanted = new HashSet<int>(seriesIds);
        var scores = GetRatingImport(userId, service).Items
            .Where(i => wanted.Contains(i.SeriesId))
            .ToDictionary(i => i.SeriesId, i => RatingScale.Round(i.RemoteScore));
        if (scores.Count == 0)
        {
            return 0;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders);

        // Lands in this user's own state rows, creating them on demand — the import is "pull my scores
        // down from the tracker", not "overwrite the library's scores".
        var ids = await db.Series.Where(s => scores.Keys.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct);
        var existing = await db.UserSeriesStates
            .Where(x => x.UserId == userId && ids.Contains(x.SeriesId))
            .ToDictionaryAsync(x => x.SeriesId, ct);

        foreach (var seriesId in ids)
        {
            if (!existing.TryGetValue(seriesId, out var state))
            {
                state = new UserSeriesState { UserId = userId, SeriesId = seriesId };
                db.UserSeriesStates.Add(state);
            }

            state.Rating = scores[seriesId];
            db.RatingSnapshots.Add(new RatingSnapshot
            {
                UserId = userId, SeriesId = seriesId, Rating = scores[seriesId], Final = true,
                BreakdownJson = state.RatingBreakdownJson, Origin = RatingSnapshotOrigin.Import, CreatedAt = DateTime.UtcNow,
            });
            // The final rating wins, the same as a rating set on the series page.
            state.ProvisionalRating = null;
            state.ProvisionalRatedAt = null;
            state.ProvisionalAtChapter = null;
            state.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        if (ids.Count > 0)
        {
            await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);
        }

        return ids.Count;
    }

    /// <summary>Library series carrying a remote id for the given tracker: (id, title, localRating, remoteId).</summary>
    private async Task<List<(int SeriesId, string Title, double? LocalRating, string RemoteId)>>
        LibraryRemoteIdsAsync(int userId, bool allRootFolders, string service, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders);
        var rows = await db.Series.AsNoTracking()
            .Select(s => new
            {
                s.Id,
                s.Title,
                // The score the reader sees: a "so far" one stands in for a missing final rating, so
                // a remote score equal to it is not listed as a change.
                Rating = db.UserSeriesStates
                    .Where(u => u.UserId == userId && u.SeriesId == s.Id)
                    .Select(u => u.Rating ?? u.ProvisionalRating)
                    .FirstOrDefault(),
                s.MalId,
                s.AniListId,
                s.MangaBakaId,
                s.KitsuId,
                s.MangaUpdatesId,
            })
            .ToListAsync(ct);

        return rows
            .Select(s => (s.Id, s.Title, s.Rating, RemoteId: service switch
            {
                "mal" => s.MalId?.ToString(),
                "anilist" => s.AniListId?.ToString(),
                "mangabaka" => s.MangaBakaId?.ToString(),
                "kitsu" => s.KitsuId?.ToString(),
                "mangaupdates" => s.MangaUpdatesId,
                _ => null,
            }))
            .Where(x => !string.IsNullOrEmpty(x.RemoteId))
            .Select(x => (x.Id, x.Title, x.Rating, x.RemoteId!))
            .ToList();
    }

    // ---- matching ----

    /// <summary>Cross-ids of one Maki library series, keyed for Kavita-name lookup.</summary>
    internal sealed record LibraryIds(
        int Id, int? MangaBakaId, int? AniListId, int? MalId, int? KitsuId, string? MangaUpdatesId,
        IncognitoMode Incognito);

    /// <summary>Looks up a user's root-folder grant, for callers that need <see cref="DataScope.SetUser"/>
    /// outside a request (background tick, no <see cref="Maki.Core.Security.ICurrentUser"/> to read).</summary>
    private async Task<bool> AllRootFoldersAsync(int userId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.AllRootFolders)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Indexes library series by normalized title/folder name, for instant cross-id lookup by Kavita's
    /// series name. A normalized key that more than one <c>Series.Id</c> maps to (e.g. "Overlord" and
    /// "OVERLORD" as two distinct series) is dropped entirely rather than keeping whichever series was
    /// seen first: silently picking one would save that series' cross-ids against a Kavita series that
    /// may actually be the other one.
    /// </summary>
    internal async Task<Dictionary<string, LibraryIds>> BuildLibraryIndexAsync(
        int userId, bool allRootFolders, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders);
        var rows = await db.Series.AsNoTracking()
            .Select(s => new
            {
                s.Id, s.Title, s.FolderName, s.MangaBakaId, s.AniListId, s.MalId, s.KitsuId, s.MangaUpdatesId,
                s.Incognito
            })
            .ToListAsync(ct);

        // Kavita parses its series name from file names (filesystem-illegal chars
        // stripped), so index by punctuation-normalized title AND folder name.
        return LibraryNameIndex.Build(
                rows, r => r.Id, r => [r.Title, r.FolderName],
                key => logger.LogDebug(
                    "More than one library series is named '{Name}'; none will match a Kavita series of that name",
                    key))
            .ToDictionary(
                kv => kv.Key,
                kv => new LibraryIds(
                    kv.Value.Id, kv.Value.MangaBakaId, kv.Value.AniListId, kv.Value.MalId, kv.Value.KitsuId,
                    kv.Value.MangaUpdatesId, kv.Value.Incognito));
    }

    private static LibraryIds? MatchLocal(
        Dictionary<string, LibraryIds> libraryIndex, KavitaClient.KavitaSeriesSummary series)
    {
        if (!libraryIndex.TryGetValue(ScrobbleMatching.NormalizeTitle(series.Name ?? ""), out var local) &&
            series.LocalizedName is { } alt)
        {
            libraryIndex.TryGetValue(ScrobbleMatching.NormalizeTitle(alt), out local);
        }

        return local;
    }

    /// <summary>
    /// One-shot candidates the user has finished: series whose downloaded chapters are all one-shots,
    /// every one of them completed, filtered in SQL so only series ids come back. The value says
    /// whether the library itself records the series as completed; without that the planner wants the
    /// tracker to confirm. A one-shot never raises <see cref="ReadingState.MaxChapter"/>, so this is
    /// the only way the planner learns it is done. A lone numbered chapter is left out on purpose: it
    /// already raises the mark, and on an ongoing series it is just the first chapter. A series whose
    /// known chapter count is above one, or that is still publishing, is not finished however many
    /// unnumbered specials (a prologue, an extra) were read: its total is usually unknown until it ends.
    /// </summary>
    private async Task<Dictionary<int, bool>> FinishedOneShotsAsync(
        int userId, bool allRootFolders, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders);

        var rows = await db.Series.AsNoTracking()
            .Where(s => (s.TotalChapters == null || s.TotalChapters <= 1)
                && s.Status != SeriesStatus.Ongoing && s.Status != SeriesStatus.Hiatus
                && db.ChapterProgress.Any(p => p.UserId == userId && p.SeriesId == s.Id && p.Completed)
                && db.Chapters.Any(c => c.SeriesId == s.Id && c.ChapterFileId != null)
                && !db.Chapters.Any(c => c.SeriesId == s.Id && c.ChapterFileId != null
                    && (!c.IsOneShot
                        || !db.ChapterProgress.Any(p => p.UserId == userId && p.ChapterId == c.Id && p.Completed))))
            .Select(s => new { s.Id, Completed = s.Status == SeriesStatus.Completed })
            .ToListAsync(ct);

        return rows.ToDictionary(r => r.Id, r => r.Completed);
    }

    /// <summary>
    /// Returns {service: remote_id} for every requested service that could be
    /// resolved. Precedence: saved mapping (incl. manual/ignored) → Maki library
    /// cross-ids → Kavita web links → cross-derivation → strict title search.
    /// Unresolvable services land on the needs-review list.
    /// </summary>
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
                if (mapping.RemoteId.Length > 0) // empty remote id == ignored
                {
                    result[service] = mapping.RemoteId;
                }

                continue;
            }

            missing.Add(service);
        }

        if (missing.Count == 0)
        {
            return result;
        }

        // Maki library cross-ids: instant, no remote calls.
        var libraryIds = new Dictionary<string, string>();
        foreach (var name in new[] { title, altTitle })
        {
            var key = ScrobbleMatching.NormalizeTitle(name ?? "");
            if (key.Length > 0 && libraryIndex.TryGetValue(key, out var found))
            {
                if (found.MangaBakaId is { } mb)
                {
                    libraryIds.TryAdd("mangabaka", mb.ToString());
                }

                if (found.AniListId is { } al)
                {
                    libraryIds.TryAdd("anilist", al.ToString());
                }

                if (found.MalId is { } malId)
                {
                    libraryIds.TryAdd("mal", malId.ToString());
                }

                if (found.KitsuId is { } kitsuId)
                {
                    libraryIds.TryAdd("kitsu", kitsuId.ToString());
                }

                if (!string.IsNullOrEmpty(found.MangaUpdatesId))
                {
                    libraryIds.TryAdd("mangaupdates", found.MangaUpdatesId.ToLowerInvariant());
                }

                break;
            }
        }

        var webLinkIds = ScrobbleMatching.ParseWebLinks(webLinks);
        var ids = MergeIdsForDerivation(result, libraryIds, webLinkIds); // known mappings help derivation
        await DeriveIdsAsync(ids, ct);

        foreach (var service in missing.ToList())
        {
            if (!ids.TryGetValue(service, out var id))
            {
                continue;
            }

            var method = libraryIds.ContainsKey(service) ? "library"
                : webLinkIds.ContainsKey(service) ? "weblink"
                : "derived";
            await SaveMappingAsync(userId, kavitaSeriesId, service, id, method, title, ct);
            result[service] = id;
            missing.Remove(service);
            logger.LogInformation("Matched '{Title}' on {Service} via ids -> {RemoteId}", title, service, id);
        }

        var searchedLately = await SearchedLatelyAsync(userId, kavitaSeriesId, title, missing, ct);
        foreach (var service in missing)
        {
            if (searchedLately.Contains(service))
            {
                continue;
            }

            var tracker = FindTracker(service)!;
            var remoteId = await MatchByTitleAsync(userId, kavitaSeriesId, title, altTitle, tracker, ct);
            await Task.Delay(PaceFor(tracker), ct);
            if (remoteId is not null)
            {
                result[service] = remoteId;
                ids[service] = remoteId; // a search hit may unlock the rest on the next pass
            }
        }

        return result;
    }

    /// <summary>
    /// Combines cross-ids for <see cref="DeriveIdsAsync"/>, in precedence order: a saved mapping is a
    /// user's own correction (or a previous resolution already trusted), so it is assigned with the
    /// indexer and wins any same-service conflict; library ids and web-link ids only fill gaps left by
    /// services with no saved mapping. Getting this order backwards is how a stale library cross-id
    /// (e.g. a wrong <c>Series.AniListId</c> from an earlier bad match) can overrule a mapping the user
    /// explicitly fixed, and propagate that wrong identity into every other tracker derived from it.
    /// </summary>
    internal static Dictionary<string, string> MergeIdsForDerivation(
        IReadOnlyDictionary<string, string> savedMappings,
        IReadOnlyDictionary<string, string> libraryIds,
        IReadOnlyDictionary<string, string> webLinkIds)
    {
        var ids = new Dictionary<string, string>();
        foreach (var (service, id) in savedMappings)
        {
            ids[service] = id;
        }

        foreach (var (service, id) in libraryIds)
        {
            ids.TryAdd(service, id);
        }

        foreach (var (service, id) in webLinkIds)
        {
            ids.TryAdd(service, id);
        }

        return ids;
    }

    /// <summary>Fills in missing service ids from the ones we have.</summary>
    internal async Task DeriveIdsAsync(Dictionary<string, string> ids, CancellationToken ct)
    {
        // AniList or MAL id -> MangaBaka series (which lists all source ids)
        JsonElement? series = null;
        if (ids.ContainsKey("anilist") &&
            (!ids.ContainsKey("mangabaka") || !ids.ContainsKey("mal") || !ids.ContainsKey("kitsu") ||
             !ids.ContainsKey("mangaupdates")))
        {
            series = await mangaBaka.ResolveFromSourceAsync("anilist", ids["anilist"], ct);
        }
        else if (ids.ContainsKey("mal") &&
                 (!ids.ContainsKey("mangabaka") || !ids.ContainsKey("anilist") || !ids.ContainsKey("kitsu") ||
                  !ids.ContainsKey("mangaupdates")))
        {
            series = await mangaBaka.ResolveFromSourceAsync("my-anime-list", ids["mal"], ct);
        }

        if (series is { ValueKind: JsonValueKind.Object } s)
        {
            if (s.TryGetProperty("id", out var mbId) && mbId.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                ids.TryAdd("mangabaka", mbId.GetRawText().Trim('"'));
            }

            if (s.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
            {
                if (NumericId(source, "anilist") is { } anilistId)
                {
                    ids.TryAdd("anilist", anilistId);
                }

                if (NumericId(source, "my_anime_list") is { } malId)
                {
                    ids.TryAdd("mal", malId);
                }

                if (NumericId(source, "kitsu") is { } kitsuId)
                {
                    ids.TryAdd("kitsu", kitsuId);
                }

                if (SourceId(source, "manga_updates") is { Length: > 0 } mangaUpdatesId)
                {
                    ids.TryAdd("mangaupdates", mangaUpdatesId.ToLowerInvariant());
                }
            }
        }

        // AniList knows MAL ids directly
        if (ids.ContainsKey("anilist") && !ids.ContainsKey("mal"))
        {
            var malId = await anilist.GetMalIdAsync(ids["anilist"], ct);
            if (malId is not null)
            {
                ids["mal"] = malId;
            }
        }

        static string? NumericId(JsonElement source, string service) =>
            int.TryParse(SourceId(source, service), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                ? id.ToString(CultureInfo.InvariantCulture)
                : null;

        static string? SourceId(JsonElement source, string service)
        {
            if (!source.TryGetProperty(service, out var entry) || entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("id", out var id))
            {
                return null;
            }

            return id.ValueKind switch
            {
                JsonValueKind.Number => ((long)id.GetDouble()).ToString(),
                JsonValueKind.String => id.GetString(),
                _ => null,
            };
        }
    }

    /// <summary>How long a title search that found no confident match stands before the series is searched again.</summary>
    internal static readonly TimeSpan UnmatchedRetry = TimeSpan.FromDays(7);

    /// <summary>
    /// The services a title search under this title found nothing confident on within <see cref="UnmatchedRetry"/>.
    /// Without this every unmatched series was searched on every tracker on every tick. A search that failed is
    /// not counted, so it is tried again on the next tick.
    /// </summary>
    private async Task<HashSet<string>> SearchedLatelyAsync(
        int userId, int kavitaSeriesId, string title, List<string> services, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var since = DateTime.UtcNow - UnmatchedRetry;
        var rows = await db.ScrobbleUnmatched.AsNoTracking()
            .Where(u => u.UserId == userId && u.KavitaSeriesId == kavitaSeriesId && services.Contains(u.Service) &&
                        u.Title == title && u.UpdatedAt > since)
            .Select(u => new { u.Service, u.Reason })
            .ToListAsync(ct);
        return rows.Where(r => !r.Reason.StartsWith(SearchFailedPrefix, StringComparison.Ordinal))
            .Select(r => r.Service)
            .ToHashSet(StringComparer.Ordinal);
    }

    internal const string SearchFailedPrefix = "search failed: ";

    internal async Task<string?> MatchByTitleAsync(
        int userId, int kavitaSeriesId, string title, string? altTitle, IScrobbleTracker tracker,
        CancellationToken ct)
    {
        var service = tracker.Name;
        IReadOnlyList<ScrobbleCandidate> candidates;
        try
        {
            candidates = await tracker.SearchAsync(userId, title, ct);

            // Also try the alternate title when the primary search found nothing, or found
            // candidates but none confident enough to auto-accept - a series known abroad under a
            // different title otherwise never matches even though its alt title is right there.
            // The two result sets are merged (de-duplicated by remote id) and scored together, so
            // an alt-title hit competes fairly against a weak primary-title candidate. Skipped when
            // the alt title normalizes to the same key as the title (no real second title), which
            // would just double the tracker call for the identical search.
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

        var match = ScrobbleMatching.BestCandidate(title, altTitle, candidates);
        if (match is not null)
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

    // ---- persistence helpers ----

    public record CandidateDto(string Id, string Title, string Url);

    // Every helper below filters on UserId in the predicate rather than leaning on the global query
    // filter: the scopes they open are fresh, and therefore unrestricted, which is exactly what lets
    // the background tick act for a user who is not making a request.
    private async Task<ScrobbleMapping?> GetMappingAsync(
        int userId, int kavitaSeriesId, string service, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.ScrobbleMappings.AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.UserId == userId && m.KavitaSeriesId == kavitaSeriesId && m.Service == service, ct);
    }

    public async Task SaveMappingAsync(
        int userId, int kavitaSeriesId, string service, string remoteId, string method, string title,
        CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var existing = await db.ScrobbleMappings
            .FirstOrDefaultAsync(
                m => m.UserId == userId && m.KavitaSeriesId == kavitaSeriesId && m.Service == service, ct);
        if (existing is null)
        {
            db.ScrobbleMappings.Add(new ScrobbleMapping
            {
                UserId = userId,
                KavitaSeriesId = kavitaSeriesId,
                Service = service,
                RemoteId = remoteId,
                Method = method,
                Title = title,
                UpdatedAt = DateTime.UtcNow,
            });
        }
        else
        {
            if (existing.RemoteId != remoteId)
            {
                // What was pushed to the old entry says nothing about the new one.
                await db.ScrobbleSyncStates
                    .Where(s => s.UserId == userId && s.KavitaSeriesId == kavitaSeriesId && s.Service == service)
                    .ExecuteDeleteAsync(ct);
            }

            existing.RemoteId = remoteId;
            existing.Method = method;
            existing.Title = title;
            existing.UpdatedAt = DateTime.UtcNow;
        }

        await db.ScrobbleUnmatched
            .Where(u => u.UserId == userId && u.KavitaSeriesId == kavitaSeriesId && u.Service == service)
            .ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task SaveUnmatchedAsync(
        int userId, int kavitaSeriesId, string service, string title, string reason,
        List<CandidateDto> candidates, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var existing = await db.ScrobbleUnmatched
            .FirstOrDefaultAsync(
                u => u.UserId == userId && u.KavitaSeriesId == kavitaSeriesId && u.Service == service, ct);
        var json = JsonSerializer.Serialize(candidates);
        if (existing is null)
        {
            db.ScrobbleUnmatched.Add(new ScrobbleUnmatched
            {
                UserId = userId,
                KavitaSeriesId = kavitaSeriesId,
                Service = service,
                Title = title,
                Reason = reason,
                CandidatesJson = json,
                UpdatedAt = DateTime.UtcNow,
            });
        }
        else
        {
            existing.Title = title;
            existing.Reason = reason;
            existing.CandidatesJson = json;
            existing.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Stored in a sync row's error column when the tracker is backing off. The status endpoint
    /// swaps it for the translated sentence, and the client adds the live countdown.
    /// </summary>
    public const string BackedOffErrorKey = "scrobble.error.backedOff";

    /// <summary>The log line for a tracker that turned the reader's sign-in down. No series' state holds it.</summary>
    public const string SignInRefusedErrorKey = "scrobble.error.signInRefused";

    /// <summary>
    /// Prefixes the remote id in a reader-driven sync row's error column when the tracker has no entry
    /// under it any more. The reader pass skips the pair until the series' id for that tracker changes.
    /// </summary>
    internal const string RemoteGonePrefix = "remote-gone:";

    public const string RemoteGoneErrorKey = "scrobble.error.remoteGone";

    /// <summary>A stored sync error as the reader should see it: the back-off and gone markers become sentences.</summary>
    public static string? RenderError(string? error, string trackerLabel, ILocalizer localizer) =>
        error == BackedOffErrorKey ? localizer.Get(BackedOffErrorKey, new { service = trackerLabel })
        : error is not null && error.StartsWith(RemoteGonePrefix, StringComparison.Ordinal)
            ? localizer.Get(RemoteGoneErrorKey, new { service = trackerLabel, remote = error[RemoteGonePrefix.Length..] })
        : error;

    /// <summary>
    /// Records that the tracker no longer has the entry the series names, keeping the last pushed
    /// progress, so the reader pass stops asking for it until the series is matched to another entry.
    /// </summary>
    private async Task MarkRemoteGoneAsync(
        int userId, PushTarget target, IScrobbleTracker tracker, string remoteId, CancellationToken ct)
    {
        var seriesId = target.SeriesId!.Value;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var existing = await db.SeriesScrobbleStates.FirstOrDefaultAsync(
                s => s.UserId == userId && s.SeriesId == seriesId && s.Service == tracker.Name, ct);
            if (existing is null)
            {
                db.SeriesScrobbleStates.Add(existing = new SeriesScrobbleState
                {
                    UserId = userId,
                    SeriesId = seriesId,
                    Service = tracker.Name,
                });
            }

            existing.Error = RemoteGonePrefix + remoteId;
            existing.RemoteId = remoteId;
            existing.SyncedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            target.States?.Native[(seriesId, tracker.Name)] = existing;
        }

        logger.LogInformation("{Service} has no entry {RemoteId} for '{Title}'; skipped until the series is matched again",
            tracker.Name, remoteId, target.Title);
        await AddKeyedLogAsync(userId, "error", tracker.Name, target.Title, RemoteGoneErrorKey,
            new { service = tracker.Label, remote = remoteId }, ct);
    }

    /// <summary>
    /// Takes a tracker that is backing off, or refused the sign-in, out of the rest of the sync: one log row, its queued writes
    /// dropped, and no series' state touched, so each series is simply pushed again on a later tick.
    /// Returns false when the tracker was already out.
    /// </summary>
    private async Task<bool> BlockForPassAsync(
        int userId, IScrobbleTracker tracker, HashSet<string> blocked, WriteBatcher batcher, Exception why, CancellationToken ct)
    {
        if (!blocked.Add(tracker.Name))
        {
            return false;
        }

        if (tracker is IBatchScrobbleTracker batchTracker)
        {
            batcher.Drop(batchTracker);
        }

        logger.LogWarning("{Service} skipped for the rest of this sync: {Error}", tracker.Name, why.Message);
        await AddKeyedLogAsync(userId, "error", tracker.Name, "",
            why is TrackerSignInRefusedException ? SignInRefusedErrorKey : BackedOffErrorKey, new { service = tracker.Label }, ct);
        return true;
    }

    private async Task RecordFailureAsync(
        int userId, PushTarget target, IScrobbleTracker tracker, string title, Exception e, CancellationToken ct)
    {
        await AddLogAsync(userId, "error", tracker.Name, title, e.Message, ct);
        await SaveStateAsync(userId, target, tracker.Name, 0, 0, "", e.Message, ct);
    }

    /// <summary>Records a push result in whichever state table the target names.</summary>
    /// <param name="pushed">Maki wrote to the entry, and did not only read it. Once true it stays true.</param>
    private async Task SaveStateAsync(
        int userId, PushTarget target, string service, int chapter, int volume, string status,
        string? error, CancellationToken ct, bool pushed = false)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        if (target.KavitaSeriesId is int kavitaSeriesId)
        {
            var existing = await db.ScrobbleSyncStates
                .FirstOrDefaultAsync(
                    s => s.UserId == userId && s.KavitaSeriesId == kavitaSeriesId && s.Service == service, ct);
            if (existing is null)
            {
                db.ScrobbleSyncStates.Add(existing = new ScrobbleSyncState
                {
                    UserId = userId,
                    KavitaSeriesId = kavitaSeriesId,
                    Service = service,
                });
            }

            existing.Chapter = chapter;
            existing.Volume = volume;
            existing.Status = status;
            existing.Title = target.Title;
            existing.SyncedAt = DateTime.UtcNow;
            existing.Error = error;
            existing.Pushed |= pushed;
            await db.SaveChangesAsync(ct);
            target.States?.Kavita[(kavitaSeriesId, service)] = existing;
        }
        else if (target.SeriesId is int seriesId)
        {
            var existing = await db.SeriesScrobbleStates
                .FirstOrDefaultAsync(s => s.UserId == userId && s.SeriesId == seriesId && s.Service == service, ct);
            if (existing is null)
            {
                db.SeriesScrobbleStates.Add(existing = new SeriesScrobbleState
                {
                    UserId = userId,
                    SeriesId = seriesId,
                    Service = service,
                });
            }

            existing.Chapter = chapter;
            existing.Volume = volume;
            existing.Status = status;
            existing.SyncedAt = DateTime.UtcNow;
            existing.Error = error;
            // A write to the entry the series was matched to before says nothing about this one.
            existing.Pushed = pushed ||
                              (existing.Pushed && (target.RemoteId is null || existing.RemoteId is null || target.RemoteId == existing.RemoteId));
            existing.RemoteId = target.RemoteId ?? existing.RemoteId;
            await db.SaveChangesAsync(ct);
            target.States?.Native[(seriesId, service)] = existing;
        }
    }

    /// <summary>Deletes the mapping and sync state so the series re-matches from scratch.</summary>
    public async Task DeleteMappingAsync(int userId, int kavitaSeriesId, string service, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.ScrobbleMappings
            .Where(m => m.UserId == userId && m.KavitaSeriesId == kavitaSeriesId && m.Service == service)
            .ExecuteDeleteAsync(ct);
        await db.ScrobbleSyncStates
            .Where(s => s.UserId == userId && s.KavitaSeriesId == kavitaSeriesId && s.Service == service)
            .ExecuteDeleteAsync(ct);
    }

    /// <param name="userId">
    /// Whose activity log the line belongs to. The cap is applied per user, so one busy account cannot
    /// push another's history out of its own log.
    /// </param>
    public Task AddLogAsync(
        int userId, string level, string service, string title, string message, CancellationToken ct) =>
        WriteLogAsync(userId, level, service, title, message, key: null, args: null, ct);

    /// <summary>
    /// A line Maki wrote itself, stored as a key and rendered when somebody reads their log.
    /// </summary>
    /// <param name="args">
    /// An anonymous object filling the message's placeholders. A tracker's own error text goes in
    /// here as <c>detail</c> rather than being concatenated onto a translated sentence.
    /// </param>
    public Task AddKeyedLogAsync(
        int userId, string level, string service, string title, string key, object? args, CancellationToken ct) =>
        WriteLogAsync(userId, level, service, title, message: string.Empty, key, args, ct);

    private async Task WriteLogAsync(
        int userId, string level, string service, string title, string message,
        string? key, object? args, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.ScrobbleLog.Add(new ScrobbleLogEntry
        {
            UserId = userId,
            Timestamp = DateTime.UtcNow,
            Level = level,
            Service = service,
            Title = title,
            MessageKey = key,
            ParamsJson = args is null ? null : JsonSerializer.Serialize(args),
            Message = message,
        });
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM ScrobbleLog WHERE UserId = {0} AND Id NOT IN " +
            "(SELECT Id FROM ScrobbleLog WHERE UserId = {0} ORDER BY Id DESC LIMIT 500)",
            [userId], ct);
    }

    /// <summary>
    /// The catalogue key for each status word, for the log lines that name one.
    /// <para>
    /// A map from the stored name rather than from the enum, because that is what a log row has:
    /// <see cref="StatusName"/>'s output is also a wire value the frontend compares against, so it
    /// keeps returning the bare word and this translates it only where a person reads it.
    /// </para>
    /// </summary>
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
        .Where(x => int.TryParse(x, out _))
        .Select(int.Parse)
        .ToHashSet();
}
