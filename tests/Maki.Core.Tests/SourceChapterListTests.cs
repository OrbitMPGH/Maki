using Maki.Core.Sources;

namespace Maki.Core.Tests;

public class SourceChapterListTests
{
    private static SourceChapter Ch(
        decimal? number, int? volume = null, string language = "en", string id = "x",
        DateTime? released = null, string? title = null) =>
        new("test", "series-1", id, number?.ToString(), number, volume, title, language, released);

    [Fact]
    public void A_repeated_extra_skips_a_number_the_source_already_uses()
    {
        var result = SourceChapterList.Normalize(
            [Ch(null, id: "a", title: "Bonus"), Ch(null, id: "b", title: "Bonus (2)"), Ch(null, id: "c", title: "Bonus")]);

        Assert.Equal(["Bonus", "Bonus (2)", "Bonus (3)"], result.Select(c => c.Title).Order());
        Assert.Equal("Bonus (3)", result.Single(c => c.SourceChapterId == "c").Title);
    }

    [Fact]
    public void Extras_of_a_newest_first_list_keep_their_order_when_seasons_start_over_or_only_dates_tell()
    {
        var seasons = SourceChapterList.Normalize(
            [Ch(1, 3, id: "s3-1"), Ch(null, id: "new", title: "Bonus"), Ch(2, 1, id: "s1-2"), Ch(1, 1, id: "s1-1"), Ch(null, id: "old", title: "Bonus")]);
        var dated = SourceChapterList.Normalize(
            [Ch(null, id: "new", title: "Bonus", released: new(2026, 2, 1)), Ch(null, id: "old", title: "Bonus", released: new(2026, 1, 1))]);

        Assert.Equal("Bonus", seasons.Single(c => c.SourceChapterId == "old").Title);
        Assert.Equal("Bonus", dated.Single(c => c.SourceChapterId == "old").Title);
    }

    private static SourceChapter Labelled(string label, string id)
    {
        var parsed = Maki.Core.Parsing.ChapterNumberParser.Parse(label);
        return new("test", "series-1", id, label, parsed.Number, parsed.Volume, null, "en", null);
    }

    [Fact]
    public void Plain_chapters_beside_a_second_season_that_starts_over_are_season_1()
    {
        var result = SourceChapterList.Normalize([Labelled("S2 - Chapter 1", "b"), Labelled("Chapter 2", "c"), Labelled("Chapter 1", "a")]);

        Assert.Equal([("a", 1), ("b", 2), ("c", 1)], result.Select(c => (c.SourceChapterId, c.Volume!.Value)));
    }

    [Fact]
    public void An_extra_with_a_volume_does_not_stop_the_seasons()
    {
        var extra = Labelled("Vol. 2 Extra", "x");
        Assert.Equal((null, 2), (extra.Number, extra.Volume));

        var result = SourceChapterList.Normalize([Labelled("S2 - Chapter 1", "b"), Labelled("Chapter 1", "a"), extra]);

        Assert.Equal(1, result.Single(c => c.SourceChapterId == "a").Volume);
        Assert.Equal(2, result.Single(c => c.SourceChapterId == "b").Volume);
        Assert.Equal(2, result.Single(c => c.SourceChapterId == "x").Volume);
    }

    [Fact]
    public void A_season_that_counts_on_is_no_volume()
    {
        var result = SourceChapterList.Normalize([Labelled("S2 - Chapter 51", "b"), Labelled("Chapter 50", "a")]);

        Assert.All(result, c => Assert.Null(c.Volume));
    }

    [Fact]
    public void Extras_sharing_a_title_are_numbered_oldest_first()
    {
        var result = SourceChapterList.Normalize(
            [Ch(2, id: "2"), Ch(null, id: "new", title: "Bonus"), Ch(1, id: "1"), Ch(null, id: "old", title: "bonus")]);

        Assert.Equal("bonus", result.Single(c => c.SourceChapterId == "old").Title);
        Assert.Equal("Bonus (2)", result.Single(c => c.SourceChapterId == "new").Title);
    }

    [Fact]
    public void One_extra_listed_twice_or_by_two_groups_keeps_its_title()
    {
        var twice = SourceChapterList.Normalize([Ch(null, id: "a", title: "Bonus"), Ch(null, id: "a", title: "Bonus")]);
        var groups = ScanlationGroupChoice.Pick(
            [Ch(null, id: "a", title: "Bonus") with { Group = "A" }, Ch(null, id: "b", title: "Bonus") with { Group = "B" }],
            ScanlationGroupPreference.None);

        Assert.Equal("Bonus", Assert.Single(twice).Title);
        Assert.Equal("Bonus", Assert.Single(groups).Title);
    }

    [Fact]
    public void Extras_of_one_group_sharing_a_title_are_all_picked()
    {
        var picked = ScanlationGroupChoice.Pick(
            [Ch(null, id: "a", title: "Bonus") with { Group = "A" }, Ch(null, id: "b", title: "Bonus") with { Group = "A" }],
            ScanlationGroupPreference.None);

        Assert.Equal(["Bonus", "Bonus (2)"], picked.Select(c => c.Title).Order());
    }

    [Fact]
    public void Orders_Ascending_By_Number()
    {
        var result = SourceChapterList.Normalize([Ch(3), Ch(1), Ch(2)]);

        Assert.Equal([1m, 2m, 3m], result.Select(c => c.Number));
    }

    [Fact]
    public void Dedupes_Same_Number_Keeping_First_By_Default()
    {
        var result = SourceChapterList.Normalize([Ch(1, id: "first"), Ch(1, id: "second")]);

        Assert.Equal("first", Assert.Single(result).SourceChapterId);
    }

    [Fact]
    public void Keeps_Same_Number_In_Different_Volumes()
    {
        // Volume is part of the key: sources disagree on volume assignment, and collapsing across
        // volumes here would silently drop a chapter.
        var result = SourceChapterList.Normalize([Ch(1, volume: 1), Ch(1, volume: 2)]);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Keeps_Same_Number_In_Different_Languages()
    {
        var result = SourceChapterList.Normalize([Ch(1, language: "en"), Ch(1, language: "es")]);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Preferred_Picks_The_Winner_Among_Duplicates()
    {
        // MangaDex's rule: earliest release wins among scanlation groups.
        var early = new DateTime(2024, 1, 1);
        var late = new DateTime(2025, 1, 1);
        var result = SourceChapterList.Normalize(
            [Ch(1, id: "late", released: late), Ch(1, id: "early", released: early)],
            g => g.OrderBy(c => c.ReleaseDate ?? DateTime.MaxValue).First());

        Assert.Equal("early", Assert.Single(result).SourceChapterId);
    }

    [Fact]
    public void Projecting_Overload_Picks_Using_Carried_Data()
    {
        // MangaFire's rule: official beats an unofficial rip of the same number.
        var items = new[] { (Chapter: Ch(1, id: "rip"), Official: false), (Chapter: Ch(1, id: "official"), Official: true) };

        var result = SourceChapterList.Normalize(
            items, i => i.Chapter, g => g.OrderByDescending(i => i.Official).First());

        Assert.Equal("official", Assert.Single(result).SourceChapterId);
    }

    [Fact]
    public void Null_Numbered_Chapters_Survive_And_Sort_First()
    {
        var result = SourceChapterList.Normalize([Ch(2), Ch(null, id: "oneshot")]);

        Assert.Equal(2, result.Count);
        Assert.Equal("oneshot", result[0].SourceChapterId);
    }

    [Fact]
    public void Keeps_Unnumbered_Chapters_With_Different_Titles_In_One_Volume()
    {
        var result = SourceChapterList.Normalize(
        [
            Ch(null, volume: 1, id: "a", title: "Extra"),
            Ch(null, volume: 1, id: "b", title: "Afterword"),
            Ch(null, volume: 1, id: "c", title: "extra"),
        ]);

        Assert.Equal(["Extra", "Afterword", "extra (2)"], result.Select(c => c.Title));
    }

    [Fact]
    public void Title_Does_Not_Split_Numbered_Duplicates()
    {
        var result = SourceChapterList.Normalize([Ch(1, id: "a", title: "One"), Ch(1, id: "b", title: "Uno")]);

        Assert.Equal("a", Assert.Single(result).SourceChapterId);
    }

    [Fact]
    public void Untitled_Unnumbered_Chapters_Key_On_Their_Label()
    {
        var result = SourceChapterList.Normalize(
        [
            Ch(null, id: "a") with { NumberRaw = "Special" },
            Ch(null, id: "b") with { NumberRaw = "Extra" },
            Ch(null, id: "c") with { NumberRaw = "special" },
        ]);

        Assert.Equal(["a", "b", "c"], result.Select(c => c.SourceChapterId));
        Assert.Equal(["Special", "Extra", "special (2)"], result.Select(c => c.Title));
    }

    [Fact]
    public void Label_Does_Not_Replace_A_Real_Title_Or_Title_A_Numbered_Chapter()
    {
        var result = SourceChapterList.Normalize(
        [
            Ch(null, id: "a", title: "Afterword") with { NumberRaw = "Extra" },
            Ch(2, id: "b") with { NumberRaw = "Chapter 2" },
        ]);

        Assert.Equal(["Afterword", null], result.Select(c => c.Title));
    }

    [Theory]
    [InlineData("pt-BR", "pt-br", "pt-BR")]
    [InlineData("zh", "zh-Hans", "zh-Hans")]
    [InlineData("ZH-HANS", "zh", "zh-Hans")]
    public void Spellings_Of_One_Language_Collapse_To_The_Canonical_One(string first, string second, string expected)
    {
        var result = SourceChapterList.Normalize([Ch(1, language: first, id: "a"), Ch(1, language: second, id: "b")]);

        var only = Assert.Single(result);
        Assert.Equal(expected, only.Language);
        Assert.Equal("a", only.SourceChapterId);
    }

    [Fact]
    public void Unknown_Codes_Are_Lowercased_And_Kept_Distinct()
    {
        var result = SourceChapterList.Normalize([Ch(1, language: "ES-LA"), Ch(1, language: "es")]);

        Assert.Equal(["es", "es-la"], result.Select(c => c.Language).Order());
    }
}
