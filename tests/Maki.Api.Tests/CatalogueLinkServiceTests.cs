using System.Net;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Maki.Sources.Custom;
using Maki.Sources.Suwayomi;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class CatalogueLinkServiceTests : IDisposable
{
    private readonly DumpDbBuilder _dump = new();
    private readonly FakeAppSettings _settings = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly KitsuApi _kitsu = new();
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
            new KitsuReactionClient(_kitsu, NullLogger<KitsuReactionClient>.Instance), _cache, NullLogger<CatalogueLinkService>.Instance);
    }

    private static async Task<DiscoverSearchResponse> SearchAsync(
        CatalogueLinkService service, string link, string rating = ContentRating.Pornographic, bool useLogins = false)
    {
        var url = service.Parse(link);
        Assert.NotNull(url);
        var response = await service.SearchAsync(url, rating, useLogins);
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
        _dump.AddSeries(7, "Adult Thing", contentRating: "erotica", authorsJson: """["Aki Mori"]""")
            .AddSeries(8, "Unlisted Names", authorsJson: """["Ren Sato"]""");
        var site = Site(detail: Page("Unlisted", "Aki Mori", "Ren Sato"));

        var response = await SearchAsync(Service(site), "https://scans.test/series/x", ContentRating.Safe);

        Assert.Equal(CatalogueLinkStatus.Suggested, response.Link!.Status);
        Assert.Equal("Ren Sato", Assert.Single(response.Credits!).Name);
    }

    [Theory]
    [InlineData("Aki Mori", CatalogueLinkStatus.Suggested)]
    [InlineData("Nobody", CatalogueLinkStatus.None)]
    public async Task A_page_whose_rating_nobody_knows_is_not_named_to_a_limited_account(string author, string status)
    {
        _dump.AddSeries(7, "Catalogue Name", authorsJson: """["Aki Mori"]""");
        var service = Service(Site(detail: Page("What The Scanlator Calls It", author)));

        var limited = await SearchAsync(service, "https://scans.test/series/x", ContentRating.Safe);
        var all = await SearchAsync(service, "https://scans.test/series/x");

        Assert.Equal(new CatalogueLink(status, "scans"), limited.Link);
        Assert.Equal((status, "What The Scanlator Calls It"), (all.Link!.Status, all.Link.Title));
    }

    [Fact]
    public async Task A_source_behind_a_login_is_read_only_for_who_manages_sources()
    {
        _dump.AddSeries(7, "Catalogue Name");
        _settings.Set(SettingKeys.SourcePriorityOrder, "scans");
        var asked = 0;
        var site = new FakeSource
        {
            Name = "scans", Capabilities = SourceCapabilities.NeedsLogin,
            OnResolveUrl = url => SourceUrl.PathTail(url, "https://scans.test", "/series/", firstSegmentOnly: true),
            OnGetSeries = _ =>
            {
                asked++;
                return Page("Catalogue Name");
            },
        };
        var service = Service(site);

        Assert.Equal(CatalogueLinkStatus.Found, (await SearchAsync(service, "https://scans.test/series/x", useLogins: true)).Link!.Status);
        // Not even from what was read a moment ago.
        Assert.Equal(new CatalogueLink(CatalogueLinkStatus.UnknownSite, "scans.test"), (await SearchAsync(service, "scans.test/series/x")).Link);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task A_page_whose_series_is_above_the_rating_says_so()
    {
        _dump.AddSeries(7, "Adult Thing", contentRating: "erotica", authorsJson: """["Aki Mori"]""");

        var response = await SearchAsync(
            Service(Site(detail: Page("Adult Thing", "Aki Mori"))), "https://scans.test/series/x", ContentRating.Safe);

        Assert.Equal(new CatalogueLink(CatalogueLinkStatus.Restricted, "scans"), response.Link);
        Assert.Empty(response.Items);
    }

    [Fact]
    public async Task Hidden_works_do_not_use_up_the_suggestions()
    {
        _hidden = """{"terms":[{"kind":"genre","name":"Horror"}]}""";
        for (var i = 1; i <= 120; i++)
        {
            _dump.AddSeries(i, $"Scary {i}", popularity: i, authorsJson: """["Aki Mori"]""", genresJson: """["Horror"]""");
        }

        _dump.AddSeries(500, "Sweet", popularity: 900, authorsJson: """["Aki Mori"]""");

        var response = await SearchAsync(Service(Site(detail: Page("Unlisted", "Aki Mori"))), "https://scans.test/series/x");

        Assert.Equal("500", Assert.Single(response.Items).ProviderId);
    }

    [Theory]
    [InlineData("https://kitsu.app/manga/one-piece", CatalogueLinkStatus.Found)]
    [InlineData("https://kitsu.io/manga/20th-century-boys/", CatalogueLinkStatus.None)]
    [InlineData("https://kitsu.app/manga/down", CatalogueLinkStatus.Failed)]
    [InlineData("https://kitsu.app/manga/38", CatalogueLinkStatus.Found)]
    [InlineData("https://kitsu.app/users/someone", CatalogueLinkStatus.NotSeries)]
    public async Task A_kitsu_link_is_looked_up_by_the_name_in_it(string link, string status)
    {
        _dump.AddSeries(7, "One Piece", kitsuId: 38).AddSeries(8, "Someone Else's", kitsuId: 20);

        var response = await SearchAsync(Service(), link);

        Assert.Equal(status, response.Link!.Status);
        Assert.Equal(status == CatalogueLinkStatus.Found ? ["7"] : [], response.Items.Select(i => i.ProviderId));
    }

    [Fact]
    public async Task An_edited_source_reads_the_page_again()
    {
        _dump.AddSeries(7, "Silver Road").AddSeries(8, "Golden Road");

        var before = await SearchAsync(Service(Site(detail: Page("Silver Road"))), "https://scans.test/series/x");
        var after = await SearchAsync(Service(Site(detail: Page("Golden Road"))), "https://scans.test/series/x");

        Assert.Equal("7", Assert.Single(before.Items).ProviderId);
        Assert.Equal("8", Assert.Single(after.Items).ProviderId);
    }

    [Fact]
    public async Task A_failed_tracker_id_lookup_is_tried_again_next_time()
    {
        _dump.AddSeries(7, "Catalogue Name", malId: 13);
        var asked = 0;
        var site = new FakeSource
        {
            Name = "scans",
            OnResolveUrl = _ => "x",
            OnGetSeries = _ => Page("Site Name"),
            OnExternalIds = _ => asked++ == 0
                ? throw new HttpRequestException("503")
                : new Dictionary<string, string> { [ExternalIdService.Mal] = "13" },
        };
        var service = Service(site);

        Assert.NotEqual(CatalogueLinkStatus.Found, (await SearchAsync(service, "https://scans.test/series/x")).Link!.Status);
        Assert.Equal(CatalogueLinkStatus.Found, (await SearchAsync(service, "https://scans.test/series/x")).Link!.Status);
    }

    [Fact]
    public async Task A_definition_that_no_longer_works_reads_as_a_failure()
    {
        var broken = new InvalidCustomSource("x", "Scans", "https://scans.test", "bad selector");

        Assert.Equal(CatalogueLinkStatus.Failed, (await SearchAsync(Service(broken), "https://scans.test/series/x")).Link!.Status);
    }

    [Fact]
    public async Task A_link_to_the_suwayomi_server_does_not_reveal_it()
    {
        // Its address is private: readers are not shown it anywhere else.
        var suwayomi = new SuwayomiSource(
            new SuwayomiStoredSource("100", "Fake", "Fake", "en"), new Uri("http://192.168.1.50:4567"), null!, null!);
        var service = Service(suwayomi);

        Assert.Equal(CatalogueLinkStatus.UnknownSite, (await SearchAsync(service, "http://192.168.1.50/x")).Link!.Status);
        Assert.Null(service.Parse("suwayomi.local/x"));
    }

    [Fact]
    public async Task A_second_source_for_the_site_answers_when_the_first_fails()
    {
        _dump.AddSeries(7, "Silver Road");
        var other = new FakeSource
        {
            Name = "other",
            OnResolveUrl = url => url.Host == "scans.test" ? "x" : null,
            OnGetSeries = _ => Page("Silver Road"),
        };

        var response = await SearchAsync(Service(Site(), other), "https://scans.test/series/x");

        Assert.Equal(CatalogueLinkStatus.Found, response.Link!.Status);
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

    /// <summary>Kitsu's own slug filter, for one series; "down" answers 503.</summary>
    private sealed class KitsuApi : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(this, disposeHandler: false) { BaseAddress = new Uri("https://kitsu.test/api/edge/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            return Task.FromResult(query.Contains("filter[slug]=down&")
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(query.Contains("filter[slug]=one-piece&")
                        ? """{"data":[{"id":"38","type":"manga"}]}"""
                        : """{"data":[]}""")
                });
        }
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
