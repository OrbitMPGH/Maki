using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public class MangaBakaLocalStoreTests : IDisposable
{
    private readonly DumpDbBuilder _db = new();

    private MangaBakaLocalStore Store => new(
        new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()),
        NullLogger<MangaBakaLocalStore>.Instance);

    /// <summary>
    /// A store wired to built catalogue indexes, so typo tolerance and credits are live. Built up
    /// front because a title rescue never waits for a cold build; seed the fixture first.
    /// </summary>
    private MangaBakaLocalStore Catalogued(CatalogueOptions? options = null)
    {
        var dumpOptions = new MangaBakaDumpOptions(_db.Path, Path.GetTempPath());
        var cache = new CatalogueIndexCache(dumpOptions, NullLogger<CatalogueIndexCache>.Instance);
        cache.GetAsync().GetAwaiter().GetResult();

        return new MangaBakaLocalStore(
            dumpOptions,
            NullLogger<MangaBakaLocalStore>.Instance,
            cache,
            options ?? CatalogueOptions.Default);
    }

    /// <summary>The term dictionary for this fixture, for the expression-builder tests.</summary>
    private FuzzyTermIndex Terms()
    {
        var dumpOptions = new MangaBakaDumpOptions(_db.Path, Path.GetTempPath());
        var cache = new CatalogueIndexCache(dumpOptions, NullLogger<CatalogueIndexCache>.Instance);
        return cache.GetAsync().GetAwaiter().GetResult()!.Terms;
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("巨人")]
    [InlineData("进击")]
    [InlineData("의거인")]
    public async Task Search_finds_a_word_inside_a_cjk_title(string query)
    {
        _db.AddSeries(9, "Attack on Titan",
                titlesJson: """[{"title": "進撃の巨人", "language": "ja", "is_primary": true}, {"title": "新·進擊的巨人", "language": "zh-hk", "is_primary": true}, {"title": "진격의거인", "language": "ko", "is_primary": true}]""")
            .AddSeries(10, "Berserk",
                titlesJson: """[{"title": "烙印勇士", "language": "zh-hk", "is_primary": true}]""")
            .BuildSearchIndex();

        Assert.Equal("9", Assert.Single(await Store.SearchAsync(query, ContentRating.Pornographic)).ProviderId);
        Assert.Equal([9L], (await Store.GetLexicalContextAsync(query, ContentRating.Pornographic)).Ranks.Select(r => r.Id));
        Assert.Empty(await Store.SearchAsync(query, ContentRating.Pornographic, [10]));
    }

    [Fact]
    public async Task Of_several_exact_titles_the_popular_one_leads_even_in_a_list_of_one()
    {
        for (var i = 0; i < 30; i++)
        {
            _db.AddSeries(100 + i, "One One", popularity: 10 + i);
        }

        _db.AddSeries(6, "One", popularity: 9000).AddSeries(7, "One", popularity: 1).BuildSearchIndex();

        Assert.Equal("7", Assert.Single(await Store.SearchAsync("one", ContentRating.Pornographic, limit: 1)).ProviderId);
        Assert.Equal(["7", "6"], (await Store.SearchAsync("one", ContentRating.Pornographic, limit: 5)).Take(2).Select(r => r.ProviderId));
    }

    [Fact]
    public async Task An_exact_title_comes_before_every_longer_one()
    {
        for (var i = 0; i < 30; i++)
        {
            _db.AddSeries(100 + i, "One One");
        }

        _db.AddSeries(7, "Hito", titlesJson: """[{"title": "One", "language": "en", "is_primary": true}, {"title": "A Long Way To Say It", "language": "en", "is_primary": false}]""")
            .BuildSearchIndex();

        var results = await Store.SearchAsync("one", ContentRating.Pornographic, limit: 5);

        Assert.Equal(5, results.Count);
        Assert.Equal("7", results[0].ProviderId);
    }

    [Fact]
    public async Task GetDetailAsync_carries_every_review_site_id()
    {
        _db.AddSeries(1, "Berserk", aniListId: 30002, malId: 2, kitsuId: 8);

        var detail = await Store.GetDetailAsync(1);

        Assert.NotNull(detail);
        Assert.Equal(2, detail.MalId);
        Assert.Equal(30002, detail.AniListId);
        Assert.Equal(8, detail.KitsuId);
        Assert.Contains(detail.Links, l => l.Site == "kitsu" && l.Url == "https://kitsu.app/manga/8");
    }

    [Fact]
    public async Task GetRatingsAsync_returns_scores_for_known_ids_and_skips_unscored_and_missing()
    {
        _db.AddSeries(1, "Scored", rating: 82.5);
        _db.AddSeries(2, "Unscored");

        var ratings = await Store.GetRatingsAsync([1, 2, 3]);

        Assert.Equal(82.5, ratings[1]);
        Assert.False(ratings.ContainsKey(2));
        Assert.False(ratings.ContainsKey(3));
    }

    [Fact]
    public async Task GetRatingsAsync_reads_the_browse_table_once_it_exists()
    {
        _db.AddSeries(1, "Scored", rating: 82.5);
        using (var conn = _db.Open())
        {
            MangaBakaDumpService.BuildBrowseIndexes(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET rating = 10 WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(82.5, (await Store.GetRatingsAsync([1]))[1]);
    }

    [Fact]
    public async Task GetRatingsAsync_answers_ids_it_has_looked_up_without_the_dump_until_the_dump_changes()
    {
        _db.AddSeries(1, "Scored", rating: 82.5);
        _db.AddSeries(2, "Unscored");
        var store = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()),
            NullLogger<MangaBakaLocalStore>.Instance)
        {
            DropCache = _ => { },
        };

        Assert.Equal([1L], (await store.GetRatingsAsync([1, 2, 3])).Keys);
        store.DropScanCache();

        var again = await store.GetRatingsAsync([1, 2]);
        Assert.Equal(82.5, again[1]);
        Assert.False(again.ContainsKey(2));
        Assert.False(store.DropScanCacheIfIdle(TimeSpan.Zero));

        // The idle drop forgot them, so this reads the dump again.
        Assert.Equal(82.5, (await store.GetRatingsAsync([1]))[1]);
        Assert.True(store.DropScanCacheIfIdle(TimeSpan.Zero));

        Assert.Equal(82.5, (await store.GetRatingsAsync([1]))[1]);
        using (var conn = _db.Open())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET rating = 50 WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(50, (await store.GetRatingsAsync([1]))[1]);
    }

    [Fact]
    public async Task Similar_hides_spoiler_tags_per_series_and_backfills_safe_matches()
    {
        const string genres = """["Action","Adventure"]""";
        const string tags = """["Amnesia","Secret","Twist","Death","Pirates"]""";
        _db.AddSeries(1, "Seed", genresJson: genres, tagsJson: tags)
            .AddSeries(2, "Spoiler here", rating: 80, genresJson: genres, tagsJson: tags,
                tagsV2Json: """
                    [{"name":"amnesia","is_spoiler":true},{"name":"Secret","is_spoiler":true},
                     {"name":"Twist","is_spoiler":true},{"name":"Death","is_spoiler":true},
                     {"name":"Pirates","is_spoiler":false}]
                    """)
            .AddSeries(3, "Safe here", rating: 80, genresJson: genres, tagsJson: tags);
        var picks = await Store.GetSimilarAsync([1], [], 5);
        Assert.Equal(["Pirates"], picks.Single(p => p.ProviderId == "2").MatchedTags);
        Assert.Contains("Amnesia", picks.Single(p => p.ProviderId == "3").MatchedTags);
    }

    [Fact]
    public async Task Related_keeps_unrated_series_only_when_the_ceiling_allows_every_rating()
    {
        _db.AddSeries(1, "Seed", sequels: "[2,3,4]")
            .AddSeries(2, "Rated", rating: 70, contentRating: "safe")
            .AddSeries(3, "Unrated", rating: 70, contentRating: null)
            .AddSeries(4, "Explicit", rating: 70, contentRating: "pornographic");

        var everything = await Store.GetRelatedAsync([1], [], [.. ContentRating.All]);
        var capped = await Store.GetRelatedAsync([1], [], ContentRating.Allowed(ContentRating.Erotica));

        Assert.Equal(["2", "3", "4"], everything.Select(r => r.ProviderId).Order());
        Assert.Equal(["2"], capped.Select(r => r.ProviderId));
    }

    [Fact]
    public async Task Similar_does_not_treat_a_placeholder_credit_as_a_shared_author()
    {
        _db.AddSeries(1, "Seed", genresJson: """["Action"]""", authorsJson: """["Anthology"]""")
            .AddSeries(2, "Other anthology", rating: 80, genresJson: """["Action"]""", authorsJson: """["Anthology"]""");

        Assert.Empty(await Store.GetSimilarAsync([1], [], 5));
    }

    [Fact]
    public async Task Similar_scales_the_profile_by_the_seeds_the_dump_has()
    {
        _db.AddSeries(1, "Seed", genresJson: """["Action","Comedy"]""", authorsJson: """["Seed Author"]""")
            .AddSeries(2, "Genre match", rating: 50, genresJson: """["Action","Comedy"]""")
            .AddSeries(3, "Author match", rating: 50, genresJson: """["Action"]""", authorsJson: """["Seed Author"]""");

        var picks = await Store.GetSimilarAsync([1, 999_999], [], 5);

        Assert.Equal(["2", "3"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task Search_finds_by_primary_title_case_insensitive()
    {
        _db.AddSeries(377, "ONE PIECE", status: "releasing", year: 1997, totalChapters: "1187")
            .AddSeries(1, "Berserk")
            .BuildSearchIndex();

        var results = await Store.SearchAsync("one piece", ContentRating.Pornographic);

        var hit = Assert.Single(results);
        Assert.Equal("377", hit.ProviderId);
        Assert.Equal("ONE PIECE", hit.Title);
        Assert.Equal(1997, hit.Year);
        Assert.Equal(SeriesStatus.Ongoing, hit.Status);
        Assert.Equal(1187, hit.TotalChapters);
    }

    [Fact]
    public async Task Search_finds_by_alternative_title_from_titles_json()
    {
        _db.AddSeries(42, "Shingeki no Kyojin",
                titlesJson: """[{"title": "Attack on Titan", "language": "en", "is_primary": true}]""")
            .BuildSearchIndex();

        var results = await Store.SearchAsync("attack on titan", ContentRating.Pornographic);

        Assert.Equal("42", Assert.Single(results).ProviderId);
    }

    [Theory]
    [InlineData("名偵探柯南")]
    [InlineData("名侦探柯南")]
    public async Task Search_finds_a_chinese_title_in_either_script(string query)
    {
        _db.AddSeries(9, "Meitantei Conan",
                titlesJson: """[{"title": "名侦探柯南", "language": "zh", "is_primary": true}]""")
            .AddSeries(10, "Berserk",
                titlesJson: """[{"title": "烙印勇士", "language": "zh-hk", "is_primary": true}]""")
            .BuildSearchIndex();

        var results = await Store.SearchAsync(query, ContentRating.Pornographic);

        Assert.Equal("9", Assert.Single(results).ProviderId);
    }

    [Theory]
    [InlineData("死亡进化BIOMEGA")]
    [InlineData("死亡進化 Biomega")]
    [InlineData("BIOMEGA：死亡进化")]
    public async Task Search_finds_a_chinese_title_joined_to_its_latin_one(string query)
    {
        _db.AddSeries(12033, "Biomega",
                titlesJson: """[{"title": "死亡进化", "language": "zh", "is_primary": true}]""")
            .BuildSearchIndex();

        var results = await Store.SearchAsync(query, ContentRating.Pornographic);

        Assert.Equal("12033", Assert.Single(results).ProviderId);
    }

    [Fact]
    public async Task Joined_parts_must_name_the_same_series()
    {
        _db.AddSeries(1, "Biomega")
            .AddSeries(2, "Death Evolution",
                titlesJson: """[{"title": "死亡进化", "language": "zh", "is_primary": true}]""")
            .BuildSearchIndex();

        Assert.Empty(await Store.SearchAsync("死亡进化BIOMEGA", ContentRating.Pornographic));
    }

    [Theory]
    [InlineData("死亡进化BIOMEGA", new[] { "死亡进化", "BIOMEGA" })]
    [InlineData("異世界おじさん", new[] { "異世界おじさん" })]
    [InlineData("进击的巨人2", new[] { "进击的巨人", "2" })]
    [InlineData("Uncle from Another World", new[] { "Uncle", "from", "Another", "World" })]
    public void Script_parts_split_at_script_changes_and_punctuation(string text, string[] expected) =>
        Assert.Equal(expected, MangaBakaLocalStore.ScriptParts(text));

    [Fact]
    public async Task Exact_title_lookup_finds_a_chinese_title_in_the_other_script()
    {
        _db.AddSeries(9, "Meitantei Conan",
                titlesJson: """[{"title": "名侦探柯南", "language": "zh", "is_primary": true}]""")
            .BuildSearchIndex();

        Assert.Contains(9L, await Store.GetExactTitleIdsAsync("名偵探柯南"));
    }

    [Fact]
    public async Task Search_matches_prefix_of_last_token()
    {
        _db.AddSeries(7, "Fullmetal Alchemist").BuildSearchIndex();

        var results = await Store.SearchAsync("fullmetal alch", ContentRating.Pornographic);

        Assert.Single(results);
    }

    [Theory]
    [InlineData("what was I meant to call this mess that wouldn’t go away")]
    [InlineData("WHAT WAS I MEANT TO CALL THIS MESS THAT WOULDN'T GO AWAY?")]
    [InlineData("  What Was I Meant to Call This Mess\nThat Wouldn't Go Away?  ")]
    [InlineData("Ochinai Yogore wo Boku wa Nanto Yobeba Yokatta noka")]
    [InlineData("落ちない汚れを僕は何と呼べばよかったのか")]
    public async Task Exact_title_lookup_checks_all_variants_and_normalizes_punctuation(string query)
    {
        _db.AddSeries(353915, "Ochinai Yogore wo Boku wa Nanto Yobeba Yokatta noka",
                nativeTitle: "落ちない汚れを僕は何と呼べばよかったのか",
                titlesJson: """
                    [{"title":"What Was I Meant to Call This Mess That Wouldn't Go Away?","language":"en","is_primary":true},
                     {"title":"What Was I Meant to Call This Mess That Wouldn't Go Away?","language":"en","is_primary":false}]
                    """)
            .AddSeries(111565, "Mikoto-chan Doesn't Want to Be Hated!")
            .BuildSearchIndex();

        Assert.Equal(353915L, Assert.Single(await Store.GetExactTitleIdsAsync(query)));
    }

    [Fact]
    public async Task A_common_word_is_not_taken_for_a_misspelled_title()
    {
        _db.AddSeries(1, "Boring").AddSeries(2, "Berserk");
        for (var i = 0; i < CatalogueOptions.Default.Fuzzy.CommonWordTitles; i++)
        {
            _db.AddSeries(100 + i, $"Boxing Club {i}");
        }

        _db.BuildSearchIndex();

        Assert.Empty(await Catalogued().GetNearTitleIdsAsync("boxing"));
        Assert.Equal(2L, Assert.Single(await Catalogued().GetNearTitleIdsAsync("bersek")).Key);
    }

    [Fact]
    public async Task Exact_titles_a_caller_looked_up_are_not_looked_up_again()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();

        Assert.Equal([1L], (await Store.GetLexicalContextAsync("berserk", "safe")).ExactTitles);
        Assert.Equal([5L], (await Store.GetLexicalContextAsync("berserk", "safe", exactTitles: new HashSet<long> { 5 })).ExactTitles);
    }

    [Theory]
    [InlineData("What Was I Meant to Call This Mes", true)]
    [InlineData("mess that wouldn't go aw", true)]
    [InlineData("What Was I Meant to Call This Mess That Wouldn't Go Away?", true)]
    [InlineData("a mess that wouldn't go away", false)]
    [InlineData("call this \"mess\" that would", true)]
    [InlineData("?!", false)]
    public async Task A_query_inside_a_title_counts_as_part_of_it(string query, bool expected)
    {
        _db.AddSeries(1, "What Was I Meant to Call This Mess That Wouldn't Go Away?")
            .BuildSearchIndex();

        Assert.Equal(expected, (await Store.GetLexicalContextAsync(query, "safe")).PartOfTitle);
    }

    [Theory]
    [InlineData("mess that wouldn't go away")]
    [InlineData("wouldn't mess away go")]
    [InlineData("What Was I Meant to Call This Mes")]
    [InlineData("?!")]
    public async Task Exact_title_lookup_rejects_partial_and_reordered_queries(string query)
    {
        _db.AddSeries(1, "What Was I Meant to Call This Mess That Wouldn't Go Away?")
            .BuildSearchIndex();

        Assert.Empty(await Store.GetExactTitleIdsAsync(query));
    }

    [Theory]
    [InlineData("what was I meant to call this mess that wouldn’t go awya", 1)]
    [InlineData("what was I meant to call this mes that wouldn’t go away", 1)]
    [InlineData("what was I meant to call this mass that wouldn’t go away", 1)]
    [InlineData("what was I meant to call this mes that wouldn’t go awya", 2)]
    public async Task Near_title_lookup_tolerates_small_typos_in_long_alternative_titles(string query, int distance)
    {
        _db.AddSeries(353915, "Ochinai Yogore wo Boku wa Nanto Yobeba Yokatta noka",
                titlesJson: """[{"title":"What Was I Meant to Call This Mess That Wouldn't Go Away?"}]""")
            .AddSeries(111565, "Mikoto-chan Doesn't Want to Be Hated!")
            .AddSeries(2, "Mass")
            .BuildSearchIndex();

        var match = Assert.Single(await Catalogued().GetNearTitleIdsAsync(query));

        Assert.Equal(353915L, match.Key);
        Assert.Equal(distance, match.Value);
    }

    [Theory]
    [InlineData("bersrek", "Berserk")]
    [InlineData("bersek", "Berserk")]
    [InlineData("tokyo ghol", "Tokyo Ghoul")]
    [InlineData("Asahichan", "Asahi-chan")]
    public async Task Near_title_lookup_reuses_spelling_and_compound_search(string query, string title)
    {
        _db.AddSeries(1, "A different main title", titlesJson: System.Text.Json.JsonSerializer.Serialize(
                new[] { new { title } }))
            .BuildSearchIndex();

        Assert.Equal(1L, Assert.Single(await Catalogued().GetNearTitleIdsAsync(query)).Key);
    }

    /// <summary>More titles than one connection reads by itself, so the rest is shared between several.</summary>
    [Theory]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(900)]
    public async Task Near_title_lookup_finds_every_title_of_a_common_word_once_and_in_order(int count)
    {
        using (_db.BeginBatch())
        {
            for (var i = 1; i <= count; i++)
            {
                _db.AddSeries(i, i % 3 == 0 ? "Moon Rabbit Tales" : "Moon Rabbits");
            }
        }

        _db.BuildSearchIndex();

        var found = await Catalogued().GetNearTitleIdsAsync("moon rabbit");

        Assert.Equal(Enumerable.Range(1, count).Where(i => i % 3 != 0).Select(i => (long)i), found.Keys);
        Assert.All(found.Values, distance => Assert.Equal(1, distance));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(1001)]
    public async Task A_shared_read_gives_every_part_its_own_stretch(int count)
    {
        _db.AddSeries(1, "Berserk");
        using var first = MangaBakaLocalStore.OpenStamped(_db.Path);

        var parts = await Store.ReadInPartsAsync(first, count, (_, from, to) => new { from, to }, CancellationToken.None);

        Assert.Equal(Math.Min(count, Math.Clamp(Environment.ProcessorCount, 1, 4)), parts.Count);
        Assert.Equal(count, parts.Sum(p => p.to - p.from));
        Assert.All(parts, p => Assert.True(p.to > p.from));
        Assert.All(parts.Zip(parts.Skip(1)), pair => Assert.Equal(pair.First.to, pair.Second.from));
    }

    [Fact]
    public async Task A_shared_read_stays_on_the_dump_it_began_on_when_another_is_installed()
    {
        _db.AddSeries(1, "Berserk");
        using var first = MangaBakaLocalStore.OpenStamped(_db.Path);
        File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(1));

        var part = Assert.Single(await Store.ReadInPartsAsync(
            first, 1000, (conn, from, to) => new { conn, from, to }, CancellationToken.None));

        Assert.Same(first, part.conn);
        Assert.Equal((0L, 1000L), (part.from, part.to));
    }

    [Theory]
    [InlineData("what was I meant to call this mess")]
    [InlineData("mess this call to meant I was what that wouldn't go away")]
    [InlineData("what was I ment to call ths mes that wouldn’t go awya")]
    public async Task Near_title_lookup_does_not_promote_fragments_or_loose_matches(string query)
    {
        _db.AddSeries(1, "What Was I Meant to Call This Mess That Wouldn't Go Away?")
            .BuildSearchIndex();

        Assert.Empty(await Catalogued().GetNearTitleIdsAsync(query));
    }

    [Theory]
    [InlineData("love", 1L)]
    [InlineData("cafe latte", 4L)]
    [InlineData("나 혼자만 레벨업", 5L)]
    public async Task Exact_title_lookup_finds_the_equal_title_among_ones_that_share_its_words(string query, long id)
    {
        _db.AddSeries(1, "Love")
            .AddSeries(2, "Lovely Love")
            .AddSeries(3, "Love, Again")
            .AddSeries(4, "Café Latte")
            .AddSeries(5, "나 혼자만 레벨업")
            .AddSeries(6, "나 혼자만 레벨업 외전")
            .BuildSearchIndex();

        Assert.Equal(id, Assert.Single(await Store.GetExactTitleIdsAsync(query)));
    }

    [Fact]
    public async Task Near_title_lookup_still_reaches_a_title_through_the_last_tokens_prefix()
    {
        _db.AddSeries(1, "One Piece")
            .AddSeries(2, "One Piece Party Special")
            .AddSeries(3, "Lovely Pieces")
            .BuildSearchIndex();

        var match = Assert.Single(await Catalogued().GetNearTitleIdsAsync("one piec"));

        Assert.Equal(1L, match.Key);
        Assert.Equal(1, match.Value);
    }

    [Fact]
    public async Task Exact_title_lookup_is_not_limited_by_lexical_candidate_depth()
    {
        for (var i = 1; i <= 30; i++)
        {
            _db.AddSeries(i, "The Same Title", popularity: i);
        }

        _db.AddSeries(31, "The Same Title: A Sequel")
            .AddSeries(32, "The Same Title", state: "merged", mergedWith: "1")
            .BuildSearchIndex();

        var ids = await Store.GetExactTitleIdsAsync("the same title");

        Assert.Equal(Enumerable.Range(1, 30).Select(i => (long)i), ids.Order());
    }

    [Theory]
    [InlineData("I want to put the cheeky Asahichan in her place")]
    [InlineData("I want to put the cheeky Asahi-chan in her place")]
    [InlineData("I want to teach that cheeky Asahichan a lesson")]
    [InlineData("Namaiki Asahichan o Wakarasetai")]
    [InlineData("ナマイキ旭ちゃんをわからせたい")]
    [InlineData("I Wanna Set This Cocky Asahichan Straight")]
    public async Task Search_title_variants_resolve_to_one_canonical_series(string query)
    {
        const string title = "I Wanna Set This Cocky Asahi-chan Straight";
        _db.AddSeries(351135, title,
                nativeTitle: "ナマイキ旭ちゃんをわからせたい",
                romanizedTitle: "Namaiki Asahi-chan o Wakarasetai",
                titlesJson: """
                    [{"title":"I Wanna Set This Cocky Asahi-chan Straight","language":"en","is_primary":true},
                     {"title":"I Want to Put the Cheeky Asahi-chan in Her Place","language":"en","is_primary":false},
                     {"title":"I Want to Teach that Cheeky Asahi-chan a Lesson","language":"en","is_primary":false}]
                    """)
            .BuildSearchIndex();

        // This is also the lexical entry point used by smart search.
        var outcome = await Catalogued().SearchWithCorrectionAsync(query, ContentRating.Safe);

        var hit = Assert.Single(outcome.Items);
        Assert.Equal("351135", hit.ProviderId);
        Assert.Equal(title, hit.Title);
        Assert.Null(outcome.CorrectedQuery);
    }

    [Fact]
    public async Task Joined_title_words_preserve_exact_hits_filters_and_deduplication()
    {
        _db.AddSeries(1, "Asahichan")
            .AddSeries(2, "Asahi-chan", titlesJson: """[{"title":"Asahi chan"}]""")
            .AddSeries(3, "Asahi-chan", contentRating: "pornographic")
            .AddSeries(4, "Asahi-chan", type: "novel")
            .AddSeries(5, "Asahi-chan", state: "merged", mergedWith: "2")
            .AddSeries(6, "Asahi meets Chan")
            .BuildSearchIndex();

        var store = Catalogued();
        var outcome = await store.SearchWithCorrectionAsync("Asahichan", ContentRating.Safe);
        Assert.Equal(["1", "2"], outcome.Items.Select(hit => hit.ProviderId));

        var restricted = await store.SearchWithCorrectionAsync(
            "Asahichan", ContentRating.Safe, restrictToIds: [2L]);
        Assert.Equal("2", Assert.Single(restricted.Items).ProviderId);

        var limited = await store.SearchWithCorrectionAsync("Asahichan", ContentRating.Safe, limit: 1);
        Assert.Equal("1", Assert.Single(limited.Items).ProviderId);
    }

    [Fact]
    public async Task Joined_title_words_must_be_adjacent_within_one_variant()
    {
        _db.AddSeries(1, "Asahi meets Chan")
            .AddSeries(2, "Asahi", titlesJson: """[{"title":"Chan"}]""")
            .BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync("Asahichan", ContentRating.Safe);

        Assert.Empty(outcome.Items);
    }

    [Fact]
    public async Task Search_excludes_merged_series()
    {
        _db.AddSeries(10, "Naruto", state: "merged", mergedWith: "11")
            .AddSeries(11, "Naruto")
            .BuildSearchIndex();

        var results = await Store.SearchAsync("naruto", ContentRating.Pornographic);

        Assert.Equal("11", Assert.Single(results).ProviderId);
    }

    [Fact]
    public async Task Search_ranks_popular_series_first_on_equal_match()
    {
        _db.AddSeries(1, "Bleach", popularity: 500)
            .AddSeries(2, "Bleach", popularity: 3)
            .BuildSearchIndex();

        var results = await Store.SearchAsync("bleach", ContentRating.Pornographic);

        Assert.Equal("2", results[0].ProviderId);
    }

    [Fact]
    public async Task Search_applies_the_callers_content_rating_ceiling()
    {
        _db.AddSeries(1, "Ceiling Test", contentRating: "safe")
            .AddSeries(2, "Ceiling Test", contentRating: "suggestive")
            .AddSeries(3, "Ceiling Test", contentRating: "erotica")
            .AddSeries(4, "Ceiling Test", contentRating: "pornographic")
            .BuildSearchIndex();

        var safe = await Store.SearchAsync("ceiling test", ContentRating.Safe);
        var suggestive = await Store.SearchAsync("ceiling test", ContentRating.Suggestive);

        // The ceiling is the caller's own MakiUser.MaxContentRating. It used to be read from the
        // instance-wide discover.maxcontentrating, which the PerUserData migration deletes, so every
        // user was silently filtered at the permissive default no matter what their account said.
        Assert.Equal(["1"], safe.Select(r => r.ProviderId));
        Assert.Equal(["1", "2"], suggestive.Select(r => r.ProviderId).Order());
    }

    [Fact]
    public async Task Search_fails_closed_on_a_ceiling_it_does_not_recognize()
    {
        _db.AddSeries(1, "Fallback", contentRating: "safe")
            .AddSeries(2, "Fallback", contentRating: "erotica")
            .BuildSearchIndex();

        // An empty ceiling is what an unauthenticated CurrentUserContext carries. Falling back to
        // the permissive default here would make "no user" the least restricted caller there is.
        var results = await Store.SearchAsync("fallback", string.Empty);

        Assert.Equal("1", Assert.Single(results).ProviderId);
    }

    [Fact]
    public async Task Get_drops_tags_the_series_marks_as_spoilers()
    {
        _db.AddSeries(1, "Dandadan",
            tagsJson: """["Youkai", "Amnesia", "Aliens", "Body Horror"]""",
            tagsV2Json: """
                [{"name":"Youkai","weight":"core"},
                 {"name":"Amnesia","weight":"recurrent","is_spoiler":true},
                 {"name":"body horror","weight":"incidental","is_spoiler":true}]
                """);

        var metadata = await Store.GetAsync("1");

        // "Aliens" survives despite having no tags_v2 entry; the match is case-insensitive.
        Assert.Equal(["Youkai", "Aliens"], metadata!.Tags);
    }

    [Fact]
    public async Task Get_keeps_every_tag_when_the_series_has_no_tags_v2()
    {
        _db.AddSeries(1, "Old Entry", tagsJson: """["Amnesia", "Pirates"]""");

        var metadata = await Store.GetAsync("1");

        Assert.Equal(["Amnesia", "Pirates"], metadata!.Tags);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"name":"Amnesia","is_spoiler":true}""")]
    [InlineData("""[{"is_spoiler":true},"loose string",null]""")]
    public void Malformed_tags_v2_leaves_the_tag_list_untouched(string json)
    {
        List<string> tags = ["Amnesia", "Pirates"];

        Assert.Equal(["Amnesia", "Pirates"], MangaBakaLocalStore.WithoutSpoilerTags(tags, json));
    }

    [Fact]
    public async Task Get_maps_all_fields()
    {
        _db.AddSeries(377, "ONE PIECE",
            nativeTitle: "ãƒ¯ãƒ³ãƒ”ãƒ¼ã‚¹",
            description: "Pirates.",
            year: 1997,
            status: "releasing",
            finalVolume: "115",
            totalChapters: "1187",
            authorsJson: """["Eiichirou Oda"]""",
            artistsJson: """["Eiichirou Oda", "Someone Else"]""",
            genresJson: """["Action", "Adventure"]""",
            tagsJson: """["Pirates"]""",
            coverUrl: "https://images.mangabaka.dev/cover.png",
            aniListId: 30013,
            malId: 13,
            mangaUpdatesId: "pb8uwds");

        var metadata = await Store.GetAsync("377");

        Assert.NotNull(metadata);
        Assert.Equal("377", metadata.ProviderId);
        Assert.Equal("ONE PIECE", metadata.Title);
        Assert.Equal("ãƒ¯ãƒ³ãƒ”ãƒ¼ã‚¹", metadata.OriginalTitle);
        Assert.Equal("Pirates.", metadata.Description);
        Assert.Equal(1997, metadata.Year);
        Assert.Equal(SeriesStatus.Ongoing, metadata.Status);
        Assert.Equal(115, metadata.TotalVolumes);
        Assert.Equal(1187, metadata.TotalChapters);
        Assert.Equal("Eiichirou Oda", metadata.AuthorStory);
        Assert.Equal("Eiichirou Oda, Someone Else", metadata.AuthorArt);
        Assert.Equal(["Action", "Adventure"], metadata.Genres);
        Assert.Equal(["Pirates"], metadata.Tags);
        Assert.Equal("https://images.mangabaka.dev/cover.png", metadata.CoverUrl);
        Assert.Equal("https://mangabaka.org/377", metadata.WebUrl);
        Assert.Equal(377, metadata.MangaBakaId);
        Assert.Equal(30013, metadata.AniListId);
        Assert.Equal(13, metadata.MalId);
        Assert.Equal("pb8uwds", metadata.MangaUpdatesId);
    }

    [Fact]
    public async Task Get_keeps_every_primary_title_with_the_language_it_is_written_in()
    {
        // The dump tags each title with a language, and everything that was neither English nor
        // native used to be dropped before is_primary was even looked at — so the Spanish, French
        // and romanized titles never reached a Series row and nothing could select one.
        _db.AddSeries(
            700,
            "Berserk",
            titlesJson: """
                [
                  {"title": "Berserk", "language": "en", "is_primary": true},
                  {"title": "ベルセルク", "language": "ja", "traits": ["native"], "is_primary": true},
                  {"title": "Berserk: La Edicion Definitiva", "language": "es", "is_primary": true},
                  {"title": "Berserk (Glenat)", "language": "fr", "is_primary": true},
                  {"title": "Berserk - alternate spelling", "language": "en", "is_primary": false}
                ]
                """);

        var metadata = await Store.GetAsync("700");

        Assert.NotNull(metadata);
        Assert.Equal("Berserk", metadata.Title);
        Assert.Equal("ベルセルク", metadata.OriginalTitle);
        // Primary entries first, then the non-primary alternate spellings — which are what the
        // alt-title line showed before any of this carried a language, so they stay.
        Assert.Equal(
            [
                new LocalizedTitle("Berserk: La Edicion Definitiva", "es"),
                new LocalizedTitle("Berserk (Glenat)", "fr"),
                new LocalizedTitle("Berserk - alternate spelling", "en"),
            ],
            metadata.AltTitles);
    }

    [Fact]
    public async Task Get_takes_the_original_script_over_a_romanization_for_the_native_title()
    {
        // Both are tagged "native" and the romanization is listed first, which used to be what
        // landed in OriginalTitle — the one field that is supposed to be the original script.
        _db.AddSeries(
            702,
            "Cool Girl",
            titlesJson: """
                [
                  {"title": "Cool Girl", "language": "en", "is_primary": true},
                  {"title": "Kakkoi Onnanoko", "language": "ja-Latn", "traits": ["native"], "is_primary": true},
                  {"title": "カッコいい女の子", "language": "ja", "traits": ["native"], "is_primary": true}
                ]
                """);

        var metadata = await Store.GetAsync("702");

        Assert.NotNull(metadata);
        Assert.Equal("カッコいい女の子", metadata.OriginalTitle);
        // The romanization is still offered, tagged as the romanization it is.
        Assert.Equal([new LocalizedTitle("Kakkoi Onnanoko", "ja-latn")], metadata.AltTitles);
    }

    [Fact]
    public async Task Get_keeps_a_primary_title_that_carries_no_language()
    {
        // Usable as a name, just not selectable by a preference — which is what a null code means.
        _db.AddSeries(
            701,
            "Berserk",
            titlesJson: """
                [
                  {"title": "Berserk", "language": "en", "is_primary": true},
                  {"title": "Berserk Deluxe Edition", "is_primary": true}
                ]
                """);

        var metadata = await Store.GetAsync("701");

        Assert.NotNull(metadata);
        Assert.Equal([new LocalizedTitle("Berserk Deluxe Edition", null)], metadata.AltTitles);
    }

    [Fact]
    public async Task Get_parses_fractional_chapter_counts()
    {
        _db.AddSeries(5, "Some Series", totalChapters: "112.5");

        var metadata = await Store.GetAsync("5");

        Assert.Equal(112, metadata!.TotalChapters);
    }

    [Fact]
    public async Task Get_follows_merged_chain_to_canonical_series()
    {
        _db.AddSeries(10, "Old Entry", state: "merged", mergedWith: "20")
            .AddSeries(20, "Canonical Entry");

        var metadata = await Store.GetAsync("10");

        Assert.Equal("20", metadata!.ProviderId);
        Assert.Equal("Canonical Entry", metadata.Title);
    }

    [Fact]
    public async Task Get_returns_null_for_unknown_or_invalid_ids()
    {
        _db.AddSeries(1, "Something");

        Assert.Null(await Store.GetAsync("999"));
        Assert.Null(await Store.GetAsync("not-a-number"));
    }

    // --- related titles --------------------------------------------------------------------

    private void SeedDressUpDarling()
    {
        _db.AddSeries(4323, "My Dress-Up Darling", romanizedTitle: "Sono Bisque Doll wa Koi o Suru",
            relationshipsV2: """
                [{"to_series_id": 572901, "relation_type": "spin_off"},
                 {"to_series_id": 9001, "relation_type": "parody"},
                 {"to_series_id": 372561, "relation_type": "alternative"}]
                """,
            sequels: "[9002]");
        _db.AddSeries(372561, "My Dress-Up Darling", state: "merged", mergedWith: "4323");
        _db.AddSeries(572901, "My Dress-Up Darling XOXO!", state: "merged", mergedWith: "2428");
        _db.AddSeries(2428, "My Dress-Up Darling XOXO!", nativeTitle: "ビスク・ドールでチュ♡",
            romanizedTitle: "Bisque Doll de Chu",
            titlesJson: """[{"title": "Smooch with a Bisque Doll", "language": "en", "is_primary": false}]""",
            relationshipsV2: """[{"to_series_id": 4323, "relation_type": "parent"}]""");
        _db.AddSeries(9001, "Sono Bisque Doll wa Koi o Suru dj - Love", type: "doujinshi", contentRating: "pornographic");
        _db.AddSeries(9002, "My Dress-Up Darling 2");
    }

    [Fact]
    public async Task RelatedTitles_follow_every_relation_type_and_merged_rows()
    {
        SeedDressUpDarling();

        var titles = await Store.GetRelatedTitlesAsync(4323);

        string[] expected =
        [
            "My Dress-Up Darling XOXO!", "ビスク・ドールでチュ♡", "Bisque Doll de Chu", "Smooch with a Bisque Doll",
            "Sono Bisque Doll wa Koi o Suru dj - Love", "My Dress-Up Darling 2"
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), titles.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RelatedTitles_resolve_a_merged_seed_and_never_return_it()
    {
        SeedDressUpDarling();

        var fromAlias = await Store.GetRelatedTitlesAsync(372561);

        Assert.Equal(
            (await Store.GetRelatedTitlesAsync(4323)).Order(StringComparer.Ordinal),
            fromAlias.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("My Dress-Up Darling", fromAlias);
    }

    [Fact]
    public async Task RelatedTitles_is_empty_without_the_dump()
    {
        var missingFile = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(Path.Combine(Path.GetTempPath(), "does-not-exist.db"), Path.GetTempPath()),
            NullLogger<MangaBakaLocalStore>.Instance);

        Assert.Empty(await missingFile.GetRelatedTitlesAsync(4323));
    }

    // --- typo tolerance ---------------------------------------------------------------------

    [Fact]
    public async Task Search_rescues_a_misspelled_title()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync("berserck", ContentRating.Pornographic);

        Assert.Equal("1", Assert.Single(outcome.Items).ProviderId);
        Assert.Equal("berserk", outcome.CorrectedQuery);
    }

    /// <summary>
    /// A cold catalogue costs seconds to build, so the rescue does not wait for it: this search
    /// answers exactly and starts the build, and a later one gets the correction.
    /// </summary>
    [Fact]
    public async Task Search_with_a_cold_catalogue_answers_exact_and_builds_it_in_the_background()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();
        var dumpOptions = new MangaBakaDumpOptions(_db.Path, Path.GetTempPath());
        var cache = new CatalogueIndexCache(dumpOptions, NullLogger<CatalogueIndexCache>.Instance);
        var store = new MangaBakaLocalStore(
            dumpOptions, NullLogger<MangaBakaLocalStore>.Instance, cache, CatalogueOptions.Default);

        var cold = await store.SearchWithCorrectionAsync("berserck", ContentRating.Pornographic);

        Assert.Empty(cold.Items);
        Assert.Null(cold.CorrectedQuery);

        await cache.GetAsync();
        var warm = await store.SearchWithCorrectionAsync("berserck", ContentRating.Pornographic);

        Assert.Equal("berserk", warm.CorrectedQuery);
    }

    [Fact]
    public async Task Search_without_the_catalogue_indexes_stays_exact()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();

        var outcome = await Store.SearchWithCorrectionAsync("berserck", ContentRating.Pornographic);

        Assert.Empty(outcome.Items);
        Assert.Null(outcome.CorrectedQuery);
    }

    /// <summary>
    /// A query that already works never pays for the second FTS round trip, and never risks a
    /// correction displacing the spelling that matched.
    /// </summary>
    [Fact]
    public async Task Search_skips_the_rescue_when_the_exact_pass_answered()
    {
        for (var i = 1; i <= 6; i++)
        {
            _db.AddSeries(i, $"Berserk Volume {i}");
        }

        _db.AddSeries(10, "Berserker Rage").BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync("berserk", ContentRating.Pornographic);

        Assert.Null(outcome.CorrectedQuery);
    }

    /// <summary>
    /// Appending rather than merging by score is the whole guarantee: a respelling can never push
    /// a title that genuinely matched down the page. The fusion upstream reads this order as ranks.
    /// </summary>
    [Fact]
    public async Task Rescued_rows_come_after_exact_ones()
    {
        // "Berserk" has to be the clearly more common spelling for the rescue to offer it at all;
        // see FuzzyOptions.MinCorrectionDominance.
        _db.AddSeries(1, "Bersek Chronicles");
        for (var i = 2; i <= 6; i++)
        {
            _db.AddSeries(i, $"Berserk {i}");
        }

        _db.BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync("bersek", ContentRating.Pornographic);

        Assert.Equal("1", outcome.Items[0].ProviderId);
        Assert.True(outcome.Items.Count > 1, "the rescue should have added the correctly spelled titles");
        // No correction is reported: "bersek" is itself a word in this fixture's index, so the user
        // was not told they mistyped even though the widened query found more.
        Assert.Null(outcome.CorrectedQuery);
    }

    [Fact]
    public async Task Fuzzy_can_be_turned_off()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();

        var options = CatalogueOptions.Default with
        {
            Fuzzy = FuzzyOptions.Default with { Enabled = false },
        };

        var outcome = await Catalogued(options).SearchWithCorrectionAsync("berserck", ContentRating.Pornographic);
        Assert.Empty(outcome.Items);
    }

    // --- credits ----------------------------------------------------------------------------

    [Fact]
    public async Task A_bare_author_term_lists_their_works_by_popularity()
    {
        _db.AddSeries(1, "Later", authorsJson: """["Junji Ito"]""", popularity: 900)
            .AddSeries(2, "Famous", authorsJson: """["Junji Ito"]""", popularity: 3)
            .AddSeries(3, "Somebody Else", authorsJson: """["Other Person"]""")
            .BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync(
            "author:\"Junji Ito\"", ContentRating.Pornographic);

        Assert.Equal(["2", "1"], outcome.Items.Select(i => i.ProviderId));
        Assert.Equal("Junji Ito", Assert.Single(outcome.Credits).Name);
    }

    [Fact]
    public async Task A_credit_term_narrows_the_title_search()
    {
        _db.AddSeries(1, "Uzumaki", authorsJson: """["Junji Ito"]""")
            .AddSeries(2, "Uzumaki Doppelganger", authorsJson: """["Other Person"]""")
            .BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync(
            "author:\"Junji Ito\" uzumaki", ContentRating.Pornographic);

        Assert.Equal("1", Assert.Single(outcome.Items).ProviderId);
    }

    [Fact]
    public async Task An_unquoted_author_value_still_searches_its_leftover_words()
    {
        _db.AddSeries(1, "Uzumaki", authorsJson: """["Junji Ito"]""")
            .AddSeries(2, "Tomie", authorsJson: """["Junji Ito"]""")
            .BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync(
            "author:junji ito uzumaki", ContentRating.Pornographic);

        Assert.Equal("1", Assert.Single(outcome.Items).ProviderId);
    }

    /// <summary>An author nobody has is an answer of "nothing", not an unfiltered title search.</summary>
    [Fact]
    public async Task An_unknown_author_returns_nothing_rather_than_everything()
    {
        _db.AddSeries(1, "Berserk", authorsJson: """["Kentaro Miura"]""").BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync(
            "author:\"Nobody\" berserk", ContentRating.Pornographic);

        Assert.Empty(outcome.Items);
    }

    [Fact]
    public async Task A_studio_term_matches_publishers()
    {
        _db.AddSeries(1, "A", publishersJson: """[{"name": "Shueisha"}]""")
            .AddSeries(2, "B", publishersJson: """[{"name": "Kodansha"}]""")
            .BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync("studio:shueisha", ContentRating.Pornographic);

        Assert.Equal("1", Assert.Single(outcome.Items).ProviderId);
    }

    [Fact]
    public async Task An_explicit_id_restriction_bounds_the_results()
    {
        _db.AddSeries(1, "Berserk").AddSeries(2, "Berserk Gaiden").BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync(
            "berserk", ContentRating.Pornographic, restrictToIds: [2L]);

        Assert.Equal("2", Assert.Single(outcome.Items).ProviderId);
    }

    /// <summary>An empty restriction is "nobody matched", not "no restriction".</summary>
    [Fact]
    public async Task An_empty_id_restriction_returns_nothing()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();

        var outcome = await Catalogued().SearchWithCorrectionAsync(
            "berserk", ContentRating.Pornographic, restrictToIds: []);

        Assert.Empty(outcome.Items);
    }

    [Fact]
    public void BuildFuzzyMatchExpression_is_an_and_of_ors_and_stars_only_the_original()
    {
        _db.AddSeries(1, "Berserk").AddSeries(2, "Saga").BuildSearchIndex();

        var expression = MangaBakaLocalStore.BuildFuzzyMatchExpression(
            "berserck saga", Terms(), FuzzyOptions.Default, out var corrected);

        // Flattening this into one OR would return every title containing any spelling of any
        // token, which on a two-word query is most of the catalogue.
        Assert.NotNull(expression);
        Assert.Contains(" AND ", expression);
        Assert.Contains("\"berserck\" OR \"berserk\"", expression);
        // The prefix star belongs to the original last token, never to a guessed spelling.
        Assert.Contains("\"saga\" *", expression);
        Assert.DoesNotContain("\"berserk\" *", expression);
        Assert.Equal("berserk saga", corrected);
    }

    /// <summary>
    /// The "showing results for ..." line must not rewrite a word the index already knows. Widening
    /// "vinland" to "island" is a reasonable thing to OR into the query and a nonsense thing to tell
    /// somebody they searched for.
    /// </summary>
    [Fact]
    public void The_corrected_query_only_rewrites_words_the_index_has_never_seen()
    {
        _db.AddSeries(1, "Vinland Saga");
        for (var i = 2; i <= 6; i++)
        {
            _db.AddSeries(i, $"Island Story {i}");
        }

        _db.BuildSearchIndex();

        MangaBakaLocalStore.BuildFuzzyMatchExpression(
            "vinland sga", Terms(), FuzzyOptions.Default, out var corrected);

        Assert.True(corrected is null || corrected.StartsWith("vinland ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A token one edit from several different words has no single correction, only a most common
    /// one. All of them still go into the query; none of them is claimed as what the user meant.
    /// </summary>
    [Fact]
    public void An_ambiguous_token_is_not_claimed_as_a_correction()
    {
        _db.AddSeries(1, "Saga").AddSeries(2, "Sea").AddSeries(3, "Ska").BuildSearchIndex();

        var expression = MangaBakaLocalStore.BuildFuzzyMatchExpression(
            "sga", Terms(), FuzzyOptions.Default, out var corrected);

        Assert.NotNull(expression);
        Assert.Contains("saga", expression);
        Assert.Null(corrected);
    }

    [Fact]
    public void BuildFuzzyMatchExpression_is_null_when_nothing_needs_respelling()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();

        Assert.Null(MangaBakaLocalStore.BuildFuzzyMatchExpression(
            "berserk", Terms(), FuzzyOptions.Default, out _));
    }

    /// <summary>
    /// Trending has to rank on the ratio of the two ranks, not their difference. Rank positions are
    /// far denser in the tail than at the head, so a difference makes a drifting no-name in the
    /// 100k band beat any real mover near the front, which is the whole reason the rail filled up
    /// with one corner of the catalogue.
    /// </summary>
    [Fact]
    public async Task Trending_ranks_on_relative_climb_not_absolute_rank_positions()
    {
        _db.AddSeries(1, "Real Mover", rating: 8.0, coverUrl: "c", popularity: 100,
                popularityHistory1W: 300, popularityHistory1Mo: 900)
            .AddSeries(2, "Tail Drifter", rating: 8.0, coverUrl: "c", popularity: 950,
                popularityHistory1W: 962, popularityHistory1Mo: 975);

        var rail = await Store.GetBrowseAsync(BrowseFeed.Trending, 10);

        Assert.Equal(["Real Mover", "Tail Drifter"], rail.Select(r => r.Title));
    }

    /// <summary>
    /// Cards carry the dump's ThumbHash for the client's placeholder, and a dump without the column
    /// still hydrates, with no hash.
    /// </summary>
    [Fact]
    public async Task Cards_carry_the_thumbhash_and_a_dump_without_the_column_still_hydrates()
    {
        _db.AddSeries(1, "Real Mover", rating: 8.0, coverUrl: "c", popularity: 100);
        using (var conn = _db.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE series SET cover_raw_thumbhash = 'GRYOPQgHiH+GVpgXeGR4Z3iAmGQJ' WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal("GRYOPQgHiH+GVpgXeGR4Z3iAmGQJ", Assert.Single(await Store.GetBrowseAsync(BrowseFeed.Popular, 10)).ThumbHash);
        Assert.Equal("GRYOPQgHiH+GVpgXeGR4Z3iAmGQJ", Assert.Single(await Store.GetByIdsAsync([1])).ThumbHash);

        using (var conn = _db.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "ALTER TABLE series DROP COLUMN cover_raw_thumbhash";
            cmd.ExecuteNonQuery();
        }

        Assert.Null(Assert.Single(await Store.GetBrowseAsync(BrowseFeed.Popular, 10)).ThumbHash);
        Assert.Null(Assert.Single(await Store.GetByIdsAsync([1])).ThumbHash);
    }

    /// <summary>
    /// Trending cards carry the month's climb, the figure the chart prints beside each rank; other
    /// feeds carry none.
    /// </summary>
    [Fact]
    public async Task Trending_cards_carry_the_months_climb()
    {
        _db.AddSeries(1, "Real Mover", rating: 8.0, coverUrl: "c", popularity: 100,
            popularityHistory1W: 300, popularityHistory1Mo: 900);

        var trending = await Store.GetBrowseAsync(BrowseFeed.Trending, 10);
        var popular = await Store.GetBrowseAsync(BrowseFeed.Popular, 10);

        Assert.Equal(800, Assert.Single(trending).Climb);
        Assert.Null(Assert.Single(popular).Climb);
    }

    /// <summary>
    /// The ratio is taken over the week, not the month, because a month-wide ratio only asks
    /// whether a title climbed at some point in the last month. A title that spiked three weeks ago
    /// and has been sliding since still wins that comparison; it is not trending, it is decaying.
    /// Measured on the real dump, Rebuild World sat 11th on the month-wide sort (1159 -> 917) while
    /// falling that week (895 -> 917).
    /// </summary>
    [Fact]
    public async Task Trending_demotes_a_stale_spike_that_is_no_longer_climbing()
    {
        _db.AddSeries(1, "Stale Spike", rating: 8.0, coverUrl: "c", popularity: 917,
                popularityHistory1W: 895, popularityHistory1Mo: 1159)
            .AddSeries(2, "Still Climbing", rating: 8.0, coverUrl: "c", popularity: 800,
                popularityHistory1W: 900, popularityHistory1Mo: 1000);

        var rail = await Store.GetBrowseAsync(BrowseFeed.Trending, 10);

        // Both are up over the month, so the old sort ranked Stale Spike first on 1.26x against
        // 1.25x. On the week it is going backwards and the one still moving takes the rail.
        Assert.Equal(["Still Climbing", "Stale Spike"], rail.Select(r => r.Title));
    }

    /// <summary>
    /// The longer horizons are a gate, not the measure: a one-week bounce inside a long slide is
    /// noise, and a title has to be up over the month and the quarter as well to reach the rail.
    /// </summary>
    [Fact]
    public async Task Trending_excludes_a_weekly_bounce_inside_a_longer_slide()
    {
        _db.AddSeries(1, "Dead Cat Bounce", rating: 8.0, coverUrl: "c", popularity: 700,
                popularityHistory1W: 900, popularityHistory1Mo: 400, popularityHistory3Mo: 180)
            .AddSeries(2, "Genuine Climb", rating: 8.0, coverUrl: "c", popularity: 700,
                popularityHistory1W: 780, popularityHistory1Mo: 900, popularityHistory3Mo: 1400);

        var rail = await Store.GetBrowseAsync(BrowseFeed.Trending, 10);

        Assert.Equal(["Genuine Climb"], rail.Select(r => r.Title));
    }

    /// <summary>
    /// A null quarter is a title that had no rank a quarter ago, i.e. new. It is judged on the legs
    /// that exist rather than dropped, or the rail could never surface a breakout.
    /// </summary>
    [Fact]
    public async Task Trending_keeps_a_new_title_with_no_quarter_history()
    {
        _db.AddSeries(1, "Brand New Hit", rating: 8.0, coverUrl: "c", popularity: 600,
            popularityHistory1W: 780, popularityHistory1Mo: 2600, popularityHistory3Mo: null);

        var rail = await Store.GetBrowseAsync(BrowseFeed.Trending, 10);

        Assert.Equal(["Brand New Hit"], rail.Select(r => r.Title));
    }

    /// <summary>
    /// The rail is a shallow slice on purpose: outside it a rank move doesn't mean the same thing,
    /// and the deep tail is where the noise lives. The ceiling is 1000, not merely "not the deep
    /// tail" — a title just outside it is excluded too, which is what keeps the rail off the
    /// under-25-chapter titles published this year that a looser ceiling filled it with.
    /// </summary>
    [Fact]
    public async Task Trending_excludes_titles_below_the_popularity_ceiling()
    {
        _db.AddSeries(1, "Deep Tail Spike", rating: 8.0, coverUrl: "c", popularity: 60_000,
                popularityHistory1W: 120_000, popularityHistory1Mo: 250_000)
            .AddSeries(2, "Just Outside", rating: 8.0, coverUrl: "c", popularity: 1_400,
                popularityHistory1W: 1_700, popularityHistory1Mo: 2_000);

        Assert.Empty(await Store.GetBrowseAsync(BrowseFeed.Trending, 10));
    }

    /// <summary>
    /// A title with no history to compare against is not trending, it is unmeasured. The week and
    /// the month are both required: the week is what the rail ranks on, and the month is the gate
    /// that says the climb is more than a blip.
    /// </summary>
    [Fact]
    public async Task Trending_skips_rows_with_no_popularity_history()
    {
        _db.AddSeries(1, "No History", rating: 8.0, coverUrl: "c", popularity: 50)
            .AddSeries(2, "Month Only", rating: 8.0, coverUrl: "c", popularity: 300,
                popularityHistory1Mo: 1100)
            .AddSeries(3, "Climber", rating: 8.0, coverUrl: "c", popularity: 400,
                popularityHistory1W: 700, popularityHistory1Mo: 1200);

        var rail = await Store.GetBrowseAsync(BrowseFeed.Trending, 10);

        Assert.Equal(["Climber"], rail.Select(r => r.Title));
    }

    /// <summary>
    /// The rails apply whatever ceiling the caller passes and hold no floor of their own — the
    /// Discover page builds one cached set per viewer ceiling, so a hardcoded one here would
    /// override the account's setting in both directions.
    /// </summary>
    [Fact]
    public async Task A_browse_rail_honours_the_callers_content_rating_ceiling()
    {
        _db.AddSeries(1, "Safe One", rating: 8.0, coverUrl: "c", popularity: 10, contentRating: "safe")
            .AddSeries(2, "Explicit One", rating: 9.0, coverUrl: "c", popularity: 20, contentRating: "pornographic");

        var restricted = await Store.GetBrowseAsync(
            BrowseFeed.Popular, 10, filters: new RecommendationFilters(ContentRatings: ContentRating.Allowed(ContentRating.Safe)));
        var permitted = await Store.GetBrowseAsync(
            BrowseFeed.Popular, 10, filters: new RecommendationFilters(ContentRatings: ContentRating.Allowed(ContentRating.Pornographic)));

        Assert.Equal(["Safe One"], restricted.Select(r => r.Title));
        Assert.Equal(["Safe One", "Explicit One"], permitted.Select(r => r.Title));
    }

    [Fact]
    public async Task A_safe_ceiling_asking_for_only_pornographic_rows_gets_none()
    {
        _db.AddSeries(1, "Safe One", rating: 8.0, coverUrl: "c", popularity: 10, contentRating: "safe")
            .AddSeries(2, "Explicit One", rating: 9.0, coverUrl: "c", popularity: 20, contentRating: "pornographic");

        var clamped = ContentRating.Clamp([ContentRating.Pornographic], ContentRating.Safe);
        var rail = await Store.GetBrowseAsync(
            BrowseFeed.Popular, 10, filters: new RecommendationFilters(ContentRatings: clamped));

        Assert.DoesNotContain("Explicit One", rail.Select(r => r.Title));
    }

    [Fact]
    public async Task A_release_floor_keeps_only_titles_published_on_or_after_it()
    {
        _db.AddSeries(1, "Old", rating: 8.0, coverUrl: "c", publishedStartDate: "2024-05-01")
            .AddSeries(2, "Edge", rating: 8.0, coverUrl: "c", publishedStartDate: "2025-10-27")
            .AddSeries(3, "Recent", rating: 8.0, coverUrl: "c", publishedStartDate: "2026-02-01")
            .AddSeries(4, "Undated", rating: 8.0, coverUrl: "c");

        var rail = await Store.GetBrowseAsync(BrowseFeed.New, 10, releasedSince: new DateOnly(2025, 10, 27));

        Assert.Equal(["Recent", "Edge"], rail.Select(r => r.Title));
    }

    [Fact]
    public async Task An_empty_content_rating_list_matches_nothing_rather_than_everything()
    {
        _db.AddSeries(1, "Safe One", rating: 8.0, coverUrl: "c", popularity: 10, contentRating: "safe")
            .AddSeries(2, "Explicit One", rating: 9.0, coverUrl: "c", popularity: 20, contentRating: "pornographic");

        var rail = await Store.GetBrowseAsync(
            BrowseFeed.Popular, 10, filters: new RecommendationFilters(ContentRatings: []));

        Assert.Empty(rail);
    }

    [Theory]
    [InlineData(new[] { "pornographic" }, "safe", new[] { "safe" })]
    [InlineData(new[] { "safe", "pornographic" }, "safe", new[] { "safe" })]
    [InlineData(new[] { "erotica", "made-up" }, "pornographic", new[] { "erotica" })]
    public void Clamp_never_leaves_an_empty_list(string[] requested, string ceiling, string[] expected)
    {
        Assert.Equal(expected, ContentRating.Clamp(requested, ceiling));
    }

    [Fact]
    public void Clamp_reads_an_empty_request_as_no_request()
    {
        Assert.Null(ContentRating.Clamp([], ContentRating.Safe));
        Assert.Null(ContentRating.Clamp(null, ContentRating.Safe));
    }

    [Theory]
    [InlineData("one piece", "\"one\" \"piece\" *")]
    [InlineData("with \"quotes\"", "\"with\" \"quotes\" *")]
    [InlineData("   ", null)]
    [InlineData("\"\"", null)]
    public void BuildMatchExpression_quotes_tokens_and_prefixes_last(string query, string? expected)
    {
        Assert.Equal(expected, MangaBakaLocalStore.BuildMatchExpression(query));
    }

    [Fact]
    public async Task Profile_rows_carry_what_a_taste_profile_aggregates()
    {
        _db.AddSeries(
            1, "Profiled",
            year: 2011,
            type: "manhwa",
            genresJson: """["Action", "Drama"]""",
            authorsJson: """["Kousei Eguchi"]""",
            artistsJson: """["George Morikawa"]""",
            tagsV2Json: """
                [
                  {"name": "Time Travel", "weight": "core", "is_genre": false},
                  {"name": "Amnesia", "weight": "core", "is_genre": false, "is_spoiler": true},
                  {"name": "Action", "weight": "core", "is_genre": true},
                  {"name": "Background Noise", "weight": "unweighted", "is_genre": false}
                ]
                """);

        var row = (await Store.GetProfileRowsAsync([1L]))[1];

        Assert.Equal(2011, row.Year);
        Assert.Equal("manhwa", row.Type);
        Assert.Equal(["Action", "Drama"], row.Genres);
        Assert.Equal(["Kousei Eguchi"], row.Authors);
        Assert.Equal(["George Morikawa"], row.Artists);

        // Genre tags and the unweighted bucket are dropped by the shared parser; the spoiler is kept
        // here and flagged, because only the caller knows whether it is showing it to the reader.
        Assert.Equal(["Amnesia", "Time Travel"], row.Tags.Select(t => t.Name).Order());
        Assert.True(row.Tags.Single(t => t.Name == "Amnesia").IsSpoiler);
    }

    [Fact]
    public async Task Filtering_ids_with_tags_respects_their_level_and_subtags()
    {
        static string College(string weight) =>
            $$"""[{"id": 2, "name": "College", "weight": "{{weight}}", "is_genre": false, "name_path": "Locations > School > College"}]""";
        _db.AddSeries(1, "About it", tagsV2Json: College("core"));
        _db.AddSeries(2, "In passing", tagsV2Json: College("incidental"));
        _db.AddSeries(3, "Without");

        Task<IReadOnlySet<long>> Pass(CatalogueTerm term, string mode = CatalogueRules.All) =>
            Store.FilterIdsWithTagsAsync([1L, 2L, 3L], new RecommendationFilters(Rules: [new CatalogueRule(mode, [term])]));

        Assert.Equal([1L], (await Pass(new CatalogueTerm(CatalogueRules.Tag, "College", Level: CatalogueRules.Core))).Order());
        Assert.Equal([1L, 2L], (await Pass(new CatalogueTerm(CatalogueRules.Tag, "School", Subtags: true))).Order());
        Assert.Equal([3L], (await Pass(new CatalogueTerm(CatalogueRules.Tag, "School", Subtags: true), CatalogueRules.None)).Order());
    }

    [Fact]
    public async Task Profile_rows_skip_ids_the_dump_does_not_have()
    {
        _db.AddSeries(1, "Present");

        var rows = await Store.GetProfileRowsAsync([1L, 999L]);

        Assert.Equal([1L], rows.Keys);
    }

    [Fact]
    public async Task No_ids_never_opens_the_dump()
    {
        // A store pointed at nothing: the short-circuit is what keeps an empty library from throwing.
        var missingFile = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(Path.Combine(Path.GetTempPath(), "nope.db"), Path.GetTempPath()),
            NullLogger<MangaBakaLocalStore>.Instance);

        Assert.Empty(await missingFile.GetProfileRowsAsync([]));
    }

    [Fact]
    public async Task Kitsu_ids_resolve_through_the_kitsu_column()
    {
        _db.AddSeries(1, "Berserk", kitsuId: 8, malId: 2)
            .AddSeries(2, "Other", kitsuId: 9)
            .AddSeries(3, "A novel", kitsuId: 10, type: "novel");

        var ids = await Store.GetIdsByExternalIdsAsync(
            MangaBakaLocalStore.ExternalSource.Kitsu, [8L, 9L, 10L, 2L, 404L]);

        Assert.Equal([(8L, 1L), (9L, 2L)], ids.Select(kv => (kv.Key, kv.Value)).Order());
    }

    [Fact]
    public async Task MangaUpdates_slugs_resolve_whatever_their_casing()
    {
        _db.AddSeries(1, "One Piece", mangaUpdatesId: "pb8uwds")
            .AddSeries(2, "Stray caps", mangaUpdatesId: "Ij97889")
            .AddSeries(3, "A novel", mangaUpdatesId: "novel01", type: "novel")
            .AddSeries(4, "Unrelated", mangaUpdatesId: "zzzzzzz");

        var ids = await Store.GetIdsByMangaUpdatesIdsAsync(["PB8UWDS", "ij97889", "novel01", "missing"]);

        Assert.Equal([("ij97889", 2L), ("pb8uwds", 1L)], ids.Select(kv => (kv.Key, kv.Value)).Order());
    }

    [Fact]
    public async Task MangaUpdates_lookup_treats_a_quote_as_data_and_follows_merges()
    {
        _db.AddSeries(1, "Canonical")
            .AddSeries(2, "Merged away", state: "merged", mergedWith: "1", mangaUpdatesId: "abc123")
            .AddSeries(3, "Quoted", mangaUpdatesId: "o'brien");

        var ids = await Store.GetIdsByMangaUpdatesIdsAsync(["abc123", "x' OR '1'='1", "o'brien"]);

        Assert.Equal([("abc123", 1L), ("o'brien", 3L)], ids.Select(kv => (kv.Key, kv.Value)).Order());
    }

    [Fact]
    public async Task MangaUpdates_lookup_with_no_slugs_returns_nothing()
    {
        Assert.Empty(await Store.GetIdsByMangaUpdatesIdsAsync([]));
        Assert.Empty(await Store.GetIdsByMangaUpdatesIdsAsync(["", "  "]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetOwnedEditionIdsAsync_drops_a_pilot_of_an_owned_series_and_keeps_other_versions(bool withTable)
    {
        const string native = "となりの席の先輩";
        static string Alt(long to) => $$"""[{"to_series_id": {{to}}, "relation_type": "alternative"}]""";
        _db.AddSeries(1, "The serial", nativeTitle: native, totalChapters: "92", relationshipsV2: Alt(2));
        _db.AddSeries(2, "Its promotional one-shot", nativeTitle: native, totalChapters: "1");
        _db.AddSeries(10, "Owned pilot", nativeTitle: "パイロット", totalChapters: "1", relationshipsV2: Alt(11));
        _db.AddSeries(11, "Full serial of the owned pilot", nativeTitle: "パイロット", totalChapters: "80");
        _db.AddSeries(20, "Owned manga", nativeTitle: "同じ題", totalChapters: "40");
        _db.AddSeries(21, "Another serialization", nativeTitle: "違う題", totalChapters: "5", relationshipsV2: Alt(20));
        _db.AddSeries(22, "The novel", nativeTitle: "同じ題", type: "novel", totalChapters: "3", relationshipsV2: Alt(20));
        _db.AddSeries(23, "Same title, no relation", nativeTitle: "同じ題", totalChapters: "2");
        _db.AddSeries(24, "Edition pointing back", nativeTitle: "同じ 題", totalChapters: "40", relationshipsV2: Alt(20));
        _db.AddSeries(25, "Owned edition pointing back", nativeTitle: "同じ題", totalChapters: "40", relationshipsV2: Alt(20));
        WriteAlternatives(withTable);

        var found = await Store.GetOwnedEditionIdsAsync([1, 10, 20, 25], [2, 11, 21, 22, 23, 24, 25]);

        Assert.Equal([2L, 24L], found.Order());
        Assert.Empty(await Store.GetOwnedEditionIdsAsync([1, 10], [21, 22, 23, 24]));
    }

    /// <summary>What a dump install adds, so the narrow read and the read of every row are held to the same answers.</summary>
    private void WriteAlternatives(bool withTable)
    {
        if (!withTable)
        {
            return;
        }

        using var conn = _db.Open();
        MangaBakaDumpService.BuildSearchIndex(conn, withFranchiseTable: true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(60_000)]
    public async Task GetOwnedEditionIdsAsync_finds_the_same_however_soon_the_read_is_shared(int slowMs)
    {
        for (var id = 1; id <= 40; id++)
        {
            _db.AddSeries(id, $"Owned {id}", nativeTitle: $"題 {id}", totalChapters: "40");
            _db.AddSeries(100 + id, $"Pilot {id}", nativeTitle: $"題 {id}", totalChapters: "1",
                relationshipsV2: $$"""[{"to_series_id": {{id}}, "relation_type": "alternative"}]""");
        }

        var store = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance)
        {
            SlowEditionRead = TimeSpan.FromMilliseconds(slowMs),
        };

        // 500 and up are not in the dump.
        var found = await store.GetOwnedEditionIdsAsync(
            [.. Enumerable.Range(1, 40).Select(i => (long)i)], [.. Enumerable.Range(101, 40).Select(i => (long)i), 500, 501]);

        Assert.Equal(Enumerable.Range(101, 40).Select(i => (long)i), found.Order());
    }

    [Fact]
    public async Task GetOwnedEditionIdsAsync_reads_only_related_rows_when_the_dump_has_the_table()
    {
        const string native = "となりの席の先輩";
        _db.AddSeries(1, "The serial", nativeTitle: native, totalChapters: "92",
            relationshipsV2: """[{"to_series_id": 2, "relation_type": "alternative"}]""");
        _db.AddSeries(2, "Its promotional one-shot", nativeTitle: native, totalChapters: "1");
        WriteAlternatives(true);
        using (var conn = _db.Open())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {FranchiseGraph.AlternativeTableName}";
            cmd.ExecuteNonQuery();
        }

        // The relation is still on the row, which nobody has read.
        Assert.Empty(await Store.GetOwnedEditionIdsAsync([1], [2]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetOwnedEditionIdsAsync_with_an_unknown_owned_count_drops_only_a_short_pilot(bool withTable)
    {
        static string Alt(long to) => $$"""[{"to_series_id": {{to}}, "relation_type": "alternative"}]""";
        _db.AddSeries(1, "Owned pilot, no count", nativeTitle: "パイロット", relationshipsV2: Alt(2));
        _db.AddSeries(2, "Its full serial", nativeTitle: "パイロット", totalChapters: "80");
        _db.AddSeries(10, "Owned ongoing, no count", nativeTitle: "連載中", relationshipsV2: Alt(11));
        _db.AddSeries(11, "Its one-shot", nativeTitle: "連載中", totalChapters: "1");
        WriteAlternatives(withTable);

        var found = await Store.GetOwnedEditionIdsAsync([1, 10], [2, 11]);

        Assert.Equal([11L], found.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetOwnedEditionIdsAsync_reads_fractional_counts_and_skips_malformed_edges(bool withTable)
    {
        static string Alt(long to) => $$"""[{"to_series_id": {{to}}, "relation_type": "alternative"}]""";
        _db.AddSeries(1, "Owned pilot", nativeTitle: "分数", totalChapters: "1.5", relationshipsV2: Alt(2));
        _db.AddSeries(2, "Its full serial", nativeTitle: "分数", totalChapters: "80");
        _db.AddSeries(10, "Owned serial", nativeTitle: "連載", totalChapters: "40",
            relationshipsV2: """[{"to_series_id": "11", "relation_type": "alternative"}, {"to_series_id": 12, "relation_type": 5}, {"to_series_id": 13, "relation_type": "alternative"}]""");
        _db.AddSeries(11, "String edge", nativeTitle: "連載", totalChapters: "1");
        _db.AddSeries(12, "Numeric type edge", nativeTitle: "連載", totalChapters: "1");
        _db.AddSeries(13, "Its half-chapter extra", nativeTitle: "連載", totalChapters: "0.5");
        WriteAlternatives(withTable);

        var found = await Store.GetOwnedEditionIdsAsync([1, 10], [2, 11, 12, 13]);

        Assert.Equal([13L], found.Order());
    }

    [Fact]
    public async Task DropScanCacheIfIdle_drops_once_after_a_read_and_skips_when_already_dropped()
    {
        _db.AddSeries(1, "Berserk");
        var dropped = new List<string>();
        var store = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()),
            NullLogger<MangaBakaLocalStore>.Instance)
        {
            DropCache = dropped.Add,
        };

        Assert.False(store.DropScanCacheIfIdle(TimeSpan.Zero));
        Assert.Empty(dropped);

        Assert.NotNull(await store.GetDetailAsync(1));
        Assert.False(store.DropScanCacheIfIdle(TimeSpan.FromHours(1)));
        Assert.Empty(dropped);

        Assert.True(store.DropScanCacheIfIdle(TimeSpan.Zero));
        Assert.Equal([_db.Path], dropped);

        Assert.False(store.DropScanCacheIfIdle(TimeSpan.Zero));
        Assert.Single(dropped);

        // An explicit DropScanCache clears the dirty flag so the idle drop does not fire a second time.
        Assert.NotNull(await store.GetDetailAsync(1));
        store.DropScanCache();
        Assert.Equal(2, dropped.Count);
        Assert.False(store.DropScanCacheIfIdle(TimeSpan.Zero));
        Assert.Equal(2, dropped.Count);
    }

    [Fact]
    public async Task GetBrowseAsync_chunked_hydration_falls_back_when_duplicates_exceed_initial_chunk()
    {
        // Seed 35 duplicate rows sharing one title followed by 10 distinct titles; limit=5 has
        // initialTake=25 (limit*5=25) -> use limit=8 (initialTake=32, limit*5=40) with 30 duplicates.
        for (var i = 1; i <= 30; i++)
        {
            _db.AddSeries(i, "Duplicate Title", rating: 80, coverUrl: $"https://c/{i}", popularity: i);
        }

        for (var i = 31; i <= 40; i++)
        {
            _db.AddSeries(i, $"Unique {i}", rating: 80, coverUrl: $"https://c/{i}", popularity: i);
        }

        var rail = await Store.GetBrowseAsync(BrowseFeed.Popular, limit: 8);

        Assert.Equal(8, rail.Count);
        Assert.Equal("Duplicate Title", rail[0].Title);
        Assert.Equal("1", rail[0].ProviderId);
        Assert.Equal("Unique 31", rail[1].Title);
        Assert.Equal("Unique 37", rail[7].Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetGenreBrowseBatchAsync_matches_per_genre_GetBrowseAsync_with_ties_overlap_and_fallback(bool withBrowseTable)
    {
        // limit=8 gives initialTake = 32 < limit*5 = 40. Seed 33 Action duplicates with tied
        // popularity ranks followed by 7 unique tail rows so both GetBrowseAsync and
        // GetGenreBrowseBatchAsync must trigger the deeper fallback pass to fill 8 items.
        for (var i = 1; i <= 33; i++)
        {
            _db.AddSeries(i, "Duplicate Action", rating: 90, coverUrl: $"https://c/{i}", popularity: 10, genresJson: """["Action","Fantasy"]""");
        }

        for (var i = 34; i <= 40; i++)
        {
            _db.AddSeries(i, $"Action Tail {i}", rating: 85, coverUrl: $"https://c/{i}", popularity: 20, genresJson: """["Action"]""");
        }

        _db.AddSeries(41, "Fantasy Romance", rating: 84, coverUrl: "https://c/41", popularity: 25, genresJson: """["Fantasy","Romance"]""")
            .AddSeries(42, "Romance Only", rating: 82, coverUrl: "https://c/42", popularity: 30, genresJson: """["Romance"]""");

        if (withBrowseTable)
        {
            using var conn = _db.Open();
            MangaBakaDumpService.BuildBrowseIndexes(conn);
        }

        string[] genres = ["Action", "Fantasy", "Romance", "Horror"];
        var batched = await Store.GetGenreBrowseBatchAsync(genres, limit: 8);

        foreach (var genre in genres)
        {
            var single = await Store.GetBrowseAsync(BrowseFeed.GenreSpotlight, limit: 8, genre: genre);
            Assert.Equal(single.Select(x => x.ProviderId), batched[genre].Select(x => x.ProviderId));
            Assert.Equal(single.Select(x => x.Title), batched[genre].Select(x => x.Title));
        }

        Assert.Equal(8, batched["Action"].Count);
        Assert.Equal("Duplicate Action", batched["Action"][0].Title);
        Assert.Equal("Action Tail 34", batched["Action"][1].Title);
        Assert.Equal("Action Tail 40", batched["Action"][7].Title);
    }

    [Fact]
    public async Task GetNearTitleIdsAsync_skips_cold_from_scratch_build_but_reloads_existing_snapshot()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();
        var snapDir = Path.Combine(Path.GetTempPath(), "maki-neartitle-snap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(snapDir);
        try
        {
            var dumpOptions = new MangaBakaDumpOptions(_db.Path, Path.GetTempPath(), SnapshotDirectory: snapDir);
            var coldCache = new CatalogueIndexCache(dumpOptions, NullLogger<CatalogueIndexCache>.Instance);
            var store = new MangaBakaLocalStore(
                dumpOptions, NullLogger<MangaBakaLocalStore>.Instance, coldCache, CatalogueOptions.Default);

            // Cold catalogue with no snapshot returns immediately instead of blocking on a full build.
            var coldMatches = await store.GetNearTitleIdsAsync("bersrek");
            Assert.Empty(coldMatches);

            // Build once to persist the snapshot, then simulate idle unload.
            Assert.NotNull(await coldCache.GetAsync());
            await coldCache.SnapshotSavedForTest;
            Assert.True(File.Exists(coldCache.SnapshotPath));
            Assert.True(coldCache.ReleaseIfIdle(TimeSpan.Zero));
            Assert.False(coldCache.IsLoaded);

            // With a snapshot on disk, near-title lookup reloads it and finds the typo match.
            var reloadedMatches = await store.GetNearTitleIdsAsync("bersrek");
            Assert.True(reloadedMatches.ContainsKey(1));
        }
        finally
        {
            if (Directory.Exists(snapDir))
            {
                Directory.Delete(snapDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ReleaseDetailCacheIfIdle_respects_idle_window_and_clears_cached_details()
    {
        _db.AddSeries(1, "Berserk").BuildSearchIndex();
        var store = Catalogued();

        Assert.NotNull(await store.GetDetailAsync(1));
        Assert.Equal(1, store.DetailCacheCount);

        Assert.False(store.ReleaseDetailCacheIfIdle(TimeSpan.FromMinutes(2)));
        Assert.Equal(1, store.DetailCacheCount);

        Assert.True(store.ReleaseDetailCacheIfIdle(TimeSpan.Zero));
        Assert.Equal(0, store.DetailCacheCount);
        Assert.False(store.ReleaseDetailCacheIfIdle(TimeSpan.Zero));
    }
}
