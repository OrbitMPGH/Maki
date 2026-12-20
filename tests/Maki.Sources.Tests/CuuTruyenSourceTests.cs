using Maki.Sources.CuuTruyen;
namespace Maki.Sources.Tests;
public class CuuTruyenSourceTests {
    private static CuuTruyenSource NewSource(Dictionary<string, string> responses) => new(new FakeHtmlFetcher(responses), new FakeHttpClientFactory([]));
    [Fact] public async Task SearchAsync_ParsesIdTitleAndRewrittenCover() {
        var source = NewSource(new() { ["/mangas/search"] = Fix("cuutruyen-search.json") });
        var results = await source.SearchAsync("one piece");
        NotEmpty(results);
        var first = results[0];
        Equal("2637", first.SourceSeriesId);
        Equal("One Piece", first.Title);
        Equal("https://cuutruyen.net/mangas/2637", first.Url);
        NotNull(first.CoverUrl);
        Contains("storage-bravo.cuutruyen.net", first.CoverUrl);
        DoesNotContain("lrclib.net", first.CoverUrl);
    }
    [Fact] public async Task SearchAsync_UnwrapsFlareSolverrPreResponse() {
        var direct = NewSource(new() { ["/mangas/search"] = Fix("cuutruyen-search.json") });
        var wrapped = NewSource(new() { ["/mangas/search"] = Fix("cuutruyen-search-pre.html") });
        var directResults = await direct.SearchAsync("one piece");
        var wrappedResults = await wrapped.SearchAsync("one piece");
        Equal(directResults.Count, wrappedResults.Count);
        Equal(directResults[0].SourceSeriesId, wrappedResults[0].SourceSeriesId);
        Equal(directResults[0].Title, wrappedResults[0].Title);
    }
    [Fact] public async Task GetSeriesAsync_ParsesDetailAndDefaultsToOngoing() {
        var source = NewSource(new() { ["/api/v2/mangas/2637"] = Fix("cuutruyen-manga.json") });
        var detail = await source.GetSeriesAsync("2637");
        Equal("2637", detail.SourceSeriesId);
        Equal("One Piece", detail.Title);
        Equal("https://cuutruyen.net/mangas/2637", detail.Url);
        Equal("Ongoing", detail.Status);
        NotNull(detail.CoverUrl);
        Contains("storage-bravo.cuutruyen.net", detail.CoverUrl);
        False(string.IsNullOrWhiteSpace(detail.Description));
        DoesNotContain("<", detail.Description);
    }
    [Fact] public async Task ListChaptersAsync_ParsesNumbersDatesLanguageAndNullSpecials() {
        var source = NewSource(new() { ["/chapters"] = Fix("cuutruyen-chapters.json") });
        var chapters = await source.ListChaptersAsync("2637");
        NotEmpty(chapters);
        All(chapters, c => Equal("vi", c.Language));
        All(chapters, c => Equal("cuutruyen", c.SourceName));
        var numbered = chapters.Where(c => c.Number is not null).ToList();
        NotEmpty(numbered);
        Equal(numbered.OrderBy(c => c.Number), numbered);
        var specials = chapters.Where(c => c.Number is null).ToList();
        Equal(["49547", "49728", "67033"], specials.Select(c => c.SourceChapterId).Order(StringComparer.Ordinal));
        All(specials, c => False(string.IsNullOrEmpty(c.Title)));
    }
    [Fact] public async Task ListChaptersAsync_ParsesReleaseDateWithOffset() {
        var source = NewSource(new() { ["/chapters"] = Fix("cuutruyen-chapters.json") });
        var chapters = await source.ListChaptersAsync("2637");
        var newest = chapters.MaxBy(c => c.Number);
        NotNull(newest);
        NotNull(newest!.ReleaseDate);
        Equal(new DateTime(2026, 4, 27, 12, 4, 16, DateTimeKind.Unspecified), newest.ReleaseDate!.Value, Secs(1));
    }
    [Fact] public async Task ListChaptersAsync_MissingDataThrowsInsteadOfEmpty() {
        const string body = """{ "status": "error" }""";
        var source = new CuuTruyenSource(Html(new() { ["/chapters"] = body }), new FakeHttpClientFactory([]));
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("2637"));
    }
    [Fact] public async Task ListChaptersAsync_ValidEmptyArrayReturnsEmpty() {
        const string body = """{ "data": [] }""";
        var source = new CuuTruyenSource(Html(new() { ["/chapters"] = body }), new FakeHttpClientFactory([]));
        Empty(await source.ListChaptersAsync("2637"));
    }
    [Fact] public async Task GetPagesAsync_UnscramblesDrmPagesAndKeepsDimensions() {
        var cuuTruyenSource = new CuuTruyenSource(Html(new() { ["/api/v2/chapters/87003"] = Fix("cuutruyen-pages.json") }), new FakeHttpClientFactory(new(), new() { ["scrambled-cd5f27f9fbd274785ae0c1477927e400"] = BinFix("cuutruyen-page.bin") }));
        var pages = await cuuTruyenSource.GetPagesAsync(new SourceChapter("cuutruyen", "2637", "87003", "1181", 1181, null, "Thần Và Quỷ", "vi", null));
        NotEmpty(pages.Pages);
        var first = pages.Pages[0];
        NotNull(first.Fetch);
        Equal("Referer", first.Headers!.Keys.Single());
        var source = Raster.Decode(BinFix("cuutruyen-page.bin"));
        var result = Raster.Decode(await first.Fetch!(default));
        Equal(2048, result.Width);
        Equal(1152, result.Height);
        AssertStripMoved(source, result, sourceY: 0, destinationY: 300, height: 150);
    }
    [Fact] public async Task GetPagesAsync_PageWithoutDrmDataStaysAUrlRequest() {
        const string body = """
            { "data": { "pages": [
                { "id": 1, "order": 0, "width": 100, "height": 100, "status": "processed",
                  "image_url": "https://storage-ct.lrclib.net/file/x.jpg" }
            ] } }
            """;
        var source = new CuuTruyenSource(Html(new() { ["/api/v2/chapters/1"] = body }), new FakeHttpClientFactory([]));
        var pages = await source.GetPagesAsync(new SourceChapter("cuutruyen", "2637", "1", "1", 1, null, null, "vi", null));
        var only = Single(pages.Pages);
        Null(only.Data);
        Null(only.Fetch);
        Equal("https://storage-bravo.cuutruyen.net/file/x.jpg", only.Url);
    }
    [Fact] public async Task GetPagesAsync_EmptyPagesThrowsChapterLocked() {
        const string body = """{ "data": { "pages": [] } }""";
        var source = new CuuTruyenSource(Html(new() { ["/api/v2/chapters/1"] = body }), new FakeHttpClientFactory([]));
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("cuutruyen", "2637", "1", "1", 1, null, null, "vi", null)));
    }
    [Fact] public async Task UnscrambleAsync_DecodesTheSampleDrmMap() {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM\nBxQCBgFIBgAJHwcAA0kOCQcUAgYB\n";
        var bytes = BinFix("cuutruyen-page.bin");
        var source = Raster.Decode(bytes);
        var unscrambled = await CuuTruyenSource.UnscrambleAsync(bytes, drmData);
        var result = Raster.Decode(unscrambled);
        Equal(2048, result.Width);
        Equal(1152, result.Height);
        AssertStripMoved(source, result, sourceY: 0, destinationY: 300, height: 150);
        AssertStripMoved(source, result, sourceY: 600, destinationY: 1050, height: 102);
        AssertRowsDiffer(source, result, sourceY: 0, destinationY: 0);
    }
    [Fact] public async Task UnscrambleAsync_ReencodesAJpegAtQuality90NotTheEncoderDefault() {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM" + "BxQCBgFIBgAJHwcAA0kOCQcUAgYB";
        var bytes = BinFix("cuutruyen-page.bin");
        var unscrambled = await CuuTruyenSource.UnscrambleAsync(bytes, drmData);
        var table = LuminanceQuantTable(unscrambled);
        Equal(3, table[0]);
        Equal(2, table[1]);
    }
    private static byte[] LuminanceQuantTable(byte[] jpeg) {
        for (var i = 2; i + 4 < jpeg.Length;) {
            if (jpeg[i] != 0xFF) throw new InvalidDataException($"No marker at {i}");
            var marker = jpeg[i + 1];
            var length = jpeg[i + 2] << 8 | jpeg[i + 3];
            if (marker == 0xDB) return jpeg[(i + 5)..(i + 5 + 64)];
            i += 2 + length;
        }
        throw new InvalidDataException("No DQT segment");
    }
    [Fact] public async Task UnscrambleAsync_keeps_a_lossless_webp_lossless() {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM" + "BxQCBgFIBgAJHwcAA0kOCQcUAgYB";
        var original = new Raster(32, 1152);
        for (var y = 0; y < original.Height; y++) {
            for (var x = 0; x < original.Width; x++) { original[x, y] = new Rgba((byte)(y % 251), (byte)(x * 7), (byte)(y / 5), 255); }
        }
        var unscrambled = await CuuTruyenSource.UnscrambleAsync(original.EncodeWebpLossless(), drmData);
        var result = Raster.Decode(unscrambled);
        True(CuuTruyenSource.IsLosslessWebp(unscrambled));
        Equal(original[3, 0], result[3, 300]);
    }
    [Fact] public async Task UnscrambleAsync_matches_managed_reference_for_jpeg_and_preserves_alpha_png() {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM" + "BxQCBgFIBgAJHwcAA0kOCQcUAgYB";
        (int Dy, int H)[] strips = [(300, 150), (900, 150), (450, 150), (0, 150), (1050, 102), (150, 150), (750, 150), (600, 150)];
        var jpegBytes = BinFix("cuutruyen-page.bin");
        var refSource = Raster.Decode(jpegBytes);
        var refDest = new Raster(refSource.Width, refSource.Height);
        var sy = 0;
        foreach (var (dy, h) in strips) { var height = Math.Min(h, Math.Min(refSource.Height - sy, refDest.Height - dy)); if (height > 0 && dy >= 0) refDest.CopyFrom(refSource, 0, sy, refSource.Width, height, 0, dy); sy += h; }
        var expectedJpeg = refDest.EncodeJpeg(90);
        Equal(expectedJpeg, await CuuTruyenSource.UnscrambleAsync(jpegBytes, drmData));
        var alphaSource = new Raster(32, 1152, bands: 4);
        for (var y = 0; y < alphaSource.Height; y++) {
            for (var x = 0; x < alphaSource.Width; x++) { alphaSource[x, y] = new Rgba((byte)(y % 251), (byte)(x * 7), (byte)(y / 5), (byte)((x + y) % 256)); }
        }
        var unscrambledPng = await CuuTruyenSource.UnscrambleAsync(alphaSource.EncodePng(), drmData);
        var decodedPng = Raster.Decode(unscrambledPng, bands: 4);
        Equal(alphaSource[5, 0], decodedPng[5, 300]);
        Equal(alphaSource[11, 600], decodedPng[11, 1050]);
    }
    private static void AssertStripMoved(Raster source, Raster result, int sourceY, int destinationY, int height) {
        var meanDiff = MeanAbsChannelDiff(source, result, sourceY, destinationY, height);
        True(meanDiff < 15, $"source rows [{sourceY},{sourceY + height}) should reappear at result rows [{destinationY},{destinationY + height}); mean channel diff was {meanDiff:F2}");
    }
    private static void AssertRowsDiffer(Raster source, Raster result, int sourceY, int destinationY, int height = 150) {
        var meanDiff = MeanAbsChannelDiff(source, result, sourceY, destinationY, height);
        True(meanDiff > 30, $"result rows [{destinationY},{destinationY + height}) should not just be the source's rows [{sourceY},{sourceY + height}) left in place; mean channel diff was only {meanDiff:F2}");
    }
    private static double MeanAbsChannelDiff(Raster a, Raster b, int aY, int bY, int height) {
        double total = 0;
        long samples = 0;
        for (var k = 0; k < height; k++) {
            for (var x = 0; x < a.Width; x += 4) { var pa = a[x, aY + k]; var pb = b[x, bY + k]; total += Math.Abs(pa.R - pb.R) + Math.Abs(pa.G - pb.G) + Math.Abs(pa.B - pb.B); samples++; }
        }
        return total / (samples * 3.0);
    }
    [Fact] public async Task UnscrambleAsync_RejectsAnUnknownDrmVersion() {
        var key = "3141592653589793"u8.ToArray();
        var plain = UTF8.GetBytes("#v9|0-10");
        var encoded = new byte[plain.Length];
        for (var i = 0; i < plain.Length; i++) { encoded[i] = (byte)(plain[i] ^ key[i % key.Length]); }
        var drmData = Convert.ToBase64String(encoded);
        var bytes = BinFix("cuutruyen-page.bin");
        await ThrowsAsync<InvalidDataException>(() => CuuTruyenSource.UnscrambleAsync(bytes, drmData));
    }
    [Fact]
    public async Task PreUnwrap_ThrowsOnHtmlWithNoPreElement() { const string body = "<html><body><div>Just a moment...</div></body></html>"; var ex = await ThrowsAsync<InvalidOperationException>(() => PreUnwrap.UnwrapAsync(body, "https://cuutruyen.net/api/v2/mangas/2637")); Contains("https://cuutruyen.net/api/v2/mangas/2637", ex.Message); }
}
[Collection(BaseUrlOverrideCollection.Name)]
public class CuuTruyenBaseUrlOverrideTests {
    [Fact] public async Task RewrittenCoverPassesCoverHostPolicyWithBaseUrlOverride() {
        using var _ = new BaseUrlOverride("MAKI_SOURCE_CUUTRUYEN_BASEURL", "https://cuutruyen.example");
        var source = new CuuTruyenSource(Html(new() { ["/mangas/search"] = Fix("cuutruyen-search.json") }), new FakeHttpClientFactory([]));
        var first = (await source.SearchAsync("one piece"))[0];
        Equal("https://cuutruyen.example/mangas/2637", first.Url);
        True(CoverHostPolicy.Allows(source, new Uri(first.CoverUrl!)));
    }
}
