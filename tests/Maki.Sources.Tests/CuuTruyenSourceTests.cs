using Maki.Core.Sources;
using Maki.Sources.Common;
using Maki.Sources.CuuTruyen;
using Maki.Core.Images;

namespace Maki.Sources.Tests;

public class CuuTruyenSourceTests
{
    private static CuuTruyenSource NewSource(Dictionary<string, string> responses) =>
        new(new FakeHtmlFetcher(responses), new FakeHttpClientFactory([]));

    [Fact]
    public async Task SearchAsync_ParsesIdTitleAndRewrittenCover()
    {
        var source = NewSource(new()
        {
            ["/mangas/search"] = FakeHttpClientFactory.Fixture("cuutruyen-search.json")
        });

        var results = await source.SearchAsync("one piece");

        Assert.NotEmpty(results);
        var first = results[0];
        Assert.Equal("2637", first.SourceSeriesId);
        Assert.Equal("One Piece", first.Title);
        Assert.Equal("https://cuutruyen.net/mangas/2637", first.Url);
        Assert.NotNull(first.CoverUrl);
        Assert.Contains("storage-bravo.cuutruyen.net", first.CoverUrl);
        Assert.DoesNotContain("lrclib.net", first.CoverUrl);
    }

    [Fact]
    public async Task SearchAsync_UnwrapsFlareSolverrPreResponse()
    {
        var direct = NewSource(new()
        {
            ["/mangas/search"] = FakeHttpClientFactory.Fixture("cuutruyen-search.json")
        });
        var wrapped = NewSource(new()
        {
            ["/mangas/search"] = FakeHttpClientFactory.Fixture("cuutruyen-search-pre.html")
        });

        var directResults = await direct.SearchAsync("one piece");
        var wrappedResults = await wrapped.SearchAsync("one piece");

        Assert.Equal(directResults.Count, wrappedResults.Count);
        Assert.Equal(directResults[0].SourceSeriesId, wrappedResults[0].SourceSeriesId);
        Assert.Equal(directResults[0].Title, wrappedResults[0].Title);
    }

    [Fact]
    public async Task GetSeriesAsync_ParsesDetailAndDefaultsToOngoing()
    {
        var source = NewSource(new()
        {
            ["/api/v2/mangas/2637"] = FakeHttpClientFactory.Fixture("cuutruyen-manga.json")
        });

        var detail = await source.GetSeriesAsync("2637");

        Assert.Equal(["Oda Eiichiro"], detail.Authors!);
        Assert.Equal("2637", detail.SourceSeriesId);
        Assert.Equal("One Piece", detail.Title);
        Assert.Equal("https://cuutruyen.net/mangas/2637", detail.Url);
        Assert.Equal("Ongoing", detail.Status);
        Assert.NotNull(detail.CoverUrl);
        Assert.Contains("storage-bravo.cuutruyen.net", detail.CoverUrl);
        Assert.False(string.IsNullOrWhiteSpace(detail.Description));
        // full_description is HTML; the parsed description must not carry markup through.
        Assert.DoesNotContain("<", detail.Description);
    }

    [Fact]
    public async Task ListChaptersAsync_ParsesNumbersDatesLanguageAndNullSpecials()
    {
        var source = NewSource(new()
        {
            ["/chapters"] = FakeHttpClientFactory.Fixture("cuutruyen-chapters.json")
        });

        var chapters = await source.ListChaptersAsync("2637");

        Assert.NotEmpty(chapters);
        Assert.All(chapters, c => Assert.Equal("vi", c.Language));
        Assert.All(chapters, c => Assert.Equal("cuutruyen", c.SourceName));

        var numbered = chapters.Where(c => c.Number is not null).ToList();
        Assert.NotEmpty(numbered);
        Assert.Equal(numbered.OrderBy(c => c.Number), numbered);

        // "Movie"/"Crossover" rows parse to a null Number and must carry a non-null Title, since
        // Normalize and ChapterIdentity both tell unnumbered chapters apart by title.
        var specials = chapters.Where(c => c.Number is null).ToList();
        Assert.Equal(
            ["49547", "49728", "67033"],
            specials.Select(c => c.SourceChapterId).Order(StringComparer.Ordinal));
        Assert.All(specials, c => Assert.False(string.IsNullOrEmpty(c.Title)));
    }

    [Fact]
    public async Task ListChaptersAsync_ParsesReleaseDateWithOffset()
    {
        var source = NewSource(new()
        {
            ["/chapters"] = FakeHttpClientFactory.Fixture("cuutruyen-chapters.json")
        });

        var chapters = await source.ListChaptersAsync("2637");
        var newest = chapters.MaxBy(c => c.Number);

        Assert.NotNull(newest);
        Assert.NotNull(newest!.ReleaseDate);
        // created_at "2026-04-27T19:04:16.589+07:00" converted to UTC is 12:04:16.
        Assert.Equal(new DateTime(2026, 4, 27, 12, 4, 16, DateTimeKind.Unspecified), newest.ReleaseDate!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ListChaptersAsync_MissingDataThrowsInsteadOfEmpty()
    {
        const string body = """{ "status": "error" }""";
        var source = new CuuTruyenSource(
            new FakeHtmlFetcher(new() { ["/chapters"] = body }),
            new FakeHttpClientFactory([]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("2637"));
    }

    [Fact]
    public async Task ListChaptersAsync_ValidEmptyArrayReturnsEmpty()
    {
        const string body = """{ "data": [] }""";
        var source = new CuuTruyenSource(
            new FakeHtmlFetcher(new() { ["/chapters"] = body }),
            new FakeHttpClientFactory([]));

        var chapters = await source.ListChaptersAsync("2637");

        Assert.Empty(chapters);
    }

    [Fact]
    public async Task GetPagesAsync_UnscramblesDrmPagesAndKeepsDimensions()
    {
        var cuuTruyenSource = new CuuTruyenSource(
            new FakeHtmlFetcher(new()
            {
                ["/api/v2/chapters/87003"] = FakeHttpClientFactory.Fixture("cuutruyen-pages.json")
            }),
            new FakeHttpClientFactory(new(), new()
            {
                ["scrambled-cd5f27f9fbd274785ae0c1477927e400"] = FakeHttpClientFactory.BinaryFixture("cuutruyen-page.bin")
            }));

        var pages = await cuuTruyenSource.GetPagesAsync(new SourceChapter(
            "cuutruyen", "2637", "87003", "1181", 1181, null, "Thần Và Quỷ", "vi", null));

        Assert.NotEmpty(pages.Pages);
        var first = pages.Pages[0];
        Assert.NotNull(first.Fetch);
        Assert.Equal("Referer", first.Headers!.Keys.Single());

        var source = Raster.Decode(FakeHttpClientFactory.BinaryFixture("cuutruyen-page.bin"));
        var result = Raster.Decode(await first.Fetch!(CancellationToken.None));
        Assert.Equal(2048, result.Width);
        Assert.Equal(1152, result.Height);
        AssertStripMoved(source, result, sourceY: 0, destinationY: 300, height: 150);
    }

    [Fact]
    public async Task GetPagesAsync_PageWithoutDrmDataStaysAUrlRequest()
    {
        const string body = """
            { "data": { "pages": [
                { "id": 1, "order": 0, "width": 100, "height": 100, "status": "processed",
                  "image_url": "https://storage-ct.lrclib.net/file/x.jpg" }
            ] } }
            """;

        var source = new CuuTruyenSource(
            new FakeHtmlFetcher(new() { ["/api/v2/chapters/1"] = body }),
            new FakeHttpClientFactory([]));

        var pages = await source.GetPagesAsync(new SourceChapter(
            "cuutruyen", "2637", "1", "1", 1, null, null, "vi", null));

        var only = Assert.Single(pages.Pages);
        Assert.Null(only.Data);
        Assert.Null(only.Fetch);
        Assert.Equal("https://storage-bravo.cuutruyen.net/file/x.jpg", only.Url);
    }

    [Fact]
    public async Task GetPagesAsync_EmptyPagesThrowsChapterLocked()
    {
        const string body = """{ "data": { "pages": [] } }""";
        var source = new CuuTruyenSource(
            new FakeHtmlFetcher(new() { ["/api/v2/chapters/1"] = body }),
            new FakeHttpClientFactory([]));

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(
            new SourceChapter("cuutruyen", "2637", "1", "1", 1, null, null, "vi", null)));
    }

    [Fact]
    public async Task UnscrambleAsync_DecodesTheSampleDrmMap()
    {
        // The raw drm_data for chapter 87003 page 0; decoded per 11-cuutruyen.md it must read
        // "#v4|300-150|900-150|450-150|0-150|1050-102|150-150|750-150|600-150": eight source strips,
        // consecutive from the top, each moved to the dy the map names for it.
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM\nBxQCBgFIBgAJHwcAA0kOCQcUAgYB\n";

        var bytes = FakeHttpClientFactory.BinaryFixture("cuutruyen-page.bin");
        var source = Raster.Decode(bytes);
        var unscrambled = await CuuTruyenSource.UnscrambleAsync(bytes, drmData);
        var result = Raster.Decode(unscrambled);

        Assert.Equal(2048, result.Width);
        Assert.Equal(1152, result.Height);

        // Two non-trivial strips from the map: source rows [0,150) move to y=300, and the 102-row
        // remainder strip, source rows [600,702), moves to y=1050.
        AssertStripMoved(source, result, sourceY: 0, destinationY: 300, height: 150);
        AssertStripMoved(source, result, sourceY: 600, destinationY: 1050, height: 102);

        // A no-op descrambler, or one with the strips reversed or left in place, would put unrelated
        // source content at destination y=0. Its true source is rows [450,600), not rows [0,150).
        AssertRowsDiffer(source, result, sourceY: 0, destinationY: 0);
    }

    [Fact]
    public async Task UnscrambleAsync_ReencodesAJpegAtQuality90NotTheEncoderDefault()
    {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM" +
            "BxQCBgFIBgAJHwcAA0kOCQcUAgYB";

        var bytes = FakeHttpClientFactory.BinaryFixture("cuutruyen-page.bin");
        var unscrambled = await CuuTruyenSource.UnscrambleAsync(bytes, drmData);

        // libjpeg scales the Annex K luminance table by (200 - 2q) / 100, rounding: its first two
        // entries, 16 and 11, become 3 and 2 at quality 90 and 8 and 6 at the encoders' usual 75.
        var table = LuminanceQuantTable(unscrambled);
        Assert.Equal(3, table[0]);
        Assert.Equal(2, table[1]);
    }

    /// <summary>The first quantisation table in a baseline JPEG's DQT segment, in file order.</summary>
    private static byte[] LuminanceQuantTable(byte[] jpeg)
    {
        for (var i = 2; i + 4 < jpeg.Length;)
        {
            if (jpeg[i] != 0xFF) throw new InvalidDataException($"No marker at {i}");
            var marker = jpeg[i + 1];
            var length = jpeg[i + 2] << 8 | jpeg[i + 3];
            if (marker == 0xDB) return jpeg[(i + 5)..(i + 5 + 64)];
            i += 2 + length;
        }

        throw new InvalidDataException("No DQT segment");
    }

    [Fact]
    public async Task UnscrambleAsync_keeps_a_lossless_webp_lossless()
    {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM" +
            "BxQCBgFIBgAJHwcAA0kOCQcUAgYB";

        var original = new Raster(32, 1152);
        for (var y = 0; y < original.Height; y++)
        {
            for (var x = 0; x < original.Width; x++)
            {
                original[x, y] = new Rgba((byte)(y % 251), (byte)(x * 7), (byte)(y / 5), 255);
            }
        }

        var unscrambled = await CuuTruyenSource.UnscrambleAsync(original.EncodeWebpLossless(), drmData);
        var result = Raster.Decode(unscrambled);

        Assert.True(CuuTruyenSource.IsLosslessWebp(unscrambled));
        Assert.Equal(original[3, 0], result[3, 300]);
    }

    [Fact]
    public async Task UnscrambleAsync_matches_managed_reference_for_jpeg_and_preserves_alpha_png()
    {
        const string drmData =
            "EEcATQYJAhsEBgVEAAcJHgIEBE0BDAIbBAYFRAkaCAYDTQUBAAkfBwUBSQkM" +
            "BxQCBgFIBgAJHwcAA0kOCQcUAgYB";
        (int Dy, int H)[] strips = [(300, 150), (900, 150), (450, 150), (0, 150), (1050, 102), (150, 150), (750, 150), (600, 150)];

        var jpegBytes = FakeHttpClientFactory.BinaryFixture("cuutruyen-page.bin");
        var refSource = Raster.Decode(jpegBytes);
        var refDest = new Raster(refSource.Width, refSource.Height);
        var sy = 0;
        foreach (var (dy, h) in strips)
        {
            var height = Math.Min(h, Math.Min(refSource.Height - sy, refDest.Height - dy));
            if (height > 0 && dy >= 0) refDest.CopyFrom(refSource, 0, sy, refSource.Width, height, 0, dy);
            sy += h;
        }

        var expectedJpeg = refDest.EncodeJpeg(90);
        var actualJpeg = await CuuTruyenSource.UnscrambleAsync(jpegBytes, drmData);
        Assert.Equal(expectedJpeg, actualJpeg);

        var alphaSource = new Raster(32, 1152, bands: 4);
        for (var y = 0; y < alphaSource.Height; y++)
        {
            for (var x = 0; x < alphaSource.Width; x++)
            {
                alphaSource[x, y] = new Rgba((byte)(y % 251), (byte)(x * 7), (byte)(y / 5), (byte)((x + y) % 256));
            }
        }

        var unscrambledPng = await CuuTruyenSource.UnscrambleAsync(alphaSource.EncodePng(), drmData);
        var decodedPng = Raster.Decode(unscrambledPng, bands: 4);
        Assert.Equal(alphaSource[5, 0], decodedPng[5, 300]);
        Assert.Equal(alphaSource[11, 600], decodedPng[11, 1050]);
    }

    /// <summary>
    /// Proves the descrambler actually moves pixels rather than merely producing an image of the
    /// right size: the mapped destination strip must closely match the source strip it came from.
    /// Comparison is by mean per-channel difference over the whole strip, not exact pixel equality,
    /// because <c>UnscrambleAsync</c> re-encodes the composited image to JPEG. That is a lossy round
    /// trip (the strip boundaries introduce block edges the original JPEG didn't have), which measured
    /// a mean difference of 3-5 per channel for a genuinely matching strip on this fixture, against
    /// 79 for an unrelated one (see <see cref="AssertRowsDiffer"/>), so a threshold well below that
    /// gap distinguishes "moved correctly" from "wrong source" without being thrown off by codec noise.
    /// </summary>
    private static void AssertStripMoved(Raster source, Raster result, int sourceY, int destinationY, int height)
    {
        var meanDiff = MeanAbsChannelDiff(source, result, sourceY, destinationY, height);
        Assert.True(meanDiff < 15,
            $"source rows [{sourceY},{sourceY + height}) should reappear at result rows [{destinationY},{destinationY + height}); mean channel diff was {meanDiff:F2}");
    }

    /// <summary>
    /// A no-op or wrongly-mapped descrambler would leave unrelated content sitting at
    /// <paramref name="destinationY"/> instead of what the map says belongs there. Real photo content
    /// differs by far more than JPEG re-encoding noise (measured ~79 mean channel difference on this
    /// fixture against ~3-5 for a true match), so this checks the gap from the other side.
    /// </summary>
    private static void AssertRowsDiffer(Raster source, Raster result, int sourceY, int destinationY, int height = 150)
    {
        var meanDiff = MeanAbsChannelDiff(source, result, sourceY, destinationY, height);
        Assert.True(meanDiff > 30,
            $"result rows [{destinationY},{destinationY + height}) should not just be the source's rows [{sourceY},{sourceY + height}) left in place; mean channel diff was only {meanDiff:F2}");
    }

    private static double MeanAbsChannelDiff(Raster a, Raster b, int aY, int bY, int height)
    {
        double total = 0;
        long samples = 0;
        for (var k = 0; k < height; k++)
        {
            for (var x = 0; x < a.Width; x += 4)
            {
                var pa = a[x, aY + k];
                var pb = b[x, bY + k];
                total += Math.Abs(pa.R - pb.R) + Math.Abs(pa.G - pb.G) + Math.Abs(pa.B - pb.B);
                samples++;
            }
        }

        return total / (samples * 3.0);
    }

    [Fact]
    public async Task UnscrambleAsync_RejectsAnUnknownDrmVersion()
    {
        // XOR-encode "#v9|..." with the same key so the decoded prefix check is what fails.
        var key = "3141592653589793"u8.ToArray();
        var plain = System.Text.Encoding.UTF8.GetBytes("#v9|0-10");
        var encoded = new byte[plain.Length];
        for (var i = 0; i < plain.Length; i++)
        {
            encoded[i] = (byte)(plain[i] ^ key[i % key.Length]);
        }

        var drmData = Convert.ToBase64String(encoded);
        var bytes = FakeHttpClientFactory.BinaryFixture("cuutruyen-page.bin");

        await Assert.ThrowsAsync<InvalidDataException>(() => CuuTruyenSource.UnscrambleAsync(bytes, drmData));
    }

    [Fact]
    public async Task PreUnwrap_ThrowsOnHtmlWithNoPreElement()
    {
        const string body = "<html><body><div>Just a moment...</div></body></html>";

        var ex = await Assert.ThrowsAsync<SourceErrorException>(
            () => PreUnwrap.UnwrapAsync(body, "https://cuutruyen.net/api/v2/mangas/2637"));

        Assert.Contains("https://cuutruyen.net/api/v2/mangas/2637", ex.Message);
    }
}

[Collection(BaseUrlOverrideCollection.Name)]
public class CuuTruyenBaseUrlOverrideTests
{
    [Fact]
    public async Task RewrittenCoverPassesCoverHostPolicyWithBaseUrlOverride()
    {
        using var _ = new BaseUrlOverride("MAKI_SOURCE_CUUTRUYEN_BASEURL", "https://cuutruyen.example");
        var source = new CuuTruyenSource(
            new FakeHtmlFetcher(new() { ["/mangas/search"] = FakeHttpClientFactory.Fixture("cuutruyen-search.json") }),
            new FakeHttpClientFactory([]));

        var first = (await source.SearchAsync("one piece"))[0];

        Assert.Equal("https://cuutruyen.example/mangas/2637", first.Url);
        Assert.True(CoverHostPolicy.Allows(source, new Uri(first.CoverUrl!)));
    }
}
