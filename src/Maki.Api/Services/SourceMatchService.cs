using System.Text.RegularExpressions;
using System.Threading.Channels;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Scrobbling;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>Where one source has got to while <see cref="SourceMatchService"/> works through them.</summary>
public enum SourceMatchState
{
    /// <summary>Queued or in flight. Every source in the run reports this before anything else.</summary>
    Searching,

    /// <summary>A result was accepted. The mapping row itself is not written until the run ends.</summary>
    Matched,

    /// <summary>The source answered and nothing it had was accepted. Reported when that source settles.</summary>
    NoMatch,

    /// <summary>
    /// The search itself failed (site or Suwayomi down, a challenge, a timeout), so whether the source
    /// carries the series is unknown. Kept apart from <see cref="NoMatch"/> so the card does not
    /// report an outage as "not on this site".
    /// </summary>
    Failed
}

/// <summary>
/// One progress line from a source-matching run, for a caller that wants to show the sources
/// resolving one at a time rather than waiting for the whole run.
/// </summary>
public readonly record struct SourceMatchStep(string SourceName, SourceMatchState State);

/// <summary>A source that carries a series, as <see cref="SourceMatchService.FindCandidatesAsync"/> finds it.</summary>
/// <param name="Priority">The source's slot in the effective priority order, lower first.</param>
public sealed record SourceCandidate(ISource Source, string SourceSeriesId, string? LanguageFilter, int Priority = 0);

/// <summary>
/// Tries to link a freshly added series to site sources by title search.
/// Only creates a mapping automatically when a search result's title similarity
/// (see <see cref="ScrobbleMatching"/>) reaches <see cref="MatchThreshold"/>;
/// anything fuzzier is left for the user to pick in the UI.
/// <para>
/// Before that, results are checked against the cross-site tracker ids we hold for the series (see
/// <see cref="SourceExternalIds"/>). Titles cannot separate two works that are named almost the same,
/// so where a source publishes the ids as well, identity is used instead: an agreeing id accepts a
/// result no matter how its title scores, and a result whose ids all disagree is thrown out before
/// the title pass ever sees it.
/// </para>
/// </summary>
public partial class SourceMatchService(
    MakiDbContext db,
    SourceRegistry sourceRegistry,
    Maki.Core.Configuration.IAppSettings settings,
    SourceAvailability sourceAvailability,
    SourceExternalIdCache externalIdCache,
    SourceMatchSearchCache searchCache,
    RivalTitleProvider rivalTitles,
    ILogger<SourceMatchService> logger,
    DownloadQueueService? queue = null)
{
    /// <summary>
    /// Lower than <see cref="ScrobbleMatching.MatchThreshold"/>: source search results
    /// legitimately include subtitle variants ("Hajime no Ippo" vs "...: Fighting Spirit!"),
    /// which score well below the scrobbling threshold meant for zero-review auto-accept.
    /// </summary>
    private const double MatchThreshold = 0.6;

    /// <summary>
    /// The lowest title similarity at which the best leftover result is offered as "Is this it?".
    /// The score alone is not enough: "Blue Lock" scores 0.60 against "Blue Period" and "Tokyo Ghoul"
    /// 0.54 against "Tokyo Revengers", so a suggestion must also pass <see cref="SharesItsWords"/>.
    /// </summary>
    internal const double NearMissFloor = 0.4;

    /// <summary>
    /// How alike two words must be to count as one word spelt two ways ("Kyojin"/"Kyoujin" 0.92,
    /// "Ippo"/"Ipo" 0.86), while "Chainsaw"/"Chain" (0.77) and "Days"/"Desu" (0.5) stay apart.
    /// </summary>
    private const double NearMissWordSimilarity = 0.8;

    /// <summary>Words that say nothing about which work a title names, in English and romaji.</summary>
    private static readonly HashSet<string> FillerWords =
    [
        "the", "a", "an", "of", "and", "to", "in", "on", "at", "for", "with", "is", "my", "x",
        "no", "wa", "ga", "wo", "o", "ni", "de", "mo", "na", "e",
    ];

    private const int NearMissDescriptionLength = 280;

    /// <summary>
    /// How many candidates are worth a cross-id lookup on a source that charges a page fetch for one.
    /// Search returns up to twenty hits and matching runs per source per series, so looking every hit
    /// up would turn adding one series into a burst of scrapes through that source's shared rate
    /// limiter. The lookups go to the best-scoring titles first, which is where the twin that fuzzy
    /// matching gets wrong actually sits. Sources whose search response already carries the ids are
    /// not subject to this — those are free, and every result is checked.
    /// </summary>
    private const int MaxExternalIdLookups = 3;

    /// <summary>
    /// How many sources are searched at once. Each has its own host and its own rate limiter, so
    /// this is not a politeness budget — searching them one at a time was costing the sum of every
    /// site's latency for no budget reason. It is a ceiling on how many scrapes, FlareSolverr solves
    /// and browser pages are in flight for one series at once, which is what keeps a match from
    /// starving the download workers that share those same singletons.
    /// </summary>
    private const int MaxParallelSources = 6;

    [GeneratedRegex(@"[^a-z0-9]")]
    private static partial Regex NonAlphanumeric();

    public static string Normalize(string title) =>
        NonAlphanumeric().Replace(title.ToLowerInvariant(), string.Empty);

    /// <summary>
    /// series.OriginalTitle, unless it's just a generic franchise banner (a proper
    /// prefix of Title, e.g. "NARUTO" as the original title of "Naruto: The Seventh
    /// Hokage and the Scarlet Spring") - that's too generic to disambiguate and can
    /// exactly equal an unrelated sibling/parent series' title in search results.
    /// </summary>
    private static string? DisambiguatingOriginalTitle(Series series)
    {
        if (string.IsNullOrWhiteSpace(series.OriginalTitle))
        {
            return null;
        }

        // Unicode-aware, unlike Normalize: a native-script title would otherwise normalize to
        // nothing, and the empty string is a prefix of every title.
        var normalizedOriginal = Compact(series.OriginalTitle);
        var normalizedTitle = Compact(series.Title);
        var isGenericPrefix = normalizedOriginal.Length > 0
            && normalizedOriginal.Length < normalizedTitle.Length
            && normalizedTitle.StartsWith(normalizedOriginal, StringComparison.Ordinal);

        return isGenericPrefix ? null : series.OriginalTitle;
    }

    private static string Compact(string title) => ScrobbleMatching.NormalizeTitle(title).Replace(" ", string.Empty);

    /// <summary>
    /// Sources named in the "sources.priorityorder" CSV setting, in that order, followed by any
    /// remaining registered sources in registration order. Unknown names in the setting are ignored.
    /// Never set means <see cref="SourceQualityBaseline.DefaultPriorityOrder"/>, so an instance that
    /// saved its own order keeps it.
    /// </summary>
    public static List<ISource> OrderSources(IReadOnlyCollection<ISource> all, string? priorityCsv)
    {
        var preferred = (string.IsNullOrWhiteSpace(priorityCsv) ? SourceQualityBaseline.DefaultPriorityOrder : priorityCsv)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => all.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            .Where(s => s is not null)
            .Cast<ISource>()
            .ToList();

        return preferred.Concat(all.Where(s => !preferred.Contains(s))).ToList();
    }

    /// <summary>
    /// The cross-site tracker ids we hold for a series, from the columns MangaBaka fills.
    /// </summary>
    internal static Dictionary<string, string> ExternalIdsOf(Series series) =>
        SourceExternalIds.From(
            (ExternalIdService.MangaBaka, series.MangaBakaId?.ToString()),
            (ExternalIdService.Mal, series.MalId?.ToString()),
            (ExternalIdService.AniList, series.AniListId?.ToString()),
            (ExternalIdService.Kitsu, series.KitsuId?.ToString()),
            (ExternalIdService.MangaUpdates, series.MangaUpdatesId),
            (ExternalIdService.MangaDex, series.MangaDexUuid));

    /// <summary>
    /// Everything the searches need about the series, copied out of the tracked entity before the
    /// fan-out starts. Sources are searched in parallel and an EF entity is not thread-safe, so no
    /// task is given the <see cref="Series"/> itself.
    /// </summary>
    /// <param name="Rivals">Titles of related works a result could be naming instead (<see cref="RivalTitleProvider"/>).</param>
    internal sealed record MatchTarget(
        string Title,
        string? OriginalTitle,
        IReadOnlyDictionary<string, string> ExternalIds,
        IReadOnlyList<string> Authors,
        IReadOnlyList<LocalizedTitle> AltTitles,
        IReadOnlyList<string> Rivals)
    {
        private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> NoDismissals =
            new Dictionary<string, IReadOnlySet<string>>();

        /// <summary>Near-miss candidates the user turned down, by source name, so they are not offered again.</summary>
        public IReadOnlyDictionary<string, IReadOnlySet<string>> Dismissed { get; init; } = NoDismissals;

        /// <summary>
        /// Entries the user unlinked (<see cref="SourceMappingRejection"/>), by source name, as canonical
        /// ids. Never matched, suggested or seeded again.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlySet<string>> Rejected { get; init; } = NoDismissals;

        public bool IsRejected(ISource source, string sourceSeriesId) =>
            IsRejectedIn(Rejected, source, sourceSeriesId);

        public static MatchTarget For(Series series, IReadOnlyList<string> rivals) =>
            new(series.Title, DisambiguatingOriginalTitle(series), ExternalIdsOf(series),
                [.. AuthorNames(series.AuthorStory).Concat(AuthorNames(series.AuthorArt)).Distinct()],
                [.. series.AltTitles], rivals);

        public bool SameAs(MatchTarget other) =>
            Title == other.Title &&
            OriginalTitle == other.OriginalTitle &&
            AltTitles.SequenceEqual(other.AltTitles) &&
            Authors.SequenceEqual(other.Authors) &&
            Rivals.ToHashSet(StringComparer.Ordinal).SetEquals(other.Rivals) &&
            ExternalIds.Count == other.ExternalIds.Count &&
            ExternalIds.All(pair => other.ExternalIds.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    internal static bool IsRejectedIn(
        IReadOnlyDictionary<string, IReadOnlySet<string>> rejected, ISource source, string sourceSeriesId) =>
        rejected.TryGetValue(source.Name, out var ids) && ids.Contains(source.CanonicalSeriesId(sourceSeriesId));

    /// <summary>The series' unlinked entries by source name, as canonical ids.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> RejectionsAsync(int seriesId, CancellationToken ct) =>
        (await db.SourceMappingRejections
            .Where(r => r.SeriesId == seriesId)
            .Select(r => new { r.SourceName, r.SourceSeriesId })
            .ToListAsync(ct))
        .GroupBy(r => r.SourceName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(
            g => g.Key,
            g => (IReadOnlySet<string>)g
                .Select(r => sourceRegistry.Find(r.SourceName)?.CanonicalSeriesId(r.SourceSeriesId) ?? r.SourceSeriesId)
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);

    // Read before the fan-out, on the caller's thread: the searches run in parallel and may not
    // touch the DbContext.
    private Task<IReadOnlyList<string>> RivalTitlesAsync(Series series, CancellationToken ct) =>
        rivalTitles.ForAsync(db, series,
            ReleaseTitleMatcher.Titles(series.Title, series.OriginalTitle, series.AltTitles), ct);

    /// <summary>
    /// Reads the search results' tracker ids and returns the one that is provably the same work,
    /// plus the ids of the ones that are provably not.
    /// </summary>
    /// <remarks>
    /// Costs nothing when the series carries no ids of its own (a title added before the metadata
    /// refresh filled them, or one MangaBaka has no cross-references for) — there is nothing to
    /// compare against, so no lookup is made.
    /// </remarks>
    private async Task<CrossIdVerdict> CrossIdPassAsync(
        ISource source, MatchTarget target, IReadOnlyList<SourceSeriesResult> results, CancellationToken ct)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var doubtful = new HashSet<string>(StringComparer.Ordinal);
        var ours = target.ExternalIds;
        void Reject(SourceSeriesResult result, IReadOnlyDictionary<string, string>? ids)
        {
            rejected.Add(result.SourceSeriesId);
            if (SourceExternalIds.SharesOneServiceAtMost(ours, ids))
            {
                doubtful.Add(result.SourceSeriesId);
            }
        }

        if (ours.Count == 0 || results.Count == 0)
        {
            return new CrossIdVerdict(null, null, rejected, doubtful);
        }

        // Results whose ids arrived with the search itself. No request to make, so every one is read.
        foreach (var result in results)
        {
            switch (SourceExternalIds.Compare(ours, result.ExternalIds))
            {
                case ExternalIdVerdict.Match:
                    return new CrossIdVerdict(result, result.ExternalIds, rejected, doubtful);
                case ExternalIdVerdict.Mismatch:
                    Reject(result, result.ExternalIds);
                    break;
            }
        }

        // Anything the inline ids settled is already out (a match returned, a mismatch is in the set).
        // Carrying *some* ids is not a reason to skip the lookup: a source can publish one set with
        // its search results and a different one on the series page, and Atsumaru does exactly that.
        // A source with no lookup to make answers the default instantly and costs nothing.
        var lookups = results
            .Where(r => !rejected.Contains(r.SourceSeriesId))
            .OrderByDescending(r => TitleScore(target, r.Title))
            .Take(MaxExternalIdLookups)
            .ToList();

        foreach (var result in lookups)
        {
            IReadOnlyDictionary<string, string>? theirs;
            try
            {
                theirs = await externalIdCache.GetAsync(source, result.SourceSeriesId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !RateLimitDetector.IsRateLimit(ex, out _))
            {
                // One candidate's page failing says nothing about the others and nothing about the
                // title pass, which can still match. Swallowing it here rather than letting it reach
                // the caller's catch is what keeps a single bad page from skipping the whole source.
                // A 429 is the exception: it goes to SearchOneAsync, which puts the source in its
                // cooldown, since asking for the next candidate's page is what gets an address banned.
                logger.LogDebug(ex, "Cross-id lookup failed on {Source} for {SourceId}",
                    source.Name, result.SourceSeriesId);
                continue;
            }

            switch (SourceExternalIds.Compare(ours, theirs))
            {
                case ExternalIdVerdict.Match:
                    return new CrossIdVerdict(
                        result, SourceExternalIds.Merge(result.ExternalIds, theirs), rejected, doubtful);
                case ExternalIdVerdict.Mismatch:
                    logger.LogDebug(
                        "Ruled out {Source} result '{Result}' for {Title}: cross-site ids disagree",
                        source.Name, result.Title, target.Title);
                    Reject(result, theirs);
                    break;
            }
        }

        return new CrossIdVerdict(null, null, rejected, doubtful);
    }

    /// <summary>
    /// What the cross-id pass decided for one source: the result proven to be the same work (with
    /// every id we saw for it), and the results proven not to be. <c>Doubtful</c> are the rejected ones a
    /// single disagreeing id ruled out.
    /// </summary>
    private sealed record CrossIdVerdict(
        SourceSeriesResult? Confirmed,
        IReadOnlyDictionary<string, string>? ConfirmedIds,
        HashSet<string> Rejected,
        HashSet<string> Doubtful);

    /// <summary>
    /// Each credited name, reduced to its words in sorted order so "Fujimoto Tatsuki" and
    /// "Tatsuki Fujimoto" compare equal. MangaBaka joins several names with commas; WEBTOON joins
    /// writer and artist with a slash.
    /// </summary>
    internal static IEnumerable<string> AuthorNames(string? credits) =>
        (credits ?? "")
            .Split([',', '/', '&', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => string.Join(' ', AuthorWord().Matches(name.ToLowerInvariant())
                .Select(m => m.Value)
                .Order(StringComparer.Ordinal)))
            .Where(name => name.Length > 0);

    internal static bool AuthorsAgree(IReadOnlyList<string> ours, string? theirs) =>
        ours.Count > 0 && AuthorNames(theirs).Any(ours.Contains);

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex AuthorWord();

    /// <summary>
    /// How close a result's title is to the series, used only to decide which candidates are worth
    /// spending a lookup on. There is no floor: a result scoring near zero is exactly the case
    /// cross-ids exist to rescue, so the score orders the queue rather than filtering it.
    /// </summary>
    private static double TitleScore(MatchTarget target, string candidateTitle)
    {
        var score = ScrobbleMatching.TitleSimilarity(target.Title, candidateTitle);
        return target.OriginalTitle is null
            ? score
            : Math.Max(score, ScrobbleMatching.TitleSimilarity(target.OriginalTitle, candidateTitle));
    }

    /// <summary>
    /// Maps the sources that nothing matched, using ids a confirmed match already handed us.
    /// </summary>
    /// <remarks>
    /// Some sites link their entries to other sites we download from — MangaFire names the MangaDex
    /// title, Atsumaru's search index names the WeebCentral entry — so once one source is confirmed,
    /// its neighbours' series ids are simply known. That is strictly better than searching for them:
    /// no title is involved, so the failure mode fuzzy matching has (a near-identical title on the
    /// wrong work) cannot happen, and a source whose search is weak or whose entry is titled in
    /// another language gets mapped anyway.
    /// <para>
    /// It runs after the search loop rather than during it, so a source always gets to find its own
    /// entry first: its own result is canonical (WeebCentral's own ids carry the slug, the borrowed
    /// one is the bare ULID), and doing it the other way round would need the loop's "already mapped"
    /// check to see rows that have not been saved yet.
    /// </para>
    /// <para>
    /// Deliberately does not write the id back to the Series columns. <c>SeriesIdentity.For</c> ranks
    /// MangaDex above AniList/MAL, so filling <c>MangaDexUuid</c> changes the key the stats history is
    /// written under; only <c>ChapterSyncService</c> fills it, and it moves the history in the same save.
    /// </para>
    /// </remarks>
    private async Task<List<SourceMapping>> SeedFromCrossRefsAsync(
        Series series,
        List<ISource> orderedSources,
        IReadOnlyCollection<string> disabledSources,
        List<string> alreadyMapped,
        IReadOnlyDictionary<string, string> crossRefs,
        SourceLanguagePreference languages,
        IReadOnlyDictionary<string, IReadOnlySet<string>> rejected,
        MatchScope scope,
        Func<int, int> priorityFor,
        CancellationToken ct)
    {
        var seeded = new List<SourceMapping>();
        if (crossRefs.Count == 0)
        {
            return seeded;
        }

        foreach (var (source, priority) in orderedSources.Select((s, i) => (s, i + 1)))
        {
            if (!ExternalIdService.SourceSeriesIdServices.Contains(source.Name) ||
                !crossRefs.TryGetValue(source.Name, out var sourceSeriesId) ||
                alreadyMapped.Contains(source.Name) ||
                disabledSources.Contains(source.Name, StringComparer.OrdinalIgnoreCase) ||
                // A run limited to some sources contacts nothing else, this request included.
                !scope.Allows(source.Name) ||
                IsRejectedIn(rejected, source, sourceSeriesId))
            {
                continue;
            }

            // The source may have entered its cooldown during its own search in this run.
            if (queue?.CooldownRemaining(source.Name) > TimeSpan.Zero)
            {
                continue;
            }

            if (await db.SourceMappings.AnyAsync(m => m.SeriesId == series.Id && m.SourceName == source.Name, ct))
            {
                continue;
            }

            try
            {
                // One call, which both proves the id still resolves — sites delete entries, and a
                // dead mapping would only surface later as a failed chapter sync — and gives the
                // canonical series URL, which there is no other way to build from an id here.
                var detail = await source.GetSeriesAsync(sourceSeriesId, ct);
                if (IsRejectedIn(rejected, source, detail.SourceSeriesId))
                {
                    continue;
                }

                var mapping = new SourceMapping
                {
                    SeriesId = series.Id,
                    SourceName = source.Name,
                    SourceSeriesId = detail.SourceSeriesId,
                    Url = detail.Url,
                    LanguageFilter = SourceLanguagePreference.SeedFilter(source, languages),
                    Priority = priorityFor(priority),
                    Enabled = true,
                    Origin = SourceMappingOrigin.CrossId,
                    DiscoveredAt = scope.Discovery ? DateTime.UtcNow : null,
                    ListingRetryAt = scope.Discovery ? DateTime.UtcNow + FirstListingGrace : null
                };
                db.SourceMappings.Add(mapping);
                seeded.Add(mapping);
                logger.LogInformation(
                    "Linked {Title} to {Source} ({SourceId}) from another source's cross-reference",
                    series.Title, source.Name, detail.SourceSeriesId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
                {
                    queue?.EnterRateLimitCooldown(source.Name, retryAfter);
                }

                logger.LogDebug(ex, "Cross-reference to {Source} ({SourceId}) did not resolve for {Title}",
                    source.Name, sourceSeriesId, series.Title);
            }
        }

        return seeded;
    }

    /// <summary>
    /// When a discovered mapping's first listing counts as missed if it has not happened: the
    /// discovery run lists it straight away, so this only matters when the process stopped in between.
    /// </summary>
    internal static readonly TimeSpan FirstListingGrace = TimeSpan.FromHours(1);

    /// <summary>What a matching run may touch beyond the default of every unmapped source.</summary>
    internal sealed record MatchScope
    {
        private static readonly IReadOnlySet<string> None = new HashSet<string>();

        public static readonly MatchScope Everything = new();

        /// <summary>
        /// The only sources the run contacts, cross-reference seeding included; null for every source.
        /// </summary>
        public IReadOnlySet<string>? Only { get; init; }

        /// <summary>Sources searched by the main title alone, without the alt and native fallbacks.</summary>
        public IReadOnlySet<string> MainTitleOnly { get; init; } = None;

        /// <summary>
        /// A source discovery run: new mappings go after the series' existing ones and carry
        /// <see cref="SourceMapping.DiscoveredAt"/>, and Suwayomi sources are searched one at a time.
        /// </summary>
        public bool Discovery { get; init; }

        /// <summary>How many sources are searched at once.</summary>
        public int MaxParallel { get; init; } = MaxParallelSources;

        public bool Allows(string sourceName) => Only is null || Only.Contains(sourceName);
    }

    /// <summary>What a matching run linked: source names in priority order and the new rows, saved.</summary>
    internal sealed record MatchRun(List<string> Mapped, List<SourceMapping> Added, IReadOnlyList<SourceOutcome> Outcomes)
    {
        /// <summary>Sources whose search reached the site and failed (not the ones skipped).</summary>
        public IEnumerable<string> Failed => Outcomes.Where(o => o.Failed && !o.Skipped).Select(o => o.Source.Name);

        /// <summary>Sources that answered, with or without a match.</summary>
        public IEnumerable<string> Answered => Outcomes.Where(o => !o.Failed).Select(o => o.Source.Name);
    }

    /// <summary>What one source's search came back with. Carries no DbContext state on purpose.</summary>
    internal sealed record SourceOutcome(
        ISource Source,
        int Priority,
        SourceSeriesResult? Match,
        SourceMappingOrigin Origin,
        IReadOnlyDictionary<string, string>? ConfirmedIds,
        bool Failed = false,
        SourceSeriesResult? NearMiss = null,
        double NearMissScore = 0)
    {
        /// <summary>
        /// Not asked at all (the source was cooling down after a 429). Also <see cref="Failed"/>, so the
        /// near miss stays, but it records no search and spends nothing.
        /// </summary>
        public bool Skipped { get; init; }

        /// <summary>Searched by the main title alone, so a miss says nothing about the alt titles.</summary>
        public bool Partial { get; init; }
    }

    /// <summary>
    /// Searches one source and decides what it matched, touching nothing shared. Never throws: a
    /// site being down says nothing about the other twelve, and letting the exception out would
    /// cancel the whole fan-out rather than the one source that failed.
    /// </summary>
    private async Task<SourceOutcome> SearchOneAsync(
        ISource source,
        int priority,
        MatchTarget target,
        SourceLanguagePreference languages,
        IProgress<SourceMatchStep>? progress,
        bool mainTitleOnly,
        CancellationToken ct)
    {
        var nothing = new SourceOutcome(source, priority, null, SourceMappingOrigin.TitleSearch, null)
        {
            Partial = mainTitleOnly
        };

        // A source cooling down after a 429 is not searched; asking again is what gets an address banned. It reads
        // as failed, which keeps its near misses as they were.
        if (queue?.CooldownRemaining(source.Name) > TimeSpan.Zero)
        {
            progress?.Report(new SourceMatchStep(source.Name, SourceMatchState.Failed));
            return nothing with { Failed = true, Skipped = true };
        }

        try
        {
            // An edition in a language nobody enabled would list chapters that never merge with the
            // rest: the French WEBTOON "The Infinite Mage" duplicated every English chapter. An entry
            // the user unlinked is gone before either pass, so it can neither match nor be suggested.
            var results = Usable(await source.SearchAsync(target.Title, ct), languages, source, target);
            var namedRivals = new Dictionary<string, string?>(StringComparer.Ordinal);
            var outcome = (await JudgeAsync(source, priority, target, results, namedRivals, ct)) with
            {
                Partial = mainTitleOnly
            };

            // A source with no English in it often has no use for the English title. Its own
            // spelling of the work is only tried once that has found nothing, so a source the
            // English title already finds costs no extra request. A discovery re-check skips this
            // on most rounds (MatchScope.MainTitleOnly); every third one runs it.
            if (outcome.Match is null && !mainTitleOnly)
            {
                foreach (var term in NativeSearchTerms(source, target))
                {
                    try
                    {
                        var more = Usable(await source.SearchAsync(term, ct), languages, source, target);
                        results = [.. results.Concat(more.Where(m =>
                            !results.Any(r => r.SourceSeriesId == m.SourceSeriesId)))];
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !RateLimitDetector.IsRateLimit(ex, out _))
                    {
                        logger.LogDebug(ex, "Search for {Term} on {Source} failed", term, source.Name);
                        continue;
                    }

                    outcome = await JudgeAsync(source, priority, target, results, namedRivals, ct);
                    if (outcome.Match is not null)
                    {
                        break;
                    }
                }
            }

            progress?.Report(new SourceMatchStep(
                source.Name, outcome.Match is null ? SourceMatchState.NoMatch : SourceMatchState.Matched));
            return outcome;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && RateLimitDetector.IsRateLimit(ex, out var retryAfter))
            {
                // The same cooldown a download or sync enters, so neither walks into the 429 next.
                queue?.EnterRateLimitCooldown(source.Name, retryAfter);
            }

            logger.LogWarning(ex, "Source search failed on {Source} for {Title}", source.Name, target.Title);
            progress?.Report(new SourceMatchStep(source.Name, SourceMatchState.Failed));
            // A search cut short by shutdown says nothing about the site, so it records nothing.
            return nothing with { Failed = true, Skipped = ct.IsCancellationRequested };
        }
    }

    private static List<SourceSeriesResult> Wanted(
        IReadOnlyList<SourceSeriesResult> results, SourceLanguagePreference languages) =>
        [.. results.Where(r => languages.Wants(r.Language))];

    private static List<SourceSeriesResult> Usable(
        IReadOnlyList<SourceSeriesResult> results, SourceLanguagePreference languages, ISource source, MatchTarget target) =>
        [.. Wanted(results, languages).Where(r => !target.IsRejected(source, r.SourceSeriesId))];

    private async Task<SourceOutcome> JudgeAsync(
        ISource source, int priority, MatchTarget target, IReadOnlyList<SourceSeriesResult> results,
        Dictionary<string, string?> namedRivals, CancellationToken ct)
    {
        var verdict = await CrossIdPassAsync(source, target, results, ct);

        if (verdict.Confirmed is not null)
        {
            return new SourceOutcome(
                source, priority, verdict.Confirmed, SourceMappingOrigin.CrossId, verdict.ConfirmedIds);
        }

        // A result the cross-id pass ruled out is a different work, whatever its title
        // scores, which is the whole reason to run that pass before this one. A user-made
        // comic needs its credited author to agree as well: "Look Back" on WEBTOON CANVAS is
        // somebody's office drama, not Fujimoto's one-shot, and the titles are identical.
        var usable = results
            .Where(r => !verdict.Rejected.Contains(r.SourceSeriesId))
            .Where(r => !r.UserGenerated || AuthorsAgree(target.Authors, r.Author))
            .ToList();

        // Dropped before the pick, so a weaker result naming the series itself can still win.
        string[] queries = [target.Title, .. NativeTitles(source, target)];
        var candidates = new List<ScrobbleCandidate>();
        foreach (var result in usable)
        {
            if (!namedRivals.TryGetValue(result.SourceSeriesId, out var rival))
            {
                rival = NamesRival(queries, target.Rivals, result.Title);
                namedRivals[result.SourceSeriesId] = rival;
                if (rival is not null)
                {
                    logger.LogInformation(
                        "Skipping {Source} result {Title} ({Id}): it names related work {Rival} better than the series",
                        source.Name, result.Title, result.SourceSeriesId, rival);
                }
            }

            if (rival is not null)
            {
                continue;
            }

            candidates.Add(new ScrobbleCandidate(result.SourceSeriesId, result.Title, [], result.Url));
        }

        var best = ScrobbleMatching.BestCandidate(queries, candidates, MatchThreshold);
        if (best is not null)
        {
            return new SourceOutcome(
                source, priority, usable.First(r => r.SourceSeriesId == best.Id),
                SourceMappingOrigin.TitleSearch, null);
        }

        string[] allTitles =
        [
            .. new[] { target.Title, target.OriginalTitle }.Concat(target.AltTitles.Select(t => t.Title))
                .OfType<string>().Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        if (candidates.FirstOrDefault(c => JoinsTwoOfItsTitles(allTitles, c.Title)) is { } joined)
        {
            return new SourceOutcome(
                source, priority, usable.First(r => r.SourceSeriesId == joined.Id),
                SourceMappingOrigin.TitleSearch, null);
        }

        var turnedDown = target.Dismissed.GetValueOrDefault(source.Name);
        var near = candidates
            .Where(c => turnedDown?.Contains(c.Id) != true)
            .Select(c => (Candidate: c, Score: queries
                .Where(q => SharesItsWords(q, c.Title))
                .Select(q => ScrobbleMatching.TitleSimilarity(q, c.Title))
                .DefaultIfEmpty(0)
                .Max()))
            .Where(x => x.Score >= NearMissFloor)
            .OrderByDescending(x => x.Score)
            .Cast<(ScrobbleCandidate Candidate, double Score)?>()
            .FirstOrDefault();

        // One id that disagrees keeps a result from being linked, but a site can carry a wrong link: Madokami's
        // Dandadan names another MangaUpdates entry. The very same title is worth asking about.
        var ourTitle = ScrobbleMatching.NormalizeTitle(target.Title);
        if (near is null && ourTitle.Length > 0 && results.FirstOrDefault(r =>
                verdict.Doubtful.Contains(r.SourceSeriesId) && !r.UserGenerated &&
                turnedDown?.Contains(r.SourceSeriesId) != true &&
                ScrobbleMatching.NormalizeTitle(r.Title) == ourTitle) is { } sameTitle)
        {
            return new SourceOutcome(source, priority, null, SourceMappingOrigin.TitleSearch, null,
                NearMiss: sameTitle, NearMissScore: 1);
        }

        return new SourceOutcome(source, priority, null, SourceMappingOrigin.TitleSearch, null,
            NearMiss: near is { } n ? usable.First(r => r.SourceSeriesId == n.Candidate.Id) : null,
            NearMissScore: near?.Score ?? 0);
    }

    /// <summary>
    /// Whether a result title is two of the series' own titles run together, split at a word
    /// boundary. MangaPill lists a work as "{romaji} {English}" ("Takamori-kun wo Damarasetai!! I
    /// Wanna Shut Up Takamori-kun!!"), which scores too low against either one alone. Each half must
    /// stand on its own (<see cref="JoinedHalfThreshold"/>), so a shared prefix plus a stray tail does not count.
    /// </summary>
    internal static bool JoinsTwoOfItsTitles(IReadOnlyList<string> titles, string resultTitle)
    {
        var words = ScrobbleMatching.NormalizeTitle(resultTitle).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var k = 1; k < words.Length; k++)
        {
            if (ScrobbleMatching.MatchScore(titles, string.Join(' ', words[..k]), JoinedHalfThreshold) > 0 &&
                ScrobbleMatching.MatchScore(titles, string.Join(' ', words[k..]), JoinedHalfThreshold) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private const double JoinedHalfThreshold = 0.85;

    /// <summary>
    /// Whether two titles carry the same meaningful words, allowing each word a small spelling
    /// difference. At least two thirds of the shorter title's words must have a counterpart, and at
    /// least half of the longer one's, so "Blue Lock" never suggests "Blue Period" and a lone shared
    /// word in a long title is not enough.
    /// </summary>
    internal static bool SharesItsWords(string a, string b)
    {
        var wa = MeaningfulWords(a);
        var wb = MeaningfulWords(b);
        if (wa.Count == 0 || wb.Count == 0)
        {
            return false;
        }

        var (fewer, more) = wa.Count <= wb.Count ? (wa, wb) : (wb, wa);
        // One-to-one, exact pairs first, so "Witch" can't stand in for both "Witch" and "Watch".
        var unpaired = more.Except(fewer).ToList();
        var matched = fewer.Count(more.Contains);
        foreach (var word in fewer.Where(w => !more.Contains(w)))
        {
            var partner = unpaired.FirstOrDefault(o => ScrobbleMatching.TitleSimilarity(word, o) >= NearMissWordSimilarity);
            if (partner is not null)
            {
                unpaired.Remove(partner);
                matched++;
            }
        }

        return matched * 3 >= fewer.Count * 2 && matched * 2 >= more.Count;
    }

    private static List<string> MeaningfulWords(string title)
    {
        var words = ScrobbleMatching.NormalizeTitle(title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var meaningful = words.Where(w => w.Length > 1 && !FillerWords.Contains(w)).Distinct().ToList();
        return meaningful.Count > 0 ? meaningful : [.. words.Distinct()];
    }

    /// <summary>The rival a result's title names strictly better than it names the series, if any.</summary>
    internal static string? NamesRival(IReadOnlyList<string> queries, IReadOnlyList<string> rivals, string resultTitle)
    {
        if (rivals.Count == 0)
        {
            return null;
        }

        var ours = ScrobbleMatching.MatchScore(queries, resultTitle, MatchThreshold);
        if (ours < MatchThreshold)
        {
            return null;
        }

        var (rival, score) = rivals
            .Select(r => (Title: r, Score: ScrobbleMatching.MatchScore([r], resultTitle, MatchThreshold)))
            .MaxBy(r => r.Score);
        return score > ours ? rival : null;
    }

    /// <summary>
    /// The titles to score a result against besides the English one: the original title, the other
    /// English titles for a source that publishes English, and for a source that publishes no
    /// English, the alt title in the language it does publish.
    /// </summary>
    private static List<string> NativeTitles(ISource source, MatchTarget target)
    {
        var titles = new List<string>();
        if (target.OriginalTitle is not null)
        {
            titles.Add(target.OriginalTitle);
        }

        if (PublishesEnglish(source))
        {
            titles.AddRange(EnglishAltTitles(target));
        }
        else if (LocalizedTitle.Pick(target.AltTitles, source.SupportedLanguages) is { } alt &&
            !titles.Contains(alt, StringComparer.OrdinalIgnoreCase))
        {
            titles.Insert(0, alt);
        }

        return titles;
    }

    /// <summary>
    /// Queries tried once the main title found nothing. A source that publishes English gets the
    /// series' other English titles, since sites often list a work under one the provider files as an
    /// alt. Any other source gets the alt title in its own language, and the original title only where
    /// its script is one the source is written in, so a Spanish site is not asked for a Japanese title.
    /// </summary>
    private static List<string> NativeSearchTerms(ISource source, MatchTarget target)
    {
        if (PublishesEnglish(source))
        {
            return EnglishAltTitles(target);
        }

        var terms = new List<string>();

        if (LocalizedTitle.Pick(target.AltTitles, source.SupportedLanguages) is { } alt)
        {
            terms.Add(alt);
        }

        if (target.OriginalTitle is { } original && ScriptFits(original, source) &&
            !terms.Contains(original, StringComparer.OrdinalIgnoreCase))
        {
            terms.Add(original);
        }

        return [.. terms.Where(t => !string.Equals(t, target.Title, StringComparison.OrdinalIgnoreCase))];
    }

    private static bool ScriptFits(string title, ISource source)
    {
        var kana = title.Any(c => c is >= '\u3040' and <= '\u30FF');
        var hangul = title.Any(c => c is (>= '\uAC00' and <= '\uD7AF') or (>= '\u1100' and <= '\u11FF')
            or (>= '\u3130' and <= '\u318F'));
        var han = title.Any(c => c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'));
        return source.SupportedLanguages.Any(language => language.Split('-')[0].ToLowerInvariant() switch
        {
            "ja" => kana || han,
            "ko" => hangul || han,
            "zh" => han,
            _ => false,
        });
    }

    /// <summary>
    /// English alt titles that read differently from the main title, at most
    /// <see cref="MaxEnglishAltSearches"/> of them: each one can cost a rate-limited search.
    /// </summary>
    internal static List<string> EnglishAltTitles(MatchTarget target)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { Compact(target.Title) };
        return [.. target.AltTitles
            .Where(t => LocalizedTitle.Matches(t.Language, "en") && !string.IsNullOrWhiteSpace(t.Title))
            .Select(t => t.Title.Trim())
            .Where(t => Compact(t).Length > 0 && seen.Add(Compact(t)))
            .Take(MaxEnglishAltSearches)];
    }

    private const int MaxEnglishAltSearches = 2;

    private static bool PublishesEnglish(ISource source) =>
        source.SupportedLanguages.Any(l => LocalizedTitle.Matches(l, "en"));

    /// <summary>Runs <paramref name="work"/> once the gate has room, and always gives the slot back.</summary>
    private static async Task<T> WithGate<T>(SemaphoreSlim gate, Func<Task<T>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Whether matching may ask <paramref name="source"/> anything. A custom source with no search is
    /// linked by URL only, and one whose definition failed to load throws on every call.
    /// </summary>
    internal static bool IsSearchable(ISource source) =>
        source is not Maki.Sources.Custom.CustomSource { HasSearch: false }
        && source is not Maki.Sources.Custom.InvalidCustomSource;

    /// <summary>What one fan-out across the sources produced, plus the ordering it ran under.</summary>
    private sealed record SearchRun(
        List<ISource> OrderedSources,
        List<string> DisabledSources,
        SourceLanguagePreference Languages,
        SourceOutcome[] Outcomes);

    /// <summary>
    /// Searches every enabled source not in <paramref name="skip"/> for <paramref name="target"/>.
    /// A source with an entry in <paramref name="known"/> is answered from it instead of searched.
    /// Touches no DbContext, so it is safe for a series that was never saved.
    /// </summary>
    /// <param name="settled">Called with each outcome as soon as its source settles, from that source's task.</param>
    private async Task<SearchRun> SearchSourcesAsync(
        MatchTarget target,
        IReadOnlySet<string> skip,
        IReadOnlyDictionary<string, SourceOutcome>? known,
        IProgress<SourceMatchStep>? progress,
        CancellationToken ct,
        Action<SourceOutcome, SourceLanguagePreference>? settled = null,
        MatchScope? scope = null)
    {
        scope ??= MatchScope.Everything;
        var baseOrder = OrderSources(
            sourceRegistry.All, await settings.GetAsync(Maki.Core.Configuration.SettingKeys.SourcePriorityOrder, ct));

        // Sources publishing none of the enabled languages are dropped here rather than filtered
        // later: a mapping for one could only ever list chapters in a language nobody asked for.
        var languages = await SourceLanguagePreference.LoadAsync(settings, ct);
        var orderedSources = SourceLanguagePreference.Rank(baseOrder, languages);
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        foreach (var source in orderedSources)
        {
            if (await SourceAvailability.LacksLoginAsync(source, ct))
            {
                disabledSources.Add(source.Name);
            }
        }

        // Priority is the position in the *full* ordered list, so switching a source off
        // (or back on) never renumbers the mappings around it, and matches what
        // SourceMappingController assigns when a mapping is added by hand.
        var work = orderedSources
            .Select((source, index) => (Source: source, Priority: index + 1))
            .Where(item => !disabledSources.Contains(item.Source.Name, StringComparer.OrdinalIgnoreCase)
                           && !skip.Contains(item.Source.Name)
                           && scope.Allows(item.Source.Name)
                           && IsSearchable(item.Source))
            .ToList();

        foreach (var (source, _) in work)
        {
            progress?.Report(new SourceMatchStep(source.Name, SourceMatchState.Searching));
        }

        // Every source has its own host and its own rate limiter, so waiting for one before starting
        // the next was costing the sum of every site's latency for nothing.
        using var gate = new SemaphoreSlim(scope.MaxParallel, scope.MaxParallel);
        // Every Suwayomi source shares one server and its small request limiter, so discovery asks it
        // one search at a time.
        using var suwayomiGate = new SemaphoreSlim(1, 1);
        var outcomes = await Task.WhenAll(work.Select(async item =>
        {
            SourceOutcome outcome;
            if (known?.TryGetValue(item.Source.Name, out var earlier) == true &&
                languages.Wants(earlier.Match?.Language) &&
                // The cache compares titles and ids, not unlinked entries, and never ran JudgeAsync
                // against them; a rejected match is searched again instead.
                !(earlier.Match is { } cachedMatch && target.IsRejected(item.Source, cachedMatch.SourceSeriesId)))
            {
                progress?.Report(new SourceMatchStep(
                    item.Source.Name, earlier.Match is null ? SourceMatchState.NoMatch : SourceMatchState.Matched));
                // Priority is re-read rather than reused, in case the order changed in between.
                outcome = earlier with { Priority = item.Priority };
            }
            else
            {
                var mainTitleOnly = scope.MainTitleOnly.Contains(item.Source.Name);
                Task<SourceOutcome> Search() =>
                    SearchOneAsync(item.Source, item.Priority, target, languages, progress, mainTitleOnly, ct);
                outcome = scope.Discovery && item.Source is Maki.Sources.Suwayomi.SuwayomiSource
                    ? await WithGate(suwayomiGate, () => WithGate(gate, Search, ct), ct)
                    : await WithGate(gate, Search, ct);
            }

            settled?.Invoke(outcome, languages);
            return outcome;
        }));

        return new SearchRun(orderedSources, disabledSources, languages, outcomes);
    }

    /// <summary>
    /// The sources that carry <paramref name="series"/>, by the same rules <see cref="AutoMatchAsync"/>
    /// maps with, written to <paramref name="found"/> in the order their searches settle rather than
    /// priority order, so a caller can act on the fastest one without waiting for the slowest. The
    /// writer is completed when every source has answered, with the error if the run itself failed.
    /// Writes nothing to the database, so the series can be a transient one built from provider
    /// metadata for a title that is not in the library.
    /// </summary>
    public async Task FindCandidatesAsync(
        Series series, ChannelWriter<SourceCandidate> found, CancellationToken ct = default)
    {
        Exception? error = null;
        try
        {
            var target = MatchTarget.For(series, await RivalTitlesAsync(series, ct));
            var run = await SearchSourcesAsync(
                target, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null, ct,
                (outcome, languages) =>
                {
                    if (outcome.Match is { } match)
                    {
                        found.TryWrite(new SourceCandidate(
                            outcome.Source, match.SourceSeriesId,
                            SourceLanguagePreference.SeedFilter(outcome.Source, languages), outcome.Priority));
                    }
                });

            if (series.MangaBakaId is { } mangaBakaId)
            {
                searchCache.Store(mangaBakaId, target, run.Outcomes);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            found.TryComplete(error);
        }
    }

    /// <summary>
    /// Replaces each unmatched source's suggestion with this run's, keeping dismissed rows so a
    /// declined candidate stays declined. A source whose search failed keeps what it had: a failed
    /// search says nothing about the old suggestion.
    /// </summary>
    private async Task RecordNearMissesAsync(
        Series series, SourceOutcome[] outcomes, List<string> mapped,
        IReadOnlyDictionary<string, IReadOnlySet<string>> dismissed, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == series.Id, ct))
        {
            return;
        }

        var existing = await db.SourceNearMisses.Where(n => n.SeriesId == series.Id).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var outcome in outcomes.Where(o => !o.Failed))
        {
            var name = outcome.Source.Name;
            var live = existing
                .Where(n => n.DismissedAt is null && string.Equals(n.SourceName, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var linked = outcome.Match is not null || mapped.Contains(name, StringComparer.OrdinalIgnoreCase);
            var fresh = linked ? null : outcome.NearMiss;
            if (fresh is not null && dismissed.GetValueOrDefault(name)?.Contains(fresh.SourceSeriesId) == true)
            {
                fresh = null;
            }

            if (fresh is not null && live.Any(n => n.SourceSeriesId == fresh.SourceSeriesId))
            {
                continue;
            }

            // A main-title-only search never looked under the alt titles, which may be where the
            // standing suggestion came from, so only a full search may replace or clear it.
            if (outcome.Partial && !linked && (fresh is null || live.Count > 0))
            {
                continue;
            }

            db.SourceNearMisses.RemoveRange(live);
            if (fresh is null)
            {
                continue;
            }

            var description = fresh.Description?.Trim();
            db.SourceNearMisses.Add(new SourceNearMiss
            {
                SeriesId = series.Id,
                SourceName = name,
                SourceSeriesId = fresh.SourceSeriesId,
                Title = fresh.Title,
                Url = fresh.Url,
                CoverUrl = fresh.CoverUrl,
                Author = fresh.Author,
                Language = fresh.Language,
                Description = description is { Length: > NearMissDescriptionLength }
                    ? description[..NearMissDescriptionLength].TrimEnd() + "..."
                    : description,
                Score = outcome.NearMissScore,
                CreatedAt = now
            });
        }

        db.SourceNearMisses.RemoveRange(existing.Where(n =>
            n.DismissedAt is null && mapped.Contains(n.SourceName, StringComparer.OrdinalIgnoreCase)));
    }

    /// <param name="progress">
    /// Optional per-source running commentary, for a caller that shows the sources resolving one at
    /// a time. Every source reports <see cref="SourceMatchState.Searching"/> before the fan-out and
    /// reports <see cref="SourceMatchState.Matched"/> or <see cref="SourceMatchState.NoMatch"/> as
    /// soon as its own search settles. A later cross-reference seeding pass can still turn a
    /// <see cref="SourceMatchState.NoMatch"/> into a mapping, so the finished table remains
    /// authoritative.
    /// </param>
    /// <returns>Names of sources that were automatically mapped.</returns>
    public async Task<List<string>> AutoMatchAsync(
        Series series, CancellationToken ct = default, IProgress<SourceMatchStep>? progress = null) =>
        (await MatchAsync(series, MatchScope.Everything, progress, ct)).Mapped;

    /// <summary>
    /// <see cref="AutoMatchAsync"/> limited by <paramref name="scope"/>, returning the saved rows as
    /// well as the names. Source discovery runs through here.
    /// </summary>
    internal async Task<MatchRun> MatchAsync(
        Series series, MatchScope scope, IProgress<SourceMatchStep>? progress, CancellationToken ct)
    {
        var mapped = new List<string>();
        var added = new List<SourceMapping>();

        // Cross-site ids gathered from confirmed matches, spent on the sources nothing matched.
        var crossRefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // One read for every source instead of one each: the searches below run in parallel and are
        // not allowed near the DbContext. A stale answer here only ever costs a wasted search — the
        // authoritative guard is the re-check in the apply loop, which runs back on this thread.
        var alreadyMapped = new HashSet<string>(
            await db.SourceMappings
                .Where(m => m.SeriesId == series.Id)
                .Select(m => m.SourceName)
                .ToListAsync(ct),
            StringComparer.OrdinalIgnoreCase);

        // A Discover preview of this series may have searched every source minutes ago.
        var dismissed = (await db.SourceNearMisses
                .Where(n => n.SeriesId == series.Id && n.DismissedAt != null)
                .Select(n => new { n.SourceName, n.SourceSeriesId })
                .ToListAsync(ct))
            .GroupBy(n => n.SourceName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key, g => (IReadOnlySet<string>)g.Select(n => n.SourceSeriesId).ToHashSet(StringComparer.Ordinal),
                StringComparer.OrdinalIgnoreCase);
        var target = MatchTarget.For(series, await RivalTitlesAsync(series, ct)) with
        {
            Dismissed = dismissed,
            Rejected = await RejectionsAsync(series.Id, ct)
        };
        // Take-once: discovery leaves a Discover preview's searches to the add they were made for.
        var known = !scope.Discovery && series.MangaBakaId is { } mangaBakaId ? searchCache.Take(mangaBakaId, target) : null;
        if (known is not null)
        {
            logger.LogInformation("Reusing {Count} source result(s) from the preview of {Title}", known.Count, series.Title);
        }

        var (orderedSources, disabledSources, languages, outcomes) =
            await SearchSourcesAsync(target, alreadyMapped, known, progress, ct, scope: scope);

        // Read again now that the searches are done: an entry unlinked while they ran must not be
        // written back by them.
        var rejected = await RejectionsAsync(series.Id, ct);

        // A discovered source goes after the series' own order, so it fills gaps without taking over
        // an order somebody set by hand. Everything else takes its slot in the global order.
        var nextAppended = scope.Discovery
            ? (await db.SourceMappings.Where(m => m.SeriesId == series.Id)
                .MaxAsync(m => (int?)m.Priority, ct) ?? 0) + 1
            : 0;
        int PriorityFor(int globalPriority) => scope.Discovery ? nextAppended++ : globalPriority;

        // Back in priority order and back on one thread. Everything from here is order-sensitive:
        // the highest-ranked source has to win a cross-reference disagreement, the mappings have to
        // come out in priority order, and the DbContext is single-threaded.
        foreach (var outcome in outcomes.OrderBy(o => o.Priority))
        {
            if (outcome.Match is null || IsRejectedIn(rejected, outcome.Source, outcome.Match.SourceSeriesId))
            {
                continue;
            }

            // The snapshot above is a few seconds old by now; a source linked by hand while the
            // searches ran would otherwise collide on (SeriesId, SourceName) and fail the batch.
            if (await db.SourceMappings.AnyAsync(
                    m => m.SeriesId == series.Id && m.SourceName == outcome.Source.Name, ct))
            {
                continue;
            }

            if (outcome.Origin == SourceMappingOrigin.CrossId)
            {
                // Only a confirmed match's ids are worth acting on. A title match is as
                // trustworthy as the title was, and seeding a second source off one would take a
                // single wrong guess and write it into two mappings.
                //
                // Ids already held win a disagreement: outcomes are applied in priority order, so
                // the first source to name a title is the one the user ranked highest.
                crossRefs = SourceExternalIds.Merge(outcome.ConfirmedIds, crossRefs);
                logger.LogInformation(
                    "Matched {Title} to {Source} ({SourceId}) by cross-site id",
                    series.Title, outcome.Source.Name, outcome.Match.SourceSeriesId);
            }
            else
            {
                logger.LogInformation("Auto-matched {Title} to {Source} ({SourceId})",
                    series.Title, outcome.Source.Name, outcome.Match.SourceSeriesId);
            }

            var mapping = new SourceMapping
            {
                SeriesId = series.Id,
                SourceName = outcome.Source.Name,
                SourceSeriesId = outcome.Match.SourceSeriesId,
                Url = outcome.Match.Url,
                LanguageFilter = SourceLanguagePreference.SeedFilter(outcome.Source, languages),
                Priority = PriorityFor(outcome.Priority),
                Enabled = true,
                Origin = outcome.Origin,
                DiscoveredAt = scope.Discovery ? DateTime.UtcNow : null,
                ListingRetryAt = scope.Discovery ? DateTime.UtcNow + FirstListingGrace : null
            };
            db.SourceMappings.Add(mapping);
            added.Add(mapping);
            mapped.Add(outcome.Source.Name);
        }

        var seeded = await SeedFromCrossRefsAsync(
            series, orderedSources, disabledSources, mapped, crossRefs, languages, rejected, scope, PriorityFor, ct);
        added.AddRange(seeded);
        mapped.AddRange(seeded.Select(m => m.SourceName));

        // Seeding waits on a detail page per source, long enough for an unlink to land; read the
        // rejections once more right before the insert.
        if (added.Count > 0)
        {
            var latest = await RejectionsAsync(series.Id, ct);
            foreach (var late in added
                         .Where(m => sourceRegistry.Find(m.SourceName) is { } source &&
                                     IsRejectedIn(latest, source, m.SourceSeriesId))
                         .ToList())
            {
                db.Entry(late).State = EntityState.Detached;
                added.Remove(late);
                mapped.Remove(late.SourceName);
            }
        }

        if (mapped.Count == 0)
        {
            await SaveSearchStatesAsync(series, outcomes, mapped, ct);
            await SaveNearMissesAsync(series, outcomes, mapped, dismissed, ct);
            return new MatchRun(mapped, added, outcomes);
        }

        // Matching every source is a series of network searches and can run for a minute; deleting
        // the series in the meantime leaves these mappings pointing at a row that is gone, and the
        // insert dies on the foreign key. There is nothing left to link, so drop them quietly. A
        // discovery run also drops them for a series archived meanwhile, which talks to no source.
        if (!await db.Series.AnyAsync(s => s.Id == series.Id && (!scope.Discovery || s.ArchivedAt == null), ct))
        {
            foreach (var entry in db.ChangeTracker.Entries()
                         .Where(e => e.State == EntityState.Added && e.Entity is SourceMapping or SourceNearMiss or SourceSearchState)
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }

            logger.LogInformation("Series {Id} was deleted or archived during source matching; dropping {Count} match(es)",
                series.Id, mapped.Count);
            mapped.Clear();
            added.Clear();
            return new MatchRun(mapped, added, outcomes);
        }

        await db.SaveChangesAsync(ct);
        if (added.Count > 0)
        {
            ChapterFoldPreviewService.Invalidate();
            ReleaseOutlookService.Invalidate();
            SeriesPageSharedCache.InvalidateSources();
        }

        await SaveSearchStatesAsync(series, outcomes, mapped, ct);
        await SaveNearMissesAsync(series, outcomes, mapped, dismissed, ct);

        return new MatchRun(mapped, added, outcomes);
    }

    /// <summary>
    /// Records, for each source this run asked, what it said and when source discovery may ask it
    /// again. A source that is now mapped loses its row. A skipped source (cooling down, or cut short
    /// by shutdown) is left as it was. Saved on its own so a series deleted mid-run costs only these rows.
    /// </summary>
    private async Task SaveSearchStatesAsync(
        Series series, SourceOutcome[] outcomes, List<string> mapped, CancellationToken ct)
    {
        var existing = await db.SourceSearchStates
            .Where(s => s.SeriesId == series.Id)
            .ToDictionaryAsync(s => s.SourceName, StringComparer.OrdinalIgnoreCase, ct);

        // Every source with a mapping now, this run's and any linked by hand while it ran.
        var linked = (await db.SourceMappings
                .Where(m => m.SeriesId == series.Id)
                .Select(m => m.SourceName)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        linked.UnionWith(mapped);

        foreach (var name in linked)
        {
            if (existing.Remove(name, out var gone))
            {
                db.SourceSearchStates.Remove(gone);
            }
        }

        var now = DateTime.UtcNow;
        var young = SourceDiscoverySchedule.IsYoung(series, now);
        foreach (var outcome in outcomes)
        {
            var name = outcome.Source.Name;
            // A match the apply loop dropped (its entry was unlinked meanwhile) is recorded as a miss,
            // or the pair would read as never searched and come due on every run.
            if (outcome.Skipped || linked.Contains(name))
            {
                continue;
            }

            var result = outcome.Failed ? SourceSearchOutcome.Failed
                : outcome.NearMiss is not null ? SourceSearchOutcome.NearMiss
                : SourceSearchOutcome.NoMatch;
            if (!existing.TryGetValue(name, out var state))
            {
                state = new SourceSearchState { SeriesId = series.Id, SourceName = name };
                db.SourceSearchStates.Add(state);
            }

            SourceDiscoverySchedule.Record(state, result, young, now, Random.Shared);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            foreach (var entry in db.ChangeTracker.Entries<SourceSearchState>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            logger.LogInformation(ex, "Could not save source search state for series {Id}", series.Id);
        }
    }

    /// <summary>
    /// Suggestions are saved on their own, after the mappings, so a series deleted mid-match or a
    /// second match of the same series writing the same suggestion costs only the suggestion.
    /// </summary>
    private async Task SaveNearMissesAsync(
        Series series, SourceOutcome[] outcomes, List<string> mapped,
        IReadOnlyDictionary<string, IReadOnlySet<string>> dismissed, CancellationToken ct)
    {
        await RecordNearMissesAsync(series, outcomes, mapped, dismissed, ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            foreach (var entry in db.ChangeTracker.Entries<SourceNearMiss>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            logger.LogInformation(ex, "Could not save near-miss suggestions for series {Id}", series.Id);
        }
    }
}
