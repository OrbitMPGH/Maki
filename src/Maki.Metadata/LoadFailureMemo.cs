namespace Maki.Metadata;

internal sealed class LoadFailureMemo(Func<DateTime>? clock = null) {
    public static readonly TimeSpan Backoff = Mins(5);
    readonly Func<DateTime> _clock = clock ?? (() => UtcNow);
    volatile Failure? _failure;
    record Failure(long Ticks, long Length, DateTime At);
    public readonly record struct Stamp(long Ticks, long Length);
    public Stamp? Observe(string path) {
        var info = new FileInfo(path);
        return info.Exists ? new Stamp(info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }

    public void Record(Stamp? observed) =>
        _failure = observed is { } stamp ? new Failure(stamp.Ticks, stamp.Length, _clock()) : null;
    public void Clear() => _failure = null;
    public bool ShouldSkip(string path) {
        if (_failure is not { } failure) return false;
        var info = new FileInfo(path);
        return info.Exists && info.LastWriteTimeUtc.Ticks == failure.Ticks && info.Length == failure.Length
            && _clock() - failure.At < Backoff;
    }
}
