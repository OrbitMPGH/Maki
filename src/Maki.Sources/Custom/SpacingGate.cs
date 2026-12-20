namespace Maki.Sources.Custom;

public sealed class SpacingGate(TimeSpan interval, TimeProvider? time = null) {
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    public TimeSpan Interval { get; set; } = interval;
    public async Task WaitAsync(CancellationToken ct) {
        await _lock.WaitAsync(ct);
        try {
            var now = _time.GetUtcNow();
            if (_next > now) {
                await Task.Delay(_next - now, _time, ct);
                now = _time.GetUtcNow();
            }
            _next = now + Interval;
        } finally { _lock.Release(); }
    }
}

public sealed class CustomSourceThrottle(TimeProvider? time = null) {
    private readonly ConcurrentDictionary<string, SpacingGate> _gates = new(StringComparer.OrdinalIgnoreCase);
    public SpacingGate For(string sourceName, int intervalMs) {
        var gate = Shared(sourceName, intervalMs);
        gate.Interval = TimeSpan.FromMilliseconds(intervalMs);
        return gate;
    }

    public SpacingGate Shared(string sourceName, int intervalMs) =>
        _gates.GetOrAdd(sourceName, _ => new SpacingGate(TimeSpan.FromMilliseconds(intervalMs), time));
}
