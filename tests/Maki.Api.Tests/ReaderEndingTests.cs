using System.IO.Compression;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Entities;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// What the reader's manifest and its live ending read tell the end screen: whether finishing this
/// chapter finishes the series, the reader's own pace, and the next chapter once it lands.
/// </summary>
public sealed class ReaderEndingTests : IDisposable
{
    private const int UserId = 1;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTime Now = new(2026, 11, 12, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-ending-" + Guid.NewGuid().ToString("N"));
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_configDir, true);
        }
        catch (IOException)
        {
        }
    }

    private int SeedSeries(SeriesStatus status, int? total = null)
    {
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = Path.Combine(_configDir, "library") };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        var series = new Series
        {
            Title = "S", SortTitle = "s", FolderName = "S", RootFolderId = folder.Id, Status = status, TotalChapters = total,
        };
        db.Series.Add(series);
        db.SaveChanges();
        return series.Id;
    }

    /// <summary>A chapter with a real archive on disk, or a wanted one with none yet.</summary>
    private int AddChapter(int seriesId, decimal number, bool onDisk = true)
    {
        using var db = _db.NewContext();
        int? fileId = null;
        if (onDisk)
        {
            var name = $"c{number}.cbz";
            var path = Path.Combine(_configDir, "library", "S", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                for (var page = 1; page <= 3; page++)
                {
                    using var entry = zip.CreateEntry($"{page:000}.png").Open();
                    entry.Write([0x89, 0x50, 0x4E, 0x47]);
                }
            }

            var file = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = $"S/{name}", Size = new FileInfo(path).Length,
                SourceName = "test", DateAdded = Now,
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            fileId = file.Id;
        }

        var chapter = new Chapter { SeriesId = seriesId, Number = number, ChapterFileId = fileId, Wanted = true };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private void Complete(int seriesId, int chapterId, int seconds = 0)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = UserId, SeriesId = seriesId, ChapterId = chapterId, PageCount = 3, Completed = true,
            ReadSeconds = seconds, StartedAt = Now, UpdatedAt = Now,
        });
        db.SaveChanges();
    }

    private void SeedFinished(int seriesId)
    {
        using var db = _db.NewContext();
        db.ReadingStates.Add(new ReadingState
        {
            UserId = UserId, SeriesId = seriesId, Title = "S", Finished = true, MaxChapter = 2,
            LastProgressAt = Now, UpdatedAt = Now,
        });
        db.SaveChanges();
    }

    private ReaderController Controller(MakiDbContext db) => new(
        new TestLocalizer(), db,
        new ReaderService(db, _archives, null!, null!, new ReadingSessionService(db), NullLogger<ReaderService>.Instance),
        null!, null!, new ReadingProfileService(db, new UserSettingsService(db, new TestCurrentUser(UserId))),
        null!, null!, new AppPaths(_configDir), new TestCurrentUser(UserId), null!, new FakeAppSettings())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private async Task<IActionResult> OpenAsync(int chapterId, bool allRootFolders = true)
    {
        using var db = _db.NewContext(UserId, allRootFolders);
        return await Controller(db).Manifest(
            chapterId, new EnhanceAvailability(new FakeAppSettings(), null!),
            new CreditStore(_db.ScopeFactory(), new Maki.Api.Services.Ocr.PageTextReader(NullLogger<Maki.Api.Services.Ocr.PageTextReader>.Instance, "missing"), NullLogger<CreditStore>.Instance),
            new ReadingTimeEstimateService(db), default);
    }

    private async Task<JsonElement> ManifestAsync(int chapterId) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await OpenAsync(chapterId)).Value, Web);

    private async Task<JsonElement> RefusalAsync(int chapterId, bool allRootFolders = true) =>
        JsonSerializer.SerializeToElement(
            Assert.IsType<NotFoundObjectResult>(await OpenAsync(chapterId, allRootFolders)).Value, Web);

    [Fact]
    public async Task A_chapter_without_a_file_names_itself_and_the_next_one_on_disk()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        AddChapter(series, 1);
        var missing = AddChapter(series, 2, onDisk: false);
        AddChapter(series, 3, onDisk: false);
        var next = AddChapter(series, 4);

        var refusal = await RefusalAsync(missing);

        Assert.Equal("error.reader.chapterNotReadable", refusal.GetProperty("code").GetString());
        Assert.Equal(series, refusal.GetProperty("seriesId").GetInt32());
        Assert.Equal("S", refusal.GetProperty("seriesTitle").GetString());
        Assert.Equal("Ch.2", refusal.GetProperty("label").GetString());
        Assert.False(refusal.GetProperty("hasFile").GetBoolean());
        Assert.Equal(next, refusal.GetProperty("nextChapterId").GetInt32());
        Assert.Equal("Ch.4", refusal.GetProperty("nextChapterLabel").GetString());
    }

    [Fact]
    public async Task The_manifest_names_the_chapter_and_the_number_before_it()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var first = AddChapter(series, 1.5m);
        var second = AddChapter(series, 2);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == first).Title = "(1r0n)";
            db.Chapters.Single(c => c.Id == second).Title = "The Lantern";
            db.SaveChanges();
        }

        var opening = await ManifestAsync(first);
        Assert.Equal(JsonValueKind.Null, opening.GetProperty("title").ValueKind);
        Assert.Equal(JsonValueKind.Null, opening.GetProperty("previousChapterNumber").ValueKind);
        var after = await ManifestAsync(second);
        Assert.Equal("The Lantern", after.GetProperty("title").GetString());
        Assert.Equal(1.5m, after.GetProperty("previousChapterNumber").GetDecimal());
    }

    [Fact]
    public async Task A_chapter_whose_file_is_gone_says_it_had_one_and_has_no_next_at_the_end()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var last = AddChapter(series, 1);
        File.Delete(Path.Combine(_configDir, "library", "S", "c1.cbz"));

        var refusal = await RefusalAsync(last);

        Assert.True(refusal.GetProperty("hasFile").GetBoolean());
        Assert.Equal(JsonValueKind.Null, refusal.GetProperty("nextChapterId").ValueKind);
    }

    /// <summary>An answer that differed would tell someone without the folder that the chapter exists.</summary>
    [Fact]
    public async Task A_chapter_the_caller_may_not_see_is_refused_like_one_that_does_not_exist()
    {
        var hidden = AddChapter(SeedSeries(SeriesStatus.Ongoing), 1, onDisk: false);

        var refusal = await RefusalAsync(hidden, allRootFolders: false);
        var unknown = await RefusalAsync(hidden + 1000, allRootFolders: false);

        Assert.Equal(unknown.GetRawText(), refusal.GetRawText());
        Assert.False(refusal.TryGetProperty("seriesId", out _));
    }

    private async Task<JsonElement> EndingAsync(int chapterId)
    {
        using var db = _db.NewContext(UserId);
        var result = await Controller(db).Ending(chapterId, default);
        return JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);
    }

    [Theory]
    [InlineData(SeriesStatus.Completed, 10, 10, true)]
    [InlineData(SeriesStatus.Completed, 10.5, 10, true)]
    [InlineData(SeriesStatus.Completed, 9, 10, false)]
    [InlineData(SeriesStatus.Completed, 0, 10, false)]
    [InlineData(SeriesStatus.Ongoing, 10, 10, false)]
    public void A_mark_closes_a_completed_series_at_its_last_numbered_chapter(
        SeriesStatus status, double mark, int highest, bool closes) =>
        Assert.Equal(closes, SeriesFinishRule.Closes(status, mark, highest));

    [Fact]
    public void A_series_with_no_numbered_chapter_never_closes() =>
        Assert.False(SeriesFinishRule.Closes(SeriesStatus.Completed, 5, null));

    [Fact]
    public async Task The_last_chapter_of_a_completed_series_finishes_it_and_an_earlier_one_does_not()
    {
        var series = SeedSeries(SeriesStatus.Completed);
        var first = AddChapter(series, 1);
        var last = AddChapter(series, 2);

        Assert.False((await ManifestAsync(first)).GetProperty("finishesSeries").GetBoolean());
        var manifest = await ManifestAsync(last);
        Assert.True(manifest.GetProperty("finishesSeries").GetBoolean());
        Assert.False(manifest.GetProperty("seriesFinished").GetBoolean());
    }

    [Fact]
    public async Task A_finished_series_says_so_in_the_manifest()
    {
        var series = SeedSeries(SeriesStatus.Completed);
        AddChapter(series, 1);
        var last = AddChapter(series, 2);
        SeedFinished(series);

        Assert.True((await ManifestAsync(last)).GetProperty("seriesFinished").GetBoolean());
    }

    [Theory]
    [InlineData("A lamp at the ferry landing", "A lamp at the ferry landing")]
    [InlineData("(1r0n)", null)]
    [InlineData(null, null)]
    public async Task The_manifest_carries_the_chapters_own_title_and_no_release_group_tag(string? stored, string? shown)
    {
        var chapter = AddChapter(SeedSeries(SeriesStatus.Ongoing), 1);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == chapter).Title = stored;
            db.SaveChanges();
        }

        Assert.Equal(shown, (await ManifestAsync(chapter)).GetProperty("title").GetString());
    }

    [Fact]
    public async Task The_manifest_carries_the_readers_pace_once_three_chapters_are_timed()
    {
        var series = SeedSeries(SeriesStatus.Ongoing, total: 20);
        var timed = new[] { 1, 2, 3 }.Select(n => AddChapter(series, n)).ToArray();
        var open = AddChapter(series, 4);

        Assert.Equal(JsonValueKind.Null, (await ManifestAsync(open)).GetProperty("readingPace").ValueKind);

        Complete(series, timed[0], 300);
        Complete(series, timed[1], 600);
        Complete(series, timed[2], 900);
        var pace = (await ManifestAsync(open)).GetProperty("readingPace");

        Assert.Equal(600, pace.GetProperty("chapterSeconds").GetInt32());
        Assert.Equal(20, pace.GetProperty("totalChapters").GetInt32());
        Assert.Equal("paged", pace.GetProperty("style").GetString());
    }

    [Fact]
    public async Task The_ending_names_a_next_chapter_the_moment_one_lands()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var current = AddChapter(series, 1);
        var upcoming = AddChapter(series, 2, onDisk: false);

        var before = await EndingAsync(current);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("nextChapterId").ValueKind);
        Assert.Equal(2, before.GetProperty("seriesWantedCount").GetInt32());
        Assert.Equal(1, before.GetProperty("seriesChapterCount").GetInt32());

        using (var db = _db.NewContext())
        {
            var file = new ChapterFile
            {
                SeriesId = series, RelativePath = "S/c2.cbz", Size = 1, SourceName = "test", DateAdded = Now,
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Single(c => c.Id == upcoming).ChapterFileId = file.Id;
            db.SaveChanges();
        }

        var after = await EndingAsync(current);
        Assert.Equal(upcoming, after.GetProperty("nextChapterId").GetInt32());
        Assert.Equal(2, after.GetProperty("nextChapterNumber").GetDecimal());
        Assert.Equal(2, after.GetProperty("seriesChapterCount").GetInt32());
    }

    [Fact]
    public async Task A_downloaded_chapter_switched_off_is_not_counted_as_still_to_download()
    {
        var series = SeedSeries(SeriesStatus.Ongoing, total: 3);
        var first = AddChapter(series, 1);
        var off = AddChapter(series, 2);
        var last = AddChapter(series, 3);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == off).Wanted = false;
            db.SaveChanges();
        }

        Complete(series, first, 300);
        Complete(series, last, 600);
        var ending = await EndingAsync(last);
        Assert.Equal(2, ending.GetProperty("seriesChapterCount").GetInt32());
        Assert.Equal(2, ending.GetProperty("seriesWantedCount").GetInt32());
    }

    [Fact]
    public async Task A_downloaded_chapter_switched_off_is_not_reported_as_missing()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var first = AddChapter(series, 1);
        var off = AddChapter(series, 2);
        AddChapter(series, 3, onDisk: false);
        var extra = AddChapter(series, 3.5m);
        var next = AddChapter(series, 4);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == off).Wanted = false;
            db.Chapters.Single(c => c.Id == extra).Wanted = false;
            db.SaveChanges();
        }

        foreach (var answer in new[] { await EndingAsync(first), await ManifestAsync(first) })
        {
            Assert.Equal(next, answer.GetProperty("nextChapterId").GetInt32());
            Assert.Equal([2], answer.GetProperty("passedOverOnDisk").EnumerateArray().Select(n => n.GetInt32()));
        }
    }

    [Fact]
    public async Task The_ending_counts_this_chapter_once_its_completing_write_has_landed()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var current = AddChapter(series, 1);
        AddChapter(series, 2);

        var before = await EndingAsync(current);
        Assert.False(before.GetProperty("completed").GetBoolean());
        Assert.Equal(0, before.GetProperty("seriesReadCount").GetInt32());

        Complete(series, current);
        var after = await EndingAsync(current);
        Assert.True(after.GetProperty("completed").GetBoolean());
        Assert.Equal(1, after.GetProperty("seriesReadCount").GetInt32());
    }

    [Fact]
    public async Task The_ending_reports_where_the_final_rating_stands()
    {
        var series = SeedSeries(SeriesStatus.Completed);
        var last = AddChapter(series, 1);
        SeedFinished(series);

        var asked = await EndingAsync(last);
        Assert.True(asked.GetProperty("finished").GetBoolean());
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("rating").ValueKind);
        Assert.False(asked.GetProperty("rateHintDismissed").GetBoolean());

        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = UserId, SeriesId = series, Rating = 9, RateHintDismissedAt = Now, UpdatedAt = Now,
            });
            db.SaveChanges();
        }

        var answered = await EndingAsync(last);
        Assert.Equal(9, answered.GetProperty("rating").GetInt32());
        Assert.True(answered.GetProperty("rateHintDismissed").GetBoolean());
    }

    [Fact]
    public async Task The_ending_hides_a_chapter_in_a_folder_the_reader_has_no_grant_for()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var chapter = AddChapter(series, 1);

        using var db = _db.NewContext(UserId, allRootFolders: false);
        var result = await Controller(db).Ending(chapter, default);

        Assert.IsNotType<OkObjectResult>(result);
    }

    private async Task<IActionResult> SetPageWidthAsync(int seriesId, int? width, int userId = UserId)
    {
        using var db = _db.NewContext(userId);
        return await Controller(db).SetSeriesPageWidth(seriesId, new SeriesPageWidthRequest(width), default);
    }

    [Fact]
    public async Task The_series_page_width_rides_on_every_chapters_manifest_until_cleared()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var first = AddChapter(series, 1);
        var second = AddChapter(series, 2);

        Assert.Equal(JsonValueKind.Null, (await ManifestAsync(first)).GetProperty("pageWidth").ValueKind);

        Assert.IsType<NoContentResult>(await SetPageWidthAsync(series, 720));
        Assert.Equal(720, (await ManifestAsync(first)).GetProperty("pageWidth").GetInt32());
        Assert.Equal(720, (await ManifestAsync(second)).GetProperty("pageWidth").GetInt32());

        Assert.IsType<NoContentResult>(await SetPageWidthAsync(series, null));
        Assert.Equal(JsonValueKind.Null, (await ManifestAsync(second)).GetProperty("pageWidth").ValueKind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20001)]
    public async Task A_page_width_no_page_could_have_is_refused(int width)
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var chapter = AddChapter(series, 1);

        Assert.IsNotType<NoContentResult>(await SetPageWidthAsync(series, width));
        Assert.Equal(JsonValueKind.Null, (await ManifestAsync(chapter)).GetProperty("pageWidth").ValueKind);
    }

    [Fact]
    public async Task The_page_width_belongs_to_the_reader_who_set_it()
    {
        var series = SeedSeries(SeriesStatus.Ongoing);
        var chapter = AddChapter(series, 1);

        var other = _db.SeedUser("other");
        Assert.IsType<NoContentResult>(await SetPageWidthAsync(series, 800, userId: other));
        Assert.Equal(JsonValueKind.Null, (await ManifestAsync(chapter)).GetProperty("pageWidth").ValueKind);
    }
}
