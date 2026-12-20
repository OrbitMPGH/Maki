namespace Maki.Api.Services;

internal sealed class DeferredCollect : IDisposable {
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);
    private readonly Action _collect;
    private readonly TimeSpan _quiet;
    private readonly Timer _timer;
    private readonly Lock _sync = new();
    private long _epoch;
    private long _armed = -1;
    private bool _pending;
    public DeferredCollect(Action? collect = null, TimeSpan? quiet = null) {
        _collect = collect ?? NativeHeap.CollectAndTrim;
        _quiet = quiet ?? Quiet;
        _timer = new Timer(_ => Fire());
    }

    public void Busy() {
        lock (_sync) {
            _epoch++;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void Worked() {
        lock (_sync) _pending = true;
    }

    public void Idle() {
        lock (_sync)
            if (_pending) {
                _armed = _epoch;
                _timer.Change(_quiet, Timeout.InfiniteTimeSpan);
            }
    }

    private void Fire() {
        lock (_sync) {
            if (!_pending || _armed != _epoch) return;
            _pending = false;
        }
        _collect();
    }

    public void Dispose() => _timer.Dispose();
}
