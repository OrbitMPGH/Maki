using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Api.Services.NeedsYou;
using Maki.Core.Entities;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Hiding checks from the page, and what the monitor's own runs do with a hidden one.</summary>
public class HealthHideTests : IDisposable
{
    private const string Prefix = "custom:";
    private readonly UpgradeWorld _world = new();

    public HealthHideTests() => _world.Seed();

    public void Dispose() => _world.Dispose();

    private void Seed(params HealthCheckRecord[] rows)
    {
        using var db = _world.Db.NewContext();
        db.HealthChecks.AddRange(rows);
        db.SaveChanges();
    }

    private static HealthCheckRecord Problem(string id, string status = "warning", string category = "connections") =>
        new() { Id = id, Category = category, Status = status, NotifiedStatus = status, MessageKey = "health.check.connected" };

    private HealthCheckRecord Row(string id)
    {
        using var db = _world.Db.NewContext();
        return db.HealthChecks.Single(c => c.Id == id);
    }

    private async Task<IActionResult> HideAsync(string? how, DateTime? until, params string[] ids)
    {
        using var db = _world.Db.NewContext();
        return await new HealthController(db, null!, null!, null!, null!, null!, null!, null!, null!, null!)
            .Hide(new HealthController.CheckHide(ids, how, until), default);
    }

    private HealthCheckService Library(MakiDbContext db) => new(db, _world.Availability, _world.Registry, new MangaBakaDumpService(
        null!, new MangaBakaDumpOptions(Path.Combine(_world.Root, "mangabaka.db"), _world.Root), _world.Settings,
        new MangaBakaDumpStatus(), NullLogger<MangaBakaDumpService>.Instance));

    private HealthMonitor Monitor(MakiDbContext db) => new(db, Library(db), _world.Settings, _world.Paths, _world.Registry,
        _world.Availability, new ServiceCollection().AddSingleton(_world.Queue).BuildServiceProvider(), new RecordingNotifications(),
        _world.Inbox, new TestLocalizer(), new TestUserLocaleResolver(), null!, new HealthRefreshGate());

    private async Task RefreshAsync()
    {
        using var db = _world.Db.NewContext();
        await Monitor(db).RefreshAsync(default);
    }

    private async Task ReportAsync(string id, string status)
    {
        using var db = _world.Db.NewContext();
        await Monitor(db).RecordAsync(Prefix, [new(id, "connections", status, "health.check.connected", null, null)],
            new HashSet<string>(), default);
    }

    [Fact]
    public async Task Hides_every_named_check_and_shows_them_again()
    {
        Seed(Problem("custom:1"), Problem("custom:2", "error"), Problem("custom:3"));

        Assert.IsType<OkObjectResult>(await HideAsync("week", null, "custom:1", "custom:2"));

        Assert.Equal(("week", "warning"), (Row("custom:1").HiddenFor, Row("custom:1").HiddenStatus));
        Assert.Equal(("week", "error"), (Row("custom:2").HiddenFor, Row("custom:2").HiddenStatus));
        Assert.InRange(Row("custom:1").HiddenUntil!.Value, DateTime.UtcNow.AddDays(6.9), DateTime.UtcNow.AddDays(7));
        using (var db = _world.Db.NewContext())
            Assert.Equal(["custom:3"], db.HealthChecks.Where(HealthTransitions.Unattended).Select(c => c.Id).ToList());

        await HideAsync(null, null, "custom:1", "custom:2");

        Assert.False(Row("custom:1").Acknowledged);
        Assert.Null(Row("custom:2").HiddenUntil);
    }

    [Theory]
    [InlineData("worse")]
    [InlineData("week")]
    [InlineData("good")]
    public async Task A_hidden_check_is_in_neither_the_badge_nor_what_needs_you(string how)
    {
        Seed(Problem("downloadclient", "error"));
        Assert.Equal((1, 1), await CountsAsync());

        await HideAsync(how, null, "downloadclient");
        Assert.Equal((0, 0), await CountsAsync());

        await HideAsync(null, null, "downloadclient");
        Assert.Equal((1, 1), await CountsAsync());
    }

    private async Task<(int Badge, int NeedsYou)> CountsAsync()
    {
        using var db = _world.Db.NewContext();
        var system = new SystemController(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new TestLocalizer(), null!, null!)
        {
            ControllerContext = new()
            {
                HttpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(db).BuildServiceProvider() },
            },
        };
        var badge = Assert.IsAssignableFrom<System.Collections.IEnumerable>(Assert.IsType<OkObjectResult>(await system.Health(default)).Value);
        var user = new TestCurrentUser(1);
        var needsYou = await new NeedsYouService([new ConnectionDownCollector(), new CheckFailedCollector()], db, user,
            new UserSettingsService(db, user), [], TimeProvider.System, NullLogger<NeedsYouService>.Instance).SummaryAsync();
        return (badge.Cast<object>().Count(), needsYou.Count);
    }

    [Fact]
    public async Task A_folder_that_is_gone_leads_to_the_library_folders()
    {
        int root;
        using (var db = _world.Db.NewContext())
        {
            var gone = new RootFolder { Path = Path.Combine(_world.Root, "gone") };
            db.RootFolders.Add(gone);
            db.SaveChanges();
            root = gone.Id;
        }

        await RefreshAsync();

        using var after = _world.Db.NewContext();
        var urls = after.HealthChecks
            .Where(c => c.Id == $"root:{root}" || c.Id == $"legacy:root:{root}" || c.Id.StartsWith("disk:"))
            .Select(c => c.Url).ToList();
        Assert.True(urls.Count >= 3);
        Assert.All(urls, url => Assert.Equal("/settings?tab=library&s=root-folders", url));
    }

    [Fact]
    public async Task An_unknown_way_of_hiding_is_refused()
    {
        Seed(Problem("custom:1"));
        Assert.IsType<BadRequestResult>(await HideAsync("ever", null, "custom:1"));
        Assert.False(Row("custom:1").Acknowledged);
    }

    [Fact]
    public async Task The_old_way_of_acknowledging_hides_until_it_gets_worse()
    {
        Seed(Problem("custom:1"));
        using (var db = _world.Db.NewContext())
            await new HealthController(db, null!, null!, null!, null!, null!, null!, null!, null!, null!)
                .Acknowledge(new HealthController.CheckReview("custom:1", true), default);
        Assert.Equal(("worse", "warning"), (Row("custom:1").HiddenFor, Row("custom:1").HiddenStatus));

        await ReportAsync("custom:1", "error");
        Assert.False(Row("custom:1").Acknowledged);
    }

    [Theory]
    [InlineData("good", 0)]
    [InlineData("worse", 1)]
    [InlineData("week", 1)]
    public async Task Only_hidden_for_good_is_silent_when_it_gets_worse(string how, int raised)
    {
        Seed(Problem("custom:1"));
        await HideAsync(how, null, "custom:1");
        var before = _world.Inbox.Raised.Count;

        await ReportAsync("custom:1", "error");

        Assert.Equal(raised, _world.Inbox.Raised.Count - before);
        using var db = _world.Db.NewContext();
        Assert.Single(db.HealthHistory, h => h.Kind == "transition");
    }

    [Fact]
    public async Task A_week_ends_for_checks_no_refresh_looks_at()
    {
        var job = Problem("Maki.Api.Jobs.BackupJob", "error", "job");
        var later = Problem("custom:1");
        HealthTransitions.Hide(job, "week", DateTime.UtcNow.AddDays(-8));
        HealthTransitions.Hide(later, "week", DateTime.UtcNow.AddDays(-6));
        Seed(job, later);

        await RefreshAsync();

        Assert.False(Row(job.Id).Acknowledged);
        Assert.True(Row("custom:1").Acknowledged);
    }

    /// <summary>The library check leaves a solved problem out of its report instead of calling it healthy.</summary>
    [Fact]
    public async Task A_library_problem_that_is_gone_is_shown_when_it_returns_unless_hidden_for_good()
    {
        var worse = Problem("legacy:mapping:901", category: "library");
        var good = Problem("legacy:mapping:902", category: "library");
        HealthTransitions.Hide(worse, "worse", DateTime.UtcNow);
        HealthTransitions.Hide(good, "good", DateTime.UtcNow);
        Seed(worse, good);

        await RefreshAsync();

        Assert.Equal(("healthy", false), (Row(worse.Id).Status, Row(worse.Id).Acknowledged));
        Assert.Equal(("healthy", true), (Row(good.Id).Status, Row(good.Id).Acknowledged));
    }

    /// <summary>
    /// Three failing series make one row for their source and take the series' own rows away. A row hidden
    /// for good outlives that, or the source coming half back would show it again.
    /// </summary>
    [Fact]
    public async Task Hidden_for_good_outlives_its_source_going_down()
    {
        int[] mappings;
        using (var db = _world.Db.NewContext())
        {
            var root = db.RootFolders.First().Id;
            foreach (var title in new[] { "One", "Two", "Three" })
                db.SourceMappings.Add(new SourceMapping
                {
                    Series = new Series { Title = title, SortTitle = title, FolderName = title, RootFolderId = root },
                    SourceName = UpgradeWorld.Agg, SourceSeriesId = title, Enabled = true, LastError = "timed out",
                });
            db.SaveChanges();
            mappings = db.SourceMappings.Where(m => m.LastError != null).OrderBy(m => m.Id).Select(m => m.Id).ToArray();
        }
        var good = Problem($"legacy:mapping:{mappings[0]}", category: "library");
        var worse = Problem($"legacy:mapping:{mappings[1]}", category: "library");
        HealthTransitions.Hide(good, "good", DateTime.UtcNow);
        HealthTransitions.Hide(worse, "worse", DateTime.UtcNow);
        Seed(good, worse);

        await RefreshAsync();
        Assert.Equal("healthy", Row(good.Id).Status);
        using (var db = _world.Db.NewContext())
        {
            Assert.DoesNotContain(db.HealthChecks, c => c.Id == worse.Id);
            var recovered = db.SourceMappings.Single(m => m.Id == mappings[2]);
            recovered.LastError = null;
            db.SaveChanges();
        }

        await RefreshAsync();
        Assert.Equal(("warning", true), (Row(good.Id).Status, Row(good.Id).Acknowledged));
        Assert.Equal(("warning", false), (Row(worse.Id).Status, Row(worse.Id).Acknowledged));
    }
}
