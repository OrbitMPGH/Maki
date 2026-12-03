using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Metadata;

namespace Maki.Api.Tests;

public class SeriesMetadataRefreshServiceTests
{
    private sealed class Provider(SeriesMetadata metadata) : IMetadataProvider
    {
        public string Name => "stub";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) =>
            Task.FromResult<SeriesMetadata?>(metadata);
    }

    private static Series Existing() => new()
    {
        Title = "Frieren",
        MangaBakaId = 42,
        HasAnime = true,
        AltTitles = [new LocalizedTitle("Sousou no Frieren", "ja-ro")],
        Tags = ["Elf", "Journey"],
    };

    private static Task Refresh(Series series, SeriesMetadata metadata) =>
        new SeriesMetadataRefreshService([new Provider(metadata)], null!).RefreshAsync(series, includeCover: false);

    [Fact]
    public async Task A_refresh_replaces_alt_titles_anime_and_tags()
    {
        var series = Existing();

        await Refresh(series, new SeriesMetadata { ProviderId = "42", Title = "Frieren", Tags = ["Elf"] });

        Assert.False(series.HasAnime);
        Assert.Empty(series.AltTitles);
        Assert.Equal(["Elf"], series.Tags);
    }

    [Fact]
    public async Task A_retitled_series_gets_its_sort_title_rederived()
    {
        var series = Existing();
        series.SortTitle = SeriesMetadataMapper.SortTitleFor("Frieren");

        await Refresh(series, new SeriesMetadata { ProviderId = "42", Title = "The Mage Frieren" });

        Assert.Equal("The Mage Frieren", series.Title);
        Assert.Equal(SeriesMetadataMapper.SortTitleFor("The Mage Frieren"), series.SortTitle);
    }

    [Fact]
    public async Task A_refresh_fills_a_missing_year_and_keeps_a_known_one()
    {
        var series = Existing();

        await Refresh(series, new SeriesMetadata { ProviderId = "42", Title = "Frieren", Year = 2020 });
        Assert.Equal(2020, series.Year);

        await Refresh(series, new SeriesMetadata { ProviderId = "42", Title = "Frieren" });
        Assert.Equal(2020, series.Year);
    }

    [Fact]
    public async Task A_refresh_fills_the_mangaupdates_id_and_keeps_a_known_one()
    {
        var series = Existing();

        await Refresh(series, new SeriesMetadata { ProviderId = "42", Title = "Frieren", MangaUpdatesId = "pb8uwds" });
        Assert.Equal("pb8uwds", series.MangaUpdatesId);

        await Refresh(series, new SeriesMetadata { ProviderId = "42", Title = "Frieren" });
        Assert.Equal("pb8uwds", series.MangaUpdatesId);
    }
}
