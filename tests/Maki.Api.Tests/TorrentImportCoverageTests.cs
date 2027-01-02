using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Parsing;

namespace Maki.Api.Tests;

/// <summary>What the import preview says a volume file would back, which has to match the linker.</summary>
public class TorrentImportCoverageTests
{
    private static List<Chapter> VolumeOne(params decimal[] numbers) =>
        numbers.Select((n, i) => new Chapter { Id = i + 1, Number = n, Volume = 1, Language = "en" }).ToList();

    private static string[] Pages(params int[] chapters) =>
        chapters.Select(c => $"Berserk - c{c:000} (v01) - p001 [Oak].png").ToArray();

    [Fact]
    public void Splits_the_page_markers_leave_out_are_not_covered()
    {
        var chapters = VolumeOne(1, 2, 2.1m, 2.2m, 3);

        var covered = TorrentImportService.ChaptersCoveredBy(
            chapters, ReleaseNameParser.ParseFileName("Berserk v01 (Digital) (Oak).cbz"), Pages(1, 2, 3));

        Assert.Equal([1m, 2m, 3m], covered.Select(c => c.Number!.Value));
    }

    [Fact]
    public void Markers_in_another_numbering_leave_the_range_in_charge()
    {
        var chapters = VolumeOne(7, 8, 9);

        var covered = TorrentImportService.ChaptersCoveredBy(
            chapters, ReleaseNameParser.ParseFileName("Berserk v01 (Digital) (Oak).cbz"), Pages(1, 2, 3));

        Assert.Equal([7m, 8m, 9m], covered.Select(c => c.Number!.Value));
    }

    /// <summary>The source's volume 3 is 16-22.2, the omnibus's is 31-44.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Markers_past_the_volume_in_the_series_own_numbering_keep_the_range_out(bool onAnotherVolume)
    {
        List<Chapter> chapters =
        [
            .. new[] { 16m, 22.1m, 22.2m }.Select(n => new Chapter { Number = n, Volume = 3, Language = "en" }),
            .. new[] { 31m, 32m }.Select(n => new Chapter
            {
                Number = n, Volume = 4, Language = "en", ChapterFileId = onAnotherVolume ? 9 : null
            })
        ];

        var covered = TorrentImportService.ChaptersCoveredBy(
            chapters, ReleaseNameParser.ParseFileName("Berserk v03 (Digital) (Oak).cbz"), Pages(31, 32), new HashSet<int> { 9 });

        Assert.Equal(onAnotherVolume ? [] : [31m, 32m], covered.Select(c => c.Number!.Value));
    }

    /// <summary>"Title C3 - 001.png" names a chapter on every page, and it is not one.</summary>
    [Fact]
    public void One_marker_outside_the_volume_leaves_the_range_in_charge()
    {
        List<Chapter> chapters =
        [
            new() { Number = 3, Volume = 1, Language = "en" },
            new() { Number = 7, Volume = 2, Language = "en" },
            new() { Number = 8, Volume = 2, Language = "en" }
        ];

        var covered = TorrentImportService.ChaptersCoveredBy(
            chapters, ReleaseNameParser.ParseFileName("Berserk v02 (Digital) (Oak).cbz"), Pages(3));

        Assert.Equal([3m, 7m, 8m], covered.Select(c => c.Number!.Value));
    }
}
