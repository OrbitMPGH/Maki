using System.IO.Compression;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>A scan of one series looks at that series' root and nothing else.</summary>
public sealed class HealthSeriesScanTests : IDisposable
{
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-series-").FullName;

    public void Dispose()
    {
        fixture.Dispose();
        Directory.Delete(root, true);
    }

    private static async Task<(Series Series, ChapterFile File)> SeedSeries(MakiDbContext db, RootFolder folder, string name)
    {
        var series = new Series { Title = name, SortTitle = name, FolderName = name, RootFolderId = folder.Id };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        Directory.CreateDirectory(Path.Combine(folder.Path, name));
        var relative = Path.Combine(name, $"{name} Ch.1.cbz");
        using (var zip = ZipFile.Open(Path.Combine(folder.Path, relative), ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("ComicInfo.xml").Open();
            stream.Write("<ComicInfo/>"u8);
        }

        var file = new ChapterFile { SeriesId = series.Id, RelativePath = relative, Size = new FileInfo(Path.Combine(folder.Path, relative)).Length };
        db.ChapterFiles.Add(file);
        await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, ChapterFileId = file.Id, Number = 1 });
        await db.SaveChangesAsync();
        return (series, file);
    }

    [Fact]
    public async Task A_linked_series_folder_is_named_and_the_rest_of_the_root_is_still_scanned()
    {
        using var db = fixture.NewContext();
        var folder = new RootFolder { Path = Path.Combine(root, "library") };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var (linked, linkedFile) = await SeedSeries(db, folder, "Alpha");
        var (_, plainFile) = await SeedSeries(db, folder, "Beta");
        var link = Path.Combine(folder.Path, "Alpha");
        Directory.Move(link, Path.Combine(root, "elsewhere"));
        if (!HealthDuplicateTests.MakeDirectoryLink(link, Path.Combine(root, "elsewhere"))) return;
        try
        {
            var scan = new HealthScan();
            db.HealthScans.Add(scan);
            await db.SaveChangesAsync();
            await new HealthScanService(db).RunAsync(scan, default);

            using var check = fixture.NewContext();
            var done = check.HealthScans.Single(s => s.Id == scan.Id);
            Assert.Equal([new SkippedRoot(folder.Id, link, HealthScanProblems.Link)], HealthScanProblems.Parse(done.Error)!.Roots);
            Assert.Equal("complete", check.HealthFiles.Single(f => f.ChapterFileId == plainFile.Id).Status);
            // Stamped, or the worker queues the same scan again on every pass.
            Assert.NotNull(check.HealthFiles.Single(f => f.ChapterFileId == linkedFile.Id).AnalyzedAt);
            Assert.False(HealthWorker.UnanalysedSince(check, DateTime.MinValue).Any(f => f.SeriesId == linked.Id));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task An_offline_unrelated_root_leaves_a_series_scan_complete()
    {
        using var db = fixture.NewContext();
        var offline = new RootFolder { Path = Path.Combine(root, "unmounted") };
        var online = new RootFolder { Path = Path.Combine(root, "library") };
        db.RootFolders.AddRange(offline, online);
        await db.SaveChangesAsync();
        Directory.CreateDirectory(online.Path);
        var (series, file) = await SeedSeries(db, online, "Series");
        var scan = new HealthScan { SeriesId = series.Id };
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();

        await new HealthScanService(db).RunAsync(scan, default);

        using var check = fixture.NewContext();
        var done = check.HealthScans.Single(s => s.Id == scan.Id);
        Assert.Equal("completed", done.Status);
        Assert.Null(done.Error);
        Assert.Equal(file.Id, check.HealthFiles.Single().ChapterFileId);
    }

    [Fact]
    public async Task A_series_scan_still_reports_its_own_offline_root()
    {
        using var db = fixture.NewContext();
        var folder = new RootFolder { Path = Path.Combine(root, "library") };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        Directory.CreateDirectory(folder.Path);
        var (series, _) = await SeedSeries(db, folder, "Series");
        Directory.Delete(folder.Path, true);
        var scan = new HealthScan { SeriesId = series.Id };
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();

        await new HealthScanService(db).RunAsync(scan, default);

        using var check = fixture.NewContext();
        Assert.Equal("partial", check.HealthScans.Single(s => s.Id == scan.Id).Status);
    }
}
