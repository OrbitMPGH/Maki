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

    public void Dispose() => _db.Dispose();

    private sealed class MovingSource : ISource, IMovedSeriesSource
    {
        public string Name => "moving";
        public string DisplayName => Name;
        public string BaseUrl => "https://moving.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public IReadOnlyList<string> SupportedLanguages => ["en"];

        public string LiveId { get; set; } = "old-slug";
        public SourceSeriesResult? Answer { get; set; }
        public IReadOnlyDictionary<string, string>? AskedWith { get; private set; }
        public int MovedCalls { get; private set; }

        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SourceSeriesResult>>([]);

        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
            string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
        {
            if (sourceSeriesId != LiveId)
            {
                throw new HttpRequestException("gone", null, HttpStatusCode.NotFound);
            }

            return Task.FromResult<IReadOnlyList<SourceChapter>>(
                new[] { 1m, 2m, 3m }.Select(n => new SourceChapter(
                    "moving", sourceSeriesId, $"{sourceSeriesId}-{n}", n.ToString(), n, null, null, "en", null)).ToList());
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
            NullLogger<ChapterSyncService>.Instance);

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

    [Fact]
    public async Task A_moved_series_is_followed_and_keeps_its_chapters()
    {
        var seriesId = SeedSeries();
        var source = new MovingSource();
        await Service(source).SyncSeriesAsync(seriesId);
        var before = Read(seriesId).Links;
        Assert.Equal(["old-slug-1", "old-slug-2", "old-slug-3"], before.Select(l => l.SourceChapterId));

        source.LiveId = "new-slug";
        source.Answer = new SourceSeriesResult("new-slug", "Moved", "https://moving.test/new-slug");
        await Service(source).SyncSeriesAsync(seriesId);

        var (mapping, after) = Read(seriesId);
        Assert.Equal("new-slug", mapping.SourceSeriesId);
        Assert.Equal("https://moving.test/new-slug", mapping.Url);
        Assert.Null(mapping.LastError);
        Assert.Equal(before.Select(l => l.ChapterId), after.Select(l => l.ChapterId));
        Assert.Equal(["new-slug-1", "new-slug-2", "new-slug-3"], after.Select(l => l.SourceChapterId));
        Assert.Equal("362153", source.AskedWith![Maki.Core.Sources.ExternalIdService.MangaBaka]);
    }

    [Fact]
    public async Task No_answer_leaves_the_mapping_and_its_links_alone()
    {
        var seriesId = SeedSeries();
        var source = new MovingSource();
        await Service(source).SyncSeriesAsync(seriesId);
        var before = Read(seriesId).Links;

        source.LiveId = "new-slug";
        await Service(source).SyncSeriesAsync(seriesId);

        var (mapping, after) = Read(seriesId);
        Assert.Equal(1, source.MovedCalls);
        Assert.Equal("old-slug", mapping.SourceSeriesId);
        Assert.Contains("gone", mapping.LastError);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task A_new_id_that_does_not_list_is_not_kept_and_is_asked_for_once()
    {
        var seriesId = SeedSeries();
        var source = new MovingSource { LiveId = "elsewhere" };
        source.Answer = new SourceSeriesResult("new-slug", "Moved", "https://moving.test/new-slug");

        await Service(source).SyncSeriesAsync(seriesId);

        var (mapping, _) = Read(seriesId);
        Assert.Equal(1, source.MovedCalls);
        Assert.Equal("old-slug", mapping.SourceSeriesId);
        Assert.Equal("https://moving.test/old-slug", mapping.Url);
        Assert.Contains("gone", mapping.LastError);
    }
}
