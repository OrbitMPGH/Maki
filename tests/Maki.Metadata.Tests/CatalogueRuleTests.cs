using Maki.Core.Recommendations;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Xunit;

namespace Maki.Metadata.Tests;

public class CatalogueRuleTests
{
    private const int Dim = 4;

    private static readonly (int Id, string Name, string Path)[] Vocab =
    [
        (1, "School", "Locations > School"),
        (2, "College", "Locations > School > College"),
        (3, "High School", "Locations > School > High School"),
        (4, "Primarily Adult Cast", "Character Types > Cast > Primarily Adult Cast"),
        (5, "Primarily Teen Cast", "Character Types > Cast > Primarily Teen Cast"),
        (6, "Adult", "Sexual Content > Intensity > Adult"),
    ];

    // Row ids are 100 + position.
    private static readonly (string[] Genres, (string Tag, string Weight)[] Tags)[] Rows =
    [
        (["Romance"], [("College", "core"), ("Primarily Adult Cast", "defining")]),
        (["Romance"], [("High School", "core"), ("Primarily Teen Cast", "core")]),
        (["Romance", "Comedy"], [("College", "incidental")]),
        (["Action"], [("School", "unweighted")]),
        (["Romance"], [("Adult", "core")]),
    ];

    [Fact]
    public void Any_rule_needs_one_term_and_none_rule_needs_zero()
    {
        var matched = Match(
            new CatalogueRule(CatalogueRules.All, [Genre("Romance")]),
            new CatalogueRule(CatalogueRules.Any, [Tag("College"), Tag("High School")]),
            new CatalogueRule(CatalogueRules.None, [Tag("Primarily Adult Cast")]));

        Assert.Equal([101, 102], matched);
    }

    [Fact]
    public void Subtags_widen_a_parent_to_its_children()
    {
        Assert.Equal([103], Match(new CatalogueRule(CatalogueRules.All, [Tag("School")])));
        Assert.Equal(
            [100, 101, 102, 103],
            Match(new CatalogueRule(CatalogueRules.All, [Tag("School", subtags: true)])));
    }

    [Fact]
    public void Central_only_counts_core_and_defining_weights()
    {
        Assert.Equal(
            [100],
            Match(new CatalogueRule(CatalogueRules.All, [Tag("College", central: true)])));
    }

    [Fact]
    public void Core_level_keeps_only_core_weights_and_applies_to_exclusions()
    {
        var core = new CatalogueTerm(CatalogueRules.Tag, "School", Subtags: true, Level: CatalogueRules.Core);
        Assert.Equal([100, 101], Match(new CatalogueRule(CatalogueRules.All, [core])));
        Assert.Equal([102, 103, 104], Match(new CatalogueRule(CatalogueRules.None, [core])));

        var defining = new CatalogueTerm(CatalogueRules.Tag, "Primarily Adult Cast", Level: CatalogueRules.Defining);
        Assert.Equal([100], Match(new CatalogueRule(CatalogueRules.All, [defining])));
        Assert.Empty(Match(new CatalogueRule(CatalogueRules.All, [defining with { Level = CatalogueRules.Core }])));
    }

    [Fact]
    public void Level_counts_tally_the_strongest_weight_per_series()
    {
        var counts = BuildIndex().LevelCounts(new CatalogueTerm(CatalogueRules.Tag, "School", Subtags: true));

        Assert.Equal(new TermLevelCounts(4, 2, 2), counts);
        Assert.Equal(
            new TermLevelCounts(2, 1, 1),
            BuildIndex().LevelCounts(new CatalogueTerm(CatalogueRules.Tag, "College", Level: CatalogueRules.Core)));
        Assert.Null(BuildIndex().LevelCounts(new CatalogueTerm(CatalogueRules.Tag, "Nope")));
    }

    [Fact]
    public void Legacy_central_normalizes_to_the_defining_level()
    {
        var terms = CatalogueRules.NormalizeTerms(
        [
            new CatalogueTerm(CatalogueRules.Tag, "College", Central: true),
            new CatalogueTerm(CatalogueRules.Tag, "School", Level: "CORE"),
            new CatalogueTerm(CatalogueRules.Tag, "Adult", Level: "loud"),
        ]);

        Assert.NotNull(terms);
        Assert.Equal((CatalogueRules.Defining, true), (terms[0].Level, terms[0].Central));
        Assert.Equal((CatalogueRules.Core, true), (terms[1].Level, terms[1].Central));
        Assert.Equal(((string?)null, false), (terms[2].Level, terms[2].Central));
        Assert.Equal(
            CatalogueRules.TermsKey([new CatalogueTerm(CatalogueRules.Tag, "College", Central: true)]),
            CatalogueRules.TermsKey([new CatalogueTerm(CatalogueRules.Tag, "College", Level: CatalogueRules.Defining)]));
        var keys = new[] { null, CatalogueRules.Defining, CatalogueRules.Core }
            .Select(level => CatalogueRules.TermsKey([new CatalogueTerm(CatalogueRules.Tag, "College", Level: level)]))
            .ToList();
        Assert.Equal(3, keys.Distinct().Count());
    }

    [Fact]
    public void Never_show_terms_respect_their_level_on_unindexed_rows()
    {
        var index = BuildIndex();
        var core = new CatalogueTerm(CatalogueRules.Tag, "College", Level: CatalogueRules.Core);
        IReadOnlyList<(int Id, string Name, byte Class)> coreRow = [(2, "College", TagMath.Core)];
        IReadOnlyList<(int Id, string Name, byte Class)> incidentalRow = [(2, "College", TagMath.Incidental)];

        Assert.True(index.IsHidden([core], [], coreRow));
        Assert.False(index.IsHidden([core], [], incidentalRow));
        Assert.True(index.IsHidden([core with { Level = null }], [], incidentalRow));
    }

    [Fact]
    public void Never_show_terms_respect_their_level_in_the_dump_fallback()
    {
        List<SeriesEmbeddingIndexer.ParsedTag> tags =
            [new(2, "College", TagMath.Defining, false, 0, "", "Locations > School > College")];

        Assert.True(MangaBakaLocalStore.MatchesByName(
            new CatalogueTerm(CatalogueRules.Tag, "College", Central: true), [], tags));
        Assert.False(MangaBakaLocalStore.MatchesByName(
            new CatalogueTerm(CatalogueRules.Tag, "College", Level: CatalogueRules.Core), [], tags));
        Assert.True(MangaBakaLocalStore.MatchesByName(
            new CatalogueTerm(CatalogueRules.Tag, "School", Subtags: true, Level: CatalogueRules.Defining), [], tags));
    }

    [Fact]
    public void Level_counts_stay_inside_a_reader_plan()
    {
        var index = BuildIndex();
        var within = index.Plan(new RecommendationFilters(Rules: [new CatalogueRule(CatalogueRules.All, [Genre("Comedy")])]));

        Assert.Equal(
            new TermLevelCounts(1, 0, 0),
            index.LevelCounts(new CatalogueTerm(CatalogueRules.Tag, "College"), within));
    }

    [Fact]
    public void Unknown_names_sink_all_rules_and_drop_out_of_any_and_none()
    {
        var index = BuildIndex();
        Assert.True(index.Plan(Filters(new CatalogueRule(CatalogueRules.All, [Tag("Nope")]))).Impossible);
        Assert.True(index.Plan(Filters(new CatalogueRule(CatalogueRules.Any, [Tag("Nope")]))).Impossible);
        Assert.Equal(5, Match(new CatalogueRule(CatalogueRules.None, [Tag("Nope")])).Count);
        Assert.Equal(
            [100, 102],
            Match(new CatalogueRule(CatalogueRules.Any, [Tag("Nope"), Tag("College")])));
    }

    [Fact]
    public void Hidden_terms_survive_the_exact_title_bypass()
    {
        var index = BuildIndex();
        var plan = index.Plan(new RecommendationFilters(
            Rules: [new CatalogueRule(CatalogueRules.All, [Genre("Action")])],
            Hidden: [Tag("Adult")]));
        var fused = new Dictionary<int, double>();

        var ranked = SemanticSearcher.RankCandidates(index, plan, fused, new HashSet<long> { 100, 104 }, 10);

        Assert.Contains(100L, ranked);
        Assert.DoesNotContain(104L, ranked);
    }

    [Fact]
    public void Normalize_drops_blank_terms_unknown_modes_and_empty_rules()
    {
        var normalized = CatalogueRules.Normalize(
        [
            new CatalogueRule("ANY", [new CatalogueTerm("tag", " College "), new CatalogueTerm("tag", "college")]),
            new CatalogueRule("sometimes", [Genre("Romance")]),
            new CatalogueRule(CatalogueRules.None, [new CatalogueTerm("tag", ""), new CatalogueTerm("mood", "x")]),
            new CatalogueRule(CatalogueRules.All, [new CatalogueTerm("genre", "Romance", Subtags: true)]),
        ]);

        Assert.NotNull(normalized);
        Assert.Equal(2, normalized.Count);
        Assert.Equal(CatalogueRules.Any, normalized[0].Mode);
        Assert.Single(normalized[0].Terms);
        Assert.False(normalized[1].Terms[0].Subtags);
    }

    [Fact]
    public void Sql_clause_widens_rules_it_cannot_express()
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        using var cmd = conn.CreateCommand();
        var clause = Filters(
            new CatalogueRule(CatalogueRules.Any, [Genre("Romance"), Tag("College")]),
            new CatalogueRule(CatalogueRules.None, [Genre("Horror"), Tag("Adult")])).BuildClause(cmd, "s");

        Assert.DoesNotContain("Romance", string.Join(",", cmd.Parameters.Cast<Microsoft.Data.Sqlite.SqliteParameter>().Select(p => p.Value)));
        Assert.Contains("NOT (", clause);
    }

    private static CatalogueTerm Genre(string name) => new(CatalogueRules.Genre, name);

    private static CatalogueTerm Tag(string name, bool subtags = false, bool central = false) =>
        new(CatalogueRules.Tag, name, subtags, central);

    private static RecommendationFilters Filters(params CatalogueRule[] rules) => new(Rules: rules);

    private static List<long> Match(params CatalogueRule[] rules)
    {
        var index = BuildIndex();
        var plan = index.Plan(Filters(rules));
        return Enumerable.Range(0, index.Count)
            .Where(row => index.Matches(row, plan))
            .Select(index.IdAt)
            .ToList();
    }

    internal static VectorIndex BuildIndex()
    {
        var count = Rows.Length;
        var ids = Enumerable.Range(0, count).Select(i => 100L + i).ToArray();
        var data = new sbyte[count * Dim];
        var scales = new float[count];
        for (var i = 0; i < count; i++)
        {
            var vector = new float[Dim];
            vector[i % Dim] = 1;
            scales[i] = EmbeddingMath.Quantize(vector, data.AsSpan(i * Dim, Dim));
        }

        var genreIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var genres = Rows.Select(r => r.Genres.Select(g =>
        {
            if (!genreIds.TryGetValue(g, out var id))
            {
                genreIds[g] = id = genreIds.Count;
            }

            return id;
        }).ToArray()).ToArray();
        var tagIdByName = Vocab.ToDictionary(v => v.Name, v => v.Id, StringComparer.OrdinalIgnoreCase);
        var blobs = Rows
            .Select(r => TagMath.Pack([.. r.Tags.Select(t => (tagIdByName[t.Tag], TagMath.ClassOf(t.Weight)))]))
            .ToArray();

        return VectorIndex.FromQuantized(
            ids,
            data,
            scales,
            Dim,
            new VectorIndexColumns(
                Enumerable.Repeat(2010, count).ToArray(),
                Enumerable.Repeat(75f, count).ToArray(),
                Enumerable.Repeat(100, count).ToArray(),
                new byte[count],
                new byte[count],
                JaggedInts.From(genres),
                JaggedInts.From(new int[count][].Select(_ => Array.Empty<int>()).ToArray()),
                JaggedInts.From(new int[count][].Select(_ => Array.Empty<int>()).ToArray()),
                Enumerable.Repeat(1000, count).ToArray(),
                PackedTags.From(blobs),
                new byte[count],
                Enumerable.Repeat(VectorIndex.Unknown, count).ToArray()),
            new VectorIndexVocabularies(
                new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase) { ["manga"] = 0 },
                new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase) { ["releasing"] = 0 },
                genreIds,
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                Vocab.ToDictionary(v => v.Name, v => new[] { v.Id }, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase) { ["safe"] = 0 },
                TagSubtrees.Build(Vocab)));
    }
}
