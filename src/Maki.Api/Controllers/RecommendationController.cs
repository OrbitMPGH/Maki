using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/recommendations")]
public class RecommendationController(
    ILocalizer localizer,
    RecommendationService recommendations,
    RecommendationFeedbackService feedback,
    ICurrentUser currentUser,
    DiscoverService discover,
    SemanticSearchState semanticState,
    RecentActivityRailService recentActivity,
    SideInterestRailService sideInterests,
    TasteProfileService tasteProfile,
    TasteInsightsService tasteInsights,
    ReadingBehaviourService readingBehaviour,
    ReaderCohortService readerCohorts,
    ReaderCohortRailService readerCohortRail,
    MangaBakaLocalStore store,
    EmbeddingStore embeddings,
    IUserSettings userSettings,
    HiddenContentService hidden,
    CustomRailService customRails,
    SeriesReviewService seriesReviews,
    AnimeResumeService animeResume,
    ScoreStandings scoreStandings,
    VectorIndexCache vectorIndex) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Get([FromBody] RecommendationRequest? request, CancellationToken ct)
    {
        try
        {
            request ??= new RecommendationRequest();
            var filters = await hidden.ApplyAsync(Sanitize(request.Filters), ct);
            var result = await recommendations.GetAsync(request with { Filters = filters }, currentUser, ct);
            // Relations skip the catalogue filters on purpose (a sequel is shown whatever the panel
            // says), but a never-show list is not a panel setting.
            var isHidden = await hidden.PredicateAsync(result.Related, ct);
            var filteredRelated = isHidden is null
                ? result.Related
                : HiddenContentService.Without(result.Related, isHidden);
            return Ok(result with
            {
                Similar = result.Similar.Select((item, i) => item.SlimForWire(keepDescription: i < 4)).ToList(),
                Related = filteredRelated.Select(item => item.SlimForWire()).ToList(),
            });
        }
        catch (LocalCatalogueUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
    }

    /// <summary>
    /// The caller's own taste profile: what they read most, weighted the way the recommender weights
    /// its seeds.
    ///
    /// <para>
    /// There is no user parameter and deliberately no <c>UserViewResolver</c> hook. Every other
    /// aggregate on this instance can be read for somebody else by an admin; this one answers only
    /// for whoever asked.
    /// </para>
    /// </summary>
    /// <param name="view">
    /// <c>shelf</c> for the whole library, anything else for the series they have actually read.
    /// </param>
    [HttpGet("taste-profile")]
    public async Task<IActionResult> TasteProfile(
        [FromQuery] string? view, [FromQuery] bool refresh, CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            return this.Fail(localizer, "error.recommendation.tasteProfileNeedsLocalDb");
        }

        var parsed = string.Equals(view, "shelf", StringComparison.OrdinalIgnoreCase)
            ? TasteView.Shelf
            : TasteView.Read;
        return Ok(await tasteProfile.GetAsync(currentUser, parsed, refresh, ct));
    }

    /// <summary>
    /// What the vectors say about the caller: the specific things they read, which of their series
    /// is the odd one out, how their taste has moved, and what sits next to them untouched.
    ///
    /// <para>
    /// Never errors on a missing index or a thin library. Those are ordinary states and come back as
    /// <c>unavailable</c> with a reason, because the page around this has other sections that work.
    /// </para>
    /// </summary>
    [HttpGet("taste-insights")]
    public async Task<IActionResult> TasteInsights(
        [FromQuery] string? view, [FromQuery] bool refresh, CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            return Ok(new
            {
                unavailable = localizer.Get("error.recommendation.tasteInsightsNeedsLocalDb"),
                groups = Array.Empty<object>(),
                drift = Array.Empty<object>(),
            });
        }

        var parsed = string.Equals(view, "shelf", StringComparison.OrdinalIgnoreCase)
            ? TasteView.Shelf
            : TasteView.Read;
        var insights = await tasteInsights.GetAsync(currentUser, parsed, refresh, await hidden.TermsAsync(ct), ct);

        // Groups/DriftUnavailable/Unavailable are catalogue keys, not display text; see the
        // TasteInsights doc. TasteInsightsService is a singleton whose result is cached per user,
        // so it renders nothing itself; this is the one place that does, with the caller's locale.
        return Ok(insights with
        {
            Unavailable = insights.Unavailable is null
                ? null : localizer.Get(insights.Unavailable, insights.UnavailableArgs),
            GroupsUnavailable = insights.GroupsUnavailable is null
                ? null : localizer.Get(insights.GroupsUnavailable),
            DriftUnavailable = insights.DriftUnavailable is null
                ? null : localizer.Get(insights.DriftUnavailable),
        });
    }

    /// <summary>
    /// How the caller reads: what they finish, how fast, where they give up. Needs no catalogue, so
    /// unlike everything else on this controller it answers on an install with no dump at all.
    /// </summary>
    [HttpGet("reading-behaviour")]
    public async Task<IActionResult> ReadingBehaviour([FromQuery] bool refresh, CancellationToken ct) =>
        Ok(await readingBehaviour.GetAsync(currentUser, refresh, ct));

    /// <summary>
    /// Catalogue-browse rails (Popular / New / Trending / Top rated / per-type) for the Discover
    /// tab — independent of the library, but bounded by the caller's own content-rating ceiling.
    /// Cached per ceiling and shared by every reader at it, so <paramref name="refresh"/> rebuilds
    /// only for an admin.
    /// </summary>
    [HttpGet("discover")]
    public async Task<IActionResult> Discover(
        [FromQuery] bool refresh, [FromQuery] string? rail = null, CancellationToken ct = default)
    {
        try
        {
            var suppressed = await feedback.SuppressedAsync(currentUser.UserId, ct);
            var rails = await discover.GetFeedsAsync(
                SharedRefresh(refresh), currentUser.MaxContentRating, ct,
                RailDepth(suppressed, await hidden.HasTermsAsync(ct)));
            if (!string.IsNullOrWhiteSpace(rail))
            {
                rails = rails.Where(r => string.Equals(r.Key, rail, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            var isHidden = await hidden.PredicateAsync(rails.SelectMany(r => r.Items), ct);
            return Ok(SlimRails(LocalizeRails(FilterRails(rails, suppressed, isHidden)),
                keepDescriptionsFor: r => r.Key == "trending" ? DiscoverService.TrendingLeadDescriptions : 0));
        }
        catch (LocalCatalogueUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
    }

    /// <summary>Small personalised rows for the visible library's recurring minority interests.</summary>
    [HttpGet("discover/side-interests")]
    public async Task<IActionResult> DiscoverSideInterests([FromQuery] bool refresh, CancellationToken ct)
    {
        try
        {
            var rails = await sideInterests.GetAsync(currentUser, refresh, ct);
            var isHidden = await hidden.PredicateAsync(rails.SelectMany(r => r.Items), ct);
            return Ok(SlimRails(LocalizeRails(
                rails.Select(r => r with { Items = HiddenContentService.Without(r.Items, isHidden) }).ToList()),
                keepDescriptionsFor: _ => 6));
        }
        catch (LocalCatalogueUnavailableException)
        {
            return Ok(new List<DiscoverRail>());
        }
    }

    /// <summary>
    /// Picks seeded from the caller's most recently read series.
    /// Per user, so it is fetched separately from <see cref="Discover"/> rather than folded into it —
    /// those rails are cached across users and know nothing about the viewer beyond their
    /// content-rating ceiling.
    /// <para>
    /// Answers <c>null</c> (200, not 404) when the caller has no reading history to seed with, or no
    /// recently-read series carrying a MangaBaka id. That is an ordinary state for a new account, not
    /// a missing resource, and the client just leaves the row out.
    /// </para>
    /// </summary>
    [HttpGet("discover/recent")]
    public async Task<IActionResult> DiscoverRecent([FromQuery] bool refresh, CancellationToken ct)
    {
        try
        {
            var rail = await recentActivity.GetAsync(currentUser, refresh, ct);
            return Ok(rail is null
                ? null
                : SlimRail(LocalizeRail(rail with
                {
                    Items = HiddenContentService.Without(rail.Items, await hidden.PredicateAsync(rail.Items, ct))
                }), keepDescriptions: 6));
        }
        catch (LocalCatalogueUnavailableException)
        {
            return Ok(null);
        }
    }

    /// <summary>One "Popular in {genre}" rail per genre for the Discover Genres tab. Cached.</summary>
    [HttpGet("discover/genres")]
    public async Task<IActionResult> DiscoverGenres(
        [FromQuery] bool refresh, [FromQuery] int limit = 0, CancellationToken ct = default)
    {
        try
        {
            var suppressed = await feedback.SuppressedAsync(currentUser.UserId, ct);
            var rails = await discover.GetGenreFeedsAsync(
                SharedRefresh(refresh), currentUser.MaxContentRating, ct,
                RailDepth(suppressed, await hidden.HasTermsAsync(ct)));
            var isHidden = await hidden.PredicateAsync(rails.SelectMany(r => r.Items), ct);
            var localized = LocalizeRails(FilterRails(rails, suppressed, isHidden));
            var capped = limit > 0
                ? localized.Select(r => r with { Items = r.Items.Take(limit).ToList() }).ToList()
                : localized;
            return Ok(capped.Select((r, idx) => SlimRail(
                r, keepDescriptions: idx < DiscoverService.GenreLeadRails ? DiscoverService.GenreLeadDescriptions : 0)).ToList());
        }
        catch (LocalCatalogueUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
    }

    /// <summary>
    /// Aggregates Discover Browse tab rails in one request, executing independent rails concurrently
    /// and resolving the Start here lead pick's detail payload alongside them.
    /// </summary>
    [HttpGet("discover/browse")]
    public async Task<IActionResult> DiscoverBrowse(
        [FromServices] IServiceScopeFactory scopeFactory,
        [FromServices] IRequestLocale requestLocale,
        [FromServices] IHostApplicationLifetime hostLifetime,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            return this.Fail(localizer, "error.recommendation.localDbUnavailable");
        }

        var locale = requestLocale.Locale;
        var layoutJson = await userSettings.GetAsync(SettingKeys.UiDiscoverSections, ct);
        var followingJson = await userSettings.GetAsync(SettingKeys.DiscoverFollowing, ct);
        var layout = DiscoverLayoutSpec.Parse(layoutJson, []);
        var sections = layout.Sections ?? [];
        bool On(string key) => sections.FirstOrDefault(s => s.Key == key)?.Enabled ?? false;

        var needRecent = On(DiscoverSections.RecentActivity) || On(DiscoverSections.Hero);
        var needSide = On(DiscoverSections.SideInterests) || On(DiscoverSections.Hero);
        var needCohort = On(DiscoverSections.Cohort) || On(DiscoverSections.Hero);
        var needDiscover = On(DiscoverSections.Trending) || On(DiscoverSections.Catalogue) || On(DiscoverSections.Hero);
        var needGenres = On(DiscoverSections.Genres) || On(DiscoverSections.Hero);
        var needFollowing = On(DiscoverSections.Following);
        var followingSpec = needFollowing ? FollowedCreatorsSpec.Parse(followingJson) : null;
        var genreCt = refresh ? ct : hostLifetime.ApplicationStopping;

        if (On(DiscoverSections.Hero))
        {
            // Overlap cold ScoreStandings build with the rail fan-out so Detail(leadId) does not
            // pay a sequential browse-table scan after Task.WhenAll completes.
            scoreStandings.Prefetch(hostLifetime.ApplicationStopping);
        }

        var recentTask = needRecent
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverRecent(refresh, ct), ct)
            : Task.FromResult<object?>(null);
        var sideTask = needSide
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverSideInterests(refresh, ct), ct)
            : Task.FromResult<object?>(null);
        var cohortTask = needCohort
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, _) => c.DiscoverCohort(null, ct), ct)
            : Task.FromResult<object?>(null);
        var railsTask = needDiscover
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Discover(refresh, null, ct), ct)
            : Task.FromResult<object?>(null);
        var genresTask = needGenres
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverGenres(refresh, 0, genreCt), genreCt)
            : Task.FromResult<object?>(null);
        var followingFeedTask = followingSpec is { IsEmpty: false }
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, _) => c.DiscoverFeed(
                    new DiscoverFeedRequest(
                        Feed: "Popular",
                        Filters: new RecommendationFilters(Credits: followingSpec.Creators),
                        Limit: 40,
                        Sort: BrowseSort.Newest,
                        ExcludeInteracted: true,
                        ReleasedWithinMonths: 12),
                    ct),
                ct)
            : Task.FromResult<object?>(null);

        var shortlistIds = await ScopedBundleRunner.RunInlineAsync<ShortlistController>(HttpContext, (c, _) => c.Ids(ct));

        var lanes = await Task.WhenAll(
            ScopedBundleRunner.OrNullAsync(recentTask, HttpContext, "recent", ct),
            ScopedBundleRunner.OrNullAsync(sideTask, HttpContext, "sideInterests", ct),
            ScopedBundleRunner.OrNullAsync(cohortTask, HttpContext, "cohort", ct),
            ScopedBundleRunner.OrNullAsync(railsTask, HttpContext, "rails", ct),
            ScopedBundleRunner.OrNullAsync(followingFeedTask, HttpContext, "followingFeed", ct));
        var (recent, sideInterests, cohort, rails, followingFeed) = (lanes[0], lanes[1], lanes[2], lanes[3], lanes[4]);

        object? genresResult;
        if (refresh)
        {
            genresResult = await ScopedBundleRunner.OrNullAsync(genresTask, HttpContext, "genres", ct);
        }
        else
        {
            if (!genresTask.IsCompleted)
            {
                await Task.WhenAny(genresTask, Task.Delay(HomeController.SlowSectionBudget, ct));
                ct.ThrowIfCancellationRequested();
            }

            if (genresTask.IsCompletedSuccessfully)
            {
                genresResult = genresTask.Result;
            }
            else
            {
                ScopedBundleRunner.ObserveFaults(genresTask);
                genresResult = null;
            }
        }

        // Preload detail for the Start here lead pick so DiscoverHero renders complete in one hop.
        object? leadDetail = null;
        string? leadProviderId = null;
        if (On(DiscoverSections.Hero))
        {
            var leadItem = (recent as DiscoverRail)?.Items.FirstOrDefault()
                ?? (cohort as DiscoverRail)?.Items.FirstOrDefault()
                ?? (sideInterests as IReadOnlyList<DiscoverRail>)?.SelectMany(r => r.Items).FirstOrDefault()
                ?? (genresResult as IReadOnlyList<DiscoverRail>)?.FirstOrDefault(r => !string.IsNullOrEmpty(r.Genre) && r.Items.Count >= 3)?.Items.FirstOrDefault()
                ?? (rails as IReadOnlyList<DiscoverRail>)?.FirstOrDefault(r => r.Feed == "Trending")?.Items.FirstOrDefault();
            if (leadItem is not null && long.TryParse(leadItem.ProviderId, out var leadId))
            {
                leadProviderId = leadItem.ProviderId;
                leadDetail = ScopedBundleRunner.UnwrapResult(await Detail(leadId, ct));
            }
        }

        return Ok(new
        {
            // A failed lane reads as not included, so the page asks for it on its own.
            recentIncluded = needRecent && recentTask.IsCompletedSuccessfully,
            recent,
            sideInterests,
            cohortIncluded = needCohort && cohortTask.IsCompletedSuccessfully,
            cohort,
            rails,
            genres = genresResult,
            following = followingSpec,
            followingFeed,
            shortlistIds,
            leadProviderId,
            leadDetail,
        });
    }

    /// <summary>
    /// The expanded "Show more" view of a single rail: same ordering, the user's filters applied,
    /// a higher limit. Not cached.
    /// </summary>
    [HttpPost("discover/feed")]
    public async Task<IActionResult> DiscoverFeed([FromBody] DiscoverFeedRequest request, CancellationToken ct)
    {
        try
        {
            var clamped = await ScopeAsync(request.Filters, ct);
            var exclude = await customRails.ExclusionsAsync(request.ExcludeOwned, request.ExcludeInteracted, ct);
            var feed = await discover.GetFeedAsync(request with { Filters = clamped }, ct, exclude);
            return Ok(feed.Select(item => item.SlimForWire()).ToList());
        }
        catch (LocalCatalogueUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
        catch (UnknownFeedException ex)
        {
            return this.Fail(localizer, "error.recommendation.unknownFeed", new { feed = ex.Feed });
        }
    }

    /// <summary>
    /// Free-text Discover search: a plot description, a mood, or a title. Answered by the
    /// embedding index when it's built, by the FTS5 title index otherwise (the response's
    /// <c>mode</c> says which). Not cached — it's a per-keystroke user query.
    /// </summary>
    [HttpPost("discover/search")]
    public async Task<IActionResult> DiscoverSearch([FromBody] DiscoverSearchRequest request, CancellationToken ct)
    {
        try
        {
            var clamped = await ScopeAsync(request.Filters, ct);
            var response = await discover.SearchAsync(request with { Filters = clamped }, ct);
            response = response with { Items = response.Items.Select(item => item.SlimForWire()).ToList() };
            return Ok(response.Mode == DiscoverSearchRequest.TitleEngine && !request.WantsTitleOnly
                ? response with { Fallback = semanticState.FallbackReason() }
                : response);
        }
        catch (LocalCatalogueUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
    }

    /// <summary>
    /// One creator, artist or publisher and their works. POST rather than GET because it carries a
    /// filter body, and because it needs the same content-rating clamp the other two POSTs do.
    /// 404 when the name is not in the catalogue, which is also what an unbuilt credit index gives.
    /// </summary>
    [HttpPost("creator")]
    public async Task<IActionResult> Creator([FromBody] CreatorRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return this.Fail(localizer, "error.recommendation.nameRequired");
        }

        try
        {
            var clamped = await ScopeAsync(request.Filters, ct);

            var profile = await discover.GetCreatorAsync(request with { Filters = clamped }, ct, currentUser.MaxContentRating);
            return profile is null
                ? this.NotFoundMessage(localizer, "error.recommendation.creatorNotFound")
                : Ok(profile with { Items = profile.Items.Select(item => item.SlimForWire()).ToList() });
        }
        catch (LocalCatalogueUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
    }

    /// <summary>
    /// Name suggestions for a partly typed creator or publisher, for the search box's autocomplete.
    /// </summary>
    [HttpGet("credits")]
    public async Task<IActionResult> Credits(
        [FromQuery] string q, [FromQuery] string? role, [FromQuery] int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return Ok(Array.Empty<ResolvedCredit>());
        }

        return Ok(await discover.SuggestCreditsAsync(q, role, limit <= 0 ? 10 : limit, ct, currentUser.MaxContentRating));
    }

    /// <summary>
    /// The caller's saved Recommended-panel defaults, applied by the client on first render. Reads
    /// as an empty spec when they have never saved one — no separate "unset" shape, because a spec
    /// with nothing set means exactly the same thing.
    /// </summary>
    [HttpGet("defaults")]
    public async Task<IActionResult> GetDefaults(CancellationToken ct) =>
        Ok(RecommendationDefaultsSpec.Parse(
            await userSettings.GetAsync(SettingKeys.RecommendationsDefaults, ct)));

    /// <summary>
    /// Saves the panel as the caller's default. Per user and needs no permission — it is that
    /// person's own preference, and it changes nothing about what they are allowed to see.
    /// <para>
    /// A spec with nothing set deletes the row instead of storing "{}", so the same button clears a
    /// default (reset the panel, save) as sets one.
    /// </para>
    /// </summary>
    [HttpPut("defaults")]
    public async Task<IActionResult> SetDefaults(
        [FromBody] RecommendationDefaultsSpec request, CancellationToken ct)
    {
        var spec = (request ?? RecommendationDefaultsSpec.Empty).Normalize();
        await userSettings.SetAsync(
            SettingKeys.RecommendationsDefaults,
            spec.IsEmpty ? null : RecommendationDefaultsSpec.Serialize(spec),
            ct);
        return Ok(spec);
    }

    /// <summary>
    /// The caller's saved Discover-search filter defaults, applied by the client on first render.
    /// Reads as an empty spec when they have never saved one. Separate from
    /// <see cref="GetDefaults"/> because the two panels carry different things — see
    /// <see cref="SearchDefaultsSpec"/>.
    /// </summary>
    [HttpGet("discover/searchdefaults")]
    public async Task<IActionResult> GetSearchDefaults(CancellationToken ct) =>
        Ok(SearchDefaultsSpec.Parse(
            await userSettings.GetAsync(SettingKeys.DiscoverSearchDefaults, ct)));

    /// <summary>
    /// Saves the search filter panel as the caller's default. Per user and needs no permission —
    /// it is that person's own preference, and it constrains what they see rather than widening it.
    /// <para>
    /// A spec with nothing set deletes the row instead of storing "{}", so the same button clears a
    /// default (reset the panel, save) as sets one.
    /// </para>
    /// </summary>
    [HttpPut("discover/searchdefaults")]
    public async Task<IActionResult> SetSearchDefaults(
        [FromBody] SearchDefaultsSpec request, CancellationToken ct)
    {
        var spec = (request ?? SearchDefaultsSpec.Empty).Normalize();
        await userSettings.SetAsync(
            SettingKeys.DiscoverSearchDefaults,
            spec.IsEmpty ? null : SearchDefaultsSpec.Serialize(spec),
            ct);
        return Ok(spec);
    }

    /// <summary>
    /// Tags for the Discover tag filter, from the embedding index's tags_v2 vocabulary
    /// (non-spoiler, most-used first). Each carries its place in MangaBaka's tag tree, because names
    /// alone mislead: "Adult" is a sexual-content intensity, not an age, and the path is what says
    /// so. Empty until the index has been built.
    /// </summary>
    [HttpGet("tags")]
    public IActionResult Tags()
    {
        embeddings.EnsureSchema();
        var visible = embeddings.GetVocab().Values
            .Where(t => !t.IsSpoiler)
            .OrderByDescending(t => t.SeriesCount)
            .DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // A tag has subtags when another tag's path runs through its own.
        var parents = visible
            .Select(t => ParentPath(t.NamePath))
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Ok(visible.Select(t => new TagOption(
            t.Name,
            ParentPath(t.NamePath),
            t.SeriesCount,
            t.NamePath.Length > 0 && parents.Contains(t.NamePath))));
    }

    /// <param name="Path">The tag's ancestors, "Locations &gt; School" for College; empty at a root.</param>
    /// <param name="HasSubtags">Whether the "include subtags" option would change anything.</param>
    public record TagOption(string Name, string Path, long Count, bool HasSubtags);

    /// <summary>
    /// How many catalogue series carry one tag at each filter level (any, defining or core, core),
    /// for the tag page in the filter panel. Counted within the caller's content ceiling and
    /// never-show list, like the panel's match count. <c>counts</c> is null while the index is
    /// built from scratch (no wait on a full scan), when there is none, or for an unknown tag.
    /// </summary>
    [HttpGet("tags/levels")]
    public async Task<IActionResult> TagLevels(
        [FromQuery] string? name = null, [FromQuery] bool subtags = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || vectorIndex.IsBuildingFromScratch)
        {
            return Ok(new TagLevelsResponse(null));
        }

        var index = await vectorIndex.GetAsync(ct);
        if (index is null)
        {
            return Ok(new TagLevelsResponse(null));
        }

        var within = index.Plan(await ScopeAsync(null, ct));
        var counts = index.LevelCounts(new CatalogueTerm(CatalogueRules.Tag, name!.Trim(), subtags), within);
        return Ok(new TagLevelsResponse(counts));
    }

    public record TagLevelsResponse(TermLevelCounts? Counts);

    private static string ParentPath(string namePath)
    {
        var cut = namePath.LastIndexOf(" > ", StringComparison.Ordinal);
        return cut > 0 ? namePath[..cut] : string.Empty;
    }

    /// <summary>
    /// How many catalogue series a set of filters leaves, for the panel's live count. Scoped like
    /// every other POST here, so the number matches what Apply would show. <c>count</c> is null
    /// when the search index is not built.
    /// </summary>
    [HttpPost("discover/count")]
    public async Task<IActionResult> DiscoverCount([FromBody] DiscoverFeedRequest request, CancellationToken ct)
    {
        var scoped = await ScopeAsync(request.Filters, ct);
        var exclude = await customRails.ExclusionsAsync(request.ExcludeOwned, request.ExcludeInteracted, ct);
        return Ok(new { count = await discover.CountAsync(request with { Filters = scoped }, ct, exclude) });
    }

    /// <summary>The caller's never-show list.</summary>
    [HttpGet("discover/hidden")]
    public async Task<IActionResult> GetHidden(CancellationToken ct) =>
        Ok(HiddenContentSpec.Parse(await userSettings.GetAsync(SettingKeys.DiscoverHidden, ct)));

    /// <summary>
    /// Replaces the caller's never-show list. Per user and needs no permission: it only ever hides
    /// more. An empty list deletes the row.
    /// </summary>
    [HttpPut("discover/hidden")]
    public async Task<IActionResult> SetHidden([FromBody] HiddenContentSpec request, CancellationToken ct)
    {
        var spec = (request ?? HiddenContentSpec.Empty).Normalize();
        await userSettings.SetAsync(
            SettingKeys.DiscoverHidden,
            spec.IsEmpty ? null : HiddenContentSpec.Serialize(spec),
            ct);
        return Ok(spec);
    }

    /// <summary>The creators and studios the caller follows.</summary>
    [HttpGet("discover/following")]
    public async Task<IActionResult> GetFollowing(CancellationToken ct) =>
        Ok(FollowedCreatorsSpec.Parse(await userSettings.GetAsync(SettingKeys.DiscoverFollowing, ct)));

    /// <summary>Replaces the caller's follow list. Per user and needs no permission. An empty list deletes the row.</summary>
    [HttpPut("discover/following")]
    public async Task<IActionResult> SetFollowing([FromBody] FollowedCreatorsSpec request, CancellationToken ct)
    {
        var spec = (request ?? FollowedCreatorsSpec.Empty).Normalize();
        await userSettings.SetAsync(
            SettingKeys.DiscoverFollowing,
            spec.IsEmpty ? null : FollowedCreatorsSpec.Serialize(spec),
            ct);
        return Ok(spec);
    }

    /// <summary>
    /// "Readers like you also finished": the second per-user rail on Discover. Fetched separately
    /// from <c>GET discover</c> for the same reason the recent-activity one is — those rails are
    /// cached once instance-wide with no viewer in scope.
    /// <para>
    /// A POST because it takes filters: the "Show more" view pages this same endpoint with the
    /// caller's genre/year/rating narrowing applied, and there is no browse feed it could fall back
    /// to. Answers <c>null</c> (200, not 404) when there is nothing to show, which is an ordinary
    /// state for a reader whose finished series no cohort has enough of.
    /// </para>
    /// </summary>
    [HttpPost("discover/cohort")]
    public async Task<IActionResult> DiscoverCohort(
        [FromBody] CohortRailRequest? request, CancellationToken ct)
    {
        var filters = request?.Filters;
        if (filters is not null)
        {
            // Re-clamped here as well as wherever the ids were chosen: every other POST on this
            // controller does the same, and a ceiling applied in only one of two places is not a
            // ceiling.
            filters = Sanitize(filters) with
            {
                ContentRatings = ContentRating.Clamp(filters.ContentRatings, currentUser.MaxContentRating),
            };
        }

        if (filters is not null || await hidden.TermsAsync(ct) is { Count: > 0 })
        {
            filters = await hidden.ApplyAsync(filters ?? RecommendationFilters.None, ct);
        }

        var limit = Math.Clamp(request?.Limit ?? 40, 1, 120);
        var rail = await readerCohortRail.GetAsync(currentUser, filters, limit, ct, request?.Cohort);
        return Ok(rail is null ? null : SlimRail(LocalizeRail(rail), keepDescriptions: 6));
    }

    /// <param name="Cohort">Draw from this one cohort of the reader's, for a group's "See all".</param>
    public record CohortRailRequest(RecommendationFilters? Filters, int? Limit, int? Cohort = null);

    /// <summary>
    /// Refill headroom only for a caller who has something to filter out of the rails. The cached
    /// set is built that deep either way; this only decides how much of it comes back.
    /// </summary>
    private static int RailDepth(HashSet<long> suppressed, bool hasHidden) =>
        suppressed.Count > 0 || hasHidden ? DiscoverService.RefillRailSize : DiscoverService.RailSize;

    /// <summary>
    /// The shared Discover rails are one cache for every reader at a ceiling, so a reader's refresh
    /// button must not rebuild them for everybody.
    /// </summary>
    private bool SharedRefresh(bool refresh) => refresh && currentUser.Has(MakiPermission.Admin);

    private Task<RecommendationFilters> ScopeAsync(RecommendationFilters? filters, CancellationToken ct) =>
        hidden.ScopeAsync(filters, currentUser.MaxContentRating, ct);

    private static RecommendationFilters Sanitize(RecommendationFilters? filters) =>
        HiddenContentService.Sanitize(filters);

    /// <summary>
    /// Renders a rail's <see cref="DiscoverRail.Title"/> and <see cref="DiscoverRail.Subtitle"/> from
    /// catalogue keys into the caller's language. Every rail producer on this controller is a
    /// singleton whose output is cached instance-wide or across a locale-agnostic key, so none of
    /// them can render prose themselves without freezing one language into the cache; see the
    /// <see cref="DiscoverRail"/> doc.
    /// </summary>
    private DiscoverRail LocalizeRail(DiscoverRail rail) => rail with
    {
        Title = localizer.Get(rail.Title, rail.TitleArgs),
        Subtitle = rail.Subtitle is null ? null : localizer.Get(rail.Subtitle, rail.SubtitleArgs),
        SubtitleTitles = SubtitleTitlesFor(rail, localizer),
    };

    /// <summary>
    /// The titles the client joins into the subtitle, with a localized "N more" entry last when
    /// seeds were left unnamed.
    /// </summary>
    internal static IReadOnlyList<string>? SubtitleTitlesFor(DiscoverRail rail, ILocalizer localizer) =>
        rail.SubtitleTitles is null
            ? null
            : rail.SubtitleMore > 0
                ? [.. rail.SubtitleTitles, localizer.Get("discover.rail.moreSeeds", new { count = rail.SubtitleMore })]
                : rail.SubtitleTitles;

    private IReadOnlyList<DiscoverRail> LocalizeRails(IReadOnlyList<DiscoverRail> rails) =>
        rails.Select(LocalizeRail).ToList();

    private static DiscoverRail SlimRail(DiscoverRail rail, int keepDescriptions = 0)
    {
        var items = rail.Items;
        List<MangaBakaRecommendation>? copy = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var slim = item.SlimForWire(keepDescription: i < keepDescriptions);
            if (!ReferenceEquals(slim, item) && copy is null)
            {
                copy = new List<MangaBakaRecommendation>(items.Count);
                for (var j = 0; j < i; j++)
                {
                    copy.Add(items[j]);
                }
            }

            copy?.Add(slim);
        }

        return copy is null ? rail : rail with { Items = copy };
    }

    private static IReadOnlyList<DiscoverRail> SlimRails(
        IReadOnlyList<DiscoverRail> rails, Func<DiscoverRail, int>? keepDescriptionsFor = null) =>
        rails.Select(r => SlimRail(r, keepDescriptionsFor?.Invoke(r) ?? 0)).ToList();

    /// <summary>
    /// The viewer's suppression over a shared rail. Returns a new list every time: the cached rail
    /// is one object handed to every reader, and filtering it in place would hide one reader's
    /// titles from all of them.
    /// </summary>
    private static IReadOnlyList<DiscoverRail> FilterRails(
        IReadOnlyList<DiscoverRail> rails, HashSet<long> suppressed, Func<long, bool>? isHidden)
    {
        if (suppressed.Count == 0 && isHidden is null)
        {
            return rails;
        }

        return rails.Select(rail => rail with
        {
            Items = rail.Items
                .Where(x => !long.TryParse(x.ProviderId, out var id) ||
                    (!suppressed.Contains(id) && isHidden?.Invoke(id) != true))
                .Take(DiscoverService.RailSize).ToList()
        }).ToList();
    }

    /// <summary>Rich detail for one MangaBaka series (for the Discover detail card).</summary>
    [HttpGet("detail/{id:long}")]
    public async Task<IActionResult> Detail(long id, CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            return this.Fail(localizer, "error.recommendation.localDbUnavailable");
        }

        var detail = await store.GetDetailAsync(id, ct);
        if (detail is null)
        {
            return NotFound();
        }

        // Every list endpoint already filters by the ceiling; an id typed in or kept from before the
        // ceiling was lowered must not open the card anyway. Same answer PreviewController gives.
        if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
        {
            return this.Forbidden(localizer, "error.preview.contentRating");
        }

        // Composed here rather than inside the store: the detail row is the same for everybody and
        // the hint is the caller's alone, so mixing them at the query would put a user in a path
        // that has no business knowing about one. Same split MangaBakaRecommendation's "why" flags
        // already use, which the recommender fills rather than the store.
        // Only animeResume touches the controller's scoped DbContext; readerCohorts creates its
        // own scope and scoreStandings reads only the dump, so all three run concurrently.
        var hintTask = readerCohorts.GetHintAsync(currentUser, id, ct);
        var resumeTask = animeResume.ForCatalogueAsync(
            id, detail.AnimeStart, detail.AnimeEnd, detail.TotalChapters, ct);
        var standingTask = scoreStandings.GetAsync(detail.Type, detail.Rating, ct);
        await Task.WhenAll(hintTask, resumeTask, standingTask);

        return Ok(detail with
        {
            ReaderHint = hintTask.Result,
            AnimeResume = resumeTask.Result,
            ScoreStanding = standingTask.Result,
        });
    }

    /// <summary>How much of the popular catalogue clears each score, for the minimum-rating filter's labels.</summary>
    [HttpGet("score-shares")]
    public async Task<IActionResult> ScoreShares(CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            return this.Fail(localizer, "error.recommendation.localDbUnavailable");
        }

        var shares = await scoreStandings.GetSharesAsync(ct);
        return shares is null ? NoContent() : Ok(shares);
    }

    /// <summary>
    /// Reviews from MyAnimeList and AniList, plus Kitsu's top reactions, for whichever ids the
    /// series has. Each fetch is cached per id upstream, so reopening a card stays cheap.
    /// </summary>
    [HttpGet("reviews")]
    public async Task<IActionResult> SeriesReviews(
        [FromQuery] int? malId, [FromQuery] int? aniListId, [FromQuery] int? kitsuId, CancellationToken ct)
    {
        // Reviews quote the work, so the ceiling applies to them as it does to the detail card they
        // sit under. Under a ceiling, every id must trace back to a catalogue row that passes it, or the
        // caller could pair a permitted MAL id with an AniList id for something else. An id that
        // traces to nothing is dropped rather than fetched unchecked.
        if (ContentRating.Allowed(currentUser.MaxContentRating).Count < ContentRating.All.Length)
        {
            var checkedIds = new Dictionary<MangaBakaLocalStore.ExternalSource, int?>
            {
                [MangaBakaLocalStore.ExternalSource.MyAnimeList] = malId,
                [MangaBakaLocalStore.ExternalSource.AniList] = aniListId,
                [MangaBakaLocalStore.ExternalSource.Kitsu] = kitsuId,
            };
            foreach (var (source, id) in checkedIds.ToList())
            {
                if (id is not int externalId)
                {
                    continue;
                }

                var ids = await store.GetIdsByExternalIdsAsync(source, [externalId], ct);
                var detail = ids.TryGetValue(externalId, out var seriesId) ? await store.GetDetailAsync(seriesId, ct) : null;
                if (detail is null)
                {
                    checkedIds[source] = null;
                }
                else if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
                {
                    return this.Forbidden(localizer, "error.preview.contentRating");
                }
            }

            malId = checkedIds[MangaBakaLocalStore.ExternalSource.MyAnimeList];
            aniListId = checkedIds[MangaBakaLocalStore.ExternalSource.AniList];
            kitsuId = checkedIds[MangaBakaLocalStore.ExternalSource.Kitsu];
        }

        return Ok(Localize(await seriesReviews.GetAsync(malId, aniListId, kitsuId, ct)));
    }

    /// <summary>
    /// Reviews for one MangaBaka series, its external ids read from the catalogue row. The detail card
    /// asks for these as it opens, beside <see cref="Detail"/>, rather than waiting for that answer to
    /// learn the ids. Same ceiling as the detail card.
    /// </summary>
    [HttpGet("reviews/{id:long}")]
    public async Task<IActionResult> CatalogueReviews(long id, CancellationToken ct)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            return this.Fail(localizer, "error.recommendation.localDbUnavailable");
        }

        var detail = await store.GetDetailAsync(id, ct);
        if (detail is null)
        {
            return NotFound();
        }

        if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
        {
            return this.Forbidden(localizer, "error.preview.contentRating");
        }

        return Ok(Localize(await seriesReviews.GetAsync(detail.MalId, detail.AniListId, detail.KitsuId, ct)));
    }

    private SeriesReviews Localize(SeriesReviews found) => found with
    {
        Reviews = found.Reviews.Select(Localize).ToList(),
        QuickTakes = found.QuickTakes.Select(Localize).ToList(),
    };

    // Author and Tags are catalogue keys, not display text: the review clients cache per series id
    // across every caller, so they cannot render "Anonymous" or a sentiment label themselves.
    private MangaReview Localize(MangaReview review) => review with
    {
        Author = review.Author ?? localizer.Get("discover.review.anonymousAuthor"),
        Tags = review.Tags.Select(t => localizer.Get(t)).ToList(),
    };
}
