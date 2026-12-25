using System.Threading.Channels;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Covers title normalization and the auto-mapping rules in <see cref="SourceMatchService"/>:
/// title-similarity matching (<see cref="Maki.Core.Scrobbling.ScrobbleMatching"/>) against both
/// title and original title, subtitle-variant acceptance, and the guards that leave a series
/// unmapped (no match above threshold, already mapped, source error).
/// </summary>
public class SourceMatchServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeRelatedTitles _store = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("Hajime no Ippo", "hajimenoippo")]
    [InlineData("Attack on Titan!", "attackontitan")]
    public void Normalize_strips_non_alphanumeric_and_lowercases(string input, string expected) =>
        Assert.Equal(expected, SourceMatchService.Normalize(input));

    private Task<List<string>> RunAutoMatch(int seriesId, params ISource[] sources) =>
        RunAutoMatch(seriesId, Sources.AllEnabled, sources);

    private Task<List<string>> RunAutoMatch(
        int seriesId, SourceAvailability availability, params ISource[] sources) =>
        RunAutoMatch(seriesId, availability, null, sources);

    private Task<List<string>> RunAutoMatch(
        int seriesId, IProgress<SourceMatchStep> progress, params ISource[] sources) =>
        RunAutoMatch(seriesId, Sources.AllEnabled, progress, sources);

    private Task<List<string>> RunAutoMatch(
        int seriesId, SourceAvailability availability, IProgress<SourceMatchStep>? progress,
        params ISource[] sources) =>
        // Pinned to the order given, so a fake named after a real source isn't reordered by the
        // shipped default priority order.
        RunAutoMatch(seriesId, availability, progress,
            new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, string.Join(",", sources.Select(s => s.Name))),
            sources);

    [Fact]
    public void An_unset_priority_order_uses_the_measured_default_then_registration_order()
    {
        ISource[] all = [.. new[] { "unknown-b", "topmanhua", "unknown-a", "mangadex", "webtoons" }
            .Select(name => new FakeSource { Name = name })];

        Assert.Equal(["mangadex", "webtoons", "topmanhua", "unknown-b", "unknown-a"],
            SourceMatchService.OrderSources(all, null).Select(s => s.Name));
        Assert.Equal(["unknown-a", "unknown-b", "topmanhua", "mangadex", "webtoons"],
            SourceMatchService.OrderSources(all, "unknown-a").Select(s => s.Name));
    }

    private async Task<List<string>> RunAutoMatch(
        int seriesId, SourceAvailability availability, IProgress<SourceMatchStep>? progress,
        FakeAppSettings appSettings, params ISource[] sources)
    {
        var context = _db.NewContext();
        var series = await context.Series.Include(s => s.SourceMappings).FirstAsync(s => s.Id == seriesId);
        var service = new SourceMatchService(
            context, new SourceRegistry(sources), appSettings, availability,
            new SourceExternalIdCache(TimeProvider.System), new SourceMatchSearchCache(TimeProvider.System),
            _store.Provider(), NullLogger<SourceMatchService>.Instance);
        return await service.AutoMatchAsync(series, default, progress);
    }

    /// <summary>
    /// Collects progress on the calling thread. <see cref="Progress{T}"/> posts each callback to the
    /// thread pool, which would let the assertions run before the last step arrived.
    /// </summary>
    private sealed class StepCollector : IProgress<SourceMatchStep>
    {
        private readonly List<SourceMatchStep> _steps = [];

        public void Report(SourceMatchStep value)
        {
            lock (_steps)
            {
                _steps.Add(value);
            }
        }

        /// <summary>Names reported in <paramref name="state"/>, in the order they arrived.</summary>
        public List<string> Named(SourceMatchState state)
        {
            lock (_steps)
            {
                return _steps.Where(s => s.State == state).Select(s => s.SourceName).ToList();
            }
        }
    }

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private static SourceSeriesResult Hit(string title) =>
        new(SourceSeriesId: "sid", Title: title, Url: "https://x.test/s");

    private static SourceSeriesResult Hit(string id, string title) =>
        new(SourceSeriesId: id, Title: title, Url: $"https://x.test/{id}");

    /// <summary>A hit whose tracker ids arrived with the search response, as MangaDex's do.</summary>
    private static SourceSeriesResult HitWithIds(string id, string title, params (string, string?)[] ids) =>
        new(SourceSeriesId: id, Title: title, Url: $"https://x.test/{id}",
            ExternalIds: SourceExternalIds.From(ids));

    private static Action<Series> WithIds(int? mal = null, int? aniList = null) =>
        series =>
        {
            series.MalId = mal;
            series.AniListId = aniList;
        };

    private static async Task<List<SourceCandidate>> Candidates(SourceMatchService service, Series series)
    {
        var found = Channel.CreateUnbounded<SourceCandidate>();
        await service.FindCandidatesAsync(series, found.Writer);
        return await found.Reader.ReadAllAsync().ToListAsync();
    }

    private List<SourceMapping> MappingsOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
    }

    [Fact]
    public async Task FindCandidates_ranks_like_auto_match_and_writes_nothing()
    {
        // The Discover preview asks for candidates on a series that was never saved, so the search
        // must not need the row and must not leave mappings behind for one that does exist.
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var first = new FakeSource { Name = "first", OnSearch = _ => [Hit("a", "Hajime no Ippo")] };
        var miss = new FakeSource { Name = "miss", OnSearch = _ => [Hit("b", "Something Else Entirely")] };
        var second = new FakeSource { Name = "second", OnSearch = _ => [Hit("c", "Hajime no Ippo")] };
        var appSettings = new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, "second,miss,first");

        var context = _db.NewContext();
        var service = new SourceMatchService(
            context, new SourceRegistry([first, miss, second]), appSettings, Sources.AllEnabled,
            new SourceExternalIdCache(TimeProvider.System), new SourceMatchSearchCache(TimeProvider.System),
            _store.Provider(), NullLogger<SourceMatchService>.Instance);

        var candidates = (await Candidates(service, new Series { Id = seriesId, Title = "Hajime no Ippo" }))
            .OrderBy(c => c.Priority)
            .ToList();

        Assert.Equal(["second", "first"], candidates.Select(c => c.Source.Name));
        Assert.Equal(["c", "a"], candidates.Select(c => c.SourceSeriesId));
        Assert.Equal([1, 3], candidates.Select(c => c.Priority));
        Assert.Empty(MappingsOf(seriesId));
    }

    // Matching searched a source still cooling down after a 429, and a 429 during matching never started the
    // cooldown that downloads and syncs respect (known item SM6).
    [Fact]
    public async Task Matching_skips_a_cooling_source_and_a_rate_limit_starts_its_cooldown()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        queue.EnterRateLimitCooldown("cooling", TimeSpan.FromMinutes(5));
        var searched = 0;
        var cooling = new FakeSource
        {
            Name = "cooling",
            OnSearch = _ =>
            {
                searched++;
                return [Hit("a", "Hajime no Ippo")];
            },
        };
        var limited = new FakeSource
        {
            Name = "limited", OnSearch = _ => throw new RateLimitException("429", TimeSpan.FromMinutes(3)),
        };

        var context = _db.NewContext();
        var service = new SourceMatchService(
            context, new SourceRegistry([cooling, limited]), new FakeAppSettings(), Sources.AllEnabled,
            new SourceExternalIdCache(TimeProvider.System), new SourceMatchSearchCache(TimeProvider.System),
            _store.Provider(), NullLogger<SourceMatchService>.Instance, queue);

        var candidates = await Candidates(service, new Series { Id = seriesId, Title = "Hajime no Ippo" });

        Assert.Empty(candidates);
        Assert.Equal(0, searched);
        Assert.True(queue.CooldownRemaining("limited") > TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task FindCandidates_hands_over_each_source_as_soon_as_its_search_settles()
    {
        var release = new TaskCompletionSource();
        var slow = new FakeSource
        {
            Name = "slow",
            OnSearchAsync = async (_, ct) =>
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return [Hit("a", "Hajime no Ippo")];
            }
        };
        var fast = new FakeSource { Name = "fast", OnSearch = _ => [Hit("b", "Hajime no Ippo")] };
        var service = new SourceMatchService(
            _db.NewContext(), new SourceRegistry([slow, fast]),
            new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, "slow,fast"), Sources.AllEnabled,
            new SourceExternalIdCache(TimeProvider.System), new SourceMatchSearchCache(TimeProvider.System),
            _store.Provider(), NullLogger<SourceMatchService>.Instance);

        var found = Channel.CreateUnbounded<SourceCandidate>();
        var run = service.FindCandidatesAsync(new Series { Title = "Hajime no Ippo" }, found.Writer);

        var first = await found.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("fast", first.Source.Name);

        release.SetResult();
        await run;
        Assert.Equal(["slow"], await found.Reader.ReadAllAsync().Select(c => c.Source.Name).ToListAsync());
    }

    [Fact]
    public async Task Adding_after_a_preview_reuses_its_searches_and_retries_only_failed_sources()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MangaBakaId = 42);
        var hitSearches = 0;
        var missSearches = 0;
        var flakySearches = 0;
        var hit = new FakeSource
        {
            Name = "hit",
            OnSearch = _ => { hitSearches++; return [Hit("a", "Hajime no Ippo")]; }
        };
        var miss = new FakeSource
        {
            Name = "miss",
            OnSearch = _ => { missSearches++; return [Hit("b", "Something Else Entirely")]; }
        };
        var flaky = new FakeSource
        {
            Name = "flaky",
            OnSearch = _ => ++flakySearches == 1
                ? throw new HttpRequestException("blip")
                : [Hit("c", "Hajime no Ippo")]
        };
        var sources = new SourceRegistry([hit, miss, flaky]);
        var appSettings = new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, "hit,miss,flaky");
        var searchCache = new SourceMatchSearchCache(TimeProvider.System);
        SourceMatchService NewService() => new(
            _db.NewContext(), sources, appSettings, Sources.AllEnabled,
            new SourceExternalIdCache(TimeProvider.System), searchCache, _store.Provider(), NullLogger<SourceMatchService>.Instance);

        await Candidates(NewService(), new Series { Title = "Hajime no Ippo", MangaBakaId = 42 });

        var mapped = await NewService().AutoMatchAsync(await _db.NewContext().Series.FirstAsync(s => s.Id == seriesId));

        Assert.Equal(["hit", "flaky"], mapped);
        Assert.Equal(1, hitSearches);
        Assert.Equal(1, missSearches);
        Assert.Equal(2, flakySearches);

        // Taken once: a later re-match searches every source again.
        await NewService().AutoMatchAsync(await _db.NewContext().Series.FirstAsync(s => s.Id == seriesId));
        Assert.Equal(2, missSearches);
    }

    [Fact]
    public async Task Language_order_ranks_a_Japanese_source_above_an_English_one()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var japanese = new FakeSource
        {
            Name = "senmanga",
            SupportedLanguages = ["ja"],
            OnSearch = _ => [Hit("Hajime no Ippo")]
        };
        var english = new FakeSource { Name = "english", OnSearch = _ => [Hit("Hajime no Ippo")] };
        var multi = new FakeSource
        {
            Name = "mangadex",
            SupportedLanguages = ["en", "ja"],
            Capabilities = SourceCapabilities.SupportsLanguageFilter,
            OnSearch = _ => [Hit("Hajime no Ippo")]
        };
        var appSettings = new FakeAppSettings()
            .Set(SettingKeys.SourcePriorityOrder, "english,mangadex,senmanga")
            .Set(SettingKeys.SourceLanguageOrder, "ja,en");

        await RunAutoMatch(seriesId, Sources.AllEnabled, null, appSettings, english, multi, japanese);

        var byName = MappingsOf(seriesId).ToDictionary(m => m.SourceName);
        Assert.Equal(1, byName["mangadex"].Priority);
        Assert.Equal(2, byName["senmanga"].Priority);
        Assert.Equal(3, byName["english"].Priority);
        Assert.Equal("ja,en", byName["mangadex"].LanguageFilter);
        Assert.Null(byName["english"].LanguageFilter);
    }

    [Fact]
    public async Task A_source_publishing_no_enabled_language_is_never_searched()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var japanese = new FakeSource
        {
            Name = "senmanga",
            SupportedLanguages = ["ja"],
            OnSearch = _ => [Hit("Hajime no Ippo")]
        };
        var english = new FakeSource { Name = "english", OnSearch = _ => [Hit("Hajime no Ippo")] };

        var mapped = await RunAutoMatch(seriesId, english, japanese);

        Assert.Equal(["english"], mapped);
        Assert.Equal(0, japanese.SearchCalls);
    }

    // The only WEBTOON "The Infinite Mage" is the French edition. Mapped on an English-only
    // instance, its chapters sat beside every English one, since rows merge only within a language.
    [Fact]
    public async Task An_edition_in_a_language_nobody_enabled_is_not_mapped()
    {
        var seriesId = _db.SeedSeries("The Infinite Mage");
        var webtoons = new FakeSource
        {
            Name = "webtoons",
            SupportedLanguages = ["en", "fr"],
            OnSearch = _ =>
            [
                new SourceSeriesResult("fr/action/the-infinite-mage/10809", "The Infinite Mage", "https://x.test/tim",
                    Language: "fr")
            ]
        };

        Assert.Empty(await RunAutoMatch(seriesId, webtoons));
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task An_edition_in_an_enabled_language_is_mapped()
    {
        var seriesId = _db.SeedSeries("The Infinite Mage");
        var webtoons = new FakeSource
        {
            Name = "webtoons",
            SupportedLanguages = ["en", "fr"],
            OnSearch = _ =>
            [
                new SourceSeriesResult("fr/action/the-infinite-mage/10809", "The Infinite Mage", "https://x.test/fr",
                    Language: "fr"),
                new SourceSeriesResult("action/the-infinite-mage/1", "The Infinite Mage", "https://x.test/en",
                    Language: "en")
            ]
        };
        var appSettings = new FakeAppSettings().Set(SettingKeys.SourceLanguageOrder, "fr,en");

        await RunAutoMatch(seriesId, Sources.AllEnabled, null, appSettings, webtoons);

        Assert.Equal("fr/action/the-infinite-mage/10809", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task Exact_normalized_match_creates_a_mapping()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("HAJIME NO IPPO")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal("sid", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task Original_title_is_also_matched()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "Shingeki no Kyojin");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Shingeki no Kyojin")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
    }

    [Fact]
    public async Task Subtitle_variant_is_accepted()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Hajime no Ippo: Fighting Spirit!")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
    }

    // Release smoke test: Fujimoto's "Look Back" was mapped to a WEBTOON CANVAS comic of the same
    // name by somebody else, and its one chapter was downloaded as the series.
    [Fact]
    public async Task A_user_made_comic_with_the_same_title_by_someone_else_is_not_mapped()
    {
        var seriesId = _db.SeedSeries("Look Back", configure: s => s.AuthorStory = "Tatsuki Fujimoto");
        var webtoons = new FakeSource
        {
            Name = "webtoons",
            OnSearch = _ =>
            [
                new SourceSeriesResult("canvas/look-back/849510", "LOOK BACK", "https://x.test/lb",
                    UserGenerated: true, Author: "Jordzart")
            ]
        };

        var mapped = await RunAutoMatch(seriesId, webtoons);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task A_user_made_comic_by_the_series_author_is_still_mapped()
    {
        var seriesId = _db.SeedSeries("Look Back", configure: s =>
        {
            s.AuthorStory = "Someone Else, Tatsuki Fujimoto";
        });
        var webtoons = new FakeSource
        {
            Name = "webtoons",
            OnSearch = _ =>
            [
                new SourceSeriesResult("canvas/look-back/1", "Look Back", "https://x.test/lb",
                    UserGenerated: true, Author: "FUJIMOTO Tatsuki / Assistant")
            ]
        };

        Assert.Equal(["webtoons"], await RunAutoMatch(seriesId, webtoons));
    }

    [Fact]
    public async Task A_user_made_comic_needs_a_credit_to_compare_against()
    {
        var seriesId = _db.SeedSeries("Look Back");
        var webtoons = new FakeSource
        {
            Name = "webtoons",
            OnSearch = _ =>
            [
                new SourceSeriesResult("canvas/look-back/1", "Look Back", "https://x.test/lb",
                    UserGenerated: true, Author: "Jordzart")
            ]
        };

        Assert.Empty(await RunAutoMatch(seriesId, webtoons));
    }

    [Fact]
    public async Task A_catalogued_result_still_matches_on_title_alone()
    {
        var seriesId = _db.SeedSeries("Look Back", configure: s => s.AuthorStory = "Tatsuki Fujimoto");
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [new SourceSeriesResult("lb", "Look Back", "https://x.test/lb", Author: "Somebody")]
        };

        Assert.Equal(["fake"], await RunAutoMatch(seriesId, source));
    }

    [Fact]
    public async Task Unrelated_title_is_left_unmapped()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Berserk")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Franchise_root_result_does_not_win_over_no_match()
    {
        // Regression: a gaiden/spin-off's title only partially overlaps the franchise
        // root name a source returns for it ("Naruto") - similarity must stay below
        // threshold so it isn't mapped to the unrelated parent series.
        var seriesId = _db.SeedSeries("Naruto Gaiden: The Seventh Hokage");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Naruto")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Generic_original_title_does_not_falsely_match_the_parent_series()
    {
        // Regression: MangaBaka often gives spin-offs/one-shots an OriginalTitle that's
        // just the franchise banner ("NARUTO"), which can exactly equal an unrelated
        // parent series' title in a source's search results.
        var seriesId = _db.SeedSeries(
            "Naruto: The Seventh Hokage and the Scarlet Spring", originalTitle: "NARUTO");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Naruto")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Parent_series_result_is_refused_when_MangaBaka_relates_it()
    {
        // Regression: a spin-off whose title is the parent's plus a tail, on a site that carries
        // the parent and not the spin-off. The parent scores 0.72 here, past the 0.6 floor, and the
        // shape rule accepts it as the shorter form of our title, so the title pass alone maps the
        // spin-off to the parent's whole chapter list. MangaBaka relates the two, and a result that
        // names a related work better than it names the series is that work.
        var seriesId = _db.SeedSeries("Call of the Night: Paradise Arc", configure: s => s.MangaBakaId = 7);
        _store.Related[7] = ["Call of the Night", "Yofukashi no Uta"];
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("parent", "Call of the Night")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Parent_series_result_is_refused_when_the_parent_is_in_the_library()
    {
        // Without a MangaBaka relation, another library series with that exact title is the same
        // evidence: the result names the neighbour, not us.
        _db.SeedSeries("Call of the Night");
        var seriesId = _db.SeedSeries("Call of the Night: Paradise Arc");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("parent", "Call of the Night")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task A_weaker_result_naming_the_series_wins_once_the_parent_is_refused()
    {
        // The parent scores 0.72 and the arc's longer listing 0.71, so picking before refusing
        // would take the parent.
        var seriesId = _db.SeedSeries("Call of the Night: Paradise Arc", configure: s => s.MangaBakaId = 7);
        _store.Related[7] = ["Call of the Night"];
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ =>
            [
                Hit("parent", "Call of the Night"),
                Hit("arc", "Call of the Night: Paradise Arc (Official Anthology Comic)")
            ]
        };

        Assert.Equal(["fake"], await RunAutoMatch(seriesId, source));
        Assert.Equal("arc", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task A_dump_that_cannot_be_read_matches_without_relations()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MangaBakaId = 7);
        _store.Broken = true;
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Hajime no Ippo")] };

        Assert.Equal(["fake"], await RunAutoMatch(seriesId, source));
    }

    [Fact]
    public async Task A_preview_does_not_take_its_own_library_row_for_a_rival()
    {
        // A preview's series has no id yet, so its library row is only recognised by MangaBaka id.
        // Its extra alt title would otherwise outscore the preview's own title.
        _db.SeedSeries("Call of the Night: Paradise Arc", configure: s =>
        {
            s.MangaBakaId = 7;
            s.AltTitles = [new LocalizedTitle("Call of the Night: Paradise Arc Full Color", "en")];
        });
        var source = new FakeSource
        {
            Name = "fake", OnSearch = _ => [Hit("colored", "Call of the Night: Paradise Arc Full Color")]
        };
        var service = new SourceMatchService(
            _db.NewContext(), new SourceRegistry([source]), new FakeAppSettings(), Sources.AllEnabled,
            new SourceExternalIdCache(TimeProvider.System), new SourceMatchSearchCache(TimeProvider.System),
            _store.Provider(), NullLogger<SourceMatchService>.Instance);

        var candidates = await Candidates(service, new Series { Title = "Call of the Night: Paradise Arc", MangaBakaId = 7 });

        Assert.Equal("colored", Assert.Single(candidates).SourceSeriesId);
    }

    [Fact]
    public void A_preview_is_reused_under_the_same_rivals_in_any_order_only()
    {
        var series = new Series { Title = "Call of the Night: Paradise Arc" };
        var target = SourceMatchService.MatchTarget.For(series, ["Call of the Night", "Yofukashi no Uta"]);

        Assert.True(target.SameAs(SourceMatchService.MatchTarget.For(series, ["Yofukashi no Uta", "Call of the Night"])));
        Assert.False(target.SameAs(SourceMatchService.MatchTarget.For(series, ["Call of the Night"])));
    }

    [Theory]
    [InlineData("Call of the Night", "Call of the Night")]
    [InlineData("Call of the Night: Paradise Arc", null)]
    [InlineData("Yofukashi no Uta", "Yofukashi no Uta")]
    [InlineData("Something Else Entirely", null)]
    public void NamesRival_blames_a_rival_only_when_it_outscores_the_series(string resultTitle, string? expected)
    {
        string[] queries = ["Call of the Night: Paradise Arc", "Yofukashi no Uta: The Paradise Arc"];
        string[] rivals = ["Call of the Night", "Yofukashi no Uta"];

        Assert.Equal(expected, SourceMatchService.NamesRival(queries, rivals, resultTitle));
    }

    [Fact]
    public async Task Already_mapped_source_is_skipped_without_searching()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", mappings: new SourceMapping
        {
            SourceName = "fake", SourceSeriesId = "existing", Url = "https://fake.test/s"
        });
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("Hajime no Ippo")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Equal(0, source.SearchCalls);
        Assert.Equal("existing", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task Globally_disabled_source_is_not_auto_mapped()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var off = new FakeSource { Name = "off", OnSearch = _ => [Hit("Hajime no Ippo")] };
        var on = new FakeSource { Name = "on", OnSearch = _ => [Hit("Hajime no Ippo")] };

        var mapped = await RunAutoMatch(seriesId, Sources.Disabled("off"), off, on);

        Assert.Equal(["on"], mapped);
        Assert.Equal(0, off.SearchCalls);
    }

    [Fact]
    public async Task Disabling_a_source_does_not_renumber_the_priorities_around_it()
    {
        // Priority is the position in the full ordered list, so a mapping's number is the same
        // whether or not a higher-ranked source happens to be switched off — which is what keeps
        // it in agreement with SourceMappingController's own priority calculation.
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var first = new FakeSource { Name = "first", OnSearch = _ => [Hit("Hajime no Ippo")] };
        var second = new FakeSource { Name = "second", OnSearch = _ => [Hit("Hajime no Ippo")] };

        await RunAutoMatch(seriesId, Sources.Disabled("first"), first, second);

        Assert.Equal(2, Assert.Single(MappingsOf(seriesId)).Priority);
    }

    [Fact]
    public async Task Source_error_is_swallowed_and_leaves_the_series_unmapped()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var throwing = new FakeSource
        {
            Name = "boom",
            OnSearch = _ => throw new InvalidOperationException("down")
        };
        var ok = new FakeSource { Name = "ok", OnSearch = _ => [Hit("Hajime no Ippo")] };
        var steps = new StepCollector();

        var mapped = await RunAutoMatch(seriesId, steps, throwing, ok);

        // The throwing source is tolerated; the healthy one still maps.
        Assert.Equal(["ok"], mapped);
        Assert.Equal(["boom"], steps.Named(SourceMatchState.Failed));
    }

    [Fact]
    public async Task Cross_id_match_accepts_a_result_whose_title_would_never_score()
    {
        // The site's entry is titled in romaji while the library holds the English name; fuzzy
        // matching cannot bridge that, but both sides name the same MyAnimeList entry.
        var seriesId = _db.SeedSeries("Attack on Titan", configure: WithIds(mal: 23390));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Shingeki no Kyojin")],
            OnExternalIds = _ => SourceExternalIds.From((ExternalIdService.Mal, "23390"))
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal("a", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task Cross_id_mismatch_drops_a_result_the_title_pass_would_have_taken()
    {
        // Two works with the same title. Without the id check the first (wrong) hit wins on an exact
        // title score and nothing about the mapping ever looks wrong.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("wrong", "Hajime no Ippo"), Hit("right", "Hajime no Ippo")],
            OnExternalIds = id => SourceExternalIds.From(
                (ExternalIdService.Mal, id == "right" ? "13" : "999"))
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal("right", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task A_single_agreeing_service_wins_over_one_that_disagrees()
    {
        // Scraped ids go stale one tracker at a time; two different works sharing a tracker id do not
        // happen. One agreement is therefore enough, even alongside a disagreement.
        var seriesId = _db.SeedSeries("Berserk", configure: WithIds(mal: 2, aniList: 30002));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Something Else Entirely")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "2"), (ExternalIdService.AniList, "40404"))
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
    }

    [Fact]
    public async Task Search_carried_ids_are_used_without_any_lookup()
    {
        var seriesId = _db.SeedSeries("One Piece", configure: WithIds(mal: 13));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [HitWithIds("a", "Wan Pisu", (ExternalIdService.Mal, "13"))],
            OnExternalIds = _ => throw new InvalidOperationException("must not be called")
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal(0, source.ExternalIdCalls);
    }

    [Fact]
    public async Task A_series_with_no_cross_ids_costs_no_lookups()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From((ExternalIdService.Mal, "13"))
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal(0, source.ExternalIdCalls);
    }

    [Fact]
    public async Task Lookups_are_capped_and_go_to_the_closest_titles_first()
    {
        // Each lookup is a page fetch through the source's shared rate limiter, so a twenty-hit
        // search must not become twenty scrapes.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var looked = new List<string>();
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ =>
            [
                Hit("far1", "Completely Unrelated One"),
                Hit("far2", "Completely Unrelated Two"),
                Hit("far3", "Completely Unrelated Three"),
                Hit("near", "Hajime no Ippo: Fighting Spirit!"),
                Hit("exact", "Hajime no Ippo")
            ],
            OnExternalIds = id =>
            {
                looked.Add(id);
                return null;
            }
        };

        await RunAutoMatch(seriesId, source);

        Assert.Equal(3, source.ExternalIdCalls);
        Assert.Equal(["exact", "near"], looked.Take(2));
    }

    [Fact]
    public async Task A_failed_lookup_still_leaves_the_title_pass_to_match()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => throw new HttpRequestException("site down")
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal("a", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task A_source_publishing_no_ids_falls_through_to_the_title_pass()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("a", "Hajime no Ippo")] };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Equal(["fake"], mapped);
        Assert.Equal(1, source.ExternalIdCalls);
    }

    [Fact]
    public async Task Every_result_ruled_out_by_id_leaves_the_series_unmapped()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From((ExternalIdService.Mal, "999"))
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Theory]
    [InlineData("Dandadan", false, true)]
    [InlineData("Dandadan", true, false)]
    [InlineData("Dandadan Colored", false, false)]
    public async Task The_same_title_ruled_out_by_one_id_is_suggested_and_never_linked(string title, bool moreIdsDisagree, bool suggested)
    {
        var seriesId = _db.SeedSeries("Dandadan", configure: WithIds(mal: 135496, aniList: 132029));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", title)],
            OnExternalIds = _ => moreIdsDisagree
                ? SourceExternalIds.From((ExternalIdService.Mal, "999"), (ExternalIdService.AniList, "998"))
                : SourceExternalIds.From((ExternalIdService.Mal, "999"))
        };

        Assert.Empty(await RunAutoMatch(seriesId, source));
        Assert.Equal(suggested ? ["a"] : [], NearMissesOf(seriesId).Select(n => n.SourceSeriesId));

        if (!suggested)
        {
            return;
        }

        using (var context = _db.NewContext())
        {
            (await context.SourceNearMisses.SingleAsync()).DismissedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }

        await RunAutoMatch(seriesId, source);
        Assert.NotNull(Assert.Single(NearMissesOf(seriesId)).DismissedAt);
    }

    /// <summary>A source named after a cross-reference service, standing in for the real MangaDex.</summary>
    private static FakeSource CrossRefTarget(
        string name = "mangadex", Func<string, IReadOnlyList<SourceSeriesResult>>? onSearch = null) =>
        new()
        {
            Name = name,
            OnSearch = onSearch ?? (_ => []),
            OnGetSeries = id => new SourceSeriesDetail(id, "Whatever The Site Calls It", $"https://{name}.test/{id}")
        };

    private const string DexUuid = "a1c7c817-4e59-43b7-9365-09675a149a6f";

    [Fact]
    public async Task A_confirmed_match_maps_a_source_whose_own_search_found_nothing()
    {
        // The confirming source names the MangaDex title outright, so a source that came back with
        // no usable result of its own still gets mapped - and no title is involved, so the twin a
        // fuzzy match would have picked cannot be picked here.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };
        var target = CrossRefTarget();

        var mapped = await RunAutoMatch(seriesId, confirming, target);

        Assert.Equal(["fake", "mangadex"], mapped);
        var seeded = Assert.Single(MappingsOf(seriesId), m => m.SourceName == "mangadex");
        Assert.Equal(DexUuid, seeded.SourceSeriesId);
        Assert.Equal($"https://mangadex.test/{DexUuid}", seeded.Url);
    }

    [Fact]
    public async Task Ids_from_a_title_only_match_are_not_spent_on_another_source()
    {
        // The match here is a guess about a title, so its cross-references are guesses too. Seeding
        // off one would turn a single wrong guess into two wrong mappings.
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [new SourceSeriesResult("a", "Hajime no Ippo", "https://fake.test/a",
                ExternalIds: SourceExternalIds.From((ExternalIdService.MangaDex, DexUuid)))]
        };
        var target = CrossRefTarget();

        var mapped = await RunAutoMatch(seriesId, confirming, target);

        Assert.Equal(["fake"], mapped);
        Assert.Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_source_that_found_its_own_entry_keeps_it()
    {
        // The source's own result is canonical; the borrowed id may be a less complete form of it.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.WeebCentral, "01BAREULID"))
        };
        var target = CrossRefTarget("weebcentral", _ => [Hit("01BAREULID/Hajime-no-Ippo", "Hajime no Ippo")]);

        var mapped = await RunAutoMatch(seriesId, confirming, target);

        Assert.Equal(["fake", "weebcentral"], mapped);
        Assert.Equal(
            "01BAREULID/Hajime-no-Ippo",
            Assert.Single(MappingsOf(seriesId), m => m.SourceName == "weebcentral").SourceSeriesId);
        Assert.Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_cross_reference_that_no_longer_resolves_is_dropped()
    {
        // Sites delete entries. Left unchecked the mapping would only fail later, during a sync.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };
        var target = new FakeSource
        {
            Name = "mangadex",
            OnSearch = _ => [],
            OnGetSeries = _ => throw new HttpRequestException("404")
        };

        var mapped = await RunAutoMatch(seriesId, confirming, target);

        Assert.Equal(["fake"], mapped);
        Assert.DoesNotContain(MappingsOf(seriesId), m => m.SourceName == "mangadex");
    }

    [Fact]
    public async Task A_globally_disabled_source_is_not_seeded_either()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };
        var target = CrossRefTarget();

        var mapped = await RunAutoMatch(seriesId, Sources.Disabled("mangadex"), confirming, target);

        Assert.Equal(["fake"], mapped);
        Assert.Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_seeded_mapping_takes_its_place_in_the_priority_order()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };

        await RunAutoMatch(seriesId, confirming, CrossRefTarget());

        Assert.Equal(2, Assert.Single(MappingsOf(seriesId), m => m.SourceName == "mangadex").Priority);
    }

    [Fact]
    public async Task Cross_references_from_search_survive_a_match_confirmed_by_lookup()
    {
        // Atsumaru's shape: the WeebCentral id rides the search response, the trackers that confirm
        // the match live on the series page. Keeping only the half that confirmed loses the other.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [new SourceSeriesResult("a", "Something Else", "https://fake.test/a",
                ExternalIds: SourceExternalIds.From((ExternalIdService.WeebCentral, "01BAREULID")))],
            OnExternalIds = _ => SourceExternalIds.From((ExternalIdService.Mal, "13"))
        };
        var target = CrossRefTarget("weebcentral");

        var mapped = await RunAutoMatch(seriesId, confirming, target);

        Assert.Equal(["fake", "weebcentral"], mapped);
        Assert.Equal(
            "01BAREULID",
            Assert.Single(MappingsOf(seriesId), m => m.SourceName == "weebcentral").SourceSeriesId);
    }

    [Fact]
    public async Task An_id_for_a_service_that_is_not_a_source_seeds_nothing()
    {
        // MyAnimeList is a tracker, not somewhere chapters come from.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From((ExternalIdService.Mal, "13"))
        };
        var mal = CrossRefTarget("mal");

        var mapped = await RunAutoMatch(seriesId, confirming, mal);

        Assert.Equal(["fake"], mapped);
        Assert.Equal(0, mal.GetSeriesCalls);
    }

    [Fact]
    public async Task The_highest_ranked_source_wins_a_disagreement_about_a_cross_reference()
    {
        // Two confirmed matches can still name different MangaDex titles - one of the sites has a
        // stale link. Sources are walked in priority order, so the first to name one is the one the
        // user ranked highest, and it keeps the claim.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var first = new FakeSource
        {
            Name = "first",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };
        var second = new FakeSource
        {
            Name = "second",
            OnSearch = _ => [Hit("b", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"),
                (ExternalIdService.MangaDex, "ffffffff-0000-0000-0000-000000000000"))
        };

        await RunAutoMatch(seriesId, first, second, CrossRefTarget());

        Assert.Equal(
            DexUuid,
            Assert.Single(MappingsOf(seriesId), m => m.SourceName == "mangadex").SourceSeriesId);
    }

    [Fact]
    public async Task A_short_title_is_not_mapped_to_a_longer_one_that_merely_contains_it()
    {
        // Reported case. Both hits clear the 0.6 threshold (0.65 and 0.71) and both cover every word
        // of the query, yet neither is the series - the query is just a fragment of each. Leaving it
        // unmapped puts it in front of the user, which a wrong mapping never does.
        var seriesId = _db.SeedSeries("High School Boy");
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ =>
            [
                Hit("a", "She's Adopted a High School Boy!"),
                Hit("b", "Magic, High School, and a Boy")
            ]
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Sources_are_searched_at_the_same_time()
    {
        // Sources are searched in parallel, and this is the test that says so: neither search
        // returns until both have started, so a sequential implementation cannot get past the first
        // one. It times out rather than hanging the run if that regresses.
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;

        async Task<IReadOnlyList<SourceSeriesResult>> WaitForTheOther(string _, CancellationToken __)
        {
            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothStarted.TrySetResult();
            }

            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return [Hit("Hajime no Ippo")];
        }

        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var first = new FakeSource { Name = "first", OnSearchAsync = WaitForTheOther };
        var second = new FakeSource { Name = "second", OnSearchAsync = WaitForTheOther };

        var mapped = await RunAutoMatch(seriesId, first, second);

        // And they still come back in priority order, not in whichever order they finished.
        Assert.Equal(["first", "second"], mapped);
    }

    [Fact]
    public async Task A_slow_source_does_not_hold_back_the_ones_queued_behind_it()
    {
        // The gate is a worker pool, not a batch barrier. One source parked on a dead host holds a
        // single slot; the sources queued behind it start as soon as *any* running search finishes,
        // not once the whole first batch has. An implementation that waited for the batch would
        // leave the last few sources unstarted here and time out.
        const int fastCount = 9; // comfortably more than the gate is wide, so several must queue
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var everyFastFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = 0;

        var slow = new FakeSource
        {
            Name = "slow",
            OnSearchAsync = async (_, _) =>
            {
                await releaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return [Hit("Hajime no Ippo")];
            }
        };
        var fast = Enumerable.Range(0, fastCount).Select(i => new FakeSource
        {
            Name = $"fast{i}",
            OnSearchAsync = (_, _) =>
            {
                if (Interlocked.Increment(ref finished) == fastCount)
                {
                    everyFastFinished.TrySetResult();
                }

                return Task.FromResult<IReadOnlyList<SourceSeriesResult>>([Hit("Hajime no Ippo")]);
            }
        }).ToArray();

        var seriesId = _db.SeedSeries("Hajime no Ippo");
        // "slow" goes first so it takes a slot in the opening set and keeps it for the whole run.
        var matching = RunAutoMatch(seriesId, [slow, .. fast]);

        // The assertion: all nine get through five remaining slots while "slow" is still parked.
        await everyFastFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        releaseSlow.SetResult();

        var mapped = await matching;
        Assert.Equal(fastCount + 1, mapped.Count);
    }

    [Fact]
    public async Task Progress_names_every_source_up_front_then_says_what_each_one_did()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var found = new FakeSource { Name = "found", OnSearch = _ => [Hit("Hajime no Ippo")] };
        var nothing = new FakeSource { Name = "nothing", OnSearch = _ => [Hit("Something Else Entirely")] };
        var steps = new StepCollector();

        var mapped = await RunAutoMatch(seriesId, steps, found, nothing);

        Assert.Equal(["found"], mapped);
        // Every source is announced before any of them reports back, so a caller can draw the whole
        // list at once rather than growing it a row at a time.
        Assert.Equal(["found", "nothing"], steps.Named(SourceMatchState.Searching));
        Assert.Equal(["found"], steps.Named(SourceMatchState.Matched));
        Assert.Equal(["nothing"], steps.Named(SourceMatchState.NoMatch));
    }

    [Fact]
    public async Task A_source_is_reported_as_no_match_before_a_cross_reference_can_seed_it()
    {
        // A source its own search missed can still end up mapped by the later seeding pass. The
        // progress row may disappear briefly, but the finished table is authoritative.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: WithIds(mal: 13));
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };
        var steps = new StepCollector();

        var mapped = await RunAutoMatch(seriesId, steps, source, CrossRefTarget());

        Assert.Equal(["fake", "mangadex"], mapped);
        Assert.Equal(["fake", "mangadex"], steps.Named(SourceMatchState.Searching));
        Assert.Equal(["mangadex"], steps.Named(SourceMatchState.NoMatch));
    }

    [Fact]
    public async Task A_fast_no_hit_is_reported_while_a_slow_source_is_still_searching()
    {
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new FakeSource
        {
            Name = "slow",
            OnSearchAsync = async (_, _) =>
            {
                await releaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return [Hit("Hajime no Ippo")];
            }
        };
        var nothing = new FakeSource
        {
            Name = "nothing",
            OnSearchAsync = (_, _) => Task.FromResult<IReadOnlyList<SourceSeriesResult>>([])
        };
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var steps = new StepCollector();
        var noHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new CallbackProgress<SourceMatchStep>(step =>
        {
            steps.Report(step);
            if (step.SourceName == "nothing" && step.State == SourceMatchState.NoMatch)
            {
                noHit.TrySetResult();
            }
        });

        var matching = RunAutoMatch(seriesId, progress, slow, nothing);

        await noHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(matching.IsCompleted);

        releaseSlow.SetResult();
        await matching;

        Assert.Equal(["nothing"], steps.Named(SourceMatchState.NoMatch));
    }

    private FakeAppSettings JapaneseFirst(params string[] order) => new FakeAppSettings()
        .Set(SettingKeys.SourcePriorityOrder, string.Join(",", order))
        .Set(SettingKeys.SourceLanguageOrder, "ja,en");

    [Fact]
    public async Task A_native_script_original_title_is_kept_and_searched_on_a_Japanese_source()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人");
        var queries = new List<string>();
        var japanese = new FakeSource
        {
            Name = "senmanga",
            SupportedLanguages = ["ja"],
            OnSearch = q =>
            {
                lock (queries)
                {
                    queries.Add(q);
                }

                return q == "進撃の巨人" ? [Hit("jp1", "進撃の巨人")] : [];
            }
        };

        var mapped = await RunAutoMatch(seriesId, Sources.AllEnabled, null, JapaneseFirst("senmanga"), japanese);

        Assert.Equal(["senmanga"], mapped);
        Assert.Equal(["Attack on Titan", "進撃の巨人"], queries);
    }

    [Fact]
    public async Task The_alt_title_in_the_sources_language_is_searched_before_the_original_title()
    {
        var seriesId = _db.SeedSeries(
            "Attack on Titan", originalTitle: "進撃の巨人",
            configure: s => s.AltTitles = [new LocalizedTitle("Shingeki no Kyojin", "ja-Latn"), new LocalizedTitle("进击的巨人", "zh-Hans")]);
        var queries = new List<string>();
        var chinese = new FakeSource
        {
            Name = "baozi",
            SupportedLanguages = ["zh-Hans"],
            OnSearch = q =>
            {
                lock (queries)
                {
                    queries.Add(q);
                }

                return q == "进击的巨人" ? [Hit("zh1", "进击的巨人")] : [];
            }
        };
        var appSettings = new FakeAppSettings()
            .Set(SettingKeys.SourcePriorityOrder, "baozi")
            .Set(SettingKeys.SourceLanguageOrder, "zh-Hans,en");

        var mapped = await RunAutoMatch(seriesId, Sources.AllEnabled, null, appSettings, chinese);

        Assert.Equal(["baozi"], mapped);
        Assert.Equal(["Attack on Titan", "进击的巨人"], queries);
    }

    [Fact]
    public async Task A_source_that_publishes_English_is_searched_once()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人");
        var english = new FakeSource { Name = "english", OnSearch = _ => [] };

        await RunAutoMatch(seriesId, english);

        Assert.Equal(1, english.SearchCalls);
    }

    [Fact]
    public async Task An_English_source_is_searched_for_the_other_English_titles_when_the_main_one_finds_nothing()
    {
        var seriesId = _db.SeedSeries(
            "And So, Spring Arrives", originalTitle: "かくして季節はアオを知る",
            configure: s => s.AltTitles =
            [
                new LocalizedTitle("Kakushite Kisetsu wa Ao o Shiru", "ja-Latn"),
                new LocalizedTitle("Thus, the Seasons Learn of Blue", "en"),
            ]);
        var queries = new List<string>();
        var english = new FakeSource
        {
            Name = "english",
            OnSearch = q =>
            {
                lock (queries)
                {
                    queries.Add(q);
                }

                return q == "Thus, the Seasons Learn of Blue" ? [Hit("e1", "Thus, the Seasons Learn of Blue")] : [];
            }
        };

        var mapped = await RunAutoMatch(seriesId, english);

        Assert.Equal(["english"], mapped);
        Assert.Equal(["And So, Spring Arrives", "Thus, the Seasons Learn of Blue"], queries);
    }

    [Fact]
    public async Task A_result_under_an_English_alt_title_is_accepted_from_the_main_search()
    {
        var seriesId = _db.SeedSeries(
            "And So, Spring Arrives",
            configure: s => s.AltTitles = [new LocalizedTitle("Thus, the Seasons Learn of Blue", "en")]);
        var english = new FakeSource { Name = "english", OnSearch = _ => [Hit("e1", "Thus, the Seasons Learn of Blue")] };

        var mapped = await RunAutoMatch(seriesId, english);

        Assert.Equal(["english"], mapped);
        Assert.Equal(1, english.SearchCalls);
    }

    [Fact]
    public async Task A_result_listing_the_romaji_and_English_titles_together_is_accepted()
    {
        var seriesId = _db.SeedSeries(
            "Shut Up, Takamori!", originalTitle: "高森くんを黙らせたいっ!!",
            configure: s => s.AltTitles =
            [
                new LocalizedTitle("I Wanna Shut Up Takamori-kun!!", "en"),
                new LocalizedTitle("Takamori-kun wo Damarasetai!!", "ja-Latn"),
            ]);
        var pill = new FakeSource
        {
            Name = "pill",
            OnSearch = _ => [Hit("p1", "Takamori-kun wo Damarasetai!! I Wanna Shut Up Takamori-kun!!")],
        };

        var mapped = await RunAutoMatch(seriesId, pill);

        Assert.Equal(["pill"], mapped);
        Assert.Empty(NearMissesOf(seriesId));
    }

    [Theory]
    [InlineData("Takamori-kun wo Damarasetai!! I Wanna Shut Up Takamori-kun!!", true)]
    [InlineData("I Wanna Shut Up Takamori-kun!! Takamori-kun wo Damarasetai!!", true)]
    [InlineData("Takamori-kun wo Damarasetai!! 2", false)]
    [InlineData("Takamori-kun wo Damarasetai!! Another Story", false)]
    [InlineData("I Wanna Shut Up Takamori-kun!!", false)]
    public void Only_two_of_the_series_titles_run_together_count_as_joined(string result, bool joined) =>
        Assert.Equal(joined, SourceMatchService.JoinsTwoOfItsTitles(
            ["Shut Up, Takamori!", "I Wanna Shut Up Takamori-kun!!", "Takamori-kun wo Damarasetai!!"], result));

    [Fact]
    public async Task At_most_two_English_alt_titles_are_searched()
    {
        var seriesId = _db.SeedSeries(
            "Main Title",
            configure: s => s.AltTitles =
            [
                new LocalizedTitle("main title", "en"),
                new LocalizedTitle("First Other", "en"),
                new LocalizedTitle("Second Other", "en-us"),
                new LocalizedTitle("Third Other", "en"),
            ]);
        var english = new FakeSource { Name = "english", OnSearch = _ => [] };

        await RunAutoMatch(seriesId, english);

        Assert.Equal(3, english.SearchCalls);
    }

    [Fact]
    public async Task A_Japanese_source_the_English_title_already_finds_is_searched_once()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人");
        var japanese = new FakeSource
        {
            Name = "senmanga",
            SupportedLanguages = ["ja"],
            OnSearch = _ => [Hit("jp1", "Attack on Titan")]
        };

        var mapped = await RunAutoMatch(seriesId, Sources.AllEnabled, null, JapaneseFirst("senmanga"), japanese);

        Assert.Equal(["senmanga"], mapped);
        Assert.Equal(1, japanese.SearchCalls);
    }

    [Fact]
    public async Task A_Latin_script_source_is_not_searched_for_the_native_title()
    {
        var seriesId = _db.SeedSeries("Attack on Titan", originalTitle: "進撃の巨人");
        var spanish = new FakeSource { Name = "olympus", SupportedLanguages = ["es"], OnSearch = _ => [] };
        var appSettings = new FakeAppSettings()
            .Set(SettingKeys.SourcePriorityOrder, "olympus")
            .Set(SettingKeys.SourceLanguageOrder, "es,en");

        await RunAutoMatch(seriesId, Sources.AllEnabled, null, appSettings, spanish);

        Assert.Equal(1, spanish.SearchCalls);
    }

    private const string NearTitle = "Hajime no Ippo";
    private const string NearHit = "Hajime no Ipo";

    private List<SourceNearMiss> NearMissesOf(int seriesId)
    {
        using var context = _db.NewContext();
        return [.. context.SourceNearMisses.Where(n => n.SeriesId == seriesId).OrderBy(n => n.Id)];
    }

    [Theory]
    [InlineData("Shingeki no Kyojin", "Shingeki no Kyoujin")]
    [InlineData("Call of the Night", "Call to the Knight")]
    [InlineData("Boku no Hero Academia", "My Hero Academia")]
    [InlineData("Mob Psycho 100", "Mob Psycho Hundred")]
    [InlineData("Kaguya-sama wa Kokurasetai", "Kaguya-sama: Love is War")]
    [InlineData("Yotsuba&!", "Yotsuba to!")]
    public void A_spelling_variant_shares_its_words(string ours, string theirs) =>
        Assert.True(SourceMatchService.SharesItsWords(ours, theirs));

    [Theory]
    [InlineData("Blue Lock", "Blue Period")]
    [InlineData("Chainsaw Man", "Chain Mail Man")]
    [InlineData("Sakamoto Days", "Sakamoto desu ga")]
    [InlineData("A Sign of Affection", "A Sign of Love")]
    [InlineData("Witch Hat Atelier", "Witch Watch")]
    [InlineData("One Piece", "One Punch Man")]
    [InlineData("Kingdom", "King of the Hill")]
    [InlineData("Dandadan", "Dan Machi")]
    public void A_different_work_with_a_similar_title_does_not_share_its_words(string ours, string theirs) =>
        Assert.False(SourceMatchService.SharesItsWords(ours, theirs));

    [Fact]
    public async Task A_result_sharing_only_one_word_leaves_no_suggestion()
    {
        var seriesId = _db.SeedSeries("Blue Lock");
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("other", "Blue Period")] };

        await RunAutoMatch(seriesId, source);

        Assert.Empty(NearMissesOf(seriesId));
    }

    [Fact]
    public async Task A_result_just_under_the_threshold_is_kept_as_a_suggestion_and_not_linked()
    {
        var seriesId = _db.SeedSeries(NearTitle);
        var source = new FakeSource
        {
            Name = "fake",
            OnSearch = _ =>
            [
                Hit("far", "Berserk"),
                new SourceSeriesResult("near", NearHit, "https://x.test/near", CoverUrl: "https://x.test/c.jpg",
                    Description: "A boxer rises.", Author: "Morikawa", Language: "en")
            ]
        };

        var mapped = await RunAutoMatch(seriesId, source);

        Assert.Empty(mapped);
        Assert.Empty(MappingsOf(seriesId));
        var near = Assert.Single(NearMissesOf(seriesId));
        Assert.Equal(("fake", "near", NearHit, "https://x.test/c.jpg"), (near.SourceName, near.SourceSeriesId, near.Title, near.CoverUrl));
        Assert.Equal("A boxer rises.", near.Description);
        Assert.Null(near.DismissedAt);
    }

    [Fact]
    public async Task A_result_with_nothing_in_common_leaves_no_suggestion()
    {
        var seriesId = _db.SeedSeries(NearTitle);
        var source = new FakeSource { Name = "fake", OnSearch = _ => [Hit("far", "Berserk")] };

        await RunAutoMatch(seriesId, source);

        Assert.Empty(NearMissesOf(seriesId));
    }

    [Fact]
    public async Task A_dismissed_suggestion_is_not_offered_again_but_a_different_one_is()
    {
        var seriesId = _db.SeedSeries(NearTitle);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var source = new FakeSource { Name = "fake", OnSearch = q => search(q) };
        await RunAutoMatch(seriesId, source);
        using (var context = _db.NewContext())
        {
            (await context.SourceNearMisses.SingleAsync()).DismissedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }

        await RunAutoMatch(seriesId, source);
        var afterSame = Assert.Single(NearMissesOf(seriesId));
        Assert.NotNull(afterSame.DismissedAt);

        search = _ => [Hit("near", NearHit), Hit("other", "Hajime no Ippou")];
        await RunAutoMatch(seriesId, source);

        var all = NearMissesOf(seriesId);
        Assert.Equal(2, all.Count);
        Assert.Equal("other", Assert.Single(all, n => n.DismissedAt is null).SourceSeriesId);
    }

    [Fact]
    public async Task A_rematch_replaces_a_stale_suggestion_and_clears_it_when_the_source_now_matches()
    {
        var seriesId = _db.SeedSeries(NearTitle);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var source = new FakeSource { Name = "fake", OnSearch = q => search(q) };
        await RunAutoMatch(seriesId, source);
        Assert.Single(NearMissesOf(seriesId));

        search = _ => [Hit("gone", "Berserk")];
        await RunAutoMatch(seriesId, source);
        Assert.Empty(NearMissesOf(seriesId));

        search = _ => [Hit("near", NearHit)];
        await RunAutoMatch(seriesId, source);
        Assert.Single(NearMissesOf(seriesId));

        search = _ => [Hit("hit", NearTitle)];
        var mapped = await RunAutoMatch(seriesId, source);
        Assert.Equal(["fake"], mapped);
        Assert.Empty(NearMissesOf(seriesId));
    }

    [Fact]
    public async Task A_dismissal_outlives_the_source_being_matched()
    {
        var seriesId = _db.SeedSeries(NearTitle);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var source = new FakeSource { Name = "fake", OnSearch = q => search(q) };
        await RunAutoMatch(seriesId, source);
        using (var context = _db.NewContext())
        {
            (await context.SourceNearMisses.SingleAsync()).DismissedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }

        search = _ => [Hit("hit", NearTitle)];
        Assert.Equal(["fake"], await RunAutoMatch(seriesId, source));

        Assert.NotNull(Assert.Single(NearMissesOf(seriesId)).DismissedAt);
    }

    [Fact]
    public async Task A_failed_search_keeps_the_suggestion_it_already_had()
    {
        var seriesId = _db.SeedSeries(NearTitle);
        Func<string, IReadOnlyList<SourceSeriesResult>> search = _ => [Hit("near", NearHit)];
        var source = new FakeSource { Name = "fake", OnSearch = q => search(q) };
        await RunAutoMatch(seriesId, source);

        search = _ => throw new HttpRequestException("down");
        await RunAutoMatch(seriesId, source);

        Assert.Single(NearMissesOf(seriesId));
    }
}
