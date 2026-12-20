using System.Threading.Channels;
using Maki.Core.Http;

namespace Maki.Api.Tests;

public class SourceMatchServiceTests : IDisposable
{
    private const string Ippo = "Hajime no Ippo";
    private const string NearHit = "Hajime no Ipo";
    private const string DexUuid = "a1c7c817-4e59-43b7-9365-09675a149a6f";
    private readonly TestDb _db = new();
    private readonly FakeRelatedTitles _store = new();
    public void Dispose() => _db.Dispose();

    private SourceMatchService Svc(
        ISource[] sources,
        FakeAppSettings? settings = null,
        SourceAvailability? availability = null,
        MakiDbContext? context = null,
        SourceMatchSearchCache? searchCache = null,
        DownloadQueueService? queue = null) =>
        new(
            context ?? _db.NewContext(),
            new SourceRegistry(sources),
            settings ?? new FakeAppSettings(),
            availability ?? Sources.AllEnabled,
            new SourceExternalIdCache(TimeProvider.System),
            searchCache ?? new SourceMatchSearchCache(TimeProvider.System),
            _store.Provider(),
            NullLogger<SourceMatchService>.Instance,
            queue);

    private Task<List<string>> RunAutoMatch(int seriesId, params ISource[] sources) =>
        RunAutoMatch(seriesId, Sources.AllEnabled, null, sources);

    private Task<List<string>> RunAutoMatch(int seriesId, SourceAvailability availability, params ISource[] sources) =>
        RunAutoMatch(seriesId, availability, null, sources);

    private Task<List<string>> RunAutoMatch(int seriesId, IProgress<SourceMatchStep> progress, params ISource[] sources) =>
        RunAutoMatch(seriesId, Sources.AllEnabled, progress, sources);

    private Task<List<string>> RunAutoMatch(int seriesId, SourceAvailability availability, IProgress<SourceMatchStep>? progress, params ISource[] sources) =>
        RunAutoMatch(seriesId, availability, progress, new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, string.Join(",", sources.Select(s => s.Name))), sources);

    private async Task<List<string>> RunAutoMatch(int seriesId, SourceAvailability availability, IProgress<SourceMatchStep>? progress, FakeAppSettings appSettings, params ISource[] sources)
    {
        var context = _db.NewContext();
        var series = await context.Series.Include(s => s.SourceMappings).FirstAsync(s => s.Id == seriesId);
        return await Svc(sources, appSettings, availability, context).AutoMatchAsync(series, default, progress);
    }

    private static FakeSource Src(
        string name,
        Func<string, IReadOnlyList<SourceSeriesResult>> onSearch,
        Func<string, IReadOnlyDictionary<string, string>?>? onIds = null,
        IReadOnlyList<string>? langs = null) =>
        new() { Name = name, OnSearch = onSearch, OnExternalIds = onIds, SupportedLanguages = langs ?? ["en"] };

    private static FakeSource Src(string name, params SourceSeriesResult[] hits) => Src(name, _ => hits);

    private static FakeSource CrossRefTarget(string name = "mangadex", Func<string, IReadOnlyList<SourceSeriesResult>>? onSearch = null) =>
        new()
        {
            Name = name,
            OnSearch = onSearch ?? (_ => []),
            OnGetSeries = id => new SourceSeriesDetail(id, "Whatever The Site Calls It", $"https://{name}.test/{id}"),
        };

    private static SourceSeriesResult Hit(string title) => new("sid", title, "https://x.test/s");
    private static SourceSeriesResult Hit(string id, string title) => new(id, title, $"https://x.test/{id}");
    private static IReadOnlyDictionary<string, string> Ids(params (string, string?)[] ids) => SourceExternalIds.From(ids);
    private static SourceSeriesResult HitWithIds(string id, string title, params (string, string?)[] ids) => new(id, title, $"https://x.test/{id}", ExternalIds: Ids(ids));
    private static Action<Series> WithIds(int? mal = null, int? aniList = null) => s => { s.MalId = mal; s.AniListId = aniList; };
    private static FakeAppSettings LangOrder(string order, string langs) => new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, order).Set(SettingKeys.SourceLanguageOrder, langs);

    private static async Task<List<SourceCandidate>> Candidates(SourceMatchService service, Series series)
    {
        var found = Channel.CreateUnbounded<SourceCandidate>();
        await service.FindCandidatesAsync(series, found.Writer);
        return await found.Reader.ReadAllAsync().ToListAsync();
    }

    private List<SourceMapping> MappingsOf(int seriesId) => _db.Query(db => db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList());
    private List<SourceNearMiss> NearMissesOf(int seriesId) => _db.Query(db => db.SourceNearMisses.Where(n => n.SeriesId == seriesId).OrderBy(n => n.Id).ToList());

    private sealed class StepCollector : IProgress<SourceMatchStep>
    {
        private readonly List<SourceMatchStep> _steps = [];
        public void Report(SourceMatchStep value) { lock (_steps) { _steps.Add(value); } }
        public List<string> Named(SourceMatchState state) { lock (_steps) { return [.. _steps.Where(s => s.State == state).Select(s => s.SourceName)]; } }
    }

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    [Theory]
    [InlineData("Hajime no Ippo", "hajimenoippo")]
    [InlineData("Attack on Titan!", "attackontitan")]
    public void Normalize_strips_non_alphanumeric_and_lowercases(string input, string expected) =>
        Equal(expected, SourceMatchService.Normalize(input));

    [Fact]
    public void An_unset_priority_order_uses_the_measured_default_then_registration_order()
    {
        ISource[] all = [.. new[] { "unknown-b", "topmanhua", "unknown-a", "mangadex", "webtoons" }.Select(n => new FakeSource { Name = n })];
        Equal(["mangadex", "webtoons", "topmanhua", "unknown-b", "unknown-a"], SourceMatchService.OrderSources(all, null).Select(s => s.Name));
        Equal(["unknown-a", "unknown-b", "topmanhua", "mangadex", "webtoons"], SourceMatchService.OrderSources(all, "unknown-a").Select(s => s.Name));
    }

    [Fact]
    public async Task FindCandidates_ranks_like_auto_match_and_writes_nothing()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var service = Svc(
            [Src("first", Hit("a", Ippo)), Src("miss", Hit("b", "Something Else Entirely")), Src("second", Hit("c", Ippo))],
            new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, "second,miss,first"));
        var candidates = (await Candidates(service, new Series { Id = seriesId, Title = Ippo })).OrderBy(c => c.Priority).ToList();
        Equal(["second", "first"], candidates.Select(c => c.Source.Name));
        Equal(["c", "a"], candidates.Select(c => c.SourceSeriesId));
        Equal([1, 3], candidates.Select(c => c.Priority));
        Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Matching_skips_a_cooling_source_and_a_rate_limit_starts_its_cooldown()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        queue.EnterRateLimitCooldown("cooling", Mins(5));
        var searched = 0;
        var cooling = Src("cooling", _ => { searched++; return [Hit("a", Ippo)]; });
        var limited = Src("limited", _ => throw new RateLimitException("429", Mins(3)));
        Empty(await Candidates(Svc([cooling, limited], queue: queue), new Series { Id = seriesId, Title = Ippo }));
        Equal(0, searched);
        True(queue.CooldownRemaining("limited") > Mins(2));
    }

    [Fact]
    public async Task FindCandidates_hands_over_each_source_as_soon_as_its_search_settles()
    {
        var release = new TaskCompletionSource();
        var slow = new FakeSource { Name = "slow", OnSearchAsync = async (_, ct) => { await release.Task.WaitAsync(Secs(5), ct); return [Hit("a", Ippo)]; } };
        var fast = Src("fast", Hit("b", Ippo));
        var service = Svc([slow, fast], new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, "slow,fast"));
        var found = Channel.CreateUnbounded<SourceCandidate>();
        var run = service.FindCandidatesAsync(new Series { Title = Ippo }, found.Writer);
        Equal("fast", (await found.Reader.ReadAsync().AsTask().WaitAsync(Secs(5))).Source.Name);
        release.SetResult();
        await run;
        Equal(["slow"], await found.Reader.ReadAllAsync().Select(c => c.Source.Name).ToListAsync());
    }

    [Fact]
    public async Task Adding_after_a_preview_reuses_its_searches_and_retries_only_failed_sources()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: s => s.MangaBakaId = 42);
        int hitSearches = 0, missSearches = 0, flakySearches = 0;
        ISource[] sources =
        [
            Src("hit", _ => { hitSearches++; return [Hit("a", Ippo)]; }),
            Src("miss", _ => { missSearches++; return [Hit("b", "Something Else Entirely")]; }),
            Src("flaky", _ => ++flakySearches == 1 ? throw new HttpRequestException("blip") : [Hit("c", Ippo)]),
        ];
        var settings = new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, "hit,miss,flaky");
        var searchCache = new SourceMatchSearchCache(TimeProvider.System);
        SourceMatchService NewSvc() => Svc(sources, settings, searchCache: searchCache);
        await Candidates(NewSvc(), new Series { Title = Ippo, MangaBakaId = 42 });
        Equal(["hit", "flaky"], await NewSvc().AutoMatchAsync(await _db.NewContext().Series.FirstAsync(s => s.Id == seriesId)));
        Equal((1, 1, 2), (hitSearches, missSearches, flakySearches));
        await NewSvc().AutoMatchAsync(await _db.NewContext().Series.FirstAsync(s => s.Id == seriesId));
        Equal(2, missSearches);
    }

    [Fact]
    public async Task Language_order_ranks_a_Japanese_source_above_an_English_one()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var japanese = Src("senmanga", _ => [Hit(Ippo)], langs: ["ja"]);
        var english = Src("english", Hit(Ippo));
        var multi = new FakeSource { Name = "mangadex", SupportedLanguages = ["en", "ja"], Capabilities = SourceCapabilities.SupportsLanguageFilter, OnSearch = _ => [Hit(Ippo)] };
        await RunAutoMatch(seriesId, Sources.AllEnabled, null, LangOrder("english,mangadex,senmanga", "ja,en"), english, multi, japanese);
        var byName = MappingsOf(seriesId).ToDictionary(m => m.SourceName);
        Equal((1, 2, 3), (byName["mangadex"].Priority, byName["senmanga"].Priority, byName["english"].Priority));
        Equal("ja,en", byName["mangadex"].LanguageFilter);
        Null(byName["english"].LanguageFilter);
    }

    [Fact]
    public async Task A_source_publishing_no_enabled_language_is_never_searched()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var japanese = Src("senmanga", _ => [Hit(Ippo)], langs: ["ja"]);
        Equal(["english"], await RunAutoMatch(seriesId, Src("english", Hit(Ippo)), japanese));
        Equal(0, japanese.SearchCalls);
    }

    [Fact]
    public async Task An_edition_in_a_language_nobody_enabled_is_not_mapped()
    {
        var seriesId = _db.SeedSeries("The Infinite Mage");
        var webtoons = Src("webtoons", _ => [new SourceSeriesResult("fr/action/the-infinite-mage/10809", "The Infinite Mage", "https://x.test/tim", Language: "fr")], langs: ["en", "fr"]);
        Empty(await RunAutoMatch(seriesId, webtoons));
        Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task An_edition_in_an_enabled_language_is_mapped()
    {
        var seriesId = _db.SeedSeries("The Infinite Mage");
        var webtoons = Src("webtoons", _ => [new SourceSeriesResult("fr/action/the-infinite-mage/10809", "The Infinite Mage", "https://x.test/fr", Language: "fr"), new SourceSeriesResult("action/the-infinite-mage/1", "The Infinite Mage", "https://x.test/en", Language: "en")], langs: ["en", "fr"]);
        await RunAutoMatch(seriesId, Sources.AllEnabled, null, new FakeAppSettings().Set(SettingKeys.SourceLanguageOrder, "fr,en"), webtoons);
        Equal("fr/action/the-infinite-mage/10809", Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Theory]
    [InlineData(Ippo, null, "HAJIME NO IPPO", true)]
    [InlineData("Attack on Titan", "Shingeki no Kyojin", "Shingeki no Kyojin", true)]
    [InlineData(Ippo, null, "Hajime no Ippo: Fighting Spirit!", true)]
    [InlineData(Ippo, null, "Berserk", false)]
    [InlineData("Naruto Gaiden: The Seventh Hokage", null, "Naruto", false)]
    [InlineData("Naruto: The Seventh Hokage and the Scarlet Spring", "NARUTO", "Naruto", false)]
    public async Task Title_matching_cases(string title, string? originalTitle, string hitTitle, bool expected)
    {
        var seriesId = _db.SeedSeries(title, originalTitle: originalTitle);
        var mapped = await RunAutoMatch(seriesId, Src("fake", Hit(hitTitle)));
        if (expected)
        {
            Equal(["fake"], mapped);
            Equal("sid", Single(MappingsOf(seriesId)).SourceSeriesId);
        }
        else
        {
            Empty(mapped);
            Empty(MappingsOf(seriesId));
        }
    }

    [Theory]
    [InlineData("Tatsuki Fujimoto", true, "Jordzart", false)]
    [InlineData("Someone Else, Tatsuki Fujimoto", true, "FUJIMOTO Tatsuki / Assistant", true)]
    [InlineData(null, true, "Jordzart", false)]
    [InlineData("Tatsuki Fujimoto", false, "Somebody", true)]
    public async Task User_generated_and_catalogued_author_matching(string? storyAuthor, bool userGenerated, string hitAuthor, bool expected)
    {
        var seriesId = _db.SeedSeries("Look Back", configure: storyAuthor is null ? null : s => s.AuthorStory = storyAuthor);
        var src = Src("webtoons", new SourceSeriesResult("canvas/look-back/1", "Look Back", "https://x.test/lb", UserGenerated: userGenerated, Author: hitAuthor));
        var mapped = await RunAutoMatch(seriesId, src);
        Equal(expected ? ["webtoons"] : [], mapped);
    }

    [Fact]
    public async Task Parent_series_result_is_refused_when_MangaBaka_relates_it()
    {
        var seriesId = _db.SeedSeries("Call of the Night: Paradise Arc", configure: s => s.MangaBakaId = 7);
        _store.Related[7] = ["Call of the Night", "Yofukashi no Uta"];
        Empty(await RunAutoMatch(seriesId, Src("fake", Hit("parent", "Call of the Night"))));
        Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Parent_series_result_is_refused_when_the_parent_is_in_the_library()
    {
        _db.SeedSeries("Call of the Night");
        var seriesId = _db.SeedSeries("Call of the Night: Paradise Arc");
        Empty(await RunAutoMatch(seriesId, Src("fake", Hit("parent", "Call of the Night"))));
        Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task A_weaker_result_naming_the_series_wins_once_the_parent_is_refused()
    {
        var seriesId = _db.SeedSeries("Call of the Night: Paradise Arc", configure: s => s.MangaBakaId = 7);
        _store.Related[7] = ["Call of the Night"];
        var src = Src("fake", Hit("parent", "Call of the Night"), Hit("arc", "Call of the Night: Paradise Arc (Official Anthology Comic)"));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal("arc", Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task A_dump_that_cannot_be_read_matches_without_relations()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: s => s.MangaBakaId = 7);
        _store.Broken = true;
        Equal(["fake"], await RunAutoMatch(seriesId, Src("fake", Hit(Ippo))));
    }

    [Fact]
    public async Task A_preview_does_not_take_its_own_library_row_for_a_rival()
    {
        _db.SeedSeries("Call of the Night: Paradise Arc", configure: s => { s.MangaBakaId = 7; s.AltTitles = [new LocalizedTitle("Call of the Night: Paradise Arc Full Color", "en")]; });
        var src = Src("fake", Hit("colored", "Call of the Night: Paradise Arc Full Color"));
        Equal("colored", Single(await Candidates(Svc([src]), new Series { Title = "Call of the Night: Paradise Arc", MangaBakaId = 7 })).SourceSeriesId);
    }

    [Fact]
    public void A_preview_is_reused_under_the_same_rivals_in_any_order_only()
    {
        var series = new Series { Title = "Call of the Night: Paradise Arc" };
        var target = SourceMatchService.MatchTarget.For(series, ["Call of the Night", "Yofukashi no Uta"]);
        True(target.SameAs(SourceMatchService.MatchTarget.For(series, ["Yofukashi no Uta", "Call of the Night"])));
        False(target.SameAs(SourceMatchService.MatchTarget.For(series, ["Call of the Night"])));
    }

    [Theory]
    [InlineData("Call of the Night", "Call of the Night")]
    [InlineData("Call of the Night: Paradise Arc", null)]
    [InlineData("Yofukashi no Uta", "Yofukashi no Uta")]
    [InlineData("Something Else Entirely", null)]
    public void NamesRival_blames_a_rival_only_when_it_outscores_the_series(string resultTitle, string? expected) =>
        Equal(expected, SourceMatchService.NamesRival(["Call of the Night: Paradise Arc", "Yofukashi no Uta: The Paradise Arc"], ["Call of the Night", "Yofukashi no Uta"], resultTitle));

    [Fact]
    public async Task Already_mapped_source_is_skipped_without_searching()
    {
        var seriesId = _db.SeedSeries(Ippo, mappings: new SourceMapping { SourceName = "fake", SourceSeriesId = "existing", Url = "https://fake.test/s" });
        var src = Src("fake", Hit(Ippo));
        Empty(await RunAutoMatch(seriesId, src));
        Equal(0, src.SearchCalls);
        Equal("existing", Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task Globally_disabled_source_is_not_auto_mapped()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var off = Src("off", Hit(Ippo));
        Equal(["on"], await RunAutoMatch(seriesId, Sources.Disabled("off"), off, Src("on", Hit(Ippo))));
        Equal(0, off.SearchCalls);
    }

    [Fact]
    public async Task Disabling_a_source_does_not_renumber_the_priorities_around_it()
    {
        var seriesId = _db.SeedSeries(Ippo);
        await RunAutoMatch(seriesId, Sources.Disabled("first"), Src("first", Hit(Ippo)), Src("second", Hit(Ippo)));
        Equal(2, Single(MappingsOf(seriesId)).Priority);
    }

    [Fact]
    public async Task Source_error_is_swallowed_and_leaves_the_series_unmapped()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var steps = new StepCollector();
        Equal(["ok"], await RunAutoMatch(seriesId, steps, Src("boom", _ => throw new InvalidOperationException("down")), Src("ok", Hit(Ippo))));
        Equal(["boom"], steps.Named(SourceMatchState.Failed));
    }

    [Fact]
    public async Task Cross_id_match_accepts_a_result_whose_title_would_never_score()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", configure: WithIds(mal: 23390));
        var src = Src("fake", _ => [Hit("a", "Shingeki no Kyojin")], _ => Ids((ExternalIdService.Mal, "23390")));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal("a", Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task Cross_id_mismatch_drops_a_result_the_title_pass_would_have_taken()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var src = Src("fake", _ => [Hit("wrong", Ippo), Hit("right", Ippo)], id => Ids((ExternalIdService.Mal, id == "right" ? "13" : "999")));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal("right", Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task A_single_agreeing_service_wins_over_one_that_disagrees()
    {
        var seriesId = _db.SeedSeries("Berserk", configure: WithIds(mal: 2, aniList: 30002));
        var src = Src("fake", _ => [Hit("a", "Something Else Entirely")], _ => Ids((ExternalIdService.Mal, "2"), (ExternalIdService.AniList, "40404")));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
    }

    [Fact]
    public async Task Search_carried_ids_are_used_without_any_lookup()
    {
        var seriesId = _db.SeedSeries("One Piece", configure: WithIds(mal: 13));
        var src = Src("fake", _ => [HitWithIds("a", "Wan Pisu", (ExternalIdService.Mal, "13"))], _ => throw new InvalidOperationException("must not be called"));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal(0, src.ExternalIdCalls);
    }

    [Fact]
    public async Task A_series_with_no_cross_ids_costs_no_lookups()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var src = Src("fake", _ => [Hit(Ippo)], _ => Ids((ExternalIdService.Mal, "13")));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal(0, src.ExternalIdCalls);
    }

    [Fact]
    public async Task Lookups_are_capped_and_go_to_the_closest_titles_first()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var looked = new List<string>();
        var src = Src("fake", _ => [Hit("far1", "Completely Unrelated One"), Hit("far2", "Completely Unrelated Two"), Hit("far3", "Completely Unrelated Three"), Hit("near", "Hajime no Ippo: Fighting Spirit!"), Hit("exact", Ippo)], id => { looked.Add(id); return null; });
        await RunAutoMatch(seriesId, src);
        Equal(3, src.ExternalIdCalls);
        Equal(["exact", "near"], looked.Take(2));
    }

    [Fact]
    public async Task A_failed_lookup_still_leaves_the_title_pass_to_match()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var src = Src("fake", _ => [Hit("a", Ippo)], _ => throw new HttpRequestException("site down"));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal("a", Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task A_source_publishing_no_ids_falls_through_to_the_title_pass()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var src = Src("fake", Hit("a", Ippo));
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Equal(1, src.ExternalIdCalls);
    }

    [Fact]
    public async Task Every_result_ruled_out_by_id_leaves_the_series_unmapped()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var src = Src("fake", _ => [Hit("a", Ippo)], _ => Ids((ExternalIdService.Mal, "999")));
        Empty(await RunAutoMatch(seriesId, src));
        Empty(MappingsOf(seriesId));
    }

    private FakeSource ConfirmingMalAndDex(string name = "fake", string dex = DexUuid) =>
        Src(name, _ => [Hit("a", Ippo)], _ => Ids((ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, dex)));

    [Fact]
    public async Task A_confirmed_match_maps_a_source_whose_own_search_found_nothing()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        Equal(["fake", "mangadex"], await RunAutoMatch(seriesId, ConfirmingMalAndDex(), CrossRefTarget()));
        var seeded = Single(MappingsOf(seriesId), m => m.SourceName == "mangadex");
        Equal((DexUuid, $"https://mangadex.test/{DexUuid}"), (seeded.SourceSeriesId, seeded.Url));
    }

    [Fact]
    public async Task Ids_from_a_title_only_match_are_not_spent_on_another_source()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var confirming = Src("fake", HitWithIds("a", Ippo, (ExternalIdService.MangaDex, DexUuid)));
        var target = CrossRefTarget();
        Equal(["fake"], await RunAutoMatch(seriesId, confirming, target));
        Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_source_that_found_its_own_entry_keeps_it()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var confirming = Src("fake", _ => [Hit("a", Ippo)], _ => Ids((ExternalIdService.Mal, "13"), (ExternalIdService.WeebCentral, "01BAREULID")));
        var target = CrossRefTarget("weebcentral", _ => [Hit("01BAREULID/Hajime-no-Ippo", Ippo)]);
        Equal(["fake", "weebcentral"], await RunAutoMatch(seriesId, confirming, target));
        Equal("01BAREULID/Hajime-no-Ippo", Single(MappingsOf(seriesId), m => m.SourceName == "weebcentral").SourceSeriesId);
        Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_cross_reference_that_no_longer_resolves_is_dropped()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var target = new FakeSource { Name = "mangadex", OnSearch = _ => [], OnGetSeries = _ => throw new HttpRequestException("404") };
        Equal(["fake"], await RunAutoMatch(seriesId, ConfirmingMalAndDex(), target));
        DoesNotContain(MappingsOf(seriesId), m => m.SourceName == "mangadex");
    }

    [Fact]
    public async Task A_globally_disabled_source_is_not_seeded_either()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var target = CrossRefTarget();
        Equal(["fake"], await RunAutoMatch(seriesId, Sources.Disabled("mangadex"), ConfirmingMalAndDex(), target));
        Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_seeded_mapping_takes_its_place_in_the_priority_order()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        await RunAutoMatch(seriesId, ConfirmingMalAndDex(), CrossRefTarget());
        Equal(2, Single(MappingsOf(seriesId), m => m.SourceName == "mangadex").Priority);
    }

    [Fact]
    public async Task Cross_references_from_search_survive_a_match_confirmed_by_lookup()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var confirming = Src("fake", _ => [HitWithIds("a", "Something Else", (ExternalIdService.WeebCentral, "01BAREULID"))], _ => Ids((ExternalIdService.Mal, "13")));
        Equal(["fake", "weebcentral"], await RunAutoMatch(seriesId, confirming, CrossRefTarget("weebcentral")));
        Equal("01BAREULID", Single(MappingsOf(seriesId), m => m.SourceName == "weebcentral").SourceSeriesId);
    }

    [Fact]
    public async Task An_id_for_a_service_that_is_not_a_source_seeds_nothing()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        var mal = CrossRefTarget("mal");
        Equal(["fake"], await RunAutoMatch(seriesId, Src("fake", _ => [Hit("a", Ippo)], _ => Ids((ExternalIdService.Mal, "13"))), mal));
        Equal(0, mal.GetSeriesCalls);
    }

    [Fact]
    public async Task The_highest_ranked_source_wins_a_disagreement_about_a_cross_reference()
    {
        var seriesId = _db.SeedSeries(Ippo, configure: WithIds(mal: 13));
        await RunAutoMatch(seriesId, ConfirmingMalAndDex("first"), ConfirmingMalAndDex("second", "ffffffff-0000-0000-0000-000000000000"), CrossRefTarget());
        Equal(DexUuid, Single(MappingsOf(seriesId), m => m.SourceName == "mangadex").SourceSeriesId);
    }

    [Fact]
    public async Task A_short_title_is_not_mapped_to_a_longer_one_that_merely_contains_it()
    {
        var seriesId = _db.SeedSeries("High School Boy");
        Empty(await RunAutoMatch(seriesId, Src("fake", Hit("a", "She's Adopted a High School Boy!"), Hit("b", "Magic, High School, and a Boy"))));
        Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Sources_are_searched_at_the_same_time()
    {
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        async Task<IReadOnlyList<SourceSeriesResult>> WaitForTheOther(string _, CancellationToken __)
        {
            if (Interlocked.Increment(ref arrived) == 2) { bothStarted.TrySetResult(); }
            await bothStarted.Task.WaitAsync(Secs(10));
            return [Hit(Ippo)];
        }
        var seriesId = _db.SeedSeries(Ippo);
        Equal(["first", "second"], await RunAutoMatch(seriesId, new FakeSource { Name = "first", OnSearchAsync = WaitForTheOther }, new FakeSource { Name = "second", OnSearchAsync = WaitForTheOther }));
    }

    [Fact]
    public async Task A_slow_source_does_not_hold_back_the_ones_queued_behind_it()
    {
        const int fastCount = 9;
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var everyFastFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = 0;
        var slow = new FakeSource { Name = "slow", OnSearchAsync = async (_, _) => { await releaseSlow.Task.WaitAsync(Secs(10)); return [Hit(Ippo)]; } };
        var fast = Enumerable.Range(0, fastCount).Select(i => new FakeSource { Name = $"fast{i}", OnSearchAsync = (_, _) => { if (Interlocked.Increment(ref finished) == fastCount) { everyFastFinished.TrySetResult(); } return FromResult<IReadOnlyList<SourceSeriesResult>>([Hit(Ippo)]); } }).ToArray();
        var matching = RunAutoMatch(_db.SeedSeries(Ippo), [slow, .. fast]);
        await everyFastFinished.Task.WaitAsync(Secs(10));
        releaseSlow.SetResult();
        Equal(fastCount + 1, (await matching).Count);
    }

    [Fact]
    public async Task Progress_names_every_source_up_front_then_says_what_each_one_did()
    {
        var steps = new StepCollector();
        Equal(["found"], await RunAutoMatch(_db.SeedSeries(Ippo), steps, Src("found", Hit(Ippo)), Src("nothing", Hit("Something Else Entirely"))));
        Equal(["found", "nothing"], steps.Named(SourceMatchState.Searching));
        Equal(["found"], steps.Named(SourceMatchState.Matched));
        Equal(["nothing"], steps.Named(SourceMatchState.NoMatch));
    }

    [Fact]
    public async Task A_source_is_reported_as_no_match_before_a_cross_reference_can_seed_it()
    {
        var steps = new StepCollector();
        Equal(["fake", "mangadex"], await RunAutoMatch(_db.SeedSeries(Ippo, configure: WithIds(mal: 13)), steps, ConfirmingMalAndDex(), CrossRefTarget()));
        Equal(["fake", "mangadex"], steps.Named(SourceMatchState.Searching));
        Equal(["mangadex"], steps.Named(SourceMatchState.NoMatch));
    }

    [Fact]
    public async Task A_fast_no_hit_is_reported_while_a_slow_source_is_still_searching()
    {
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new FakeSource { Name = "slow", OnSearchAsync = async (_, _) => { await releaseSlow.Task.WaitAsync(Secs(10)); return [Hit(Ippo)]; } };
        var nothing = new FakeSource { Name = "nothing", OnSearchAsync = (_, _) => FromResult<IReadOnlyList<SourceSeriesResult>>([]) };
        var steps = new StepCollector();
        var noHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new CallbackProgress<SourceMatchStep>(step => { steps.Report(step); if (step.SourceName == "nothing" && step.State == SourceMatchState.NoMatch) { noHit.TrySetResult(); } });
        var matching = RunAutoMatch(_db.SeedSeries(Ippo), progress, slow, nothing);
        await noHit.Task.WaitAsync(Secs(10));
        False(matching.IsCompleted);
        releaseSlow.SetResult();
        await matching;
        Equal(["nothing"], steps.Named(SourceMatchState.NoMatch));
    }

    [Fact]
    public async Task A_native_script_original_title_is_kept_and_searched_on_a_Japanese_source()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人");
        var queries = new List<string>();
        var japanese = Src("senmanga", q => { lock (queries) { queries.Add(q); } return q == "進撃の巨人" ? [Hit("jp1", "進撃の巨人")] : []; }, langs: ["ja"]);
        Equal(["senmanga"], await RunAutoMatch(seriesId, Sources.AllEnabled, null, LangOrder("senmanga", "ja,en"), japanese));
        Equal(["Attack on Titan", "進撃の巨人"], queries);
    }

    [Fact]
    public async Task The_alt_title_in_the_sources_language_is_searched_before_the_original_title()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人", configure: s => s.AltTitles = [new LocalizedTitle("Shingeki no Kyojin", "ja-Latn"), new LocalizedTitle("进击的巨人", "zh-Hans")]);
        var queries = new List<string>();
        var chinese = Src("baozi", q => { lock (queries) { queries.Add(q); } return q == "进击的巨人" ? [Hit("zh1", "进击的巨人")] : []; }, langs: ["zh-Hans"]);
        Equal(["baozi"], await RunAutoMatch(seriesId, Sources.AllEnabled, null, LangOrder("baozi", "zh-Hans,en"), chinese));
        Equal(["Attack on Titan", "进击的巨人"], queries);
    }

    [Fact]
    public async Task A_source_that_publishes_English_is_searched_once()
    {
        var english = Src("english", _ => []);
        await RunAutoMatch(_db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人"), english);
        Equal(1, english.SearchCalls);
    }

    [Fact]
    public async Task An_English_source_is_searched_for_the_other_English_titles_when_the_main_one_finds_nothing()
    {
        var seriesId = _db.SeedSeries("And So, Spring Arrives", originalTitle: "かくして季節はアオを知る", configure: s => s.AltTitles = [new LocalizedTitle("Kakushite Kisetsu wa Ao o Shiru", "ja-Latn"), new LocalizedTitle("Thus, the Seasons Learn of Blue", "en")]);
        var queries = new List<string>();
        var english = Src("english", q => { lock (queries) { queries.Add(q); } return q == "Thus, the Seasons Learn of Blue" ? [Hit("e1", "Thus, the Seasons Learn of Blue")] : []; });
        Equal(["english"], await RunAutoMatch(seriesId, english));
        Equal(["And So, Spring Arrives", "Thus, the Seasons Learn of Blue"], queries);
    }

    [Fact]
    public async Task A_result_under_an_English_alt_title_is_accepted_from_the_main_search()
    {
        var seriesId = _db.SeedSeries("And So, Spring Arrives", configure: s => s.AltTitles = [new LocalizedTitle("Thus, the Seasons Learn of Blue", "en")]);
        var english = Src("english", Hit("e1", "Thus, the Seasons Learn of Blue"));
        Equal(["english"], await RunAutoMatch(seriesId, english));
        Equal(1, english.SearchCalls);
    }

    [Fact]
    public async Task A_result_listing_the_romaji_and_English_titles_together_is_accepted()
    {
        var seriesId = _db.SeedSeries("Shut Up, Takamori!", originalTitle: "高森くんを黙らせたいっ!!", configure: s => s.AltTitles = [new LocalizedTitle("I Wanna Shut Up Takamori-kun!!", "en"), new LocalizedTitle("Takamori-kun wo Damarasetai!!", "ja-Latn")]);
        Equal(["pill"], await RunAutoMatch(seriesId, Src("pill", Hit("p1", "Takamori-kun wo Damarasetai!! I Wanna Shut Up Takamori-kun!!"))));
        Empty(NearMissesOf(seriesId));
    }

    [Theory]
    [InlineData("Takamori-kun wo Damarasetai!! I Wanna Shut Up Takamori-kun!!", true)]
    [InlineData("I Wanna Shut Up Takamori-kun!! Takamori-kun wo Damarasetai!!", true)]
    [InlineData("Takamori-kun wo Damarasetai!! 2", false)]
    [InlineData("Takamori-kun wo Damarasetai!! Another Story", false)]
    [InlineData("I Wanna Shut Up Takamori-kun!!", false)]
    public void Only_two_of_the_series_titles_run_together_count_as_joined(string result, bool joined) =>
        Equal(joined, SourceMatchService.JoinsTwoOfItsTitles(["Shut Up, Takamori!", "I Wanna Shut Up Takamori-kun!!", "Takamori-kun wo Damarasetai!!"], result));

    [Fact]
    public async Task At_most_two_English_alt_titles_are_searched()
    {
        var seriesId = _db.SeedSeries("Main Title", configure: s => s.AltTitles = [new LocalizedTitle("main title", "en"), new LocalizedTitle("First Other", "en"), new LocalizedTitle("Second Other", "en-us"), new LocalizedTitle("Third Other", "en")]);
        var english = Src("english", _ => []);
        await RunAutoMatch(seriesId, english);
        Equal(3, english.SearchCalls);
    }

    [Fact]
    public async Task A_Japanese_source_the_English_title_already_finds_is_searched_once()
    {
        var japanese = Src("senmanga", _ => [Hit("jp1", "Attack on Titan")], langs: ["ja"]);
        Equal(["senmanga"], await RunAutoMatch(_db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人"), Sources.AllEnabled, null, LangOrder("senmanga", "ja,en"), japanese));
        Equal(1, japanese.SearchCalls);
    }

    [Fact]
    public async Task A_Latin_script_source_is_not_searched_for_the_native_title()
    {
        var spanish = Src("olympus", _ => [], langs: ["es"]);
        await RunAutoMatch(_db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人"), Sources.AllEnabled, null, LangOrder("olympus", "es,en"), spanish);
        Equal(1, spanish.SearchCalls);
    }

    [Theory]
    [InlineData("Shingeki no Kyojin", "Shingeki no Kyoujin", true)]
    [InlineData("Call of the Night", "Call to the Knight", true)]
    [InlineData("Boku no Hero Academia", "My Hero Academia", true)]
    [InlineData("Mob Psycho 100", "Mob Psycho Hundred", true)]
    [InlineData("Kaguya-sama wa Kokurasetai", "Kaguya-sama: Love is War", true)]
    [InlineData("Yotsuba&!", "Yotsuba to!", true)]
    [InlineData("Blue Lock", "Blue Period", false)]
    [InlineData("Chainsaw Man", "Chain Mail Man", false)]
    [InlineData("Sakamoto Days", "Sakamoto desu ga", false)]
    [InlineData("A Sign of Affection", "A Sign of Love", false)]
    [InlineData("Witch Hat Atelier", "Witch Watch", false)]
    [InlineData("One Piece", "One Punch Man", false)]
    [InlineData("Kingdom", "King of the Hill", false)]
    [InlineData("Dandadan", "Dan Machi", false)]
    public void SharesItsWords_cases(string ours, string theirs, bool expected) =>
        Equal(expected, SourceMatchService.SharesItsWords(ours, theirs));

    [Theory]
    [InlineData("Blue Lock", "Blue Period")]
    [InlineData(Ippo, "Berserk")]
    public async Task Unrelated_results_leave_no_suggestion(string title, string hit)
    {
        var seriesId = _db.SeedSeries(title);
        await RunAutoMatch(seriesId, Src("fake", Hit("other", hit)));
        Empty(NearMissesOf(seriesId));
    }

    [Fact]
    public async Task A_result_just_under_the_threshold_is_kept_as_a_suggestion_and_not_linked()
    {
        var seriesId = _db.SeedSeries(Ippo);
        var src = Src("fake", Hit("far", "Berserk"), new SourceSeriesResult("near", NearHit, "https://x.test/near", CoverUrl: "https://x.test/c.jpg", Description: "A boxer rises.", Author: "Morikawa", Language: "en"));
        Empty(await RunAutoMatch(seriesId, src));
        Empty(MappingsOf(seriesId));
        var near = Single(NearMissesOf(seriesId));
        Equal(("fake", "near", NearHit, "https://x.test/c.jpg", "A boxer rises."), (near.SourceName, near.SourceSeriesId, near.Title, near.CoverUrl, near.Description));
        Null(near.DismissedAt);
    }

    [Fact]
    public async Task A_dismissed_suggestion_is_not_offered_again_but_a_different_one_is()
    {
        var seriesId = _db.SeedSeries(Ippo);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var src = Src("fake", q => search(q));
        await RunAutoMatch(seriesId, src);
        _db.Do(db => db.SourceNearMisses.Single().DismissedAt = DateTime.UtcNow);
        await RunAutoMatch(seriesId, src);
        NotNull(Single(NearMissesOf(seriesId)).DismissedAt);
        search = _ => [Hit("near", NearHit), Hit("other", "Hajime no Ippou")];
        await RunAutoMatch(seriesId, src);
        var all = NearMissesOf(seriesId);
        Equal(2, all.Count);
        Equal("other", Single(all, n => n.DismissedAt is null).SourceSeriesId);
    }

    [Fact]
    public async Task A_rematch_replaces_a_stale_suggestion_and_clears_it_when_the_source_now_matches()
    {
        var seriesId = _db.SeedSeries(Ippo);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var src = Src("fake", q => search(q));
        await RunAutoMatch(seriesId, src);
        Single(NearMissesOf(seriesId));
        search = _ => [Hit("gone", "Berserk")];
        await RunAutoMatch(seriesId, src);
        Empty(NearMissesOf(seriesId));
        search = _ => [Hit("near", NearHit)];
        await RunAutoMatch(seriesId, src);
        Single(NearMissesOf(seriesId));
        search = _ => [Hit("hit", Ippo)];
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        Empty(NearMissesOf(seriesId));
    }

    [Fact]
    public async Task A_dismissal_outlives_the_source_being_matched()
    {
        var seriesId = _db.SeedSeries(Ippo);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var src = Src("fake", q => search(q));
        await RunAutoMatch(seriesId, src);
        _db.Do(db => db.SourceNearMisses.Single().DismissedAt = DateTime.UtcNow);
        search = _ => [Hit("hit", Ippo)];
        Equal(["fake"], await RunAutoMatch(seriesId, src));
        NotNull(Single(NearMissesOf(seriesId)).DismissedAt);
    }

    [Fact]
    public async Task A_failed_search_keeps_the_suggestion_it_already_had()
    {
        var seriesId = _db.SeedSeries(Ippo);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var src = Src("fake", q => search(q));
        await RunAutoMatch(seriesId, src);
        search = _ => throw new HttpRequestException("down");
        await RunAutoMatch(seriesId, src);
        Single(NearMissesOf(seriesId));
    }
}
