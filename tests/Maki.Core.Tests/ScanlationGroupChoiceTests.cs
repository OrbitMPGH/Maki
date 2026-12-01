using Maki.Core.Sources;

namespace Maki.Core.Tests;

/// <summary>Which upload of a chapter is taken when several groups released it.</summary>
public class ScanlationGroupChoiceTests
{
    private static readonly ScanlationGroupPreference None = ScanlationGroupPreference.None;

    private static SourceChapter Upload(
        string id, decimal number, string? group, int day, int? pages = null, string language = "en", int? volume = null) =>
        new("multi", "series", id, number.ToString(System.Globalization.CultureInfo.InvariantCulture), number, volume,
            null, language, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day), Group: group, PageCount: pages);

    /// <summary>"Main" translated chapters 1 to 10; "Quick" got 3 and 7 out first.</summary>
    private static List<SourceChapter> MainAndQuick()
    {
        var uploads = Enumerable.Range(1, 10).Select(n => Upload($"m{n}", n, "Main", n * 7)).ToList();
        uploads.Add(Upload("q3", 3, "Quick", 1));
        uploads.Add(Upload("q7", 7, "Quick", 2));
        return uploads;
    }

    private static Dictionary<decimal, string> Ids(IEnumerable<SourceChapter> picked) =>
        picked.ToDictionary(c => c.Number!.Value, c => c.SourceChapterId);

    [Fact]
    public void The_main_group_wins_over_an_earlier_upload_from_a_minor_group()
    {
        var picked = Ids(ScanlationGroupChoice.Pick(MainAndQuick(), None));

        Assert.Equal("m3", picked[3]);
        Assert.Equal("m7", picked[7]);
    }

    [Fact]
    public void Two_groups_in_the_same_band_fall_back_to_the_earliest_upload()
    {
        // 7 of 10 and 6 of 10 are both in the top band, so the share does not decide.
        var uploads = Enumerable.Range(1, 7).Select(n => Upload($"a{n}", n, "Alpha", 20 + n))
            .Concat(Enumerable.Range(4, 6).Select(n => Upload($"b{n}", n, "Beta", n)))
            .ToList();

        var picked = Ids(ScanlationGroupChoice.Pick(uploads, None));

        Assert.Equal("b5", picked[5]);
        Assert.Equal("a1", picked[1]);
    }

    [Fact]
    public void The_pick_is_the_same_whatever_order_the_source_lists_uploads_in()
    {
        var uploads = MainAndQuick();
        // Same day for both uploads of chapter 2: only the id is left to decide.
        uploads.Add(Upload("x2", 2, "Main, Helper", 14));

        var forward = ScanlationGroupChoice.Pick(uploads, None);
        var backward = ScanlationGroupChoice.Pick(Enumerable.Reverse(uploads).ToList(), None);

        Assert.Equal(forward.Select(c => c.SourceChapterId), backward.Select(c => c.SourceChapterId));
    }

    [Fact]
    public void A_new_chapter_that_leaves_every_band_alone_changes_no_earlier_pick()
    {
        var before = ScanlationGroupChoice.Pick(MainAndQuick(), None);
        var after = MainAndQuick();
        after.Add(Upload("m11", 11, "Main", 80));
        after.Add(Upload("q11", 11, "Quick", 79));

        var picked = ScanlationGroupChoice.Pick(after, None);

        Assert.Equal(before.Select(c => c.SourceChapterId), picked.Take(10).Select(c => c.SourceChapterId));
        Assert.Equal("m11", picked[10].SourceChapterId);
    }

    [Fact]
    public void The_pick_moves_only_when_a_group_changes_band()
    {
        // Beta has 2 of 10 chapters (band 1), Alpha all 10 (band 3).
        var uploads = Enumerable.Range(1, 10).Select(n => Upload($"a{n}", n, "Alpha", 20 + n)).ToList();
        uploads.Add(Upload("b1", 1, "Beta", 1));
        uploads.Add(Upload("b2", 2, "Beta", 2));
        Assert.Equal("a1", Ids(ScanlationGroupChoice.Pick(uploads, None))[1]);

        // Beta catches up to 7 of 10 and joins Alpha's band: the earlier upload wins again.
        uploads.AddRange(Enumerable.Range(3, 5).Select(n => Upload($"b{n}", n, "Beta", n)));

        Assert.Equal("b1", Ids(ScanlationGroupChoice.Pick(uploads, None))[1]);
    }

    [Fact]
    public void Bands_are_counted_per_language()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("en1", 1, "Main", 5), Upload("en2", 2, "Main", 6), Upload("en3", 3, "Main", 7),
            Upload("q1", 1, "Quick", 1),
            Upload("es1", 1, "Rapido", 1, language: "es"), Upload("es1b", 1, "Lento", 9, language: "es"),
            Upload("es2", 2, "Lento", 10, language: "es"),
        };

        var picked = ScanlationGroupChoice.Pick(uploads, None);

        Assert.Equal("en1", picked.Single(c => c.Number == 1 && c.Language == "en").SourceChapterId);
        Assert.Equal("es1b", picked.Single(c => c.Number == 1 && c.Language == "es").SourceChapterId);
    }

    [Fact]
    public void A_stub_upload_is_passed_over()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("stub", 1, "Main", 1, pages: 3),
            Upload("full", 1, "Other", 5, pages: 22),
            Upload("m2", 2, "Main", 6, pages: 20),
        };

        var pick = ScanlationGroupChoice.Decide(uploads, None).Single(p => p.Upload.Number == 1);

        Assert.Equal("full", pick.Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.Complete, pick.Reason);
    }

    [Theory]
    [InlineData(2, 6, false)] // median 6 is under 8: a short chapter, not a stub
    [InlineData(2, 8, true)] // floor of 3 pages
    [InlineData(3, 8, false)]
    [InlineData(6, 20, true)] // 35% of 20 is 7
    [InlineData(7, 20, false)]
    public void Stub_thresholds(int pages, int otherPages, bool stub)
    {
        var chapter = new List<SourceChapter> { Upload("a", 1, "A", 1, pages), Upload("b", 1, "B", 2, otherPages) };

        Assert.Equal(stub, ScanlationGroupChoice.IsStub(chapter[0], chapter));
    }

    [Fact]
    public void The_median_is_of_the_other_uploads()
    {
        var chapter = new List<SourceChapter>
        {
            Upload("a", 1, "A", 1, 4), Upload("b", 1, "B", 2, 10), Upload("c", 1, "C", 3, 30),
        };

        Assert.True(ScanlationGroupChoice.IsStub(chapter[0], chapter));
        Assert.False(ScanlationGroupChoice.IsStub(chapter[1], chapter));
    }

    [Fact]
    public void An_upload_without_a_page_count_is_never_a_stub()
    {
        var chapter = new List<SourceChapter> { Upload("a", 1, "A", 1), Upload("b", 1, "B", 2, 30) };

        Assert.False(ScanlationGroupChoice.IsStub(chapter[0], chapter));
    }

    [Fact]
    public void A_group_that_uploads_tall_strips_is_not_passed_over_as_stubs()
    {
        // Heaven Official's Blessing on MangaDex: one group uploads 4 tall strips per chapter, the
        // other slices the same chapter into 14. Short in every chapter, so it is strips, not stubs.
        var uploads = Enumerable.Range(1, 5).Select(n => Upload($"strip{n}", n, "Strips", n, pages: 4))
            .Concat(Enumerable.Range(1, 5).Select(n => Upload($"sliced{n}", n, "Sliced", 20 + n, pages: 14)))
            .Concat(Enumerable.Range(6, 3).Select(n => Upload($"strip{n}", n, "Strips", n, pages: 4)))
            .ToList();

        var picks = ScanlationGroupChoice.Decide(uploads, None);

        Assert.All(picks, p => Assert.StartsWith("strip", p.Upload.SourceChapterId));
        Assert.DoesNotContain(picks, p => p.Reason == UploadPickReason.Complete);
    }

    [Fact]
    public void Two_short_chapters_are_too_few_to_call_a_group_strips()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("a1", 1, "A", 1, pages: 4), Upload("b1", 1, "B", 5, pages: 20),
            Upload("a2", 2, "A", 2, pages: 4), Upload("b2", 2, "B", 6, pages: 20),
        };

        var picks = ScanlationGroupChoice.Decide(uploads, None);

        Assert.Equal(new[] { "b1", "b2" }, picks.Select(p => p.Upload.SourceChapterId));
        Assert.All(picks, p => Assert.Equal(UploadPickReason.Complete, p.Reason));
    }

    [Fact]
    public void A_group_short_in_under_half_its_chapters_keeps_its_stubs()
    {
        // Short in 3 of the 7 chapters it shares with B: stubs, not a page style.
        var uploads = Enumerable.Range(1, 7)
            .SelectMany(n => new[]
            {
                Upload($"a{n}", n, "A", n, pages: n <= 3 ? 4 : 20),
                Upload($"b{n}", n, "B", 10 + n, pages: 20),
            })
            .ToList();

        var picks = ScanlationGroupChoice.Decide(uploads, None).ToDictionary(p => p.Upload.Number!.Value);

        Assert.Equal("b1", picks[1].Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.Complete, picks[3].Reason);
        Assert.Equal("a4", picks[4].Upload.SourceChapterId);
    }

    [Fact]
    public void A_stub_or_machine_translation_is_still_taken_when_it_is_the_only_upload()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("m1", 1, "Main", 1, pages: 20), Upload("m2", 2, "Main", 2, pages: 2),
            Upload("t3", 3, "MTL Scans", 3, pages: 20),
        };

        var picks = ScanlationGroupChoice.Decide(uploads, None);

        Assert.Equal(["m1", "m2", "t3"], picks.Select(p => p.Upload.SourceChapterId));
        Assert.All(picks, p => Assert.Equal(UploadPickReason.Only, p.Reason));
    }

    [Fact]
    public void A_machine_translation_goes_after_a_human_one_even_from_the_main_group()
    {
        var uploads = Enumerable.Range(1, 10).Select(n => Upload($"t{n}", n, "Machine Translations Inc", n)).ToList();
        uploads.Add(Upload("h4", 4, "Real Scans", 30));

        var pick = ScanlationGroupChoice.Decide(uploads, None).Single(p => p.Upload.Number == 4);

        Assert.Equal("h4", pick.Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.HumanTranslation, pick.Reason);
    }

    [Fact]
    public void A_stub_loses_to_a_machine_translation()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("stub", 1, "Human", 1, pages: 2), Upload("mtl", 1, "DeepL Team", 2, pages: 20),
        };

        Assert.Equal("mtl", ScanlationGroupChoice.Pick(uploads, None).Single().SourceChapterId);
    }

    [Fact]
    public void A_preferred_group_beats_every_other_rule()
    {
        var uploads = MainAndQuick();
        uploads.Add(Upload("t5", 5, "MTL Scans", 1, pages: 2));
        var groups = ScanlationGroupPreference.Of(["mtl scans", "Quick"], []);

        var picks = ScanlationGroupChoice.Decide(uploads, groups, new HashSet<string> { "m3" });

        var byNumber = picks.ToDictionary(p => p.Upload.Number!.Value);
        Assert.Equal("q3", byNumber[3].Upload.SourceChapterId);
        Assert.Equal("t5", byNumber[5].Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.Preferred, byNumber[5].Reason);
    }

    [Fact]
    public void A_kept_upload_stays_ahead_of_the_main_group()
    {
        var picks = ScanlationGroupChoice.Decide(MainAndQuick(), None, new HashSet<string> { "q3", "m7" })
            .ToDictionary(p => p.Upload.Number!.Value);

        Assert.Equal("q3", picks[3].Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.Kept, picks[3].Reason);
        Assert.Equal("m7", picks[7].Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.MainGroup, picks[7].Reason);
    }

    [Fact]
    public void A_blocked_group_is_not_kept()
    {
        var groups = ScanlationGroupPreference.Of([], ["Quick"]);

        var picked = Ids(ScanlationGroupChoice.Pick(MainAndQuick(), groups, new HashSet<string> { "q3" }));

        Assert.Equal("m3", picked[3]);
    }

    [Fact]
    public void A_kept_upload_the_source_no_longer_lists_changes_nothing()
    {
        var picked = Ids(ScanlationGroupChoice.Pick(MainAndQuick(), None, new HashSet<string> { "gone" }));

        Assert.Equal("m3", picked[3]);
    }

    [Fact]
    public void A_joint_release_takes_the_band_of_its_main_member()
    {
        // Main's only upload of chapter 2 is the joint one, later than Minor's: only Main's band lets it win.
        var uploads = Enumerable.Range(1, 10).Where(n => n != 2).Select(n => Upload($"m{n}", n, "Main", 10 + n)).ToList();
        uploads.Add(Upload("j2", 2, "Helper, Main", 30));
        uploads.Add(Upload("x2", 2, "Minor", 1));

        var pick = ScanlationGroupChoice.Decide(uploads, None).Single(p => p.Upload.Number == 2);

        Assert.Equal("j2", pick.Upload.SourceChapterId);
        Assert.Equal(UploadPickReason.MainGroup, pick.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_upload_with_no_volume_and_one_that_tags_a_volume_are_one_chapter(bool reversed)
    {
        var uploads = new List<SourceChapter>
        {
            Upload("q10", 10, "Quick", 1), Upload("m10", 10, "Main", 5, volume: 3),
            Upload("m11", 11, "Main", 6, volume: 3), Upload("m12", 12, "Main", 7, volume: 3),
        };
        if (reversed)
        {
            uploads.Reverse();
        }

        var tenth = ScanlationGroupChoice.Pick(uploads, None).Where(c => c.Number == 10).ToList();
        var kept = ScanlationGroupChoice.Pick(uploads, None, new HashSet<string> { "q10" }).Single(c => c.Number == 10);

        Assert.Equal(("m10", (int?)3), (Assert.Single(tenth).SourceChapterId, tenth[0].Volume));
        Assert.Equal(("q10", (int?)3), (kept.SourceChapterId, kept.Volume));
    }

    [Fact]
    public void Uploads_tagging_two_different_volumes_stay_two_chapters()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("a", 1, "A", 1, volume: 1), Upload("b", 1, "B", 2, volume: 2),
        };

        Assert.Equal(["a", "b"], ScanlationGroupChoice.Pick(uploads, None).Select(c => c.SourceChapterId));
    }

    [Fact]
    public void Volume_tags_do_not_split_a_groups_share()
    {
        // Alpha tags volumes, Beta does not; both have every chapter. Gamma has half and was first on each.
        // Counted with the volume, Alpha and Beta would read as 50 % and tie Gamma's band.
        var uploads = Enumerable.Range(1, 10).Select(n => Upload($"a{n}", n, "Alpha", 20 + n, volume: 1))
            .Concat(Enumerable.Range(1, 10).Select(n => Upload($"b{n}", n, "Beta", 40 + n)))
            .Concat(Enumerable.Range(1, 5).Select(n => Upload($"g{n}", n, "Gamma", n)))
            .ToList();

        Assert.Equal("a1", Ids(ScanlationGroupChoice.Pick(uploads, None))[1]);
    }

    [Fact]
    public void Withheld_and_seen_count_a_chapter_once_whatever_its_volume_tags()
    {
        var uploads = new List<SourceChapter>
        {
            Upload("a1", 1, "Alpha", 1, volume: 1), Upload("b1", 1, "Beta", 2),
            Upload("b2", 2, "Beta", 3), Upload("a2", 2, "Alpha", 4),
        };

        Assert.Empty(ScanlationGroupChoice.Withheld(uploads, ScanlationGroupPreference.Of([], ["Alpha"])));
        Assert.Equal([("Alpha", 2), ("Beta", 2)], ScanlationGroupChoice.Seen(uploads));
    }

    [Theory]
    [InlineData(10, 10, 3)]
    [InlineData(6, 10, 3)]
    [InlineData(59, 100, 2)]
    [InlineData(25, 100, 2)]
    [InlineData(24, 100, 1)]
    [InlineData(5, 100, 1)]
    [InlineData(4, 100, 0)]
    [InlineData(0, 10, 0)]
    [InlineData(3, 0, 0)]
    public void Share_bands(int chapters, int total, int band) =>
        Assert.Equal(band, ScanlationGroupChoice.BandOf(chapters, total));

    [Fact]
    public void Kept_names_the_linked_upload_only_with_a_file_and_every_fold_part()
    {
        var parts = Entities.ChapterFoldPart.Format([new("p1", 3.1m, "3.1", 10), new("p2", 3.2m, "3.2", 12)]);

        Assert.Empty(ScanlationGroupChoice.Kept("a", null, hasFile: false));
        Assert.Equal(["a"], ScanlationGroupChoice.Kept("a", null, hasFile: true));
        Assert.Equal(["p1", "p2"], ScanlationGroupChoice.Kept("p1", parts, hasFile: false));
    }

    [Fact]
    public void Kept_takes_the_upload_the_file_came_from_over_the_link()
    {
        Assert.Equal(["file"], ScanlationGroupChoice.Kept("link", null, hasFile: true, fileUpload: "file"));
        Assert.Equal(["link"], ScanlationGroupChoice.Kept("link", null, hasFile: true, fileUpload: null));
        Assert.Empty(ScanlationGroupChoice.Kept("link", null, hasFile: false, fileUpload: "file"));
    }
}
