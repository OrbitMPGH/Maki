namespace Maki.Metadata.Tests;
public class CreditIndexTests : IDisposable {
    private readonly DumpDbBuilder _db = new();
    public void Dispose() => _db.Dispose();
    private CreditIndex Build() {
        using var conn = new SqliteConnection($"Data Source={_db.Path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return CreditIndex.Build(conn, NullLogger.Instance);
    }
    [Fact] public void Reads_authors_artists_and_publishers() {
        _db.AddSeries(1, "Berserk", authorsJson: """["Kentaro Miura"]""", artistsJson: """["Kentaro Miura"]""", publishersJson: """[{"name": "Hakusensha", "note": null, "type": "Original"}]""");
        var index = Build();
        True(index.TryResolve("Kentaro Miura", CreditRole.Author, out var author));
        Equal(CreditRole.Author | CreditRole.Artist, index.RolesAt(author));
        True(index.TryResolve("Hakusensha", CreditRole.Publisher, out var publisher));
        Equal(CreditRole.Publisher, index.RolesAt(publisher));
    }
    [Fact] public async Task A_very_long_query_still_finds_a_name_without_trying_every_run() {
        _db.AddSeries(1, "Uzumaki", authorsJson: """["Junji Ito"]""");
        var index = Build();
        var tokens = Enumerable.Repeat("word", 3000).Concat(["junji", "ito"]).ToList();
        var search = Task.Run(() => index.TryMatchLongestRun(tokens, CreditRole.Any, minRunChars: 2, minRunTokens: 2, out var match, out var start, out _) ? (index.NameAt(match.NameId), start) : default);
        Same(search, await WhenAny(search, Task.Delay(Secs(20))));
        Equal(3000, (await search).start);
    }
    [Fact] public void One_person_credited_twice_on_a_series_holds_it_once() {
        _db.AddSeries(1, "Berserk", authorsJson: """["Kentaro Miura"]""", artistsJson: """["Kentaro Miura"]""");
        var index = Build();
        True(index.TryResolve("Kentaro Miura", CreditRole.Any, out var id));
        Equal(1, index.WorkCountOf(id));
        Equal(1, index.WorkCountOf(id, CreditRole.Artist));
    }
    [Fact] public void Spellings_differing_only_in_word_order_or_punctuation_merge() {
        _db.AddSeries(1, "A", authorsJson: """["Junji Ito"]""");
        _db.AddSeries(2, "B", authorsJson: """["ITO, Junji"]""");
        _db.AddSeries(3, "C", authorsJson: """["junji  ito"]""");
        var index = Build();
        Equal(1, index.NameCount);
        True(index.TryResolve("Junji Ito", CreditRole.Author, out var id));
        Equal(3, index.WorkCountOf(id));
    }
    [Fact] public void Placeholder_credits_are_not_creators() { _db.AddSeries(1, "One", authorsJson: """["Anthology","Junji Ito"]"""); _db.AddSeries(2, "Two", authorsJson: """["Anthology"]"""); var index = Build(); Equal(1, index.NameCount); False(index.TryResolve("Anthology", CreditRole.Author, out _)); }
    [Fact] public void Romanization_variants_merge_into_one_creator() {
        _db.AddSeries(1, "Rare", authorsJson: """["Ito Junji"]""");
        for (var i = 2; i <= 6; i++) {
            _db.AddSeries(i, $"Common {i}", authorsJson: """["Junji Itou"]""");
        }
        var index = Build();
        Equal(1, index.NameCount);
        True(index.TryResolve("Junji Ito", CreditRole.Author, out var id));
        Equal(6, index.WorkCountOf(id));
        Equal("Junji Itou", index.NameAt(id));
    }
    [Fact] public void Korean_romanizations_that_differ_by_a_vowel_pair_stay_two_creators() { _db.AddSeries(1, "A", authorsJson: """["Kim Young"]"""); _db.AddSeries(2, "B", authorsJson: """["Kim Yong"]"""); var index = Build(); Equal(2, index.NameCount); }
    [Fact] public void Equally_common_spellings_stay_stable_when_a_title_index_is_added() {
        _db.AddSeries(1, "Z", authorsJson: """["Ito Junji"]""");
        _db.AddSeries(2, "A", authorsJson: """["Junji Itou"]""");
        var withoutIndex = Build();
        using (var conn = new SqliteConnection($"Data Source={_db.Path};Pooling=False")) { conn.Open(); using var cmd = conn.CreateCommand(); cmd.CommandText = "CREATE INDEX ix_title_nocase ON series (title COLLATE NOCASE) WHERE state = 'active'"; cmd.ExecuteNonQuery(); }
        var withIndex = Build();
        True(withoutIndex.TryResolve("Junji Ito", CreditRole.Author, out var before));
        True(withIndex.TryResolve("Junji Ito", CreditRole.Author, out var after));
        Equal("Junji Itou", withoutIndex.NameAt(before));
        Equal(withoutIndex.NameAt(before), withIndex.NameAt(after));
        Equal(withoutIndex.WorksOf(before), withIndex.WorksOf(after));
    }
    [Fact] public void A_doubled_consonant_still_separates_two_names() { _db.AddSeries(1, "A", authorsJson: """["Ippo Tanaka"]"""); _db.AddSeries(2, "B", authorsJson: """["Ipo Tanaka"]"""); Equal(2, Build().NameCount); }
    [Fact] public void Works_are_ordered_by_popularity_with_unknown_last() {
        _db.AddSeries(1, "Obscure", authorsJson: """["A"]""", popularity: 90_000);
        _db.AddSeries(2, "Unranked", authorsJson: """["A"]""");
        _db.AddSeries(3, "Famous", authorsJson: """["A"]""", popularity: 12);
        var index = Build();
        True(index.TryResolve("A", CreditRole.Author, out var id));
        Equal([3L, 1L, 2L], index.WorksOf(id));
    }
    [Fact] public void Publishers_are_read_from_objects_and_from_bare_strings() {
        _db.AddSeries(1, "A", publishersJson: """[{"name": "Shueisha", "type": "Original"}, "Viz Media"]""");
        var index = Build();
        True(index.TryResolve("Shueisha", CreditRole.Publisher, out _));
        True(index.TryResolve("Viz Media", CreditRole.Publisher, out _));
    }
    [Fact] public void A_malformed_json_column_loses_only_that_column() {
        _db.AddSeries(1, "A", authorsJson: "{ this is not json", artistsJson: """["Real Artist"]""");
        _db.AddSeries(2, "B", authorsJson: """["Real Author"]""");
        var index = Build();
        True(index.TryResolve("Real Artist", CreditRole.Artist, out _));
        True(index.TryResolve("Real Author", CreditRole.Author, out _));
    }
    [Fact] public void Merged_and_novel_rows_are_skipped() {
        _db.AddSeries(1, "Merged", state: "merged", mergedWith: "2", authorsJson: """["Ghost"]""");
        _db.AddSeries(2, "Novel", type: "novel", authorsJson: """["Novelist"]""");
        _db.AddSeries(3, "Manga", authorsJson: """["Real"]""");
        var index = Build();
        False(index.TryResolve("Ghost", CreditRole.Any, out _));
        False(index.TryResolve("Novelist", CreditRole.Any, out _));
        True(index.TryResolve("Real", CreditRole.Any, out _));
    }
    [Fact] public void A_role_the_name_does_not_hold_does_not_resolve() { _db.AddSeries(1, "A", publishersJson: """["Shueisha"]"""); var index = Build(); True(index.TryResolve("Shueisha", CreditRole.Publisher, out _)); False(index.TryResolve("Shueisha", CreditRole.Author, out _)); }
    [Fact] public void TryResolveFuzzy_tolerates_one_edit_but_only_when_asked() {
        _db.AddSeries(1, "A", authorsJson: """["Naoki Urasawa"]""");
        var index = Build();
        False(index.TryResolve("Naoki Urasaw", CreditRole.Author, out _));
        True(index.TryResolveFuzzy("Naoki Urasaw", CreditRole.Author, 1, out _));
        False(index.TryResolveFuzzy("Naoki Urasaw", CreditRole.Author, 0, out _));
    }
    [Fact] public void Suggest_puts_the_prolific_name_first() {
        _db.AddSeries(1, "A", authorsJson: """["Junji"]""");
        for (var i = 2; i <= 5; i++) {
            _db.AddSeries(i, $"B{i}", authorsJson: """["Junji Yamamoto"]""");
        }
        var index = Build();
        var hits = index.Suggest("junji", CreditRole.Any, 5);
        Equal("Junji Yamamoto", index.NameAt(hits[0].NameId));
    }
    [Fact] public void The_channel_picks_the_longest_run_that_names_somebody() {
        _db.AddSeries(1, "Uzumaki", authorsJson: """["Junji Ito"]""");
        var index = Build();
        var match = CreditChannel.Select(CatalogueText.Tokenize("uzumaki junji ito"), index, maxWorks: 400, minRunChars: 4, minRunTokens: 2);
        NotNull(match);
        Equal("Junji Ito", index.NameAt(match!.Value.NameId));
    }
    [Fact] public void The_channel_ignores_a_one_word_name_inside_a_longer_query() {
        _db.AddSeries(1, "Something Else", authorsJson: """["Akira"]""");
        var index = Build();
        Null(CreditChannel.Select(CatalogueText.Tokenize("akira otomo"), index, maxWorks: 400, minRunChars: 4, minRunTokens: 2));
        NotNull(CreditChannel.Select(CatalogueText.Tokenize("akira"), index, maxWorks: 400, minRunChars: 4, minRunTokens: 2));
    }
    [Fact] public void The_channel_ignores_a_name_credited_on_too_much() {
        for (var i = 1; i <= 6; i++) {
            _db.AddSeries(i, $"S{i}", authorsJson: """["Prolific Person"]""");
        }
        var index = Build();
        var tokens = CatalogueText.Tokenize("prolific person");
        NotNull(CreditChannel.Select(tokens, index, maxWorks: 6, minRunChars: 4, minRunTokens: 2));
        Null(CreditChannel.Select(tokens, index, maxWorks: 5, minRunChars: 4, minRunTokens: 2));
    }
    [Fact] public void The_channel_only_ever_matches_creators_not_publishers() { _db.AddSeries(1, "A", publishersJson: """["Small Press"]"""); var index = Build(); Null(CreditChannel.Select(CatalogueText.Tokenize("small press"), index, maxWorks: 400, minRunChars: 4, minRunTokens: 2)); }
    [Fact] public void Terms_of_one_role_union_and_terms_of_different_roles_intersect() {
        _db.AddSeries(1, "A", authorsJson: """["Alice"]""", publishersJson: """["Press"]""");
        _db.AddSeries(2, "B", authorsJson: """["Bob"]""");
        _db.AddSeries(3, "C", authorsJson: """["Alice"]""");
        var index = Build();
        var union = CreditResolver.Resolve(CatalogueQuery.Parse("author:\"Alice\" author:\"Bob\""), index, CatalogueOptions.Default);
        Equal([1L, 2L, 3L], union.SeriesIds!.Order());
        var intersect = CreditResolver.Resolve(CatalogueQuery.Parse("author:\"Alice\" studio:\"Press\""), index, CatalogueOptions.Default);
        Equal([1L], intersect.SeriesIds!);
    }
    [Fact] public void An_unknown_name_makes_the_query_impossible_rather_than_unfiltered() {
        _db.AddSeries(1, "A", authorsJson: """["Alice"]""");
        var resolution = CreditResolver.Resolve(CatalogueQuery.Parse("author:\"Nobody At All\""), Build(), CatalogueOptions.Default);
        True(resolution.Impossible);
        NotNull(resolution.SeriesIds);
        Empty(resolution.SeriesIds!);
    }
    [Fact] public void A_fuzzy_resolved_name_is_capped_in_popularity_order() {
        _db.AddSeries(1, "Obscure", authorsJson: """["Alice Smith"]""", popularity: 900);
        _db.AddSeries(2, "Famous", authorsJson: """["Alice Smith"]""", popularity: 1);
        _db.AddSeries(3, "Middling", authorsJson: """["Alice Smith"]""", popularity: 50);
        var resolution = CreditResolver.Resolve(CatalogueQuery.Parse("author:\"Alice Smyth\""), Build(), CatalogueOptions.Default with { CreditSqlIdCap = 2 });
        Equal([2L, 3L], resolution.SeriesIds!);
    }
    [Fact] public void Words_that_were_not_part_of_the_name_come_back_as_free_text() {
        _db.AddSeries(1, "Uzumaki", authorsJson: """["Junji Ito"]""");
        var resolution = CreditResolver.Resolve(CatalogueQuery.Parse("author:junji ito uzumaki"), Build(), CatalogueOptions.Default);
        Equal([1L], resolution.SeriesIds!);
        Equal("uzumaki", resolution.ExtraFreeText);
    }
    [Fact] public void A_query_with_no_credits_restricts_nothing() { var resolution = CreditResolver.Resolve(CatalogueQuery.Parse("berserk"), Build(), CatalogueOptions.Default); False(resolution.Restricts); Null(resolution.SeriesIds); }
}
