using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A library folder that is offline: what the scan writes down, what the page is told, and that every
/// fix is refused while nobody can see the files.
/// </summary>
public sealed class HealthOfflineRootTests : IDisposable
{
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly UpgradeWorld world = new();
    private readonly string temp = Directory.CreateTempSubdirectory("maki-health-offline-").FullName;

    public void Dispose() { world.Dispose(); Directory.Delete(temp, true); }

    private string Gone => Path.Combine(temp, "gone");

    private HealthOperationService Operations(MakiDbContext db) => new(db, null!, null!,
        new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        new EventBroadcaster(new NoopHubContext(), world.Db.ScopeFactory()),
        new KavitaScanService(null!, null!, world.Db.ScopeFactory(), NullLogger<KavitaScanService>.Instance),
        TestQuality.Create());

    private HealthController Controller(MakiDbContext db) =>
        new(db, null!, Operations(db), new HealthMatchService(db), new TestCurrentUser(1), null!, new TestLocalizer(), null!, null!, NullLogger<HealthController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private async Task RefreshAsync(bool asked = false)
    {
        using var db = world.Db.NewContext();
        var services = new ServiceCollection().AddSingleton(world.Queue).BuildServiceProvider();
        await new HealthMonitor(db, null!, world.Settings, world.Paths, world.Registry, world.Availability,
            services, new RecordingNotifications(), world.Inbox, new TestLocalizer(), new TestUserLocaleResolver(), null!, new HealthRefreshGate())
            .RefreshAsync(CancellationToken.None, asked);
    }

    private static JsonElement Body(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Camel);

    private async Task<JsonElement> Overview()
    {
        using var db = world.Db.NewContext();
        return Body(await Controller(db).Overview(default));
    }

    private static string[] Notes(JsonElement overview) =>
        overview.GetProperty("scanNotes").EnumerateArray().Select(n => n.GetString()!).ToArray();

    private static async Task<RootFolder> Root(MakiDbContext db, string path, string? check = null)
    {
        var root = new RootFolder { Path = path };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();
        if (check != null)
            db.HealthChecks.Add(new() { Id = $"root:{root.Id}", Category = "storage", Status = "error", MessageKey = "health.check.notWritable", ParamsJson = check });
        await db.SaveChangesAsync();
        return root;
    }

    /// <summary>Tracked files the last scan could not find, one chapter each, all in one series folder.</summary>
    private static async Task<List<HealthFile>> Missing(MakiDbContext db, RootFolder root, string folder, int count)
    {
        var series = new Series { Title = folder, SortTitle = folder, RootFolderId = root.Id, FolderName = folder };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        var files = new List<HealthFile>();
        for (var i = 1; i <= count; i++)
        {
            var relative = Path.Combine(folder, $"{folder} {i:000}.cbz");
            var record = new ChapterFile { SeriesId = series.Id, RelativePath = relative, Size = 10 };
            db.ChapterFiles.Add(record);
            await db.SaveChangesAsync();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = i, ChapterFileId = record.Id });
            var file = new HealthFile
            {
                RootFolderId = root.Id, SeriesId = series.Id, ChapterFileId = record.Id, RelativePath = relative,
                Size = -1, ModifiedAt = DateTime.MinValue, Status = "complete", Version = $"{folder}-{i}",
            };
            db.HealthFiles.Add(file);
            await db.SaveChangesAsync();
            db.HealthFindings.Add(new HealthFinding { FileId = file.Id, Version = file.Version, Kind = "missing", Severity = "error", State = "open" });
            files.Add(file);
        }
        await db.SaveChangesAsync();
        return files;
    }

    [Fact]
    public async Task The_empty_mount_point_of_a_share_that_dropped_off_is_offline_not_a_library_of_missing_files()
    {
        Directory.CreateDirectory(Gone);
        using (var db = world.Db.NewContext())
        {
            var root = await Root(db, Gone);
            var series = new Series { Title = "Lanterns", SortTitle = "lanterns", RootFolderId = root.Id, FolderName = "Lanterns" };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            db.ChapterFiles.Add(new ChapterFile { SeriesId = series.Id, RelativePath = "Lanterns/v01.cbz", DateAdded = DateTime.UtcNow });
            var scan = new HealthScan { RootFolderId = root.Id };
            db.HealthScans.Add(scan);
            await db.SaveChangesAsync();

            await new HealthScanService(db).RunAsync(scan, default);

            Assert.Equal([new SkippedRoot(root.Id, Gone, HealthScanProblems.Offline)], HealthScanProblems.Parse(scan.Error)!.Roots);
            Assert.Empty(db.HealthFindings.Where(f => f.Kind == "missing"));
        }

        await RefreshAsync();

        using var read = world.Db.NewContext();
        var check = read.HealthChecks.AsNoTracking().ToList().Single(c => c.ParamsJson?.Contains("gone") == true && c.Category == "storage");
        Assert.Equal("error", check.Status);
        Assert.Contains("\"offline\":true", check.ParamsJson);
    }

    [Fact]
    public async Task Open_problems_come_with_as_many_files_as_the_list_has_for_them()
    {
        using (var seed = world.Db.NewContext())
        {
            var files = await Missing(seed, await Root(seed, temp), "Lanterns", 4);
            seed.HealthFindings.Add(new HealthFinding { FileId = files[0].Id, Version = files[0].Version, Kind = "duplicate", State = "open" });
            // Neither is in the list: the problem of a version since replaced, and one in a file that is gone.
            files[1].Version = "newer";
            files[2].Removed = true;
            await seed.SaveChangesAsync();
        }
        using var db = world.Db.NewContext();
        var overview = await Overview();
        Assert.Equal(5, overview.GetProperty("openFindings").GetInt32());
        Assert.Equal(2, overview.GetProperty("openFiles").GetInt32());
        Assert.Equal(2, Body(await Controller(db).Files(state: "open")).GetProperty("total").GetInt32());
    }

    private const string OfflineCheck = """{"path":"x","offline":true}""";
    private const string ReadOnlyCheck = """{"path":"x","offline":false}""";

    [Fact]
    public async Task A_scan_names_the_folder_it_skipped_until_a_scan_of_that_folder_finishes()
    {
        int rootId;
        using (var db = world.Db.NewContext())
        {
            rootId = (await Root(db, Gone)).Id;
            var scan = new HealthScan();
            db.HealthScans.Add(scan);
            await db.SaveChangesAsync();
            await new HealthScanService(db).RunAsync(scan, default);
            Assert.Equal("partial", scan.Status);
            Assert.Equal([new SkippedRoot(rootId, Gone, HealthScanProblems.Offline)], HealthScanProblems.Parse(scan.Error)!.Roots.Where(r => r.Id == rootId));
        }

        var skipped = await Overview();
        Assert.Contains($"health.scan.rootOffline(path={Gone})", Notes(skipped));
        Assert.Equal("partial", skipped.GetProperty("lastFullScan").GetProperty("status").GetString());
        Assert.DoesNotContain("{", skipped.GetProperty("scans")[0].GetProperty("error").GetString());

        Directory.CreateDirectory(Gone);
        using (var db = world.Db.NewContext())
        {
            var again = new HealthScan { RootFolderId = rootId };
            db.HealthScans.Add(again);
            await db.SaveChangesAsync();
            await new HealthScanService(db).RunAsync(again, default);
            Assert.Equal("completed", again.Status);
        }
        Assert.DoesNotContain(Notes(await Overview()), n => n.Contains(Gone));
    }

    [Fact]
    public void Problems_are_read_back_to_the_last_scan_of_the_whole_library()
    {
        static HealthScan Done(string? error, int? root = null, int? series = null) =>
            new() { FinishedAt = DateTime.UtcNow, Error = error, RootFolderId = root, SeriesId = series };
        var one = HealthScanProblems.WithRoot(null, new RootFolder { Id = 1, Path = temp }, new UnauthorizedAccessException());
        var both = HealthScanProblems.WithRoot(one, new RootFolder { Id = 2, Path = temp }, new InvalidOperationException());

        var (roots, unread, stored) = HealthScanProblems.Outstanding(
        [
            new HealthScan { Status = "running" },
            Done(null, series: 7),
            Done(HealthScanProblems.WithFile(HealthScanProblems.WithFile(null, 2), 2), root: 2),
            // Root 2 was scanned after this, so what it could not read then no longer counts.
            Done(HealthScanProblems.WithFile(HealthScanProblems.WithFile(HealthScanProblems.WithFile(both, 1), 2), 2)),
            Done("Root 3: older than the last full scan"),
        ]);

        // Root 2 has had a scan of its own since; a series scan says nothing about the rest of its root.
        Assert.Equal([new SkippedRoot(1, temp, HealthScanProblems.Denied)], roots);
        Assert.Equal(new Dictionary<int, int> { [2] = 2, [1] = 1 }, unread);
        Assert.Null(stored);
    }

    [Fact]
    public async Task The_note_outlasts_a_busy_day_of_series_scans()
    {
        using (var db = world.Db.NewContext())
        {
            var root = await Root(db, Gone);
            db.HealthScans.Add(new() { Status = "partial", FinishedAt = DateTime.UtcNow, Error = HealthScanProblems.WithRoot(null, root, new DirectoryNotFoundException()) });
            for (var i = 0; i < 12; i++) db.HealthScans.Add(new() { Status = "completed", FinishedAt = DateTime.UtcNow, SeriesId = i + 1 });
            await db.SaveChangesAsync();
        }

        Assert.Contains($"health.scan.rootOffline(path={Gone})", Notes(await Overview()));
    }

    [Fact]
    public async Task With_automatic_scanning_off_only_the_files_on_hold_are_looked_at_again()
    {
        await world.Settings.SetAsync(SettingKeys.HealthOptions,
            JsonSerializer.Serialize(new HealthOptions { AutomaticScanning = false }, HealthScanService.Json));
        int[] held;
        using (var db = world.Db.NewContext()) held = (await Missing(db, await Root(db, Gone, OfflineCheck), "Held", 2)).Select(f => f.Id).ToArray();

        Directory.CreateDirectory(Path.Combine(Gone, "Other"));
        await RefreshAsync();

        using var after = world.Db.NewContext();
        var scan = Assert.Single(after.HealthScans);
        Assert.Null(scan.RootFolderId);
        Assert.Equal(held, JsonSerializer.Deserialize<int[]>(scan.FileIdsJson));
    }

    [Fact]
    public async Task A_scan_from_before_reason_codes_keeps_its_text()
    {
        using (var db = world.Db.NewContext())
        {
            db.HealthScans.Add(new HealthScan { Status = "partial", FinishedAt = DateTime.UtcNow, Error = "Root 1: Root folder unavailable" });
            await db.SaveChangesAsync();
        }
        var overview = await Overview();
        Assert.Empty(Notes(overview));
        Assert.Equal("Root 1: Root folder unavailable", overview.GetProperty("scanNoteStored").GetString());
        Assert.Equal("Root 1: Root folder unavailable", overview.GetProperty("scans")[0].GetProperty("error").GetString());
    }

    [Fact]
    public async Task Files_of_an_offline_root_are_on_hold_and_not_gone()
    {
        int offlineId, readOnlyId, heldFile;
        using (var db = world.Db.NewContext())
        {
            var offline = await Root(db, Gone, OfflineCheck);
            var readOnly = await Root(db, temp, ReadOnlyCheck);
            (offlineId, readOnlyId) = (offline.Id, readOnly.Id);
            heldFile = (await Missing(db, offline, "Held", 3))[0].Id;
            await Missing(db, readOnly, "Gone", 2);
        }

        var roots = (await Overview()).GetProperty("roots").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetInt32());
        Assert.True(roots[offlineId].GetProperty("offline").GetBoolean());
        Assert.Equal(3, roots[offlineId].GetProperty("onHold").GetInt32());
        // Refusing a write is not being offline: what is missing there is really missing.
        Assert.False(roots[readOnlyId].GetProperty("offline").GetBoolean());
        Assert.Equal(0, roots[readOnlyId].GetProperty("onHold").GetInt32());

        using var read = world.Db.NewContext();
        var moves = Body(await Controller(read).Files(kind: "missing", state: "open")).GetProperty("moves");
        var gone = Assert.Single(moves.GetProperty("gone").EnumerateArray());
        Assert.Equal("Gone", gone.GetProperty("folder").GetString());
        Assert.Equal(2, gone.GetProperty("count").GetInt32());
        var held = Assert.Single(moves.GetProperty("onHold").EnumerateArray());
        Assert.Equal("Held", held.GetProperty("folder").GetString());
        Assert.Equal(3, held.GetProperty("count").GetInt32());
        Assert.True(Body(await Controller(read).FileDetail(heldFile, default)).GetProperty("rootOffline").GetBoolean());
    }

    [Fact]
    public async Task A_button_on_an_old_page_is_refused_with_the_plain_reason_and_changes_nothing()
    {
        List<HealthFile> files;
        using (var db = world.Db.NewContext()) files = await Missing(db, await Root(db, Gone), "Held", 2);
        var reviews = files.Select(f => new HealthController.FileReview(f.Id, f.Version)).ToArray();

        using (var db = world.Db.NewContext())
        {
            foreach (var result in new[]
                     {
                         await Controller(db).RepairBulk(new HealthController.BulkRepair(reviews), default),
                         await Controller(db).DeleteBulk(new HealthController.BulkDelete(reviews, true), default),
                     })
                Assert.Equal(["error.health.rootUnavailable", "error.health.rootUnavailable"],
                    Body(result).GetProperty("failures").EnumerateArray().Select(f => f.GetProperty("message").GetString()));
        }

        using var check = world.Db.NewContext();
        var ids = files.Select(f => f.ChapterFileId!.Value).ToList();
        Assert.Equal(2, await check.ChapterFiles.CountAsync(f => ids.Contains(f.Id)));
        Assert.Equal(2, await check.Chapters.CountAsync(c => c.ChapterFileId != null && ids.Contains(c.ChapterFileId.Value)));
        Assert.Empty(check.HealthOperations);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task A_folder_that_is_back_is_scanned_again(bool asked, bool automatic, bool scans)
    {
        await world.Settings.SetAsync(SettingKeys.HealthOptions,
            JsonSerializer.Serialize(new HealthOptions { AutomaticScanning = automatic }, HealthScanService.Json));
        int rootId;
        using (var db = world.Db.NewContext()) rootId = (await Root(db, Gone)).Id;

        await RefreshAsync(asked);
        using (var db = world.Db.NewContext())
        {
            Assert.Contains(rootId, await HealthMonitor.OfflineRootsAsync(db, default));
            Assert.Empty(db.HealthScans);
        }

        Directory.CreateDirectory(Gone);
        await RefreshAsync(asked);
        await RefreshAsync(asked);
        using (var db = world.Db.NewContext())
        {
            Assert.DoesNotContain(rootId, await HealthMonitor.OfflineRootsAsync(db, default));
            Assert.Equal(scans ? [rootId] : [], db.HealthScans.Select(s => s.RootFolderId!.Value).ToList());
        }
    }
}
