using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class CatalogueLinkServiceTests : IDisposable
{
    private readonly DumpDbBuilder _dump = new();
    private readonly FakeAppSettings _settings = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private string _hidden = "";

    public void Dispose()
    {
        _cache.Dispose();
        _dump.Dispose();
    }

    private CatalogueLinkService Service(params ISource[] sources)
    {
        _dump.BuildSearchIndex();
        var dir = Path.GetDirectoryName(_dump.Path)!;
        var options = new MangaBakaDumpOptions(_dump.Path, dir);
        var store = new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance);
        var catalogue = new CatalogueIndexCache(options, NullLogger<CatalogueIndexCache>.Instance);
        var vectors = new VectorIndexCache(
            new EmbeddingOptions(dir, Path.Combine(dir, "none.db"), dir, EmbeddingModelProfile.Base),
            options, NullLogger<VectorIndexCache>.Instance);
        var registry = new SourceRegistry(sources);
        return new CatalogueLinkService(
            registry, new SourceAvailability(_settings, registry), store, new LinkedSeriesMatcher(store, catalogue),
            new HiddenContentService(new HiddenSetting(_hidden), vectors, catalogue, store),
            _cache, NullLogger<CatalogueLinkService>.Instance);
    }

    private static async Task<DiscoverSearchResponse> SearchAsync(
        CatalogueLinkService service, string link, string rating = ContentRating.Pornographic)
    {
        var url = service.Parse(link);
        Assert.NotNull(url);
        var response = await service.SearchAsync(url, rating);
        Assert.Equal(DiscoverSearchRequest.LinkMode, response.Mode);
        return response;
    }

    private static FakeSource Site(
        string name = "scans", SourceSeriesDetail? detail = null, IReadOnlyDictionary<string, string>? ids = null) => new()
    {
        Name = name,
        OnResolveUrl = url => SourceUrl.PathTail(url, $"https://{name}.test", "/series/", firstSegmentOnly: true),
        OnGetSeries = id => detail ?? throw new HttpRequestException("503"),
        OnExternalIds = _ => ids,
    };

    private static SourceSeriesDetail Page(string title, params string[] authors) =>
        new("x", title, "https://scans.test/series/x", null, null, null, Authors: authors);

    [Theory]
    [InlineData("https://scans.test/series/x", true)]
    [InlineData("  http://elsewhere.example/a  ", true)]
    [InlineData("scans.test/series/x", true)]
    [InlineData("www.scans.test/series/x", true)]
    [InlineData("anilist.co/manga/30013", true)]
    [InlineData("elsewhere.example/a", false)]
    [InlineData("Re:Zero", false)]
    [InlineData("Fate/stay night", false)]
    [InlineData("https://scans.test/series/x the one with magic", false)]
    [InlineData("ftp://scans.test/series/x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_links_are_read_as_links(string? text, bool link) =>
        Assert.Equal(link, Service(Site()).Parse(text) is not null);

    [Theory]
    [InlineData("https://mangabaka.org/7")]
    [InlineData("https://anilist.co/manga/30013/One-Piece/")]
    [InlineData("https://myanimelist.net/manga/13/One_Piece")]
    [InlineData("https://www.mangaupdates.com/series/pb8uwds/one-piece")]
    public async Task A_tracker_link_opens_its_series(string link)
    {
        _dump.AddSeries(7, "One Piece", aniListId: 30013, malId: 13, mangaUpdatesId: "pb8uwds");

        var response = await SearchAsync(Service(), link);

        Assert.Equal(CatalogueLinkStatus.Found, response.Link!.Status);
        Assert.Equal("7", Assert.Single(response.Items).ProviderId);
    }

    [Fact]
    public async Task A_tracker_link_the_catalogue_lacks_finds_nothing_and_another_page_is_no_series()
    {
        var service = Service();

        Assert.Equal(CatalogueLinkStatus.None, (await SearchAsync(service, "https://anilist.co/manga/1")).Link!.Status);
        Assert.Equal(CatalogueLinkStatus.NotSeries, (await SearchAsync(service, "https://anilist.co/user/someone")).Link!.Status);
    }

    [Fact]
    public async Task A_series_above_the_content_rating_is_named_as_such_and_not_returned()
    {
        _dump.AddSeries(7, "Adult Thing", contentRating: "erotica", aniListId: 5);

        var response = await SearchAsync(Service(), "https://anilist.co/manga/5", ContentRating.Safe);

        Assert.Equal(CatalogueLinkStatus.Restricted, response.Link!.Status);
        Assert.Empty(response.Items);
        Assert.Null(response.Link.Title);
    }

    [Fact]
    public async Task A_source_page_is_matched_by_the_tracker_id_it_publishes()
    {
        _dump.AddSeries(7, "Catalogue Name", malId: 13).AddSeries(8, "Site Name");
        var site = Site(detail: Page("Site Name"), ids: new Dictionary<string, string> { [ExternalIdService.Mal] = "13" });

        var response = await SearchAsync(Service(site), "https://scans.test/series/x");

        Assert.Equal(CatalogueLinkStatus.Found, response.Link!.Status);
        Assert.Equal("7", Assert.Single(response.Items).ProviderId);
    }

    [Fact]
    public async Task An_unlisted_title_suggests_the_works_of_the_people_credited()
    {
        _dump.AddSeries(7, "Catalogue Name", authorsJson: """["Aki Mori"]""", artistsJson: """["Ren Sato"]""")
            .AddSeries(8, "Other", popularity: 1, authorsJson: """["Aki Mori"]""");
        var site = Site(detail: Page("What The Scanlator Calls It", "Aki Mori", "Ren Sato"));

        var response = await SearchAsync(Service(site), "https://scans.test/series/x");

        Assert.Equal(new CatalogueLink(CatalogueLinkStatus.Suggested, "scans", "What The Scanlator Calls It", response.Link!.Names), response.Link);
        Assert.Equal(["Aki Mori", "Ren Sato"], response.Link.Names!);
        Assert.Equal(["7", "8"], response.Items.Select(i => i.ProviderId));
        Assert.Equal(2, response.Credits!.Count);
    }

    [Fact]
    public async Task A_creator_whose_works_are_all_above_the_rating_is_not_listed()
    {
        _dump.AddSeries(7, "Adult Thing", contentRating: "erotica", authorsJson: """["Aki Mori"]""");
        var site = Site(detail: Page("Unlisted", "Aki Mori"));

        var response = await SearchAsync(Service(site), "https://scans.test/series/x", ContentRating.Safe);

        Assert.Equal(CatalogueLinkStatus.None, response.Link!.Status);
        Assert.Null(response.Credits);
    }

    [Fact]
    public async Task The_never_show_list_drops_suggestions_but_not_the_series_itself()
    {
        _hidden = """{"terms":[{"kind":"genre","name":"Horror"}]}""";
        _dump.AddSeries(7, "Scary", authorsJson: """["Aki Mori"]""", genresJson: """["Horror"]""")
            .AddSeries(8, "Sweet", authorsJson: """["Aki Mori"]""", genresJson: """["Comedy"]""");
        var title = "Unlisted";
        var site = new FakeSource
        {
            Name = "scans",
            OnResolveUrl = url => url.AbsolutePath,
            OnGetSeries = id => Page(id == "/scary" ? "Scary" : title, "Aki Mori"),
        };
        var service = Service(site);

        Assert.Equal("8", Assert.Single((await SearchAsync(service, "https://scans.test/other")).Items).ProviderId);
        Assert.Equal("7", Assert.Single((await SearchAsync(service, "https://scans.test/scary")).Items).ProviderId);
    }

    [Fact]
    public async Task A_page_is_read_once_however_often_it_is_searched()
    {
        _dump.AddSeries(7, "Silver Road");
        var site = Site(detail: Page("Silver Road"));
        var service = Service(site);

        await SearchAsync(service, "https://scans.test/series/x");
        await SearchAsync(service, "https://scans.test/series/x");

        Assert.Equal(1, site.GetSeriesCalls);
    }

    [Fact]
    public async Task Pages_that_cannot_be_used_say_why()
    {
        _settings.Set(SettingKeys.SourcesDisabled, "off");
        _dump.AddSeries(7, "Silver Road");
        var off = Site("off", Page("Silver Road"));
        var broken = Site();
        var service = Service(off, broken);

        Assert.Equal(CatalogueLinkStatus.SourceOff, (await SearchAsync(service, "https://off.test/series/x")).Link!.Status);
        Assert.Equal(CatalogueLinkStatus.Failed, (await SearchAsync(service, "https://scans.test/series/x")).Link!.Status);
        Assert.Equal(CatalogueLinkStatus.NotSeries, (await SearchAsync(service, "https://scans.test/about")).Link!.Status);
        Assert.Equal(0, off.GetSeriesCalls);
    }

    [Fact]
    public async Task A_site_no_source_reads_is_never_requested()
    {
        var site = Site(detail: Page("Silver Road"));

        var response = await SearchAsync(Service(site), "http://www.169.254.169.254.example/series/x");

        Assert.Equal(new CatalogueLink(CatalogueLinkStatus.UnknownSite, "169.254.169.254.example"), response.Link);
        Assert.Equal(0, site.GetSeriesCalls);
    }

    [Fact]
    public async Task A_second_source_for_the_site_answers_when_the_first_is_off()
    {
        _settings.Set(SettingKeys.SourcesDisabled, "off");
        _dump.AddSeries(7, "Silver Road");
        var off = Site("off", Page("Wrong"));
        var other = new FakeSource
        {
            Name = "custom-off",
            OnResolveUrl = url => url.Host == "off.test" ? "x" : null,
            OnGetSeries = _ => Page("Silver Road"),
        };

        var response = await SearchAsync(Service(off, other), "https://off.test/series/x");

        Assert.Equal(CatalogueLinkStatus.Found, response.Link!.Status);
        Assert.Equal("custom-off", response.Link.Site);
    }

    private sealed class HiddenSetting(string hidden) : IUserSettings
    {
        public int UserId => 1;

        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(key == SettingKeys.DiscoverHidden && hidden.Length > 0 ? hidden : null);

        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>());

        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }
}
