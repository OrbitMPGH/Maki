using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Chapters the user adds or renumbers by hand (issue 221): a renumbered chapter keeps its number
/// through later syncs, the source that listed it under another number keeps landing on it, and its
/// downloads still fetch that source's own entry.
/// </summary>
public class ManualChapterTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly SourceChapterListCache _cache =
        new(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);

    public void Dispose() => _db.Dispose();

    /// <summary>A source that starts again at chapter 1 each volume: two volumes of two chapters.</summary>
    private static FakeSource Restarting(string name = "a") => new()
    {
        Name = name,
        OnListChapters = _ =>
        [
            Listed(name, "v1c1", 1, 1), Listed(name, "v1c2", 2, 1),
            Listed(name, "v2c1", 1, 2), Listed(name, "v2c2", 2, 2)
        ]
    };

    private static SourceChapter Listed(string source, string id, decimal number, int? volume) =>
        new(source, "series", id, number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            number, volume, null, "en", null);

    private static SourceMapping Mapping(string source) => new()
    {
        SourceName = source, SourceSeriesId = "series", Url = $"https://{source}.test/series", Enabled = true
    };

    private ChapterSyncService Sync(MakiDbContext db, params ISource[] sources) => new(
        db,
        new SourceRegistry(sources),
        new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        Sources.AllEnabled,
        _cache,
        _settings,
        NullLogger<ChapterSyncService>.Instance);

    private Task SyncAsync(int seriesId, params ISource[] sources)
    {
        var db = _db.NewContext();
        return Sync(db, sources).SyncSeriesAsync(seriesId);
    }

    private CbzLinkService Links(MakiDbContext db)
    {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(
            db,
            registry,
            new KavitaScanService(
                new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(),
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

    private static ChapterController Controller(MakiDbContext db) => new(
        new TestLocalizer(),
        db,
        new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        new SourceRegistry([]),
        new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])),
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
            new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance),
        new TestCurrentUser(1),
        NullLogger<ChapterController>.Instance);

    private async Task<IActionResult> RenumberAsync(RenumberChaptersRequest request, params ISource[] sources)
    {
        using var db = _db.NewContext();
        return await Controller(db).Renumber(request, Sync(db, sources), Links(db), CancellationToken.None);
    }

    private async Task<IActionResult> EditAsync(int id, EditChapterRequest request)
    {
        using var db = _db.NewContext();
        return await Controller(db).Edit(id, request, Sync(db), Links(db), CancellationToken.None);
    }

    private List<Chapter> ChaptersOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.Chapters.Include(c => c.SourceLinks).Where(c => c.SeriesId == seriesId).ToList()
            .OrderBy(c => c.Number).ThenBy(c => c.Volume).ToList();
    }

    private int[] SecondVolume(int seriesId) =>
        ChaptersOf(seriesId).Where(c => c.Volume == 2).Select(c => c.Id).ToArray();

    [Fact]
    public async Task A_restarting_source_lists_each_volume_as_its_own_rows()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));

        await SyncAsync(seriesId, Restarting());

        Assert.Equal([(1m, 1), (1m, 2), (2m, 1), (2m, 2)],
            ChaptersOf(seriesId).Select(c => (c.Number!.Value, c.Volume!.Value)));
    }

    [Fact]
    public async Task A_shifted_volume_keeps_its_numbers_through_later_syncs()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));
        var source = Restarting();
        await SyncAsync(seriesId, source);

        var result = await RenumberAsync(new RenumberChaptersRequest(SecondVolume(seriesId), 2, false, null), source);
        Assert.IsType<OkObjectResult>(result);
        await SyncAsync(seriesId, source);
        await SyncAsync(seriesId, source);

        var chapters = ChaptersOf(seriesId);
        Assert.Equal([1m, 2m, 3m, 4m], chapters.Select(c => c.Number!.Value));
        Assert.Equal(["v1c1", "v1c2", "v2c1", "v2c2"], chapters.Select(c => c.SourceLinks.Single().SourceChapterId));
        Assert.All(chapters.Where(c => c.Number > 2), c => Assert.NotNull(c.EditedAt));
    }

    [Fact]
    public async Task A_renumbered_chapter_downloads_the_entry_its_source_listed_it_under()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));
        var source = Restarting();
        await SyncAsync(seriesId, source);
        await RenumberAsync(new RenumberChaptersRequest(SecondVolume(seriesId), 2, false, null), source);

        var registry = new SourceRegistry([source]);
        var resolver = new ChapterSourceResolver(registry, Sources.AllEnabled, _cache,
            new SourceOrderService(registry, TestQuality.Create(registry)), appSettings: _settings);
        using var db = _db.NewContext();
        var chapter = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 3);

        Assert.Equal("v2c1", (await resolver.ResolveAsync(db, chapter, null, CancellationToken.None)).SourceChapterId);
    }

    [Fact]
    public async Task A_renumbered_chapter_merges_into_the_row_another_source_lists_under_that_number()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("a"), Mapping("b")]);
        var restarting = Restarting();
        var running = new FakeSource
        {
            Name = "b",
            OnListChapters = _ => [Listed("b", "b1", 1, null), Listed("b", "b2", 2, null), Listed("b", "b3", 3, null), Listed("b", "b4", 4, null)]
        };
        await SyncAsync(seriesId, restarting, running);
        Assert.Equal(6, ChaptersOf(seriesId).Count);

        await RenumberAsync(new RenumberChaptersRequest(SecondVolume(seriesId), 2, false, null), restarting, running);
        await SyncAsync(seriesId, restarting, running);

        var chapters = ChaptersOf(seriesId);
        Assert.Equal([1m, 2m, 3m, 4m], chapters.Select(c => c.Number!.Value));
        var third = chapters.Single(c => c.Number == 3);
        Assert.Equal(["b3", "v2c1"], third.SourceLinks.Select(l => l.SourceChapterId).Order());
    }

    [Fact]
    public async Task A_renumber_onto_another_listing_of_the_same_source_is_refused()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));
        var source = Restarting();
        await SyncAsync(seriesId, source);
        var first = ChaptersOf(seriesId).Single(c => c.Number == 1 && c.Volume == 1);

        var result = await EditAsync(first.Id, new EditChapterRequest(2, 1, null));

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(1m, ChaptersOf(seriesId).Single(c => c.Id == first.Id).Number);
    }

    [Fact]
    public async Task A_cleared_volume_and_title_are_not_filled_back_in_by_the_next_sync()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));
        var source = new FakeSource
        {
            Name = "a",
            OnListChapters = _ => [Listed("a", "x", 5, 3) with { Title = "Source title" }]
        };
        await SyncAsync(seriesId, source);
        var chapter = ChaptersOf(seriesId).Single();

        await EditAsync(chapter.Id, new EditChapterRequest(6, null, null));
        await SyncAsync(seriesId, source);

        var after = ChaptersOf(seriesId).Single();
        Assert.Equal(6m, after.Number);
        Assert.Null(after.Volume);
        Assert.Null(after.Title);
        Assert.Equal("x", after.SourceLinks.Single().SourceChapterId);
    }

    [Fact]
    public async Task A_chapter_added_by_hand_is_taken_over_by_a_source_listing_that_number()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));
        using (var db = _db.NewContext())
        {
            var result = await Controller(db).Add(
                new AddChapterRequest(seriesId, 7, 2, "Hand made", null), _settings, CancellationToken.None);
            Assert.IsType<OkObjectResult>(result);
        }

        await SyncAsync(seriesId, new FakeSource { Name = "a", OnListChapters = _ => [Listed("a", "c7", 7, null)] });

        var chapter = ChaptersOf(seriesId).Single();
        Assert.Equal("c7", chapter.SourceLinks.Single().SourceChapterId);
        Assert.Equal("Hand made", chapter.Title);
        Assert.Null(chapter.EditedAt);
    }

    [Fact]
    public async Task A_chapter_added_by_hand_under_a_taken_number_is_refused()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("a"));
        await SyncAsync(seriesId, Restarting());

        using var db = _db.NewContext();
        var result = await Controller(db).Add(
            new AddChapterRequest(seriesId, 2, null, null, null), _settings, CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task A_one_shot_added_by_hand_needs_a_title()
    {
        var seriesId = _db.SeedSeries();

        using var db = _db.NewContext();
        var result = await Controller(db).Add(
            new AddChapterRequest(seriesId, null, null, "  ", null), _settings, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }
}
