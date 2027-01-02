using System.IO.Compression;
using System.Text;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace Maki.Api.Tests;

/// <summary>
/// What a rescan reads from disk: a known archive already measured as a zip is not sniffed again, and the
/// linkers find the same chapters through the per-pass number index and marker memo as by scanning the list.
/// </summary>
public class CbzLinkRescanTests : IDisposable
{
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-rescan-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private CbzLinkService Service(Maki.Data.MakiDbContext db)
    {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(
            db,
            registry,
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(),
                NullLogger<KavitaScanService>.Instance),
            new StatsEventService(db),
            new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new SourceAvailability(_settings, registry),
            TestQuality.Create(registry),
            _settings,
            NullLogger<CbzLinkService>.Instance,
            new ChapterFromFilesService(
                db,
                new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
                _settings,
                NullLogger<ChapterFromFilesService>.Instance));
    }

    private int SeedSeries(params (decimal Number, string Language)[] chapters)
    {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = rootFolder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        db.Chapters.AddRange(chapters.Select(c => new Chapter { SeriesId = series.Id, Number = c.Number, Language = c.Language }));
        db.SaveChanges();
        Directory.CreateDirectory(Path.Combine(_root, "Berserk"));
        return series.Id;
    }

    private async Task<RescanResult> RescanAsync(int seriesId)
    {
        using var db = _db.NewContext();
        return await Service(db).RescanSeriesAsync(db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId));
    }

    private string At(string name) => Path.Combine(_root, "Berserk", name);

    /// <summary>A tar stands in for RAR and 7z, which SharpCompress cannot write.</summary>
    private string WriteTar(string name)
    {
        var path = At(name);
        using var stream = File.Create(path);
        using var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, new WriterOptions(CompressionType.None));
        foreach (var page in new[] { "001.png", "002.png" })
        {
            writer.Write(page, new MemoryStream(Encoding.UTF8.GetBytes(page)), DateTime.UtcNow);
        }

        return path;
    }

    private string WriteVolume(string name, params int[] chapters)
    {
        var path = At(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var chapter in chapters)
        {
            using var writer = new StreamWriter(archive.CreateEntry($"Berserk - c{chapter:000} - p001 [Oak].png").Open());
            writer.Write("page");
        }

        return path;
    }

    [Fact]
    public async Task AFileReplacedOutsideMaki_IsMeasuredAgain()
    {
        var seriesId = SeedSeries((1, "en"));
        var path = WriteVolume("Berserk c001.cbz", 1);
        var id = Register(seriesId, "Berserk c001.cbz", f =>
        {
            f.Size = 5;
            f.PageCount = 40;
            f.MeasuredAtUtc = DateTime.UtcNow.AddDays(1);
            f.OriginalImageFormat = "jpg";
            f.ChapterMarks = "1|1:0";
            f.SourceChapterId = "upload";
        });

        await RescanAsync(seriesId);

        using var db = _db.NewContext();
        var row = db.ChapterFiles.Single(f => f.Id == id);
        Assert.Null(row.ChapterMarks);
        Assert.Null(row.SourceChapterId);
        Assert.Equal((new FileInfo(path).Length, null, null, null), (row.Size, row.MeasuredAtUtc, row.PageCount, row.OriginalImageFormat));
        // Reading apps go by this to fetch the new copy.
        Assert.True(row.ReplacedAtUtc > row.DateAdded);
    }

    private int Register(int seriesId, string name, Action<ChapterFile>? configure = null)
    {
        using var db = _db.NewContext();
        var row = new ChapterFile
        {
            SeriesId = seriesId, RelativePath = $"Berserk/{name}", Size = new FileInfo(At(name)).Length,
            DateAdded = DateTime.UtcNow, SourceName = "import"
        };
        configure?.Invoke(row);
        db.ChapterFiles.Add(row);
        db.SaveChanges();
        return row.Id;
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    public async Task A_known_archive_is_sniffed_again_unless_it_measured_as_a_zip_at_its_size_since_its_last_write(
        bool measured, bool sameSize, bool writtenSince, bool repacked)
    {
        var seriesId = SeedSeries((1, "en"));
        WriteTar("Berserk Ch.001.cbz");
        var fileId = Register(seriesId, "Berserk Ch.001.cbz", f =>
        {
            if (measured)
            {
                var written = File.GetLastWriteTimeUtc(At("Berserk Ch.001.cbz"));
                f.MeasuredAtUtc = writtenSince ? written.AddMinutes(-5) : written.AddSeconds(1);
                f.PageCount = 2;
                f.ImageFormat = "png";
            }

            if (!sameSize)
            {
                f.Size += 1;
            }
        });

        await RescanAsync(seriesId);

        Assert.Equal(repacked, File.Exists(At("Berserk Ch.001.cbt")));
        using var db = _db.NewContext();
        var row = db.ChapterFiles.AsNoTracking().Single(f => f.Id == fileId);
        if (repacked)
        {
            Assert.Null(row.MeasuredAtUtc);
            Assert.Equal(new FileInfo(At("Berserk Ch.001.cbz")).Length, row.Size);
        }
        else
        {
            Assert.NotNull(row.MeasuredAtUtc);
        }
    }

    [Fact]
    public async Task A_measured_file_with_no_pages_is_still_sniffed()
    {
        var seriesId = SeedSeries((1, "en"));
        WriteTar("Berserk Ch.001.cbz");
        Register(seriesId, "Berserk Ch.001.cbz", f =>
        {
            f.MeasuredAtUtc = DateTime.UtcNow;
            f.PageCount = 0;
            f.ImageFormat = "unknown";
        });

        await RescanAsync(seriesId);

        Assert.True(File.Exists(At("Berserk Ch.001.cbt")));
    }

    [Fact]
    public async Task A_rescan_links_each_number_to_the_first_row_its_language_allows()
    {
        // Two rows share number 3: the volume's English page names take the English one, whatever the order.
        var seriesId = SeedSeries((3, "de"), (1, "en"), (2, "en"), (3, "en"), (4, "en"));
        WriteVolume("Berserk v01.cbz", 1, 2, 3);
        WriteVolume("Berserk v02.cbz", 4);
        Register(seriesId, "Berserk v01.cbz");
        Register(seriesId, "Berserk v02.cbz");

        var result = await RescanAsync(seriesId);

        Assert.Equal(0, result.Removed);
        using var db = _db.NewContext();
        var files = db.ChapterFiles.AsNoTracking().ToDictionary(f => f.Id, f => Path.GetFileName(f.RelativePath));
        var linked = db.Chapters.AsNoTracking().Where(c => c.SeriesId == seriesId).ToList()
            .ToDictionary(c => (c.Number!.Value, c.Language), c => c.ChapterFileId is { } id ? files[id] : null);
        Assert.Equal("Berserk v01.cbz", linked[(1m, "en")]);
        Assert.Equal("Berserk v01.cbz", linked[(2m, "en")]);
        Assert.Equal("Berserk v01.cbz", linked[(3m, "en")]);
        Assert.Equal("Berserk v02.cbz", linked[(4m, "en")]);
        Assert.Null(linked[(3m, "de")]);
    }

    [Fact]
    public async Task A_file_named_for_a_range_gets_the_chapters_nothing_else_backs()
    {
        var seriesId = SeedSeries((1, "en"), (2, "en"), (3, "en"), (4, "en"));
        WriteVolume("Berserk c001-003.cbz");
        WriteVolume("Berserk c002.cbz");
        var range = Register(seriesId, "Berserk c001-003.cbz");
        var single = Register(seriesId, "Berserk c002.cbz");
        using (var db = _db.NewContext())
        {
            // As versions that read the range as its first chapter left it.
            db.Chapters.Single(c => c.Number == 1).ChapterFileId = range;
            db.Chapters.Single(c => c.Number == 2).ChapterFileId = single;
            db.SaveChanges();
        }

        await RescanAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Equal([range, single, range, null], check.Chapters.ToList().OrderBy(c => c.Number).Select(c => c.ChapterFileId));
    }

    [Fact]
    public async Task A_chapter_removed_on_purpose_stays_removed_though_a_volume_holds_it()
    {
        var seriesId = SeedSeries((1, "en"), (2, "en"), (3, "en"));
        WriteVolume("Berserk v01.cbz", 1, 2, 3);
        var volume = Register(seriesId, "Berserk v01.cbz");
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Number == 1).ChapterFileId = volume;
            db.Chapters.Single(c => c.Number == 2).FileRemovedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        await RescanAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Equal([volume, null, volume], check.Chapters.ToList().OrderBy(c => c.Number).Select(c => c.ChapterFileId));
    }

    [Fact]
    public async Task A_second_rescan_changes_nothing()
    {
        var seriesId = SeedSeries((1, "en"), (2, "en"), (3, "en"), (2.5m, "en"));
        WriteVolume("Berserk v01.cbz", 1, 2, 3);
        Register(seriesId, "Berserk v01.cbz");
        using (var db = _db.NewContext())
        {
            // An older link of a special the markers do not name, which the rescan releases.
            var file = db.ChapterFiles.Single();
            db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 2.5m).ChapterFileId = file.Id;
            db.SaveChanges();
        }

        var first = await RescanAsync(seriesId);
        var second = await RescanAsync(seriesId);

        Assert.Equal(3, first.Relinked);
        Assert.Equal(0, second.Relinked);
        using var check = _db.NewContext();
        Assert.Null(check.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 2.5m).ChapterFileId);
        Assert.Equal(3, check.Chapters.Count(c => c.SeriesId == seriesId && c.ChapterFileId != null));
    }

    private void Edit(int seriesId, Action<Maki.Data.MakiDbContext, Series> edit)
    {
        using var db = _db.NewContext();
        edit(db, db.Series.Single(s => s.Id == seriesId));
        db.SaveChanges();
    }

    private static void Finished(Series series, int volumes, int chapters) =>
        (series.Status, series.TotalVolumes, series.TotalChapters) = (SeriesStatus.Completed, volumes, chapters);

    private List<decimal> Backed(int seriesId)
    {
        using var db = _db.NewContext();
        return [.. db.Chapters.Where(c => c.SeriesId == seriesId && c.ChapterFileId != null && c.Number != null).AsEnumerable().Select(c => c.Number!.Value).Order()];
    }

    [Fact]
    public async Task Part_of_a_volume_is_not_taken_for_the_whole_volume_in_a_finished_series()
    {
        var seriesId = SeedSeries([.. Enumerable.Range(1, 10).Select(n => ((decimal)n, "en"))]);
        Edit(seriesId, (_, series) => Finished(series, volumes: 2, chapters: 10));
        foreach (var name in new[] { "Berserk c001-003 (v01).cbz", "Berserk c006-010 (v02).cbz" })
        {
            WriteVolume(name);
            Register(seriesId, name);
        }

        await RescanAsync(seriesId);

        Assert.Equal([1, 2, 3, 6, 7, 8, 9, 10], Backed(seriesId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removed_chapter_stays_removed_when_a_finished_series_is_filled_by_estimate(bool volumes)
    {
        var seriesId = SeedSeries([.. Enumerable.Range(1, 10).Select(n => ((decimal)n, "en"))]);
        Edit(seriesId, (db, series) =>
        {
            Finished(series, volumes: 2, chapters: 10);
            foreach (var chapter in db.Chapters.Where(c => c.SeriesId == seriesId))
            {
                chapter.Volume = volumes ? chapter.Number <= 5 ? 1 : 2 : null;
                chapter.FileRemovedAt = chapter.Number == 4 ? DateTime.UtcNow : null;
            }
        });
        foreach (var name in new[] { "Berserk v01.cbz", "Berserk v02.cbz" })
        {
            WriteVolume(name);
            Register(seriesId, name);
        }

        await RescanAsync(seriesId);

        Assert.Equal([1, 2, 3, 5, 6, 7, 8, 9, 10], Backed(seriesId));
    }

    [Fact]
    public async Task A_range_file_linked_before_ranges_were_read_gets_the_rest_of_its_chapters()
    {
        var seriesId = SeedSeries((1, "en"));
        WriteVolume("Berserk c001-005.cbz", 1, 2, 3, 4, 5);
        var file = Register(seriesId, "Berserk c001-005.cbz");
        Edit(seriesId, (db, _) => db.Chapters.Single(c => c.SeriesId == seriesId).ChapterFileId = file);

        await RescanAsync(seriesId);

        Assert.Equal([1, 2, 3, 4, 5], Backed(seriesId));
    }

    [Fact]
    public async Task Parts_made_into_one_chapter_do_not_come_back_from_a_file()
    {
        var seriesId = SeedSeries((1, "en"), (2, "en"));
        WriteVolume("Berserk c002.1.cbz");
        WriteVolume("Berserk c003.1.cbz");
        Register(seriesId, "Berserk c002.1.cbz");
        Register(seriesId, "Berserk c003.1.cbz");
        Edit(seriesId, (db, series) =>
        {
            var mapping = new SourceMapping { SeriesId = series.Id, SourceName = "agg", SourceSeriesId = "a" };
            db.SourceMappings.Add(mapping);
            db.SaveChanges();
            db.ChapterFolds.Add(new ChapterFold
            {
                SeriesId = series.Id, SourceMappingId = mapping.Id, Floor = 2, FoldedAt = DateTime.UtcNow,
                PartsJson = ChapterFoldPart.Format([new("p1", 2.1m, "2.1", 10), new("p2", 2.2m, "2.2", 10)])
            });
        });

        await RescanAsync(seriesId);

        using var db = _db.NewContext();
        Assert.Equal([1m, 2m, 3.1m], db.Chapters.Where(c => c.SeriesId == seriesId).AsEnumerable().Select(c => c.Number!.Value).Order());
    }

    [Fact]
    public void Plan_builds_one_row_per_number_language_and_volume_across_files()
    {
        var series = new Series { Id = 7, Title = "Berserk", MonitorNewItems = NewChapterMonitorMode.All };
        var chapters = new List<Chapter>
        {
            new() { Id = 1, SeriesId = 7, Number = 1, Language = "en" },
            new() { Id = 2, SeriesId = 7, Volume = 4, Language = "en" }
        };
        ChapterFromFilesService.FileOnDisk File(int id, string name) =>
            new(id, Path.Combine(_root, name), ReleaseNameParser.ParseFileName(name));
        var files = new[]
        {
            File(10, "Berserk Ch.001.cbz"),
            File(11, "Berserk Ch.002.cbz"),
            File(12, "Berserk Ch.002 [alt].cbz"),
            File(13, "Berserk v03.cbz"),
            File(14, "Berserk v03 [alt].cbz"),
            File(15, "Berserk v04.cbz"),
            File(16, "Berserk v05.cbz")
        };
        var markers = new Dictionary<string, IReadOnlyList<decimal>> { [files[6].Path] = [7m, 8m, 1m] };

        var built = ChapterFromFilesService.Plan(series, chapters, files, volumeEntriesAbove: 0,
            path => markers.GetValueOrDefault(path) ?? [], skipSpecials: false);

        Assert.Equal(
            [(2m, (int?)null, 12), (7m, 5, 16), (8m, 5, 16)],
            built.Where(c => c.Number != null).Select(c => (c.Number!.Value, c.Volume, c.ChapterFileId!.Value)).OrderBy(x => x.Item1));
        var entry = Assert.Single(built, Chapter.IsVolumeEntry);
        Assert.Equal((3, 14), (entry.Volume!.Value, entry.ChapterFileId!.Value));
    }
}
