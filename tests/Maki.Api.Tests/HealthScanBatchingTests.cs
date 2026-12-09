using System.IO.Compression;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A sweep over files that have not changed only re-stamps them, in batches, and a start only
/// touches the staging folders still on disk.
/// </summary>
public sealed class HealthScanBatchingTests : IDisposable
{
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-batch-").FullName;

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

    private static readonly byte[] TinyArchiveBytes = BuildTinyArchive();

    private static byte[] BuildTinyArchive()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = zip.CreateEntry("001.png", CompressionLevel.NoCompression).Open();
            stream.Write([0x89, 0x50, 0x4E, 0x47]);
        }

        return ms.ToArray();
    }

    private string Archive(string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, TinyArchiveBytes);
        return path;
    }

    private async Task<(int RootId, List<int> FileIds)> SeedAnalysedAsync(int count)
    {
        using var db = fixture.NewContext();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var files = new List<HealthFile>(count);
        for (var i = 0; i < count; i++)
        {
            Archive($"s/c{i}.cbz");
            files.Add(new HealthFile { RootFolderId = folder.Id, RelativePath = Path.Combine("s", $"c{i}.cbz") });
        }

        db.HealthFiles.AddRange(files);
        await db.SaveChangesAsync();

        var scanner = new HealthScanService(db);
        foreach (var file in files)
        {
            await scanner.AnalyzeAsync(file, root, true, default);
        }

        return (folder.Id, [.. files.Select(f => f.Id)]);
    }

    private async Task<HealthScan> ScanAsync(int rootId)
    {
        using var db = fixture.NewContext();
        var scan = new HealthScan { RootFolderId = rootId };
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan, default);
        return scan;
    }

    [Fact]
    public async Task Unchanged_files_are_stamped_without_their_analysis_changing()
    {
        var (rootId, ids) = await SeedAnalysedAsync(60);
        Dictionary<int, (string Json, string Version, DateTime? At)> before;
        using (var db = fixture.NewContext())
        {
            before = db.HealthFiles.ToDictionary(f => f.Id, f => (f.AnalysisJson, f.Version, f.AnalyzedAt));
        }

        await Task.Delay(20);
        var started = DateTime.UtcNow;
        var scan = await ScanAsync(rootId);

        Assert.Equal("completed", scan.Status);
        Assert.Equal(60, scan.Completed);
        using var check = fixture.NewContext();
        foreach (var file in check.HealthFiles.Where(f => ids.Contains(f.Id)))
        {
            Assert.Equal(before[file.Id].Json, file.AnalysisJson);
            Assert.Equal(before[file.Id].Version, file.Version);
            Assert.True(file.AnalyzedAt >= started.AddSeconds(-1) && file.AnalyzedAt > before[file.Id].At,
                $"file {file.Id} was not re-stamped");
        }
    }

    [Fact]
    public async Task A_changed_file_among_unchanged_ones_is_analysed_again()
    {
        var (rootId, ids) = await SeedAnalysedAsync(30);
        string changedVersion;
        using (var db = fixture.NewContext())
        {
            changedVersion = db.HealthFiles.Single(f => f.Id == ids[7]).Version;
        }

        File.Delete(Path.Combine(root, "s", "c7.cbz"));
        File.WriteAllBytes(Path.Combine(root, "s", "c7.cbz"), [1, 2, 3]);

        var scan = await ScanAsync(rootId);

        Assert.Equal(30, scan.Completed);
        using var check = fixture.NewContext();
        var changed = check.HealthFiles.Single(f => f.Id == ids[7]);
        Assert.NotEqual(changedVersion, changed.Version);
        Assert.Equal(3, changed.Size);
        Assert.Contains(check.HealthFindings, f => f.FileId == ids[7] && f.State == "open");
    }

    [Fact]
    public async Task Start_up_recovery_clears_only_finished_operations_staging_in_their_own_root()
    {
        using var db = fixture.NewContext();
        // The other root is listed first, so the sweep meets its copy of the folder before the owner's.
        var other = new RootFolder { Path = Directory.CreateTempSubdirectory("maki-health-other-").FullName };
        db.RootFolders.Add(other);
        await db.SaveChangesAsync();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        try
        {
            var file = new HealthFile { RootFolderId = folder.Id, RelativePath = "one.cbz", Status = "complete" };
            db.HealthFiles.Add(file);
            await db.SaveChangesAsync();
            HealthOperation Op(string status) => new() { FileId = file.Id, Status = status, Kind = "repair" };
            var cancelled = Op("cancelled");
            var completed = Op("completed");
            var failed = Op("failed");
            var cancelledNoFolder = Op("cancelled");
            db.HealthOperations.AddRange(cancelled, completed, failed, cancelledNoFolder);
            await db.SaveChangesAsync();

            string Stage(string rootPath, int id, string name)
            {
                var path = Path.Combine(rootPath, ".maki", "health", id.ToString(), name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, [1]);
                return path;
            }

            var cancelledStage = Stage(root, cancelled.Id, "chapter-1.cbz");
            var completedRollback = Stage(root, completed.Id, "original.cbz");
            var completedOther = Stage(root, completed.Id, "chapter-1.cbz");
            var failedStage = Stage(root, failed.Id, "original.cbz");
            var otherRoot = Stage(other.Path, cancelled.Id, "chapter-1.cbz");
            Directory.CreateDirectory(Path.Combine(root, ".maki", "health", "not-an-id"));

            await Operations(db).RecoverAsync(default);

            Assert.False(Directory.Exists(Path.GetDirectoryName(cancelledStage)));
            Assert.False(File.Exists(completedRollback));
            Assert.True(File.Exists(completedOther));
            Assert.True(File.Exists(failedStage));
            Assert.True(File.Exists(otherRoot));
            Assert.True(Directory.Exists(Path.Combine(root, ".maki", "health", "not-an-id")));
        }
        finally
        {
            Directory.Delete(other.Path, true);
        }
    }
}
