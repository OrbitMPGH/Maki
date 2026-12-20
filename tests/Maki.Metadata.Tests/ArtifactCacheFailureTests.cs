namespace Maki.Metadata.Tests;
public class ArtifactCacheFailureTests : IDisposable {
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();
    [Fact] public void A_failure_stands_until_the_file_changes() { var path = Combine(_dir, "a.db"); File.WriteAllText(path, "one"); var memo = new LoadFailureMemo(); False(memo.ShouldSkip(path)); memo.Record(memo.Observe(path)); True(memo.ShouldSkip(path)); File.WriteAllText(path, "two, longer"); False(memo.ShouldSkip(path)); }
    [Fact]
    public void A_file_replaced_during_the_load_is_not_remembered_as_the_one_that_failed() { var path = Combine(_dir, "a.db"); File.WriteAllText(path, "old"); var memo = new LoadFailureMemo(); var observedAtStart = memo.Observe(path); File.WriteAllText(path, "the replacement, longer"); memo.Record(observedAtStart); False(memo.ShouldSkip(path)); }
    [Fact] public void A_failure_lapses_after_the_backoff_and_on_clear() {
        var path = Combine(_dir, "a.db");
        File.WriteAllText(path, "one");
        var now = DateTime.UtcNow;
        var memo = new LoadFailureMemo(() => now);
        memo.Record(memo.Observe(path));
        now += LoadFailureMemo.Backoff - Secs(1);
        True(memo.ShouldSkip(path));
        now += Secs(2);
        False(memo.ShouldSkip(path));
        memo.Record(memo.Observe(path));
        memo.Clear();
        False(memo.ShouldSkip(path));
    }
    [Fact] public async Task A_corrupt_graph_is_read_once_until_the_file_changes() {
        var path = Combine(_dir, "coread-edges.db");
        File.WriteAllText(path, "this is not a sqlite file");
        var logger = new CountingLogger();
        var cache = new CoReadCache(new CoReadOptions(path, _dir), logger);
        Null(await cache.GetAsync());
        Null(await cache.GetAsync());
        Null(await cache.GetAsync());
        Equal(1, logger.Warnings);
        cache.Invalidate();
        Null(await cache.GetAsync());
        Equal(2, logger.Warnings);
    }
    private sealed class CountingLogger : ILogger<CoReadCache> {
        private int _warnings;
        public int Warnings => _warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (logLevel == LogLevel.Warning) { Interlocked.Increment(ref _warnings); }
        }
    }
}
