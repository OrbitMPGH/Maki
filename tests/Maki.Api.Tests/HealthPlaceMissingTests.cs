using System.IO.Compression;
using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>New copies of files that are gone go into the library without anybody looking at them first.</summary>
public sealed class HealthPlaceMissingTests : IDisposable
{
    private const string Old = "Test/Test 001.cbz";

    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-place-").FullName;
    private readonly HashSet<int> left = [];
    private int seriesId;

    public void Dispose()
    {
        fixture.Dispose();
        Directory.Delete(root, true);
    }

    private HealthOperationService Operations(MakiDbContext db) => new(db, null!, null!,
        new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()),
        new KavitaScanService(null!, null!, fixture.ScopeFactory(), NullLogger<KavitaScanService>.Instance),
        TestQuality.Create());

    /// <summary>A repair whose new copies have all arrived, for a file that is gone unless <paramref name="gone"/> says otherwise.</summary>
    private async Task<HealthOperation> Ready(string old = Old, int chapters = 1, bool gone = true, string status = "review", bool damaged = false)
    {
        await using var db = fixture.NewContext();
        var folder = await db.RootFolders.FirstOrDefaultAsync() ?? db.RootFolders.Add(new RootFolder { Path = root }).Entity;
        await db.SaveChangesAsync();
        var series = await db.Series.FirstOrDefaultAsync()
            ?? db.Series.Add(new Series { Title = "Test", SortTitle = "test", FolderName = "Test", RootFolderId = folder.Id }).Entity;
        await db.SaveChangesAsync();
        seriesId = series.Id;

        var record = new ChapterFile { SeriesId = series.Id, RelativePath = old, Size = 10, NamedByMaki = true };
        db.ChapterFiles.Add(record);
        await db.SaveChangesAsync();
        var first = await db.Chapters.CountAsync() + 1;
        var rows = Enumerable.Range(first, chapters)
            .Select(n => new Chapter { SeriesId = series.Id, ChapterFileId = record.Id, Number = n, Wanted = true }).ToList();
        db.Chapters.AddRange(rows);
        var file = new HealthFile
        {
            RootFolderId = folder.Id, SeriesId = series.Id, ChapterFileId = record.Id, RelativePath = old,
            Size = -1, ModifiedAt = DateTime.MinValue, Status = "complete", Version = $"v{first}",
        };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        if (!gone)
        {
            Pack(Path.Combine(root, old));
            await new HealthScanService(db).AnalyzeAsync(file, root, true, default, 0, true);
        }

        var op = new HealthOperation { FileId = file.Id, Version = file.Version, Status = status, UserId = 1 };
        db.HealthOperations.Add(op);
        await db.SaveChangesAsync();
        var candidates = new List<RepairCandidate>();
        foreach (var chapter in rows)
        {
            var relative = $".maki/health/{op.Id}/chapter-{chapter.Id}.cbz";
            Pack(Path.Combine(root, relative), damaged);
            var analysis = await ArchiveHealthAnalyzer.AnalyzeAsync(Path.Combine(root, relative), default, null, null, verify: true);
            candidates.Add(new(chapter.Id, relative, analysis.Hash!, analysis));
        }

        op.JournalJson = JsonSerializer.Serialize(candidates, HealthScanService.Json);
        await db.SaveChangesAsync();
        return op;
    }

    private static void Pack(string path, bool damaged = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var page = zip.CreateEntry("001.png").Open();
        page.Write(damaged ? "not a picture"u8 : new Raster(8, 8).EncodePng());
    }

    private async Task<int> Place()
    {
        await using var db = fixture.NewContext();
        return await Operations(db).PlaceMissingAsync(left, default);
    }

    private async Task<string> StatusOf(HealthOperation op)
    {
        await using var db = fixture.NewContext();
        return await db.HealthOperations.Where(o => o.Id == op.Id).Select(o => o.Status).SingleAsync();
    }

    private async Task Queue(int chapterId, QueueStatus status, int? repair = null, string? release = null)
    {
        await using var db = fixture.NewContext();
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapterId, Status = status, HealthOperationId = repair, ReleaseInfoJson = release });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_new_copy_takes_the_name_of_the_file_that_is_gone()
    {
        var op = await Ready();
        await using (var db = fixture.NewContext())
        {
            var chapter = await db.Chapters.SingleAsync();
            db.ChapterProgress.Add(new() { UserId = 1, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 4, PageCount = 5, Completed = true, ReadSeconds = 120 });
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await Place());

        await using var read = fixture.NewContext();
        // Its folder had gone too.
        Assert.True(File.Exists(Path.Combine(root, Old)));
        var record = await read.ChapterFiles.SingleAsync();
        Assert.Equal(Old, record.RelativePath);
        Assert.True(record.NamedByMaki);
        Assert.Equal(record.Id, (await read.Chapters.SingleAsync()).ChapterFileId);
        var progress = await read.ChapterProgress.IgnoreQueryFilters().SingleAsync();
        Assert.True(progress.Completed);
        Assert.Equal(120, progress.ReadSeconds);
        Assert.Equal("completed", await StatusOf(op));
        // One look at the series, not at the whole root.
        var scan = await read.HealthScans.SingleAsync();
        Assert.Equal((seriesId, (int?)null), (scan.SeriesId, scan.RootFolderId));
        Assert.Equal(0, await Place());
    }

    [Fact]
    public async Task The_next_scan_knows_the_new_file()
    {
        await Ready();
        await Place();

        await using var db = fixture.NewContext();
        await new HealthScanService(db).RunAsync(await db.HealthScans.SingleAsync(), default);

        await using var read = fixture.NewContext();
        var file = await read.HealthFiles.SingleAsync();
        Assert.False(file.Removed);
        Assert.True(file.Size > 0);
        Assert.Equal((await read.ChapterFiles.SingleAsync()).Id, file.ChapterFileId);
        Assert.DoesNotContain(await read.HealthFindings.ToListAsync(), f => f.State == "open");
    }

    [Fact]
    public async Task A_file_that_is_still_there_is_not_replaced_unasked()
    {
        var op = await Ready(gone: false);

        Assert.Equal(0, await Place());

        Assert.Equal("review", await StatusOf(op));
        Assert.Empty(left);
        await using var db = fixture.NewContext();
        await Assert.ThrowsAsync<HealthRefusedException>(() => Operations(db).ApplyAsync(op.Id, op.Version, true, false, default, unattended: true));
    }

    [Theory]
    [InlineData("bookmark")]
    [InlineData("note")]
    [InlineData("open page")]
    public async Task Somebodys_place_in_the_chapter_is_never_reset_unasked(string place)
    {
        var op = await Ready();
        var other = fixture.SeedUser("other");
        await using (var db = fixture.NewContext())
        {
            var chapter = await db.Chapters.SingleAsync();
            if (place == "bookmark") db.ReaderBookmarks.Add(new() { UserId = other, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 4 });
            else if (place == "note") db.ChapterNotes.Add(new() { AuthorId = other, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 4, Body = "page four" });
            else db.ChapterProgress.Add(new() { UserId = other, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 4, PageCount = 5 });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await Place());
        Assert.Equal("review", await StatusOf(op));
        Assert.Equal([op.Id], left);

        // Somebody who looked at it can still put it in.
        await using var asked = fixture.NewContext();
        await Operations(asked).ApplyAsync(op.Id, op.Version, true, true, default);
        Assert.Equal("completed", await StatusOf(op));
        Assert.True(File.Exists(Path.Combine(root, Old)));
    }

    [Fact]
    public async Task A_new_copy_with_a_problem_waits_for_somebody()
    {
        var op = await Ready(damaged: true);

        Assert.Equal(0, await Place());

        Assert.Equal("review", await StatusOf(op));
        Assert.Equal([op.Id], left);
    }

    [Fact]
    public async Task Copies_go_in_one_after_the_other_while_the_rest_of_the_series_downloads()
    {
        var first = await Ready();
        var second = await Ready("Test/Test 002.cbz", status: "downloading");
        int[] chapters;
        await using (var db = fixture.NewContext()) chapters = await db.Chapters.OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync();
        await Queue(chapters[0], QueueStatus.Completed, first.Id);
        await Queue(chapters[1], QueueStatus.Downloading, second.Id);

        Assert.Equal(1, await Place());
        Assert.Equal("downloading", await StatusOf(second));
        await using (var db = fixture.NewContext())
        {
            // A scan skips a series that still downloads, so there is none until the last one.
            Assert.Empty(db.HealthScans);
            await db.DownloadQueue.ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Completed));
            await db.HealthOperations.Where(o => o.Id == second.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "review"));
        }

        Assert.Equal(1, await Place());
        await using var read = fixture.NewContext();
        Assert.Single(read.HealthScans);
    }

    [Fact]
    public async Task A_release_on_its_way_can_bring_the_same_chapter_so_the_copy_waits()
    {
        var op = await Ready();
        await Ready("Test/Test 002.cbz", status: "cancelled");
        int other;
        await using (var db = fixture.NewContext()) other = await db.Chapters.OrderByDescending(c => c.Id).Select(c => c.Id).FirstAsync();
        await Queue(other, QueueStatus.Downloading, release: "{}");

        Assert.Equal(0, await Place());
        Assert.Equal("review", await StatusOf(op));
        Assert.Empty(left);

        await using (var db = fixture.NewContext()) await db.DownloadQueue.ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Completed));
        Assert.Equal(1, await Place());
    }

    [Fact]
    public async Task An_empty_mount_point_is_not_a_library()
    {
        var op = await Ready();
        var aside = root + "-aside";
        Directory.Move(root, aside);
        Directory.CreateDirectory(root);

        Assert.Equal(0, await Place());
        Assert.Equal("review", await StatusOf(op));
        Assert.Empty(left);

        Directory.Delete(root);
        Directory.Move(aside, root);
        Assert.Equal(1, await Place());
    }

    [Fact]
    public async Task Chapters_that_shared_a_file_each_get_their_own()
    {
        await Ready("Test/Test v01.cbz", chapters: 2);

        Assert.Equal(1, await Place());

        await using var db = fixture.NewContext();
        var files = await db.ChapterFiles.ToListAsync();
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.True(File.Exists(Path.Combine(root, f.RelativePath))));
        Assert.Equal(2, await db.Chapters.Select(c => c.ChapterFileId).Distinct().CountAsync());
        Assert.False(File.Exists(Path.Combine(root, "Test/Test v01.cbz")));
    }

    [Fact]
    public async Task A_name_something_else_has_is_left_alone()
    {
        await Ready("Test/Test 001.cbr");
        Pack(Path.Combine(root, Old));
        var size = new FileInfo(Path.Combine(root, Old)).Length;

        Assert.Equal(1, await Place());

        await using var db = fixture.NewContext();
        var record = await db.ChapterFiles.SingleAsync();
        Assert.NotEqual(Old, record.RelativePath);
        Assert.True(File.Exists(Path.Combine(root, record.RelativePath)));
        Assert.Equal(size, new FileInfo(Path.Combine(root, Old)).Length);
    }
}
