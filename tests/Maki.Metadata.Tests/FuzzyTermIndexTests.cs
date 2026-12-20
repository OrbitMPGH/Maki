namespace Maki.Metadata.Tests;
public class FuzzyTermIndexTests : IDisposable {
    private readonly DumpDbBuilder _db = new();
    public void Dispose() => _db.Dispose();
    private FuzzyTermIndex Build(bool withSearchIndex = true) {
        if (withSearchIndex) { _db.BuildSearchIndex(); }
        using var conn = new SqliteConnection($"Data Source={_db.Path};Mode=ReadOnly;Pooling=False");
        conn.Open(); return FuzzyTermIndex.Build(conn, MangaBakaDumpService.SearchTableName, NullLogger.Instance);
    }
    [Fact] public void Finds_a_single_substitution() { _db.AddSeries(1, "Berserk"); var expansions = Build().Expand("berserck", FuzzyOptions.Default); Assert.Contains(expansions, e => e.Term == "berserk" && e.Distance == 1); }
    [Fact] public void Finds_a_substitution_typed_in_uppercase() { _db.AddSeries(1, "Berserk"); var expansions = Build().Expand("Berserck", FuzzyOptions.Default); Assert.Contains(expansions, e => e.Term == "berserk" && e.Distance == 1); }
    [Fact] public void Finds_a_transposition_as_one_edit() { _db.AddSeries(1, "Berserk"); var expansions = Build().Expand("bersrek", FuzzyOptions.Default); Assert.Contains(expansions, e => e.Term == "berserk" && e.Distance == 1); }
    [Fact] public void Never_offers_the_token_itself() { _db.AddSeries(1, "Berserk"); Assert.DoesNotContain(Build().Expand("berserk", FuzzyOptions.Default), e => e.Term == "berserk"); }
    [Fact] public void Ignores_a_token_below_the_length_floor() { _db.AddSeries(1, "Gantz"); _db.AddSeries(2, "Go"); var index = Build(); Assert.Empty(index.Expand("g", FuzzyOptions.Default)); Assert.Empty(index.Expand("go", FuzzyOptions.Default)); Assert.NotEmpty(index.Expand("gantx", FuzzyOptions.Default)); }
    [Theory] [InlineData("進撃の巨人")]
    [InlineData("берсерк")]
    public void Ignores_a_token_that_is_not_ascii(string token) { _db.AddSeries(1, "進撃の巨大", nativeTitle: "берсерка"); Assert.Empty(Build().Expand(token, FuzzyOptions.Default)); }
    [Fact] public void Never_offers_a_term_that_is_already_everywhere() {
        _db.AddSeries(1, "Titan Rising"); _db.AddSeries(2, "Titan Falling"); _db.AddSeries(3, "Titan Again"); var index = Build();
        var permissive = FuzzyOptions.Default with { MaxTermDocFrequency = 100 };
        var strict = FuzzyOptions.Default with { MaxTermDocFrequency = 2 };
        Assert.Contains(index.Expand("titen", permissive), e => e.Term == "titan"); Assert.DoesNotContain(index.Expand("titen", strict), e => e.Term == "titan");
    }
    [Fact] public void Only_offers_a_spelling_that_dominates_the_one_typed() { _db.AddSeries(1, "Vinland Saga"); _db.AddSeries(2, "Inland Empire"); Assert.Empty(Build().Expand("vinland", FuzzyOptions.Default)); }
    [Fact] public void Respects_the_expansion_cap() {
        foreach (var (id, title) in new[] { (1, "kaisen"), (2, "kaikan"), (3, "kaidan"), (4, "kaigan"), (5, "kaasan") }.Select((t, i) => (i + 1, t.Item2))) { _db.AddSeries(id, title); }
        var expansions = Build().Expand("kaisan", FuzzyOptions.Default with { MaxExpansionsPerToken = 2 });
        Assert.Equal(2, expansions.Count);
    }
    [Fact] public void Expansions_come_back_closest_first() { _db.AddSeries(1, "berserk"); _db.AddSeries(2, "berserker"); var expansions = Build().Expand("berserck", FuzzyOptions.Default); Assert.True(expansions[0].Distance <= expansions[^1].Distance); Assert.Equal("berserk", expansions[0].Term); }
    [Fact] public void A_dump_with_no_search_table_yields_an_empty_index() { _db.AddSeries(1, "Berserk"); var index = Build(withSearchIndex: false); Assert.True(index.IsEmpty); Assert.Empty(index.Expand("berserck", FuzzyOptions.Default)); }
    [Fact] public void Disabled_options_expand_nothing() {
        _db.AddSeries(1, "Berserk");
        Assert.Empty(Build().Expand("berserck", FuzzyOptions.Default with { Enabled = false }));
    }
    [Fact] public void The_edit_budget_follows_the_length_ladder() {
        var options = FuzzyOptions.Default; var budgets = Enumerable.Range(1, 30).Select(options.BudgetFor).ToList(); Assert.Equal(budgets.Order(), budgets); Assert.Equal(0, options.BudgetFor(options.MinLengthForDistance1 - 1));
        Assert.Equal(1, options.BudgetFor(options.MinLengthForDistance1)); Assert.Equal(1, options.BudgetFor(options.MinLengthForDistance2 - 1)); Assert.Equal(2, options.BudgetFor(options.MinLengthForDistance2));
        Assert.Equal(2, options.BudgetFor(options.MinLengthForDistance2 + 20));
    }
}
