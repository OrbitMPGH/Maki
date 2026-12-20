using System.IO.Compression;
using System.Net;
using System.Text;
using Maki.Core.Configuration;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Sources.Madokami;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Sources.Tests;

public class MadokamiSourceTests : IDisposable
{
    private const string Series = "Manga/A/AI/AISH/Aishiteru Game wo Owarasetai";

    private readonly string _staging = Path.Combine(Path.GetTempPath(), "maki-madokami-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    private MadokamiSource SourceFor(IHttpClientFactory http, bool signedIn = true) =>
        new(http, new Settings(signedIn ? new()
        {
            [SettingKeys.MadokamiUsername] = "reader",
            [SettingKeys.MadokamiPassword] = "secret"
        } : new()), NullLogger<MadokamiSource>.Instance, _staging);

    private static HttpResponseMessage Html(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    [Fact]
    public async Task Search_keeps_series_folders_only()
    {
        var http = new ScriptedHttpClientFactory((_, _) => Html(FakeHttpClientFactory.Fixture("madokami-search.html")));

        var results = await SourceFor(http).SearchAsync("test");

        var ids = results.Select(r => r.SourceSeriesId).ToList();
        Assert.Contains("Manga/T/TE/TEST/Test Flight Girls", ids);
        Assert.Contains("Manga/Oneshots/Hokorobi no Lamp", ids);
        Assert.DoesNotContain("Manga/T/TE/TEST", ids);
        Assert.DoesNotContain(ids, id => id.StartsWith("Novels/", StringComparison.Ordinal));
        Assert.DoesNotContain(ids, id => id.Split('/')[^1].StartsWith('!'));

        var flight = results.Single(r => r.SourceSeriesId == "Manga/T/TE/TEST/Test Flight Girls");
        Assert.Equal("Test Flight Girls", flight.Title);
        Assert.Equal("https://manga.madokami.al/Manga/T/TE/TEST/Test%20Flight%20Girls", flight.Url);
        Assert.Equal("en", flight.Language);
        Assert.Equal("ja", results.Single(r => r.SourceSeriesId == "Raws/Absolute Duo").Language);
    }

    [Fact]
    public async Task Search_without_a_login_sends_nothing()
    {
        var http = new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException("no request expected"));

        var results = await SourceFor(http, signedIn: false).SearchAsync("test");

        Assert.Empty(results);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task ListChapters_without_a_login_throws()
    {
        var http = new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException("no request expected"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => SourceFor(http, signedIn: false).ListChaptersAsync(Series));
    }

    [Fact]
    public async Task ListChapters_reads_files_volumes_and_bang_subfolders_with_basic_auth()
    {
        const string subfolder = """
            <table id="index-table"><tbody>
            <tr><td><a href="/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/%21chapters/I%20Want%20to%20End%20This%20Love%20Game%20001%20%28Rillant%29.cbz">I Want to End This Love Game 001 (Rillant).cbz</a></td><td>3M</td><td>2021-03-01 10:00</td></tr>
            <tr><td><a href="/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/%21chapters/I%20Want%20to%20End%20This%20Love%20Game%20057%20%28Other%29.cbz">I Want to End This Love Game 057 (Other).cbz</a></td><td>3M</td><td>2025-04-01 10:00</td></tr>
            <tr><td><a href="/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/%21chapters/notes.txt">notes.txt</a></td><td>1K</td><td>2025-04-01 10:00</td></tr>
            </tbody></table>
            """;
        var auth = new List<string?>();
        var http = new ScriptedHttpClientFactory((request, _) =>
        {
            auth.Add(request.Headers.Authorization?.ToString());
            return Html(request.RequestUri!.AbsolutePath.Contains("%21chapters", StringComparison.Ordinal)
                ? subfolder
                : FakeHttpClientFactory.Fixture("madokami-series.html"));
        });

        var chapters = await SourceFor(http).ListChaptersAsync(Series);

        Assert.All(auth, header => Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("reader:secret")), header));
        Assert.Equal(2, http.Requests.Count);
        Assert.EndsWith("/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/%21chapters", new Uri(http.Requests[1]).AbsoluteUri);

        var c58 = chapters.Single(c => c.Number == 58.1m);
        Assert.Equal("en", c58.Language);
        Assert.Equal("Rillant", c58.Group);

        var c57 = chapters.Single(c => c.Number == 57m);
        Assert.Equal("Rillant", c57.Group); // the series folder wins over the subfolder's copy
        Assert.Equal(new DateTime(2025, 4, 28, 7, 36, 0, DateTimeKind.Utc), c57.ReleaseDate);
        Assert.Equal(
            "https://manga.madokami.al/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/I%20Want%20to%20End%20This%20Love%20Game%20057%20%282025%29%20%28Digital%29%20%28Rillant%29.cbz",
            c57.Url);
        Assert.Equal($"{Series}/I Want to End This Love Game 057 (2025) (Digital) (Rillant).cbz", c57.SourceChapterId);

        Assert.Contains(chapters, c => c.Number == 1m);

        var volumes = chapters.Where(c => c.Number is null).ToList();
        Assert.Equal(Enumerable.Range(1, 7), volumes.Select(v => v.Volume!.Value).Order());
        Assert.All(volumes, v => Assert.True(v.IsVolumeEntry));
        Assert.All(volumes, v => Assert.Null(v.Title));
        Assert.Equal("1r0n", volumes.Single(v => v.Volume == 1).Group);
        Assert.DoesNotContain(chapters.Where(c => c.Number is not null), c => c.WholeVolume);
    }

    [Fact]
    public async Task GetSeries_reads_the_info_panel()
    {
        var http = new ScriptedHttpClientFactory((_, _) => Html(FakeHttpClientFactory.Fixture("madokami-series.html")));

        var detail = await SourceFor(http).GetSeriesAsync(Series);

        Assert.Equal("Aishiteru Game wo Owarasetai", detail.Title);
        Assert.Equal("https://manga.madokami.al/images/i488643.jpg", detail.CoverUrl);
        Assert.Null(detail.Status);
    }

    [Fact]
    public async Task ExternalIds_carry_the_MangaUpdates_link()
    {
        var http = new ScriptedHttpClientFactory((_, _) => Html(FakeHttpClientFactory.Fixture("madokami-series.html")));

        var ids = await SourceFor(http).GetExternalIdsAsync(Series);

        Assert.Equal("1z141z3", ids![ExternalIdService.MangaUpdates]);
    }

    [Fact]
    public async Task GetPages_stages_the_archive_in_reading_order_and_cleans_up()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "p10.jpg", "p2.jpg", "ComicInfo.xml", "p1.jpg", "__MACOSX/._p1.jpg" })
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.ASCII.GetBytes(name));
            }
        }

        var bytes = buffer.ToArray();
        var http = new ScriptedHttpClientFactory((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        var chapter = new SourceChapter("madokami", Series, $"{Series}/Game v01.cbz", "Game v01", null, 1, null, "en", null, WholeVolume: true);

        var pages = await SourceFor(http).GetPagesAsync(chapter);

        Assert.EndsWith("/Aishiteru%20Game%20wo%20Owarasetai/Game%20v01.cbz", new Uri(http.Requests.Single()).AbsoluteUri);
        var contents = new List<string>();
        foreach (var page in pages.Pages)
        {
            Assert.True(page.SkipCooldown);
            contents.Add(Encoding.ASCII.GetString(await page.Fetch!(CancellationToken.None)));
        }

        Assert.Equal(["p1.jpg", "p2.jpg", "p10.jpg"], contents);
        // The downloader takes each page's extension from its URL path.
        Assert.All(pages.Pages, p => Assert.EndsWith(".jpg", new Uri(p.Url).AbsolutePath));
        Assert.Equal(3, pages.Pages.Select(p => p.Url).Distinct().Count());
        Assert.Single(Directory.GetDirectories(_staging));
        pages.Dispose();
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    [Fact]
    public async Task A_refused_login_says_so()
    {
        var http = new ScriptedHttpClientFactory((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => SourceFor(http).ListChaptersAsync(Series));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
    }

    [Theory]
    [InlineData("https://manga.madokami.al/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai", Series)]
    [InlineData("https://manga.madokami.al/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/I%20Want%20to%20End%20This%20Love%20Game%20v01%20%282024%29%20%28Digital%29%20%281r0n%29.cbz", Series)]
    [InlineData("https://manga.madokami.al/Raws/Absolute%20Duo", "Raws/Absolute Duo")]
    [InlineData("https://manga.madokami.al/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/%21chapters/ch01.cbz", Series)]
    [InlineData("https://manga.madokami.al/Manga/A/AI/AISH/Aishiteru%20Game%20wo%20Owarasetai/%21chapters", Series)]
    [InlineData("https://manga.madokami.al/Manga/A/AI/AISH/foo.cbz", null)]
    [InlineData("https://manga.madokami.al/Raws/foo.cbz", null)]
    [InlineData("https://manga.madokami.al/Manga/A/AI", null)]
    [InlineData("https://manga.madokami.al/Novels/Antimagic%20Academy", null)]
    [InlineData("https://mangadex.org/Manga/A/AI/AISH/Title", null)]
    public void ResolveSeriesIdFromUrl_reads_folder_and_archive_links(string url, string? expected)
    {
        var source = SourceFor(new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException()));

        Assert.Equal(expected, source.ResolveSeriesIdFromUrl(new Uri(url)));
    }

    [Theory]
    [InlineData("//attacker.example/collect")]
    [InlineData("Manga//attacker.example/x")]
    [InlineData("Manga/A/AI/AISH/../../../../Novels/Foo")]
    [InlineData("Novels/Antimagic Academy")]
    [InlineData("Manga/A/AI")]
    public async Task A_series_id_off_the_site_is_refused_before_any_request(string seriesId)
    {
        var http = new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException("no request expected"));
        var source = SourceFor(http);

        await Assert.ThrowsAsync<ArgumentException>(() => source.ListChaptersAsync(seriesId));
        await Assert.ThrowsAsync<ArgumentException>(() => source.GetSeriesAsync(seriesId));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("//attacker.example/v01.cbz")]
    [InlineData("Manga/A/AI/AISH/Title/../../../../../x.cbz")]
    [InlineData("Manga/A/AI/AISH/Title/readme.txt")]
    public async Task A_chapter_id_off_the_site_is_refused_before_any_request(string chapterId)
    {
        var http = new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException("no request expected"));
        var chapter = new SourceChapter("madokami", Series, chapterId, null, 1, null, null, "en", null);

        await Assert.ThrowsAsync<ArgumentException>(() => SourceFor(http).GetPagesAsync(chapter));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task An_archive_past_the_page_cap_is_refused_and_cleaned_up()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i <= ArchiveHealthAnalyzer.MaxPages; i++)
            {
                zip.CreateEntry($"p{i}.jpg");
            }
        }

        var bytes = buffer.ToArray();
        var http = new ScriptedHttpClientFactory((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        var chapter = new SourceChapter("madokami", Series, $"{Series}/Game v01.cbz", null, null, 1, null, "en", null, WholeVolume: true);

        await Assert.ThrowsAsync<InvalidDataException>(() => SourceFor(http).GetPagesAsync(chapter));
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    [Fact]
    public async Task HasLogin_needs_both_halves()
    {
        var http = new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException());
        var onlyName = new MadokamiSource(http, new Settings(new() { [SettingKeys.MadokamiUsername] = "reader" }),
            NullLogger<MadokamiSource>.Instance, _staging);

        Assert.False(await onlyName.HasLoginAsync());
        Assert.True(await SourceFor(http).HasLoginAsync());
    }

    private sealed class Settings(Dictionary<string, string> values) : IAppSettings
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(values.TryGetValue(key, out var value) ? value : null);

        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }
}
