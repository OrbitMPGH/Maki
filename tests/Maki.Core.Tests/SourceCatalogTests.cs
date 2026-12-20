namespace Maki.Core.Tests;
public class SourceCatalogTests {
    private static SourceSeriesResult Entry(string title) => new(title.ToLowerInvariant(), title, $"https://x.test/{title}");
    private static Func<CancellationToken, Task<List<SourceSeriesResult>>> Returning(params string[] titles) => _ => FromResult(titles.Select(Entry).ToList());
    [Theory] [InlineData("One Piece", "one piece", 3)]
    [InlineData("One Piece", "one-piece!", 3)]
    [InlineData("One Piece: Colour Walk", "one piece", 2)]
    [InlineData("One Piece", "one piece colour walk", 2)]
    [InlineData("The Legend of One Piece", "one piece", 1)]
    [InlineData("Naruto", "one piece", 0)]
    [InlineData("", "one piece", 0)]
    public void Scoring_prefers_exact_then_prefix_then_containment(string candidate, string query, int expected) => Equal(expected, SourceCatalog.ScoreOf(SourceCatalog.Normalize(query), SourceCatalog.Normalize(candidate)));
    [Fact] public async Task Search_returns_best_matches_first() {
        var catalog = new SourceCatalog(Mins(1));
        var results = await catalog.SearchAsync("one piece", Returning("The Legend of One Piece", "One Piece: Colour Walk", "Naruto", "One Piece"));
        Equal(["One Piece", "One Piece: Colour Walk", "The Legend of One Piece"], results.Select(r => r.Title));
    }
    [Fact] public async Task Empty_query_never_fetches_the_catalog() {
        var catalog = new SourceCatalog(Mins(1));
        var fetches = 0;
        var results = await catalog.SearchAsync("   ", ct => { fetches++; return Returning("One Piece")(ct); });
        Empty(results);
        Equal(0, fetches);
    }
    [Fact] public async Task An_empty_catalog_is_held_for_a_minute_and_then_refetched() {
        var time = new FakeTimeProvider();
        var catalog = new SourceCatalog(Mins(10), time);
        var fetches = 0;
        Task<List<SourceSeriesResult>> Fetch(CancellationToken ct) { fetches++; return FromResult(fetches == 1 ? new List<SourceSeriesResult>() : Entry("One Piece").Yield()); }
        Empty(await catalog.SearchAsync("one piece", Fetch));
        time.Advance(Secs(59));
        Empty(await catalog.SearchAsync("one piece", Fetch));
        Equal(1, fetches);
        time.Advance(Secs(2));
        Single(await catalog.SearchAsync("one piece", Fetch));
        Equal(2, fetches);
    }
    [Fact] public async Task A_populated_catalog_is_refetched_after_its_ttl() {
        var time = new FakeTimeProvider();
        var catalog = new SourceCatalog(Mins(10), time);
        var fetches = 0;
        Task<List<SourceSeriesResult>> Fetch(CancellationToken ct) { fetches++; return Returning("One Piece")(ct); }
        await catalog.LoadAsync(Fetch);
        time.Advance(Mins(9));
        await catalog.LoadAsync(Fetch);
        Equal(1, fetches);
        time.Advance(Mins(2));
        await catalog.LoadAsync(Fetch);
        Equal(2, fetches);
    }
    [Fact] public async Task Concurrent_callers_share_one_fetch() {
        var catalog = new SourceCatalog(Mins(10));
        var fetches = 0;
        var gate = new TaskCompletionSource();
        async Task<List<SourceSeriesResult>> Fetch(CancellationToken ct) { Interlocked.Increment(ref fetches); await gate.Task; return [Entry("One Piece")]; }
        var waiters = Enumerable.Range(0, 5).Select(_ => catalog.LoadAsync(Fetch)).ToList();
        gate.SetResult();
        await WhenAll(waiters);
        Equal(1, fetches);
        All(waiters, w => Single(w.Result));
    }
    [Fact] public async Task DropAllExpired_drops_expired_catalogs_and_keeps_fresh_ones() {
        var time = new FakeTimeProvider();
        var shortLived = new SourceCatalog(Mins(5), time);
        var longLived = new SourceCatalog(Mins(30), time);
        var shortFetches = 0;
        var longFetches = 0;
        await shortLived.LoadAsync(_ => { shortFetches++; return FromResult(new List<SourceSeriesResult> { Entry("One") }); });
        await longLived.LoadAsync(_ => { longFetches++; return FromResult(new List<SourceSeriesResult> { Entry("Two") }); });
        time.Advance(Mins(10));
        var dropped = SourceCatalog.DropAllExpired();
        True(dropped >= 1);
        Equal(0, shortLived.CachedCount);
        Equal(1, longLived.CachedCount);
        await longLived.LoadAsync(_ => { longFetches++; return FromResult(new List<SourceSeriesResult> { Entry("Two") }); });
        await shortLived.LoadAsync(_ => { shortFetches++; return FromResult(new List<SourceSeriesResult> { Entry("One") }); });
        Equal(1, longFetches);
        Equal(2, shortFetches);
    }
}
file static class ListExtensions { public static List<T> Yield<T>(this T item) => [item]; }
