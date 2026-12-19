using System.Runtime.ExceptionServices;

namespace Maki.Core.Sources;

// Single-flight fetch gate shared by caches; replays a recent failure to waiters already queued behind it.
internal sealed class SingleFlightGate(TimeProvider time)
{
    public static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _failures;
    private ExceptionDispatchInfo? _failure;
    private DateTime _failedAt;

    public bool Busy => _gate.CurrentCount == 0;

    public async Task<T> RunAsync<T>(
        Func<(bool Hit, T Value)> cached, Func<CancellationToken, Task<T>> fetch, CancellationToken ct)
    {
        var failuresSeen = Interlocked.Read(ref _failures);
        await _gate.WaitAsync(ct);
        try
        {
            if (cached() is (true, var value)) return value;

            if (_failure is { } failure && Interlocked.Read(ref _failures) > failuresSeen &&
                time.GetUtcNow().UtcDateTime - _failedAt < FailureTtl)
            {
                // Translate source timeout (TaskCanceledException) to TimeoutException so waiters don't mistake it for own cancellation.
                if (failure.SourceException is OperationCanceledException cancelled)
                    throw new TimeoutException(cancelled.Message, cancelled);
                failure.Throw();
            }

            try
            {
                var result = await fetch(ct);
                _failure = null;
                return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _failure = ExceptionDispatchInfo.Capture(ex);
                _failedAt = time.GetUtcNow().UtcDateTime;
                Interlocked.Increment(ref _failures);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public static int DropExpired<TEntry>(
        ConcurrentDictionary<string, TEntry> entries, Func<TEntry, bool> isFresh, Func<TEntry, SingleFlightGate> flight)
    {
        var dropped = 0;
        // Skip busy entries so an in-flight fetch isn't duplicated by the next caller.
        foreach (var (key, entry) in entries)
            if (!isFresh(entry) && !flight(entry).Busy && entries.TryRemove(key, out _)) dropped++;
        return dropped;
    }

    public static void TrimColdest<TEntry>(
        ConcurrentDictionary<string, TEntry> entries, int maxEntries, Func<TEntry, long> lastUsedTicks)
    {
        if (entries.Count <= maxEntries) return;
        foreach (var (key, _) in entries.OrderBy(p => lastUsedTicks(p.Value)).Take(entries.Count - maxEntries).ToList())
            entries.TryRemove(key, out _);
    }
}
