using System.IO.Compression;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Maki.Core.Images;

namespace Maki.Api.Tests;

internal static class TestQuality
{
    public static ChapterFileQualityService Create(SourceRegistry? registry = null) =>
        new(registry ?? new SourceRegistry([]), TimeProvider.System, NullLogger<ChapterFileQualityService>.Instance);

    public static byte[] Png(int width, int height)
    {
        return new Raster(width, height).EncodePng();
    }

    /// <summary>Discs and rings on white, reduced to half size and enlarged again: an upscaled page.</summary>
    public static byte[] UpscaledJpeg(int width, int height, int seed)
    {
        var random = new Random(seed);
        var pixels = new byte[width * height];
        Array.Fill(pixels, (byte)255);
        for (var shape = 0; shape < 400; shape++)
        {
            var cx = random.NextDouble() * width;
            var cy = random.NextDouble() * height;
            var radius = 4 + random.NextDouble() * 60;
            var ink = (byte)random.Next(0, 160);
            for (var y = (int)Math.Max(0, cy - radius); y < Math.Min(height, cy + radius); y++)
            for (var x = (int)Math.Max(0, cx - radius); x < Math.Min(width, cx + radius); x++)
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) < radius * radius) pixels[y * width + x] = ink;
        }

        using var native = NetVips.Image.NewFromMemory(pixels, width, height, 1, NetVips.Enums.BandFormat.Uchar);
        using var small = native.Resize(0.5);
        using var large = small.Resize(2);
        return large.JpegsaveBuffer(q: 92);
    }

    public static void WriteUpscaledCbz(string path, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (var i = 1; i <= pages; i++)
        {
            using var entry = zip.CreateEntry($"{i:000}.jpg").Open();
            entry.Write(UpscaledJpeg(1600, 2200, i));
        }
    }

    public static void WriteCbz(string path, int pages, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (var i = 1; i <= pages; i++)
        {
            using var entry = zip.CreateEntry($"{i:000}.png").Open();
            entry.Write(Png(width, height));
        }
    }
}

public class ChapterFileMeasureServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-measure-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ChapterFileMeasureService Service(Maki.Data.MakiDbContext db) =>
        new(db, TestQuality.Create(), NullLogger<ChapterFileMeasureService>.Instance)
        {
            DelayBetweenFiles = TimeSpan.Zero
        };

    private int SeedSeries()
    {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series
        {
            Title = "Series", SortTitle = "series", FolderName = "Series", RootFolderId = root.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        db.Series.Add(series);
        db.SaveChanges();
        return series.Id;
    }

    private int SeedFile(int seriesId, string relativePath, string sourceName = "import", string? releaseName = null)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = seriesId, RelativePath = relativePath, SourceName = sourceName,
            ReleaseName = releaseName, DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        return file.Id;
    }

    private ChapterFile Load(int id)
    {
        using var db = _db.NewContext();
        return db.ChapterFiles.Single(f => f.Id == id);
    }

    [Fact]
    public async Task Measures_an_unmeasured_file_and_leaves_a_missing_one_for_later()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series v01 (Digital) (Oak).cbz"), 20, 40, 60);
        var present = SeedFile(seriesId, Path.Combine("Series", "Series v01 (Digital) (Oak).cbz"));
        var missing = SeedFile(seriesId, Path.Combine("Series", "Series v02.cbz"));

        using (var db = _db.NewContext())
        {
            // The count never stats files, so the missing one under a present root is pending too.
            Assert.Equal(2, await ChapterFileMeasureService.CountPendingAsync(db, CancellationToken.None));
            Assert.True(await Service(db).RunAsync(CancellationToken.None));
        }

        var measured = Load(present);
        Assert.NotNull(measured.MeasuredAtUtc);
        Assert.Equal(20, measured.PageCount);
        Assert.Equal(40, measured.MedianWidth);
        Assert.Equal(60, measured.MedianHeight);
        Assert.Equal("png", measured.ImageFormat);
        Assert.Equal(QualityTier.Volume, measured.Tier);
        Assert.Equal("Oak", measured.Group);

        var skipped = Load(missing);
        Assert.Null(skipped.MeasuredAtUtc);
        Assert.Null(skipped.PageCount);

        using (var db = _db.NewContext())
        {
            Assert.Equal(1, await ChapterFileMeasureService.CountPendingAsync(db, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Files_of_a_series_still_owed_its_import_link_wait_for_the_link()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 2, 10, 10);
        var file = SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"));
        using (var db = _db.NewContext())
        {
            var series = db.Series.Single();
            series.PendingImportLink = PendingImportLink.LinkAndComicInfo;
            db.SaveChanges();
            Assert.True(await Service(db).RunAsync(CancellationToken.None));
        }

        Assert.Null(Load(file).MeasuredAtUtc);

        using (var db = _db.NewContext())
        {
            db.Series.Single().PendingImportLink = PendingImportLink.None;
            db.SaveChanges();
            Assert.True(await Service(db).RunAsync(CancellationToken.None));
        }

        Assert.NotNull(Load(file).MeasuredAtUtc);
    }

    [Fact]
    public async Task A_root_whose_folder_is_missing_adds_nothing_to_the_pending_count()
    {
        var seriesId = SeedSeries();
        SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"));
        int offlineSeries;
        using (var db = _db.NewContext())
        {
            var offline = new RootFolder { Path = Path.Combine(_root, "unmounted-share") };
            db.RootFolders.Add(offline);
            db.SaveChanges();
            var series = new Series
            {
                Title = "Offline", SortTitle = "offline", FolderName = "Offline", RootFolderId = offline.Id,
                Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            };
            db.Series.Add(series);
            db.SaveChanges();
            offlineSeries = series.Id;
        }

        SeedFile(offlineSeries, Path.Combine("Offline", "Offline 001.cbz"));
        SeedFile(offlineSeries, Path.Combine("Offline", "Offline 002.cbz"));
        Directory.CreateDirectory(_root);

        using (var db = _db.NewContext())
        {
            Assert.Equal(1, await ChapterFileMeasureService.CountPendingAsync(db, CancellationToken.None));
        }
    }

    [Fact]
    public async Task A_row_deleted_between_measuring_and_writing_is_skipped_and_the_run_continues()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 2, 10, 10);
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series 002.cbz"), 3, 20, 20);
        var doomed = SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"));
        var survivor = SeedFile(seriesId, Path.Combine("Series", "Series 002.cbz"));

        // Stamp reads the clock once it has measured and before the service writes, which is the
        // window a concurrent delete would land in.
        var clock = new DeletingClock(() =>
        {
            using var other = _db.NewContext();
            other.ChapterFiles.Where(f => f.Id == doomed).ExecuteDelete();
        });
        var quality = new ChapterFileQualityService(
            new SourceRegistry([]), clock, NullLogger<ChapterFileQualityService>.Instance);

        using (var db = _db.NewContext())
        {
            var service = new ChapterFileMeasureService(db, quality, NullLogger<ChapterFileMeasureService>.Instance)
            {
                DelayBetweenFiles = TimeSpan.Zero
            };
            Assert.True(await service.RunAsync(CancellationToken.None));
        }

        using (var db = _db.NewContext())
        {
            Assert.False(db.ChapterFiles.Any(f => f.Id == doomed));
        }

        var measured = Load(survivor);
        Assert.NotNull(measured.MeasuredAtUtc);
        Assert.Equal(3, measured.PageCount);
    }

    private sealed class DeletingClock(Action onFirstRead) : TimeProvider
    {
        private Action? _pending = onFirstRead;

        public override DateTimeOffset GetUtcNow()
        {
            var action = Interlocked.Exchange(ref _pending, null);
            action?.Invoke();
            return base.GetUtcNow();
        }
    }

    [Fact]
    public async Task A_corrupt_archive_is_stamped_unknown_so_it_is_not_retried()
    {
        var seriesId = SeedSeries();
        var path = Path.Combine(_root, "Series", "Series 001.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, "not a zip at all"u8.ToArray());
        var id = SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"));

        using (var db = _db.NewContext())
        {
            await Service(db).RunAsync(CancellationToken.None);
        }

        var file = Load(id);
        Assert.NotNull(file.MeasuredAtUtc);
        Assert.Equal(0, file.PageCount);
        Assert.Equal("unknown", file.ImageFormat);
    }

    [Fact]
    public async Task Group_comes_from_the_chapter_link_of_the_files_source()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 2, 10, 10);
        var fileId = SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"), sourceName: "scan");
        using (var db = _db.NewContext())
        {
            var mapping = new SourceMapping { SeriesId = seriesId, SourceName = "scan", SourceSeriesId = "s" };
            db.SourceMappings.Add(mapping);
            var chapter = new Chapter { SeriesId = seriesId, Number = 1, ChapterFileId = fileId };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                ChapterId = chapter.Id, SourceMappingId = mapping.Id, SourceChapterId = "c1", Group = "Night Scans"
            });
            db.SaveChanges();
        }

        var registry = new SourceRegistry([new FakeSource { Name = "scan", Kind = SourceKind.Scanlator }]);
        using (var db = _db.NewContext())
        {
            await new ChapterFileMeasureService(db, TestQuality.Create(registry),
                NullLogger<ChapterFileMeasureService>.Instance) { DelayBetweenFiles = TimeSpan.Zero }
                .RunAsync(CancellationToken.None);
        }

        var file = Load(fileId);
        Assert.Equal(QualityTier.Scanlator, file.Tier);
        Assert.Equal("Night Scans", file.Group);
    }

    private (int FileId, int ChapterId, int MappingId) SeedCheckable(int seriesId, string name, string sourceName = "scan",
        Action<ChapterFile>? file = null)
    {
        using var db = _db.NewContext();
        var row = db.ChapterFiles.Single(f => f.Id == SeedFile(seriesId, Path.Combine("Series", name), sourceName: sourceName));
        row.MeasuredAtUtc = MeasuredAt;
        row.PageCount = 5;
        row.MedianWidth = 1600;
        row.MedianHeight = 2200;
        row.ImageFormat = "jpg";
        row.Size = 1_000_000;
        file?.Invoke(row);
        var mapping = db.SourceMappings.FirstOrDefault(m => m.SeriesId == seriesId && m.SourceName == "SCAN")
                      ?? db.SourceMappings.Add(new SourceMapping { SeriesId = seriesId, SourceName = "SCAN", SourceSeriesId = "s" }).Entity;
        var chapter = new Chapter { SeriesId = seriesId, Number = db.Chapters.Count() + 1, ChapterFileId = row.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return (row.Id, chapter.Id, mapping.Id);
    }

    private static readonly DateTime MeasuredAt = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private int SeedSample(int mappingId, int seriesId, int chapterId, SourceQualityOrigin origin = SourceQualityOrigin.Library,
        long size = 1_000_000)
    {
        using var db = _db.NewContext();
        var sample = new SourceQualitySample
        {
            SourceMappingId = mappingId, SeriesId = seriesId, ChapterId = chapterId, Origin = origin, PageCount = 5,
            MedianWidth = 1600, MedianHeight = 2200, SizeBytes = size, MeasuredAtUtc = MeasuredAt
        };
        db.SourceQualitySamples.Add(sample);
        db.SaveChanges();
        return sample.Id;
    }

    private SourceQualitySample Sample(int id)
    {
        using var db = _db.NewContext();
        return db.SourceQualitySamples.Single(s => s.Id == id);
    }

    [Fact]
    public async Task The_upscale_check_stamps_its_verdict_and_hands_it_only_to_the_files_own_samples()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteUpscaledCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 5);
        var (fileId, chapterId, mappingId) = SeedCheckable(seriesId, "Series 001.cbz");
        var own = SeedSample(mappingId, seriesId, chapterId);
        int Mapping(string name)
        {
            using var db = _db.NewContext();
            var mapping = new SourceMapping { SeriesId = seriesId, SourceName = name, SourceSeriesId = name };
            db.SourceMappings.Add(mapping);
            db.SaveChanges();
            return mapping.Id;
        }

        // A probe of the same chapter, and another upload of the same source at the same width.
        var probe = SeedSample(Mapping("scan"), seriesId, chapterId, SourceQualityOrigin.Probe);
        var otherUpload = SeedSample(Mapping("Scan"), seriesId, chapterId, size: 2_000_000);
        using (var db = _db.NewContext())
        {
            db.UpgradeAttempts.AddRange(
                new UpgradeAttempt { ChapterId = chapterId, SeriesId = seriesId, SourceMappingId = mappingId, SourceChapterId = "a", Reason = UpgradeReasons.ScoreNotHigher },
                new UpgradeAttempt { ChapterId = chapterId, SeriesId = seriesId, SourceMappingId = mappingId, SourceChapterId = "b", Reason = UpgradeReasons.RevertedByUser });
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            Assert.True(await Service(db).RunAsync(CancellationToken.None));
        }

        var file = Load(fileId);
        Assert.Equal(UpscaleDetector.Upscaled, file.UpscaleFactor);
        Assert.NotNull(file.UpscaleCheckedAtUtc);
        Assert.Equal(MeasuredAt, file.MeasuredAtUtc);
        // Mapping names differ only in case, as the measure pass allows.
        Assert.Equal(UpscaleDetector.Upscaled, Sample(own).UpscaleFactor);
        Assert.Null(Sample(probe).UpscaleFactor);
        Assert.Null(Sample(otherUpload).UpscaleFactor);
        using (var db = _db.NewContext())
        {
            // The score rejection was made against the file's old width; the user's revert stands.
            Assert.Equal([UpgradeReasons.RevertedByUser], db.UpgradeAttempts.Select(a => a.Reason).ToList());
        }
    }

    [Fact]
    public async Task Converted_narrow_and_unreadable_files_are_checked_without_a_verdict()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series 003.cbz"), 3, 10, 10);
        var (converted, convertedChapter, mappingId) = SeedCheckable(seriesId, "Series 001.cbz", file: f => f.OriginalImageFormat = "png");
        var (narrow, _, _) = SeedCheckable(seriesId, "Series 002.cbz", file: f => f.MedianWidth = 1000);
        var (unreadable, _, _) = SeedCheckable(seriesId, "Series 003.cbz");
        var sample = SeedSample(mappingId, seriesId, convertedChapter);

        using (var db = _db.NewContext())
        {
            Assert.True(await Service(db).RunAsync(CancellationToken.None));
        }

        foreach (var id in new[] { converted, narrow, unreadable })
        {
            Assert.Null(Load(id).UpscaleFactor);
            Assert.NotNull(Load(id).UpscaleCheckedAtUtc);
        }

        // No verdict is never copied to samples as a native one.
        Assert.Null(Sample(sample).UpscaleFactor);
    }

    [Fact]
    public async Task The_upscale_check_stops_at_its_budget_and_the_next_run_carries_on()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteUpscaledCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 3);
        var (fileId, _, _) = SeedCheckable(seriesId, "Series 001.cbz");

        using (var db = _db.NewContext())
        {
            var service = Service(db);
            service.UpscaleCheckBudget = TimeSpan.Zero;
            Assert.True(await service.RunAsync(CancellationToken.None));
        }

        Assert.Null(Load(fileId).UpscaleCheckedAtUtc);
        using (var db = _db.NewContext())
        {
            Assert.True(await Service(db).RunAsync(CancellationToken.None));
        }

        Assert.Equal(UpscaleDetector.Upscaled, Load(fileId).UpscaleFactor);
    }

    [Fact]
    public async Task The_pass_waits_for_an_artifact_build_before_reading_a_file()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 2, 10, 10);
        var id = SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"));
        var gate = new Maki.Api.Jobs.ArtifactBuildGate(NullLogger<Maki.Api.Jobs.ArtifactBuildGate>.Instance);

        Task<bool> run;
        using (await gate.EnterAsync("test", CancellationToken.None))
        {
            var db = _db.NewContext();
            run = Task.Run(async () =>
            {
                using (db)
                {
                    return await new ChapterFileMeasureService(db, TestQuality.Create(),
                        NullLogger<ChapterFileMeasureService>.Instance, buildGate: gate) { DelayBetweenFiles = TimeSpan.Zero }
                        .RunAsync(CancellationToken.None);
                }
            });
            await Task.Delay(300);
            Assert.False(run.IsCompleted);
            Assert.Null(Load(id).MeasuredAtUtc);
        }

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.NotNull(Load(id).MeasuredAtUtc);
    }

    [Fact]
    public async Task A_file_the_upscale_check_does_not_read_is_checked_while_a_build_runs()
    {
        var seriesId = SeedSeries();
        var (narrow, _, _) = SeedCheckable(seriesId, "Series 001.cbz", file: f => f.MedianWidth = 1000);
        var gate = new Maki.Api.Jobs.ArtifactBuildGate(NullLogger<Maki.Api.Jobs.ArtifactBuildGate>.Instance);

        using (await gate.EnterAsync("test", CancellationToken.None))
        using (var db = _db.NewContext())
        {
            var run = new ChapterFileMeasureService(db, TestQuality.Create(),
                NullLogger<ChapterFileMeasureService>.Instance, buildGate: gate) { DelayBetweenFiles = TimeSpan.Zero }
                .RunAsync(CancellationToken.None);
            Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        Assert.NotNull(Load(narrow).UpscaleCheckedAtUtc);
    }

    [Fact]
    public async Task Waiting_for_a_build_does_not_count_against_the_upscale_check_budget()
    {
        var seriesId = SeedSeries();
        TestQuality.WriteUpscaledCbz(Path.Combine(_root, "Series", "Series 001.cbz"), 3);
        TestQuality.WriteUpscaledCbz(Path.Combine(_root, "Series", "Series 002.cbz"), 3);
        var (first, _, _) = SeedCheckable(seriesId, "Series 001.cbz");
        var (second, _, _) = SeedCheckable(seriesId, "Series 002.cbz");
        var gate = new Maki.Api.Jobs.ArtifactBuildGate(NullLogger<Maki.Api.Jobs.ArtifactBuildGate>.Instance);

        Task<bool> run;
        using (await gate.EnterAsync("test", CancellationToken.None))
        {
            var db = _db.NewContext();
            run = Task.Run(async () =>
            {
                using (db)
                {
                    return await new ChapterFileMeasureService(db, TestQuality.Create(),
                        NullLogger<ChapterFileMeasureService>.Instance, buildGate: gate)
                    {
                        DelayBetweenFiles = TimeSpan.Zero,
                        UpscaleCheckBudget = TimeSpan.FromSeconds(3)
                    }.RunAsync(CancellationToken.None);
                }
            });
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.Null(Load(first).UpscaleCheckedAtUtc);
        }

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(UpscaleDetector.Upscaled, Load(first).UpscaleFactor);
        Assert.Equal(UpscaleDetector.Upscaled, Load(second).UpscaleFactor);
    }

    [Fact]
    public async Task Each_file_read_leaves_the_page_cache_unless_a_reader_opened_it_recently()
    {
        var seriesId = SeedSeries();
        var read = Path.Combine(_root, "Series", "Series 001.cbz");
        var unread = Path.Combine(_root, "Series", "Series 002.cbz");
        var upscaled = Path.Combine(_root, "Series", "Series 003.cbz");
        TestQuality.WriteCbz(read, 2, 10, 10);
        TestQuality.WriteCbz(unread, 2, 10, 10);
        TestQuality.WriteUpscaledCbz(upscaled, 3);
        SeedFile(seriesId, Path.Combine("Series", "Series 001.cbz"));
        SeedFile(seriesId, Path.Combine("Series", "Series 002.cbz"));
        SeedCheckable(seriesId, "Series 003.cbz");
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        await using (await archives.OpenPageAsync(read, "001.png", CancellationToken.None))
        {
        }

        var dropped = new List<string>();
        using (var db = _db.NewContext())
        {
            Assert.True(await new ChapterFileMeasureService(db, TestQuality.Create(),
                NullLogger<ChapterFileMeasureService>.Instance, archives: archives)
            {
                DelayBetweenFiles = TimeSpan.Zero,
                DropCache = path => dropped.Add(Path.GetFullPath(path))
            }.RunAsync(CancellationToken.None));
        }

        // The narrow files get no upscale read, so each is dropped once, after it was measured.
        Assert.Equal([Path.GetFullPath(unread), Path.GetFullPath(upscaled)], dropped);
        archives.Handles.Invalidate(read);
    }

    [Fact]
    public void Dto_serialises_the_tier_as_its_lowercase_name()
    {
        var options = new JsonOptions().JsonSerializerOptions;
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        var dto = ChapterFileQualityDto.From(new ChapterFile { Tier = QualityTier.Scanlator, Group = "Oak" });

        var json = JsonSerializer.Serialize(dto, options);

        Assert.Contains("\"tier\":\"scanlator\"", json);
        Assert.Contains("\"measured\":false", json);
    }
}

public class ChapterFileQualityServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maki-quality-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_file_locked_by_another_handle_is_left_unmeasured_for_a_retry()
    {
        var path = Path.Combine(_root, "Series 001.cbz");
        TestQuality.WriteCbz(path, 2, 10, 10);
        var file = new ChapterFile { RelativePath = "Series 001.cbz", SourceName = "import" };

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            TestQuality.Create().Stamp(file, path, null, null, 0, CancellationToken.None);
        }

        Assert.Null(file.MeasuredAtUtc);
        Assert.Null(file.PageCount);
    }

    [Fact]
    public void A_zip_of_garbage_bytes_is_stamped_unknown()
    {
        var path = Path.Combine(_root, "Series 001.cbz");
        File.WriteAllBytes(path, Enumerable.Range(0, 4096).Select(i => (byte)(i * 37)).ToArray());
        var file = new ChapterFile { RelativePath = "Series 001.cbz", SourceName = "import" };

        TestQuality.Create().Stamp(file, path, null, null, 0, CancellationToken.None);

        Assert.NotNull(file.MeasuredAtUtc);
        Assert.Equal(0, file.PageCount);
        Assert.Equal("unknown", file.ImageFormat);
    }

    [Fact]
    public void Restamping_with_less_information_keeps_the_earlier_tier_and_group()
    {
        var file = new ChapterFile
        {
            RelativePath = "Series 001.cbz", SourceName = "gone-source", Tier = QualityTier.Scanlator, Group = "Oak"
        };

        ChapterFileQualityService.StampTierOnly(file, null, null);

        Assert.Equal(QualityTier.Scanlator, file.Tier);
        Assert.Equal("Oak", file.Group);
    }

    [Fact]
    public void Remeasuring_with_less_information_keeps_the_earlier_tier_and_group()
    {
        var path = Path.Combine(_root, "Series 001.cbz");
        TestQuality.WriteCbz(path, 2, 10, 10);
        var file = new ChapterFile
        {
            RelativePath = "Series 001.cbz", SourceName = "gone-source", Tier = QualityTier.Official, Group = "Publisher"
        };

        TestQuality.Create().Stamp(file, path, null, null, 0, CancellationToken.None);

        Assert.NotNull(file.MeasuredAtUtc);
        Assert.Equal(QualityTier.Official, file.Tier);
        Assert.Equal("Publisher", file.Group);
    }

    [Theory]
    [InlineData("import")]
    [InlineData("rescan")]
    [InlineData("Manual")]
    [InlineData("relink")]
    [InlineData("health")]
    public void A_sentinel_source_reads_its_tier_and_group_from_the_file_name(string sourceName)
    {
        var file = new ChapterFile
        {
            RelativePath = Path.Combine("Series", "Series v01 (2024) (Digital) (1r0n).cbz"), SourceName = sourceName
        };
        var quality = TestQuality.Create();

        var (kind, group) = quality.ResolveProvenance(file, null);
        ChapterFileQualityService.StampTierOnly(file, kind, group);

        Assert.Equal(QualityTier.Volume, file.Tier);
        Assert.Equal("1r0n", file.Group);
    }

    [Fact]
    public void A_torrent_title_with_no_group_falls_back_to_the_file_name()
    {
        var file = new ChapterFile
        {
            RelativePath = Path.Combine("Series", "Series v03 (2021) (Digital) (1r0n).cbz"),
            SourceName = "torrent:nyaasi",
            ReleaseName = "Series v01-10 (2019-2023) (Digital)"
        };

        var (_, group) = TestQuality.Create().ResolveProvenance(file, null);

        Assert.Equal("1r0n", group);
    }

    [Fact]
    public void A_file_name_maki_built_is_never_read_for_a_group()
    {
        var file = new ChapterFile
        {
            RelativePath = Path.Combine("Series", "Series Ch.3 (The Return).cbz"),
            SourceName = "torrent:nyaasi",
            ReleaseName = "Series v01-10 (Digital)",
            NamedByMaki = true
        };

        var (_, group) = TestQuality.Create().ResolveProvenance(file, null);

        Assert.Null(group);
    }

    [Fact]
    public void A_torrent_title_group_wins_over_the_file_name()
    {
        var file = new ChapterFile
        {
            RelativePath = Path.Combine("Series", "Series v03 (Digital) (Kobo).cbz"),
            SourceName = "torrent:nyaasi",
            ReleaseName = "Series v01-10 (Digital) (1r0n)"
        };

        var (_, group) = TestQuality.Create().ResolveProvenance(file, null);

        Assert.Equal("1r0n", group);
    }

    [Fact]
    public void A_scanlator_source_link_with_no_group_falls_back_to_the_site_name()
    {
        var registry = new SourceRegistry([new FakeSource { Name = "nightscans", Kind = SourceKind.Scanlator }]);
        var mapping = new SourceMapping { SourceName = "nightscans", SourceSeriesId = "s" };
        var chapter = new Chapter { Number = 1 };
        chapter.SourceLinks.Add(new ChapterSourceLink { SourceMapping = mapping, SourceChapterId = "c1" });
        var file = new ChapterFile { RelativePath = "Series 001.cbz", SourceName = "nightscans" };

        var (kind, group) = TestQuality.Create(registry).ResolveProvenance(file, chapter);

        Assert.Equal(SourceKind.Scanlator, kind);
        Assert.Equal("nightscans", group);
    }
}

/// <summary>
/// Runs a real download through <see cref="ChapterDownloadProcessor"/> with pages served inline, so
/// the file it writes is the one that gets measured.
/// </summary>
public class ChapterDownloadQualityTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-dlquality-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _configDir;

    public ChapterDownloadQualityTests()
    {
        _configDir = Path.Combine(_root, "config");
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_downloaded_file_takes_its_tier_from_the_source_kind_and_is_measured()
    {
        var page = TestQuality.Png(30, 50);
        var source = new FakeSource
        {
            Name = "official",
            Kind = SourceKind.Official,
            OnGetPages = _ => new ChapterPages([new PageRequest("https://x.test/1.png", Data: page),
                new PageRequest("https://x.test/2.png", Data: page), new PageRequest("https://x.test/3.png", Data: page)])
        };
        var registry = new SourceRegistry([source]);

        int itemId;
        int chapterId;
        using (var db = _db.NewContext())
        {
            var root = new RootFolder { Path = Path.Combine(_root, "library") };
            Directory.CreateDirectory(root.Path); // the processor refuses to write into a missing root
            db.RootFolders.Add(root);
            db.SaveChanges();
            var series = new Series
            {
                Title = "Series", SortTitle = "series", FolderName = "Series", RootFolderId = root.Id,
                Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            };
            var mapping = new SourceMapping { SourceName = "official", SourceSeriesId = "s" };
            series.SourceMappings.Add(mapping);
            db.Series.Add(series);
            db.SaveChanges();
            var chapter = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1" };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                ChapterId = chapter.Id, SourceMappingId = mapping.Id, SourceChapterId = "c1", Group = "Publisher"
            });
            var item = new DownloadQueueItem
            {
                SeriesId = series.Id, ChapterId = chapter.Id, SourceMappingId = mapping.Id,
                SourceChapterId = "c1", QueuedAt = DateTime.UtcNow
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
            chapterId = chapter.Id;
        }

        var availability = new SourceAvailability(_settings, registry);
        var queue = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, Sources.Resolver(registry, availability),
            NullLogger<DownloadQueueService>.Instance);
        using var batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
            new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
        using (var db = _db.NewContext())
        {
            var processor = new ChapterDownloadProcessor(
                db, registry, Sources.Resolver(registry, availability),
                new PageDownloader(new StubHttpClientFactory(""), queue, TimeProvider.System, NullLogger<PageDownloader>.Instance),
                new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()),
                new AppPaths(_configDir),
                new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings,
                    _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance),
                queue, new RecordingInbox(), new StatsEventService(db), new RecordingNotifications(), batches,
                availability, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
                new NamingService(_settings), TestQuality.Create(registry), new TestLocalizer(),
                new TestUserLocaleResolver(), _settings, NullLogger<ChapterDownloadProcessor>.Instance);

            Assert.Equal(DownloadOutcome.Settled, await processor.ProcessAsync(itemId, CancellationToken.None));
        }

        using (var db = _db.NewContext())
        {
            Assert.Equal(QueueStatus.Completed, db.DownloadQueue.Single(q => q.Id == itemId).Status);
            var file = db.Chapters.Include(c => c.ChapterFile).Single(c => c.Id == chapterId).ChapterFile!;
            Assert.Equal(QualityTier.Official, file.Tier);
            Assert.Equal("Publisher", file.Group);
            Assert.Equal(3, file.PageCount);
            Assert.Equal(30, file.MedianWidth);
            Assert.Equal(50, file.MedianHeight);
            Assert.Equal("png", file.ImageFormat);
            Assert.NotNull(file.MeasuredAtUtc);
        }
    }
}
