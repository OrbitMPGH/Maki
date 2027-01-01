using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Sources.Tapas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Tapas chapters titled "3. Name" were stored under their place in the site's list, extras counted in.
/// The repair moves each row to the number in its title, so the next sync finds every file where it left it.
/// </summary>
public sealed class TapasChapterRenumberRepairTests : IDisposable
{
    private static readonly string[] Titles = ["1. The Tunnel", "2. My Life", "Fan Art Contest!", "3. Beast", "Side Story Ep. 1", "4. Home"];
    private static readonly decimal?[] Fixed = [1, 2, null, 3, null, 4];

    private readonly TestDb _db = new();
    private readonly RecordingInbox _inbox = new();

    public void Dispose() => _db.Dispose();

    private TapasChapterRenumberRepairService Service() =>
        new(_db.NewContext(), NullLogger<TapasChapterRenumberRepairService>.Instance, _inbox);

    private static SourceMapping Mapping(string source) => new()
    {
        SourceName = source, SourceSeriesId = "1", Url = $"https://{source}.test/1", Enabled = true
    };

    /// <summary>A series as it was synced before: numbered by place, each chapter downloaded from Tapas.</summary>
    private int SeedOld(string[]? titles = null, string fileSource = "tapas", string? otherSources = null, bool linkOthers = true)
    {
        var seriesId = _db.SeedSeries("Test", mappings: otherSources is null ? [Mapping("tapas")] : [Mapping("tapas"), Mapping(otherSources)]);
        using var db = _db.NewContext();
        var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "tapas").Id;
        foreach (var (title, i) in (titles ?? Titles).Select((t, i) => (t, i)))
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = i + 1, NumberRaw = title, Title = title, Language = "en",
                ChapterFile = new ChapterFile { SeriesId = seriesId, RelativePath = $"{i + 1}.cbz", SourceName = fileSource },
                SourceLinks = [new ChapterSourceLink { SourceMappingId = mappingId, SourceChapterId = $"{100 + i}", NumberRaw = title, Title = title }]
            });
        }

        db.SaveChanges();
        if (otherSources is not null && linkOthers)
        {
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                ChapterId = db.Chapters.First().Id, SourceChapterId = "x",
                SourceMappingId = db.SourceMappings.Single(m => m.SourceName == otherSources).Id
            });
            db.SaveChanges();
        }

        return seriesId;
    }

    /// <summary>Gives the rows these numbers, oldest first, with the unnumbered ones as one-shots.</summary>
    private void SetNumbers(IReadOnlyList<decimal?> numbers) => Change(db =>
    {
        foreach (var (row, number) in db.Chapters.OrderBy(c => c.Id).ToList().Zip(numbers))
        {
            (row.Number, row.IsOneShot) = (number, number is null);
        }
    });

    /// <summary>Number and title of each chapter that has a file, in the order the episodes came out.</summary>
    private List<(decimal? Number, string? Title, string File)> Rows(int seriesId)
    {
        using var db = _db.NewContext();
        return [.. db.Chapters.Include(c => c.ChapterFile).Where(c => c.SeriesId == seriesId).OrderBy(c => c.Id).AsEnumerable()
            .Select(c => (c.Number, c.Title, c.ChapterFile?.RelativePath ?? ""))];
    }

    private void Change(Action<Maki.Data.MakiDbContext> change)
    {
        using var db = _db.NewContext();
        change(db);
        db.SaveChanges();
    }

    [Fact]
    public async Task Rows_take_the_number_in_their_title_and_keep_their_file()
    {
        var series = SeedOld();

        Assert.Equal((4, 1, 0), await Service().RepairAsync());

        var rows = Rows(series);
        Assert.Equal(Fixed, rows.Select(r => r.Number));
        Assert.Equal(Titles, rows.Select(r => r.Title));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"{i}.cbz"), rows.Select(r => r.File));
        using var db = _db.NewContext();
        Assert.Equal(2, db.Chapters.Count(c => c.IsOneShot));
    }

    [Fact]
    public async Task The_next_sync_finds_every_repaired_row_and_adds_only_the_new_chapter()
    {
        var series = SeedOld();
        await Service().RepairAsync();

        string[] now = [.. Titles, "5. New"];
        var numbers = TapasSource.DottedNumbers(now)!;
        var source = new FakeSource
        {
            Name = "tapas",
            OnListChapters = _ =>
            [
                .. now.Select((title, i) => new SourceChapter(
                    "tapas", "1", $"{100 + i}", title, numbers[i], null, title, "en", null))
            ]
        };
        var sync = new ChapterSyncService(
            _db.NewContext(), new SourceRegistry([source]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance);
        await sync.SyncSeriesAsync(series);

        var rows = Rows(series);
        Assert.Equal([.. Fixed, 5], rows.Select(r => r.Number));
        Assert.Equal([.. Enumerable.Range(1, 6).Select(i => $"{i}.cbz"), ""], rows.Select(r => r.File));
        using var db = _db.NewContext();
        Assert.Equal(0, db.Chapters.Count(c => c.DelistedAt != null));
    }

    [Fact]
    public async Task A_prologue_that_never_had_a_number_stays_first()
    {
        var series = SeedOld(["Prologue", "1. A", "Notice", "2. B"]);
        Change(db =>
        {
            var rows = db.Chapters.OrderBy(c => c.Id).ToList();
            rows[0].IsOneShot = true;
            foreach (var row in rows)
            {
                row.Number = row.Number == 1 ? null : row.Number - 1;
            }
        });

        await Service().RepairAsync();

        Assert.Equal([null, 1m, null, 2m], Rows(series).Select(r => r.Number));
    }

    [Theory]
    [InlineData("Episode 1", "Episode 2")]
    [InlineData("The Beginning", "A Storm")]
    [InlineData("1. A", "2. B")]
    public async Task Series_whose_numbers_are_right_are_untouched(string first, string second)
    {
        var series = SeedOld([first, second]);

        Assert.Equal((0, 0, 0), await Service().RepairAsync());
        Assert.Equal([1m, 2m], Rows(series).Select(r => r.Number));
    }

    [Fact]
    public async Task A_series_with_another_source_is_skipped()
    {
        var series = SeedOld(otherSources: "mangadex");

        Assert.Equal((0, 0, 1), await Service().RepairAsync());
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (decimal?)i), Rows(series).Select(r => r.Number));
    }

    [Fact]
    public async Task A_second_source_that_lists_nothing_does_not_hold_the_repair_back()
    {
        var series = SeedOld(otherSources: "mangadex", linkOthers: false);

        await Service().RepairAsync();

        Assert.Equal(Fixed, Rows(series).Select(r => r.Number));
    }

    [Theory]
    [InlineData(1, "1", "2. The Storm", "3. Home")]
    [InlineData(2, "Episode 1", "Episode 2", "1. Bonus")]
    public async Task A_series_numbered_by_its_titles_is_untouched(int numbered, params string[] titles)
    {
        var series = SeedOld(titles);
        List<decimal?> before = [.. titles.Select((_, i) => i < numbered ? i + 1 : (decimal?)null)];
        SetNumbers(before);

        Assert.Equal((0, 0, 0), await Service().RepairAsync());
        Assert.Equal(before, Rows(series).Select(r => r.Number));
    }

    [Fact]
    public async Task A_numbered_prologue_stops_being_a_one_shot()
    {
        var series = SeedOld(["1. Prologue", "2. A", "3. B"]);
        SetNumbers([null, 1, 2]);

        await Service().RepairAsync();

        Assert.Equal([1m, 2m, 3m], Rows(series).Select(r => r.Number));
        using var db = _db.NewContext();
        Assert.Equal(0, db.Chapters.Count(c => c.IsOneShot));
    }

    [Fact]
    public async Task Extras_of_one_title_stay_apart()
    {
        var series = SeedOld(["1. A", "Notice", "2. B", "Notice", "3. C"]);

        await Service().RepairAsync();

        Assert.Equal(["1. A", "Notice", "2. B", "Notice (2)", "3. C"], Rows(series).Select(r => r.Title));
    }

    [Fact]
    public async Task A_chapter_tapas_took_down_does_not_hold_a_later_episodes_number()
    {
        var series = SeedOld(["1. A", "Notice", "2. B", "3. Gone"]);
        Change(db => db.ChapterSourceLinks.Remove(db.ChapterSourceLinks.Single(l => l.Title == "3. Gone")));

        await Service().RepairAsync();

        Assert.Equal((null, "3. Gone", "4.cbz"), Rows(series)[^1]);
    }

    [Fact]
    public async Task Nor_does_one_without_a_file()
    {
        var series = SeedOld(["1. A", "Notice", "2. B", "3. Gone"]);
        Change(db =>
        {
            db.ChapterSourceLinks.Remove(db.ChapterSourceLinks.Single(l => l.Title == "3. Gone"));
            var gone = db.Chapters.Single(c => c.Title == "3. Gone");
            db.ChapterFiles.Remove(db.ChapterFiles.Single(f => f.Id == gone.ChapterFileId));
            gone.ChapterFileId = null;
        });

        await Service().RepairAsync();

        Assert.Equal((null, "3. Gone", ""), Rows(series)[^1]);
    }

    /// <summary>Reads the first chapters of the list for a user, and stores a mark.</summary>
    private void Read(int series, int userId, int chapters, double mark) => Change(db =>
    {
        foreach (var chapter in db.Chapters.Where(c => c.SeriesId == series).OrderBy(c => c.Id).Take(chapters))
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = userId, SeriesId = series, ChapterId = chapter.Id, Completed = true, PageCount = 10,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        }

        db.ReadingStates.Add(new ReadingState { UserId = userId, SeriesId = series, Title = "Test", MaxChapter = mark, UpdatedAt = DateTime.UtcNow });
    });

    [Fact]
    public async Task Each_readers_mark_moves_with_the_chapter_it_stood_on()
    {
        for (var i = 0; i < 4; i++) _db.SeedUser($"reader{i}");
        var series = SeedOld();
        Read(series, userId: 1, chapters: 4, mark: 4);
        Read(series, userId: 2, chapters: 5, mark: 5);
        Read(series, userId: 3, chapters: 4, mark: 40);
        Read(series, userId: 4, chapters: 0, mark: 6);

        await Service().RepairAsync();

        // User 3 and 4 have marks from somewhere else: a tracker, or Kavita.
        using var db = _db.NewContext();
        Assert.Equal([3d, 3d, 40d, 6d], db.ReadingStates.OrderBy(r => r.UserId).Select(r => r.MaxChapter));
        // The last episode is chapter 4 now, which Kavita and the trackers still call read.
        var last = db.Chapters.Single(c => c.Number == 4).Id;
        Assert.Equal([(1, last), (2, last)], db.ChapterProgress.Where(p => p.UnreadAt != null && !p.Completed)
            .OrderBy(p => p.UserId).AsEnumerable().Select(p => (p.UserId, p.ChapterId)));
        // It does not make the series look just read.
        Assert.All(db.ChapterProgress.AsEnumerable().GroupBy(p => p.UserId), reader => Assert.Equal(
            reader.Where(p => p.Completed).Max(p => p.UpdatedAt), reader.Max(p => p.UpdatedAt)));
    }

    [Fact]
    public async Task A_chapter_that_got_the_number_of_a_skipped_extra_is_kept_unread()
    {
        _db.SeedUser("reader");
        var series = SeedOld(["Notice", "1. A", "Notice", "2. B", "3. C", "4. D", "5. E"]);
        Read(series, userId: 1, chapters: 4, mark: 4);
        Change(db => db.ChapterProgress.RemoveRange(db.ChapterProgress.Where(p => db.Chapters.Any(c => c.Id == p.ChapterId && c.Title == "Notice"))));

        await Service().RepairAsync();

        using var db = _db.NewContext();
        Assert.Equal(["3. C", "4. D"], db.ChapterProgress.Where(p => p.UnreadAt != null)
            .Join(db.Chapters, p => p.ChapterId, c => c.Id, (_, c) => c.Title).AsEnumerable().Order());
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task With_kavita_a_renumbered_series_is_held_until_its_files_are_rewritten(bool kavita, bool files, bool held)
    {
        if (kavita)
        {
            _db.SetConfig((SettingKeys.KavitaUrl, "http://kavita.test"), (SettingKeys.KavitaApiKey, "key"));
        }

        var series = SeedOld();
        if (!files)
        {
            Change(db =>
            {
                foreach (var chapter in db.Chapters) chapter.ChapterFileId = null;
                db.ChapterFiles.RemoveRange(db.ChapterFiles);
            });
        }

        _db.SeedUser("reader");
        Read(series, userId: 1, chapters: 4, mark: 4);
        await Service().RepairAsync();

        using var after = _db.NewContext();
        Assert.Equal(held, await KavitaNumberHold.MayBeOldAsync(after, series, 4, default));
        Assert.False(await KavitaNumberHold.MayBeOldAsync(after, series, 5, default));
        Assert.Equal(held, await KavitaNumberHold.HoldsAsync(after, series, default));
        // Without Kavita the files still need rewriting, and the message is the only thing that names the series.
        (string, int?)[] told = !files ? [] : [(held ? "inbox.tapas.kavitaPaused" : "inbox.tapas.renumbered", series)];
        Assert.Equal(told,
            _inbox.Raised.Select(r => (r.Message.Key, r.Message.SeriesId)));
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("file")]
    [InlineData("taken")]
    [InlineData("fold")]
    public async Task A_series_the_repair_could_get_wrong_is_skipped_whole(string why)
    {
        var series = SeedOld(fileSource: why == "file" ? "manual" : "tapas");
        Change(db =>
        {
            var rows = db.Chapters.OrderBy(c => c.Id).ToList();
            switch (why)
            {
                case "edited":
                    rows[0].EditedAt = DateTime.UtcNow;
                    break;
                case "taken":
                    // Chapter 4 exists without Tapas behind it.
                    db.ChapterSourceLinks.Remove(db.ChapterSourceLinks.Single(l => l.ChapterId == rows[3].Id));
                    break;
                case "fold":
                    db.ChapterFolds.Add(new ChapterFold
                    {
                        SeriesId = series, SourceMappingId = db.SourceMappings.Single().Id, Floor = 1
                    });
                    break;
            }
        });

        Assert.Equal((0, 0, 1), await Service().RepairAsync());
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (decimal?)i), Rows(series).Select(r => r.Number));
        var told = Assert.Single(_inbox.Raised);
        Assert.Equal(("inbox.tapas.notRenumbered", (int?)series), (told.Message.Key, told.Message.SeriesId));
    }

    [Fact]
    public async Task It_runs_once()
    {
        await Service().RunOnceAsync();
        var series = SeedOld();

        await Service().RunOnceAsync();

        Assert.Equal(6m, Rows(series)[^1].Number);
        using var db = _db.NewContext();
        Assert.Equal(1, db.AppConfig.Count(c => c.Key == TapasChapterRenumberRepairService.MarkerKey));
    }
}
