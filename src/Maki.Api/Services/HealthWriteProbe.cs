namespace Maki.Api.Services;

public sealed class HealthWriteProbe {
    public static readonly TimeSpan WriteInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan StagingInterval = TimeSpan.FromHours(6);
    public static HealthWriteProbe Shared { get; } = new();
    private readonly ConcurrentDictionary<string, DateTime> _passed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, (DateTime At, string Fingerprint, long Bytes)> _staging = new();
    public bool WriteDue(string directory, DateTime nowUtc) =>
        !_passed.TryGetValue(directory, out var at) || at > nowUtc || nowUtc - at >= WriteInterval;
    public void RecordWrite(string directory, bool writable, DateTime nowUtc) {
        if (writable) _passed[directory] = nowUtc;
        else _passed.TryRemove(directory, out _);
    }

    public long? CachedStaging(int rootId, string fingerprint, bool operationsActive, DateTime nowUtc) {
        if (operationsActive || !_staging.TryGetValue(rootId, out var cached)) return null;
        if (cached.Fingerprint != fingerprint || cached.At > nowUtc || nowUtc - cached.At >= StagingInterval) return null;
        return cached.Bytes;
    }

    public void RecordStaging(int rootId, string fingerprint, long? bytes, DateTime nowUtc) {
        if (bytes is { } measured) _staging[rootId] = (nowUtc, fingerprint, measured);
        else _staging.TryRemove(rootId, out _);
    }

    public event Action? Expired;
    public void Expire() {
        _passed.Clear();
        _staging.Clear();
        Expired?.Invoke();
    }
}
