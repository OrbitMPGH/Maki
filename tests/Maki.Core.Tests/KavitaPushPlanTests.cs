using Maki.Core.Kavita;
using Maki.Core.Scrobbling;
using static Maki.Core.Kavita.KavitaPushPlan;

namespace Maki.Core.Tests;

public class KavitaPushPlanTests
{
    /// <summary>What Kavita numbers a chapter or volume that has no number.</summary>
    private const double Loose = -100000;

    private static KavitaProgress.KavitaChapterDto Chapter(int id, double number, int pages = 20, int pagesRead = 0, bool special = false) =>
        new(number, number, pages, pagesRead, special, id);

    private static KavitaProgress.KavitaVolumeDto Volume(double number, params KavitaProgress.KavitaChapterDto[] chapters) =>
        new(number, number, 0, 0, [.. chapters], (int)Math.Abs(number));

    private static LocalChapter Local(int id, decimal? number, int? volume = null, bool completed = false) =>
        new(id, number, volume, "en", false, id, null, completed);

    private static LocalChapter InFile(int id, decimal? number, int volume, bool completed = false) =>
        new(id, number, volume, "en", false, 100 + volume, (volume, volume), completed);

    [Fact]
    public void Every_marked_chapter_gets_a_write_except_those_kavita_has_as_read()
    {
        var plan = For(
            [Volume(Loose, Chapter(11, 1, pagesRead: 20), Chapter(12, 2), Chapter(13, 3), Chapter(14, 4))],
            [Local(1, 1), Local(2, 2), Local(3, 3), Local(4, 4)], new HashSet<int> { 1, 2, 3 });

        Assert.Equal([12, 13], plan.Select(t => t.ChapterId));
        Assert.All(plan, t => Assert.True(t is { Whole: true, Page: 20 }));
    }

    [Fact]
    public void A_number_that_starts_over_in_every_volume_goes_to_its_own_volume()
    {
        List<LocalChapter> local = [Local(1, 1, 1), Local(2, 1, 2), Local(3, 1, 3)];
        var volumes = new[] { Volume(1, Chapter(11, 1)), Volume(2, Chapter(21, 1)) };

        Assert.Equal(21, Assert.Single(For(volumes, local, new HashSet<int> { 2 })).ChapterId);
        // Volume 3 is not in Kavita, and chapter 1 of another volume is a different chapter.
        Assert.Empty(For(volumes, local, new HashSet<int> { 3 }));
    }

    [Fact]
    public void A_number_kavita_has_once_matches_whatever_the_volume()
    {
        Assert.Equal(11, Assert.Single(For([Volume(4, Chapter(11, 30))], [Local(1, 30)], new HashSet<int> { 1 })).ChapterId);
    }

    [Fact]
    public void Two_languages_that_disagree_about_the_volume_are_not_a_number_that_starts_over()
    {
        var es = Local(2, 10, 3) with { Language = "es" };

        Assert.Equal(11, Assert.Single(For([Volume(Loose, Chapter(11, 10))], [Local(1, 10, 2), es], new HashSet<int> { 1 })).ChapterId);
    }

    [Fact]
    public void A_volume_file_is_found_by_its_volume_number()
    {
        var volumes = new[] { Volume(1, Chapter(11, Loose, 180)), Volume(2, Chapter(21, Loose, 190)) };

        var entry = Assert.Single(For(volumes, [InFile(1, null, 1), InFile(2, null, 2)], new HashSet<int> { 2 }));
        Assert.Equal((2, 21, 190, true), (entry.VolumeId, entry.ChapterId, entry.Page, entry.Whole));
    }

    [Fact]
    public void A_chapter_inside_a_volume_file_sends_the_page_reached_from_the_front()
    {
        var boundaries = new Dictionary<int, VolumeChapterProgress.ChapterFileBoundaries> { [1] = new(60, [(1m, 0), (2m, 20), (3m, 40)]) };
        List<LocalChapter> Chapters(params int[] done) => [.. Enumerable.Range(1, 3).Select(n => InFile(n, n, 1, done.Contains(n)))];
        List<Target> Plan(int read, int kavita, params int[] done) =>
            For([Volume(1, Chapter(11, Loose, 60, kavita))], Chapters(done), new HashSet<int> { read }, boundaries);

        Assert.Equal((20, false), (Plan(1, 0)[0].Page, Plan(1, 0)[0].Whole));
        Assert.Equal(40, Plan(2, 0, 1)[0].Page);
        Assert.Equal((60, true), (Plan(3, 40, 1, 2)[0].Page, Plan(3, 40, 1, 2)[0].Whole));
        // Chapter 1 is not read, and page 40 would mark it so.
        Assert.Empty(Plan(2, 0));
        // Kavita is further along already.
        Assert.Empty(Plan(1, 35));
    }

    [Fact]
    public void An_unread_extra_without_a_chapter_mark_does_not_hold_the_chapters_before_it_back()
    {
        var boundaries = new Dictionary<int, VolumeChapterProgress.ChapterFileBoundaries> { [1] = new(60, [(1m, 0), (2m, 20)]) };

        var target = Assert.Single(For([Volume(1, Chapter(11, Loose, 60))],
            [InFile(1, 1, 1), InFile(2, 2, 1), InFile(3, null, 1)], new HashSet<int> { 1, 2 }, boundaries));

        Assert.Equal((59, false), (target.Page, target.Whole));
    }

    [Fact]
    public void An_item_for_several_chapters_waits_until_all_of_them_are_read()
    {
        var range = Volume(Loose, new KavitaProgress.KavitaChapterDto(1, 3, 60, 0, false, 11));

        Assert.Empty(For([range], [Local(1, 1), Local(2, 2), Local(3, 3)], new HashSet<int> { 1 }));
        Assert.Equal(11, Assert.Single(For([range], [Local(1, 1, completed: true), Local(2, 2, completed: true), Local(3, 3)],
            new HashSet<int> { 3 })).ChapterId);
    }

    [Fact]
    public void A_single_one_shot_is_the_single_special_kavita_has()
    {
        var shot = new LocalChapter(1, null, null, "en", true, 1, null, false);
        var special = Volume(100000, Chapter(11, Loose, 40, special: true));

        Assert.Equal(11, Assert.Single(For([special], [shot], new HashSet<int> { 1 })).ChapterId);
        Assert.Empty(For([special, Volume(Loose, Chapter(12, 1))], [shot], new HashSet<int> { 1 }));
        Assert.Empty(For([special], [shot, Local(2, 1)], new HashSet<int> { 1 }));
    }

    [Fact]
    public void Chapter_zero_is_sent()
    {
        Assert.Equal(10, Assert.Single(For([Volume(Loose, Chapter(10, 0), Chapter(11, 1))],
            [Local(1, 0), Local(2, 1)], new HashSet<int> { 1 })).ChapterId);
    }
}
