using Maki.Api.Services;
using Maki.Core.Entities;

namespace Maki.Api.Tests;

public class ContinueReadingServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private int Seed(int seriesId, decimal number, int? volume, bool downloaded = true, string language = "en",
        bool wanted = true)
    {
        using var db = _db.NewContext();
        ChapterFile? file = null;
        if (downloaded)
        {
            file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{number}-{volume}-{language}.cbz" };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
        }

        var chapter = new Chapter
        {
            SeriesId = seriesId, Number = number, Volume = volume, Language = language, ChapterFileId = file?.Id,
            Wanted = wanted,
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private void Read(int seriesId, int chapterId)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = 1, SeriesId = seriesId, ChapterId = chapterId, PageCount = 20, Completed = true
        });
        db.SaveChanges();
    }

    private async Task<int?> Next(int seriesId) =>
        (await new ContinueReadingService(_db.NewContext()).NextForAsync(seriesId, CancellationToken.None))?.ChapterId;

    private int SeedVolume(int seriesId, int volume, string language = "en")
    {
        using var db = _db.NewContext();
        var chapter = new Chapter
        {
            SeriesId = seriesId, Volume = volume, Language = language,
            ChapterFile = new ChapterFile { SeriesId = seriesId, RelativePath = $"v{volume}-{language}.cbz" },
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    // Chapter 1 to 3 in volume 1 and again in volume 2, and a newer one without a volume.
    [Fact]
    public async Task Numbers_that_start_over_are_read_one_volume_after_the_other()
    {
        var seriesId = _db.SeedSeries();
        var second = new[] { Seed(seriesId, 1, 2), Seed(seriesId, 2, 2), Seed(seriesId, 3, 2) };
        var newest = Seed(seriesId, 1, null);
        var first = new[] { Seed(seriesId, 1, 1), Seed(seriesId, 2, 1), Seed(seriesId, 3, 1) };

        foreach (var chapter in first.Concat(second).Append(newest))
        {
            Assert.Equal(chapter, await Next(seriesId));
            Read(seriesId, chapter);
        }

        Assert.Null(await Next(seriesId));
    }

    [Fact]
    public async Task What_is_left_of_a_series_that_starts_over_counts_every_volume()
    {
        var seriesId = _db.SeedSeries();
        foreach (var volume in new[] { 1, 2 })
        {
            Seed(seriesId, 2, volume);
            Seed(seriesId, 3, volume);
        }

        Read(seriesId, Seed(seriesId, 1, 1));
        Seed(seriesId, 1, 2);

        Assert.Equal(5, (await UnreadOnDisk.CountAsync(_db.NewContext(), 1, [seriesId], CancellationToken.None))[seriesId]);
    }

    [Fact]
    public async Task Numbers_that_start_over_go_on_from_the_furthest_volume_and_count_what_was_passed()
    {
        var seriesId = _db.SeedSeries();
        Seed(seriesId, 1, 1);
        Seed(seriesId, 2, 1);
        var one = Seed(seriesId, 1, 2);
        var two = Seed(seriesId, 2, 2);
        var copy = Seed(seriesId, 1, 2, language: "de");
        Read(seriesId, one);

        var next = await new ContinueReadingService(_db.NewContext()).NextForAsync(seriesId, CancellationToken.None);

        // Volume 1's chapter 1 is not read, the German copy of volume 2's is.
        Assert.Equal((two, 3), (next!.ChapterId, next.UnreadChapters));
        Assert.DoesNotContain(copy, next.UnreadChapterIds);
        Assert.Contains(next.Previous!.ChapterId, new[] { one, copy });
    }

    [Fact]
    public async Task Starting_at_a_later_whole_volume_goes_on_from_there()
    {
        var seriesId = _db.SeedSeries();
        SeedVolume(seriesId, 1);
        Read(seriesId, SeedVolume(seriesId, 2));
        var three = SeedVolume(seriesId, 3);

        Assert.Equal(three, await Next(seriesId));
    }

    [Fact]
    public async Task A_whole_volume_read_in_one_language_is_read()
    {
        var seriesId = _db.SeedSeries();
        SeedVolume(seriesId, 1, "es");
        Read(seriesId, SeedVolume(seriesId, 1));
        Assert.Null(await Next(seriesId));

        SeedVolume(seriesId, 2, "es");
        var two = SeedVolume(seriesId, 2);
        Assert.Equal(two, await Next(seriesId));
    }

    [Fact]
    public async Task Going_back_to_the_start_keeps_the_language_read_later_on()
    {
        var seriesId = _db.SeedSeries();
        Seed(seriesId, 1, null, language: "es");
        var one = Seed(seriesId, 1, null);
        Read(seriesId, Seed(seriesId, 5, null));
        Read(seriesId, Seed(seriesId, 6, null));

        Assert.Equal(one, await Next(seriesId));
    }

    [Fact]
    public async Task A_volumes_chapter_zero_is_not_offered_before_chapter_one()
    {
        var seriesId = _db.SeedSeries();
        Seed(seriesId, 0, 9);
        var first = Seed(seriesId, 1, 1);
        Seed(seriesId, 103, 9, downloaded: false);

        Assert.Equal(first, await Next(seriesId));
    }

    [Fact]
    public async Task A_volumes_chapter_zero_comes_after_the_previous_volume()
    {
        var seriesId = _db.SeedSeries();
        var zero = Seed(seriesId, 0, 9);
        Read(seriesId, Seed(seriesId, 1, 1));
        Read(seriesId, Seed(seriesId, 102, 8));
        Seed(seriesId, 103, 9);

        Assert.Equal(zero, await Next(seriesId));
    }

    [Fact]
    public async Task A_volume_only_entry_read_mid_series_is_not_the_readers_place()
    {
        var seriesId = _db.SeedSeries();
        var first = Seed(seriesId, 1, 1);
        Seed(seriesId, 2, 1);
        Seed(seriesId, 3, null);
        Seed(seriesId, 4, null);
        Seed(seriesId, 5, null);
        Seed(seriesId, 9, 3);
        Seed(seriesId, 10, 3);
        Read(seriesId, Seed(seriesId, 0, 2));

        Assert.Equal(first, await Next(seriesId));
    }

    [Fact]
    public async Task Another_languages_copy_of_the_last_read_chapter_is_not_next()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 5, null));
        Seed(seriesId, 5, null, language: "es");
        var six = Seed(seriesId, 6, null);

        Assert.Equal(six, await Next(seriesId));
    }

    [Fact]
    public async Task The_next_chapter_is_the_copy_in_the_language_being_read()
    {
        var seriesId = _db.SeedSeries();
        Seed(seriesId, 5, null, language: "es");
        Seed(seriesId, 6, null, language: "es");
        Read(seriesId, Seed(seriesId, 5, 1));
        var six = Seed(seriesId, 6, 1);

        Assert.Equal(six, await Next(seriesId));
    }

    [Fact]
    public async Task A_series_read_through_in_one_language_is_finished_whatever_else_is_downloaded()
    {
        var seriesId = _db.SeedSeries();
        for (var n = 1; n <= 3; n++)
        {
            Read(seriesId, Seed(seriesId, n, null));
            Seed(seriesId, n, null, language: "es");
        }

        Assert.Null(await Next(seriesId));
    }

    [Fact]
    public async Task Another_languages_copies_do_not_count_as_unread()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 1, null));
        Seed(seriesId, 1, null, language: "es");
        Seed(seriesId, 2, null);

        var next = await new ContinueReadingService(_db.NewContext()).NextForAsync(seriesId, CancellationToken.None);

        Assert.Equal(1, next!.UnreadChapters);
    }

    [Fact]
    public async Task Another_languages_copy_with_a_different_volume_still_counts_as_read()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 5, 1));
        Seed(seriesId, 5, null, language: "es");

        Assert.Null(await Next(seriesId));
    }

    private int[] SeedRange(int seriesId, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(n => Seed(seriesId, n, null)).ToArray();

    [Fact]
    public async Task A_stray_read_far_ahead_does_not_move_the_place()
    {
        var seriesId = _db.SeedSeries();
        foreach (var id in SeedRange(seriesId, 1, 10))
        {
            Read(seriesId, id);
        }

        var eleven = SeedRange(seriesId, 11, 49)[0];
        Read(seriesId, Seed(seriesId, 50, null));
        Seed(seriesId, 51, null);

        Assert.Equal(eleven, await Next(seriesId));
    }

    [Fact]
    public async Task Reading_on_from_a_jump_ahead_moves_the_place()
    {
        var seriesId = _db.SeedSeries();
        foreach (var id in SeedRange(seriesId, 1, 10))
        {
            Read(seriesId, id);
        }

        SeedRange(seriesId, 11, 49);
        Read(seriesId, Seed(seriesId, 50, null));
        Read(seriesId, Seed(seriesId, 51, null));
        var next = Seed(seriesId, 52, null);

        Assert.Equal(next, await Next(seriesId));
    }

    [Fact]
    public async Task A_bonus_chapter_read_does_not_move_the_place()
    {
        var seriesId = _db.SeedSeries();
        foreach (var id in SeedRange(seriesId, 1, 10))
        {
            Read(seriesId, id);
        }

        var eleven = SeedRange(seriesId, 11, 40)[0];
        Read(seriesId, Seed(seriesId, 37.5m, null));

        Assert.Equal(eleven, await Next(seriesId));
    }

    [Fact]
    public async Task A_bonus_chapter_between_reads_does_not_hold_the_place_back()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 1, null));
        Seed(seriesId, 1.5m, null);
        Read(seriesId, Seed(seriesId, 2, null));
        var three = Seed(seriesId, 3, null);

        Assert.Equal(three, await Next(seriesId));
    }

    [Fact]
    public async Task Starting_mid_series_offers_the_chapter_after_it()
    {
        var seriesId = _db.SeedSeries();
        SeedRange(seriesId, 1, 99);
        Read(seriesId, Seed(seriesId, 100, null));
        var next = Seed(seriesId, 101, null);

        Assert.Equal(next, await Next(seriesId));
    }

    [Fact]
    public async Task A_skipped_chapter_is_offered_once_everything_after_it_is_read()
    {
        var seriesId = _db.SeedSeries();
        var chapters = SeedRange(seriesId, 1, 10);
        foreach (var id in chapters.Where((_, i) => i != 3))
        {
            Read(seriesId, id);
        }

        Assert.Equal(chapters[3], await Next(seriesId));
    }

    [Fact]
    public async Task Skipped_early_chapters_are_offered_once_the_rest_is_read()
    {
        var seriesId = _db.SeedSeries();
        var chapters = SeedRange(seriesId, 1, 10);
        foreach (var id in chapters.Skip(5))
        {
            Read(seriesId, id);
        }

        Assert.Equal(chapters[0], await Next(seriesId));
    }

    [Fact]
    public async Task A_skipped_chapter_does_not_pull_the_reader_back_while_more_is_ahead()
    {
        var seriesId = _db.SeedSeries();
        var chapters = SeedRange(seriesId, 1, 11);
        foreach (var id in chapters.Take(10).Where((_, i) => i != 3))
        {
            Read(seriesId, id);
        }

        Assert.Equal(chapters[10], await Next(seriesId));
    }

    [Fact]
    public async Task A_special_with_wanted_off_is_never_offered_even_on_disk()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 1, 1));
        Seed(seriesId, 1.1m, 1, wanted: false);
        var two = Seed(seriesId, 2, 1);

        var next = await new ContinueReadingService(_db.NewContext()).NextForAsync(seriesId, CancellationToken.None);

        Assert.Equal(two, next?.ChapterId);
        Assert.Equal(1, next?.UnreadChapters);
    }

    [Fact]
    public async Task A_series_with_only_unwanted_chapters_left_has_nothing_next()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 1, 1));
        Seed(seriesId, 1.1m, 1, wanted: false);

        Assert.Null(await Next(seriesId));
    }

    [Fact]
    public async Task A_none_series_offers_chapters_whatever_their_switch()
    {
        var seriesId = _db.SeedSeries();
        using (var db = _db.NewContext())
        {
            db.Series.Find(seriesId)!.MonitorNewItems = NewChapterMonitorMode.None;
            db.SaveChanges();
        }

        var first = Seed(seriesId, 1, 1, wanted: false);

        Assert.Equal(first, await Next(seriesId));
    }

    private Task<NumberedChapter?> ByNumber(int seriesId, decimal number, int? volume = null, bool upTo = false) =>
        new ContinueReadingService(_db.NewContext()).ByNumberAsync(seriesId, number, volume, upTo, CancellationToken.None);

    [Fact]
    public async Task A_number_names_its_chapter_halves_included()
    {
        var seriesId = _db.SeedSeries();
        Seed(seriesId, 10, null);
        var half = Seed(seriesId, 10.5m, null);
        var missing = Seed(seriesId, 11, null, downloaded: false);

        Assert.Equal((half, "Ch.10.5", true), await ByNumber(seriesId, 10.5m) is { } a ? (a.ChapterId, a.Label, a.OnDisk) : default);
        Assert.Equal((missing, false), await ByNumber(seriesId, 11) is { } b ? (b.ChapterId, b.OnDisk) : default);
        Assert.Null(await ByNumber(seriesId, 12));
    }

    [Fact]
    public async Task A_number_that_comes_back_is_the_one_in_the_volume_being_read()
    {
        var seriesId = _db.SeedSeries();
        for (var volume = 1; volume <= 3; volume++)
        {
            for (var number = 1; number <= 5; number++)
            {
                var id = Seed(seriesId, number, volume);
                if (volume == 1 || (volume == 2 && number == 1))
                {
                    Read(seriesId, id);
                }
            }
        }

        Assert.Equal("Vol.2 Ch.4", (await ByNumber(seriesId, 4))?.Label);
        Assert.Equal("Vol.3 Ch.4", (await ByNumber(seriesId, 4, volume: 3))?.Label);
        Assert.Null(await ByNumber(seriesId, 4, volume: 7));
        // Volumes come before numbers there: the four after the one read in volume 2, then three of volume 3.
        Assert.Equal(7, (await ByNumber(seriesId, 3, volume: 3, upTo: true))?.UnreadUpTo?.Count);
    }

    [Fact]
    public async Task Up_to_a_number_leaves_out_what_is_read_or_not_on_disk()
    {
        var seriesId = _db.SeedSeries();
        Read(seriesId, Seed(seriesId, 1, null));
        var two = Seed(seriesId, 2, null);
        Seed(seriesId, 3, null, downloaded: false);
        var four = Seed(seriesId, 4, null);
        Seed(seriesId, 5, null);

        Assert.Equal([two, four], (await ByNumber(seriesId, 4, upTo: true))?.UnreadUpTo);
        Assert.Null((await ByNumber(seriesId, 4))?.UnreadUpTo);
    }

    [Fact]
    public async Task A_series_of_whole_volumes_answers_with_the_volume()
    {
        var seriesId = _db.SeedSeries();
        SeedVolume(seriesId, 1);
        var two = SeedVolume(seriesId, 2);

        Assert.Equal(two, (await ByNumber(seriesId, 2))?.ChapterId);
    }

    [Fact]
    public async Task Up_to_a_whole_volume_is_every_volume_up_to_it()
    {
        var seriesId = _db.SeedSeries();
        var one = SeedVolume(seriesId, 1);
        var two = SeedVolume(seriesId, 2);
        var three = SeedVolume(seriesId, 3);
        SeedVolume(seriesId, 4);
        Read(seriesId, one);

        Assert.Equal([two, three], (await ByNumber(seriesId, 3, upTo: true))!.UnreadUpTo!);
    }

    [Fact]
    public async Task A_number_prefers_the_copy_on_disk_in_the_language_read()
    {
        var seriesId = _db.SeedSeries();
        Seed(seriesId, 6, null, downloaded: false);
        Seed(seriesId, 6, null, language: "es");
        var english = Seed(seriesId, 6, null);
        Read(seriesId, Seed(seriesId, 5, null));

        Assert.Equal(english, (await ByNumber(seriesId, 6))?.ChapterId);
    }
}
