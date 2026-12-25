using Maki.Core.Entities;
using Maki.Core.Sources;

namespace Maki.Core.Tests;

public class ReleaseContentsTests
{
    private static decimal[] Span(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(n => (decimal)n)];

    private static SourceRelease Volume(int first, string group, decimal[] markers, int? last = null, string language = "en") => new()
    {
        Path = $"Manga/Title/Title v{first:00}{(last is { } end ? $"-{end:00}" : "")} (2022) (Digital) ({group}).cbz",
        Language = language,
        VolumeStart = first,
        VolumeEnd = last ?? first,
        Contents = ReleaseContentState.FromPages,
        MarkersJson = SourceRelease.FormatMarkers(markers),
    };

    private static List<KnownChapter> Chapters(int from, int to, int? volume = null, string language = "en") =>
        [.. Span(from, to).Select(n => new KnownChapter(n, language, volume))];

    private static ReleaseVerdict[] Judge(IReadOnlyCollection<KnownChapter> chapters, params SourceRelease[] releases)
    {
        var verdicts = ReleaseContents.Judge(releases, chapters);
        return [.. releases.Select(r => verdicts[r])];
    }

    [Fact]
    public void The_first_volume_is_confirmed_by_chapter_numbers_alone_and_the_next_ones_carry_on_from_it()
    {
        // Dandadan's real contents, listed out of order.
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed],
            Judge(Chapters(1, 150), Volume(3, "1r0n", Span(15, 23)), Volume(1, "1r0n", Span(1, 5)), Volume(2, "1r0n", Span(6, 14))));
    }

    [Fact]
    public void Another_group_may_carry_on_where_a_confirmed_volume_stopped()
    {
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed],
            Judge(Chapters(1, 50), Volume(1, "LuCaZ", Span(1, 8)), Volume(2, "aKraa", Span(9, 17))));
    }

    [Fact]
    public void A_gap_in_the_volumes_or_the_chapters_leaves_the_later_volume_unconfirmed()
    {
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Unconfirmed, ReleaseVerdict.Unconfirmed],
            Judge(Chapters(1, 50), Volume(1, "1r0n", Span(1, 5)), Volume(2, "1r0n", Span(9, 14)), Volume(4, "1r0n", Span(20, 25))));
    }

    [Fact]
    public void A_later_volume_that_starts_again_at_chapter_one_is_ambiguous_though_its_numbers_exist()
    {
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Ambiguous, ReleaseVerdict.Unconfirmed],
            Judge(Chapters(1, 50), Volume(1, "g", Span(1, 5)), Volume(2, "g", Span(1, 6)), Volume(3, "g", Span(7, 12))));
        // Another source filing chapters 1 to 6 under volume 2 does not rescue it.
        Assert.Equal([ReleaseVerdict.Ambiguous], Judge(Chapters(1, 6, volume: 2), Volume(2, "g", Span(1, 6))));
    }

    [Fact]
    public void Volumes_of_one_group_that_share_a_chapter_are_ambiguous_but_a_pack_of_them_is_not()
    {
        Assert.Equal([ReleaseVerdict.Ambiguous, ReleaseVerdict.Ambiguous],
            Judge(Chapters(1, 50), Volume(1, "g", Span(1, 8)), Volume(2, "g", Span(6, 14))));
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed],
            Judge(Chapters(1, 50), Volume(1, "g", Span(1, 5)), Volume(2, "g", Span(6, 14)), Volume(1, "g", Span(1, 14), last: 2)));
    }

    [Fact]
    public void Another_groups_partition_does_not_contradict_a_volume()
    {
        // A deluxe edition whose first volume holds two ordinary ones.
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed],
            Judge(Chapters(1, 50), Volume(1, "g", Span(1, 5)), Volume(2, "g", Span(6, 14)), Volume(1, "deluxe", Span(1, 14))));
    }

    [Fact]
    public void Volume_data_from_another_source_confirms_or_contradicts_a_volume()
    {
        Assert.Equal([ReleaseVerdict.Confirmed], Judge(Chapters(24, 32, volume: 4), Volume(4, "g", Span(24, 32))));
        Assert.Equal([ReleaseVerdict.Ambiguous], Judge(Chapters(24, 32, volume: 9), Volume(4, "g", Span(24, 32))));
        Assert.Equal([ReleaseVerdict.Unconfirmed], Judge(Chapters(24, 32), Volume(4, "g", Span(24, 32))));
    }

    [Fact]
    public void The_first_volume_needs_the_series_own_numbers()
    {
        Assert.Equal([ReleaseVerdict.Unconfirmed], Judge([], Volume(1, "g", Span(1, 5))));
        Assert.Equal([ReleaseVerdict.Unconfirmed], Judge(Chapters(1, 1), Volume(1, "g", Span(1, 5))));
        Assert.Equal([ReleaseVerdict.Unconfirmed], Judge(Chapters(1, 5, language: "ja"), Volume(1, "g", Span(1, 5))));
        Assert.Equal([ReleaseVerdict.Unconfirmed], Judge(Chapters(1, 50), Volume(1, "g", Span(4, 9))));
    }

    [Fact]
    public void Languages_are_judged_apart()
    {
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Unconfirmed],
            Judge(Chapters(1, 50), Volume(1, "g", Span(1, 5)), Volume(2, "g", Span(6, 14), language: "ja")));
    }

    [Fact]
    public void Decimal_chapters_and_holes_are_kept_as_they_are()
    {
        var first = Volume(1, "g", [1, 2, 4, 4.5m]);
        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed], Judge(Chapters(1, 50), first, Volume(2, "g", Span(5, 9))));
        Assert.Equal([1, 2, 4, 4.5m], first.Markers);
    }

    [Fact]
    public void What_was_not_read_or_names_no_volume_is_never_confirmed()
    {
        SourceRelease With(ReleaseContentState state) => new() { Path = "Manga/Title/Title v01.zip", VolumeStart = 1, VolumeEnd = 1, Contents = state };
        var range = new SourceRelease
        {
            Path = "Manga/Title/Title c001-010.zip", Contents = ReleaseContentState.FromName, MarkersJson = SourceRelease.FormatMarkers(Span(1, 10))
        };

        Assert.Equal(
            [ReleaseVerdict.Unread, ReleaseVerdict.Unread, ReleaseVerdict.NoMarkers, ReleaseVerdict.NoMarkers, ReleaseVerdict.Unconfirmed],
            Judge(Chapters(1, 50), With(ReleaseContentState.Unread), With(ReleaseContentState.Failed),
                With(ReleaseContentState.NoMarkers), With(ReleaseContentState.Unsupported), range));
    }
}
