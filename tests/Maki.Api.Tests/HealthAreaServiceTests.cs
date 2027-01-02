using System.Collections.Specialized;
using System.Reflection;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Api.Services.NeedsYou;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using Quartz.Impl;

namespace Maki.Api.Tests;

/// <summary>What the Health page opens on: a state and one figure for each area, and what went away lately.</summary>
public sealed class HealthAreaServiceTests : IAsyncLifetime, IDisposable
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Areas = ["library", "files", "storage", "connections", "downloads", "jobs"];

    private readonly TestDb _db = new();
    private readonly StoppedClock _clock = new(Now);
    private readonly HealthRefreshGate _gate = new();
    private readonly DownloadDiskHold _disk;
    private readonly int _admin;
    private StdSchedulerFactory _schedulers = null!;
    private IScheduler _scheduler = null!;
    private int _chapter;

    public HealthAreaServiceTests()
    {
        _disk = new(_db.ScopeFactory(), _clock, NullLogger<DownloadDiskHold>.Instance, _ => long.MaxValue);
        _admin = _db.SeedUser("admin");
    }

    private sealed class IdleJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    public async Task InitializeAsync()
    {
        _schedulers = new StdSchedulerFactory(new NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = "health-areas-" + Guid.NewGuid().ToString("N"),
        });
        _scheduler = await _schedulers.GetScheduler();
    }

    public Task DisposeAsync() => _scheduler.Shutdown(waitForJobsToComplete: false);

    public void Dispose() => _db.Dispose();

    private Task ScheduleAsync(JobKey key, DateTimeOffset next) => _scheduler.ScheduleJob(
        JobBuilder.Create<IdleJob>().WithIdentity(key).Build(),
        TriggerBuilder.Create().WithIdentity(key.Name).StartAt(next).WithSimpleSchedule(s => s.WithIntervalInMinutes(15).RepeatForever()).Build());

    private HealthAreaService Service()
    {
        var user = new TestCurrentUser(_admin);
        var db = _db.NewContext(user.UserId, user.AllRootFolders);
        var sources = new SourceAvailability(new FakeAppSettings(), new SourceRegistry([]));
        INeedsYouCollector[] collectors =
        [
            new FolderOfflineCollector(), new DiskLowCollector(_disk), new ConnectionDownCollector(), new CheckFailedCollector(),
            new SeriesWithoutSourceCollector(sources), new SourceFailingCollector(sources), new FileProblemCollector(),
            new RepairReviewCollector(), new RepairFailedCollector(),
        ];
        var needsYou = new NeedsYouService(
            collectors, db, user, new UserSettingsService(db, user), [], _clock, NullLogger<NeedsYouService>.Instance);
        return new HealthAreaService(db, needsYou, _schedulers, _gate, _clock, new TestLocalizer());
    }

    private async Task<HealthArea> AreaAsync(string id) => (await Service().ReadAsync(default)).Areas.Single(a => a.Id == id);

    private void Seed(params object[] rows)
    {
        using var db = _db.NewContext();
        db.AddRange(rows);
        db.SaveChanges();
    }

    private void Change(Action<MakiDbContext> change)
    {
        using var db = _db.NewContext();
        change(db);
        db.SaveChanges();
    }

    private static HealthCheckRecord Check(string id, string category, string status, string key = "health.check.any", object? args = null) => new()
    {
        Id = id, Category = category, Status = status, NotifiedStatus = status, MessageKey = key,
        ParamsJson = args is null ? null : JsonSerializer.Serialize(args), ChangedAt = Now.AddDays(-2), CheckedAt = Now,
    };

    private static HealthCheckRecord Hidden(HealthCheckRecord row)
    {
        HealthTransitions.Hide(row, HealthTransitions.HideUntilWorse, Now);
        return row;
    }

    private static HealthCheckRecord Drive(string name, double gib, string status = "healthy") =>
        Check($"disk:{name}", "storage", status, "health.check.diskFree", new { drive = name, gib, percent = 50.0 });

    private static HealthCheckRecord Service(string name, string status, string key = "health.check.connected") =>
        Check(name, "connections", status, key, new { service = name });

    /// <summary>What every run writes, so the page knows there was one.</summary>
    private void SeedRun() => Seed(Check("config", "storage", "healthy", "health.check.writable", new { path = "/config" }));

    private int RootOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.Series.Where(s => s.Id == seriesId).Select(s => s.RootFolderId).Single();
    }

    private void SeedFile(int seriesId, params string[] findings)
    {
        var file = new HealthFile { RootFolderId = RootOf(seriesId), SeriesId = seriesId, RelativePath = Guid.NewGuid().ToString(), Version = "v1", Size = 1 };
        Seed(file);
        Seed(findings.Select(kind => new HealthFinding { FileId = file.Id, Version = "v1", Kind = kind, CreatedAt = Now }).ToArray<object>());
    }

    private void SeedDownload(int seriesId, QueueStatus status, DateTime at)
    {
        var chapter = new Chapter { SeriesId = seriesId, Number = ++_chapter, Language = "en" };
        Seed(chapter);
        Seed(new DownloadQueueItem
        {
            SeriesId = seriesId, ChapterId = chapter.Id, Status = status, QueuedAt = at, CompletedAt = status == QueueStatus.Completed ? at : null,
        });
    }

    [Fact]
    public async Task An_install_that_never_checked_says_so_and_claims_nothing()
    {
        await ScheduleAsync(HealthCheckJob.Key, new DateTimeOffset(Now).AddYears(10));

        var read = await Service().ReadAsync(default);

        Assert.Null(read.CheckedAt);
        Assert.Equal(Now.AddYears(10), read.NextCheckAt);
        Assert.Equal(Areas, read.Areas.Select(a => a.Id));
        Assert.All(read.Areas, a => Assert.Equal(HealthAreaState.Unchecked, a.State));
        Assert.Empty(read.Needs);
        Assert.Empty(read.OpenChecks);
    }

    [Fact]
    public async Task A_run_going_on_is_told()
    {
        Assert.True(_gate.TryEnter(default));

        Assert.True((await Service().ReadAsync(default)).Checking);
        _gate.Exit();
        Assert.False((await Service().ReadAsync(default)).Checking);
    }

    [Fact]
    public async Task With_nothing_wrong_every_area_is_fine_and_counts_what_there_is()
    {
        SeedRun();
        await ScheduleAsync(new JobKey("one"), new DateTimeOffset(Now).AddYears(10));
        var series = _db.SeedSeries("A");
        SeedFile(series);
        SeedFile(series);
        SeedDownload(series, QueueStatus.Completed, Now.AddDays(-2));
        SeedDownload(series, QueueStatus.Completed, Now.AddDays(-31));
        Seed(Drive("A:", 120.5), Drive("B:", 90), Service("Kavita", "healthy"), Service("FlareSolverr", "healthy"),
            Service("Prowlarr", "disabled", "health.check.notConfigured"),
            Check("job:DEFAULT.one", "job", "healthy"), Check("job:DEFAULT.gone", "job", "healthy"));

        var read = await Service().ReadAsync(default);

        Assert.Equal(Now, read.CheckedAt);
        Assert.Equal(
        [
            new("library", "fine", "series", 1), new("files", "fine", "files", 2),
            new("storage", "fine", "free", 90L * 1024 * 1024 * 1024, Name: "B:"), new("connections", "fine", "answered", 2, 2),
            new("downloads", "fine", "finished", 1), new("jobs", "fine", "ranJobs", 1),
        ], read.Areas);
    }

    [Theory]
    [InlineData("legacy:mapping:9", "library", "library")]
    [InlineData("disk:C:", "storage", "storage")]
    [InlineData("backup", "system", "storage")]
    [InlineData("Kavita", "connections", "connections")]
    [InlineData("browser", "system", "downloads")]
    [InlineData("scheduler", "system", "jobs")]
    [InlineData("job:DEFAULT.one", "job", "jobs")]
    public async Task An_open_check_colours_its_own_area_and_a_hidden_one_none(string id, string category, string area)
    {
        SeedRun();
        SeedFile(_db.SeedSeries("A"));
        async Task<string[]> StatesAsync() =>
            [.. (await Service().ReadAsync(default)).Areas.Where(a => a.State != HealthAreaState.Fine).Select(a => $"{a.Id} {a.State}")];

        Seed(Check(id, category, "warning"));
        Assert.Equal([$"{area} look"], await StatesAsync());

        Change(db => db.HealthChecks.Single(c => c.Id == id).Status = "error");
        Assert.Equal([$"{area} broken"], await StatesAsync());

        Change(db => Hidden(db.HealthChecks.Single(c => c.Id == id)));
        Assert.Empty(await StatesAsync());
        Assert.Empty((await Service().ReadAsync(default)).OpenChecks);
    }

    [Fact]
    public async Task The_library_counts_the_series_that_still_have_no_source()
    {
        SeedRun();
        int[] ids = [_db.SeedSeries("A"), _db.SeedSeries("B"), _db.SeedSeries("C")];
        Seed(ids.Take(2).Select(id => Check($"legacy:series:{id}", "library", "warning")).ToArray<object>());

        Assert.Equal(new HealthArea("library", "look", "noSource", 2), await AreaAsync("library"));
    }

    [Fact]
    public async Task Files_with_a_problem_are_counted_once_and_two_copies_are_no_problem()
    {
        SeedRun();
        var series = _db.SeedSeries("A");
        SeedFile(series, "duplicate");
        Assert.Equal(new HealthArea("files", "fine", "copies", 1), await AreaAsync("files"));

        SeedFile(series, "corrupt", "empty");
        Assert.Equal(new HealthArea("files", "look", "openFiles", 2), await AreaAsync("files"));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Files_of_an_offline_folder_wait_for_it(bool scannedSince, int held)
    {
        SeedRun();
        var series = _db.SeedSeries("A");
        var root = RootOf(series);
        string path;
        using (var db = _db.NewContext())
        {
            path = db.RootFolders.Single(r => r.Id == root).Path;
        }

        SeedFile(series, scannedSince ? ["missing"] : []);
        SeedFile(series);
        Seed(Check($"root:{root}", "storage", "error", "health.check.notWritable", new { path, offline = true }));

        var read = await Service().ReadAsync(default);

        Assert.Equal(new HealthArea("files", "hold", "onHold", held), read.Areas[1]);
        Assert.Equal("broken", read.Areas[2].State);
        Assert.Equal([$"folder-offline:{root}"], read.Needs);
    }

    [Fact]
    public async Task Files_are_counted_as_the_page_counts_them()
    {
        SeedRun();
        var series = _db.SeedSeries("A");
        SeedFile(series, "corrupt");
        SeedFile(series, "missing", "duplicate");
        SeedFile(series);

        async Task<int> OverviewAsync(string field)
        {
            using var db = _db.NewContext();
            var overview = Assert.IsType<OkObjectResult>(
                await new HealthController(db, null!, null!, null!, null!, null!, new TestLocalizer(), null!, null!, null!).Overview(default)).Value!;
            return (int)overview.GetType().GetProperty(field)!.GetValue(overview)!;
        }

        Assert.Equal(await OverviewAsync("openFiles"), (await AreaAsync("files")).Value);
        Change(db => db.HealthFindings.RemoveRange(db.HealthFindings));
        Assert.Equal(await OverviewAsync("files"), (await AreaAsync("files")).Value);
    }

    [Fact]
    public async Task Storage_names_the_least_room_of_the_drives_the_last_check_measured()
    {
        SeedRun();
        var gone = Drive("G:", 1);
        gone.CheckedAt = Now.AddDays(-40);
        Seed(gone, Drive("A:", 300), Drive("B:", 40.4, "warning"));

        Assert.Equal(new HealthArea("storage", "look", "free", (long)(40.4 * Math.Pow(1024, 3)), Name: "B:"), await AreaAsync("storage"));
    }

    [Fact]
    public async Task Connections_say_how_many_of_those_set_up_answered()
    {
        SeedRun();
        Seed(Service("Kavita", "healthy"), Service("FlareSolverr", "error", "health.check.connectionFailed"),
            Service("Prowlarr", "disabled", "health.check.notConfigured"),
            Hidden(Service("qBittorrent", "error", "health.check.connectionFailed")));

        Assert.Equal(new HealthArea("connections", "broken", "answered", 1, 2), await AreaAsync("connections"));
    }

    [Fact]
    public async Task Downloads_count_what_has_failed_right_now()
    {
        SeedRun();
        var series = _db.SeedSeries("A");
        Seed(Check("downloads", "downloads", "warning", "health.check.failedDownloads", new { count = 5 }));
        // All five were retried since; the check's row still stands on the page with its count.
        Assert.Equal(new HealthArea("downloads", "look", "failed", 5), await AreaAsync("downloads"));

        SeedDownload(series, QueueStatus.Failed, Now.AddDays(-1));
        SeedDownload(series, QueueStatus.Failed, Now.AddDays(-60));
        Assert.Equal(new HealthArea("downloads", "look", "failed", 1), await AreaAsync("downloads"));
    }

    [Fact]
    public async Task Jobs_count_the_failed_ones()
    {
        SeedRun();
        Seed(Check("job:DEFAULT.a", "job", "error"), Check("job:DEFAULT.b", "job", "error"), Hidden(Check("job:DEFAULT.c", "job", "error")));

        Assert.Equal(new HealthArea("jobs", "broken", "failedJobs", 2), await AreaAsync("jobs"));
    }

    [Fact]
    public void Every_kind_health_lists_belongs_to_an_area()
    {
        var kinds = NeedsYouRegistration.Collectors
            .Select(t => t.GetConstructors()[0] is var c ? (INeedsYouCollector)c.Invoke(new object?[c.GetParameters().Length]) : null)
            .Where(c => c!.Area == NeedsYouArea.Health).Select(c => c!.Kind).ToList();

        // One check of any area: the check itself has it.
        Assert.Equal(["check-failed"], kinds.Where(k => HealthAreaService.AreaOfKind(k) is null));
        Assert.All(kinds.Select(HealthAreaService.AreaOfKind).OfType<string>(), a => Assert.Contains(a, Areas));
    }

    private static HealthHistory Move(string check, string status, DateTime at, string key, object args, string from = "error") => new()
    {
        Kind = "transition", MessageKey = "health.history.transition", CreatedAt = at,
        ParamsJson = JsonSerializer.Serialize(new
        {
            check, from, status, detailKey = key, detailParams = JsonSerializer.Serialize(args), detailMessage = "",
        }),
    };

    [Fact]
    public async Task What_went_away_is_listed_once_newest_first_and_only_while_it_stays_away()
    {
        Seed(Check("disk:D:", "storage", "warning"), Check("job:DEFAULT.b", "job", "error", args: new { job = "b" }));
        foreach (var row in new[]
        {
            Move("disk:Z:", "healthy", Now.AddDays(-31), "health.check.diskFree", new { drive = "Z:" }),
            Move("Kavita", "healthy", Now.AddDays(-9), "health.check.connected", new { service = "Kavita" }),
            Move("disk:C:", "healthy", Now.AddDays(-8), "health.check.diskFree", new { drive = "C:" }),
            Move("disk:D:", "healthy", Now.AddDays(-7), "health.check.diskFree", new { drive = "D:" }),
            Move("disk:C:", "healthy", Now.AddDays(-6), "health.check.diskFree", new { drive = "C:" }),
            Move("Suwayomi", "error", Now.AddDays(-5), "health.check.connectionFailed", new { service = "Suwayomi" }),
            Move("legacy:root:1", "healthy", Now.AddDays(-4), "health.issue.any", new { path = "/a" }),
            Move("root:1", "healthy", Now.AddDays(-4), "health.check.writable", new { path = "/a" }),
            new HealthHistory { Kind = "job", MessageKey = "health.check.jobSucceeded", ParamsJson = """{"job":"a"}""", CreatedAt = Now.AddDays(-3) },
            new HealthHistory { Kind = "job", MessageKey = "health.check.jobSucceeded", ParamsJson = """{"job":"b"}""", CreatedAt = Now.AddDays(-2) },
            new HealthHistory { Kind = "job", MessageKey = "health.check.jobFailed", ParamsJson = """{"job":"b"}""", CreatedAt = Now.AddDays(-1) },
        })
        {
            Seed(row);
        }

        var lately = await Service().FixedAsync(default);

        Assert.Equal(
        [
            "health.fixed.job(job=a)", "health.fixed.folder(path=/a)", "health.fixed.drive(drive=C:)", "health.fixed.service(service=Kavita)",
        ], lately.Select(f => f.Message));
        Assert.Equal(Now.AddDays(-6), lately[2].At);
    }

    [Fact]
    public async Task A_check_that_keeps_the_words_of_its_problem_is_never_listed_with_them()
    {
        Seed(Move("legacy:mangaBakaDump:", "healthy", Now.AddDays(-1), "health.issue.dumpStale", new { at = "x" }));
        Seed(Move("legacy:other", "healthy", Now.AddDays(-2), "health.issue.other", new { }));
        Seed(Move("Kavita", "healthy", Now.AddDays(-3), "health.check.connected", new { service = "Kavita" }, from: "disabled"));

        Assert.Equal("health.fixed.dump(at=x)", Assert.Single(await Service().FixedAsync(default)).Message);
    }

    [Fact]
    public async Task No_more_than_four_are_listed()
    {
        for (var i = 0; i < 6; i++)
        {
            Seed(Move($"Service{i}", "healthy", Now.AddHours(-i), "health.check.connected", new { service = $"Service{i}" }));
        }

        Assert.Equal(4, (await Service().FixedAsync(default)).Count);
    }

    [Fact]
    public void Only_an_admin_reads_them() =>
        Assert.Equal(Policies.Admin, typeof(HealthAreasController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
}
