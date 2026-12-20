namespace Maki.Api.Services.Upscaling;

internal sealed class HeavyEncodeCoordinator(
    object pageLock, SemaphoreSlim encoderSlot, SemaphoreSlim? heavyGate, HeavyEncodeTracker? tracker,
    Func<int, CancellationToken, Task<IDisposable>> holdGate, int gateWeight, CancellationTokenSource stop) {

    IDisposable? _gate;
    bool _holdsSlot;

    bool _queued;
    bool _blockedOnExternal;
    bool _useHeavyGate;
    bool _tilesDone;
    bool _ended;
    bool _closed;
    IDisposable? _heavyLease;
    IDisposable? _trackerLease;
    public bool QueuedLocked => _queued;
    public bool EndedLocked => _ended || _closed;
    public void UseHeavyGateLocked(bool useHeavyGate) => _useHeavyGate = useHeavyGate && heavyGate is not null;
    public void UseHeavyGate(bool useHeavyGate) { lock (pageLock) UseHeavyGateLocked(useHeavyGate); }
    public bool TilesDoneLocked(IDisposable? lease) {
        _tilesDone = true;
        if (!_useHeavyGate) return false;
        _heavyLease = lease;
        _trackerLease ??= tracker?.Enter();
        return true;
    }

    public void TransferHeavyGate(IDisposable? lease) {
        var disposeUnused = false;
        lock (pageLock) {
            _tilesDone = true;
            if (!_useHeavyGate || _blockedOnExternal || _ended || _closed || _heavyLease is not null)
                disposeUnused = lease is not null;
            else {
                _heavyLease = lease;
                _trackerLease ??= tracker?.Enter();
            }
        }
        if (disposeUnused) lease?.Dispose();
    }

    public void Acquire() {
        try { AcquireSlotGateAndHeavy(); } finally { EndExternalWait(); }
    }

    public void ReleaseGate() { _gate?.Dispose(); _gate = null; }
    public void End() {
        ReleaseGate();
        ReleaseHeavyLease(markEnded: true);
        if (_holdsSlot) { encoderSlot.Release(); _holdsSlot = false; }
    }

    public bool Close(Action freeLocked) {
        IDisposable? heavy, trackerLease;
        lock (pageLock) {
            if (_closed) return false;
            _closed = true;
            (heavy, _heavyLease) = (_heavyLease, null);
            (trackerLease, _trackerLease) = (_trackerLease, null);
            freeLocked();
        }
        heavy?.Dispose();
        trackerLease?.Dispose();
        return true;
    }

    void AcquireSlotGateAndHeavy() {
        if (!_holdsSlot) {
            if (!encoderSlot.Wait(0)) {
                BeginExternalWait();
                ReleaseHeavyLease(markEnded: false);
                encoderSlot.Wait(stop.Token);
            }
            _holdsSlot = true;
        }
        EndExternalWait();
        while (true) {
            if (NeedsHeavyLease()) {
                if (!heavyGate!.Wait(0)) {
                    BeginExternalWait();
                    heavyGate.Wait(stop.Token);
                    EndExternalWait();
                }
                SetHeavyLease(new SemaphoreLease(heavyGate));
            }
            var gate = holdGate(gateWeight, stop.Token);
            var waited = !gate.IsCompleted;
            if (waited) {
                BeginExternalWait();
                ReleaseHeavyLease(markEnded: false);
            }
            _gate = gate.GetAwaiter().GetResult();
            if (waited) EndExternalWait();
            if (!NeedsHeavyLease()) return;
            if (heavyGate!.Wait(0)) { SetHeavyLease(new SemaphoreLease(heavyGate)); return; }
            ReleaseGate();
        }
    }

    void BeginExternalWait() {
        lock (pageLock) { _queued = true; _blockedOnExternal = true; Monitor.PulseAll(pageLock); }
    }

    void EndExternalWait() {
        lock (pageLock) { _queued = false; _blockedOnExternal = false; }
    }

    bool NeedsHeavyLease() { lock (pageLock) return _useHeavyGate && _tilesDone && _heavyLease is null; }
    void SetHeavyLease(IDisposable lease) {
        var disposeUnused = false;
        lock (pageLock)
            if (_ended || _closed || _heavyLease is not null) disposeUnused = true;
            else { _heavyLease = lease; _trackerLease ??= tracker?.Enter(); }
        if (disposeUnused) lease.Dispose();
    }

    void ReleaseHeavyLease(bool markEnded) {
        IDisposable? heavy, trackerLease;
        lock (pageLock) {
            if (markEnded) _ended = true;
            (heavy, _heavyLease) = (_heavyLease, null);
            (trackerLease, _trackerLease) = (_trackerLease, null);
        }
        heavy?.Dispose();
        trackerLease?.Dispose();
    }
}

internal sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable {
    int _released;
    public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
}

internal sealed class HeavyEncodeTracker {
    readonly Lock _lock = new();
    readonly List<Action> _waiters = [];
    int _active;
    public bool IsActive => Volatile.Read(ref _active) > 0;
    public IDisposable Enter() {
        lock (_lock) _active++;
        return new OnceLease(Exit);
    }

    public IDisposable RegisterIdle(Action onIdle) {
        lock (_lock) {
            if (_active == 0) { onIdle(); return Noop.Instance; }
            _waiters.Add(onIdle);
        }
        return new OnceLease(() => { lock (_lock) _waiters.Remove(onIdle); });
    }

    void Exit() {
        Action[]? callbacks = null;
        lock (_lock)
            if (--_active == 0 && _waiters.Count > 0) { callbacks = [.. _waiters]; _waiters.Clear(); }
        if (callbacks is not null) foreach (var callback in callbacks) callback();
    }

    class OnceLease(Action onDispose) : IDisposable {
        int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose(); }
    }

    class Noop : IDisposable {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }
}
