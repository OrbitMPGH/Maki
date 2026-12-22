using System.IO.Compression;
using System.Net;
using System.Text;
using Maki.Core.Configuration;
using Maki.Core.Quality;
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

    [Theory]
    [InlineData("Dandadan 184 (2025) (Digital) (1r0n).cbz", true)]
    [InlineData("!chapters (web) [Viz]/Dandadan - c099 (web) [Viz].zip", true)]
    [InlineData("Dandadan - c008 (NA) [dig] [LuCaZ].zip", true)]
    [InlineData("Dandadan 231.1 (2026) (Digital) (Rillant).cbz", true)]
    [InlineData("Dandadan 184 (Rillant).cbz", false)]
    [InlineData("!scanlation/Dandadan - c001 (web) [A pair of 2+].zip", false)]
    [InlineData("Dandadan v11 (2024) (Digital) (1r0n).cbz", false)]
    [InlineData("Dandadan - c006-014x1 (v02) (cmp) (web) [Viz].zip", false)]
    [InlineData("Dandadan - c001-010 (web) [Viz].zip", false)]
    [InlineData("Dandadan One-shot (Digital).cbz", false)]
    public void Only_a_single_chapter_named_as_the_web_copy_is_a_web_release(string path, bool expected)
    {
        var source = SourceFor(new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException()));
        var id = $"Manga/D/DA/DAND/Dandadan/{path}";

        Assert.Equal(expected, source.IsWebRelease(id));
        Assert.Equal(expected ? QualityTier.Official : QualityTier.Aggregator, source.TierOf(id));
    }

    [Fact]
    public async Task A_web_release_wins_over_a_scanlation_of_the_same_chapter_wherever_it_lies()
    {
        static string Row(string path) =>
            $"<tr><td><a href=\"/{Uri.EscapeDataString(path).Replace("%2F", "/")}\">{path.Split('/')[^1]}</a></td><td>3M</td><td>2025-04-01 10:00</td></tr>";
        static string Table(params string[] rows) => $"<table id=\"index-table\"><tbody>{string.Concat(rows)}</tbody></table>";
        var web = $"{Series}/!chapters/Love Game 002 (web) [Viz].zip";
        var http = new ScriptedHttpClientFactory((request, _) => Html(
            request.RequestUri!.AbsolutePath.Contains("chapters", StringComparison.Ordinal)
                ? Table(Row($"{Series}/!chapters/Love Game 001 (web) [Viz].zip"), Row(web), Row($"{Series}/!chapters/Love Game 003 (Late).zip"),
                    Row($"{Series}/!chapters/Love Game v01 c004 (web) [Viz].zip"))
                : Table(
                    $"<tr><td><a href=\"/{Uri.EscapeDataString($"{Series}/!chapters").Replace("%2F", "/")}\">!chapters/</a></td><td>-</td><td>2025-04-01 10:00</td></tr>",
                    Row($"{Series}/Love Game 001 (Digital) (1r0n).cbz"), Row($"{Series}/Love Game 002 (Fans).cbz"),
                    Row($"{Series}/Love Game 003 (Fans).cbz"), Row($"{Series}/Love Game 004 (Fans).cbz"))));

        var chapters = await SourceFor(http).ListChaptersAsync(Series);

        Assert.Equal(
            [$"{Series}/Love Game 001 (Digital) (1r0n).cbz", web, $"{Series}/Love Game 003 (Fans).cbz",
                // Sync files "004" and "v01 c004" under one chapter.
                $"{Series}/!chapters/Love Game v01 c004 (web) [Viz].zip"],
            chapters.Select(c => c.SourceChapterId));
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
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), pages.ContentId);
        // The downloader takes each page's extension from its URL path.
        Assert.All(pages.Pages, p => Assert.EndsWith(".jpg", new Uri(p.Url).AbsolutePath));
        Assert.Equal(3, pages.Pages.Select(p => p.Url).Distinct().Count());
        Assert.Single(Directory.GetDirectories(_staging));
        pages.Dispose();
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    private static SourceChapter Volume1 =>
        new("madokami", Series, $"{Series}/Game v01 & more.cbz", "Game v01", null, 1, null, "en", null, WholeVolume: true);

    /// <summary>
    /// The site's reader: /login hands out a session cookie and redirects, and anything else without a
    /// live session redirects to /login.
    /// </summary>
    private sealed class Reader
    {
        public int Logins;
        public HashSet<string> Live { get; } = [];
        public string Files { get; set; } = """["p10.jpg","p2.PNG","credits.txt","p1.jpg"]""";
        public HttpStatusCode? LoginStatus { get; set; }
        public ScriptedHttpClientFactory Http { get; }

        public Reader() => Http = new ScriptedHttpClientFactory((request, _) => Answer(request));

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/login")
            {
                if (LoginStatus is { } refused)
                {
                    return new HttpResponseMessage(refused);
                }

                var id = $"s{++Logins}";
                Live.Add(id);
                var signedIn = Redirect("https://fixture.test/");
                signedIn.Headers.Add("Set-Cookie", $"laravel_session={id}; expires=Tue, 01-Jan-2030 00:00:00 GMT; path=/; httponly");
                return signedIn;
            }

            var cookie = request.Headers.TryGetValues("Cookie", out var sent) ? string.Join("; ", sent) : "";
            if (!Live.Any(id => cookie == $"laravel_session={id}"))
            {
                return Redirect("https://fixture.test/login");
            }

            return url.AbsolutePath == "/reader/image"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(url.Query) }
                : Html($"""<div id="reader" data-files="{WebUtility.HtmlEncode(Files)}"></div>""");
        }

        private static HttpResponseMessage Redirect(string to) =>
            new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };
    }

    [Fact]
    public async Task Preview_pages_come_from_the_reader_one_at_a_time()
    {
        var reader = new Reader();

        using var pages = await SourceFor(reader.Http).GetPreviewPagesAsync(Volume1);

        // Signed in once, listed once, and no image or archive fetched yet.
        Assert.Equal(2, reader.Http.Requests.Count);
        Assert.Equal("/login", new Uri(reader.Http.Requests[0]).AbsolutePath);
        Assert.EndsWith("/reader/%252FManga%252FA%252FAI%252FAISH%252FAishiteru%2520Game%2520wo%2520Owarasetai%252FGame%2520v01%2520%2526%2520more.cbz",
            new Uri(reader.Http.Requests[1]).AbsoluteUri);
        Assert.Equal([".jpg", ".png", ".jpg"], pages.Pages.Select(p => Path.GetExtension(new Uri(p.Url).AbsolutePath)));
        Assert.Equal(3, pages.Pages.Select(p => p.Url).Distinct().Count());
        // Unlike a staged page these hit the site, so they wait out its cooldown.
        Assert.All(pages.Pages, p => Assert.False(p.SkipCooldown));

        var query = Encoding.UTF8.GetString(await pages.Pages[1].Fetch!(CancellationToken.None));
        Assert.Equal($"?path={Uri.EscapeDataString("/" + Volume1.SourceChapterId)}&file=p2.PNG", query);
        Assert.Equal(3, reader.Http.Requests.Count);
        Assert.Equal(1, reader.Logins);
    }

    [Fact]
    public async Task Counting_pages_reads_only_the_reader_list()
    {
        var reader = new Reader();

        Assert.Equal(3, await SourceFor(reader.Http).CountPagesAsync(Volume1));
        Assert.Equal(2, reader.Http.Requests.Count);
    }

    [Fact]
    public async Task A_lapsed_reader_session_is_replaced_once()
    {
        var reader = new Reader();
        var source = SourceFor(reader.Http);
        using var pages = await source.GetPreviewPagesAsync(Volume1);
        reader.Live.Clear();

        await pages.Pages[0].Fetch!(CancellationToken.None);

        Assert.Equal(2, reader.Logins);
    }

    [Fact]
    public async Task A_reader_that_never_accepts_its_session_fails_instead_of_looping()
    {
        var http = new ScriptedHttpClientFactory((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://fixture.test/login") } };
            response.Headers.Add("Set-Cookie", "laravel_session=x; path=/");
            return response;
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => SourceFor(http).GetPreviewPagesAsync(Volume1));
        Assert.Equal(4, http.Requests.Count);
    }

    [Fact]
    public async Task A_changed_login_starts_its_own_reader_session()
    {
        var reader = new Reader();
        var login = new Dictionary<string, string>
        {
            [SettingKeys.MadokamiUsername] = "reader",
            [SettingKeys.MadokamiPassword] = "secret"
        };
        var source = new MadokamiSource(reader.Http, new Settings(login), NullLogger<MadokamiSource>.Instance, _staging);
        await source.CountPagesAsync(Volume1);

        login[SettingKeys.MadokamiPassword] = "changed";
        await source.CountPagesAsync(Volume1);

        Assert.Equal(2, reader.Logins);
    }

    [Fact]
    public async Task Page_names_are_read_off_the_reader_and_an_empty_list_is_told_from_a_broken_answer()
    {
        var reader = new Reader();
        var source = SourceFor(reader.Http);
        Assert.Equal(["p1.jpg", "p2.PNG", "p10.jpg"], await source.ReadPageNamesAsync(Volume1.SourceChapterId));

        reader.Files = """["notes.txt"]""";
        await Assert.ThrowsAsync<ReleaseUnreadableException>(() => source.ReadPageNamesAsync(Volume1.SourceChapterId));
        reader.Files = "not json";
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ReadPageNamesAsync(Volume1.SourceChapterId));
        await Assert.ThrowsAsync<ArgumentException>(() => source.ReadPageNamesAsync("Manga/../secret.cbz"));
    }

    [Theory]
    [InlineData("Dandadan v02 (2023) (Digital) (1r0n).cbz", 2, 2, "")]
    [InlineData("Title v01-03 (2022) (Digital) (1r0n).cbz", 1, 3, "")]
    [InlineData("Dandadan - c006-009x1 (v02) (cmp) (web) [Viz].zip", 2, 2, "6,7,8,9")]
    [InlineData("One Piece - c001-008 (v01) [Aosh+Various].rar", 1, 1, "1,2,3,4,5,6,7,8")]
    [InlineData("One Piece - Digital Colored Comics v008 (PZG, VLT).cbz", 8, 8, "")]
    [InlineData("Shadow Star - v04 [DH].zip", 4, 4, "")]
    [InlineData("Title c010-012.5 [Group].zip", null, null, "10,11,12,12.5")]
    [InlineData("Dandadan 184 (2025) (Digital) (1r0n).cbz", 0, 0, null)]
    [InlineData("Title v01 c004 [Group].zip", 0, 0, null)]
    [InlineData("Title - c019.1-019.3 [Group].zip", 0, 0, null)]
    [InlineData("Naruto Artbook.rar", 0, 0, null)]
    public void An_archive_of_several_chapters_is_a_release(string name, int? first, int? last, string? named)
    {
        var release = MadokamiSource.ToRelease(new MadokamiSource.ListedFile($"{Series}/{name}", name, null, 5));

        Assert.Equal(named is null, release is null);
        if (release is not null)
        {
            Assert.Equal((first, last), (release.VolumeStart, release.VolumeEnd));
            Assert.Equal(named, string.Join(',', release.NamedChapters.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }
    }

    [Fact]
    public async Task The_listing_keeps_every_archive_with_its_size_from_the_same_requests()
    {
        static string Row(string name, string size, string folder = "") =>
            $"<tr><td><a href=\"/{Uri.EscapeDataString($"{Series}/{folder}{name}").Replace("%2F", "/")}\">{name}</a></td><td>{size}</td><td>2025-04-01 10:00</td></tr>";
        var http = new ScriptedHttpClientFactory((request, _) => Html("<table id=\"index-table\"><tbody>" +
            (request.RequestUri!.AbsolutePath.Contains("old", StringComparison.Ordinal)
                ? Row("Title v01 [Other].zip", "1.5G", "!old/")
                : Row("!old/", "-") + Row("Title v01 (Digital) (1r0n).cbz", "204.5M") + Row("Title 010 (Fans).cbz", "3M")) +
            "</tbody></table>"));

        var listing = await SourceFor(http).ListWithReleasesAsync(Series);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(2, listing.Chapters.Count);
        Assert.True(listing.Releases!.Complete);
        Assert.Equal([($"{Series}/Title v01 (Digital) (1r0n).cbz", 214_433_792L), ($"{Series}/!old/Title v01 [Other].zip", 1_610_612_736L)],
            listing.Releases.Files.Select(f => (f.Path, f.SizeBytes!.Value)));

        var empty = await SourceFor(new ScriptedHttpClientFactory((_, _) => Html("<p>one moment</p>"))).ListWithReleasesAsync(Series);
        Assert.False(empty.Releases!.Complete);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task An_archive_the_reader_cannot_open_is_not_downloaded_instead(string files)
    {
        var reader = new Reader { Files = files };

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => SourceFor(reader.Http).GetPreviewPagesAsync(Volume1));
        Assert.All(reader.Http.Requests, r => Assert.DoesNotContain("/Manga/", new Uri(r).AbsolutePath));
    }

    [Fact]
    public async Task A_refused_reader_login_says_so()
    {
        var reader = new Reader { LoginStatus = HttpStatusCode.Unauthorized };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => SourceFor(reader.Http).CountPagesAsync(Volume1));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
    }

    [Theory]
    [InlineData("Dandadan - c006-014x1 (v02) (cmp) (web) [Viz].zip", null, 2, "Viz")]
    [InlineData("Dandadan - c001-005x1 (v01) [dig] [VIZ Media] [LuCaZ].zip", null, 1, "VIZ Media")]
    [InlineData("Dandadan - c008 (NA) [web] [VIZ Media] [LuCaZ].zip", 8, null, "VIZ Media")]
    [InlineData("Dandadan - c086 (v11) [dig] [LuCaZ].zip", 86, null, "LuCaZ")]
    [InlineData("Dandadan - c001-010 (v2) [Group].zip", 1, null, "Group")]
    [InlineData("Dandadan 184 (2025) (Digital) (1r0n).cbz", 184, null, "1r0n")]
    public void A_file_named_for_a_volumes_chapters_is_that_volume(string name, int? number, int? volume, string group)
    {
        var chapter = SourceFor(new ScriptedHttpClientFactory((_, _) => throw new InvalidOperationException()))
            .ToChapter(Series, new MadokamiSource.ListedFile($"{Series}/{name}", name, null));

        Assert.Equal((decimal?)number, chapter.Number);
        Assert.Equal(volume, chapter.Volume);
        Assert.Equal(volume is not null, chapter.IsVolumeEntry);
        Assert.Equal(group, chapter.Group);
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
        await Assert.ThrowsAsync<ArgumentException>(() => SourceFor(http).GetPreviewPagesAsync(chapter));
        await Assert.ThrowsAsync<ArgumentException>(() => SourceFor(http).CountPagesAsync(chapter));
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
