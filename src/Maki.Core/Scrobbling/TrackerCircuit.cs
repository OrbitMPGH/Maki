namespace Maki.Core.Scrobbling;

public class TrackerUnreachableException(string message, Exception? inner = null) : TrackerException(message, inner);

public sealed class TrackerCircuit(string label) {
    internal const int Threshold = 3;
    internal static readonly TimeSpan OpenFor = Mins(15);
    readonly Lock _lock = new();
    int _failures;
    DateTimeOffset _openUntil = DateTimeOffset.MinValue;
    public async Task<T> RunAsync<T>(Func<Task<T>> call) {
        DateTimeOffset until;
        lock (_lock) until = _openUntil;
        if (DateTimeOffset.UtcNow < until)
            throw new TrackerBackOffException($"{label} could not be reached; trying again later", until);
        try {
            var result = await call();
            lock (_lock) _failures = 0;
            return result;
        } catch (TrackerUnreachableException e) { throw Unreachable(e); } catch (TrackerException e) when (e is not TrackerBackOffException) {
            lock (_lock) _failures = 0;
            throw;
        }
    }

    TrackerException Unreachable(TrackerUnreachableException e) {
        lock (_lock) {
            if (++_failures < Threshold) return e;
            _failures = 0;
            _openUntil = DateTimeOffset.UtcNow + OpenFor;
            return new TrackerBackOffException($"{label} could not be reached: {e.Message}", _openUntil);
        }
    }
}
