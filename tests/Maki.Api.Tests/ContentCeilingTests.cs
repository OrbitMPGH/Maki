using Maki.Api.Services;
using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Xunit;

namespace Maki.Api.Tests;

/// <summary>
/// Places where the content-rating ceiling has to be applied before hydration: the cohort rail's
/// draw, so a restricted reader does not get a short rail, and the creator work counts.
/// </summary>
public sealed class ContentCeilingTests : IDisposable
{
    private const int Dim = 4;

    private readonly DumpDbBuilder _dump = new();

    public void Dispose()
    {
        _dump.Dispose();
        SqliteConnection.ClearAllPools();
    }

    private DiscoverService Discover()
    {
        var options = new MangaBakaDumpOptions(_dump.Path, Path.GetTempPath());
        var embedding = new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base);
        return new DiscoverService(
            new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance),
            null!,
            new VectorIndexCache(embedding, options, NullLogger<VectorIndexCache>.Instance),
            new CatalogueIndexCache(options, NullLogger<CatalogueIndexCache>.Instance),
            NullLogger<DiscoverService>.Instance);
    }

    private void SeedCreator()
    {
        _dump.AddSeries(100, "Safe Work", contentRating: "safe", authorsJson: """["Circle A"]""")
            .AddSeries(101, "Adult Work", contentRating: "pornographic", authorsJson: """["Circle B"]""")
            .AddSeries(103, "Unscored Work", contentRating: "suggestive", authorsJson: """["Circle C"]""");
    }

    [Fact]
    public async Task ACreatorWithOnlyAdultWorksIsNotFoundForARestrictedCeiling()
    {
        SeedCreator();
        var request = new CreatorRequest("Circle B", Filters: new RecommendationFilters(ContentRatings: ContentRating.All));

        Assert.Null(await Discover().GetCreatorAsync(request, default, ContentRating.Safe));
        Assert.NotNull(await Discover().GetCreatorAsync(request, default, ContentRating.Pornographic));
    }

    [Fact]
    public async Task APickedRatingFilterNeverHidesACreatorFromAnUnrestrictedUser()
    {
        SeedCreator();
        var request = new CreatorRequest(
            "Circle B", Filters: new RecommendationFilters(ContentRatings: [ContentRating.Safe]));

        var profile = await Discover().GetCreatorAsync(request, default, ContentRating.Pornographic);

        Assert.NotNull(profile);
        Assert.Equal(1, profile.WorkCount);
    }

    [Fact]
    public async Task AnUnscoredWorkInsideTheCeilingKeepsItsCreatorVisible()
    {
        SeedCreator();
        var request = new CreatorRequest("Circle C");

        var profile = await Discover().GetCreatorAsync(request, default, ContentRating.Suggestive);

        Assert.NotNull(profile);
        Assert.Equal(1, profile.WorkCount);
    }

    [Fact]
    public async Task WorksTheIndexLacksAreCountedFromTheDump()
    {
        SeedCreator();
        var index = Build();

        var inIndexOnly = await Discover().VisibleWorkCountAsync(
            index, [100L], ContentRating.Allowed(ContentRating.Safe), default);
        var withUnscored = await Discover().VisibleWorkCountAsync(
            index, [100L, 103L], ContentRating.Allowed(ContentRating.Suggestive), default);

        Assert.Equal(1, inIndexOnly);
        Assert.Equal(2, withUnscored);
    }

    [Fact]
    public async Task ACreatorsFiguresCountEveryWorkInsideTheCeiling()
    {
        _dump.AddSeries(200, "First", year: 1994, rating: 70, contentRating: "safe", authorsJson: """["Circle D"]""")
            .AddSeries(201, "Second", year: 2001, rating: 80, contentRating: "safe", authorsJson: """["Circle D"]""")
            .AddSeries(202, "Undated", contentRating: "safe", authorsJson: """["Circle D"]""")
            .AddSeries(203, "Adult", year: 1980, rating: 90, contentRating: "pornographic", authorsJson: """["Circle D"]""");
        var owned = new HashSet<long> { 201, 203, 999 };

        // A page of one work, so the figures cannot come from the page.
        var request = new CreatorRequest("Circle D", Limit: 1);
        var safe = await Discover().GetCreatorAsync(request, default, ContentRating.Safe, owned);
        var all = await Discover().GetCreatorAsync(request, default, ContentRating.Pornographic, owned);

        Assert.Equal((3, 1, 1994, 75d), (safe!.WorkCount, safe.InLibrary, safe.ActiveSince, safe.AverageScore));
        Assert.Equal((4, 2, 1980, 80d), (all!.WorkCount, all.InLibrary, all.ActiveSince, all.AverageScore));
    }

    [Fact]
    public async Task ACreatorsFiguresAndCountLeaveOutTheNeverShowList()
    {
        _dump.AddSeries(200, "Kept", year: 2001, rating: 70, authorsJson: """["Circle D"]""", genresJson: """["Drama"]""")
            .AddSeries(201, "Hidden", year: 1994, rating: 90, authorsJson: """["Circle D"]""", genresJson: """["Horror"]""");
        var request = new CreatorRequest("Circle D", Filters: new RecommendationFilters(
            ContentRatings: ContentRating.All, Hidden: [new CatalogueTerm(CatalogueRules.Genre, "Horror")]));

        var profile = await Discover().GetCreatorAsync(
            request, default, ContentRating.Pornographic, new HashSet<long> { 200, 201 });

        Assert.Equal((1, 1, 2001, 70d), (profile!.WorkCount, profile.InLibrary, profile.ActiveSince, profile.AverageScore));
        Assert.Equal(["Kept"], profile.Items.Select(i => i.Title));
    }

    [Fact]
    public async Task HiddenWorksComeFromTheIndexAndTheDumpForWhatItLacks()
    {
        _dump.AddSeries(103, "Only In The Dump", genresJson: """["Horror"]""").AddSeries(104, "Fine", genresJson: """["Drama"]""");

        var hidden = await Discover().HiddenWorksAsync(
            Build(), [100L, 101L, 103L, 104L], [new CatalogueTerm(CatalogueRules.Genre, "Horror")], null, default);

        Assert.Equal([101L, 103L], hidden.Order());
    }

    [Theory]
    [InlineData(CreditRole.Publisher, "newest", "author", "studio")]
    [InlineData(CreditRole.Any, "newest", "studio")]
    [InlineData(CreditRole.Any, "popular", "author", "studio")]
    [InlineData(CreditRole.Author, "popular", "author")]
    public void APublisherOpensNewestFirst(CreditRole asked, string expected, params string[] held) =>
        Assert.Equal(expected, DiscoverService.DefaultCreatorSort(asked, held));

    [Fact]
    public async Task ACreatorsFiguresUseTheIndexWhereItHoldsTheirWorks()
    {
        _dump.AddSeries(103, "Only In The Dump", year: 1950, rating: 10, contentRating: "safe");
        var index = Build();
        var owned = new HashSet<long> { 100, 101, 103 };

        var safe = await Discover().CreatorFiguresAsync(
            index, [100L, 101L, 103L], ContentRating.Allowed(ContentRating.Safe), owned, default);

        // 101 is over the ceiling; 103 counts as owned, but its year and score are left out.
        Assert.Equal(new CreatorFigures(2, null, 75), safe);
    }

    [Fact]
    public void ARestrictedCeilingRemovesOverCeilingTitlesFromTheDraw()
    {
        var index = Build();

        var before = ReaderCohortRailService.AcceptFor(index, RecommendationFilters.None);
        var filters = ReaderCohortRailService.WithCeiling(null, ContentRating.Safe)!;
        var after = ReaderCohortRailService.AcceptFor(index, filters);

        Assert.Equal([100L, 101L, 102L], new[] { 100L, 101L, 102L }.Where(before));
        Assert.Equal([100L], new[] { 100L, 101L, 102L }.Where(after));
    }

    [Fact]
    public void ARequestedRatingIsNarrowedToTheCeiling()
    {
        var filters = ReaderCohortRailService.WithCeiling(
            new RecommendationFilters(ContentRatings: [ContentRating.Safe, ContentRating.Pornographic]),
            ContentRating.Suggestive)!;

        Assert.Equal([ContentRating.Safe], filters.ContentRatings);
    }

    [Fact]
    public void AnUnrestrictedCeilingLeavesTheFiltersAlone()
    {
        Assert.Null(ReaderCohortRailService.WithCeiling(null, ContentRating.Pornographic));
    }

    private static VectorIndex Build()
    {
        long[] ids = [100, 101, 102];
        var count = ids.Length;
        var data = new sbyte[count * Dim];
        var scales = new float[count];
        for (var i = 0; i < count; i++)
        {
            var vector = new float[Dim];
            vector[i % Dim] = 1f;
            scales[i] = EmbeddingMath.Quantize(vector, data.AsSpan(i * Dim, Dim));
        }

        return VectorIndex.FromQuantized(
            ids,
            data,
            scales,
            Dim,
            new VectorIndexColumns(
                Years: Enumerable.Repeat(VectorIndex.Unknown, count).ToArray(),
                Ratings: Enumerable.Repeat(75f, count).ToArray(),
                Chapters: Enumerable.Repeat(100, count).ToArray(),
                Types: new byte[count],
                Statuses: new byte[count],
                Genres: JaggedInts.From([[], [0], []]),
                Authors: JaggedInts.From(new int[count][]),
                Artists: JaggedInts.From(new int[count][]),
                Popularity: Enumerable.Repeat(VectorIndex.Unknown, count).ToArray(),
                Tags: PackedTags.From(new byte[]?[count]),
                ContentRatings: [0, 2, 3],
                Franchise: Enumerable.Repeat(VectorIndex.Unknown, count).ToArray()),
            new VectorIndexVocabularies(
                new Dictionary<string, byte>(), new Dictionary<string, byte>(),
                new Dictionary<string, int> { ["Horror"] = 0 }, new Dictionary<string, int>(),
                new Dictionary<string, int[]>(),
                new Dictionary<string, byte>
                {
                    [ContentRating.Safe] = 0,
                    [ContentRating.Suggestive] = 1,
                    [ContentRating.Erotica] = 2,
                    [ContentRating.Pornographic] = 3,
                }));
    }
}
