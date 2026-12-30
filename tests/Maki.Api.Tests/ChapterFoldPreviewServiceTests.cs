using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Tests;

public sealed class ChapterFoldPreviewServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static SourceMapping Mapping(string source, int priority = 1) => new()
    {
        SourceName = source, SourceSeriesId = $"s-{source}", Url = $"https://{source}.test/s", Priority = priority, Enabled = true,
    };

    [Fact]
    public async Task Plain_series_are_counted_while_fractional_single_and_multi_mapping_floors_decide_identically()
    {
        var plainSeriesId = _db.SeedSeries(title: "Plain Only", mappings: [Mapping("one"), Mapping("two")]);
        var singleSplitSeriesId = _db.SeedSeries(title: "Single Split", mappings: [Mapping("one")]);
        var multiSeriesId = _db.SeedSeries(title: "Multi Split", mappings: [Mapping("whole", 1), Mapping("parts", 2)]);

        using (var db = _db.NewContext())
        {
            var plainMapOne = db.SourceMappings.Single(m => m.SeriesId == plainSeriesId && m.SourceName == "one");
            var plainMapTwo = db.SourceMappings.Single(m => m.SeriesId == plainSeriesId && m.SourceName == "two");
            for (var i = 1; i <= 5; i++)
            {
                var ch = db.Chapters.Add(new Chapter { SeriesId = plainSeriesId, Number = i, Language = "en" }).Entity;
                db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch, SourceMapping = plainMapOne, SourceChapterId = $"p1-{i}", NumberRaw = $"{i}" });
                db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch, SourceMapping = plainMapTwo, SourceChapterId = $"p2-{i}", NumberRaw = $"{i}" });
            }

            // Single-mapping agreed split (3.1, 3.2 followed by 4).
            var singleMap = db.SourceMappings.Single(m => m.SeriesId == singleSplitSeriesId);
            foreach (var n in new[] { 3.1m, 3.2m, 4m })
            {
                var ch = db.Chapters.Add(new Chapter { SeriesId = singleSplitSeriesId, Number = n, Language = "en" }).Entity;
                db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch, SourceMapping = singleMap, SourceChapterId = $"s-{n}", NumberRaw = $"{n}", PageCount = 20 });
            }

            // Multi-mapping pending merge (en has fractional 2.1/2.2 vs 2; es is plain integer only).
            var wholeMap = db.SourceMappings.Single(m => m.SeriesId == multiSeriesId && m.SourceName == "whole");
            var partsMap = db.SourceMappings.Single(m => m.SeriesId == multiSeriesId && m.SourceName == "parts");
            var ch2 = db.Chapters.Add(new Chapter { SeriesId = multiSeriesId, Number = 2m, Language = "en" }).Entity;
            var ch21 = db.Chapters.Add(new Chapter { SeriesId = multiSeriesId, Number = 2.1m, Language = "en" }).Entity;
            var ch22 = db.Chapters.Add(new Chapter { SeriesId = multiSeriesId, Number = 2.2m, Language = "en" }).Entity;
            var ch3 = db.Chapters.Add(new Chapter { SeriesId = multiSeriesId, Number = 3m, Language = "en" }).Entity;
            var chEs1 = db.Chapters.Add(new Chapter { SeriesId = multiSeriesId, Number = 1m, Language = "es" }).Entity;

            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch2, SourceMapping = wholeMap, SourceChapterId = "w-2", NumberRaw = "2" });
            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch3, SourceMapping = wholeMap, SourceChapterId = "w-3", NumberRaw = "3" });
            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch21, SourceMapping = partsMap, SourceChapterId = "p-2.1", NumberRaw = "2.1" });
            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch22, SourceMapping = partsMap, SourceChapterId = "p-2.2", NumberRaw = "2.2" });
            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch3, SourceMapping = partsMap, SourceChapterId = "p-3", NumberRaw = "3" });
            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = chEs1, SourceMapping = wholeMap, SourceChapterId = "w-es-1", NumberRaw = "1" });
            db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = chEs1, SourceMapping = partsMap, SourceChapterId = "p-es-1", NumberRaw = "1" });

            db.SaveChanges();
        }

        using var readDb = _db.NewContext();
        var service = new ChapterFoldPreviewService(readDb, Sources.AllEnabled);

        var library = await service.ForLibraryAsync(CancellationToken.None);
        Assert.Equal(3, library.SeriesChecked);
        Assert.Equal(2, library.Series.Count);

        var single = Assert.Single(library.Series, s => s.SeriesId == singleSplitSeriesId);
        var singleFloor = Assert.Single(single.Floors);
        Assert.Equal(3m, singleFloor.Floor);
        Assert.Equal(nameof(FoldState.Pending), singleFloor.State);
        Assert.Equal("needsPageCheck", singleFloor.Reason);
        Assert.Equal(2, singleFloor.MissingPages.Count);

        var multi = Assert.Single(library.Series, s => s.SeriesId == multiSeriesId);
        var multiFloor = Assert.Single(multi.Floors);
        Assert.Equal(2m, multiFloor.Floor);
        Assert.Equal("en", multiFloor.Language);
        Assert.Equal(nameof(FoldState.Pending), multiFloor.State);
        Assert.Equal(3, multiFloor.MissingCounts.Count);

        var perSeries = await service.ForSeriesAsync(multiSeriesId, CancellationToken.None);
        Assert.NotNull(perSeries);
        Assert.Equal(multi.Floors.Count, perSeries!.Floors.Count);
        Assert.Equal(multiFloor.MissingCounts.Count, perSeries.Floors[0].MissingCounts.Count);
    }

    [Fact]
    public async Task Library_preview_caches_in_memory_and_invalidates_on_writes()
    {
        var seriesId = _db.SeedSeries(title: "Cached Series", mappings: [Mapping("one")]);
        using (var db = _db.NewContext())
        {
            var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId);
            foreach (var n in new[] { 1.1m, 1.2m, 2m })
            {
                var ch = db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).Entity;
                db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = ch, SourceMapping = mapping, SourceChapterId = $"c-{n}", NumberRaw = $"{n}" });
            }

            db.SaveChanges();
        }

        using var cache = new MemoryCache(new MemoryCacheOptions());
        long version = 0;
        ChapterFoldPreviewService Create(MakiDbContext db) =>
            new(db, Sources.AllEnabled, cache) { VersionSource = () => version };

        using var db1 = _db.NewContext();
        var first = await Create(db1).ForLibraryAsync(CancellationToken.None);
        Assert.Equal(1, first.SeriesChecked);
        Assert.Single(first.Series);

        // Add a second series directly in DB without invalidating: warm cache returns the cached instance.
        var secondSeriesId = _db.SeedSeries(title: "Added Series", mappings: [Mapping("one")]);
        using var db2 = _db.NewContext();
        var cached = await Create(db2).ForLibraryAsync(CancellationToken.None);
        Assert.Same(first, cached);
        Assert.Equal(1, cached.SeriesChecked);

        // Invalidate after mutation: next call recomputes and sees the new series.
        var staticBefore = ChapterFoldPreviewService.CurrentVersion;
        ChapterFoldPreviewService.Invalidate();
        Assert.True(ChapterFoldPreviewService.CurrentVersion > staticBefore);
        version++;
        using var db3 = _db.NewContext();
        var refreshed = await Create(db3).ForLibraryAsync(CancellationToken.None);
        Assert.NotSame(first, refreshed);
        Assert.Equal(2, refreshed.SeriesChecked);

        // Different DataScope does not reuse another user's cached preview.
        using var restrictedDb = _db.NewContext(userId: 999, allRootFolders: false);
        var scoped = await Create(restrictedDb).ForLibraryAsync(CancellationToken.None);
        Assert.Equal(0, scoped.SeriesChecked);
        Assert.True(secondSeriesId > 0);
    }
}
