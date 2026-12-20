namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/recommendations")]
public class RecommendationController(
    ILocalizer localizer, RecommendationService recommendations, RecommendationFeedbackService feedback, ICurrentUser currentUser,
    DiscoverService discover, SemanticSearchState semanticState, RecentActivityRailService recentActivity,
    SideInterestRailService sideInterests, TasteProfileService tasteProfile, TasteInsightsService tasteInsights,
    ReadingBehaviourService readingBehaviour, ReaderCohortService readerCohorts, ReaderCohortRailService readerCohortRail,
    MangaBakaLocalStore store, EmbeddingStore embeddings, IUserSettings userSettings, HiddenContentService hidden,
    CustomRailService customRails, SeriesReviewService seriesReviews, AnimeResumeService animeResume,
    ScoreStandings scoreStandings, VectorIndexCache vectorIndex) : MakiControllerBase(localizer) {
    [HttpPost]
    public async Task<IActionResult> Get(RecommendationRequest? request, CancellationToken ct) {
        try {
            request ??= new RecommendationRequest();
            var filters = await hidden.ApplyAsync(Sanitize(request.Filters), ct);
            var result = await recommendations.GetAsync(request with { Filters = filters }, currentUser, ct);

            var isHidden = await hidden.PredicateAsync(result.Related, ct);
            var filteredRelated = isHidden is null ? result.Related : HiddenContentService.Without(result.Related, isHidden);
            return Ok(
                result with { Similar = result.Similar.Select((item, i) => item.SlimForWire(keepDescription: i < 4)).ToList(), Related = filteredRelated.Select(item => item.SlimForWire()).ToList(), });
        } catch (LocalCatalogueUnavailableException ex) { return Fail(ex.Key); }
    }

    [HttpGet("taste-profile")]
    public async Task<IActionResult> TasteProfile(string? view, bool refresh, CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct)) return Fail("error.recommendation.tasteProfileNeedsLocalDb");
        var parsed = EqI(view, "shelf") ? TasteView.Shelf : TasteView.Read;
        return Ok(await tasteProfile.GetAsync(currentUser, parsed, refresh, ct));
    }

    [HttpGet("taste-insights")]
    public async Task<IActionResult> TasteInsights(string? view, bool refresh, CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct))
            return Ok(
        new { unavailable = Localizer.Get("error.recommendation.tasteInsightsNeedsLocalDb"), groups = Array.Empty<object>(), drift = Array.Empty<object>()});
        var parsed = EqI(view, "shelf") ? TasteView.Shelf : TasteView.Read;
        var insights = await tasteInsights.GetAsync(currentUser, parsed, refresh, await hidden.TermsAsync(ct), ct);

        return Ok(
        insights with {
            Unavailable = insights.Unavailable is null ? null : Localizer.Get(insights.Unavailable, insights.UnavailableArgs),
            GroupsUnavailable = insights.GroupsUnavailable is null ? null : Localizer.Get(insights.GroupsUnavailable),
            DriftUnavailable = insights.DriftUnavailable is null ? null : Localizer.Get(insights.DriftUnavailable)});
    }

    [HttpGet("reading-behaviour")]
    public async Task<IActionResult> ReadingBehaviour(bool refresh, CancellationToken ct) =>
        Ok(await readingBehaviour.GetAsync(currentUser, refresh, ct));
    [HttpGet("discover")]
    public async Task<IActionResult> Discover(bool refresh, string? rail = null, CancellationToken ct = default) {
        try {
            var suppressed = await feedback.SuppressedAsync(currentUser.UserId, ct);
            var rails = await discover.GetFeedsAsync(SharedRefresh(refresh), currentUser.MaxContentRating, ct, RailDepth(suppressed, await hidden.HasTermsAsync(ct)));
            if (!Blank(rail))
                rails = rails.Where(r => EqI(r.Key, rail)).ToList();
            var isHidden = await hidden.PredicateAsync(rails.SelectMany(r => r.Items), ct);
            return Ok(SlimRails(LocalizeRails(FilterRails(rails, suppressed, isHidden)),
                keepDescriptionsFor: r => r.Key == "trending" ? DiscoverService.TrendingLeadDescriptions : 0));
        } catch (LocalCatalogueUnavailableException ex) { return Fail(ex.Key); }
    }

    [HttpGet("discover/side-interests")]
    public async Task<IActionResult> DiscoverSideInterests(bool refresh, CancellationToken ct) {
        try {
            var rails = await sideInterests.GetAsync(currentUser, refresh, ct);
            var isHidden = await hidden.PredicateAsync(rails.SelectMany(r => r.Items), ct);
            return Ok(SlimRails(LocalizeRails(rails.Select(r => r with { Items = HiddenContentService.Without(r.Items, isHidden) }).ToList()),
                keepDescriptionsFor: _ => 6));
        } catch (LocalCatalogueUnavailableException) { return Ok(new List<DiscoverRail>()); }
    }

    [HttpGet("discover/recent")]
    public async Task<IActionResult> DiscoverRecent(bool refresh, CancellationToken ct) {
        try {
            var rail = await recentActivity.GetAsync(currentUser, refresh, ct);
            return Ok(
        rail is null ? null : SlimRail(LocalizeRail(rail with { Items = HiddenContentService.Without(rail.Items, await hidden.PredicateAsync(rail.Items, ct)) }), keepDescriptions: 6));
        } catch (LocalCatalogueUnavailableException) { return Ok(null); }
    }

    [HttpGet("discover/genres")]
    public async Task<IActionResult> DiscoverGenres(bool refresh, int limit = 0, CancellationToken ct = default) {
        try {
            var suppressed = await feedback.SuppressedAsync(currentUser.UserId, ct);
            var rails = await discover.GetGenreFeedsAsync(SharedRefresh(refresh), currentUser.MaxContentRating, ct, RailDepth(suppressed, await hidden.HasTermsAsync(ct)));
            var isHidden = await hidden.PredicateAsync(rails.SelectMany(r => r.Items), ct);
            var localized = LocalizeRails(FilterRails(rails, suppressed, isHidden));
            var capped = limit > 0 ? localized.Select(r => r with { Items = r.Items.Take(limit).ToList() }).ToList() : localized;
            return Ok(capped.Select((r, idx) => SlimRail(r, keepDescriptions: idx < DiscoverService.GenreLeadRails ? DiscoverService.GenreLeadDescriptions : 0)).ToList());
        } catch (LocalCatalogueUnavailableException ex) { return Fail(ex.Key); }
    }

    [HttpGet("discover/browse")]
    public async Task<IActionResult> DiscoverBrowse(
        [FromServices] IServiceScopeFactory scopeFactory, [FromServices] IRequestLocale requestLocale,
        [FromServices] IHostApplicationLifetime hostLifetime, bool refresh = false, CancellationToken ct = default) {
        if (!await store.IsAvailableAsync(ct)) return Fail("error.recommendation.localDbUnavailable");
        var locale = requestLocale.Locale;
        var layoutJson = await userSettings.GetAsync(UiDiscoverSections, ct);
        var followingJson = await userSettings.GetAsync(DiscoverFollowing, ct);
        var layout = DiscoverLayoutSpec.Parse(layoutJson, []);
        var sections = layout.Sections ?? [];
        bool On(string key) => sections.FirstOrDefault(s => s.Key == key)?.Enabled ?? false;
        var needRecent = On(DiscoverSections.RecentActivity);
        var needSide = On(DiscoverSections.SideInterests);
        var needCohort = On(DiscoverSections.Cohort);
        var needDiscover = On(DiscoverSections.Trending) || On(DiscoverSections.Catalogue);
        var needGenres = On(DiscoverSections.Genres);
        var needFollowing = On(DiscoverSections.Following);
        var followingSpec = needFollowing ? FollowedCreatorsSpec.Parse(followingJson) : null;
        var genreCt = refresh ? ct : hostLifetime.ApplicationStopping;
        var recentTask = needRecent
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverRecent(refresh, ct), ct)
            : Task.FromResult<object?>(null);
        var sideTask = needSide
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverSideInterests(refresh, ct), ct)
            : Task.FromResult<object?>(null);
        var cohortTask = needCohort
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverCohort(null, ct), ct)
            : Task.FromResult<object?>(null);
        var railsTask = needDiscover
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Discover(refresh, null, ct), ct)
            : Task.FromResult<object?>(null);
        var genresTask = needGenres
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.DiscoverGenres(refresh, 0, genreCt), genreCt)
            : Task.FromResult<object?>(null);
        var followingFeedTask = followingSpec is { IsEmpty: false }
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
        scopeFactory, HttpContext, currentUser, locale,
        (c, _) => c.DiscoverFeed(new DiscoverFeedRequest(
            Feed: "Popular", Filters: new RecommendationFilters(Credits: followingSpec.Creators), Limit: 40,
            Sort: BrowseSort.Newest, ExcludeInteracted: true, ReleasedWithinMonths: 12), ct),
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
        if (refresh) genresResult = await ScopedBundleRunner.OrNullAsync(genresTask, HttpContext, "genres", ct);
        else {
            if (!genresTask.IsCompleted) {
                await Task.WhenAny(genresTask, Task.Delay(HomeController.SlowSectionBudget, ct));
                ct.ThrowIfCancellationRequested();
            }
            if (genresTask.IsCompletedSuccessfully) genresResult = genresTask.Result;
            else {
                ScopedBundleRunner.ObserveFaults(genresTask);
                genresResult = null;
            }
        }
        return Ok(new {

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
        });
    }

    [HttpPost("discover/feed")]
    public async Task<IActionResult> DiscoverFeed(DiscoverFeedRequest request, CancellationToken ct) {
        try {
            var clamped = await ScopeAsync(request.Filters, ct);
            var exclude = await customRails.ExclusionsAsync(request.ExcludeOwned, request.ExcludeInteracted, ct);
            var feed = await discover.GetFeedAsync(request with { Filters = clamped }, ct, exclude);
            return Ok(feed.Select(item => item.SlimForWire()).ToList());
        } catch (LocalCatalogueUnavailableException ex) { return Fail(ex.Key); } catch (UnknownFeedException ex) {
            return Fail("error.recommendation.unknownFeed", new { feed = ex.Feed });
        }
    }

    [HttpPost("discover/search")]
    public async Task<IActionResult> DiscoverSearch(DiscoverSearchRequest request, CancellationToken ct) {
        try {
            var clamped = await ScopeAsync(request.Filters, ct);
            var response = await discover.SearchAsync(request with { Filters = clamped }, ct);
            response = response with { Items = response.Items.Select(item => item.SlimForWire()).ToList() };
            return Ok(
                response.Mode == DiscoverSearchRequest.TitleEngine && !request.WantsTitleOnly ? response with { Fallback = semanticState.FallbackReason() } : response);
        } catch (LocalCatalogueUnavailableException ex) { return Fail(ex.Key); }
    }

    [HttpPost("creator")]
    public async Task<IActionResult> Creator(CreatorRequest request, CancellationToken ct) {
        if (Blank(request.Name)) return Fail("error.recommendation.nameRequired");
        try {
            var clamped = await ScopeAsync(request.Filters, ct);
            var profile = await discover.GetCreatorAsync(request with { Filters = clamped }, ct, currentUser.MaxContentRating);
            return profile is null
                ? NotFoundMsg("error.recommendation.creatorNotFound")
                : Ok(profile with { Items = profile.Items.Select(item => item.SlimForWire()).ToList() });
        } catch (LocalCatalogueUnavailableException ex) { return Fail(ex.Key); }
    }

    [HttpGet("credits")]
    public async Task<IActionResult> Credits(string q, string? role, int limit, CancellationToken ct) {
        if (Blank(q)) return Ok(Array.Empty<object>());
        return Ok(await discover.SuggestCreditsAsync(q, role, limit <= 0 ? 10 : limit, ct, currentUser.MaxContentRating));
    }

    [HttpGet("defaults")]
    public async Task<IActionResult> GetDefaults(CancellationToken ct) =>
        Ok(RecommendationDefaultsSpec.Parse(await userSettings.GetAsync(RecommendationsDefaults, ct)));
    [HttpPut("defaults")]
    public async Task<IActionResult> SetDefaults(RecommendationDefaultsSpec request, CancellationToken ct) {
        var spec = (request ?? RecommendationDefaultsSpec.Empty).Normalize();
        await userSettings.SetAsync(RecommendationsDefaults, spec.IsEmpty ? null : RecommendationDefaultsSpec.Serialize(spec), ct);
        return Ok(spec);
    }

    [HttpGet("discover/searchdefaults")]
    public async Task<IActionResult> GetSearchDefaults(CancellationToken ct) =>
        Ok(SearchDefaultsSpec.Parse(await userSettings.GetAsync(DiscoverSearchDefaults, ct)));
    [HttpPut("discover/searchdefaults")]
    public async Task<IActionResult> SetSearchDefaults(SearchDefaultsSpec request, CancellationToken ct) {
        var spec = (request ?? SearchDefaultsSpec.Empty).Normalize();
        await userSettings.SetAsync(DiscoverSearchDefaults, spec.IsEmpty ? null : SearchDefaultsSpec.Serialize(spec), ct);
        return Ok(spec);
    }

    [HttpGet("tags")]
    public IActionResult Tags() {
        embeddings.EnsureSchema();
        var visible = embeddings.GetVocab().Values.Where(t => !t.IsSpoiler).OrderByDescending(t => t.SeriesCount)
            .DistinctBy(t => t.Name, OrdIgnoreCase)
            .ToList();

        var parents = visible.Select(t => ParentPath(t.NamePath)).Where(p => p.Length > 0)
            .ToHashSet(OrdIgnoreCase);
        return Ok(visible.Select(t => new TagOption(t.Name, ParentPath(t.NamePath), t.SeriesCount, t.NamePath.Length > 0 && parents.Contains(t.NamePath))));
    }

    public record TagOption(string Name, string Path, long Count, bool HasSubtags);
    [HttpGet("tags/levels")]
    public async Task<IActionResult> TagLevels(string? name = null, bool subtags = false, CancellationToken ct = default) {
        if (Blank(name) || vectorIndex.IsBuildingFromScratch) return Ok(new TagLevelsResponse(null));
        var index = await vectorIndex.GetAsync(ct);
        if (index is null) return Ok(new TagLevelsResponse(null));
        var within = index.Plan(await ScopeAsync(null, ct));
        var counts = index.LevelCounts(new CatalogueTerm(CatalogueRules.Tag, name!.Trim(), subtags), within);
        return Ok(new TagLevelsResponse(counts));
    }

    public record TagLevelsResponse(TermLevelCounts? Counts);
    static string ParentPath(string namePath) {
        var cut = namePath.LastIndexOf(" > ", Ordinal);
        return cut > 0 ? namePath[..cut] : "";
    }

    [HttpPost("discover/count")]
    public async Task<IActionResult> DiscoverCount(DiscoverFeedRequest request, CancellationToken ct) {
        var scoped = await ScopeAsync(request.Filters, ct);
        var exclude = await customRails.ExclusionsAsync(request.ExcludeOwned, request.ExcludeInteracted, ct);
        return Ok(new { count = await discover.CountAsync(request with { Filters = scoped }, ct, exclude) });
    }

    [HttpGet("discover/hidden")]
    public async Task<IActionResult> GetHidden(CancellationToken ct) =>
        Ok(HiddenContentSpec.Parse(await userSettings.GetAsync(DiscoverHidden, ct)));
    [HttpPut("discover/hidden")]
    public async Task<IActionResult> SetHidden(HiddenContentSpec request, CancellationToken ct) {
        var spec = (request ?? HiddenContentSpec.Empty).Normalize();
        await userSettings.SetAsync(DiscoverHidden, spec.IsEmpty ? null : HiddenContentSpec.Serialize(spec), ct);
        return Ok(spec);
    }

    [HttpGet("discover/following")]
    public async Task<IActionResult> GetFollowing(CancellationToken ct) =>
        Ok(FollowedCreatorsSpec.Parse(await userSettings.GetAsync(DiscoverFollowing, ct)));
    [HttpPut("discover/following")]
    public async Task<IActionResult> SetFollowing(FollowedCreatorsSpec request, CancellationToken ct) {
        var spec = (request ?? FollowedCreatorsSpec.Empty).Normalize();
        await userSettings.SetAsync(DiscoverFollowing, spec.IsEmpty ? null : FollowedCreatorsSpec.Serialize(spec), ct);
        return Ok(spec);
    }

    [HttpPost("discover/cohort")]
    public async Task<IActionResult> DiscoverCohort(CohortRailRequest? request, CancellationToken ct) {
        var filters = request?.Filters;
        if (filters is not null) {

            filters = Sanitize(filters) with { ContentRatings = ContentRating.Clamp(filters.ContentRatings, currentUser.MaxContentRating), };
        }
        if (filters is not null || await hidden.TermsAsync(ct) is { Count: > 0 })
            filters = await hidden.ApplyAsync(filters ?? RecommendationFilters.None, ct);
        var limit = Clamp(request?.Limit ?? 40, 1, 120);
        var rail = await readerCohortRail.GetAsync(currentUser, filters, limit, ct, request?.Cohort);
        return Ok(rail is null ? null : SlimRail(LocalizeRail(rail), keepDescriptions: 6));
    }

    public record CohortRailRequest(RecommendationFilters? Filters, int? Limit, int? Cohort = null);
    static int RailDepth(HashSet<long> suppressed, bool hasHidden) =>
        suppressed.Count > 0 || hasHidden ? DiscoverService.RefillRailSize : DiscoverService.RailSize;
    bool SharedRefresh(bool refresh) => refresh && currentUser.Has(MakiPermission.Admin);
    Task<RecommendationFilters> ScopeAsync(RecommendationFilters? filters, CancellationToken ct) =>
        hidden.ScopeAsync(filters, currentUser.MaxContentRating, ct);
    static RecommendationFilters Sanitize(RecommendationFilters? filters) => HiddenContentService.Sanitize(filters);
    DiscoverRail LocalizeRail(DiscoverRail rail) => rail with {
        Title = Localizer.Get(rail.Title, rail.TitleArgs),
        Subtitle = rail.Subtitle is null ? null : Localizer.Get(rail.Subtitle, rail.SubtitleArgs),
        SubtitleTitles = SubtitleTitlesFor(rail, Localizer)};
    internal static IReadOnlyList<string>? SubtitleTitlesFor(DiscoverRail rail, ILocalizer Localizer) =>
        rail.SubtitleTitles is null
            ? null
            : rail.SubtitleMore > 0
                ? [.. rail.SubtitleTitles, Localizer.Get("discover.rail.moreSeeds", new { count = rail.SubtitleMore })]
                : rail.SubtitleTitles;
    IReadOnlyList<DiscoverRail> LocalizeRails(IReadOnlyList<DiscoverRail> rails) => rails.Select(LocalizeRail).ToList();
    static DiscoverRail SlimRail(DiscoverRail rail, int keepDescriptions = 0) {
        var items = rail.Items;
        List<MangaBakaRecommendation>? copy = null;
        for (var i = 0; i < items.Count; i++) {
            var item = items[i];
            var slim = item.SlimForWire(keepDescription: i < keepDescriptions);
            if (!ReferenceEquals(slim, item) && copy is null) {
                copy = new List<MangaBakaRecommendation>(items.Count);
                for (var j = 0; j < i; j++) copy.Add(items[j]);
            }
            copy?.Add(slim);
        }
        return copy is null ? rail : rail with { Items = copy };
    }

    static IReadOnlyList<DiscoverRail> SlimRails(IReadOnlyList<DiscoverRail> rails, Func<DiscoverRail, int>? keepDescriptionsFor = null) =>
        rails.Select(r => SlimRail(r, keepDescriptionsFor?.Invoke(r) ?? 0)).ToList();
    static IReadOnlyList<DiscoverRail> FilterRails(IReadOnlyList<DiscoverRail> rails, HashSet<long> suppressed, Func<long, bool>? isHidden) {
        if (suppressed.Count == 0 && isHidden is null) return rails;
        return rails.Select(
        rail => rail with { Items = rail.Items.Where(x => !long.TryParse(x.ProviderId, out var id) || (!suppressed.Contains(id) && isHidden?.Invoke(id) != true)).Take(DiscoverService.RailSize).ToList() }).ToList();
    }

    [HttpGet("detail/{id:long}")]
    public async Task<IActionResult> Detail(long id, CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct)) return Fail("error.recommendation.localDbUnavailable");
        var detail = await store.GetDetailAsync(id, ct);
        if (detail is null) return NotFound();

        if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
            return ForbiddenMsg("error.preview.contentRating");

        var hintTask = readerCohorts.GetHintAsync(currentUser, id, ct);
        var resumeTask = animeResume.ForCatalogueAsync(id, detail.AnimeStart, detail.AnimeEnd, detail.TotalChapters, ct);
        var standingTask = scoreStandings.GetAsync(detail.Type, detail.Rating, ct);
        await Task.WhenAll(hintTask, resumeTask, standingTask);
        return Ok(detail with { ReaderHint = hintTask.Result, AnimeResume = resumeTask.Result, ScoreStanding = standingTask.Result, });
    }

    [HttpGet("score-shares")]
    public async Task<IActionResult> ScoreShares(CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct)) return Fail("error.recommendation.localDbUnavailable");
        var shares = await scoreStandings.GetSharesAsync(ct);
        return shares is null ? NoContent() : Ok(shares);
    }

    [HttpGet("reviews")]
    public async Task<IActionResult> SeriesReviews(int? malId, int? aniListId, int? kitsuId, CancellationToken ct) {

        if (ContentRating.Allowed(currentUser.MaxContentRating).Count < ContentRating.All.Length) {
            var checkedIds = new Dictionary<MangaBakaLocalStore.ExternalSource, int?> {
                [MangaBakaLocalStore.ExternalSource.MyAnimeList] = malId,
                [MangaBakaLocalStore.ExternalSource.AniList] = aniListId, [MangaBakaLocalStore.ExternalSource.Kitsu] = kitsuId};
            foreach (var (source, id) in checkedIds.ToList()) {
                if (id is not int externalId) continue;
                var ids = await store.GetIdsByExternalIdsAsync(source, [externalId], ct);
                var detail = ids.TryGetValue(externalId, out var seriesId) ? await store.GetDetailAsync(seriesId, ct) : null;
                if (detail is null) checkedIds[source] = null;
                else if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
                    return ForbiddenMsg("error.preview.contentRating");
            }
            malId = checkedIds[MangaBakaLocalStore.ExternalSource.MyAnimeList];
            aniListId = checkedIds[MangaBakaLocalStore.ExternalSource.AniList];
            kitsuId = checkedIds[MangaBakaLocalStore.ExternalSource.Kitsu];
        }
        return Ok(Localize(await seriesReviews.GetAsync(malId, aniListId, kitsuId, ct)));
    }

    [HttpGet("reviews/{id:long}")]
    public async Task<IActionResult> CatalogueReviews(long id, CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct)) return Fail("error.recommendation.localDbUnavailable");
        var detail = await store.GetDetailAsync(id, ct);
        if (detail is null) return NotFound();
        if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
            return ForbiddenMsg("error.preview.contentRating");
        return Ok(Localize(await seriesReviews.GetAsync(detail.MalId, detail.AniListId, detail.KitsuId, ct)));
    }

    SeriesReviews Localize(SeriesReviews found) => found with { Reviews = found.Reviews.Select(Localize).ToList(), QuickTakes = found.QuickTakes.Select(Localize).ToList() };

    MangaReview Localize(MangaReview review) => review with {
        Author = review.Author ?? Localizer.Get("discover.review.anonymousAuthor"),
        Tags = review.Tags.Select(t => Localizer.Get(t)).ToList(),
    };
}
