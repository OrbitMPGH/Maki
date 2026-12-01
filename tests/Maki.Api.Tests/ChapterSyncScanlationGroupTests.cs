using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>A source listing several groups' uploads links the one the global and series group lists pick.</summary>
public class ChapterSyncScanlationGroupTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly SourceChapterListCache _cache = new(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);

    public void Dispose() => _db.Dispose();

    private ChapterSyncService Service(ISource source) => new(
        _db.NewContext(),
        new SourceRegistry([source]),
        new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        Sources.AllEnabled,
        _cache,
        _settings,
        NullLogger<ChapterSyncService>.Instance);

    private async Task<string> ResolveAsync(ISource source, int seriesId, decimal number)
    {
        var registry = new SourceRegistry([source]);
        var resolver = new ChapterSourceResolver(registry, Sources.AllEnabled, _cache,
            new SourceOrderService(registry, TestQuality.Create(registry)), appSettings: _settings);
        using var db = _db.NewContext();
        var chapter = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == number);
        return (await resolver.ResolveAsync(db, chapter, null, CancellationToken.None)).SourceChapterId;
    }

    private void GiveFile(int seriesId, decimal number)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{number}.cbz", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == number).ChapterFileId = file.Id;
        db.SaveChanges();
    }

    /// <summary>Quick got chapter 1 out first; Main translated all three.</summary>
    private static FakeGroupSource MainAndQuick() => new FakeGroupSource()
        .Add("1-quick", 1, "Quick", 1)
        .Add("1-main", 1, "Main", 3)
        .Add("2-main", 2, "Main", 5, pages: 20)
        .Add("3-main", 3, "Main", 7);

    private int Seed(Action<Series>? series = null)
    {
        var id = _db.SeedSeries(mappings: new SourceMapping
        {
            SourceName = "multi", SourceSeriesId = "series", Url = "https://multi.test/series", Enabled = true
        });
        if (series is not null)
        {
            using var db = _db.NewContext();
            series(db.Series.Single(s => s.Id == id));
            db.SaveChanges();
        }

        return id;
    }

    private Dictionary<decimal, (string Id, string? Group)> Links(int seriesId)
    {
        using var db = _db.NewContext();
        return db.ChapterSourceLinks.Include(l => l.Chapter)
            .Where(l => l.Chapter!.SeriesId == seriesId)
            .ToList()
            .ToDictionary(l => l.Chapter!.Number!.Value, l => (l.SourceChapterId, l.Group));
    }

    private static FakeGroupSource TwoGroups() => new FakeGroupSource()
        .Add("1-early", 1, "Early Birds", 1)
        .Add("1-moon", 1, "Moonlit TL", 3)
        .Add("2-early", 2, "Early Birds", 5);

    [Fact]
    public async Task With_no_lists_the_main_groups_upload_is_linked()
    {
        var seriesId = Seed();

        await Service(MainAndQuick()).SyncSeriesAsync(seriesId);

        Assert.Equal(("1-main", "Main"), Links(seriesId)[1]);
    }

    [Fact]
    public async Task A_chapter_with_a_file_keeps_the_upload_it_is_linked_to()
    {
        var seriesId = Seed();
        var source = new FakeGroupSource().Add("1-quick", 1, "Quick", 1).Add("2-quick", 2, "Quick", 2);
        await Service(source).SyncSeriesAsync(seriesId);
        GiveFile(seriesId, 1);

        source.Add("1-main", 1, "Main", 3).Add("2-main", 2, "Main", 4)
            .Add("3-main", 3, "Main", 5).Add("4-main", 4, "Main", 6);
        await Service(source).SyncSeriesAsync(seriesId);

        var links = Links(seriesId);
        Assert.Equal("1-quick", links[1].Id);
        Assert.Equal("2-main", links[2].Id);
        Assert.Equal("1-quick", await ResolveAsync(source, seriesId, 1));
        Assert.Equal("2-main", await ResolveAsync(source, seriesId, 2));
    }

    [Fact]
    public async Task A_preferred_group_still_moves_a_chapter_with_a_file()
    {
        var seriesId = Seed();
        var source = MainAndQuick();
        await Service(source).SyncSeriesAsync(seriesId);
        GiveFile(seriesId, 1);
        _settings.Set(SettingKeys.ScanlationGroups, """{"preferred":["Quick"]}""");

        await Service(source).SyncSeriesAsync(seriesId);

        Assert.Equal("1-quick", Links(seriesId)[1].Id);
    }

    [Fact]
    public async Task The_resolver_takes_the_upload_the_sync_linked_without_listing_again()
    {
        _settings.Set(SettingKeys.ScanlationGroups, """{"preferred":["Quick"]}""");
        var seriesId = Seed();
        var source = MainAndQuick().Add("2-stub", 2, "Other", 1, pages: 2);
        await Service(source).SyncSeriesAsync(seriesId);
        var calls = source.UploadCalls;

        var links = Links(seriesId);
        Assert.Equal(("1-quick", "2-main"), (links[1].Id, links[2].Id));
        Assert.Equal(links[1].Id, await ResolveAsync(source, seriesId, 1));
        Assert.Equal(links[2].Id, await ResolveAsync(source, seriesId, 2));
        Assert.Equal(calls, source.UploadCalls);
    }

    [Fact]
    public async Task The_global_preferred_group_is_linked_when_it_has_an_upload()
    {
        _settings.Set(SettingKeys.ScanlationGroups, """{"preferred":["Moonlit TL"],"blocked":[]}""");
        var seriesId = Seed();

        await Service(TwoGroups()).SyncSeriesAsync(seriesId);

        var links = Links(seriesId);
        Assert.Equal("1-moon", links[1].Id);
        Assert.Equal("2-early", links[2].Id);
    }

    [Fact]
    public async Task A_series_list_replaces_the_global_preferred_one()
    {
        _settings.Set(SettingKeys.ScanlationGroups, """{"preferred":["Moonlit TL"]}""");
        var seriesId = Seed(s => s.PreferredGroups = ["Early Birds"]);

        await Service(TwoGroups()).SyncSeriesAsync(seriesId);

        Assert.Equal("1-early", Links(seriesId)[1].Id);
    }

    [Fact]
    public async Task A_chapter_only_a_blocked_group_released_is_not_linked_and_not_marked_delisted()
    {
        var seriesId = Seed();
        var source = TwoGroups();
        await Service(source).SyncSeriesAsync(seriesId);

        using (var db = _db.NewContext())
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = "2.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 2).ChapterFileId = file.Id;
            db.Series.Single(s => s.Id == seriesId).BlockedGroups = ["early birds"];
            db.SaveChanges();
        }

        await Service(source).SyncSeriesAsync(seriesId);

        var links = Links(seriesId);
        Assert.Equal("1-moon", links[1].Id);
        Assert.False(links.ContainsKey(2));
        using var check = _db.NewContext();
        Assert.Null(check.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 2).DelistedAt);
    }
}
