using System.Net;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A source that gave a series a new id (MangaFire's v2 move): the old id answers 404, the sync asks
/// the source where the series went, rewrites the mapping and keeps the chapter rows.
/// </summary>
public sealed class ChapterSyncMovedSeriesTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ChapterListingSchedule _schedule = new(TimeProvider.System);

    public void Dispose() => _db.Dispose();

    /// <summary>Lists whatever <see cref="Listings"/> holds for an id and answers 404 for any other.</summary>
    private sealed class MovingSource : ISource, IMovedSeriesSource, INewestFirstChapterSource
    {
        public string Name => "moving";
        public string DisplayName => Name;
        public string BaseUrl => "https://moving.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public IReadOnlyList<string> SupportedLanguages => ["en"];

        public Dictionary<string, decimal[]> Listings { get; } = new() { ["old-slug"] = [1m, 2m, 3m, 4m, 5m] };
        public SourceSeriesResult? Answer { get; set; }
        public IReadOnlyDictionary<string, string>? AskedWith { get; private set; }
        public int MovedCalls { get; private set; }
        public List<string> NewestFirstCalls { get; } = [];

        public void MoveTo(string id, params decimal[] numbers)
        {
            Listings.Remove("old-slug");
            Listings[id] = numbers;
            Answer = new SourceSeriesResult(id, "Moved", $"https://moving.test/{id}");
        }

        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SourceSeriesResult>>([]);

        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
            string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
        {
            if (!Listings.TryGetValue(sourceSeriesId, out var numbers))
            {
                throw new HttpRequestException("gone", null, HttpStatusCode.NotFound);
            }

            return Task.FromResult<IReadOnlyList<SourceChapter>>(numbers
                .OrderByDescending(n => n)
                .Select(n => new SourceChapter(
                    "moving", sourceSeriesId, $"{sourceSeriesId}-{n}", n.ToString(), n, null, null, "en", null))
                .ToList());
        }

        public async Task<ChapterListing> ListNewChaptersAsync(
            string sourceSeriesId, string? languageFilter, KnownChapters known, CancellationToken ct = default)
        {
            NewestFirstCalls.Add(sourceSeriesId);
            return new ChapterListing(await ListChaptersAsync(sourceSeriesId, languageFilter, ct), Complete: true);
        }

        public Task<SourceSeriesResult?> FindMovedSeriesAsync(
            string sourceSeriesId, IReadOnlyDictionary<string, string>? knownIds, CancellationToken ct = default)
        {
            MovedCalls++;
            AskedWith = knownIds;
            return Task.FromResult(Answer);
        }
    }

    private ChapterSyncService Service(MovingSource source) =>
        new(
            _db.NewContext(),
            new SourceRegistry([source]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            new FakeAppSettings(),
            NullLogger<ChapterSyncService>.Instance,
            listingSchedule: _schedule);

    private int SeedSeries() => _db.SeedSeries(
        configure: s => s.MangaBakaId = 362153,
        mappings: new SourceMapping
        {
            SourceName = "moving", SourceSeriesId = "old-slug", Url = "https://moving.test/old-slug", Enabled = true,
        });

    private (SourceMapping Mapping, List<(int ChapterId, decimal? Number, string SourceChapterId)> Links) Read(int seriesId)
    {
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.AsNoTracking().Single(m => m.SeriesId == seriesId);
        var links = db.ChapterSourceLinks
            .Where(l => l.Chapter!.SeriesId == seriesId)
            .Select(l => new { l.ChapterId, l.Chapter!.Number, l.SourceChapterId })
            .AsEnumerable()
            .Select(l => (l.ChapterId, l.Number, l.SourceChapterId))
            .OrderBy(l => l.Number)
            .ToList();
        return (mapping, links);
    }

    private async Task<(int SeriesId, MovingSource Source, List<(int ChapterId, decimal? Number, string SourceChapterId)> Links)> SyncedAsync()
    {
        var seriesId = SeedSeries();
        var source = new MovingSource();
        await Service(source).SyncSeriesAsync(seriesId);
        return (seriesId, source, Read(seriesId).Links);
    }

    private void AssertUnmoved(int seriesId, List<(int ChapterId, decimal? Number, string SourceChapterId)> before)
    {
        var (mapping, after) = Read(seriesId);
        Assert.Equal("old-slug", mapping.SourceSeriesId);
        Assert.Equal("https://moving.test/old-slug", mapping.Url);
        Assert.Equal("gone", mapping.LastError);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task A_moved_series_is_followed_and_keeps_its_chapters()
    {
        var (seriesId, source, before) = await SyncedAsync();
        Assert.Equal(["old-slug-1", "old-slug-2", "old-slug-3", "old-slug-4", "old-slug-5"], before.Select(l => l.SourceChapterId));

        source.MoveTo("new-slug", 1m, 2m, 3m, 4m, 5m);
        await Service(source).SyncSeriesAsync(seriesId);

        var (mapping, after) = Read(seriesId);
        Assert.Equal("new-slug", mapping.SourceSeriesId);
        Assert.Equal("https://moving.test/new-slug", mapping.Url);
        Assert.Null(mapping.LastError);
        Assert.Equal(before.Select(l => l.ChapterId), after.Select(l => l.ChapterId));
        Assert.Equal(["new-slug-1", "new-slug-2", "new-slug-3", "new-slug-4", "new-slug-5"], after.Select(l => l.SourceChapterId));
        Assert.Equal("362153", source.AskedWith![ExternalIdService.MangaBaka]);
    }

    [Fact]
    public async Task No_answer_leaves_the_mapping_and_its_links_alone()
    {
        var (seriesId, source, before) = await SyncedAsync();
        source.MoveTo("new-slug", 1m, 2m, 3m, 4m, 5m);
        source.Answer = null;

        await Service(source).SyncSeriesAsync(seriesId);

        Assert.Equal(1, source.MovedCalls);
        AssertUnmoved(seriesId, before);
    }

    [Fact]
    public async Task A_new_id_that_does_not_list_is_not_kept_and_the_404_stands()
    {
        var (seriesId, source, before) = await SyncedAsync();
        source.MoveTo("new-slug", 1m, 2m, 3m, 4m, 5m);
        source.Listings.Remove("new-slug");

        await Service(source).SyncSeriesAsync(seriesId);

        Assert.Equal(1, source.MovedCalls);
        AssertUnmoved(seriesId, before);
    }

    [Fact]
    public async Task A_new_id_with_an_empty_list_is_not_kept()
    {
        var (seriesId, source, before) = await SyncedAsync();
        source.MoveTo("new-slug");

        await Service(source).SyncSeriesAsync(seriesId);

        AssertUnmoved(seriesId, before);
    }

    [Fact]
    public async Task A_new_id_listing_other_chapters_is_another_work_and_is_not_kept()
    {
        var (seriesId, source, before) = await SyncedAsync();
        source.MoveTo("other-work", 1m, 50m, 51m, 52m, 53m);

        await Service(source).SyncSeriesAsync(seriesId);

        AssertUnmoved(seriesId, before);
    }

    [Fact]
    public async Task A_mapping_with_no_linked_chapters_is_not_followed()
    {
        var seriesId = SeedSeries();
        var source = new MovingSource();
        source.MoveTo("new-slug", 1m, 2m);

        await Service(source).SyncSeriesAsync(seriesId);

        Assert.Equal(0, source.MovedCalls);
        Assert.Equal("old-slug", Read(seriesId).Mapping.SourceSeriesId);
    }

    [Fact]
    public async Task A_monitored_refresh_follows_the_move_with_a_whole_walk()
    {
        var (seriesId, source, _) = await SyncedAsync();
        source.MoveTo("new-slug", 1m, 2m, 3m, 4m);

        await Service(source).SyncSeriesAsync(seriesId, ChapterListingDepth.NewestFirst);

        var (mapping, after) = Read(seriesId);
        Assert.Equal(["old-slug"], source.NewestFirstCalls);
        Assert.Equal("new-slug", mapping.SourceSeriesId);
        Assert.Equal(["new-slug-1", "new-slug-2", "new-slug-3", "new-slug-4"], after.Select(l => l.SourceChapterId));
    }

    [Fact]
    public async Task Queued_downloads_follow_the_move()
    {
        var (seriesId, source, before) = await SyncedAsync();
        int mappingId;
        using (var db = _db.NewContext())
        {
            mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            foreach (var (status, link) in new[] { (QueueStatus.Failed, before[1]), (QueueStatus.Completed, before[2]) })
            {
                db.DownloadQueue.Add(new DownloadQueueItem
                {
                    SeriesId = seriesId, ChapterId = link.ChapterId, Protocol = AcquisitionProtocol.Scraper,
                    Status = status, QueuedAt = DateTime.UtcNow, SourceMappingId = mappingId,
                    SourceChapterId = link.SourceChapterId,
                });
            }

            db.SaveChanges();
        }

        source.MoveTo("new-slug", 1m, 2m, 3m, 4m, 5m);
        await Service(source).SyncSeriesAsync(seriesId);

        using var check = _db.NewContext();
        var rows = check.DownloadQueue.AsNoTracking().OrderBy(q => q.Id).Select(q => q.SourceChapterId).ToList();
        Assert.Equal(["new-slug-2", "old-slug-3"], rows);
    }
}
