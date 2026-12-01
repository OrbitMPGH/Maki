using Maki.Api.Configuration;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A row queued from one upload, a sync that moves the chapter's link to another, the download of the
/// queued upload, and the next sync: the file, its link and the next pick all name the upload downloaded.
/// </summary>
public class ScanlationGroupDownloadTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly SourceChapterListCache _cache = new(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-grouppick-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ChapterSyncService Sync(ISource source) => new(
        _db.NewContext(),
        new SourceRegistry([source]),
        new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        Sources.AllEnabled,
        _cache,
        _settings,
        NullLogger<ChapterSyncService>.Instance);

    private ChapterSourceResolver Resolver(SourceRegistry registry, SourceAvailability availability) =>
        new(registry, availability, _cache, new SourceOrderService(registry, TestQuality.Create(registry)),
            appSettings: _settings);

    private (int SeriesId, int MappingId) Seed()
    {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = Path.Combine(_root, "library") };
        Directory.CreateDirectory(root.Path);
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series
        {
            Title = "Series", SortTitle = "series", FolderName = "Series", RootFolderId = root.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var mapping = new SourceMapping
        {
            SourceName = "multi", SourceSeriesId = "series", Url = "https://multi.test/series", Enabled = true
        };
        series.SourceMappings.Add(mapping);
        db.Series.Add(series);
        db.SaveChanges();
        return (series.Id, mapping.Id);
    }

    private ChapterSourceLink Link(int seriesId, decimal number)
    {
        using var db = _db.NewContext();
        return db.ChapterSourceLinks.Include(l => l.Chapter).AsNoTracking()
            .Single(l => l.Chapter!.SeriesId == seriesId && l.Chapter.Number == number);
    }

    private async Task<string> ResolveAsync(ISource source, int seriesId, decimal number)
    {
        var registry = new SourceRegistry([source]);
        using var db = _db.NewContext();
        var chapter = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == number);
        return (await Resolver(registry, Sources.AllEnabled).ResolveAsync(db, chapter, null, CancellationToken.None))
            .SourceChapterId;
    }

    [Fact]
    public async Task A_row_queued_before_the_link_moved_credits_and_keeps_the_upload_it_downloaded()
    {
        var page = TestQuality.Png(30, 50);
        var source = new FakeGroupSource
        {
            OnGetPages = _ => new ChapterPages([new PageRequest("https://multi.test/1.png", Data: page),
                new PageRequest("https://multi.test/2.png", Data: page)])
        };
        source.Add("1-quick", 1, "Quick", 1, pages: 2);
        var (seriesId, mappingId) = Seed();
        await Sync(source).SyncSeriesAsync(seriesId);
        Assert.Equal("1-quick", Link(seriesId, 1).SourceChapterId);

        int itemId;
        int chapterId;
        using (var db = _db.NewContext())
        {
            chapterId = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 1).Id;
            var item = new DownloadQueueItem
            {
                SeriesId = seriesId, ChapterId = chapterId, SourceMappingId = mappingId,
                SourceChapterId = "1-quick", QueuedAt = DateTime.UtcNow
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }

        // Main shows up with the whole series before the row is claimed.
        source.Add("1-main", 1, "Main", 3, pages: 2).Add("2-main", 2, "Main", 4, pages: 2)
            .Add("3-main", 3, "Main", 5, pages: 2).Add("4-main", 4, "Main", 6, pages: 2);
        await Sync(source).SyncSeriesAsync(seriesId);
        Assert.Equal("1-main", Link(seriesId, 1).SourceChapterId);

        var registry = new SourceRegistry([source]);
        var availability = new SourceAvailability(_settings, registry);
        var queue = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, Resolver(registry, availability),
            NullLogger<DownloadQueueService>.Instance);
        using var batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
            new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
        using (var db = _db.NewContext())
        {
            var processor = new ChapterDownloadProcessor(
                db, registry, Resolver(registry, availability),
                new PageDownloader(new StubHttpClientFactory(""), queue, TimeProvider.System, NullLogger<PageDownloader>.Instance),
                new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()),
                new AppPaths(Path.Combine(_root, "config")),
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
            Assert.Equal("1-quick", file.SourceChapterId);
            Assert.Equal("Quick", file.Group);
        }

        var linked = Link(seriesId, 1);
        Assert.Equal(("1-quick", "Quick", "https://multi.test/chapter/1-quick"),
            (linked.SourceChapterId, linked.Group, linked.Url));

        await Sync(source).SyncSeriesAsync(seriesId);

        Assert.Equal("1-quick", Link(seriesId, 1).SourceChapterId);
        Assert.Equal("2-main", Link(seriesId, 2).SourceChapterId);
        Assert.Equal("1-quick", await ResolveAsync(source, seriesId, 1));
    }

    [Fact]
    public async Task A_file_keeps_the_upload_it_came_from_even_when_its_link_names_another()
    {
        var source = new FakeGroupSource()
            .Add("1-quick", 1, "Quick", 1).Add("1-main", 1, "Main", 3)
            .Add("2-main", 2, "Main", 4).Add("3-main", 3, "Main", 5);
        var (seriesId, _) = Seed();
        await Sync(source).SyncSeriesAsync(seriesId);
        Assert.Equal("1-main", Link(seriesId, 1).SourceChapterId);

        // A download that resolved Quick's upload while the link said Main (an older processor wrote no link).
        using (var db = _db.NewContext())
        {
            var chapter = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 1);
            chapter.ChapterFile = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = "1.cbz", DateAdded = DateTime.UtcNow,
                SourceName = "multi", SourceChapterId = "1-quick"
            };
            db.SaveChanges();
        }

        await Sync(source).SyncSeriesAsync(seriesId);

        Assert.Equal("1-quick", Link(seriesId, 1).SourceChapterId);
        Assert.Equal("1-quick", await ResolveAsync(source, seriesId, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uploads_that_tag_a_volume_and_uploads_that_do_not_are_one_chapter(bool reversed)
    {
        var source = new FakeGroupSource()
            .Add("10-quick", 10, "Quick", 1)
            .Add("10-main", 10, "Main", 5, volume: 3)
            .Add("11-main", 11, "Main", 6, volume: 3)
            .Add("12-main", 12, "Main", 7, volume: 3);
        if (reversed)
        {
            source.All.Reverse();
        }

        var (seriesId, _) = Seed();
        await Sync(source).SyncSeriesAsync(seriesId);

        var link = Link(seriesId, 10);
        Assert.Equal("10-main", link.SourceChapterId);
        Assert.Equal(3, link.Chapter!.Volume);
        Assert.Equal("10-main", await ResolveAsync(source, seriesId, 10));
        using var db = _db.NewContext();
        Assert.Equal(1, db.Chapters.Count(c => c.SeriesId == seriesId && c.Number == 10));
    }
}
