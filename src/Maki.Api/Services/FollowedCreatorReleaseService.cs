using System.Globalization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Recommendations;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public sealed record FollowedRelease(long MangaBakaId, CatalogueCredit Credit);

// Announces new catalogue series above the instance watermark for followed creators; first run seeds silently.
public class FollowedCreatorReleaseService(
    IServiceScopeFactory scopeFactory, IAppSettings settings, CatalogueIndexCache catalogueIndex,
    MangaBakaLocalStore store, InboxService inbox, TimeProvider time,
    ILogger<FollowedCreatorReleaseService> logger)
{
    public const int MaxSingleNotifications = 3;
    private const int MaxAgeYears = 1;

    public async Task RunAsync(CancellationToken ct = default)
    {
        if (!await store.IsAvailableAsync(ct)) return;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var follows = (await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Key == SettingKeys.DiscoverFollowing)
                .Join(db.Users.Where(u => !u.Disabled && !u.PendingSetup), s => s.UserId, u => u.Id,
                    (s, u) => new { s.UserId, s.Value, u.MaxContentRating })
                .ToListAsync(ct))
            .Select(f => (f.UserId, f.MaxContentRating, Spec: FollowedCreatorsSpec.Parse(f.Value)))
            .Where(f => !f.Spec.IsEmpty).ToList();

        var stored = await settings.GetAsync(SettingKeys.DiscoverFollowingWatermark, ct);
        var seeded = long.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var watermark);

        if (follows.Count == 0)
        {
            // Advance watermark directly from dump to avoid building the catalogue index when nobody follows anyone.
            if (await store.GetHighestCreditedIdAsync(ct) is { } highest && (!seeded || highest > watermark))
                await SetWatermarkAsync(highest, ct);
            return;
        }

        if (await catalogueIndex.GetAsync(ct) is not { } catalogue || catalogue.Credits.IsEmpty) return;
        var credits = catalogue.Credits;
        if (!seeded)
        {
            await SetWatermarkAsync(credits.MaxSeriesId, ct);
            logger.LogInformation("Follow check seeded at MangaBaka id {Watermark}", credits.MaxSeriesId);
            return;
        }
        if (credits.MaxSeriesId <= watermark) return;

        var perUser = follows
            .Select(f => (f.UserId, f.MaxContentRating, Releases: Match(f.Spec, credits, watermark)))
            .Where(f => f.Releases.Count > 0).ToList();

        if (perUser.Count > 0)
        {
            var owned = (await db.Series.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value).ToListAsync(ct))
                .ToHashSet();
            var hiddenByUser = await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Key == SettingKeys.DiscoverHidden)
                .ToDictionaryAsync(s => s.UserId, s => HiddenContentSpec.Parse(s.Value).Terms, ct);

            var byCeiling = new Dictionary<string, Dictionary<long, MangaBakaRecommendation>>(StringComparer.Ordinal);
            var releasedIds = perUser.SelectMany(u => u.Releases).Select(r => r.MangaBakaId).Distinct().ToList();
            var thisYear = time.GetUtcNow().Year;
            var known = await KnownAsync(db, perUser.Select(u => u.UserId).ToList(), releasedIds, ct);

            foreach (var (userId, ceiling, releases) in perUser)
            {
                var allowed = ContentRating.Allowed(ceiling);
                if (!byCeiling.TryGetValue(allowed[^1], out var hydrated))
                {
                    hydrated = (await store.GetByIdsAsync(releasedIds, allowed, ct))
                        .Where(r => long.TryParse(r.ProviderId, out _))
                        .ToDictionary(r => long.Parse(r.ProviderId, CultureInfo.InvariantCulture));
                    byCeiling[allowed[^1]] = hydrated;
                }

                var hidden = new RecommendationFilters(Hidden: hiddenByUser.GetValueOrDefault(userId));
                var wanted = releases
                    .Where(r => !owned.Contains(r.MangaBakaId) && !known.Contains((userId, r.MangaBakaId)))
                    .Select(r => (Release: r, Item: hydrated.GetValueOrDefault(r.MangaBakaId)))
                    .Where(x => x.Item is not null && (x.Item.Year is not int year || year >= thisYear - MaxAgeYears))
                    .Where(x => hidden.MatchesNames(x.Item!.MatchedGenres, []))
                    .Select(x => (x.Release, x.Item!)).ToList();

                await TryNotifyAsync(userId, wanted, ct);
            }
        }

        await SetWatermarkAsync(credits.MaxSeriesId, ct);
        logger.LogInformation("Follow check covered MangaBaka ids {From} to {To} for {Users} follower(s)",
            watermark + 1, credits.MaxSeriesId, perUser.Count);
    }

    public static IReadOnlyList<FollowedRelease> Match(FollowedCreatorsSpec spec, CreditIndex index, long watermark)
    {
        List<FollowedRelease> found = [];
        HashSet<long> seen = [];
        foreach (var credit in spec.Creators ?? [])
        {
            var role = CreditIndex.ParseRole(credit.Role);
            if (!index.TryResolveFuzzy(credit.Name, role, CatalogueOptions.Default.CreditResolveMaxDistance, out var nameId))
                continue;
            foreach (var id in index.WorksOf(nameId, role))
                if (id > watermark && seen.Add(id)) found.Add(new FollowedRelease(id, credit));
        }
        return found;
    }

    private static async Task<HashSet<(int UserId, long MangaBakaId)>> KnownAsync(
        MakiDbContext db, IReadOnlyList<int> userIds, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = await db.RecommendationFeedback.IgnoreQueryFilters().AsNoTracking()
            .Where(x => userIds.Contains(x.UserId) && ids.Contains(x.ProviderId) &&
                (x.Sentiment != RecommendationSentiment.None || x.Exposure != RecommendationExposure.None ||
                 x.Suppression == RecommendationSuppression.Hidden ||
                 (x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now)))
            .Select(x => new { x.UserId, x.ProviderId }).ToListAsync(ct);
        var known = rows.Select(x => (x.UserId, x.ProviderId)).ToHashSet();

        var keys = ids.Where(id => id is > 0 and <= int.MaxValue).Select(id => (int)id).ToList();
        var shortlisted = await db.ShortlistEntries.IgnoreQueryFilters().AsNoTracking()
            .Where(x => userIds.Contains(x.UserId) && keys.Contains(x.MangaBakaId))
            .Select(x => new { x.UserId, x.MangaBakaId }).ToListAsync(ct);
        known.UnionWith(shortlisted.Select(x => (x.UserId, (long)x.MangaBakaId)));
        return known;
    }

    // One retry then skip so a broken user write never stalls the watermark.
    private async Task TryNotifyAsync(
        int userId, IReadOnlyList<(FollowedRelease Release, MangaBakaRecommendation Item)> releases, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await NotifyAsync(userId, releases, ct); return; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not save follow notifications for user {UserId} (attempt {Attempt})", userId, attempt);
                if (attempt == 2) return;
            }
        }
    }

    private async Task NotifyAsync(
        int userId, IReadOnlyList<(FollowedRelease Release, MangaBakaRecommendation Item)> releases, CancellationToken ct)
    {
        if (releases.Count == 0) return;
        if (releases.Count > MaxSingleNotifications)
        {
            await inbox.RaiseOrThrowAsync(InboxEventType.FollowedCreatorRelease, new InboxMessage(
                "inbox.followedReleases", new Dictionary<string, object?> { ["count"] = releases.Count }, Url: "/discover"),
                InboxAudience.User(userId), ct);
            return;
        }
        foreach (var (release, item) in releases)
        {
            var name = release.Credit.Name;
            var role = release.Credit.Role is { } r ? $"&role={Uri.EscapeDataString(r)}" : string.Empty;
            await inbox.RaiseOrThrowAsync(InboxEventType.FollowedCreatorRelease, new InboxMessage(
                "inbox.followedRelease",
                new Dictionary<string, object?> { ["creator"] = name, ["title"] = item.Title },
                Url: $"/creator/{Uri.EscapeDataString(name)}?open={release.MangaBakaId}{role}"),
                InboxAudience.User(userId), ct);
        }
    }

    private Task SetWatermarkAsync(long value, CancellationToken ct) =>
        settings.SetAsync(SettingKeys.DiscoverFollowingWatermark, value.ToString(CultureInfo.InvariantCulture), ct);
}
