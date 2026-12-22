using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Images;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The library list's cached-only path: never decodes in the request, fills in behind it.</summary>
public sealed class CoverAccentCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-tests", "cover-accent-" + Guid.NewGuid().ToString("N"));
    private readonly CoverService _covers;
    private readonly CoverAccentCache _accents;

    public CoverAccentCacheTests()
    {
        _covers = new CoverService(null!, new AppPaths(_root), new FakeAppSettings(), NullLogger<CoverService>.Instance);
        _accents = new CoverAccentCache(_covers, NullLogger<CoverAccentCache>.Instance);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private void WriteRedCover(int seriesId)
    {
        var path = _covers.CoverPathFor(seriesId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new Raster(60, 84, new Rgba(190, 28, 46), bands: 3).EncodeJpeg(90));
    }

    [Fact]
    public async Task TheBackgroundPassDropsEachPosterItReadAndALookupKeepsIt()
    {
        WriteRedCover(7);
        WriteRedCover(8);
        var dropped = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var accents = new CoverAccentCache(_covers, NullLogger<CoverAccentCache>.Instance) { DropCache = dropped.Enqueue };

        Assert.NotNull(accents.AccentFor(8));
        Assert.Empty(dropped);

        Assert.Null(accents.CachedAccentFor(7));
        for (var i = 0; i < 100 && accents.CachedAccentFor(7) is null; i++)
        {
            await Task.Delay(50);
        }

        Assert.NotNull(accents.CachedAccentFor(7));
        Assert.Equal([_covers.CoverPathFor(7)], dropped);
        Assert.NotNull(accents.CachedAccentFor(8));
        Assert.Equal([_covers.CoverPathFor(7)], dropped);
    }

    private CoverAccentCache Persistent() =>
        new(_covers, NullLogger<CoverAccentCache>.Instance, new AppPaths(_root)) { SaveDelay = TimeSpan.Zero };

    private async Task WaitForSavedAsync(Func<string, bool> until)
    {
        var path = new AppPaths(_root).CoverAccentsPath;
        for (var i = 0; i < 200; i++)
        {
            try
            {
                if (File.Exists(path) && until(await File.ReadAllTextAsync(path)))
                {
                    return;
                }
            }
            catch (IOException)
            {
            }

            await Task.Delay(25);
        }

        Assert.Fail("The colours were never saved as expected");
    }

    [Fact]
    public async Task A_restart_knows_a_colour_without_decoding_the_cover()
    {
        WriteRedCover(21);
        var colour = Persistent().AccentFor(21);
        Assert.NotNull(colour);
        await WaitForSavedAsync(text => text.Contains(colour));

        // Same write time, so only the saved colour can answer.
        var path = _covers.CoverPathFor(21);
        var written = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, written);

        Assert.Equal(colour, Persistent().CachedAccentFor(21));
        Assert.Equal(colour, Persistent().AccentFor(21));
    }

    [Fact]
    public async Task A_replaced_cover_and_a_damaged_file_are_worked_out_again()
    {
        WriteRedCover(22);
        var colour = Persistent().AccentFor(22)!;
        await WaitForSavedAsync(text => text.Contains(colour));
        var saved = new AppPaths(_root).CoverAccentsPath;
        var line = $"22 {File.GetLastWriteTimeUtc(_covers.CoverPathFor(22)).Ticks} #123456";

        File.WriteAllLines(saved, [File.ReadLines(saved).First(), "22 1 #123456"]);
        Assert.Equal(colour, Persistent().AccentFor(22));
        await WaitForSavedAsync(text => text.Contains(colour));

        File.WriteAllLines(saved, ["maki-cover-accents 0", line]);
        Assert.Equal(colour, Persistent().AccentFor(22));
        await WaitForSavedAsync(text => text.Contains(colour));

        File.WriteAllText(saved, "nonsense\n22\n\n");
        Assert.Equal(colour, Persistent().AccentFor(22));
    }

    [Fact]
    public async Task A_cover_that_could_not_be_read_is_tried_again_after_a_restart()
    {
        WriteRedCover(23);
        var path = _covers.CoverPathFor(24);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        var accents = Persistent();
        Assert.Null(accents.AccentFor(24));
        var colour = accents.AccentFor(23)!;
        await WaitForSavedAsync(text => text.Contains(colour));

        Assert.DoesNotContain("24 ", await File.ReadAllTextAsync(new AppPaths(_root).CoverAccentsPath));
    }

    [Fact]
    public void DeleteCover_evicts_cached_accent()
    {
        WriteRedCover(19);
        var first = _accents.AccentFor(19);
        Assert.NotNull(first);
        Assert.Equal(first, _accents.CachedAccentFor(19));

        _covers.DeleteCover(19);

        Assert.Null(_accents.CachedAccentFor(19));
        Assert.Null(_accents.AccentFor(19));
    }
}
