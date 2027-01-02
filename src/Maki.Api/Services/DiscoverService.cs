using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;
using Maki.Core.Metadata;
using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;

namespace Maki.Api.Services;

/// <summary>
/// One catalogue-browse rail for the Discover page. <see cref="Feed"/> (a <see cref="BrowseFeed"/>
/// name) and <see cref="Genre"/> identify the rail's source so the "Show more" view can re-query it
/// with filters and a higher limit.
/// </summary>
/// <param name="Title">
/// A server message catalogue key, not display text. <see cref="DiscoverService"/> and its sibling
/// rail services are singletons whose rails are cached instance-wide (see <see cref="CacheFor"/>),
/// so they cannot render prose without freezing it in whichever locale built the cache. The
/// controller renders it with the caller's own <c>ILocalizer</c> before the rail reaches the client.
/// </param>
/// <param name="Subtitle">
/// A line under the heading explaining where the rail came from, or null for the catalogue rails,
/// whose titles already say it. Also a catalogue key, rendered the same way as <see cref="Title"/>.
/// </param>
/// <param name="TitleArgs">ICU placeholder values for <see cref="Title"/>. Not sent to the client.</param>
/// <param name="SubtitleArgs">ICU placeholder values for <see cref="Subtitle"/>. Not sent to the client.</param>
/// <param name="SeedIds">
/// Set on personalised rails: the MangaBaka seeds they were built from. Its presence is what tells
/// the "Show more" view to re-query the recommender rather than
/// <see cref="DiscoverService.GetFeedAsync"/>, whose <see cref="Feed"/> vocabulary those rails are
/// not part of.
/// </param>
/// <param name="Filters">Constraints that must remain attached when a personalised rail expands.</param>
/// <param name="SubtitleTitles">
/// Series titles the subtitle names, for the client to join with <c>Intl.ListFormat</c> in place of the
/// <c>{list}</c> or <c>{titles}</c> marker the rendered <see cref="Subtitle"/> carries. The server has
/// no list-format primitive, so it never joins them itself.
/// </param>
/// <param name="SubtitleMore">
/// How many further seeds were not named. The controller turns it into a localized "N more" entry
/// at the end of <see cref="SubtitleTitles"/>. Not sent to the client.
/// </param>
public record DiscoverRail(
    string Key, string Title, string Feed, string? Genre, IReadOnlyList<MangaBakaRecommendation> Items,
    string? Subtitle = null, IReadOnlyList<long>? SeedIds = null,
    RecommendationFilters? Filters = null,
    [property: JsonIgnore] object? TitleArgs = null,
    [property: JsonIgnore] object? SubtitleArgs = null,
    IReadOnlyList<string>? SubtitleTitles = null,
    [property: JsonIgnore] int SubtitleMore = 0)
{
    /// <summary>
    /// Set on the reader-cohort rail only: its picks sorted into the cohorts they were drawn from,
    /// strongest cohort first.
    /// </summary>
    public IReadOnlyList<DiscoverCohortGroup>? Groups { get; init; }
}

/// <summary>
/// One cohort on the "Readers like you also finished" rail.
/// </summary>
/// <param name="Key">The cohort's id in the installed artifact; sent back to draw from it alone.</param>
/// <param name="Weight">Its share of the reader's placement, 0 to 1.</param>
/// <param name="SeedIds">Up to three of the reader's own finished series that tie them to it (MangaBaka ids).</param>
/// <param name="Shared">How many of the reader's finished series count towards it.</param>
/// <param name="Members">Its picks on the rail, in rail order.</param>
public record DiscoverCohortGroup(
    int Key, double Weight, IReadOnlyList<long> SeedIds, int Shared, IReadOnlyList<DiscoverCohortMember> Members);

/// <param name="Id">The pick's MangaBaka id, as on the rail's items.</param>
/// <param name="Share">How many of the cohort's readers finished it, 0 to 1.</param>
public record DiscoverCohortMember(string Id, double Share);

/// <summary>A Discover feed name that is not a <see cref="BrowseFeed"/>; the controller renders it.</summary>
public sealed class UnknownFeedException(string feed) : InvalidOperationException(feed)
{
    public string Feed { get; } = feed;
}

/// <summary>
/// A Discover/recommendation request that cannot be served because the local MangaBaka database is
/// not installed. Carries the catalogue key rather than a sentence: <see cref="DiscoverService"/> and
/// <see cref="RecommendationService"/> are singletons with no request locale of their own, so the
/// controller renders it, the same shape as <c>RecommendationFeedbackService.FeedbackException</c>.
/// </summary>
public sealed class LocalCatalogueUnavailableException(string key) : InvalidOperationException(key)
{
    public string Key { get; } = key;
}

/// <summary>How a browse page is ordered when it is resolved in memory.</summary>
public static class BrowseSort
{
    public const string Popular = "popular";
    public const string Rating = "rating";
    public const string Newest = "newest";
    public const string Oldest = "oldest";
}

/// <summary>Request for the expanded (filtered, larger, pageable) view of a single rail.</summary>
/// <param name="ExcludeOwned">Leave out series the caller already has, as a catalogue custom rail can.</param>
/// <param name="ExcludeInteracted">
/// Leave out owned series and anything the caller thumbed up or down, as well as what every feed
/// drops (hidden, dismissed, marked seen). The follow rail's "new to you".
/// </param>
/// <param name="ReleasedWithinMonths">
/// Only titles first published in this many months up to today, undated ones left out. A request
/// field rather than a filter so the follow rail's window survives edits in its expanded view.
/// </param>
/// <param name="Offset">
/// Rows to skip. Honoured only on the in-memory path, which is the only one that can page
/// coherently: <see cref="MangaBakaLocalStore.GetBrowseAsync"/> over-fetches and dedupes by title in
/// C#, so it has no stable notion of "the next page".
/// </param>
public record DiscoverFeedRequest(
    string Feed,
    string? Genre = null,
    RecommendationFilters? Filters = null,
    int Limit = 120,
    int Offset = 0,
    string Sort = BrowseSort.Popular,
    bool ExcludeOwned = false,
    bool ExcludeInteracted = false,
    int? ReleasedWithinMonths = null);

/// <summary>One creator or publisher, and the works credited to them.</summary>
/// <param name="Sort">A <see cref="BrowseSort"/>, or null for the order that suits who it is.</param>
public record CreatorRequest(
    string Name,
    string? Role = null,
    RecommendationFilters? Filters = null,
    string? Sort = null,
    int Offset = 0,
    int Limit = 60);

/// <param name="WorkCount">Everything credited to them, before filters and paging.</param>
/// <param name="InLibrary">How many of those works the caller's library holds.</param>
/// <param name="ActiveSince">The earliest year among them, or null when none is known.</param>
/// <param name="AverageScore">Mean rating out of 100, or null when none is rated.</param>
/// <param name="Sort">The order the works came in, which the request may have left open.</param>
public record CreatorProfile(
    string Name,
    IReadOnlyList<string> Roles,
    int WorkCount,
    int InLibrary,
    int? ActiveSince,
    double? AverageScore,
    string Sort,
    IReadOnlyList<MangaBakaRecommendation> Items);

/// <summary>The header figures of a creator page, over every work inside the caller's ceiling.</summary>
internal readonly record struct CreatorFigures(int InLibrary, int? ActiveSince, double? AverageScore);

/// <summary>Free-text Discover search — a plot description, a mood, or just a title.</summary>
/// <param name="Engine">
/// Which engine to ask: <c>auto</c> (semantic, falling back to the title index, and what every
/// caller got before this existed), <c>semantic</c>, or <c>title</c>. Deliberately not called
/// <c>Mode</c>: <see cref="DiscoverSearchResponse.Mode"/> reports which engine <em>answered</em>,
/// while this says which one was <em>asked for</em>, and conflating the two hides the fallback.
/// </param>
/// <param name="Refine">
/// Spend a second or more re-reading the best matches of a description. Ask after a quick answer that
/// said <see cref="DiscoverSearchResponse.CanRefine"/>; a title or creator search ignores it.
/// </param>
public record DiscoverSearchRequest(
    string Query,
    RecommendationFilters? Filters = null,
    int Limit = 60,
    string Engine = DiscoverSearchRequest.AutoEngine,
    bool Refine = false)
{
    public const string AutoEngine = "auto";
    public const string SemanticEngine = "semantic";
    public const string TitleEngine = "title";

    /// <summary>Only ever a response mode: the query was answered as a description.</summary>
    public const string DescribeMode = "describe";

    /// <summary>Only ever a response mode: the query was a link (<see cref="CatalogueLinkService"/>).</summary>
    public const string LinkMode = "link";

    /// <summary>True when the caller explicitly asked for plain title matching.</summary>
    public bool WantsTitleOnly =>
        string.Equals(Engine, TitleEngine, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Search results plus which engine answered: <c>semantic</c> when the embedding index served it,
/// <c>describe</c> when it read the query as a description rather than a name, and
/// <c>title</c> when it fell back to the FTS5 title index (index not built yet). The UI says so,
/// because the two behave very differently on a descriptive query.
/// </summary>
/// <param name="CorrectedQuery">
/// The spelling that actually found something, when the query as typed found next to nothing. The
/// UI shows it as "showing results for ..."; null means no correction was needed.
/// </param>
/// <param name="Credits">Creators the query named or was recognised as naming, for display as chips.</param>
/// <param name="Fallback">
/// Why the title index answered a query that asked for meaning, one of the
/// <see cref="SemanticSearchState"/> reasons. Null when nothing fell back.
/// </param>
/// <param name="Link">What the pasted link was, when the query was one.</param>
public record DiscoverSearchResponse(
    string Mode,
    IReadOnlyList<MangaBakaRecommendation> Items,
    string? CorrectedQuery = null,
    IReadOnlyList<ResolvedCredit>? Credits = null,
    string? Fallback = null,
    IReadOnlyList<InferredTrope>? Tropes = null,
    IReadOnlyList<string>? ExcludedTerms = null,
    bool CanRefine = false,
    CatalogueLink? Link = null);

/// <summary>
/// Builds the Discover page's catalogue-browse rails from the local MangaBaka dump: the main
/// browse set (Popular / New / Trending / Top rated / per-type) and a per-genre set (one
/// "Popular in {genre}" rail per genre). Each rail is a full-table scan, so each set is computed
/// once and cached for <see cref="CacheFor"/>. The rails don't depend on the user's library, so
/// the caches are shared across users, keyed only by the viewer's content-rating ceiling (see
/// <see cref="Ceiling"/>) since that is the one thing about the viewer the rails do depend on. The
/// dump only changes on install, which re-warms them, so only an admin's refresh rebuilds a set, and
/// other readers keep the previous one while it runs. A built set is also saved
/// (<see cref="BrowseRailFile"/>), so a restart reads it back instead of scanning a cold dump.
/// </summary>
public class DiscoverService(
    MangaBakaLocalStore store,
    SemanticSearcher searcher,
    VectorIndexCache vectorIndex,
    CatalogueIndexCache catalogueIndex,
    ILogger<DiscoverService> logger,
    BrowseRailFile? savedRails = null,
    DescriptiveSearcher? descriptiveSearcher = null)
{
    public const int RailSize = 40;

    /// <summary>
    /// What every shared rail is built to, so a reader who hid a few titles still gets a full rail
    /// back rather than a short one.
    /// <para>
    /// Always, and cut down per caller. Each rail is a full scan of the dump whatever its limit, so
    /// the deeper build costs about the same as the shallow one, while keeping both depths as
    /// separate entries meant the warm-up only ever filled one and every reader with feedback paid
    /// a cold build after each restart and expiry.
    /// </para>
    /// </summary>
    public const int RefillRailSize = RailSize * 2;

    internal const int TrendingLeadDescriptions = 3;
    internal const int GenreLeadRails = 8;
    internal const int GenreLeadDescriptions = 6;
    internal const int DescriptionRefillHeadroom = RefillRailSize - RailSize;

    /// <summary>The same cap <c>SemanticSearcher</c> puts on its own results.</summary>
    private const int MaxSearchLimit = 200;

    /// <summary>
    /// Characters of a search query kept. A plot description fits well inside it, and the embedder reads at most
    /// 512 tokens anyway, but only after encoding the whole text.
    /// </summary>
    internal const int MaxQueryLength = 2000;

    /// <summary>
    /// How long a query waits for an unloaded index and model to reload before the title index
    /// answers it. Both reload in about 0.1 s; the client's next poll is two seconds away.
    /// </summary>
    private static readonly TimeSpan QuickReloadWait = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(12);

    /// <summary>
    /// Resolves a viewer's content-rating ceiling into the cache key and the filter its rails are
    /// built with. The rails carry no other per-viewer personalisation, so they stay instance-wide
    /// caches, but one set per ceiling rather than one set pinned to a hardcoded floor. That is what
    /// makes the Discover page honour the account's own setting in both directions: a reader who
    /// raised their ceiling sees what they asked for, and one who lowered it is not shown a rail
    /// built for somebody else.
    /// <para>
    /// Keyed on the <em>resolved</em> ceiling, not the raw column. <see cref="ContentRating.Allowed"/>
    /// fails closed to Safe for an absent or unrecognised value, so those share the Safe entry
    /// instead of each minting a cache key of their own. Four keys exist at most and each is built
    /// lazily, so an instance where everybody shares a setting still pays for exactly one set.
    /// </para>
    /// </summary>
    private static (string Key, RecommendationFilters Filters) Ceiling(string? maxContentRating)
    {
        var allowed = ContentRating.Allowed(maxContentRating);
        return (allowed[^1], new RecommendationFilters(ContentRatings: allowed));
    }

    // Order here is the order rails render on the browse tab. Title is a catalogue key, not display
    // text; see the DiscoverRail.Title doc.
    private static readonly (BrowseFeed Feed, string Key, string Title)[] Rails =
    [
        (BrowseFeed.Trending, "trending", "discover.rail.trending"),
        (BrowseFeed.Popular, "popular", "discover.rail.popular"),
        (BrowseFeed.New, "new", "discover.rail.new"),
        (BrowseFeed.TopRated, "top-rated", "discover.rail.topRated"),
        (BrowseFeed.PopularManhwa, "popular-manhwa", "discover.rail.popularManhwa"),
        (BrowseFeed.PopularManhua, "popular-manhua", "discover.rail.popularManhua"),
    ];

    // Genres from the MangaBaka vocabulary that reliably fill a popularity-ranked rail. Each gets
    // its own rail on the Genres tab, in this order.
    private static readonly string[] Genres =
    [
        "Action", "Adventure", "Fantasy", "Romance", "Comedy", "Drama", "Slice of Life",
        "Supernatural", "Mystery", "Horror", "Sci-Fi", "Thriller", "Psychological", "Sports",
        "Martial Arts", "Historical", "School Life", "Boys Love", "Girls Love",
    ];

    // Bounds concurrent scans for the six browse rails. Capped at the rail count, so on a small
    // box this degrades to the old serial behaviour rather than oversubscribing a disk that is
    // already the bottleneck.
    private static readonly int FeedScanConcurrency = Math.Min(Rails.Length, Environment.ProcessorCount);

    /// <param name="Stamp">What the rails were built from, when that held still during the build.</param>
    private sealed record CachedRails(IReadOnlyList<DiscoverRail> Rails, DateTime GeneratedAt, BrowseRailStamp? Stamp);

    private enum RailLoad
    {
        /// <summary>The cached set while it is fresh.</summary>
        Cached,

        /// <summary>A set that a rebuild would not change, cached or saved; rebuilt otherwise.</summary>
        Current,

        /// <summary>Always a rebuild.</summary>
        Rebuild,
    }

    private static readonly string BuildIdentity = ComputeRailsIdentity();

    /// <summary>
    /// Stable hash of the rail layout and depth specification. Changes to browse query ordering,
    /// rating filters, or wire trimming in <see cref="SlimForCache"/> require bumping
    /// <see cref="SnapshotFormats.Rails"/> as well.
    /// </summary>
    internal static string ComputeRailsIdentity()
    {
        var spec = string.Create(
            CultureInfo.InvariantCulture,
            $"v1|refill={RefillRailSize}|lead={GenreLeadRails}|rails={string.Join(',', Rails.Select(r => $"{r.Feed}:{r.Key}:{r.Title}"))}|genres={string.Join(',', Genres)}");
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(spec)));
    }

    private sealed class RailSet(string name)
    {
        public string Name => name;
        public SemaphoreSlim Build { get; } = new(1, 1);
        public ConcurrentDictionary<string, CachedRails> Entries { get; } = new(StringComparer.Ordinal);
    }

    private readonly RailSet _feeds = new("browse");
    private readonly RailSet _genreFeeds = new("genres");

    /// <summary>
    /// Makes sure both sets for a ceiling are what a rebuild would return and stay fresh for another
    /// <see cref="CacheFor"/>, scanning the dump only when it or the build has changed.
    /// </summary>
    public async Task WarmAsync(string? maxContentRating, CancellationToken ct = default)
    {
        await EnsureAvailableAsync(ct);
        await LoadFeedsAsync(RailLoad.Current, maxContentRating, RailSize, ct);
        await LoadGenreFeedsAsync(RailLoad.Current, maxContentRating, RailSize, ct);
    }

    /// <param name="maxContentRating">
    /// The viewer's ceiling (<c>ICurrentUser.MaxContentRating</c>). Absent or unrecognised resolves
    /// to Safe, not to the default: see <see cref="Ceiling"/>.
    /// </param>
    /// <param name="depth">
    /// How long a rail comes back. <see cref="RefillRailSize"/> when the caller will filter the
    /// result and wants something left over; <see cref="RailSize"/> otherwise.
    /// </param>
    public async Task<IReadOnlyList<DiscoverRail>> GetFeedsAsync(
        bool refresh, string? maxContentRating, CancellationToken ct = default, int depth = RailSize)
    {
        await EnsureAvailableAsync(ct);
        return await LoadFeedsAsync(refresh ? RailLoad.Rebuild : RailLoad.Cached, maxContentRating, depth, ct);
    }

    private Task<IReadOnlyList<DiscoverRail>> LoadFeedsAsync(
        RailLoad load, string? maxContentRating, int depth, CancellationToken ct)
    {
        var (ceiling, filters) = Ceiling(maxContentRating);
        return CachedAsync(_feeds, ceiling, load, depth, async () =>
        {
            var started = DateTime.UtcNow;
            // Bounded-concurrent, same as the genre set below: each rail is an independent query on
            // its own connection. These ran serially until the browse indexes landed, which made a
            // cold cache cost the sum of six full scans rather than the slowest one.
            using var gate = new SemaphoreSlim(FeedScanConcurrency);
            var tasks = Rails.Select(rail => Task.Run(async () =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    return await BuildFeedAsync(rail, filters, ct);
                }
                finally
                {
                    gate.Release();
                }
            }, ct));

            // Preserve the declared rail order (WhenAll keeps input order).
            var rails = (await Task.WhenAll(tasks)).Where(r => r is not null).Cast<DiscoverRail>().ToList();

            logger.LogInformation(
                "Computed {Count} Discover rail(s) for ceiling {Ceiling} in {Elapsed:F1}s",
                rails.Count, ceiling, (DateTime.UtcNow - started).TotalSeconds);
            return rails;
        }, ct, async kept =>
        {
            var rails = new List<DiscoverRail>(Rails.Length);
            foreach (var rail in Rails)
            {
                var current = rail.Feed == BrowseFeed.New
                    ? await BuildFeedAsync(rail, filters, ct)
                    : kept.FirstOrDefault(r => r.Key == rail.Key);
                if (current is not null)
                {
                    rails.Add(current);
                }
            }

            return rails;
        });
    }

    private async Task<DiscoverRail?> BuildFeedAsync(
        (BrowseFeed Feed, string Key, string Title) rail, RecommendationFilters filters, CancellationToken ct)
    {
        var items = await store.GetBrowseAsync(rail.Feed, RefillRailSize, filters: filters, ct: ct);
        if (items.Count == 0)
        {
            return null;
        }

        var keepDescriptions = rail.Key == "trending" ? items.Count : 0;
        return new DiscoverRail(rail.Key, rail.Title, rail.Feed.ToString(), null, SlimForCache(items, keepDescriptions));
    }

    /// <summary>
    /// One rail set per ceiling, always built to <see cref="RefillRailSize"/> and cut to the depth
    /// asked for. A fresh entry is served without waiting; so is an expired one while another build
    /// of the same set is running, because a rebuild must not stall every reader of a shared page. A
    /// refresh and a warm-up always wait their turn, and take the build they waited for only when it
    /// read the dump that is there now, or the old rails could stay for another twelve hours after an
    /// install.
    /// </summary>
    /// <param name="forNewDay">
    /// Turns rails built on another day into today's, or null when the day makes no difference to them.
    /// </param>
    private async Task<IReadOnlyList<DiscoverRail>> CachedAsync(
        RailSet set, string ceiling, RailLoad load, int depth,
        Func<Task<IReadOnlyList<DiscoverRail>>> build, CancellationToken ct,
        Func<IReadOnlyList<DiscoverRail>, Task<IReadOnlyList<DiscoverRail>>>? forNewDay = null)
    {
        set.Entries.TryGetValue(ceiling, out var hit);
        if (hit is not null && load == RailLoad.Cached && (Fresh(hit) || set.Build.CurrentCount == 0))
        {
            return Slice(hit.Rails, depth);
        }

        await set.Build.WaitAsync(ct);
        try
        {
            var stamp = savedRails?.CurrentStamp(BuildIdentity);
            if (set.Entries.TryGetValue(ceiling, out var raced) && Fresh(raced)
                && (load == RailLoad.Cached
                    || (!ReferenceEquals(raced, hit) && raced.Stamp?.Source == stamp?.Source)))
            {
                return Slice(raced.Rails, depth);
            }

            var name = $"{set.Name}-{ceiling}";
            CachedRails? kept = null;
            if (load != RailLoad.Rebuild && stamp is not null)
            {
                kept = raced?.Stamp?.Source == stamp.Source ? raced : ReadSaved(name, stamp.Source);
                if (kept is not null && (forNewDay is null || kept.Stamp!.Day == stamp.Day))
                {
                    set.Entries[ceiling] = kept with { GeneratedAt = DateTime.UtcNow };
                    return Slice(kept.Rails, depth);
                }
            }

            var rails = kept is null ? await build() : await forNewDay!(kept.Rails);
            if (stamp is not null && stamp != savedRails!.CurrentStamp(BuildIdentity))
            {
                stamp = null;
            }

            set.Entries[ceiling] = new CachedRails(rails, DateTime.UtcNow, stamp);
            if (kept is null)
            {
                ScheduleScanCacheDrop();
            }

            if (stamp is not null)
            {
                SaveRails(name, stamp, rails);
            }

            return Slice(rails, depth);
        }
        finally
        {
            set.Build.Release();
        }
    }

    private CachedRails? ReadSaved(string name, string source) =>
        savedRails!.TryRead(name, source) is var (day, rails)
            ? new CachedRails(
                rails.Select(r => new DiscoverRail(r.Key, r.Title, r.Feed, r.Genre, r.Items, TitleArgs: TitleArgsFor(r.Genre))).ToList(),
                DateTime.UtcNow, new BrowseRailStamp(source, day))
            : null;

    private void SaveRails(string name, BrowseRailStamp stamp, IReadOnlyList<DiscoverRail> rails)
    {
        try
        {
            if (!savedRails!.Save(name, stamp, [.. rails.Select(r => new SavedBrowseRail(r.Key, r.Title, r.Feed, r.Genre, r.Items))]))
            {
                logger.LogWarning("The Discover rails carry a field the saved copy does not keep; they are rebuilt after a restart");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(ex, "Could not save the Discover rails");
        }
    }

    private static object? TitleArgsFor(string? genre) => genre is null ? null : new { genre };

    private static bool Fresh(CachedRails entry) => DateTime.UtcNow - entry.GeneratedAt < CacheFor;

    private static IReadOnlyList<MangaBakaRecommendation> SlimForCache(
        IReadOnlyList<MangaBakaRecommendation> items, int keepDescriptions)
    {
        var slim = new List<MangaBakaRecommendation>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            slim.Add(items[i].SlimForWire(keepDescription: i < keepDescriptions));
        }

        return slim;
    }

    private static IReadOnlyList<DiscoverRail> Slice(IReadOnlyList<DiscoverRail> rails, int depth) =>
        depth >= RefillRailSize
            ? rails
            : rails.Select(r => r with { Items = r.Items.Take(depth).ToList() }).ToList();

    /// <summary>
    /// How long the dump stays cached after the last rail batch. Long enough to cover a whole visit
    /// to Discover - the main rails, the genre rails, and clicking into a series or two - since all
    /// of those read the same file and the point is to drop it once at the end rather than between
    /// two halves of one page view.
    /// </summary>
    private static readonly TimeSpan DropQuietPeriod = TimeSpan.FromMinutes(2);

    private readonly object _dropLock = new();
    private CancellationTokenSource? _dropPending;

    /// <summary>
    /// Arms a drop of the dump's page cache, replacing any drop already armed.
    ///
    /// <para>
    /// Every rail is a scan of a multi-gigabyte file and there are six of them plus one per genre.
    /// Measured on a NAS: opening Discover took the container's page cache from 183 MB to 626 MB
    /// while the process itself did not grow at all, which is how a page that adds nothing to the
    /// heap still reads as half a gigabyte on the dashboard.
    /// </para>
    ///
    /// <para>
    /// Deferred rather than immediate, because the first version of this dropped the cache the
    /// moment the main rails were built and the genre rails then rebuilt against a cold file in the
    /// same page view. Each batch pushes the drop out again, so it happens once the visit is over.
    /// </para>
    ///
    /// <para>
    /// Safe at all only because the rails are cached for twelve hours, so the scans that filled the
    /// cache are not about to run again. It would be the wrong thing to do after a single lookup.
    /// </para>
    /// </summary>
    private void ScheduleScanCacheDrop()
    {
        var armed = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_dropLock)
        {
            previous = _dropPending;
            _dropPending = armed;
        }

        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It fired and cleaned itself up between the swap above and here.
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DropQuietPeriod, armed.Token);
                store.DropScanCache();
            }
            catch (OperationCanceledException)
            {
                // Another batch arrived; that one owns the drop now.
            }
            catch (Exception ex)
            {
                // The rails are built and cached either way; this only hints the kernel.
                logger.LogDebug(ex, "Could not drop the dump from the page cache");
            }
            finally
            {
                armed.Dispose();
            }
        });
    }

    /// <summary>One "Popular in {genre}" rail per genre, for the Genres tab.</summary>
    /// <param name="maxContentRating">The viewer's ceiling; see <see cref="Ceiling"/>.</param>
    /// <param name="depth">See <see cref="GetFeedsAsync"/>.</param>
    public async Task<IReadOnlyList<DiscoverRail>> GetGenreFeedsAsync(
        bool refresh, string? maxContentRating, CancellationToken ct = default, int depth = RailSize)
    {
        await EnsureAvailableAsync(ct);
        return await LoadGenreFeedsAsync(refresh ? RailLoad.Rebuild : RailLoad.Cached, maxContentRating, depth, ct);
    }

    private Task<IReadOnlyList<DiscoverRail>> LoadGenreFeedsAsync(
        RailLoad load, string? maxContentRating, int depth, CancellationToken ct)
    {
        var (ceiling, filters) = Ceiling(maxContentRating);
        return CachedAsync(_genreFeeds, ceiling, load, depth, async () =>
        {
            var started = DateTime.UtcNow;
            var byGenre = await store.GetGenreBrowseBatchAsync(Genres, RefillRailSize, filters, ct);
            var rails = new List<DiscoverRail>(Genres.Length);
            foreach (var genre in Genres)
            {
                if (byGenre.TryGetValue(genre, out var items) && items.Count > 0)
                {
                    var keepDescriptions = rails.Count < GenreLeadRails ? items.Count : 0;
                    rails.Add(new DiscoverRail(
                        $"genre-{genre.ToLowerInvariant().Replace(' ', '-')}", "discover.rail.popularInGenre",
                        BrowseFeed.GenreSpotlight.ToString(), genre, SlimForCache(items, keepDescriptions),
                        TitleArgs: TitleArgsFor(genre)));
                }
            }

            logger.LogInformation(
                "Computed {Count} Discover genre rail(s) for ceiling {Ceiling} in {Elapsed:F1}s",
                rails.Count, ceiling, (DateTime.UtcNow - started).TotalSeconds);
            return rails;
        }, ct);
    }

    /// <summary>
    /// The expanded view of one rail: the same ordering, with the user's filters applied, pageable,
    /// and a higher limit. Not cached — it's a user-initiated, parameterised query.
    ///
    /// <para>
    /// Resolved against the in-memory <see cref="VectorIndex"/> whenever that index can answer the
    /// request, and against the dump otherwise. This is not only about speed. A tag filter cannot be
    /// expressed in the SQL path at all: <c>RecommendationFilters.BuildClause</c> emits year, rating,
    /// chapters, genres, types, statuses and content ratings, and silently emits nothing for tags,
    /// so asking the dump for "isekai" returns everything. The vector index tests tags per row
    /// against the packed blobs it already carries, alongside every other filter, which is also what
    /// makes them apply before the page is cut rather than after.
    /// </para>
    ///
    /// <para>
    /// Trending and New keep the SQL ordering when no tag filter is involved: Trending ranks on
    /// popularity history, which the index does not carry, and New on the dump's own date cutoff.
    /// Ask for a tag alongside them and the in-memory path takes over with the nearest ordering it
    /// has, since a filter that is quietly ignored is worse than one that is approximately ordered.
    /// </para>
    /// </summary>
    /// <param name="exclude">MangaBaka ids never to return, such as the caller's own series.</param>
    public async Task<IReadOnlyList<MangaBakaRecommendation>> GetFeedAsync(
        DiscoverFeedRequest request, CancellationToken ct = default, IReadOnlyCollection<long>? exclude = null)
    {
        await EnsureAvailableAsync(ct);

        if (!Enum.TryParse<BrowseFeed>(request.Feed, ignoreCase: true, out var feed))
        {
            throw new UnknownFeedException(request.Feed);
        }

        // 600 rather than 300: the in-memory path already scans and sorts the whole index whatever
        // the page size is, so the only cost of a deeper page is the hydration query, and browsing a
        // filtered catalogue is exactly the case where people keep pressing Load more.
        var limit = Math.Clamp(request.Limit, 1, 600);
        var offset = Math.Max(0, request.Offset);
        var wantsTags = request.Filters?.NeedsTags == true;

        if (OrderableInIndex(feed) || wantsTags || offset > 0)
        {
            if (await vectorIndex.GetAsync(ct) is { } index)
            {
                var ids = SelectRows(index, feed, request, offset, limit, exclude);
                return await store.GetByIdsAsync(ids, request.Filters?.ContentRatings, ct);
            }

            if (wantsTags)
            {
                logger.LogDebug("Tag filter dropped: the search index is not built, and the dump cannot express it");
            }
        }

        // The dump has its own ordering per feed and no sort parameter, so a sorted Popular request
        // borrows the feed that orders the same way. Oldest has no such feed.
        var sqlFeed = feed != BrowseFeed.Popular ? feed : request.Sort switch
        {
            BrowseSort.Rating => BrowseFeed.TopRated,
            BrowseSort.Newest => BrowseFeed.New,
            _ => feed,
        };

        if (exclude is not { Count: > 0 })
        {
            return await store.GetBrowseAsync(
                sqlFeed, limit, request.Genre, request.Filters, ct, ReleasedSince(request));
        }

        // Each excluded id can remove at most one row, so this is enough to fill the page however
        // many of the head rows the caller already owns. The scan costs the same at any LIMIT.
        var fetched = await store.GetBrowseAsync(
            sqlFeed, limit + exclude.Count, request.Genre, request.Filters, ct, ReleasedSince(request));
        return fetched
            .Where(r => !long.TryParse(r.ProviderId, out var id) || !exclude.Contains(id))
            .Take(limit)
            .ToList();
    }

    /// <summary>One creator or publisher and their works, for the creator page.</summary>
    /// <param name="owned">The MangaBaka ids in the caller's library.</param>
    public async Task<CreatorProfile?> GetCreatorAsync(
        CreatorRequest request, CancellationToken ct = default, string? maxContentRating = null,
        IReadOnlySet<long>? owned = null)
    {
        await EnsureAvailableAsync(ct);

        if (await catalogueIndex.GetAsync(ct) is not { } catalogue || catalogue.Credits.IsEmpty)
        {
            return null;
        }

        var role = CreditIndex.ParseRole(request.Role);
        if (!catalogue.Credits.TryResolveFuzzy(request.Name, role, maxDistance: 1, out var nameId))
        {
            return null;
        }

        var works = catalogue.Credits.WorksOf(nameId, role);
        var vector = await vectorIndex.GetAsync(ct);
        var visibleWorks = works.Length;
        var allowed = ContentRating.Allowed(maxContentRating);
        if (allowed.Count < ContentRating.All.Length)
        {
            visibleWorks = await VisibleWorkCountAsync(vector, works, allowed, ct);
            if (visibleWorks == 0)
            {
                return null;
            }
        }

        // The figures and the count leave out what the caller never wants shown, as the list below does.
        if (request.Filters?.Hidden is { Count: > 0 } hidden &&
            await HiddenWorksAsync(vector, works, hidden, owned, ct) is { Count: > 0 } hiddenWorks)
        {
            works = works.Where(id => !hiddenWorks.Contains(id)).ToArray();
            visibleWorks = allowed.Count < ContentRating.All.Length
                ? await VisibleWorkCountAsync(vector, works, allowed, ct)
                : works.Length;
        }

        // 600 rather than 300: the in-memory path already scans and sorts the whole index whatever
        // the page size is, so the only cost of a deeper page is the hydration query, and browsing a
        // filtered catalogue is exactly the case where people keep pressing Load more.
        var limit = Math.Clamp(request.Limit, 1, 600);
        var offset = Math.Max(0, request.Offset);

        var roles = catalogue.Credits.RoleLabelsAt(nameId);
        var sort = vector is null ? BrowseSort.Popular : request.Sort ?? DefaultCreatorSort(role, roles);

        // Ordering and the structured filters both need the index; without it the works still list,
        // in the popularity order CreditIndex stores them in. The content-rating ceiling is the one
        // filter that must not degrade with it — it is what the caller is allowed to see, not how
        // they asked to narrow it — so it is applied during hydration on both paths instead.
        IReadOnlyList<long> page;
        if (vector is { } index)
        {
            var plan = index.Plan(request.Filters).RestrictTo(index.BuildRowMask(works));
            page = OrderRows(index, plan, sort, offset, limit);
        }
        else
        {
            page = works.Skip(offset).Take(limit).ToList();
        }

        var figures = await CreatorFiguresAsync(vector, works, allowed, owned, ct);
        return new CreatorProfile(
            catalogue.Credits.NameAt(nameId),
            roles,
            visibleWorks,
            figures.InLibrary,
            figures.ActiveSince,
            figures.AverageScore,
            sort,
            await store.GetByIdsAsync(page, request.Filters?.ContentRatings, ct));
    }

    /// <summary>
    /// Newest first for a publisher: what it has out now says more than its all-time hits. Popular for
    /// a person, and for a name that is both unless the publisher side was asked for.
    /// </summary>
    internal static string DefaultCreatorSort(CreditRole asked, IReadOnlyList<string> held) =>
        asked == CreditRole.Publisher || held is ["studio"] ? BrowseSort.Newest : BrowseSort.Popular;

    /// <summary>Works read from the dump when the index holds none of a creator's.</summary>
    private const int MaxFigureReads = 600;

    /// <summary>
    /// Which of a creator's works carry a never-show term. Works the index lacks are read from the dump
    /// under the limit the figures have; above it only the owned ones, which are counted on their own.
    /// </summary>
    internal async Task<HashSet<long>> HiddenWorksAsync(
        VectorIndex? index, IReadOnlyList<long> works, IReadOnlyList<CatalogueTerm> terms, IReadOnlySet<long>? owned,
        CancellationToken ct)
    {
        var hidden = new HashSet<long>();
        var missing = new List<long>();
        var plan = index?.Plan(new RecommendationFilters(Hidden: terms));
        foreach (var id in works)
        {
            if (index is null || !index.TryGetRow(id, out var row))
            {
                missing.Add(id);
            }
            else if (!index.Matches(row, plan!))
            {
                hidden.Add(id);
            }
        }

        if (missing.Count > MaxFigureReads)
        {
            missing = missing.Where(id => owned?.Contains(id) == true).ToList();
        }

        hidden.UnionWith(await store.GetHiddenIdsAsync(missing, terms, ct));
        return hidden;
    }

    /// <summary>
    /// The figures over a creator's works. Year and score come from the vector index, which holds the
    /// titles the page can list. Works it lacks are only read from the dump when it holds none of
    /// them: a large publisher has thousands, and each one is a random read on a slow disk.
    /// </summary>
    internal async Task<CreatorFigures> CreatorFiguresAsync(
        VectorIndex? index, IReadOnlyList<long> works, IReadOnlyList<string> ratings, IReadOnlySet<long>? owned,
        CancellationToken ct)
    {
        var inLibrary = 0;
        var indexed = 0;
        var ownedElsewhere = new List<long>();
        var years = new List<int>();
        var scores = new List<double>();
        var plan = index?.Plan(new RecommendationFilters(ContentRatings: ratings));
        foreach (var id in works)
        {
            if (index is null || !index.TryGetRow(id, out var row))
            {
                if (owned?.Contains(id) == true)
                {
                    ownedElsewhere.Add(id);
                }

                continue;
            }

            indexed++;
            if (plan!.Impossible || !index.Matches(row, plan))
            {
                continue;
            }

            if (owned?.Contains(id) == true)
            {
                inLibrary++;
            }

            years.Add(index.YearAt(row));
            scores.Add(index.RatingAt(row));
        }

        if (indexed == 0 && works.Count <= MaxFigureReads)
        {
            foreach (var work in await store.GetByIdsAsync(works, ratings, ct))
            {
                years.Add(work.Year ?? 0);
                scores.Add(work.Rating ?? 0);
            }
        }

        var known = years.Where(y => y > 0).ToList();
        var rated = scores.Where(s => s > 0).ToList();
        return new CreatorFigures(
            inLibrary + await store.CountWithinRatingsAsync(ownedElsewhere, ratings, ct),
            known.Count > 0 ? known.Min() : null,
            rated.Count > 0 ? rated.Average() : null);
    }

    /// <summary>
    /// Name suggestions for a partly typed creator or publisher. With a restricted
    /// <paramref name="maxContentRating"/> a name only counts its works inside the ceiling and is
    /// dropped when it has none, so the autocomplete does not reveal circles whose catalogue the
    /// caller cannot open.
    /// </summary>
    public async Task<IReadOnlyList<ResolvedCredit>> SuggestCreditsAsync(
        string query, string? role, int limit, CancellationToken ct = default, string? maxContentRating = null)
    {
        if (await catalogueIndex.GetAsync(ct) is not { } catalogue)
        {
            return [];
        }

        var wanted = CreditIndex.ParseRole(role);
        var take = Math.Clamp(limit, 1, 50);
        var allowed = ContentRating.Allowed(maxContentRating);
        if (allowed.Count == ContentRating.All.Length)
        {
            return catalogue.Credits
                .Suggest(query, wanted, take)
                .Select(m => new ResolvedCredit(
                    catalogue.Credits.NameAt(m.NameId),
                    catalogue.Credits.RoleLabelsAt(m.NameId),
                    m.WorkCount))
                .ToList();
        }

        var index = await vectorIndex.GetAsync(ct);
        var suggestions = new List<ResolvedCredit>();
        foreach (var match in catalogue.Credits.Suggest(query, wanted, 50))
        {
            var visible = await VisibleWorkCountAsync(index, catalogue.Credits.WorksOf(match.NameId, wanted), allowed, ct);
            if (visible > 0)
            {
                suggestions.Add(new ResolvedCredit(
                    catalogue.Credits.NameAt(match.NameId), catalogue.Credits.RoleLabelsAt(match.NameId), visible));
                if (suggestions.Count == take)
                {
                    break;
                }
            }
        }

        return suggestions;
    }

    /// <summary>
    /// How many of <paramref name="works"/> sit inside <paramref name="ratings"/>. The vector index
    /// answers for the titles it holds; the rest (unscored works, novels, or everything when the
    /// index is not built) are counted from the dump's own content rating.
    /// </summary>
    internal async Task<int> VisibleWorkCountAsync(
        VectorIndex? index, IReadOnlyList<long> works, IReadOnlyList<string> ratings, CancellationToken ct)
    {
        var count = 0;
        var missing = new List<long>();
        var plan = index?.Plan(new RecommendationFilters(ContentRatings: ratings));
        foreach (var id in works)
        {
            if (index is not null && index.TryGetRow(id, out var row))
            {
                if (!plan!.Impossible && index.Matches(row, plan))
                {
                    count++;
                }
            }
            else
            {
                missing.Add(id);
            }
        }

        return missing.Count == 0 ? count : count + await store.CountWithinRatingsAsync(missing, ratings, ct);
    }

    /// <summary>Feeds whose ordering the vector index can reproduce exactly.</summary>
    private static bool OrderableInIndex(BrowseFeed feed) => feed is
        BrowseFeed.Popular or BrowseFeed.TopRated or
        BrowseFeed.PopularManhwa or BrowseFeed.PopularManhua or BrowseFeed.GenreSpotlight;

    /// <summary>
    /// How many catalogue rows a feed and its filters allow, for the filter panel's live count.
    /// One pass over the index with no ordering or hydration, so it is cheap enough to ask on
    /// every edit. Null when the index is not built, since the dump has no answer for tags.
    /// </summary>
    public async Task<int?> CountAsync(
        DiscoverFeedRequest request, CancellationToken ct = default, IReadOnlyCollection<long>? exclude = null)
    {
        if (!Enum.TryParse<BrowseFeed>(request.Feed, ignoreCase: true, out var feed) ||
            await vectorIndex.GetAsync(ct) is not { } index)
        {
            return null;
        }

        if (ComposeFilters(feed, request) is not { } filters)
        {
            return 0;
        }

        var plan = PlanFor(index, filters, request, exclude);
        if (plan.Impossible)
        {
            return 0;
        }

        var count = 0;
        for (var row = 0; row < index.Count; row++)
        {
            if (index.Matches(row, plan))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Turns a feed plus the caller's filters into one page of series ids.</summary>
    private static IReadOnlyList<long> SelectRows(
        VectorIndex index, BrowseFeed feed, DiscoverFeedRequest request, int offset, int limit,
        IReadOnlyCollection<long>? exclude)
    {
        if (ComposeFilters(feed, request) is not { } filters)
        {
            return [];
        }

        var sort = request.Sort;
        if (feed == BrowseFeed.TopRated)
        {
            sort = BrowseSort.Rating;
        }
        else if (feed == BrowseFeed.New)
        {
            sort = BrowseSort.Newest;
        }

        return OrderRows(index, PlanFor(index, filters, request, exclude), sort, offset, limit);
    }

    private static FilterPlan PlanFor(
        VectorIndex index, RecommendationFilters filters, DiscoverFeedRequest request, IReadOnlyCollection<long>? exclude)
    {
        var plan = index.Plan(filters) with { MinStartDay = ReleasedSince(request)?.DayNumber };
        return exclude is { Count: > 0 } ? plan with { Exclude = index.BuildRowMask(exclude.ToArray()) } : plan;
    }

    /// <summary>Ten years: past that a release window is no narrower than the catalogue.</summary>
    private const int MaxReleasedWithinMonths = 120;

    private static DateOnly? ReleasedSince(DiscoverFeedRequest request) =>
        request.ReleasedWithinMonths is int months and > 0
            ? DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-Math.Min(months, MaxReleasedWithinMonths))
            : null;

    /// <summary>
    /// The popularity rank a title needs for <see cref="BrowseSort.Rating"/> to trust its score,
    /// the same gate the dump's TopRated feed applies. Titles outside it still list, after the
    /// gated ones, so a one-vote 10/10 cannot lead the page.
    /// </summary>
    private const int RatingPopularityGate = 15000;

    /// <summary>
    /// The caller's filters with the rail's own constraint folded in, or null when the two cannot
    /// both hold (a manhwa rail narrowed to manga).
    /// </summary>
    private static RecommendationFilters? ComposeFilters(BrowseFeed feed, DiscoverFeedRequest request)
    {
        var filters = request.Filters ?? RecommendationFilters.None;

        if (feed == BrowseFeed.GenreSpotlight && !string.IsNullOrWhiteSpace(request.Genre))
        {
            filters = filters with { Genres = [.. filters.Genres ?? [], request.Genre] };
        }

        var railType = feed switch
        {
            BrowseFeed.PopularManhwa => "manhwa",
            BrowseFeed.PopularManhua => "manhua",
            _ => null,
        };

        if (railType is not null)
        {
            // Intersect rather than overwrite: the rail's own type is part of what was asked for,
            // and a user narrowing it further must not widen it back out.
            filters = filters with
            {
                Types = filters.Types is { Count: > 0 } chosen
                    ? chosen.Where(t => string.Equals(t, railType, StringComparison.OrdinalIgnoreCase)).ToList()
                    : [railType],
            };

            if (filters.Types.Count == 0)
            {
                return null;
            }
        }

        return filters;
    }

    /// <summary>Every row a plan allows, ordered, then paged.</summary>
    /// <param name="today">
    /// The day a release has to have reached to count as released, as a day number. Taken per
    /// query rather than when the index was built, since the index lives for hours.
    /// </param>
    internal static IReadOnlyList<long> OrderRows(
        VectorIndex index, FilterPlan plan, string sort, int offset, int limit, int? today = null)
    {
        if (plan.Impossible || limit <= 0)
        {
            return [];
        }

        // Unknown is stored as -1, which a plain ascending compare would rank as the most popular
        // series in the catalogue and the oldest title in it.
        int Rank(int row) => index.PopularityAt(row) == VectorIndex.Unknown
            ? int.MaxValue
            : index.PopularityAt(row);
        // An announced title the dump dates in the future has not been released, so it sorts with
        // the undated rows at the end rather than heading "newest".
        var cutoff = today ?? DateOnly.FromDateTime(DateTime.UtcNow).DayNumber;
        int? Released(int row) => index.StartDayAt(row) is var day && day != VectorIndex.Unknown && day <= cutoff
            ? day
            : null;
        bool Gated(int row) => Rank(row) < RatingPopularityGate;

        Comparison<int> order = sort switch
        {
            BrowseSort.Rating => (a, b) =>
            {
                var byGate = Gated(b).CompareTo(Gated(a));
                if (byGate != 0)
                {
                    return byGate;
                }

                var byRating = index.RatingAt(b).CompareTo(index.RatingAt(a));
                return byRating != 0 ? byRating : Rank(a).CompareTo(Rank(b));
            },
            BrowseSort.Newest => (a, b) =>
            {
                var byDate = (Released(b) ?? int.MinValue).CompareTo(Released(a) ?? int.MinValue);
                return byDate != 0 ? byDate : Rank(a).CompareTo(Rank(b));
            },
            BrowseSort.Oldest => (a, b) =>
            {
                var byDate = (Released(a) ?? int.MaxValue).CompareTo(Released(b) ?? int.MaxValue);
                return byDate != 0 ? byDate : Rank(a).CompareTo(Rank(b));
            },
            _ => (a, b) =>
            {
                var byPopularity = Rank(a).CompareTo(Rank(b));
                return byPopularity != 0 ? byPopularity : index.RatingAt(b).CompareTo(index.RatingAt(a));
            },
        };

        // Tie-break by ascending row so bounded pages and deep-page fallbacks agree across the cutoff.
        Comparison<int> totalOrder = (a, b) =>
        {
            var cmp = order(a, b);
            return cmp != 0 ? cmp : a.CompareTo(b);
        };

        // Keep only the top offset+limit rows in a bounded heap for normal pages so concurrent
        // browse requests avoid allocating catalogue-sized LOH lists and sorting every survivor.
        const int BoundedSelectionLimit = 4096;
        var needed = (long)offset + limit;
        if (needed <= BoundedSelectionLimit)
        {
            var cap = (int)Math.Min(needed, index.Count);
            if (cap == 0)
            {
                return [];
            }

            // Reversed comparer so the root of the PriorityQueue is the worst kept row.
            var worstFirst = Comparer<int>.Create((a, b) => totalOrder(b, a));
            var heap = new PriorityQueue<int, int>(cap, worstFirst);
            for (var row = 0; row < index.Count; row++)
            {
                if (!index.Matches(row, plan))
                {
                    continue;
                }

                if (heap.Count < cap)
                {
                    heap.Enqueue(row, row);
                }
                else if (heap.TryPeek(out var worst, out _) && worstFirst.Compare(row, worst) > 0)
                {
                    heap.DequeueEnqueue(row, row);
                }
            }

            if (heap.Count <= offset)
            {
                return [];
            }

            var top = new int[heap.Count];
            for (var i = top.Length - 1; i >= 0; i--)
            {
                top[i] = heap.Dequeue();
            }

            var take = Math.Min(limit, top.Length - offset);
            var ids = new List<long>(take);
            for (var i = offset; i < offset + take; i++)
            {
                ids.Add(index.IdAt(top[i]));
            }

            return ids;
        }

        var rows = new List<int>(Math.Min(index.Count, 8192));
        for (var row = 0; row < index.Count; row++)
        {
            if (index.Matches(row, plan))
            {
                rows.Add(row);
            }
        }

        rows.Sort(totalOrder);
        return rows.Skip(offset).Take(limit).Select(index.IdAt).ToList();
    }

    /// <summary>
    /// Free-text search over the catalogue. Prefers the semantic engine (query embedding fused
    /// with the title index); falls back to plain title search, with the filters still applied,
    /// when the embedding index isn't built or the query model can't load, so the box is never
    /// dead. The response says which one answered.
    /// </summary>
    public async Task<DiscoverSearchResponse> SearchAsync(
        DiscoverSearchRequest request, CancellationToken ct = default)
    {
        await EnsureAvailableAsync(ct);

        var query = request.Query?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return new DiscoverSearchResponse("semantic", []);
        }

        if (query.Length > MaxQueryLength)
        {
            query = query[..MaxQueryLength].TrimEnd();
        }

        // The semantic searcher clamps its own limit; the title index would take this straight into
        // SQL, so one request could pull the whole catalogue through memory and JSON.
        var limit = Math.Clamp(request.Limit, 1, MaxSearchLimit);

        // The title index honours only the content-rating ceiling, so a query that narrows further
        // waits for the semantic engine to warm rather than answering with titles the filters
        // exclude. Only while the model can load, though: waiting on one that can't answers nothing.
        var narrowed = Narrows(request.Filters);
        if (!request.WantsTitleOnly &&
            ((narrowed && searcher.IsAvailable() && searcher.CanEmbed())
                || await searcher.IsReadyWithinAsync(QuickReloadWait, ct)))
        {
            SemanticSearchOutcome outcome;
            if (descriptiveSearcher is not null)
            {
                var found = await descriptiveSearcher.SearchAnyAsync(query, request.Filters, limit, request.Refine, ct);
                if (found is { Named: false, Items.Count: > 0 })
                {
                    return new DiscoverSearchResponse(
                        DiscoverSearchRequest.DescribeMode,
                        found.Items,
                        Tropes: found.Tropes,
                        ExcludedTerms: found.ExcludedTerms,
                        CanRefine: found.CanRefine);
                }

                outcome = new SemanticSearchOutcome(found.Items, found.CorrectedQuery, found.Credits) { Unavailable = found.Unavailable };
            }
            else
            {
                outcome = await searcher.SearchAsync(query, request.Filters, limit, ct);
            }

            if (outcome.Items.Count > 0)
            {
                return new DiscoverSearchResponse(
                    "semantic", outcome.Items, outcome.CorrectedQuery, outcome.Credits);
            }

            // A resolved credit that matched nothing is a real answer ("no such author", or nobody
            // whose work fits the filters), not a reason to go looking for title hits that would
            // ignore the credit entirely.
            if (!outcome.Unavailable && (request.Filters is not null || outcome.Credits.Count > 0))
            {
                return new DiscoverSearchResponse("semantic", [], null, outcome.Credits);
            }
        }

        logger.LogDebug("Answering a Discover query from the title index");
        // store.SearchAsync takes a single ceiling rather than a list; recover it from the already
        // ceiling-resolved Filters.ContentRatings (Allowed/Clamp always produce a prefix of
        // ContentRating.All, so its highest member is the ceiling) so this fallback stays in step
        // with the semantic path it stands in for instead of using a different rule.
        //
        // An empty list is a ceiling that admits nothing, not an absent one, and a missing or
        // unreadable list falls back to Safe: this fallback must not be the one path that fails open.
        if (request.Filters?.ContentRatings is { Count: 0 })
        {
            return new DiscoverSearchResponse("title", []);
        }

        var maxAllowed = request.Filters?.ContentRatings is { Count: > 0 } allowedRatings
            ? ContentRating.All.LastOrDefault(allowedRatings.Contains) ?? ContentRating.Safe
            : ContentRating.Safe;
        // Filters are applied after the title index answers, so a narrowed query reads deeper first.
        var titleHits = await store.SearchWithCorrectionAsync(
            query, maxAllowed, limit: narrowed ? MaxSearchLimit : limit, ct: ct);
        var items = await WithinFiltersAsync(titleHits.Items, request.Filters, ct);
        return new DiscoverSearchResponse(
            "title",
            items.Take(limit).Select(ToRecommendation).ToList(),
            titleHits.CorrectedQuery,
            titleHits.Credits);
    }

    private static bool Narrows(RecommendationFilters? f) =>
        f is not null && (
            f.YearMin is not null || f.YearMax is not null || f.MinRating is not null ||
            f.MinChapters is not null || f.MaxChapters is not null ||
            f.Types is { Count: > 0 } || f.Statuses is { Count: > 0 } || f.Genres is { Count: > 0 } ||
            f.Tags is { Count: > 0 } || f.Rules is { Count: > 0 } || f.Hidden is { Count: > 0 } ||
            f.Credits is { Count: > 0 } || f.CreditIds is not null);

    /// <summary>
    /// The caller's filters applied to title hits: the title index honours only the content-rating
    /// ceiling. The vector index tests every filter on the rows it holds; for the rest the dump tests
    /// what SQL can and tags are matched by name. A hit neither can vouch for is dropped.
    /// </summary>
    private async Task<IReadOnlyList<MetadataSearchResult>> WithinFiltersAsync(
        IReadOnlyList<MetadataSearchResult> hits, RecommendationFilters? filters, CancellationToken ct)
    {
        if (filters is null || !Narrows(filters) || hits.Count == 0)
        {
            return hits;
        }

        var ids = hits
            .Select(h => long.TryParse(h.ProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .ToList();

        var index = await vectorIndex.GetAsync(ct);
        var plan = index?.Plan(filters);
        var unindexed = ids.Where(id => id > 0 && (index is null || !index.TryGetRow(id, out _))).ToList();
        IReadOnlyDictionary<long, MangaBakaProfileRow>? rows = null;
        if (unindexed.Count > 0)
        {
            var passing = await store.FilterIdsAsync(unindexed, filters, ct);
            if (passing.Count > 0)
            {
                rows = await store.GetProfileRowsAsync(passing.ToList(), ct);
            }
        }

        return hits
            .Where((_, i) => index is not null && index.TryGetRow(ids[i], out var row)
                ? index.Matches(row, plan!)
                : rows is not null && rows.TryGetValue(ids[i], out var profile) && MatchesByName(filters, profile))
            .ToList();
    }

    internal static bool MatchesByName(RecommendationFilters filters, MangaBakaProfileRow row)
    {
        var tags = row.Tags.Select(t => t.Name).ToList();
        return filters.MatchesNames(row.Genres, tags) &&
               (filters.Tags ?? []).All(wanted => tags.Contains(wanted, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Shapes a title-index hit like a semantic one so the UI renders one card type.</summary>
    private static MangaBakaRecommendation ToRecommendation(MetadataSearchResult hit) =>
        new(hit.ProviderId, hit.Title, hit.CoverUrl, hit.Year, hit.Description,
            hit.Status, null, hit.TotalChapters, [], [], false, null, null) { Type = hit.Type };

    private async Task EnsureAvailableAsync(CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            throw new LocalCatalogueUnavailableException("error.recommendation.discoverNeedsLocalDb");
        }
    }
}
