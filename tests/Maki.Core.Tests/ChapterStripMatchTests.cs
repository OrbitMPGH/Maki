using System.Text.Json;
using Maki.Core.Images;
using Maki.Core.Sources;
using Maki.Core.Tests.Quality;
using Xunit.Abstractions;

namespace Maki.Core.Tests;

public class ChapterStripMatchTests(ITestOutputHelper output)
{
    // The labelled floors of the 2026-11-17 page audit, its blind check and TopManhua's Dress-Up Darling 3,
    // each chapter as StripHash makes it from the cached 120 px page thumbnails.
    private static readonly Lazy<List<StripCase>> Audit = new(() =>
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "chapter-strip-audit.json")));
        return [.. doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => new StripCase(
            c.GetProperty("series").GetInt32(),
            c.GetProperty("name").GetString()!,
            c.GetProperty("label").GetString() == "right",
            [.. c.GetProperty("parts").EnumerateArray().Select(p => ChapterPageMatch.ParseStrip(p.GetString())!)],
            [.. c.GetProperty("wholes").EnumerateObject().Select(w => ChapterPageMatch.ParseStrip(w.Value.GetString())!)]))];
    });

    private sealed record StripCase(int Series, string Name, bool Right, List<IReadOnlyList<ulong>> Parts, List<IReadOnlyList<ulong>> Wholes)
    {
        public bool Matches => Wholes.Any(w => ChapterPageMatch.CompareStrips(w, Parts).Verdict == PageMatchVerdict.Match);
    }

    [Fact]
    public void NoWrongMergeMatchesAsAStrip()
    {
        Assert.Equal(8, Audit.Value.Count(c => !c.Right));
        Assert.Empty(Audit.Value.Where(c => !c.Right && c.Matches).Select(c => c.Name));
    }

    [Fact]
    public void StripsFindTheChaptersPagesMiss()
    {
        // A webtoon cut at other points, MangaKakalot's page plus crop, and TopManhua's pages cut in two.
        string[] cut = ["The Dark Mage's Return to Enlistment 48", "Too Many Losing Heroines! 10", "Too Many Losing Heroines! 22",
            "My Dress-Up Darling 3 (TopManhua slices)", "My Dress-Up Darling 62 (TopManhua slices, spreads)"];
        foreach (var name in cut)
        {
            Assert.True(Audit.Value.Single(c => c.Name.StartsWith(name, StringComparison.Ordinal)).Matches, name);
        }

        var missed = Audit.Value.Where(c => c.Right && !c.Matches).Select(c => c.Name).ToList();
        output.WriteLine($"{Audit.Value.Count(c => c.Right) - missed.Count} of {Audit.Value.Count(c => c.Right)} right floors match: missed {string.Join("; ", missed)}");
        // Left: three different scans of one chapter (Hidden Dungeon 17, Komi 196, Now That We Draw 19).
        Assert.Equal(3, missed.Count);
    }

    [Fact]
    public void StripsNeverMatchAnotherFloorOrSeries()
    {
        var accepted = (
            from parts in Audit.Value
            from other in Audit.Value
            where !ReferenceEquals(parts, other)
            from whole in other.Wholes
            where ChapterPageMatch.CompareStrips(whole, parts.Parts).Verdict == PageMatchVerdict.Match
            select $"{parts.Name} in {other.Name}").ToList();

        Assert.Empty(accepted);
    }

    [Fact]
    public void StripsRoundTrip()
    {
        ulong[] windows = [0, 1, ulong.MaxValue, 0x0123456789abcdef];

        Assert.Equal(windows, ChapterPageMatch.ParseStrip(ChapterPageMatch.FormatStrip(windows)));
        Assert.Null(ChapterPageMatch.ParseStrip("not base64!"));
        Assert.Empty(ChapterPageMatch.ParseStrip(ChapterPageMatch.FormatStrip([]))!);
    }

    [Fact]
    public async Task Combined_page_and_strip_hash_matches_separate_passes_bit_for_bit()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"maki-hash-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var files = new List<string>();
            void Save(string name, byte[] data)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, data);
                files.Add(path);
            }

            // Cover small JPEG (shrink=1), medium JPEG (sp=4 vs ss=8), large JPEG (sp=ss=8), spread JPEG, PNG, RGBA PNG, and WebP.
            Save("001.jpg", MakePattern(300, 400, 1).EncodeJpeg(90));
            Save("002.jpg", MakePattern(1600, 2200, 2).EncodeJpeg(90));
            Save("003.jpg", MakePattern(2500, 2500, 3).EncodeJpeg(90));
            Save("004.jpg", MakePattern(2400, 1700, 4).EncodeJpeg(90));
            Save("005.png", MakePattern(800, 1100, 5, bands: 3).EncodePng(3));
            Save("006.png", MakePattern(700, 1000, 6, bands: 4).EncodePng(3));
            Save("007.webp", MakePattern(900, 1200, 7, bands: 3).EncodeWebp(88));

            var expectedPages = files.Select(PerceptualHash.OfFile).ToArray();
            var expectedStrip = StripHash.OfFiles(files);

            var actual = await StripHash.HashFilesAsync(files);

            Assert.NotNull(actual);
            Assert.Equal(expectedPages, actual.Value.Pages);
            Assert.Equal(expectedStrip, actual.Value.Strip);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Pages_cut_at_one_height_are_slices()
    {
        (int, int)[] page = [(1759, 1500), (1759, 1000)];
        (int, int)[] chapter = [(725, 1040), .. page, .. page, (725, 1040), .. page];

        Assert.Equal([false, true, true, true, true, false, true, true], StripHash.CutSlices(chapter));
        // Wide enough that the full slice has a spread's shape too.
        Assert.All(StripHash.CutSlices([(2000, 1500), (2000, 1344), (2000, 1500), (2000, 1344), (2000, 1500), (2000, 1344)]), Assert.True);
        Assert.All(StripHash.CutSlices([.. Enumerable.Repeat((3375, 1500), 3), (3375, 297), .. Enumerable.Repeat((3375, 1500), 3), (3375, 297),
            .. Enumerable.Repeat((3375, 1500), 3), (3375, 297)]), Assert.True);
    }

    [Fact]
    public void Real_spreads_are_not_slices()
    {
        (int, int)[] cut = [(1759, 1500), (1759, 1000)];

        // Spreads in a row, even or nearly even in height.
        Assert.DoesNotContain(true, StripHash.CutSlices([.. Enumerable.Repeat((2200, 1500), 6)]));
        Assert.DoesNotContain(true, StripHash.CutSlices([(2200, 1500), (2200, 1480), (2200, 1500), (2200, 1480), (2200, 1500), (2200, 1480)]));
        // Two pages of the shape say too little, and a taller page means nothing was cut at that height.
        Assert.DoesNotContain(true, StripHash.CutSlices([.. cut, .. cut]));
        Assert.DoesNotContain(true, StripHash.CutSlices([(1100, 1600), .. cut, .. cut, .. cut]));
        Assert.Empty(StripHash.CutSlices([]));
    }

    [Fact]
    public async Task A_chapter_of_cut_pages_strips_like_its_whole_pages()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"maki-hash-cut-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var whole = new List<string>();
            var slices = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                var page = MakeScene(880, 1250, i);
                whole.Add(Path.Combine(dir, $"w{i}.png"));
                File.WriteAllBytes(whole[^1], page.EncodePng(3));
                foreach (var (from, rows) in new[] { (0, 750), (750, 500) })
                {
                    var slice = new Raster(880, rows, 3);
                    for (var y = 0; y < rows; y++)
                    for (var x = 0; x < 880; x++)
                        slice[x, y] = page[x, from + y];
                    slices.Add(Path.Combine(dir, $"s{i}-{from}.png"));
                    File.WriteAllBytes(slices[^1], slice.EncodePng(3));
                }
            }

            var pages = StripHash.OfFiles(whole)!;
            var hashed = await StripHash.HashFilesAsync(slices);

            Assert.Equal(StripHash.OfFiles(slices), hashed!.Value.Strip);
            Assert.InRange(hashed.Value.Strip!.Length, pages.Length - 4, pages.Length + 4);
            var match = ChapterPageMatch.CompareStrips(pages, [hashed.Value.Strip]);
            Assert.Equal(PageMatchVerdict.Match, match.Verdict);
            Assert.True(match.Shares[0] > 0.9, $"{match.Shares[0]}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Random grey blocks, which keep their hashes through scaling as drawn pages do.</summary>
    private static Raster MakeScene(int width, int height, int seed)
    {
        var rng = new Random(seed);
        var blocks = Enumerable.Range(0, 400).Select(_ => (byte)rng.Next(256)).ToArray();
        var raster = new Raster(width, height, 3);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var v = blocks[y * 20 / height * 20 + x * 20 / width];
            raster[x, y] = new Rgba(v, v, v);
        }

        return raster;
    }

    [JpegXlFact]
    public async Task Combined_page_and_strip_hash_matches_separate_passes_for_jpeg_xl()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"maki-hash-jxl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var files = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var raster = MakePattern(i == 1 ? 1200 : 800, i == 1 ? 850 : 1100, 20 + i, bands: 3);
                using var raw = NetVips.Image.NewFromMemory(raster.Pixels, raster.Width, raster.Height, 3, NetVips.Enums.BandFormat.Uchar);
                using var srgb = raw.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
                var path = Path.Combine(dir, $"{i:000}.jxl");
                File.WriteAllBytes(path, ImageCodec.EncodeJpegXl(srgb, 1.5f));
                files.Add(path);
            }

            var expectedPages = files.Select(PerceptualHash.OfFile).ToArray();
            var expectedStrip = StripHash.OfFiles(files);
            var actual = await StripHash.HashFilesAsync(files);

            Assert.NotNull(actual);
            Assert.Equal(expectedPages, actual.Value.Pages);
            Assert.Equal(expectedStrip, actual.Value.Strip);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Combined_hash_returns_null_when_a_page_is_unreadable()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"maki-hash-bad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var good = Path.Combine(dir, "001.jpg");
            var bad = Path.Combine(dir, "002.jpg");
            File.WriteAllBytes(good, MakePattern(300, 400, 1).EncodeJpeg(90));
            File.WriteAllBytes(bad, "not an image"u8.ToArray());

            var errors = 0;
            var result = await StripHash.HashFilesAsync([good, bad], onPageError: (_, _) => errors++);

            Assert.Null(result);
            Assert.Equal(1, errors);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static Raster MakePattern(int width, int height, int seed, int bands = 3)
    {
        var rng = new Random(seed);
        var raster = new Raster(width, height, bands);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var r = (byte)((x * 3 + y * 5 + seed * 17) & 0xFF);
                var g = (byte)(((x ^ y) + seed * 31) & 0xFF);
                var b = (byte)((y * 7 + rng.Next(8)) & 0xFF);
                raster[x, y] = new Rgba(r, g, b, bands == 4 ? (byte)((x + y) % 2 == 0 ? 255 : 180) : (byte)255);
            }
        }

        return raster;
    }
}

[Collection(nameof(ImageGateHolders))]
public class StripHashGateTests
{
    [Fact]
    public async Task HashFilesAsync_waits_for_room_in_the_image_gate()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"maki-hash-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "001.jpg");
            var r = new Raster(400, 500, bands: 3);
            for (var y = 0; y < r.Height; y++)
            for (var x = 0; x < r.Width; x++)
                r[x, y] = new Rgba((byte)(x % 256), (byte)(y % 256), (byte)((x + y) % 256));
            File.WriteAllBytes(file, r.EncodeJpeg(90));

            Task<(ulong[] Pages, ulong[]? Strip)?> task;
            using (await ImageWorkGate.HoldAsync(ImageWorkGate.BudgetMegapixels))
            {
                task = Task.Run(() => StripHash.HashFilesAsync([file]));
                await Task.Delay(300);
                Assert.False(task.IsCompleted);
            }

            var result = await task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(result);
            Assert.Single(result.Value.Pages);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
