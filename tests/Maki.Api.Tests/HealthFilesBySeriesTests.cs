using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The Files tab with one row per series: what a row says, and the call for a whole series.</summary>
public sealed class HealthFilesBySeriesTests : IDisposable
{
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string temp = Directory.CreateTempSubdirectory("maki-health-series-").FullName;
    private readonly UpgradeWorld world;

    public HealthFilesBySeriesTests() : this(null) { }

    private HealthFilesBySeriesTests(TestDb? db)
    {
        world = new UpgradeWorld(db: db);
        Directory.CreateDirectory(world.Library);
    }

    public void Dispose() { world.Dispose(); Directory.Delete(temp, true); }

    private sealed class NoUserSettings : IUserSettings
    {
        public int UserId => 1;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private HealthOperationService Operations(MakiDbContext db) => new(db, world.Queue, Sources.Resolver(world.Registry, world.Availability),
        world.Archives, new EventBroadcaster(new NoopHubContext(), world.Db.ScopeFactory()),
        new KavitaScanService(null!, null!, world.Db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), TestQuality.Create());

    private HealthFilesBySeries Service(MakiDbContext db) =>
        new(db, new HealthMatchService(db), Operations(db), Sources.Resolver(world.Registry, world.Availability), new NoUserSettings(), NullLogger<HealthFilesBySeries>.Instance);

    private HealthFilesController Controller(MakiDbContext db) => new(Service(db), new TestCurrentUser(1), new TestLocalizer())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private async Task<HealthFilesBySeries.SeriesPage> Page(HealthFilesBySeries.Filter? filter = null, int page = 1)
    {
        using var db = world.Db.NewContext();
        return await Service(db).PageAsync(filter ?? new(State: "open"), page, default);
    }

    /// <summary>What today's list says for the same filter. Its Duplicate filter counts sets, so those are counted by copies.</summary>
    private async Task<int> ListedToday(HealthFilesBySeries.Filter filter)
    {
        using var db = world.Db.NewContext();
        var controller = new HealthController(db, null!, null!, new HealthMatchService(db), new TestCurrentUser(1), null!, new TestLocalizer(), null!, null!,
            NullLogger<HealthController>.Instance) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        return Body(await controller.Files(1, filter.Search, filter.RootId, filter.Kind, filter.State, filter.Case)).GetProperty("total").GetInt32();
    }

    private static JsonElement Body(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Camel);

    private async Task<RootFolder> Root(string path)
    {
        using var db = world.Db.NewContext();
        var root = new RootFolder { Path = path };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();
        return root;
    }

    private async Task<Series> Series(RootFolder root, string title, string? folder = null)
    {
        using var db = world.Db.NewContext();
        var series = new Series { Title = title, SortTitle = title, RootFolderId = root.Id, FolderName = folder ?? title };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        return series;
    }

    /// <summary>One file of the series with the chapters it holds, or an unlinked one when there are none.</summary>
    private async Task<HealthFile> File(RootFolder root, Series? series, string path, decimal[]? chapters = null, int? volume = null,
        string[]? open = null, string state = "open", string? hash = null, bool missing = false)
    {
        using var db = world.Db.NewContext();
        ChapterFile? record = null;
        if (series != null && (chapters != null || volume != null))
        {
            record = new ChapterFile { SeriesId = series.Id, RelativePath = path, Size = 10 };
            db.ChapterFiles.Add(record);
            await db.SaveChangesAsync();
            if (chapters == null) db.Chapters.Add(new Chapter { SeriesId = series.Id, Volume = volume, ChapterFileId = record.Id });
            foreach (var number in chapters ?? []) db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = number, Volume = volume, ChapterFileId = record.Id });
        }
        var file = new HealthFile
        {
            RootFolderId = root.Id, SeriesId = record == null ? null : series!.Id, ChapterFileId = record?.Id, RelativePath = path,
            Size = missing ? -1 : 10, ModifiedAt = DateTime.MinValue, Status = "complete", Version = "v1", ContentHash = hash,
        };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        foreach (var kind in open ?? [])
            db.HealthFindings.Add(new HealthFinding { FileId = file.Id, Version = "v1", Kind = kind, Severity = "error", State = state });
        await db.SaveChangesAsync();
        return file;
    }

    /// <summary>Two series with trouble, one without, files in and outside series folders, and rows the list leaves out.</summary>
    private async Task<(RootFolder Root, Series Few, Series Many)> Library()
    {
        var root = await Root(temp);
        var few = await Series(root, "Few");
        var many = await Series(root, "Many");
        var fine = await Series(root, "Fine");
        await File(root, fine, "Fine/Fine 001.cbz", [1]);

        await File(root, few, "Few/Few 001.cbz", [1], open: ["sizeMismatch"]);
        await File(root, few, "Few/Few 002.cbz", [2], open: ["duplicate"], hash: "same");
        await File(root, few, "Few/copy/Few 002.cbz", open: ["duplicate", "unlinked"], hash: "same");
        await File(root, few, "Few/Few 003.cbz", [3], open: ["missing"], state: "ignored", missing: true);

        await File(root, many, "Many/Many 010.cbz", [10], open: ["missing"], missing: true);
        await File(root, many, "Many/Many 009.cbz", [9], open: ["missing", "sizeMismatch"], missing: true);
        await File(root, many, "Many/Many 002.cbz", [2]);
        await File(root, many, "Many/Many 003-005.cbz", [3, 4, 5], open: ["corrupt"]);
        await File(root, many, "Many/Many v01.cbz", volume: 1);
        await File(root, many, "Many/Many 011.cbz", open: ["unlinked"]);

        await File(root, null, "Loose/a 01.cbz", open: ["unlinked"]);
        await File(root, null, "Loose/a 02.cbz", open: ["unlinked"]);
        await File(root, null, "Odd/b 01.cbz", open: ["unlinked", "corrupt"]);

        // Neither is in today's list: a finding of a version since replaced, and a file that is gone.
        var replaced = await File(root, few, "Few/Few 004.cbz", [4], open: ["missing"]);
        var gone = await File(root, few, "Few/Few 005.cbz", [5], open: ["missing"]);
        using var db = world.Db.NewContext();
        await db.HealthFiles.Where(f => f.Id == replaced.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Version, "v2"));
        await db.HealthFiles.Where(f => f.Id == gone.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, true));
        db.Chapters.Add(new Chapter { SeriesId = many.Id, Number = 11 });
        db.SourceMappings.Add(new SourceMapping { SeriesId = many.Id, SourceName = UpgradeWorld.Agg, SourceSeriesId = "many" });
        await db.SaveChangesAsync();
        return (root, few, many);
    }

    [Fact]
    public async Task Series_come_with_the_most_broken_one_first_and_the_files_of_none_at_the_end()
    {
        var (_, few, many) = await Library();

        var page = await Page();

        Assert.Equal([many.Id, few.Id], page.Items.Select(r => r.Id));
        Assert.Equal(2, page.Total);
        var worst = page.Items[0];
        Assert.Equal((4, 6), (worst.Files, worst.Total));
        // The file that is missing and of another size counts once, as missing.
        Assert.Equal([new("missing", 2), new("damaged", 1), new("unlinked", 1)], worst.Groups);
        Assert.Equal([new("download", 3), new("import", 1)], worst.Actions);

        var other = page.Items[1];
        Assert.Equal((3, 5), (other.Files, other.Total));
        Assert.Equal([new("duplicate", 2), new("sizeMismatch", 1)], other.Groups);
        Assert.Equal(["compare", "records"], other.Actions.Select(a => a.Kind));
        Assert.NotNull(other.Actions[0].FileId);

        Assert.Equal((3, 2), (page.Loose!.Files, page.Loose.Folders));
        Assert.Equal(["Loose", "Odd"], page.Loose.Names);
        Assert.Equal(2, page.Kinds.Single(k => k.Kind == "sizeMismatch").Count);
    }

    [Fact]
    public async Task A_row_runs_through_its_files_in_reading_order()
    {
        var (_, few, many) = await Library();

        var row = (await Page()).Items.Single(r => r.Id == many.Id);
        // Volume 1, 2, 3 to 5, 9 and 10, 11.
        Assert.Equal(
            [new("fine", 2, null, null), new("damaged", 1, "3", "3"), new("missing", 2, "9", "10"), new("unlinked", 1, "11", "11")],
            row.Runs);

        using var db = world.Db.NewContext();
        var map = (await Service(db).MapAsync(many.Id, new(State: "open"), default))!;
        Assert.Equal(row.Total, map.Files.Count);
        Assert.Equal((null, 1, 1), (map.Files[0].Number, map.Files[0].Volume, map.Files[0].VolumeEnd));
        Assert.Equal((3m, 5m, (int?)null), (map.Files[2].Number, map.Files[2].NumberEnd, map.Files[2].Volume));
        Assert.Equal([false, false, true, true, true, true], map.Files.Select(f => f.Listed));
        var unlinked = map.Files[^1];
        Assert.Equal((11m, false, true), (unlinked.Number, unlinked.Linked, unlinked.Importable));
        // Answered before, which the state asked for doesn't show.
        var other = (await Service(db).MapAsync(few.Id, new(State: "open"), default))!;
        Assert.Equal("Few/Few 003.cbz", Assert.Single(other.Files, f => f.Reviewed).RelativePath);
        // The details name the series by the record or the folder, and none for a file that sits in no series.
        Assert.Equal(many.Id, (await Service(db).SeriesOfAsync(map.Files[2].Id, default))?.Id);
        Assert.Equal(many.Id, (await Service(db).SeriesOfAsync(unlinked.Id, default))?.Id);
        Assert.Null(await Service(db).SeriesOfAsync(await db.HealthFiles.Where(f => f.RelativePath == "Loose/a 01.cbz").Select(f => f.Id).SingleAsync(), default));
    }

    public static TheoryData<string?, string?, string?, string?> Filters()
    {
        var all = new TheoryData<string?, string?, string?, string?>();
        foreach (var state in new[] { null, "open", "acknowledged", "ignored", "resolved" })
        foreach (var kind in new[] { null, "missing", "corrupt", "sizeMismatch", "unlinked" })
        foreach (var search in new[] { null, "00" })
            all.Add(state, kind, search, null);
        all.Add("open", "unlinked", null, "import");
        all.Add("open", "unlinked", null, "outside");
        return all;
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_files_of_all_rows_are_the_number_of_todays_list(string? state, string? kind, string? search, string? fileCase)
    {
        await Library();
        var filter = new HealthFilesBySeries.Filter(search, null, kind, state, fileCase);

        var page = await Page(filter);

        Assert.Equal(await ListedToday(filter), page.Files);
        Assert.Equal(page.Files, page.Items.Sum(r => r.Files) + (page.Loose?.Files ?? 0));
    }

    [Fact]
    public async Task Pages_of_series_say_how_many_files_came_before()
    {
        var root = await Root(temp);
        for (var i = 1; i <= HealthFilesBySeries.PageSize + 2; i++)
        {
            var series = await Series(root, $"S{i:00}");
            await File(root, series, $"S{i:00}/1.cbz", [1], open: ["missing"], missing: true);
            await File(root, series, $"S{i:00}/2.cbz", [2], open: ["missing"], missing: true);
        }

        var second = await Page(page: 2);

        Assert.Equal(["S31", "S32"], second.Items.Select(r => r.Title));
        Assert.Equal((32, 64, 60), (second.Total, second.Files, second.Before));
        Assert.Null(second.Loose);
    }

    [Fact]
    public async Task A_search_finds_a_title_that_no_path_holds()
    {
        var root = await Root(temp);
        var series = await Series(root, "The Lantern Keeper", "Lampion");
        using (var db = world.Db.NewContext())
        {
            var s = await db.Series.SingleAsync(x => x.Id == series.Id);
            s.OriginalTitle = "Tourou no Bannin";
            s.AltTitles = [new LocalizedTitle("Gardien de Lanterne", "fr")];
            await db.SaveChangesAsync();
        }
        await File(root, series, "Lampion/1.cbz", [1], open: ["missing"], missing: true);

        Assert.Equal(series.Id, Assert.Single((await Page(new("lantern", State: "open"))).Items).Id);
        Assert.Equal(series.Id, Assert.Single((await Page(new("tourou", State: "open"))).Items).Id);
        Assert.Equal(series.Id, Assert.Single((await Page(new("gardien", State: "open"))).Items).Id);
        Assert.Single((await Page(new("Lampion/1", State: "open"))).Items);
        Assert.Empty((await Page(new("nowhere", State: "open"))).Items);
    }

    [Fact]
    public async Task Unfiltered_page_includes_fine_series_and_matches_map_totals()
    {
        var (_, few, many) = await Library();

        var page = await Page(new());

        Assert.Equal(3, page.Total);
        Assert.Equal(await ListedToday(new()), page.Files);
        var manyRow = page.Items.Single(r => r.Id == many.Id);
        Assert.Equal((6, 6), (manyRow.Files, manyRow.Total));
        Assert.Equal([new("missing", 2), new("damaged", 1), new("unlinked", 1)], manyRow.Groups);
        Assert.Equal([new("download", 3), new("import", 1)], manyRow.Actions);
        var fewRow = page.Items.Single(r => r.Id == few.Id);
        Assert.Equal((5, 5), (fewRow.Files, fewRow.Total));
        // Ignored missing file counts in Groups under state=null, while Actions only offer open findings.
        Assert.Equal([new("missing", 1), new("duplicate", 2), new("sizeMismatch", 1)], fewRow.Groups);
        Assert.Equal(["compare", "records"], fewRow.Actions.Select(a => a.Kind));
        Assert.Equal(3, page.Loose!.Files);
    }

    [Fact]
    public async Task Files_of_an_offline_folder_are_on_hold_and_last()
    {
        var gone = await Root(Path.Combine(temp, "gone"));
        var held = await Series(gone, "Held");
        for (var i = 1; i <= 5; i++) await File(gone, held, $"Held/{i}.cbz", [i], open: ["missing"], missing: true);
        var root = await Root(temp);
        var here = await Series(root, "Here");
        await File(root, here, "Here/1.cbz", [1], open: ["missing"], missing: true);
        using (var db = world.Db.NewContext())
        {
            db.HealthChecks.Add(new() { Id = $"root:{gone.Id}", Category = "storage", Status = "error", ParamsJson = """{"path":"x","offline":true}""" });
            db.SourceMappings.Add(new SourceMapping { SeriesId = held.Id, SourceName = UpgradeWorld.Agg, SourceSeriesId = "x" });
            await db.SaveChangesAsync();
        }

        var page = await Page();

        Assert.Equal([here.Id, held.Id], page.Items.Select(r => r.Id));
        Assert.True(page.Items[1].Offline);
        Assert.Empty(page.Items[1].Actions);
        using var read = world.Db.NewContext();
        var refused = Assert.IsAssignableFrom<ObjectResult>(await Controller(read).Repair(held.Id, new(["missing"], State: "open"), default));
        Assert.Equal(StatusCodes.Status409Conflict, refused.StatusCode);
        Assert.Contains("error.health.rootUnavailable", JsonSerializer.Serialize(refused.Value));
        Assert.Empty(read.HealthOperations);
    }

    /// <summary>A series whose files are all gone, every chapter of it listed by a source.</summary>
    private async Task<List<HealthFile>> AllMissing(int count)
    {
        world.Seed();
        world.AggListing = id => [.. Enumerable.Range(1, count).Select(i =>
            new SourceChapter(UpgradeWorld.Agg, id, $"a{i}", i.ToString(), i, null, null, "en", null))];
        using var db = world.Db.NewContext();
        var files = new List<HealthFile>();
        for (var i = 1; i <= count; i++)
        {
            var (_, record) = world.Chapter(i);
            files.Add(new HealthFile
            {
                RootFolderId = db.RootFolders.Single().Id, SeriesId = world.SeriesId, ChapterFileId = record, RelativePath = $"Series/Series {i:000}.cbz",
                Size = -1, ModifiedAt = DateTime.MinValue, Status = "complete", Version = $"v{i}",
            });
        }
        db.HealthFiles.AddRange(files);
        await db.SaveChangesAsync();
        db.HealthFindings.AddRange(files.Select(f => new HealthFinding { FileId = f.Id, Version = f.Version, Kind = "missing", Severity = "error", State = "open" }));
        await db.SaveChangesAsync();
        return files;
    }

    [Fact]
    public async Task One_call_queues_a_whole_series_and_names_the_file_that_changed_meanwhile()
    {
        const int count = 120;
        var files = await AllMissing(count);
        var changed = files[59];
        var listing = world.AggListing;
        world.AggListing = id =>
        {
            // The first file is being looked up, so the call has already settled what it will ask for.
            using var other = world.Db.NewContext();
            other.HealthFiles.Where(f => f.Id == changed.Id).ExecuteUpdate(u => u.SetProperty(f => f.Version, "newer"));
            return listing(id);
        };

        using (var db = world.Db.NewContext())
        {
            var body = Body(await Controller(db).Repair(world.SeriesId, new(["missing", "damaged"], State: "open"), default));
            Assert.Equal(count - 1, body.GetProperty("requested").GetInt32());
            var left = Assert.Single(body.GetProperty("failures").EnumerateArray());
            Assert.Equal(changed.Id, left.GetProperty("id").GetInt32());
            Assert.Equal("error.health.reviewStale", left.GetProperty("message").GetString());
        }

        using var read = world.Db.NewContext();
        // Its details then say that it is under way, and those of the one left out don't.
        Assert.Equal(("repair", "downloading", 0, 1), await Service(read).RunningAsync(files[0].Id, default) is { } running
            ? (running.Kind, running.Status, running.Done, running.Total) : default);
        Assert.Null(await Service(read).RunningAsync(changed.Id, default));
        Assert.Equal(count - 1, await read.HealthOperations.CountAsync(o => o.Status == "downloading"));
        Assert.Equal(count - 1, await read.DownloadQueue.CountAsync(q => q.HealthOperationId != null));
    }

    [Fact]
    public async Task What_already_downloads_is_not_asked_for_a_second_time()
    {
        var files = await AllMissing(2);
        using var db = world.Db.NewContext();
        var record = files[0].ChapterFileId;
        var own = new DownloadQueueItem { SeriesId = world.SeriesId, ChapterId = db.Chapters.Single(c => c.ChapterFileId == record).Id, Status = QueueStatus.Queued };
        db.DownloadQueue.Add(own);
        await db.SaveChangesAsync();

        // The other chapter's file has nothing on its way.
        var first = await Service(db).RepairAsync(world.SeriesId, ["missing"], new(State: "open"), 1, default);
        Assert.Equal(1, first.Requested);
        Assert.Equal([(files[0].Id, "error.health.downloadsActive")], first.Failures.Select(f => (f.Id, f.Key)));

        // A release can bring any chapter, whichever it names.
        await db.HealthOperations.ExecuteDeleteAsync();
        await db.DownloadQueue.ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = world.SeriesId, Protocol = AcquisitionProtocol.Torrent, Status = QueueStatus.Downloading, ReleaseInfoJson = "{}" });
        await db.SaveChangesAsync();
        var second = await Service(db).RepairAsync(world.SeriesId, ["missing"], new(State: "open"), 1, default);
        Assert.Equal(0, second.Requested);
        Assert.All(second.Failures, f => Assert.Equal("error.health.downloadsActive", f.Key));
    }

    [Fact]
    public async Task A_series_no_source_is_linked_to_is_refused_as_a_whole()
    {
        await AllMissing(2);
        using var db = world.Db.NewContext();
        await db.SourceMappings.ExecuteUpdateAsync(u => u.SetProperty(m => m.Enabled, false));

        var refused = Assert.IsAssignableFrom<ObjectResult>(await Controller(db).Repair(world.SeriesId, new(["missing"], State: "open"), default));

        Assert.Contains("error.download.noEnabledMapping", JsonSerializer.Serialize(refused.Value));
        Assert.Empty(db.HealthOperations);
    }

    [Fact]
    public async Task A_series_without_a_source_that_is_on_offers_to_find_one_instead_of_a_download()
    {
        await AllMissing(2);
        Assert.Equal([new("download", 2)], Assert.Single((await Page()).Items).Actions);

        // Every source is switched off for all series, while the links of this one stay as they were.
        await world.Settings.SetAsync(SettingKeys.SourcesDisabled, $"{UpgradeWorld.Agg},{UpgradeWorld.Official}");
        Assert.Equal([new("sources", 2)], Assert.Single((await Page()).Items).Actions);
        using var db = world.Db.NewContext();
        var refused = Assert.IsAssignableFrom<ObjectResult>(await Controller(db).Repair(world.SeriesId, new(["missing"], State: "open"), default));
        Assert.Contains("error.download.noEnabledMapping", JsonSerializer.Serialize(refused.Value));
        Assert.Empty(db.HealthOperations);

        await world.Settings.SetAsync(SettingKeys.SourcesDisabled, "");
        await db.SourceMappings.ExecuteDeleteAsync();
        Assert.Equal([new("sources", 2)], Assert.Single((await Page()).Items).Actions);
    }

    [Fact]
    public async Task A_file_in_a_running_review_and_one_no_source_has_are_left_out_with_their_reasons()
    {
        var files = await AllMissing(3);
        var listing = world.AggListing;
        world.AggListing = id => [.. listing(id).Where(c => c.Number != 2)];
        using var db = world.Db.NewContext();
        db.HealthOperations.Add(new HealthOperation { FileId = files[0].Id, Version = files[0].Version, Kind = "delete", Status = "review" });
        await db.SaveChangesAsync();

        var result = await Service(db).RepairAsync(world.SeriesId, ["missing"], new(State: "open"), 1, default);

        Assert.Equal(1, result.Requested);
        Assert.Equal([(files[0].Id, "error.health.operationActive"), (files[1].Id, "error.download.notListed")], result.Failures.Select(f => (f.Id, f.Key)));
    }

    [Fact]
    public async Task Ignored_files_and_other_kinds_are_not_downloaded_again()
    {
        var files = await AllMissing(3);
        using var db = world.Db.NewContext();
        await db.HealthFindings.Where(f => f.FileId == files[0].Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.State, "ignored"));
        await db.HealthFindings.Where(f => f.FileId == files[1].Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Kind, "sizeMismatch"));

        // Every state is listed, so all three are in the row, and its button still counts the one.
        Assert.Equal(new("download", 1), Assert.Single((await Page(new())).Items).Actions[0]);
        var result = await Service(db).RepairAsync(world.SeriesId, ["missing", "damaged"], new(), 1, default);

        Assert.Equal(1, result.Requested);
        Assert.Equal(files[2].Id, Assert.Single(db.HealthOperations.AsNoTracking()).FileId);
    }

    [Fact]
    public async Task A_file_only_indexed_so_far_is_read_in_full_first()
    {
        world.Seed();
        var (_, record) = world.Chapter(1, onDisk: true);
        using var db = world.Db.NewContext();
        var file = new HealthFile
        {
            RootFolderId = db.RootFolders.Single().Id, SeriesId = world.SeriesId, ChapterFileId = record, RelativePath = "Series/Series 001.cbz",
            Size = 10, Status = "complete", Version = "v1",
        };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        db.HealthFindings.Add(new HealthFinding { FileId = file.Id, Version = "v1", Kind = "corrupt", Severity = "error", State = "open" });
        await db.SaveChangesAsync();

        var result = await Service(db).RepairAsync(world.SeriesId, ["damaged"], new(State: "open"), 1, default);

        Assert.Equal((0, 1), (result.Requested, result.Verifying));
        Assert.True(db.HealthScans.AsNoTracking().Single().Verify);
    }

    [Fact]
    public async Task The_same_call_twice_at_once_asks_for_each_file_once()
    {
        const int count = 6;
        var file = Path.Combine(temp, "twice.db");
        using var separate = new HealthFilesBySeriesTests(new TestDb(file, connectionPerContext: true));
        await separate.AllMissing(count);
        async Task<HealthFilesBySeries.RepairResult> Call()
        {
            using var db = separate.world.Db.NewContext();
            return await separate.Service(db).RepairAsync(separate.world.SeriesId, ["missing"], new(State: "open"), 1, default);
        }

        var both = await Task.WhenAll(Task.Run(Call), Task.Run(Call));

        Assert.Equal(count, both.Sum(r => r.Requested));
        Assert.All(both.SelectMany(r => r.Failures), f => Assert.Equal("error.health.operationActive", f.Key));
        Assert.Equal(count, both.Sum(r => r.Failures.Count));
        using var read = separate.world.Db.NewContext();
        Assert.Equal(count, await read.HealthOperations.Select(o => o.FileId).Distinct().CountAsync());
        Assert.Equal(count, await read.HealthOperations.CountAsync());
    }

    /// <summary>Ticking files and asking for each was refused from the second file of a series on.</summary>
    [Fact]
    public async Task Picked_files_of_one_series_are_all_requested()
    {
        var files = await AllMissing(3);
        using var db = world.Db.NewContext();
        var controller = new HealthController(db, null!, Operations(db), new HealthMatchService(db), new TestCurrentUser(1), null!, new TestLocalizer(), null!, null!,
            NullLogger<HealthController>.Instance) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var body = Body(await controller.RepairBulk(new([.. files.Select(f => new HealthController.FileReview(f.Id, f.Version))]), default));

        Assert.Equal(3, body.GetProperty("requested").GetInt32());
        Assert.Empty(body.GetProperty("failures").EnumerateArray());
    }
}
