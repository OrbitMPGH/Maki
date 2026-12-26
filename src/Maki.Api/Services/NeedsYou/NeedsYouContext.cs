using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.NeedsYou;

/// <summary>
/// The caller, what they may see, and the facts several collectors share, each read once per call.
/// Root folder access comes from the context's own query filters; the rating ceiling is added here.
/// </summary>
internal sealed class NeedsYouContext(
    MakiDbContext db, ICurrentUser user, IUserSettings userSettings, IReadOnlyList<IScrobbleTracker> trackers, DateTime now)
{
    // An admin sets ceilings, their own included, so theirs hides nothing that is stuck.
    private readonly IReadOnlyList<string>? _ratings =
        user.Has(MakiPermission.Admin) || ContentRating.CoversAll(ContentRating.Allowed(user.MaxContentRating).ToList())
            ? null
            : ContentRating.Allowed(user.MaxContentRating);

    private List<HealthCheckRecord>? _checks;
    private Dictionary<int, RootFolder>? _roots;
    private Dictionary<string, string>? _userSettings;
    private List<SyncedTracker>? _trackers;

    public MakiDbContext Db => db;
    public ICurrentUser User => user;
    public DateTime Now => now;

    /// <summary>Whether what clears by itself is wanted too. Only the activity page lists it.</summary>
    public bool WithWaiting { get; init; }

    /// <summary>The series the caller may know about. Everything that names or counts series goes through this.</summary>
    public IQueryable<Series> Series => _ratings is null
        ? db.Series.AsNoTracking()
        : db.Series.AsNoTracking().Where(s => s.ContentRating != null && _ratings.Contains(s.ContentRating));

    /// <summary>Queue rows of active series the caller may know about.</summary>
    public IQueryable<DownloadQueueItem> Queue
    {
        get
        {
            var rows = db.DownloadQueue.AsNoTracking().Where(q => q.Series!.ArchivedAt == null);
            return _ratings is null
                ? rows
                : rows.Where(q => q.Series!.ContentRating != null && _ratings.Contains(q.Series.ContentRating));
        }
    }

    /// <summary>Health checks still wanting someone, as the header badge counts them, plus every drive's row.</summary>
    private async Task<List<HealthCheckRecord>> ChecksAsync(CancellationToken ct) =>
        _checks ??= await db.HealthChecks.AsNoTracking()
            .Where(c => c.Status == "warning" || c.Status == "error" || c.Status == "unavailable" || c.Id.StartsWith("disk:"))
            .OrderBy(c => c.Id)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<HealthCheckRecord>> UnattendedAsync(CancellationToken ct) =>
        (await ChecksAsync(ct)).Where(Unattended).ToList();

    /// <summary>Whether the last look at <paramref name="id"/> went wrong, acknowledged or not.</summary>
    public async Task<bool> FailingAsync(string id, CancellationToken ct) =>
        (await ChecksAsync(ct)).Any(c => c.Id == id && HealthTransitions.IsIssue(c.Status));

    /// <summary>The drives health measured, by the name its check carries.</summary>
    public async Task<IReadOnlyList<string>> DrivesAsync(CancellationToken ct) =>
        (await ChecksAsync(ct)).Where(c => c.Id.StartsWith("disk:", StringComparison.Ordinal))
        .Select(c => c.Id["disk:".Length..]).ToList();

    /// <summary>The root folders the caller has access to, by id.</summary>
    public async Task<IReadOnlyDictionary<int, RootFolder>> RootsAsync(CancellationToken ct) =>
        _roots ??= (await db.RootFolders.AsNoTracking().ToListAsync(ct))
            .Where(r => user.AllRootFolders || user.RootFolderIds.Contains(r.Id))
            .ToDictionary(r => r.Id);

    /// <summary>Root folders whose last check failed, acknowledged or not.</summary>
    public async Task<IReadOnlySet<int>> FailingRootsAsync(CancellationToken ct) =>
        (await ChecksAsync(ct))
            .Where(c => HealthTransitions.IsIssue(c.Status))
            .Select(c => IdAfter(c.Id, "root:") ?? IdAfter(c.Id, "legacy:root:"))
            .OfType<int>().ToHashSet();

    public async Task<string?> UserSettingAsync(string key, CancellationToken ct) =>
        (_userSettings ??= await userSettings.GetManyAsync(
            [
                SettingKeys.UiTitleLanguage,
                .. trackers.SelectMany(t =>
                    new[] { SettingKeys.ScrobbleReadingKey(t.Name), SettingKeys.ScrobbleRatingsKey(t.Name) }),
            ], ct))
        .GetValueOrDefault(key);

    /// <summary>
    /// The trackers the caller syncs to, and whether the site let go of their sign-in. From what is stored and
    /// remembered: <see cref="IScrobbleTracker.AuthenticatedAsync"/> may sign in again over the network.
    /// </summary>
    public async Task<IReadOnlyList<SyncedTracker>> TrackersAsync(CancellationToken ct)
    {
        if (_trackers is not null)
        {
            return _trackers;
        }

        var tokens = await db.ScrobbleTokens.AsNoTracking().Where(t => t.UserId == user.UserId)
            .ToDictionaryAsync(t => t.Service, ct);
        var synced = new List<SyncedTracker>();
        foreach (var tracker in trackers)
        {
            if (!await tracker.ConfiguredAsync(ct) ||
                (await UserSettingAsync(SettingKeys.ScrobbleReadingKey(tracker.Name), ct) == "false" &&
                 await UserSettingAsync(SettingKeys.ScrobbleRatingsKey(tracker.Name), ct) == "false"))
            {
                continue;
            }

            // Kitsu and MangaUpdates sign in again with the saved password, so only a refusal counts there.
            var expired = tracker.UsesOAuth && tokens.TryGetValue(tracker.Name, out var token) &&
                          (token.AccessToken.Length == 0 ||
                           (token.ExpiresAt <= now && (!tracker.RenewsSignIn || token.RefreshToken is null)));
            synced.Add(new(tracker, expired || tracker.SignInRefused(user.UserId)));
        }

        return _trackers = synced;
    }

    /// <summary>The number a check id ends in after <paramref name="prefix"/>, or null for another id.</summary>
    public static int? IdAfter(string id, string prefix) =>
        id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(id.AsSpan(prefix.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static readonly Func<HealthCheckRecord, bool> Unattended = HealthTransitions.Unattended.Compile();
}

internal sealed record SyncedTracker(IScrobbleTracker Tracker, bool SignedOut);
