using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A series on several sites lists them all at once, and the by-number match index answers what a
/// scan over the series' chapters answered.
/// </summary>
public sealed class ChapterSyncConcurrencyTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>A source whose listing waits on a gate the test controls.</summary>
    private sealed class GatedSource(
        string name, Func<CancellationToken, Task<IReadOnlyList<SourceChapter>>> list,
        SourceCapabilities capabilities = SourceCapabilities.None) : ISource
    {
        public string Name => name;
        public string DisplayName => name;
        public string BaseUrl => $"https://{name}.test";
        public SourceCapabilities Capabilities => capabilities;
        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) => list(ct);
        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static SourceMapping Mapping(string source) => new()
    {
        SourceName = source, SourceSeriesId = "series", Url = $"https://{source}.test/series", Enabled = true,
    };

    private static SourceChapter Listed(string source, decimal? number, string? raw = null) => new(
        SourceName: source, SourceSeriesId: "series", SourceChapterId: $"{source}-{raw ?? number?.ToString()}",
        NumberRaw: raw ?? number?.ToString(), Number: number, Volume: null, Title: null, Language: "en", ReleaseDate: null);

    private ChapterSyncService Service(params ISource[] sources) => new(
        _db.NewContext(), new SourceRegistry(sources),
        new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        Sources.AllEnabled,
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance);

    [Fact]
    public async Task Every_source_is_asked_before_the_first_answers()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("a"), Mapping("b"), Mapping("c")]);
        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ISource Waiting(string name) => new GatedSource(name, async ct =>
        {
            if (Interlocked.Increment(ref started) == 3)
            {
                allStarted.TrySetResult();
            }

            // Sequential listing would wait here forever for the next source to start.
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return [Listed(name, 1), Listed(name, 2)];
        });

        var added = await Service(Waiting("a"), Waiting("b"), Waiting("c")).SyncSeriesAsync(seriesId);

        Assert.Equal(2, added.Count);
        using var db = _db.NewContext();
        Assert.All(db.SourceMappings.Where(m => m.SeriesId == seriesId), m => Assert.Null(m.LastError));
        Assert.Equal(6, db.ChapterSourceLinks.Count());
    }

    /// <summary>Two headless Chromium contexts at once cost more memory than listing in parallel saves.</summary>
    [Fact]
    public async Task Browser_sources_are_listed_one_at_a_time()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("a"), Mapping("b")]);
        var running = 0;
        var most = 0;
        ISource Browser(string name) => new GatedSource(name, async ct =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await Task.Delay(100, ct);
            Interlocked.Decrement(ref running);
            return [Listed(name, 1)];
        }, SourceCapabilities.NeedsBrowser);

        await Service(Browser("a"), Browser("b")).SyncSeriesAsync(seriesId);

        Assert.Equal(1, most);
        using var db = _db.NewContext();
        Assert.Equal(2, db.ChapterSourceLinks.Count());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task A_listing_that_fails_while_the_others_run_records_its_own_error()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("good"), Mapping("bad")]);
        var good = new GatedSource("good", async ct =>
        {
            await Task.Delay(50, ct);
            return [Listed("good", 1)];
        });
        var bad = new GatedSource("bad", _ => throw new HttpRequestException("site is down"));

        var added = await Service(good, bad).SyncSeriesAsync(seriesId);

        Assert.Single(added);
        using var db = _db.NewContext();
        var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToDictionary(m => m.SourceName);
        Assert.Null(mappings["good"].LastError);
        Assert.Equal("site is down", mappings["bad"].LastError);
    }

    [Fact]
    public async Task A_source_reloaded_while_the_sync_runs_is_listed_again_with_its_new_definition()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("a-first"), Mapping("z-custom")]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new GatedSource("a-first", async ct =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return [Listed("a-first", 1)];
        });
        var stale = new GatedSource("z-custom", _ => Task.FromResult<IReadOnlyList<SourceChapter>>([Listed("z-custom", 99)]));
        var fresh = new GatedSource("z-custom", _ => Task.FromResult<IReadOnlyList<SourceChapter>>([Listed("z-custom", 2)]));
        var provider = new SwappableProvider { Current = [stale] };
        var registry = new SourceRegistry([first], [provider]);
        await registry.ReloadAsync();

        var service = new ChapterSyncService(
            _db.NewContext(), registry,
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance);
        var sync = service.SyncSeriesAsync(seriesId);

        // Mappings sync in source-name order, so the loop is still on "a-first" when the custom source is edited.
        await Task.Delay(100);
        provider.Current = [fresh];
        await registry.ReloadAsync();
        release.SetResult();
        await sync;

        using var db = _db.NewContext();
        var numbers = db.Chapters.Where(c => c.SeriesId == seriesId).Select(c => c.Number).ToList();
        Assert.Contains(2m, numbers);
        Assert.DoesNotContain(99m, numbers);
    }

    private sealed class SwappableProvider : ISourceProvider
    {
        public IReadOnlyList<ISource> Current { get; set; } = [];

        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_one_shot_numbered_by_one_source_is_the_row_the_next_source_matches()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("first"), Mapping("second")]);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Episode 12", Language = "en",
            });
            db.SaveChanges();
        }

        var first = new GatedSource("first", _ => Task.FromResult<IReadOnlyList<SourceChapter>>([Listed("first", 12, "Episode 12")]));
        var second = new GatedSource("second", _ => Task.FromResult<IReadOnlyList<SourceChapter>>([Listed("second", 12)]));

        var added = await Service(first, second).SyncSeriesAsync(seriesId);

        Assert.Empty(added);
        using var check = _db.NewContext();
        var chapter = Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId));
        Assert.Equal(12m, chapter.Number);
        Assert.Equal(2, check.ChapterSourceLinks.Count(l => l.ChapterId == chapter.Id));
    }

    [Fact]
    public async Task Rows_of_one_number_in_two_volumes_keep_their_first_match()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("src")]);
        int firstId;
        using (var db = _db.NewContext())
        {
            var vol1 = new Chapter { SeriesId = seriesId, Number = 1, Volume = 1, Language = "en" };
            var vol2 = new Chapter { SeriesId = seriesId, Number = 1, Volume = 2, Language = "en" };
            db.Chapters.AddRange(vol1, vol2);
            db.SaveChanges();
            firstId = vol1.Id;
        }

        var source = new GatedSource("src", _ => Task.FromResult<IReadOnlyList<SourceChapter>>([Listed("src", 1)]));

        await Service(source).SyncSeriesAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Equal(firstId, Assert.Single(check.ChapterSourceLinks).ChapterId);
    }
}
