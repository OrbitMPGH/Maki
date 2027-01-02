using Maki.Api.Jobs;
using Maki.Core.Entities;

namespace Maki.Api.Tests;

/// <summary>
/// <see cref="SmartDownloadJob.SeriesNeedingTopUpAsync"/> is the eligibility gate the job runs
/// before topping anything up. A Smart series nobody has read is due only for its first batch; after
/// that, it is due once the downloaded-but-unread backlog past the reader has shrunk to the limit.
/// </summary>
public class SeriesNeedingTopUpTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private int SeedDownloaded(int seriesId, params decimal[] numbers) =>
        SeedDownloaded(seriesId, numbers, unwanted: []);

    private int SeedDownloaded(int seriesId, decimal[] numbers, decimal[] unwanted)
    {
        using var db = _db.NewContext();
        foreach (var n in numbers)
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"ch-{n}.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId,
                Number = n,
                Language = "en",
                Wanted = !unwanted.Contains(n),
                ChapterFileId = file.Id,
            });
        }
        db.SaveChanges();
        return seriesId;
    }

    private void SeedReadingState(int seriesId, double maxChapter)
    {
        using var db = _db.NewContext();
        db.ReadingStates.Add(new ReadingState
        {
            UserId = 1,
            KavitaSeriesId = seriesId, SeriesId = seriesId, Title = "t", MaxChapter = maxChapter, UpdatedAt = DateTime.UtcNow
        });
        db.SaveChanges();
    }

    private async Task<List<int>> Due(int limit = 5)
    {
        using var db = _db.NewContext();
        var due = await SmartDownloadJob.SeriesNeedingTopUpAsync(db, limit, CancellationToken.None);
        return due.Select(t => t.Series.Id).ToList();
    }

    [Fact]
    public async Task Not_due_without_reading_once_something_is_on_disk()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedDownloaded(id, 1m, 2m, 3m);

        Assert.DoesNotContain(id, await Due());
    }

    /// <summary>
    /// A new Smart series used to wait for a reading state and a downloaded chapter before its first
    /// batch, so one added and never touched by hand downloaded nothing at all.
    /// </summary>
    [Fact]
    public async Task A_new_series_with_nothing_read_or_downloaded_gets_its_first_batch()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);

        using var db = _db.NewContext();
        var due = Assert.Single(await SmartDownloadJob.SeriesNeedingTopUpAsync(db, 5, CancellationToken.None));
        Assert.Equal(id, due.Series.Id);
        Assert.Null(due.After);
    }

    [Fact]
    public async Task A_library_import_still_owing_its_link_is_not_due()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart,
            configure: s => s.PendingImportLink = PendingImportLink.Link);

        Assert.DoesNotContain(id, await Due());
    }

    [Fact]
    public async Task Due_with_reading_and_nothing_downloaded_starting_after_the_reader()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedReadingState(id, maxChapter: 40);

        using var db = _db.NewContext();
        var due = Assert.Single(await SmartDownloadJob.SeriesNeedingTopUpAsync(db, 5, CancellationToken.None));
        Assert.Equal(id, due.Series.Id);
        Assert.Equal(40m, due.After);
    }

    /// <summary>Volumes 1 to 3 with chapters 1 to 3 each; the first <paramref name="onDisk"/> are downloaded and the first <paramref name="read"/> read.</summary>
    private (int Series, int[] Chapters) SeedRestarting(int onDisk, int read)
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        using var db = _db.NewContext();
        var chapters = (from v in Enumerable.Range(1, 3) from n in Enumerable.Range(1, 3)
            select new Chapter { SeriesId = id, Number = n, Volume = v, Language = "en", Wanted = true }).ToList();
        foreach (var chapter in chapters.Take(onDisk))
        {
            chapter.ChapterFile = new ChapterFile { SeriesId = id, RelativePath = $"{chapter.Volume}-{chapter.Number}.cbz", DateAdded = DateTime.UtcNow };
        }

        db.Chapters.AddRange(chapters);
        db.SaveChanges();
        db.ChapterProgress.AddRange(chapters.Take(read).Select(c => new ChapterProgress
        {
            UserId = 1, SeriesId = id, ChapterId = c.Id, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        }));
        db.SaveChanges();
        return (id, [.. chapters.Select(c => c.Id)]);
    }

    private async Task<List<int>?> Batch(int limit, int size)
    {
        using var db = _db.NewContext();
        var due = (await SmartDownloadJob.SeriesNeedingTopUpAsync(db, limit, CancellationToken.None)).SingleOrDefault();
        if (due is null)
        {
            return null;
        }

        var all = db.Chapters.Where(c => c.SeriesId == due.Series.Id).ToList();
        return Chapter.NextWanted(SmartDownloadJob.Ahead(all, due.After, due.AfterVolume, due.Read), size, byVolume: Chapter.NumbersRestart(all));
    }

    [Fact]
    public async Task Numbers_that_start_over_in_each_volume_are_topped_up_one_volume_after_the_other()
    {
        // Volume 1 and chapter 1 of volume 2 are read: chapter 1 is the mark's number, not the reader's place.
        var (id, c) = SeedRestarting(onDisk: 5, read: 4);
        SeedReadingState(id, maxChapter: 3);

        Assert.Equal([c[5], c[6], c[7]], await Batch(limit: 1, size: 3));
        Assert.Null(await Batch(limit: 0, size: 3));
    }

    [Fact]
    public async Task A_reader_who_went_through_the_volumes_side_by_side_still_gets_the_rest_of_each()
    {
        var (id, c) = SeedRestarting(onDisk: 0, read: 0);
        SeedReadingState(id, maxChapter: 1);
        Finish(id, c[0], c[3], c[6]);

        Assert.Equal([c[1], c[2], c[4], c[5], c[7], c[8]], await Batch(limit: 5, size: 10));
    }

    [Fact]
    public async Task A_volume_nobody_began_is_behind_the_one_they_read()
    {
        var (id, c) = SeedRestarting(onDisk: 0, read: 0);
        SeedReadingState(id, maxChapter: 1);
        Finish(id, c[3]);

        Assert.Equal([c[4], c[5], c[6], c[7], c[8]], await Batch(limit: 5, size: 10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    [InlineData(2.5)]
    public async Task An_extra_without_a_volume_says_nothing_about_the_volumes(double number)
    {
        var (id, c) = SeedRestarting(onDisk: 0, read: 0);
        SeedReadingState(id, maxChapter: number > 1 ? 0 : number);
        int extra;
        using (var db = _db.NewContext())
        {
            var chapter = new Chapter { SeriesId = id, Number = (decimal)number, Language = "en", Wanted = true };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            extra = chapter.Id;
        }

        Assert.Equal(number < 1 ? extra : c[0], (await Batch(limit: 5, size: 10))![0]);
        Finish(id, extra);
        Assert.Equal(c, await Batch(limit: 5, size: 10));
    }

    private void Finish(int seriesId, params int[] chapterIds)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.AddRange(chapterIds.Select(id => new ChapterProgress
        {
            UserId = 1, SeriesId = seriesId, ChapterId = id, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        }));
        db.SaveChanges();
    }

    [Fact]
    public async Task Numbers_that_start_over_follow_the_marks_when_nothing_was_read_here()
    {
        var (id, c) = SeedRestarting(onDisk: 0, read: 0);
        SeedReadingState(id, maxChapter: 2);

        Assert.Equal([c[2], c[3]], await Batch(limit: 5, size: 2));
    }

    [Fact]
    public async Task A_chapter_mark_beside_whole_volumes_does_not_skip_the_next_volume()
    {
        var (id, c) = SeedRestarting(onDisk: 0, read: 0);
        using (var db = _db.NewContext())
        {
            // A whole-volume mark of 1 and the number its last chapter had.
            db.ReadingStates.Add(new ReadingState { UserId = 1, SeriesId = id, Title = "t", MaxChapter = 3, MaxVolume = 1, UpdatedAt = DateTime.UtcNow });
            // Listed without a volume: past every volume, so never behind the mark.
            db.Chapters.Add(new Chapter { SeriesId = id, Number = 2, Language = "en", Wanted = true });
            db.SaveChanges();
        }

        var batch = await Batch(limit: 5, size: 10);

        Assert.Equal(c[3..], batch![..6]);
        Assert.Equal(7, batch.Count);
    }

    [Fact]
    public void A_wall_in_one_volume_stops_the_volumes_after_it_when_the_numbers_start_over()
    {
        Chapter Ch(int id, int volume, decimal n) => new() { Id = id, Number = n, Volume = volume, Language = "en" };
        Chapter[] chapters = [Ch(1, 1, 1m), Ch(2, 1, 2m), Ch(3, 2, 1m), Ch(4, 2, 2m)];

        Assert.Equal([1, 2], SmartDownloadJob.BeforeWall(chapters, new HashSet<int> { 2 }, byVolume: true).Select(c => c.Id));
        Assert.Equal(4, SmartDownloadJob.BeforeWall(chapters, new HashSet<int>(), byVolume: true).Count());
    }

    [Fact]
    public void A_batch_skips_chapters_at_or_below_the_reader()
    {
        Chapter Ch(int id, decimal? n) => new() { Id = id, Number = n, Language = "en" };
        Chapter[] chapters = [Ch(1, 1m), Ch(2, 40m), Ch(3, 41m), Ch(4, 42m), Ch(5, null)];

        Assert.Equal([3, 4], Chapter.NextWanted(SmartDownloadJob.Ahead(chapters, 40m), 2));
        Assert.Equal([1, 2], Chapter.NextWanted(SmartDownloadJob.Ahead(chapters, null), 2));
        Assert.Equal([3, 4, 5], Chapter.NextWanted(SmartDownloadJob.Ahead(chapters, 40m), 10));
    }

    // A mark past decimal's range threw out of the whole run, so no Smart series got a top-up.
    [Fact]
    public async Task A_mark_outside_decimal_range_skips_only_its_series()
    {
        var broken = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedReadingState(broken, maxChapter: 1e30);
        var fine = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedReadingState(fine, maxChapter: 4);

        Assert.Equal([fine], await Due());
    }

    [Fact]
    public async Task Due_when_unread_backlog_is_within_limit()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedDownloaded(id, 1m, 2m, 3m, 4m, 5m);
        SeedReadingState(id, maxChapter: 3);

        Assert.Contains(id, await Due(limit: 2));
    }

    [Fact]
    public async Task Not_due_when_unread_backlog_exceeds_limit()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedDownloaded(id, 1m, 2m, 3m, 4m, 5m);
        SeedReadingState(id, maxChapter: 1);

        Assert.DoesNotContain(id, await Due(limit: 2));
    }

    /// <summary>
    /// Wanted is the only eligibility rule now, backlog included. A chapter the user doesn't want
    /// sitting downloaded-and-unread would otherwise hold the series permanently over the limit and
    /// silently stop every future top-up.
    /// </summary>
    [Fact]
    public async Task Unwanted_chapters_are_excluded_from_the_backlog()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedDownloaded(id, [1m, 2m, 2.5m, 3m], unwanted: []);
        SeedReadingState(id, maxChapter: 1);
        Assert.DoesNotContain(id, await Due(limit: 2));

        var other = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedDownloaded(other, [1m, 2m, 2.5m, 3m], unwanted: [2.5m]);
        SeedReadingState(other, maxChapter: 1);
        Assert.Contains(other, await Due(limit: 2));
    }

    private int SeedVolumes(int downloaded, double read, int from = 1, bool numbered = false)
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        using var db = _db.NewContext();
        for (var volume = from; volume < from + downloaded; volume++)
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = id, Volume = volume, Language = "en",
                ChapterFile = new ChapterFile { SeriesId = id, RelativePath = $"v{volume}.cbz", DateAdded = DateTime.UtcNow }
            });
        }

        if (numbered)
        {
            db.Chapters.Add(new Chapter { SeriesId = id, Number = 1, Language = "en" });
        }

        db.ReadingStates.Add(new ReadingState { UserId = 1, SeriesId = id, Title = "t", MaxVolume = read, UpdatedAt = DateTime.UtcNow });
        db.SaveChanges();
        return id;
    }

    // Volumes have no number, so none counted as unread and every tick fetched another batch.
    [Theory]
    [InlineData(10, 1, false)]
    [InlineData(10, 4, false)]
    [InlineData(10, 5, true)]
    [InlineData(10, 10, true)]
    public async Task A_series_of_volumes_counts_the_volumes_not_read_yet(int downloaded, double read, bool due)
    {
        var id = SeedVolumes(downloaded, read);

        Assert.Equal(due, (await Due(limit: 5)).Contains(id));
    }

    [Fact]
    public async Task A_batch_of_volumes_starts_after_the_last_one_read()
    {
        var id = SeedVolumes(downloaded: 2, read: 4, from: 3);

        using var db = _db.NewContext();
        var due = Assert.Single(await SmartDownloadJob.SeriesNeedingTopUpAsync(db, 5, CancellationToken.None));
        Assert.Equal((id, null, 4d), (due.Series.Id, due.After, due.AfterVolume));

        Chapter Vol(int rowId, int volume) => new() { Id = rowId, Volume = volume, Language = "en" };
        Chapter[] chapters = [Vol(1, 7), Vol(2, 6), Vol(3, 1), Vol(4, 5), new() { Id = 5, IsOneShot = true }];
        Assert.Equal([4, 2, 1, 5], Chapter.NextWanted(SmartDownloadJob.Ahead(chapters, due.After, due.AfterVolume), 10));
    }

    [Fact]
    public async Task A_series_with_a_numbered_chapter_is_still_measured_in_chapters()
    {
        SeedVolumes(downloaded: 10, read: 1, numbered: true);

        using var db = _db.NewContext();
        var due = Assert.Single(await SmartDownloadJob.SeriesNeedingTopUpAsync(db, 5, CancellationToken.None));
        Assert.Equal((0m, null), (due.After, due.AfterVolume));
    }

    [Fact]
    public async Task Non_smart_series_is_never_a_candidate()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.All);
        SeedDownloaded(id, 1m, 2m, 3m);
        SeedReadingState(id, maxChapter: 1);

        Assert.DoesNotContain(id, await Due());
    }
}

/// <summary>
/// A whole tick of <see cref="SmartDownloadJob"/>, watching which statements reach the database. A
/// caught-up series is due every tick and should cost no more than its chapter read.
/// </summary>
public class SmartDownloadJobRunTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class Statements : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Seen { get; } = [];

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Seen.Add(command.CommandText);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Seen.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private int SeedChapter(int seriesId, decimal number, bool onDisk)
    {
        using var db = _db.NewContext();
        ChapterFile? file = null;
        if (onDisk)
        {
            file = new ChapterFile { SeriesId = seriesId, RelativePath = $"ch-{number}.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
        }

        var chapter = new Chapter { SeriesId = seriesId, Number = number, Language = "en", Wanted = true, ChapterFileId = file?.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private async Task<(List<string> Statements, Maki.Api.Services.SourceScoutService Scout)> RunAsync(Maki.Api.Services.SourceScoutService? scout = null)
    {
        var statements = new Statements();
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Maki.Data.MakiDbContext>(_db.Options)
            .AddInterceptors(statements)
            .Options;
        using var db = new Maki.Data.MakiDbContext(options);
        var settings = new FakeAppSettings();
        settings.Set(Maki.Core.Configuration.SettingKeys.DownloadsVolumeFirst, "true");
        scout ??= new Maki.Api.Services.SourceScoutService(_db.ScopeFactory(), new Maki.Core.Sources.SourceRegistry([]), Sources.AllEnabled,
            null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<Maki.Api.Services.SourceScoutService>.Instance);
        var job = new SmartDownloadJob(
            db, null!, new Maki.Api.Services.SettingsService(_db.ScopeFactory()), scout,
            new Maki.Api.Services.VolumeFirstGate(db, settings, new Maki.Api.Services.VolumeFirstSearches(TimeProvider.System), null!, TimeProvider.System),
            new Maki.Api.Services.ChapterFoldChecks(_db.ScopeFactory(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Maki.Api.Services.ChapterFoldChecks>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SmartDownloadJob>.Instance);
        await job.Execute(new TestJobContext());
        return (statements.Seen, scout);
    }

    [Fact]
    public async Task A_caught_up_series_reads_its_chapters_and_nothing_else()
    {
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedChapter(id, 1m, onDisk: true);
        SeedChapter(id, 2m, onDisk: true);
        using (var db = _db.NewContext())
        {
            db.ReadingStates.Add(new ReadingState
            {
                UserId = 1, KavitaSeriesId = id, SeriesId = id, Title = "t", MaxChapter = 2, UpdatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        var (caughtUp, _) = await RunAsync();
        Assert.Contains(caughtUp, s => s.Contains("\"Chapters\"", StringComparison.Ordinal));
        Assert.DoesNotContain(caughtUp, s => s.Contains("\"DownloadQueue\"", StringComparison.Ordinal));
        Assert.DoesNotContain(caughtUp, s => s.Contains("\"TorrentProposals\"", StringComparison.Ordinal));
        Assert.DoesNotContain(caughtUp, s => s.Contains("VolumeFirstPendingAt", StringComparison.Ordinal));

        // A new chapter past the reader, held by the previous batch, is looked at again.
        var next = SeedChapter(id, 3m, onDisk: false);
        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Add(new DownloadQueueItem
            {
                SeriesId = id, ChapterId = next, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Queued,
                QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.SmartDownload,
            });
            db.SaveChanges();
        }

        var (behind, _) = await RunAsync();
        Assert.Contains(behind, s => s.Contains("\"DownloadQueue\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_series_with_missing_chapters_and_nothing_on_disk_still_starts_a_scout()
    {
        _db.SetConfig((Maki.Core.Configuration.SettingKeys.SourcesScoutOnMatch, "true"));
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);
        SeedChapter(id, 1m, onDisk: false);

        var (statements, scout) = await RunAsync();

        Assert.NotNull(scout.Snapshot(id));
        Assert.DoesNotContain(statements, s => s.Contains("\"DownloadQueue\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_series_with_no_chapters_yet_still_starts_a_scout()
    {
        _db.SetConfig((Maki.Core.Configuration.SettingKeys.SourcesScoutOnMatch, "true"));
        var id = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart);

        var (statements, scout) = await RunAsync();

        Assert.NotNull(scout.Snapshot(id));
        Assert.DoesNotContain(statements, s => s.Contains("\"DownloadQueue\"", StringComparison.Ordinal));
    }
}
