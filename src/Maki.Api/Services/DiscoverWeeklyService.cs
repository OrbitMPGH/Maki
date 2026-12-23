using System.Collections.Concurrent;
using System.Globalization;
using Maki.Api.Auth;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>A reader's local week: its Monday, its Sunday and when the next one starts.</summary>
public sealed record WeeklyCalendarWeek(DateOnly Monday, DateTime NextRefreshUtc, string TimeZone);

/// <summary>How the issue for a week stands. Serialized as the member names (<c>Ready</c>, ...).</summary>
public enum WeeklyState
{
    /// <summary>Picks to show (possibly fewer than five, possibly all hidden since).</summary>
    Ready,

    /// <summary>The reader has nothing yet to choose from.</summary>
    InsufficientSignals,

    /// <summary>The local catalogue is not installed or not readable right now. Nothing was stored.</summary>
    CatalogueUnavailable,

    /// <summary>Everything the selector found was ruled out. Stored, so the week stays empty.</summary>
    NoMatches,

    /// <summary>An earlier week with no issue stored for it.</summary>
    Missing,
}

public sealed record WeeklyReasonDto(string Key, string? Term, string? Title, string? TitleId);

/// <param name="Item">The catalogue card, as every other Discover surface sends it.</param>
/// <param name="Type">The work's format (manga, manhwa, ...), null when the dump has none.</param>
public sealed record WeeklyPickDto(
    int Position, MangaBakaRecommendation Item, string? Type, IReadOnlyList<string> Authors,
    IReadOnlyList<string> Genres, WeeklyReasonDto? Reason);

/// <param name="Week">The Monday shown, as yyyy-MM-dd.</param>
/// <param name="CurrentWeek">The reader's current Monday.</param>
/// <param name="EarlierWeek">The nearest earlier week with an issue, or null.</param>
/// <param name="LaterWeek">The nearest later week with an issue (or the current week), or null on the current week.</param>
public sealed record WeeklyIssueDto(
    string Week, string CurrentWeek, bool IsCurrent, DateTime NextRefreshUtc, WeeklyState State,
    DateTime? GeneratedAtUtc, IReadOnlyList<WeeklyPickDto> Picks, string? EarlierWeek, string? LaterWeek);

public sealed record WeeklyHistoryThumb(string ProviderId, string? ThumbUrl, string? ThumbHash);

public sealed record WeeklyHistoryEntry(string Week, int Count, IReadOnlyList<long> Ids, IReadOnlyList<WeeklyHistoryThumb> Thumbs);

public sealed record WeeklyHistoryPage(IReadOnlyList<WeeklyHistoryEntry> Weeks, string? NextCursor);

/// <summary>
/// Discover Weekly: up to five new series per reader every local Monday, chosen once and kept.
///
/// <para>
/// Generation runs outside any transaction (it scans the catalogue) and then publishes the issue and
/// its picks in one write. Every caller (the periodic job, startup recovery and the reader's first
/// visit of the week) goes through <see cref="EnsureCurrentAsync"/>, which is idempotent: one
/// generation per reader at a time, and a caller that loses the race reads the winner. Once
/// published an issue never changes; reads only take away what the reader may no longer see.
/// </para>
/// <para>
/// A completed empty issue is stored only when the selector genuinely found nothing. A catalogue
/// that is missing or failing stores nothing, so the next caller tries again; an issue empty for
/// want of signals is retried once the reader has more of them.
/// </para>
/// </summary>
public class DiscoverWeeklyService(
    IServiceScopeFactory scopeFactory,
    RecommendationService recommendations,
    SideInterestRailService sideInterests,
    SeedWeightService seedWeights,
    MangaBakaLocalStore store,
    SemanticRecommender semantic,
    VectorIndexCache vectorIndex,
    InboxService inbox,
    TimeProvider time,
    ILogger<DiscoverWeeklyService> logger)
{
    /// <summary>Two picks whose text vectors are at least this close share a premise. Tunable.</summary>
    internal const float PremiseCosine = 0.9f;

    /// <summary>Weeks a picked franchise sits out.</summary>
    internal const int FranchiseRestWeeks = 52;

    /// <summary>History rows per page of the Previous weeks menu.</summary>
    internal const int HistoryPageSize = 12;

    private readonly ConcurrentDictionary<int, SemaphoreSlim> _perUser = new();

    /// <summary>One generation at a time across readers; a scan is the expensive part and the recommender holds one scan gate anyway.</summary>
    private readonly SemaphoreSlim _generate = new(1, 1);

    /// <summary>Readers' own requests waiting for <see cref="_generate"/>; the scheduled run yields to them.</summary>
    private int _interactiveWaiting;

    /// <summary>The reader's local Monday from their stored time zone, UTC without one.</summary>
    public async Task<WeeklyCalendarWeek> WeekOfAsync(int userId, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IUserSettingsStore>();
        var zone = await UserTimeZone.ResolveAsync(store, userId, ct);
        return WeekOf(time.GetUtcNow().UtcDateTime, zone);
    }

    /// <summary>
    /// The local Monday containing <paramref name="utcNow"/> and the UTC instant the next one starts.
    /// A Monday midnight that does not exist (a DST jump at midnight) starts at the first valid instant.
    /// </summary>
    public static WeeklyCalendarWeek WeekOf(DateTime utcNow, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone);
        var today = DateOnly.FromDateTime(local);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var nextMidnight = monday.AddDays(7).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(nextMidnight))
        {
            nextMidnight = nextMidnight.AddMinutes(15);
        }

        var nextUtc = TimeZoneInfo.ConvertTimeToUtc(nextMidnight, zone);
        return new WeeklyCalendarWeek(monday, nextUtc, zone.Id);
    }

    /// <summary>
    /// The current week's issue, generating it if nobody has yet. Throws
    /// <see cref="LocalCatalogueUnavailableException"/> when the catalogue cannot be read, without
    /// storing anything.
    /// </summary>
    /// <returns>The issue, and whether this call published it.</returns>
    /// <param name="background">
    /// The scheduled run. It waits while any reader's own request is waiting to generate, so a visit
    /// on Monday morning is never stuck behind the whole instance's queue.
    /// </param>
    public async Task<(WeeklyIssue Issue, bool Published)> EnsureCurrentAsync(
        ICurrentUser user, CancellationToken ct = default, bool background = false)
    {
        var week = await WeekOfAsync(user.UserId, ct);
        var gate = _perUser.GetOrAdd(user.UserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = await LoadAsync(user.UserId, week.Monday, ct);
            if (existing is not null
                && (existing.Outcome != WeeklyIssueOutcome.InsufficientSignals
                    || await SignalCountAsync(user, ct) <= existing.SignalCount))
            {
                return (existing, false);
            }

            WeeklyIssue built;
            if (background)
            {
                while (Volatile.Read(ref _interactiveWaiting) > 0)
                {
                    await Task.Delay(250, ct);
                }

                await _generate.WaitAsync(ct);
            }
            else
            {
                Interlocked.Increment(ref _interactiveWaiting);
                try
                {
                    await _generate.WaitAsync(ct);
                }
                finally
                {
                    Interlocked.Decrement(ref _interactiveWaiting);
                }
            }

            try
            {
                built = await GenerateAsync(user, week.Monday, ct);
            }
            finally
            {
                _generate.Release();
            }

            // An insufficient issue is replaced only now that its successor exists, so a failed
            // generation leaves the reader with what they had.
            return await PublishAsync(built, ct, replaces: existing?.Id);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<WeeklyIssue?> LoadAsync(int userId, DateOnly monday, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.WeeklyIssues.IgnoreQueryFilters().AsNoTracking()
            .Include(i => i.Picks.OrderBy(p => p.Position))
            .FirstOrDefaultAsync(i => i.UserId == userId && i.WeekStart == monday, ct);
    }

    private async Task<int> SignalCountAsync(ICurrentUser user, CancellationToken ct)
    {
        using var scope = UserScope(user);
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<MakiDbContext>();
        var eligible = (await seedWeights.SnapshotAsync(db, user, ct)).Effective.EligibleIds;
        var defaults = RecommendationDefaultsSpec.Parse(
            await sp.GetRequiredService<IUserSettings>().GetAsync(SettingKeys.RecommendationsDefaults, ct));
        var saved = (defaults.Seeds ?? []).Select(s => (long)s.Id).Distinct().ToList();
        return eligible.Count + (await CatalogueSeedsAsync(db, saved, ct)).Count;
    }

    /// <summary>
    /// The saved seeds that are catalogue picks: on nobody's shelf. A saved seed that is a library
    /// series only counts through the reader's eligible signals, so one they stopped using as a taste
    /// signal, made private or lost folder access to never steers a week through the saved defaults.
    /// </summary>
    private static async Task<List<long>> CatalogueSeedsAsync(MakiDbContext db, IReadOnlyList<long> saved, CancellationToken ct)
    {
        if (saved.Count == 0)
        {
            return [];
        }

        var keys = saved.Where(id => id is > 0 and <= int.MaxValue).Select(id => (int)id).ToList();
        var owned = (await db.Series.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.MangaBakaId != null && keys.Contains(s.MangaBakaId.Value))
                .Select(s => (long)s.MangaBakaId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        return saved.Where(id => !owned.Contains(id)).ToList();
    }

    /// <summary>A child scope that is this reader's, as a request would be.</summary>
    private IServiceScope UserScope(ICurrentUser user)
    {
        var scope = scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<CurrentUserContext>().Set(
            user.UserId, user.UserName, user.Permissions, user.AllRootFolders, user.RootFolderIds, user.MaxContentRating);
        sp.GetRequiredService<DataScope>().SetUser(user.UserId, user.AllRootFolders);
        return scope;
    }

    /// <summary>
    /// Inserts the issue unless another caller already has; the unique (user, week) index decides.
    /// A pick whose work turns out to be in an earlier issue (a merge that resolved two ids to one
    /// work since the exclusions were read) is dropped rather than failing the week.
    /// </summary>
    /// <param name="replaces">An issue of the same week this one supersedes, deleted in the same write.</param>
    internal async Task<(WeeklyIssue Issue, bool Published)> PublishAsync(
        WeeklyIssue issue, CancellationToken ct, long? replaces = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var taken = (await db.WeeklyPicks.IgnoreQueryFilters().AsNoTracking()
                    .Where(p => p.UserId == issue.UserId && (replaces == null || p.IssueId != replaces))
                    .Select(p => p.WorkId)
                    .ToListAsync(ct))
                .ToHashSet();
            issue.Picks = issue.Picks.Where(p => taken.Add(p.WorkId)).ToList();
            for (var i = 0; i < issue.Picks.Count; i++)
            {
                issue.Picks[i].Position = i;
            }

            if (issue.Picks.Count == 0 && issue.Outcome == WeeklyIssueOutcome.Published)
            {
                issue.Outcome = WeeklyIssueOutcome.NoMatches;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                if (replaces is long old)
                {
                    await db.WeeklyIssues.IgnoreQueryFilters().Where(i => i.Id == old).ExecuteDeleteAsync(ct);
                }

                db.WeeklyIssues.Add(issue);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return (issue, true);
            }
            catch (DbUpdateException) when (attempt == 1)
            {
                await tx.RollbackAsync(ct);
                var winner = await LoadAsync(issue.UserId, issue.WeekStart, ct);
                if (winner is not null && winner.Id != replaces)
                {
                    return (winner, false);
                }

                // No other issue for the week: a work another writer took in the meantime. Read the
                // taken works again and drop it.
                issue.Id = 0;
                foreach (var pick in issue.Picks)
                {
                    pick.Id = 0;
                    pick.IssueId = 0;
                }
            }
        }
    }

    /// <summary>Builds (does not store) one reader's issue for <paramref name="monday"/>.</summary>
    internal async Task<WeeklyIssue> GenerateAsync(ICurrentUser user, DateOnly monday, CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            throw new LocalCatalogueUnavailableException("error.recommendation.needsLocalDb");
        }

        var issue = new WeeklyIssue
        {
            UserId = user.UserId,
            WeekStart = monday,
            GeneratedAtUtc = time.GetUtcNow().UtcDateTime,
            SelectorVersion = DiscoverWeeklySelector.Version,
            Outcome = WeeklyIssueOutcome.Published,
        };

        using var scope = UserScope(user);
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<MakiDbContext>();
        var settings = sp.GetRequiredService<IUserSettings>();
        var hidden = sp.GetRequiredService<HiddenContentService>();

        var snapshot = await seedWeights.SnapshotAsync(db, user, ct);
        var defaults = RecommendationDefaultsSpec.Parse(await settings.GetAsync(SettingKeys.RecommendationsDefaults, ct));
        var savedSeeds = (defaults.Seeds ?? []).Select(s => (long)s.Id).Distinct().ToList();

        // The reader's eligible titles, private reading and ignored seeds already out.
        var library = await sideInterests.ReadSeedsAsync(user, ct);
        var librarySeeds = library.Select(s => s.Id).ToHashSet();
        var catalogueSeeds = await CatalogueSeedsAsync(db, savedSeeds, ct);
        // Signals that are not series on any shelf (a thumbs up, a watched anime) steer a week too.
        var otherSignals = await CatalogueSeedsAsync(
            db, snapshot.Effective.EligibleIds.Where(id => !librarySeeds.Contains(id)).ToList(), ct);
        // The saved seeds the week may steer by: eligible library titles and catalogue picks.
        var usableSaved = savedSeeds.Where(id => librarySeeds.Contains(id) || catalogueSeeds.Contains(id)).ToList();
        issue.SignalCount = snapshot.Effective.EligibleIds.Count + catalogueSeeds.Count;
        if (library.Count == 0 && otherSignals.Count == 0 && usableSaved.Count == 0)
        {
            issue.Outcome = WeeklyIssueOutcome.InsufficientSignals;
            return issue;
        }

        var index = await vectorIndex.GetAsync(ct);
        var storyTags = index is null ? null : sideInterests.StoryTagNamesFor(index);
        var weights = snapshot.Effective.Weights;
        var focusSeeds = library.Select(s => s.Id).Concat(otherSignals)
            .Select(id => new WeeklyFocusSeed(id, weights.GetValueOrDefault(id, 1.0),
                index is not null && storyTags is not null && index.TryGetRow(id, out var row)
                    ? SideInterestRailService.CoreStoryTags(index.TagsAt(row), storyTags)
                    : []))
            .ToList();
        if (savedSeeds.Count > 0)
        {
            // Saved seeds restrict Recommended; the weekly focus stays inside the usable ones too.
            var allowed = usableSaved.ToHashSet();
            var within = focusSeeds.Where(s => allowed.Contains(s.Id)).ToList();
            focusSeeds = within.Count > 0 ? within : catalogueSeeds.Select(id => new WeeklyFocusSeed(id, 1.0, [])).ToList();
        }

        var filters = await hidden.ScopeAsync(FiltersOf(defaults, user.MaxContentRating), user.MaxContentRating, ct);
        RecommendationRequest ShelfRequest(IReadOnlyList<long> seeds) => new(
            SeedIds: seeds.Count > 0 ? seeds : null, Filters: filters,
            Obscurity: defaults.Obscurity, Diversity: defaults.Diversity);
        // What Recommended shows the reader, whose first page a week never repeats...
        var visibleShelf = await recommendations.RankAsync(
            ShelfRequest(savedSeeds), user, ct, PoolOrigin.Weekly, skipRelated: false, poolSizeOverride: null);
        // ...and, when some saved seeds are not usable, the same ranking without them for the picks.
        var shelf = usableSaved.Count == savedSeeds.Count
            ? visibleShelf
            : await recommendations.RankAsync(
                ShelfRequest(usableSaved), user, ct, PoolOrigin.Weekly, skipRelated: false, poolSizeOverride: null);
        if (shelf is null)
        {
            issue.Outcome = WeeklyIssueOutcome.InsufficientSignals;
            return issue;
        }

        var history = await db.WeeklyIssues.AsNoTracking()
            .Where(i => i.UserId == user.UserId && i.WeekStart < monday)
            .Select(i => new { i.WeekStart, i.Focus, i.FocusSeedIds })
            .ToListAsync(ct);
        var plan = DiscoverWeeklyFocus.Plan(user.UserId, monday, focusSeeds,
            history.Select(h => new WeeklyFocusHistory(h.WeekStart, h.Focus, ParseIds(h.FocusSeedIds))).ToList());
        if (plan.Count == 0)
        {
            issue.Outcome = WeeklyIssueOutcome.InsufficientSignals;
            return issue;
        }

        var priorPicks = await db.WeeklyPicks.AsNoTracking()
            .Join(db.WeeklyIssues, p => p.IssueId, i => i.Id, (p, i) => new { p.WorkId, p.CatalogueId, i.WeekStart })
            .ToListAsync(ct);

        async Task<RankedCandidates?> RankFocusAsync(WeeklyFocus focus, int depth) =>
            await recommendations.RankAsync(
                FocusRequest(focus, filters, defaults), user, ct, PoolOrigin.Weekly, skipRelated: true, poolSizeOverride: depth);

        var first = await RankFocusAsync(plan[0], DiscoverWeeklySelector.Depth);
        // Earlier picks as the works they are now: an id merged into another since its week
        // resolves to the survivor, which must not come back either.
        var priorIds = priorPicks.SelectMany(p => new[] { p.WorkId, p.CatalogueId }).Distinct().ToList();
        var priorCanonical = priorIds.Count == 0
            ? new Dictionary<long, long>()
            : (await store.GetShortlistRowsAsync(priorIds, null, ct))
                .Where(r => r.Value.CanonicalId > 0)
                .ToDictionary(r => r.Key, r => r.Value.CanonicalId);
        var prior = priorPicks.Select(p => (p.WorkId, p.CatalogueId))
            .Concat(priorCanonical.Values.Select(id => (WorkId: id, CatalogueId: id)))
            .ToList();
        var excluded = await ExclusionsAsync(db, user, shelf, first is null ? [] : [first], prior, ct);
        var restFrom = monday.AddDays(-7 * FranchiseRestWeeks);
        var recentIds = priorPicks.Where(p => p.WeekStart >= restFrom).SelectMany(p => new[] { p.WorkId, p.CatalogueId })
            .SelectMany(id => priorCanonical.TryGetValue(id, out var now) ? new[] { id, now } : [id])
            .Distinct().ToList();
        var restingFranchises = recentIds.Count == 0
            ? new HashSet<int>()
            : (await semantic.FranchisesAsync(recentIds, ct)).Values.ToHashSet();
        var relatedFranchises = shelf.Related
            .Select(r => (Id: long.TryParse(r.ProviderId, out var id) ? id : 0, Franchise: r.FranchiseId))
            .Where(r => r.Id > 0).ToList();

        bool TooClose(long a, long b)
        {
            if (index is null || !index.TryGetRow(a, out var ra) || !index.TryGetRow(b, out var rb))
            {
                return false;
            }

            if (index.CosineBetween(ra, rb) >= PremiseCosine)
            {
                return true;
            }

            var authorsA = index.AuthorsAt(ra);
            var authorsB = index.AuthorsAt(rb);
            foreach (var author in authorsA)
            {
                if (authorsB.Contains(author))
                {
                    return true;
                }
            }

            return false;
        }

        WeeklySelectorInput InputFor(WeeklyFocus focus, RankedCandidates? ranked) => new(
            shelf.Picks, relatedFranchises, ranked?.Picks ?? [], focus.Seeds, focus.Term, excluded, restingFranchises,
            ReferenceEquals(shelf, visibleShelf) ? null : visibleShelf?.Picks);

        var chosen = DiscoverWeeklySelector.Select(InputFor(plan[0], first), TooClose);
        var usedFocus = plan[0];
        if (chosen.Count < DiscoverWeeklySelector.Target && plan.Count > 1)
        {
            var alternate = await RankFocusAsync(plan[1], DiscoverWeeklySelector.ShortageDepth);
            if (alternate is not null)
            {
                excluded.UnionWith(await ExclusionsAsync(db, user, shelf, [alternate], prior, ct));
                chosen = DiscoverWeeklySelector.Select(
                    InputFor(plan[1], alternate), TooClose, DiscoverWeeklySelector.ShortageDepth, chosen);
            }
        }

        issue.Focus = usedFocus.Term;
        issue.FocusSeedIds = string.Join(',', usedFocus.Seeds);

        if (chosen.Count == 0)
        {
            issue.Outcome = WeeklyIssueOutcome.NoMatches;
            return issue;
        }

        // The canonical work behind each id, so a later merge cannot bring the same work back.
        var canonical = await store.GetShortlistRowsAsync(chosen.Select(c => c.Pick.SeriesId).ToList(), null, ct);
        var priorWorks = prior.Select(p => p.WorkId).ToHashSet();
        foreach (var pick in chosen)
        {
            var work = canonical.TryGetValue(pick.Pick.SeriesId, out var row) && row.CanonicalId > 0
                ? row.CanonicalId
                : pick.Pick.SeriesId;
            if (!priorWorks.Add(work))
            {
                continue;
            }

            issue.Picks.Add(new WeeklyPick
            {
                UserId = user.UserId,
                Position = issue.Picks.Count,
                WorkId = work,
                CatalogueId = pick.Pick.SeriesId,
                FranchiseRef = pick.Pick.FranchiseId,
                Source = pick.Source,
                ReasonKey = pick.ReasonKey,
                ReasonTerm = pick.ReasonTerm,
                SupportingIds = string.Join(',', pick.SupportingIds),
            });
        }

        if (issue.Picks.Count == 0)
        {
            issue.Outcome = WeeklyIssueOutcome.NoMatches;
        }

        logger.LogInformation(
            "Discover Weekly for user {UserId}, week of {Week}: {Count} pick(s), focus {Focus}",
            user.UserId, monday, issue.Picks.Count, issue.Focus ?? "favourites");
        return issue;
    }

    /// <summary>
    /// Everything a week must not offer, among the candidates the rankings produced: earlier weekly
    /// works and their alternate editions, owned series and theirs, titles the reader has given an
    /// opinion on, shortlisted or marked seen, and cards they saw on another discovery surface in
    /// the last <see cref="DiscoverySighting.RetentionDays"/> days.
    /// </summary>
    private async Task<HashSet<long>> ExclusionsAsync(
        MakiDbContext db, ICurrentUser user, RankedCandidates shelf, IEnumerable<RankedCandidates> focus,
        IReadOnlyList<(long WorkId, long CatalogueId)> prior, CancellationToken ct)
    {
        var excluded = new HashSet<long>();
        foreach (var (work, catalogue) in prior)
        {
            excluded.Add(work);
            excluded.Add(catalogue);
        }

        var candidates = shelf.Picks.Take(DiscoverWeeklySelector.ShortageDepth + DiscoverWeeklySelector.FirstPage)
            .Concat(focus.SelectMany(f => f.Picks))
            .Select(p => p.SeriesId)
            .Distinct()
            .ToList();
        if (candidates.Count == 0)
        {
            return excluded;
        }

        var owned = await db.Series.AsNoTracking()
            .Where(s => s.MangaBakaId != null)
            .Select(s => (long)s.MangaBakaId!.Value)
            .ToListAsync(ct);
        excluded.UnionWith(owned);
        excluded.UnionWith(await store.GetOwnedEditionIdsAsync(owned, candidates, ct));
        if (prior.Count > 0)
        {
            excluded.UnionWith(await store.GetOwnedEditionIdsAsync(
                prior.SelectMany(p => new[] { p.WorkId, p.CatalogueId }).Distinct().ToList(), candidates, ct));
        }

        var now = time.GetUtcNow().UtcDateTime;
        excluded.UnionWith(await db.RecommendationFeedback.AsNoTracking()
            .Where(x => x.UserId == user.UserId &&
                (x.Sentiment != RecommendationSentiment.None ||
                 x.Exposure != RecommendationExposure.None ||
                 x.Suppression == RecommendationSuppression.Hidden ||
                 (x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now)))
            .Select(x => x.ProviderId)
            .ToListAsync(ct));
        excluded.UnionWith((await db.ShortlistEntries.AsNoTracking()
                .Where(x => x.UserId == user.UserId)
                .Select(x => x.MangaBakaId)
                .ToListAsync(ct))
            .Select(id => (long)id));
        var since = now.AddDays(-DiscoverySighting.RetentionDays);
        excluded.UnionWith(await db.DiscoverySightings.AsNoTracking()
            .Where(x => x.UserId == user.UserId && x.LastSeenUtc >= since)
            .Select(x => x.MangaBakaId)
            .ToListAsync(ct));
        return excluded;
    }

    internal static RecommendationRequest FocusRequest(
        WeeklyFocus focus, RecommendationFilters? filters, RecommendationDefaultsSpec defaults) => new(
        SeedIds: focus.Seeds, Filters: filters,
        Obscurity: defaults.Obscurity, Diversity: defaults.Diversity, Row: SeedSource.Recent);

    /// <summary>The saved Recommended panel as filters, the same translation the client makes on Apply.</summary>
    internal static RecommendationFilters FiltersOf(RecommendationDefaultsSpec spec, string? maxContentRating) => new(
        YearMin: spec.YearMin,
        YearMax: spec.YearMax,
        Types: spec.Types,
        Statuses: spec.Statuses,
        MinRating: spec.MinRating,
        Genres: spec.Genres,
        MinChapters: spec.MinChapters,
        MaxChapters: spec.MaxChapters,
        Tags: spec.Tags,
        ContentRatings: spec.ContentRatings is { Count: > 0 } requested
            ? ContentRating.Clamp(requested, maxContentRating)
            : ContentRating.Allowed(maxContentRating),
        Rules: spec.Rules);

    internal static IReadOnlyList<long> ParseIds(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0)
                .ToList();

    // ---------------------------------------------------------------- reading

    /// <summary>
    /// One week as the reader may see it now. <paramref name="week"/> null or the current Monday
    /// generates on first access; an earlier Monday reads what is stored. Access, content ceiling,
    /// never-show list and hide or dismiss feedback are applied on every read, so a pick the reader
    /// may no longer see disappears without anything taking its place.
    /// </summary>
    public async Task<WeeklyIssueDto> GetAsync(ICurrentUser user, DateOnly? week, CancellationToken ct = default)
    {
        var current = await WeekOfAsync(user.UserId, ct);
        var monday = week is DateOnly asked && asked < current.Monday ? asked : current.Monday;
        var isCurrent = monday == current.Monday;

        WeeklyIssue? issue;
        var state = WeeklyState.Ready;
        if (isCurrent)
        {
            try
            {
                issue = (await EnsureCurrentAsync(user, ct)).Issue;
            }
            catch (LocalCatalogueUnavailableException)
            {
                issue = null;
                state = WeeklyState.CatalogueUnavailable;
            }
        }
        else
        {
            issue = await LoadAsync(user.UserId, monday, ct);
            if (issue is null)
            {
                state = WeeklyState.Missing;
            }
        }

        if (issue is not null)
        {
            state = issue.Outcome switch
            {
                WeeklyIssueOutcome.InsufficientSignals => WeeklyState.InsufficientSignals,
                WeeklyIssueOutcome.NoMatches => WeeklyState.NoMatches,
                _ => WeeklyState.Ready,
            };
        }

        var picks = issue is null || issue.Picks.Count == 0
            ? []
            : await VisiblePicksAsync(user, issue.Picks, ct);
        var (earlier, later) = await NeighboursAsync(user.UserId, monday, current.Monday, ct);
        return new WeeklyIssueDto(
            Format(monday), Format(current.Monday), isCurrent, current.NextRefreshUtc, state,
            issue?.GeneratedAtUtc is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
            picks, earlier is null ? null : Format(earlier.Value), later is null ? null : Format(later.Value));
    }

    private async Task<(DateOnly? Earlier, DateOnly? Later)> NeighboursAsync(
        int userId, DateOnly monday, DateOnly current, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var weeks = db.WeeklyIssues.IgnoreQueryFilters().AsNoTracking().Where(i => i.UserId == userId);
        var earlier = await weeks.Where(i => i.WeekStart < monday)
            .OrderByDescending(i => i.WeekStart).Select(i => (DateOnly?)i.WeekStart).FirstOrDefaultAsync(ct);
        DateOnly? later = null;
        if (monday < current)
        {
            later = await weeks.Where(i => i.WeekStart > monday && i.WeekStart < current)
                .OrderBy(i => i.WeekStart).Select(i => (DateOnly?)i.WeekStart).FirstOrDefaultAsync(ct) ?? current;
        }

        return (earlier, later);
    }

    private static string Format(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Weeks before <paramref name="before"/> (exclusive), newest first, filtered like a read.</summary>
    public async Task<WeeklyHistoryPage> HistoryAsync(
        ICurrentUser user, DateOnly? before, CancellationToken ct = default)
    {
        using var scope = UserScope(user);
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var query = db.WeeklyIssues.AsNoTracking().Where(i => i.UserId == user.UserId);
        if (before is DateOnly cursor)
        {
            query = query.Where(i => i.WeekStart < cursor);
        }

        var issues = await query.OrderByDescending(i => i.WeekStart)
            .Take(HistoryPageSize + 1)
            .Include(i => i.Picks)
            .ToListAsync(ct);
        var more = issues.Count > HistoryPageSize;
        issues = issues.Take(HistoryPageSize).ToList();
        var visible = await VisibleItemsAsync(scope.ServiceProvider, user,
            issues.SelectMany(i => i.Picks).Select(p => p.CatalogueId).Distinct().ToList(), ct);
        var weeks = issues.Select(i =>
        {
            var items = i.Picks.OrderBy(p => p.Position)
                .Select(p => visible.GetValueOrDefault(p.CatalogueId))
                .OfType<MangaBakaRecommendation>()
                .ToList();
            return new WeeklyHistoryEntry(
                Format(i.WeekStart), items.Count,
                items.Select(x => long.Parse(x.ProviderId, CultureInfo.InvariantCulture)).ToList(),
                items.Select(x => new WeeklyHistoryThumb(x.ProviderId, x.ThumbUrl ?? x.CoverUrl, x.ThumbHash)).ToList());
        }).ToList();
        return new WeeklyHistoryPage(weeks, more ? Format(issues[^1].WeekStart) : null);
    }

    /// <summary>
    /// The cards for <paramref name="ids"/> the reader may see now: within their content ceiling,
    /// not on their never-show list, not hidden or dismissed. Keyed by the id asked for; merged ids
    /// resolve to the canonical work's card.
    /// </summary>
    private async Task<Dictionary<long, MangaBakaRecommendation>> VisibleItemsAsync(
        IServiceProvider sp, ICurrentUser user, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, MangaBakaRecommendation>();
        if (ids.Count == 0 || !await store.IsAvailableAsync(ct))
        {
            return result;
        }

        var rows = await store.GetShortlistRowsAsync(ids, ContentRating.Allowed(user.MaxContentRating), ct);
        var db = sp.GetRequiredService<MakiDbContext>();
        var suppressed = await RecommendationFeedbackService.SuppressedAsync(db, user.UserId, ct);
        var hidden = sp.GetRequiredService<HiddenContentService>();
        var items = rows.Where(r => r.Value.Item is not null).ToList();
        var isHidden = await hidden.PredicateAsync(items.Select(r => r.Value.CanonicalId), ct);
        foreach (var (id, row) in items)
        {
            if (suppressed.Contains(id) || suppressed.Contains(row.CanonicalId) || isHidden?.Invoke(row.CanonicalId) == true)
            {
                continue;
            }

            result[id] = row.Item!;
        }

        return result;
    }

    private async Task<IReadOnlyList<WeeklyPickDto>> VisiblePicksAsync(
        ICurrentUser user, IReadOnlyList<WeeklyPick> picks, CancellationToken ct)
    {
        using var scope = UserScope(user);
        var sp = scope.ServiceProvider;
        var visible = await VisibleItemsAsync(sp, user, picks.Select(p => p.CatalogueId).Distinct().ToList(), ct);
        if (visible.Count == 0)
        {
            return [];
        }

        var titles = await SupportingTitlesAsync(sp, user,
            picks.SelectMany(p => ParseIds(p.SupportingIds)).Distinct().ToList(), ct);
        var result = new List<WeeklyPickDto>();
        foreach (var pick in picks.OrderBy(p => p.Position))
        {
            if (!visible.TryGetValue(pick.CatalogueId, out var item))
            {
                continue;
            }

            var detail = await store.GetDetailAsync(long.Parse(item.ProviderId, CultureInfo.InvariantCulture), ct);
            var card = item with
            {
                Description = detail?.Description ?? item.Description,
                CoverUrl = item.CoverUrl ?? detail?.CoverUrl,
            };
            result.Add(new WeeklyPickDto(
                pick.Position, card, detail?.Type, detail?.Authors ?? [],
                (detail?.Genres ?? item.MatchedGenres).Take(4).ToList(),
                ReasonOf(pick, titles)));
        }

        return result;
    }

    /// <summary>
    /// A stored reason, named with a title the reader can still see. A reason whose every supporting
    /// title has gone (hidden, out of scope, made private) falls back to the safe one rather than
    /// naming something the reader may not see.
    /// </summary>
    internal static WeeklyReasonDto? ReasonOf(WeeklyPick pick, IReadOnlyDictionary<long, string> titles)
    {
        var named = ParseIds(pick.SupportingIds).FirstOrDefault(titles.ContainsKey);
        string? title = named > 0 ? titles[named] : null;
        string? titleId = named > 0 ? named.ToString(CultureInfo.InvariantCulture) : null;
        return pick.ReasonKey switch
        {
            WeeklyReasons.Feel or WeeklyReasons.CoRead when title is not null =>
                new WeeklyReasonDto(pick.ReasonKey, null, title, titleId),
            WeeklyReasons.Theme when pick.ReasonTerm is { Length: > 0 } term =>
                new WeeklyReasonDto(WeeklyReasons.Theme, term, title, titleId),
            // Needs no title: "read by people with a shelf like yours" names nothing of the reader's.
            WeeklyReasons.Readers => new WeeklyReasonDto(WeeklyReasons.Readers, null, title, titleId),
            _ => new WeeklyReasonDto(WeeklyReasons.Shelf, null, null, null),
        };
    }

    /// <summary>
    /// Titles of the reader's own series a reason may name: library series they can see that are not
    /// fully private, then catalogue titles within their ceiling and not on their never-show list.
    /// </summary>
    private async Task<Dictionary<long, string>> SupportingTitlesAsync(
        IServiceProvider sp, ICurrentUser user, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var titles = new Dictionary<long, string>();
        if (ids.Count == 0)
        {
            return titles;
        }

        var db = sp.GetRequiredService<MakiDbContext>();
        var keys = ids.Where(id => id is > 0 and <= int.MaxValue).Select(id => (int)id).ToList();
        var allowed = ContentRating.Allowed(user.MaxContentRating);
        var library = await db.Series.AsNoTracking()
            .Active()
            .Where(s => s.MangaBakaId != null && keys.Contains(s.MangaBakaId.Value) && s.Incognito != IncognitoMode.Full
                && allowed.Contains(s.ContentRating ?? ContentRating.Safe))
            .Select(s => new { Id = s.MangaBakaId!.Value, s.Title })
            .ToListAsync(ct);
        // The same never-show list and hides apply to the reader's own titles as to catalogue ones.
        var suppressed = await RecommendationFeedbackService.SuppressedAsync(db, user.UserId, ct);
        var libraryHidden = await sp.GetRequiredService<HiddenContentService>()
            .PredicateAsync(library.Select(r => (long)r.Id), ct);
        foreach (var row in library)
        {
            if (!suppressed.Contains(row.Id) && libraryHidden?.Invoke(row.Id) != true)
            {
                titles.TryAdd(row.Id, row.Title);
            }
        }

        var rest = ids.Where(id => !titles.ContainsKey(id) && !suppressed.Contains(id)).ToList();
        // A seed the reader owns but cannot see right now (folder access, privacy) must not be named
        // through the catalogue either.
        var ownedElsewhere = (await db.Series.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.MangaBakaId != null && keys.Contains(s.MangaBakaId.Value))
                .Select(s => (long)s.MangaBakaId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        rest = rest.Where(id => !ownedElsewhere.Contains(id)).ToList();
        if (rest.Count > 0 && await store.IsAvailableAsync(ct))
        {
            var rows = await store.GetByIdsAsync(rest, ContentRating.Allowed(user.MaxContentRating), ct);
            var isHidden = await sp.GetRequiredService<HiddenContentService>().PredicateAsync(rows, ct);
            foreach (var row in HiddenContentService.Without(rows, isHidden))
            {
                if (long.TryParse(row.ProviderId, out var id))
                {
                    titles.TryAdd(id, row.Title);
                }
            }
        }

        return titles;
    }

    // ---------------------------------------------------------------- impressions and notification

    /// <summary>Most ids one impressions batch may carry.</summary>
    public const int MaxImpressions = 100;

    /// <summary>Records that the reader saw these cards now, by the server's clock.</summary>
    public async Task RecordSightingsAsync(int userId, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var wanted = ids.Where(id => id > 0).Distinct().Take(MaxImpressions).ToList();
        if (userId <= 0 || wanted.Count == 0)
        {
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var now = time.GetUtcNow().UtcDateTime;
        var existing = await db.DiscoverySightings.IgnoreQueryFilters()
            .Where(x => x.UserId == userId && wanted.Contains(x.MangaBakaId))
            .ToListAsync(ct);
        foreach (var row in existing)
        {
            row.LastSeenUtc = now;
        }

        var have = existing.Select(x => x.MangaBakaId).ToHashSet();
        db.DiscoverySightings.AddRange(wanted.Where(id => !have.Contains(id))
            .Select(id => new DiscoverySighting { UserId = userId, MangaBakaId = id, LastSeenUtc = now }));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // Two batches for the same card raced; one sighting is as good as two.
            logger.LogDebug(ex, "Sighting batch for user {UserId} lost a race", userId);
        }
    }

    /// <summary>
    /// Sends the optional inbox notification for an issue once. The row is claimed first, so two
    /// callers cannot both send it. Names no titles: a push copy of it shows on a lock screen.
    /// </summary>
    public async Task NotifyAsync(WeeklyIssue issue, CancellationToken ct = default)
    {
        if (issue.Outcome != WeeklyIssueOutcome.Published || issue.Picks.Count == 0)
        {
            return;
        }

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var claimed = await db.WeeklyIssues.IgnoreQueryFilters()
                .Where(i => i.Id == issue.Id && i.NotifiedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.NotifiedAtUtc, time.GetUtcNow().UtcDateTime), ct);
            if (claimed == 0)
            {
                return;
            }
        }

        var week = Format(issue.WeekStart);
        try
        {
            await inbox.RaiseOrThrowAsync(InboxEventType.DiscoverWeekly, new InboxMessage(
                "inbox.discoverWeekly",
                new Dictionary<string, object?> { ["count"] = issue.Picks.Count },
                Url: $"/discover?week={week}"), InboxAudience.User(issue.UserId), ct);
        }
        catch
        {
            // Released, so the next due check tries again rather than the week going unannounced.
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            await db.WeeklyIssues.IgnoreQueryFilters().Where(i => i.Id == issue.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.NotifiedAtUtc, (DateTime?)null), CancellationToken.None);
            throw;
        }
    }

    /// <summary>Deletes sightings past <see cref="DiscoverySighting.RetentionDays"/>.</summary>
    public static Task<int> PruneSightingsAsync(MakiDbContext db, DateTime utcNow, CancellationToken ct = default)
    {
        var cutoff = utcNow.AddDays(-DiscoverySighting.RetentionDays);
        return db.DiscoverySightings.IgnoreQueryFilters().Where(x => x.LastSeenUtc < cutoff).ExecuteDeleteAsync(ct);
    }
}
