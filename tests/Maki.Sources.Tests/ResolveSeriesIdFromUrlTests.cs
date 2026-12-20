using Maki.Sources.Atsumaru;
using Maki.Sources.MangaDex;
using Maki.Sources.MangaFire;
using Maki.Sources.Mangakakalot;
using Maki.Sources.MangaPill;
using Maki.Sources.FlameComics;
using Maki.Sources.GigaViewer;
using Maki.Sources.WeebCentral;
using Maki.Sources.Webtoons;
using Maki.Sources.Toonily;
using Maki.Sources.TopManhua;
using Maki.Sources.MangaLib;
using Maki.Sources.Dynasty;
using Maki.Sources.AnimeSama;
using Maki.Sources.ManhwaWeb;
using Maki.Sources.Olympus;
using Maki.Sources.Shinigami;
using Maki.Sources.Manhwa18Net;
using Maki.Sources.CuuTruyen;
using Maki.Sources.MangaWorld;
using Maki.Sources.MangaTube;
using Maki.Sources.ComicWalker;
using Maki.Sources.Rawkuma;
using Maki.Sources.TeamX;

namespace Maki.Sources.Tests;

public class ResolveSeriesIdFromUrlTests
{
    private static readonly FakeHttpClientFactory Factory = new([]);
    private static readonly FakeHtmlFetcher Fetcher = new([]);

    private static readonly Dictionary<string, ISource> Sources = new()
    {
        ["mangadex"] = new MangaDexSource(Factory),
        ["atsumaru"] = new AtsumaruSource(Factory),
        ["mangapill"] = new MangaPillSource(Factory),
        ["weebcentral"] = new WeebCentralSource(Fetcher),
        ["flamecomics"] = new FlameComicsSource(Fetcher),
        ["webtoons"] = new WebtoonsSource(Factory),
        ["mangafire"] = new MangaFireSource(null!),
        ["mangakakalot"] = new MangakakalotSource(Fetcher),
        ["gigaviewer"] = new ShonenJumpPlusSource(Factory),
        ["toonily"] = new ToonilySource(Fetcher),
        ["mangalib"] = new MangaLibSource(Factory),
        ["dynasty"] = new DynastySource(Factory),
        ["animesama"] = new AnimeSamaSource(Fetcher),
        ["manhwaweb"] = new ManhwaWebSource(Factory),
        ["shinigami"] = new ShinigamiSource(Factory),
        ["manhwa18net"] = new Manhwa18NetSource(Fetcher),
        ["cuutruyen"] = new CuuTruyenSource(Fetcher, Factory),
        ["mangaworld"] = new MangaWorldSource(Fetcher),
        ["naver"] = new Maki.Sources.NaverWebtoon.NaverWebtoonSource(Factory),
        ["manhuagui"] = new Manhuagui.ManhuaguiSource(Factory),
        ["mangatube"] = new MangaTubeSource(Factory),
        ["mangadenizi"] = new Maki.Sources.MangaDenizi.MangaDeniziSource(Factory),
        ["taiyo"] = new Maki.Sources.Taiyo.TaiyoSource(Factory),
        ["comicwalker"] = new ComicWalkerSource(Factory),
        ["rawkuma"] = new RawkumaSource(Fetcher),
        ["teamx"] = new TeamXSource(Fetcher),
        ["topmanhua"] = new TopManhuaSource(null!, null!),
    };

    public static TheoryData<string, string, string?> Cases()
    {
        var d = new TheoryData<string, string, string?>();
        void Add(string src, string host, params (string Path, string? Expected)[] rows)
        {
            foreach (var (path, expected) in rows)
            {
                var url = path.StartsWith("https://", Ordinal) ? path : $"https://{host}{path}";
                d.Add(src, url, expected);
            }
        }

        const string ex = "https://example.com";
        const string mdId = "a1b2c3d4-e5f6-4a1b-8c2d-0123456789ab";
        Add("mangadex", "mangadex.org",
            ($"/title/{mdId}", mdId),
            ($"/title/{mdId}/some-slug", mdId),
            ($"https://www.mangadex.org/title/{mdId}", mdId),
            ("/title/not-a-uuid", null),
            ($"/chapter/{mdId}", null),
            ($"{ex}/title/{mdId}", null));

        Add("atsumaru", "atsu.moe",
            ("/manga/94bKW", "94bKW"),
            ("/manga/94bKW/", "94bKW"),
            ("/manga/94bKW/gallery", "94bKW"),
            ("/read/94bKW/l4Sdzg4h", "94bKW"),
            ("/explore", null),
            ($"{ex}/manga/94bKW", null));

        Add("mangapill", "mangapill.com",
            ("/manga/1/berserk", "1/berserk"),
            ("/manga/1/berserk/", "1/berserk"),
            ("/chapters/1-10001000/berserk-chapter-1", null),
            ("https://mangafire.to/manga/1/berserk", null));

        const string wcId = "01J76XYCT4JVR13RN6NT1480MD/Berserk";
        Add("weebcentral", "weebcentral.com",
            ($"/series/{wcId}", wcId),
            ("/chapters/01J76XYFKV2Q4NBZKJ0YD3TSJP", null));

        Add("flamecomics", "flamecomics.xyz",
            ("/series/2", "2"),
            ("/series/2/", "2"),
            ("/series/2/364db6fd6bef182e", "2"),
            ("/novels/8", null),
            ("/browse", null),
            ($"{ex}/series/2", null));

        const string tog = "fantasy/tower-of-god";
        Add("webtoons", "www.webtoons.com",
            ($"/en/{tog}/list?title_no=95", $"{tog}/95"),
            ($"https://webtoons.com/en/{tog}/list?title_no=95", $"{tog}/95"),
            ("/en/canvas/some-title/list?title_no=726081", "canvas/some-title/726081"),
            ($"/en/{tog}/season-1-ep-0/viewer?title_no=95&episode_no=1", $"{tog}/95"),
            ("/en/genres", null),
            ("/es/fantasia/torre-de-dios/list?title_no=1461", "es/fantasia/torre-de-dios/1461"),
            ($"/es/{tog}/list?title_no=1718", $"es/{tog}/1718"),
            ($"/es/{tog}/t-1-ep-000/viewer?title_no=1718&episode_no=1", $"es/{tog}/1718"),
            ($"/zh-hant/{tog}/list?title_no=160", $"zh-hant/{tog}/160"),
            ("/th/canvas/sky-tower-moon-tower-the-aureum-path/list?title_no=155834", "th/canvas/sky-tower-moon-tower-the-aureum-path/155834"),
            ($"/ja/{tog}/list?title_no=95", null),
            ($"/ko/{tog}/list?title_no=95", null),
            ($"{ex}/en/{tog}/list?title_no=95", null),
            ($"{ex}/es/{tog}/list?title_no=1718", null));

        const string mfId = "7wypj-konna-no-unmei-janai-kara-kanchigai-shinaidee";
        Add("mangafire", "mangafire.to",
            ($"/title/{mfId}", mfId),
            ("/title/7wypj-some-slug/extra", "7wypj-some-slug"),
            ("/home", null));

        Add("mangakakalot", "www.mangakakalot.gg",
            ("/manga/tower-of-god", "tower-of-god"),
            ("https://mangakakalot.gg/manga/tower-of-god/", "tower-of-god"),
            ("/manga/tower-of-god/chapter-652", "tower-of-god"),
            ("/genre/action", null),
            ($"{ex}/manga/tower-of-god", null));

        const string gvId = "10834108156648240735";
        Add("gigaviewer", "shonenjumpplus.com",
            ($"/episode/{gvId}", gvId),
            ($"/episode/{gvId}/", gvId),
            ("/volume/4856001361007452473", null),
            ("/series", null),
            ("/search?q=x", null),
            ("/episode/not-a-number", null),
            ("https://www.sunday-webry.com/episode/3269754496548997914", null),
            ($"https://comic-days.com/episode/{gvId}", null));

        const string tnId = "secret-class-38c3e37a";
        Add("toonily", "toonily.com",
            ($"/serie/{tnId}/", tnId),
            ($"/serie/{tnId}", tnId),
            ($"/webtoon/{tnId}/", tnId),
            ($"/serie/{tnId}/chapter-242/", null),
            ("/search/secret-class", null),
            ($"{ex}/serie/{tnId}/", null));

        const string mlId = "206--one-piece";
        Add("mangalib", "mangalib.me",
            ($"/ru/manga/{mlId}", mlId),
            ($"/ru/manga/{mlId}/", mlId),
            ($"https://www.mangalib.me/ru/manga/{mlId}", mlId),
            ("/ru/manga/one-piece", null),
            ($"/ru/{mlId}/read/v108/c1194", null),
            ($"/{mlId}", null),
            ($"https://hentailib.me/ru/manga/{mlId}", null));

        Add("dynasty", "dynasty-scans.com",
            ("/series/citrus", "citrus"),
            ("/series/citrus.json", "citrus"),
            ("/series/citrus_1", "citrus_1"),
            ("/chapters/citrus_ch01", null),
            ("/doujins/some-doujin", null),
            ("/anthologies/some-anthology", null),
            ("/authors/saburouta", null),
            ($"{ex}/series/citrus", null));

        Add("animesama", "anime-sama.to",
            ("/catalogue/one-piece/", "one-piece"),
            ("/catalogue/one-piece", "one-piece"),
            ("/catalogue/one-piece/scan_noir-et-blanc/vf/", "one-piece/scan_noir-et-blanc/vf"),
            ("https://www.anime-sama.to/catalogue/one-piece/scan/vf/", "one-piece/scan/vf"),
            ("/catalogue/one-piece/saison1/vostfr/", null),
            ("/catalogue/", null),
            ("/s2/scans/One%20Piece/1194/1.jpg", null),
            ($"{ex}/catalogue/one-piece/", null));

        const string mwId = "solo-leveling-ragnarok_1783909089054";
        Add("manhwaweb", "manhwaweb.com",
            ($"/manhwa/{mwId}", mwId),
            ($"https://www.manhwaweb.com/manhwa/{mwId}", mwId),
            ($"/manhwa/{mwId}/", mwId),
            ($"/leer/{mwId}-1_01", null),
            ($"https://manhwawebbackend-production.up.railway.app/manhwa/{mwId}", null),
            ($"{ex}/manhwa/{mwId}", null));

        const string shId = "5c612573-fe38-42df-8618-dc3de1c9d04a";
        Add("shinigami", "11.shinigami.asia",
            ($"/series/{shId}", shId),
            ($"https://12.shinigami.asia/series/{shId}/", shId),
            ($"https://shinigami.asia/series/{shId}", shId),
            ($"/chapter/{shId}", null),
            ($"https://api.shngm.io/v1/manga/detail/{shId}", null),
            ($"https://shinigami.example/series/{shId}", null),
            ("/series/not-a-guid", null));

        Add("manhwa18net", "manhwa18.net",
            ("/manga/secret-class", "secret-class"),
            ("/manga/secret-class/", "secret-class"),
            ("/manga/secret-class/chapter-318", null),
            ("/tim-kiem?q=secret+class", null),
            ("https://manhwa18.com/manga/secret-class", null),
            ($"{ex}/manga/secret-class", null));

        Add("cuutruyen", "cuutruyen.net",
            ("/mangas/2637", "2637"),
            ("/mangas/2637/", "2637"),
            ("/mangas/2637/chapters/87003", null),
            ("/mangas/not-a-number", null),
            ("/", null),
            ($"{ex}/mangas/2637", null),
            ("/archive/mangas/2637", null));

        Add("mangaworld", "www.mangaworld.mx",
            ("/manga/1708/one-piece", "1708/one-piece"),
            ("/manga/1708/one-piece/", "1708/one-piece"),
            ("https://mangaworld.mx/manga/1708/one-piece", "1708/one-piece"),
            ("/manga/1708", null),
            ("/manga/1708/one-piece/read/6ab6b1f9c1f8362c329080c7", null),
            ("/archive?keyword=one+piece", null),
            ($"{ex}/manga/1708/one-piece", null));

        Add("naver", "comic.naver.com",
            ("/webtoon/list?titleId=769209", "769209"),
            ("https://m.comic.naver.com/webtoon/list?titleId=769209", "769209"),
            ("/webtoon/list?titleId=769209&tab=wed", "769209"),
            ("/webtoon/detail?titleId=769209&no=182", null),
            ("/bestChallenge/list?titleId=769209", null),
            ("/challenge/list?titleId=769209", null),
            ($"https://www.webtoons.com/en/{tog}/list?title_no=95", null));

        Add("manhuagui", "www.manhuagui.com",
            ("/comic/1128/", "1128"),
            ("/comic/1128", "1128"),
            ("https://tw.manhuagui.com/comic/1128", "1128"),
            ("https://mhgui.com/comic/1128/", "1128"),
            ("/comic/1128/909042.html", null),
            ("/s/%E6%B5%B7%E8%B4%BC%E7%8E%8B_p1.html", null),
            ($"{ex}/comic/1128/", null));

        Add("mangatube", "manga-tube.me",
            ("/series/one_piece", "one_piece"),
            ("/series/one_piece/", "one_piece"),
            ("/series/one_piece/read/19830/1", null),
            ("/api/manga/one_piece", null),
            ($"{ex}/series/one_piece", null));

        Add("mangadenizi", "mangadenizi.net",
            ("/manga/solo-leveling", "solo-leveling"),
            ("/manga/solo-leveling/", "solo-leveling"),
            ("/read/solo-leveling/000", null),
            ("/api/v1/web/manga/solo-leveling", null),
            ($"{ex}/manga/solo-leveling", null));

        const string tyId = "3cec0768-c247-468c-97fe-76e9a556d6ee";
        Add("taiyo", "taiyo.moe",
            ($"/media/{tyId}", tyId),
            ($"/media/{tyId}/", tyId),
            ("/media/one-piece", null),
            ("/chapter/a28e4286-b9b8-42b1-8264-76506e0c4349/1", null),
            ($"https://cdn.taiyo.moe/medias/{tyId}", null),
            ($"{ex}/media/{tyId}", null));

        const string cwId = "KC_002386_S";
        Add("comicwalker", "comic-walker.com",
            ($"/detail/{cwId}", cwId),
            ($"/detail/{cwId}/", cwId),
            ($"/detail/{cwId}/episodes/KC_0023860007600021_E", null),
            ("/contents/detail/KDCW_00002386010000_00", null),
            ($"{ex}/detail/{cwId}", null));

        Add("rawkuma", "rawkuma.net",
            ("/manga/one-piece/", "one-piece"),
            ("/manga/one-piece", "one-piece"),
            ("/manga/one-piece/chapter-1193.407873/", null),
            ("/library/", null),
            ("https://rawkuma.com/manga/one-piece/", null),
            ($"{ex}/manga/one-piece/", null));

        Add("teamx", "olympustaff.com",
            ("/series/SL", "SL"),
            ("/series/SL/", "SL"),
            ("/series/solo-leveling-ragnarok", "solo-leveling-ragnarok"),
            ("/series/sl", "sl"),
            ("/series/SL/200", null),
            ("/series?type=manhwa", null),
            ("/search?keyword=solo", null),
            ($"{ex}/series/SL", null));

        Add("topmanhua", "www.topmanhua.fan",
            ("/manhua/one-piece", "one-piece"),
            ("/manhua/one-piece/", "one-piece"),
            ("/manhua/one-piece/chapter-1", null),
            ("/?s=one+piece", null),
            ($"{ex}/manhua/one-piece", null));

        return d;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Resolves_url(string source, string url, string? expected) =>
        Equal(expected, Sources[source].ResolveSeriesIdFromUrl(new Uri(url)));

    private const string OlympusSeriesUrl = "https://olympusxyz.com/series/comic-10-05-2025-nivel-solo5324";

    [Fact]
    public async Task Olympus_sync_call_never_fetches_and_resolves_once_the_catalog_is_loaded()
    {
        var fetcher = Html(new() { ["api/series/list"] = Fix("olympus-list.json") });
        ISource source = new OlympusSource(fetcher);
        var seriesUrl = new Uri(OlympusSeriesUrl);
        Null(source.ResolveSeriesIdFromUrl(seriesUrl));
        Empty(fetcher.Requested);
        await source.ResolveSeriesIdFromUrlAsync(seriesUrl);
        Equal("10", source.ResolveSeriesIdFromUrl(seriesUrl));
        Null(source.ResolveSeriesIdFromUrl(new Uri("https://olympusxyz.com/capitulo/114575/comic-10-05-2025-nivel-solo5324")));
        Null(source.ResolveSeriesIdFromUrl(new Uri("https://example.com/series/comic-10-05-2025-nivel-solo5324")));
        Equal(1, fetcher.Requested.Count(u => u.Contains("api/series/list")));
    }

    [Fact]
    public async Task Olympus_async_call_resolves_on_a_cold_catalog()
    {
        var fetcher = Html(new() { ["api/series/list"] = Fix("olympus-list.json") });
        ISource source = new OlympusSource(fetcher);
        Equal("10", await source.ResolveSeriesIdFromUrlAsync(new Uri(OlympusSeriesUrl)));
        Equal(1, fetcher.Requested.Count(u => u.Contains("api/series/list")));
        Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://olympusxyz.com/capitulo/114575/comic-10-05-2025-nivel-solo5324")));
        Equal(1, fetcher.Requested.Count(u => u.Contains("api/series/list")));
    }

    [Fact]
    public async Task Olympus_async_miss_refreshes_the_catalog_at_most_once_a_minute()
    {
        var fixtures = new Dictionary<string, string> { ["api/series/list"] = Fix("olympus-list.json") };
        var fetcher = new FakeHtmlFetcher(fixtures);
        var clock = new ManualClock(UtcOff(2026, 1, 1));
        ISource source = new OlympusSource(fetcher, time: clock);
        var rotatedUrl = new Uri("https://olympusxyz.com/series/comic-11-05-2025-nivel-solo9999");
        Null(await source.ResolveSeriesIdFromUrlAsync(rotatedUrl));
        Null(await source.ResolveSeriesIdFromUrlAsync(rotatedUrl));
        Equal(1, fetcher.Requested.Count(u => u.Contains("api/series/list")));
        fixtures["api/series/list"] = Fix("olympus-list.json").Replace("10-05-2025-nivel-solo5324", "11-05-2025-nivel-solo9999");
        clock.Now += Secs(30);
        Null(await source.ResolveSeriesIdFromUrlAsync(rotatedUrl));
        Equal(1, fetcher.Requested.Count(u => u.Contains("api/series/list")));
        clock.Now += Secs(31);
        Equal("10", await source.ResolveSeriesIdFromUrlAsync(rotatedUrl));
        Equal(2, fetcher.Requested.Count(u => u.Contains("api/series/list")));
    }

    [Fact]
    public async Task Olympus_resolves_null_when_the_catalog_fetch_fails()
    {
        ISource source = new OlympusSource(new FakeHtmlFetcher(new()));
        Null(await source.ResolveSeriesIdFromUrlAsync(new Uri(OlympusSeriesUrl)));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
