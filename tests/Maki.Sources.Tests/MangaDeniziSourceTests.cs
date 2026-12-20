using Maki.Sources.MangaDenizi; using Maki.Core.Images;
namespace Maki.Sources.Tests;
public class MangaDeniziSourceTests {
    private static MangaDeniziSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    private static MangaDeniziSource WithSeries() => SourceFor(new() { ["web/manga/solo-leveling"] = FakeHttpClientFactory.Fixture("mangadenizi-series.json") });
    [Fact] public async Task Search_maps_hits_to_series_results() {
        var source = SourceFor(new() { ["web/manga?"] = FakeHttpClientFactory.Fixture("mangadenizi-search.json") });
        var results = await source.SearchAsync("solo leveling"); Assert.Single(results); Assert.Equal("solo-leveling", results[0].SourceSeriesId); Assert.Equal("Solo Leveling", results[0].Title);
        Assert.Equal("https://mangadenizi.net/manga/solo-leveling", results[0].Url); Assert.Equal("https://mangadenizi.net/storage/manga/solo-leveling/cover/cover.webp", results[0].CoverUrl);
        Assert.False(string.IsNullOrEmpty(results[0].Description));
    }
    [Fact] public async Task GetSeries_reads_title_status_cover_and_description() {
        var detail = await WithSeries().GetSeriesAsync("solo-leveling"); Assert.Equal("Solo Leveling", detail.Title); Assert.Equal("completed", detail.Status); Assert.Equal("https://mangadenizi.net/manga/solo-leveling", detail.Url);
        Assert.Equal("https://mangadenizi.net/storage/manga/solo-leveling/cover/cover.webp", detail.CoverUrl); Assert.False(string.IsNullOrEmpty(detail.Description));
    }
    [Fact] public async Task ListChapters_normalizes_ascending_and_tags_turkish() {
        var chapters = await WithSeries().ListChaptersAsync("solo-leveling"); Assert.Equal(180, chapters.Count); Assert.Equal(0m, chapters[0].Number); Assert.Equal(179m, chapters[^1].Number);
        Assert.All(chapters, c => Assert.Equal("tr", c.Language)); Assert.All(chapters, c => Assert.Null(c.Volume)); Assert.DoesNotContain(chapters, c => c.Number is null);
    }
    [Fact] public async Task ListChapters_builds_chapter_ids_and_urls_for_GetPagesAsync() { var chapters = await WithSeries().ListChaptersAsync("solo-leveling"); var zero = chapters.Single(c => c.Number == 0m); Assert.Equal("solo-leveling/000", zero.SourceChapterId); Assert.Equal("https://mangadenizi.net/read/solo-leveling/000", zero.Url); }
    [Fact] public async Task ListChapters_falls_back_to_null_title_when_the_site_gives_none() { var chapters = await WithSeries().ListChaptersAsync("solo-leveling"); Assert.Null(chapters.Single(c => c.Number == 0m).Title); Assert.Equal("[SON]", chapters.Single(c => c.Number == 179m).Title); }
    [Fact] public async Task GetPages_descrambles_every_page_and_sets_the_referer() {
        var source = new MangaDeniziSource(new FakeHttpClientFactory(new() { ["reader/solo-leveling/000"] = FakeHttpClientFactory.Fixture("mangadenizi-pages.json") }, new() { ["reader-images/"] = FakeHttpClientFactory.BinaryFixture("mangadenizi-page1.bin") }));
        var chapter = new SourceChapter("mangadenizi", "solo-leveling", "solo-leveling/000", "0", 0m, null, null, "tr", null); var pages = await source.GetPagesAsync(chapter); Assert.Equal(9, pages.Pages.Count);
        Assert.All(pages.Pages, p => Assert.Equal("https://mangadenizi.net/", p.Headers!["Referer"])); var fetched = await Task.WhenAll(pages.Pages.Select(p => p.Fetch!(CancellationToken.None)));
        Assert.All(fetched, data => { Assert.NotEmpty(data); Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(data, 0, 4)); Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(data, 8, 4)); var decoded = ImageCodec.Identify(data); Assert.True(decoded.Width > 0 && decoded.Height > 0); });
    }
    [Fact] public async Task GetPages_hands_an_unscrambled_page_to_the_downloader_as_a_plain_url_without_fetching_it() {
        var factory = new FakeHttpClientFactory(new() { ["reader/solo-leveling/000"] = """{"pages":[{"image_url":"https://img.mangadenizi.net/a.webp","scramble":null},{"image_url":"https://img.mangadenizi.net/b.webp"}]}""" });
        var source = new MangaDeniziSource(factory); var chapter = new SourceChapter("mangadenizi", "solo-leveling", "solo-leveling/000", "0", 0m, null, null, "tr", null); var pages = await source.GetPagesAsync(chapter);
        Assert.All(pages.Pages, p => { Assert.Null(p.Data); Assert.Null(p.Fetch); Assert.Equal("https://mangadenizi.net/", p.Headers!["Referer"]); Assert.Equal(BrowserUserAgent.Value, p.Headers["User-Agent"]); });
        Assert.DoesNotContain(factory.Requests, r => r.Contains(".webp"));
    }
    [Theory] [InlineData("http://192.168.1.10/reader-images/p.webp")]
    [InlineData("http://127.0.0.1:8990/api/v1/series")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("file:///etc/passwd")]
    public async Task GetPages_refuses_an_image_url_on_a_non_public_address(string imageUrl) {
        var factory = new FakeHttpClientFactory(new() { ["reader/solo-leveling/000"] = $"{{\"pages\":[{{\"image_url\":\"{imageUrl}\"}}]}}" }, new() { ["reader-images/"] = FakeHttpClientFactory.BinaryFixture("mangadenizi-page1.bin") });
        var source = new MangaDeniziSource(factory); var chapter = new SourceChapter("mangadenizi", "solo-leveling", "solo-leveling/000", "0", 0m, null, null, "tr", null);
        await Assert.ThrowsAsync<BlockedDestinationException>(() => source.GetPagesAsync(chapter)); Assert.DoesNotContain(factory.Requests, r => r.StartsWith(imageUrl, StringComparison.OrdinalIgnoreCase));
    }
    [Fact] public async Task GetPages_throws_ChapterLocked_when_the_reader_has_no_pages() {
        var source = SourceFor(new() { ["reader/solo-leveling/999"] = "{\"pages\":[]}" });
        var chapter = new SourceChapter("mangadenizi", "solo-leveling", "solo-leveling/999", "999", 999m, null, null, "tr", null); await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }
    [Theory] [InlineData("{\"grid\":10,\"seed\":1}")]
    [InlineData("{\"method\":null,\"grid\":10,\"seed\":1}")]
    [InlineData("{\"method\":42,\"grid\":10,\"seed\":1}")]
    public async Task ProcessPage_throws_when_scramble_is_present_but_has_no_usable_method(string scrambleJson) {
        using var doc = JsonDocument.Parse($"{{\"image_url\":\"https://img.mangadenizi.net/page.webp\",\"scramble\":{scrambleJson}}}");
        var raw = new byte[] { 1, 2, 3 };
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => MangaDeniziSource.ProcessPageAsync(raw, doc.RootElement, "https://img.mangadenizi.net/page.webp", CancellationToken.None)); Assert.Contains("page.webp", ex.Message);
    }
    [Fact] public async Task GetPages_throws_when_a_middle_page_has_no_image_url() {
        var source = new MangaDeniziSource(new FakeHttpClientFactory(new() {
                ["reader/solo-leveling/000"] = """
                    { "pages": [
                        { "image_url": "https://img.mangadenizi.net/reader-images/solo-leveling/000/001.webp" },
                        { "image_url": null },
                        { "image_url": "https://img.mangadenizi.net/reader-images/solo-leveling/000/003.webp" }
                    ] }
                    """
            },
            new() { ["reader-images/"] = FakeHttpClientFactory.BinaryFixture("mangadenizi-page1.bin") }));
        var chapter = new SourceChapter("mangadenizi", "solo-leveling", "solo-leveling/000", "0", 0m, null, null, "tr", null); await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(chapter));
    }
    [Theory] [InlineData(0)]
    [InlineData(17)]
    public async Task ProcessPage_throws_when_grid_is_out_of_range(int grid) {
        using var doc = JsonDocument.Parse("{\"image_url\":\"https://img.mangadenizi.net/page.webp\",\"scramble\":{\"method\":\"tiled-v1\",\"grid\":" + grid + ",\"seed\":1}}");
        var raw = new byte[] { 1, 2, 3 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => MangaDeniziSource.ProcessPageAsync(raw, doc.RootElement, "https://img.mangadenizi.net/page.webp", CancellationToken.None));
    }
    [Fact] public async Task GetPages_throws_InvalidOperation_on_an_unexpected_reader_shape() {
        var source = SourceFor(new() { ["reader/solo-leveling/000"] = "{\"unexpected\":true}" });
        var chapter = new SourceChapter("mangadenizi", "solo-leveling", "solo-leveling/000", "0", 0m, null, null, "tr", null); var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(chapter));
        Assert.Contains("reader/solo-leveling/000", ex.Message);
    }
    [Theory] [InlineData("https://mangadenizi.net/manga/solo-leveling", "solo-leveling")]
    [InlineData("https://mangadenizi.net/manga/solo-leveling/", "solo-leveling")]
    [InlineData("https://mangadenizi.net/read/solo-leveling/000", null)]
    [InlineData("https://mangadenizi.net/api/v1/web/manga/solo-leveling", null)]
    [InlineData("https://example.com/manga/solo-leveling", null)]
    public void ResolveSeriesIdFromUrl_accepts_series_pages_only(string url, string? expected) { ISource source = SourceFor(new()); Assert.Equal(expected, source.ResolveSeriesIdFromUrl(new Uri(url))); }
}
public class MangaDeniziDescramblerTests {
    private const uint Ta = 2463534242;
    private const uint Vo = 2654435769;
    private const uint Bo = 2246822507;
    private static Raster CoordinateImage(int width, int height) {
        var image = new Raster(width, height, bands: 3);
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width; x++) { image[x, y] = new Rgba((byte)(x % 256), (byte)(y % 256), (byte)((x / 256 * 16) + (y / 256))); }
        }
        return image;
    }
    private static uint Next(ref uint state) { state ^= state << 13; state ^= state >> 17; state ^= state << 5; return state; }
    private static int[] Shuffle(int n, uint seed) {
        var count = Math.Max(1, n); var order = new int[count];
        for (var i = 0; i < count; i++) { order[i] = i; }
        var state = seed == 0 ? Ta : seed;
        for (var k = count - 1; k >= 1; k--) { var i = (int)(Next(ref state) % (uint)(k + 1)); (order[k], order[i]) = (order[i], order[k]); }
        return order;
    }
    private static (int Offset, int Length)[] Slices(int total, int pieces) {
        var r = Math.Max(1, Math.Min(pieces, total)); var result = new (int, int)[r];
        for (var i = 0; i < r; i++) { var offset = i * total / r; var length = Math.Max(1, (i + 1) * total / r - offset); result[i] = (offset, length); }
        return result;
    }
    private static (int Offset, int Length)[] MapSlices((int Offset, int Length)[] slices, int[] order) {
        var result = new (int, int)[order.Length]; var t = 0;
        for (var i = 0; i < order.Length; i++) { var length = slices[order[i]].Length; result[i] = (t, length); t += length; }
        return result;
    }
    private static Raster Scramble(Raster original, int grid, uint seed) => Remap(original, grid, seed, scramble: true);
    private static Raster ReferenceDescramble(Raster scrambled, int grid, uint seed) => Remap(scrambled, grid, seed, scramble: false);
    private static Raster Remap(Raster source, int grid, uint seed, bool scramble) {
        var width = source.Width; var height = source.Height; var l = Math.Max(1, Math.Min(grid, Math.Min(width, height))); var u = Slices(width, l); var c = Slices(height, l); var m = Shuffle(l, seed ^ Bo); var f = Shuffle(l, seed ^ Vo);
        var p = MapSlices(u, m); var g = MapSlices(c, f); var result = new Raster(width, height, bands: 3);
        for (var row = 0; row < l; row++) {
            for (var col = 0; col < l; col++) {
                for (var y = 0; y < g[row].Length; y++) {
                    for (var x = 0; x < p[col].Length; x++) {
                        var (sx, sy) = (p[col].Offset + x, g[row].Offset + y); var (ox, oy) = (u[m[col]].Offset + x, c[f[row]].Offset + y);
                        if (scramble) { result[sx, sy] = source[ox, oy]; }
                        else { result[ox, oy] = source[sx, sy]; }
                    }
                }
            }
        }
        return result;
    }
    private static Raster Descramble(Raster source, int grid, uint seed) {
        using var native = NativeRaster.Allocate(source.Width, source.Height, source.Bands);
        source.Pixels.CopyTo(native.WritableSpan);
        using var descrambled = MangaDeniziDescrambler.Descramble(native, grid, seed);
        var result = new Raster(descrambled.Width, descrambled.Height, bands: descrambled.Bands); descrambled.Span.CopyTo(result.Pixels); return result;
    }
    private static void AssertPixelsEqual(Raster expected, Raster actual) {
        Assert.Equal(expected.Width, actual.Width); Assert.Equal(expected.Height, actual.Height);
        for (var y = 0; y < expected.Height; y++) {
            for (var x = 0; x < expected.Width; x++) {
                Assert.True(expected[x, y] == actual[x, y], $"Pixel mismatch at ({x}, {y})");
            }
        }
    }
    [Theory] [InlineData(1100, 1463, 10, 316064641u)]
    [InlineData(97, 61, 10, 42u)]
    [InlineData(3, 3, 10, 7u)]
    [InlineData(50, 50, 1, 0u)]
    public void Descramble_reverses_the_synthetic_scramble(int width, int height, int grid, uint seed) { var original = CoordinateImage(width, height); var scrambled = Scramble(original, grid, seed); var descrambled = Descramble(scrambled, grid, seed); AssertPixelsEqual(original, descrambled); }
    [Theory] [InlineData(0)]
    public void Descramble_throws_for_a_non_positive_grid(int grid) { var image = CoordinateImage(10, 10); Assert.Throws<ArgumentOutOfRangeException>(() => Descramble(image, grid, 1u)); }
    [Fact] public void Descramble_of_the_recorded_page_matches_the_verified_output() {
        var raw = FakeHttpClientFactory.BinaryFixture("mangadenizi-page1.bin"); var scrambled = Raster.Decode(raw, bands: 3);
        var expected = Raster.Decode(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mangadenizi-page1-expected.jpg")), bands: 3); var descrambled = Descramble(scrambled, 10, 316064641u);
        var matches = MeanAbsoluteDifference(expected, descrambled);
        Assert.True(matches < 8.0, $"Descrambled output differs from the known-good fixture by {matches}");
        var scrambledDiff = MeanAbsoluteDifference(expected, scrambled);
        Assert.True(scrambledDiff > 30.0, $"Scrambled input unexpectedly close to the expected output ({scrambledDiff})");
        var wrongSeed = Descramble(scrambled, 10, 316064642u); var wrongSeedDiff = MeanAbsoluteDifference(expected, wrongSeed);
        Assert.True(wrongSeedDiff > 30.0, $"Wrong seed unexpectedly close to the expected output ({wrongSeedDiff})");
    }
    [Fact] public async Task Native_descramble_and_process_page_match_managed_reference_byte_for_byte() {
        var raw = FakeHttpClientFactory.BinaryFixture("mangadenizi-page1.bin"); var managedSource = Raster.Decode(raw, bands: 3); var managedDescrambled = ReferenceDescramble(managedSource, 10, 316064641u);
        var expectedWebp = managedDescrambled.EncodeWebp(90);
        using var nativeSource = Raster.DecodeNative(raw);
        using var nativeDescrambled = MangaDeniziDescrambler.Descramble(nativeSource, 10, 316064641u);
        Assert.True(managedDescrambled.Pixels.AsSpan().SequenceEqual(nativeDescrambled.Span));
        using var doc = JsonDocument.Parse("""{"image_url":"https://img.mangadenizi.net/p.webp","scramble":{"method":"tiled-v1","grid":10,"seed":316064641}}""");
        var actualWebp = await MangaDeniziSource.ProcessPageAsync(raw, doc.RootElement, "https://img.mangadenizi.net/p.webp", CancellationToken.None); Assert.Equal(expectedWebp, actualWebp);
    }
    private static double MeanAbsoluteDifference(Raster a, Raster b) {
        Assert.Equal(a.Width, b.Width); Assert.Equal(a.Height, b.Height); long total = 0;
        for (var y = 0; y < a.Height; y++) {
            for (var x = 0; x < a.Width; x++) { var pa = a[x, y]; var pb = b[x, y]; total += Math.Abs(pa.R - pb.R); total += Math.Abs(pa.G - pb.G); total += Math.Abs(pa.B - pb.B); }
        }
        return (double)total / (a.Width * a.Height * 3);
    }
}
