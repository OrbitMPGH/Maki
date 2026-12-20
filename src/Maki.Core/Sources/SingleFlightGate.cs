namespace Maki.Core.Sources;

internal sealed class SingleFlightGate(TimeProvider time) {
    public static readonly TimeSpan FailureTtl = Secs(20);
    readonly SemaphoreSlim _gate = new(1, 1);
    long _failures;
    ExceptionDispatchInfo? _failure;
    DateTime _failedAt;
    public bool Busy => _gate.CurrentCount == 0;
    public async Task<T> RunAsync<T>(Func<(bool Hit, T Value)> cached, Func<CancellationToken, Task<T>> fetch, CancellationToken ct) {
        var failuresSeen = Interlocked.Read(ref _failures);
        await _gate.WaitAsync(ct);
        try {
            if (cached() is (true, var value)) return value;
            if (_failure is { } failure && Interlocked.Read(ref _failures) > failuresSeen &&
                time.GetUtcNow().UtcDateTime - _failedAt < FailureTtl) {

                if (failure.SourceException is OperationCanceledException cancelled)
                    throw new TimeoutException(cancelled.Message, cancelled);
                failure.Throw();
            }
            try {
                var result = await fetch(ct);
                _failure = null;
                return result;
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                _failure = ExceptionDispatchInfo.Capture(ex);
                _failedAt = time.GetUtcNow().UtcDateTime;
                Interlocked.Increment(ref _failures);
                throw;
            }
        } finally { _gate.Release(); }
    }

    public static int DropExpired<TEntry>(ConcurrentDictionary<string, TEntry> entries, Func<TEntry, bool> isFresh, Func<TEntry, SingleFlightGate> flight) {
        var dropped = 0;

        foreach (var (key, entry) in entries)
            if (!isFresh(entry) && !flight(entry).Busy && entries.TryRemove(key, out _)) dropped++;
        return dropped;
    }

    public static void TrimColdest<TEntry>(ConcurrentDictionary<string, TEntry> entries, int maxEntries, Func<TEntry, long> lastUsedTicks) {
        if (entries.Count <= maxEntries) return;
        foreach (var (key, _) in entries.OrderBy(p => lastUsedTicks(p.Value)).Take(entries.Count - maxEntries).ToList())
            entries.TryRemove(key, out _);
    }
}
