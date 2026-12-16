using Maki.Api.Controllers;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class ScanlationGroupsControllerTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();

    public void Dispose() => _db.Dispose();

    private readonly SourceChapterListCache _lists = new(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);

    private readonly Maki.Api.Services.DownloadQueueService _queue =
        new(null!, TimeProvider.System, null!, NullLogger<Maki.Api.Services.DownloadQueueService>.Instance);

    private ScanlationGroupsController Controller(ISource source) => new(
        _db.NewContext(), _settings, new SourceRegistry([source]), Sources.AllEnabled, new TestLocalizer(),
        NullLogger<ScanlationGroupsController>.Instance, _lists, _queue);

    private int Seed() => _db.SeedSeries(mappings: new SourceMapping
    {
        SourceName = "multi", SourceSeriesId = "series", Url = "https://multi.test/series", Enabled = true
    });

    [Fact]
    public async Task The_series_view_lists_every_group_with_an_upload_and_the_global_lists()
    {
        _settings.Set(SettingKeys.ScanlationGroups, """{"preferred":["Moonlit TL"],"blocked":["Rushjob"]}""");
        var source = new FakeGroupSource()
            .Add("1-a", 1, "Early Birds", 1)
            .Add("1-b", 1, "Moonlit TL, Paper Lantern", 2)
            .Add("2-a", 2, "Early Birds", 3);
        var seriesId = Seed();

        var result = Assert.IsType<OkObjectResult>(await Controller(source).GetSeries(seriesId, CancellationToken.None));
        var groups = Assert.IsType<ScanlationGroupsController.SeriesGroups>(result.Value);

        Assert.Equal(["Early Birds", "Moonlit TL", "Paper Lantern"], groups.Seen.Select(g => g.Name));
        Assert.Equal(2, groups.Seen[0].Chapters);
        Assert.Equal(["Moonlit TL"], groups.Global.Preferred);
        Assert.Equal(["Rushjob"], groups.Global.Blocked);
        Assert.Equal(["Multi"], groups.Sources);
        Assert.Empty(groups.Preferred);
    }

    // The dialog listed the source live on every open, also while it was cooling down after a 429 (bug hunt L09-05).
    [Fact]
    public async Task The_series_view_lists_through_the_cache_and_leaves_a_cooling_source_alone()
    {
        var source = new FakeGroupSource().Add("1-a", 1, "Early Birds", 1);
        var seriesId = Seed();

        await Controller(source).GetSeries(seriesId, CancellationToken.None);
        await Controller(source).GetSeries(seriesId, CancellationToken.None);
        Assert.Equal(1, source.UploadCalls);

        _queue.EnterRateLimitCooldown("multi", TimeSpan.FromMinutes(5));
        var cooling = new FakeGroupSource().Add("1-a", 1, "Early Birds", 1);
        var result = Assert.IsType<OkObjectResult>(await Controller(cooling).GetSeries(seriesId, CancellationToken.None));

        Assert.Equal(0, cooling.UploadCalls);
        Assert.Equal(["Multi"], Assert.IsType<ScanlationGroupsController.SeriesGroups>(result.Value).Unreachable);
    }

    [Fact]
    public async Task The_series_view_says_which_uploads_are_taken_and_why()
    {
        var source = new FakeGroupSource()
            .Add("1-quick", 1, "Quick", 1)
            .Add("1-main", 1, "Main", 2)
            .Add("2-main", 2, "Main", 3, pages: 20)
            .Add("2-stub", 2, "Quick", 1, pages: 2)
            .Add("3-main", 3, "Main", 4)
            .Add("3-mtl", 3, "MTL Scans", 1)
            .Add("4-mtl", 4, "MTL Scans", 5);
        var seriesId = Seed();

        var result = Assert.IsType<OkObjectResult>(await Controller(source).GetSeries(seriesId, CancellationToken.None));
        var taken = Assert.IsType<ScanlationGroupsController.SeriesGroups>(result.Value).Taken;

        Assert.Equal(
            [new("Main", 3, false, true, false), new("MTL Scans", 1, false, false, true)],
            taken.Groups);
        Assert.Equal((0, 1, 1), (taken.Kept, taken.Incomplete, taken.Machine));
        Assert.True(Assert.IsType<ScanlationGroupsController.SeriesGroups>(result.Value)
            .Seen.Single(g => g.Name == "MTL Scans").MachineTranslation);
    }

    [Fact]
    public async Task Saving_a_series_keeps_cleaned_lists()
    {
        var seriesId = Seed();

        await Controller(new FakeGroupSource()).SetSeries(seriesId,
            new ScanlationGroupsController.GroupLists([" Moonlit TL ", "moonlit tl", ""], ["Rushjob"]), CancellationToken.None);

        using var check = _db.NewContext();
        var series = check.Series.Single(s => s.Id == seriesId);
        Assert.Equal(["Moonlit TL"], series.PreferredGroups);
        Assert.Equal(["Rushjob"], series.BlockedGroups);
    }

    [Fact]
    public async Task Saving_lists_makes_queued_rows_pick_their_upload_again()
    {
        var seriesId = Seed();
        int queued, upgrade;
        using (var db = _db.NewContext())
        {
            var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId);
            var one = new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" };
            var two = new Chapter { SeriesId = seriesId, Number = 2m, Language = "en" };
            db.Chapters.AddRange(one, two);
            db.SaveChanges();
            var q1 = new DownloadQueueItem
            {
                SeriesId = seriesId, ChapterId = one.Id, SourceMappingId = mapping.Id, SourceChapterId = "1-a",
                Status = QueueStatus.Queued, QueuedAt = DateTime.UtcNow
            };
            var q2 = new DownloadQueueItem
            {
                SeriesId = seriesId, ChapterId = two.Id, SourceMappingId = mapping.Id, SourceChapterId = "2-a",
                Status = QueueStatus.Queued, QueuedAt = DateTime.UtcNow, UpgradeInfoJson = "{}"
            };
            db.DownloadQueue.AddRange(q1, q2);
            db.SaveChanges();
            (queued, upgrade) = (q1.Id, q2.Id);
        }

        await Controller(new FakeGroupSource()).SetSeries(seriesId,
            new ScanlationGroupsController.GroupLists([], ["Early Birds"]), CancellationToken.None);

        using var check = _db.NewContext();
        Assert.Null(check.DownloadQueue.Single(q => q.Id == queued).SourceChapterId);
        Assert.Equal("2-a", check.DownloadQueue.Single(q => q.Id == upgrade).SourceChapterId);
    }

    [Fact]
    public async Task Saving_empty_global_lists_clears_the_setting()
    {
        var controller = Controller(new FakeGroupSource());
        await controller.SetGlobal(new ScanlationGroupsController.GroupLists(["A"], []), CancellationToken.None);
        Assert.NotNull(await _settings.GetAsync(SettingKeys.ScanlationGroups));

        await controller.SetGlobal(new ScanlationGroupsController.GroupLists([], []), CancellationToken.None);

        Assert.Null(await _settings.GetAsync(SettingKeys.ScanlationGroups));
    }
}
