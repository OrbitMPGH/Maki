using Maki.Core.Download;
namespace Maki.Api.Tests;
public class SeriesPreviewTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _configDir = new();
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
    private static SourceChapter Chapter(decimal? number, string id = "") => new("fake", "s", id == "" ? number?.ToString() ?? "x" : id, number?.ToString(), number, null, null, "en", null);
    [Fact] public void Picks_chapter_one_even_when_a_prologue_is_listed() { var picked = SeriesPreviewService.PickFirstChapter([Chapter(3), Chapter(0), Chapter(1), Chapter(2)]); Equal(1m, picked?.Number); }
    [Fact] public void Falls_back_to_the_lowest_numbered_chapter() { var picked = SeriesPreviewService.PickFirstChapter([Chapter(52), Chapter(48), Chapter(50)]); Equal(48m, picked?.Number); }
    [Fact] public void Unnumbered_extras_are_never_picked() { Equal(7m, SeriesPreviewService.PickFirstChapter([Chapter(null, "oneshot"), Chapter(7)])?.Number); Null(SeriesPreviewService.PickFirstChapter([Chapter(null, "oneshot")])); }
    private SeriesPreviewService Service(params FakeSource[] sources) {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped(sp => new SourceMatchService(sp.GetRequiredService<MakiDbContext>(), new SourceRegistry(sources), new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, string.Join(",", sources.Select(s => s.Name))), Sources.AllEnabled, new SourceExternalIdCache(TimeProvider.System), new SourceMatchSearchCache(TimeProvider.System), new FakeRelatedTitles().Provider(),
            NullLogger<SourceMatchService>.Instance));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        return new SeriesPreviewService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), new PageDownloader(new StubHttpClientFactory(""), queue, TimeProvider.System, NullLogger<PageDownloader>.Instance),
            queue, new AppPaths(_configDir), NullLogger<SeriesPreviewService>.Instance);
    }
    private static readonly Series Ippo = new() { Title = "Hajime no Ippo" };
    private static SourceSeriesResult Hit() => new(SourceSeriesId: "series", Title: "Hajime no Ippo", Url: "https://x.test/s");
    private static async Task<SeriesPreviewSnapshot> Settled(SeriesPreviewService service, long providerId, int userId) {
        for (var i = 0; i < 500; i++) {
            var snapshot = service.Snapshot(providerId, userId, Loc);
            if (snapshot is { Status: "failed" or "ready" }) { return snapshot; }
            await Task.Delay(10);
        }
        throw new TimeoutException("Preview never settled");
    }
    [Fact] public async Task A_source_whose_pages_time_out_hands_over_to_the_next_one() {
        var asked = 0;
        var slow = new FakeSource { Name = "slow", OnSearch = _ => [Hit()], OnListChapters = _ => [Chapter(1)], OnGetPages = _ => throw new TaskCanceledException("HttpClient.Timeout", new TimeoutException()), };
        var next = new FakeSource {
            Name = "next",
            OnSearch = _ => [Hit()],
            OnListChapters = _ => [Chapter(1)],
            OnGetPages = _ => { Interlocked.Increment(ref asked); return new ChapterPages([]); },
        };
        var service = Service(slow, next);
        service.Start(1, Ippo, 1, Loc);
        var snapshot = await Settled(service, 1, 1);
        Equal(1, asked);
        Equal("error.preview.noChapter", snapshot.Error);
    }
    [Fact] public async Task A_source_whose_listing_times_out_does_not_end_the_preview() {
        var asked = 0;
        var slow = new FakeSource { Name = "slow", OnSearch = _ => [Hit()], ListThrows = new TaskCanceledException("HttpClient.Timeout", new TimeoutException()), };
        var next = new FakeSource {
            Name = "next",
            OnSearch = _ => [Hit()],
            OnListChapters = _ => [Chapter(1)],
            OnGetPages = _ => { Interlocked.Increment(ref asked); return new ChapterPages([]); },
        };
        var service = Service(slow, next);
        service.Start(1, Ippo, 1, Loc);
        var snapshot = await Settled(service, 1, 1);
        Equal(1, asked);
        Equal("error.preview.noChapter", snapshot.Error);
    }
    [Fact] public async Task The_first_source_with_chapter_one_is_fetched_without_waiting_for_slower_searches() {
        var fastAsked = new TaskCompletionSource();
        var slowAsked = 0;
        var slow = new FakeSource {
            Name = "slow",
            OnSearchAsync = async (_, ct) => { await fastAsked.Task.WaitAsync(Secs(5), ct); return [Hit()]; },
            OnListChapters = _ => [Chapter(1)],
            OnGetPages = _ => { Interlocked.Increment(ref slowAsked); return new ChapterPages([]); },
        };
        var fast = new FakeSource {
            Name = "fast",
            OnSearch = _ => [Hit()],
            OnListChapters = _ => [Chapter(1)],
            OnGetPages = _ => { fastAsked.TrySetResult(); return new ChapterPages([]); },
        };
        var service = Service(slow, fast);
        service.Start(1, Ippo, 1, Loc);
        var snapshot = await Settled(service, 1, 1);
        True(fastAsked.Task.IsCompletedSuccessfully);
        Equal(1, slowAsked);
        Equal("error.preview.noChapter", snapshot.Error);
    }
    [Fact] public async Task A_source_that_starts_later_waits_until_no_source_has_chapter_one() {
        var asked = new List<string>();
        FakeSource Source(string name, decimal first, int delayMs) => new() {
            Name = name,
            OnSearchAsync = async (_, ct) => { await Task.Delay(delayMs, ct); return [Hit()]; },
            OnListChapters = _ => [Chapter(first)],
            OnGetPages = _ => {
                lock (asked) { asked.Add(name); }
                return new ChapterPages([]);
            },
        };
        var service = Service(Source("webtoons", 3, 0), Source("comikey", 5, 0), Source("mangadex", 1, 200));
        service.Start(1, Ippo, 1, Loc);
        await Settled(service, 1, 1);
        Equal(["mangadex", "webtoons", "comikey"], asked);
    }
    [Fact] public async Task A_series_no_source_carries_reports_no_source() {
        var service = Service(new FakeSource { Name = "miss", OnSearch = _ => [] });
        service.Start(1, Ippo, 1, Loc);
        var snapshot = await Settled(service, 1, 1);
        Equal("error.preview.noSource", snapshot.Error);
    }
    [Fact] public async Task Finished_previews_past_the_cap_are_dropped_oldest_first() {
        var service = Service();
        var count = SeriesPreviewService.MaxFinishedJobs + 1;
        for (var id = 1; id <= count; id++) { service.Start(id, Ippo, id, Loc); await Settled(service, id, id); }
        for (var i = 0; i < 500 && service.Snapshot(1, 1, Loc) is not null; i++) { await Task.Delay(10); }
        Null(service.Snapshot(1, 1, Loc));
        for (var id = 2; id <= count; id++) { NotNull(service.Snapshot(id, id, Loc)); }
    }
}
