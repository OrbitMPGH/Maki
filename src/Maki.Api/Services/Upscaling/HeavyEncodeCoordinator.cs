namespace Maki.Api.Services.Upscaling;

// Coordinates encoderSlot -> (ImageWorkGate + heavyGate without circular hold), sharing the page's monitor.
internal sealed class HeavyEncodeCoordinator(
    object pageLock,
    SemaphoreSlim encoderSlot,
    SemaphoreSlim? heavyGate,
    HeavyEncodeTracker? tracker,
    Func<int, CancellationToken, Task<IDisposable>> holdGate,
    int gateWeight,
    CancellationTokenSource stop)
{
    // Encoder thread only.
    private IDisposable? _gate;
    private bool _holdsSlot;

    // Guarded by pageLock.
    private bool _queued;
    private bool _blockedOnExternal;
    private bool _useHeavyGate;
    private bool _tilesDone;
    private bool _ended;
    private bool _closed;
    private IDisposable? _heavyLease;
    private IDisposable? _trackerLease;

    public bool QueuedLocked => _queued;
    public bool EndedLocked => _ended || _closed;

    public void UseHeavyGateLocked(bool useHeavyGate) => _useHeavyGate = useHeavyGate && heavyGate is not null;
    public void UseHeavyGate(bool useHeavyGate) { lock (pageLock) UseHeavyGateLocked(useHeavyGate); }

    public bool TilesDoneLocked(IDisposable? lease)
    {
        _tilesDone = true;
        if (!_useHeavyGate) return false;
        _heavyLease = lease;
        _trackerLease ??= tracker?.Enter();
        return true;
    }

    public void TransferHeavyGate(IDisposable? lease)
    {
        var disposeUnused = false;
        lock (pageLock)
        {
            _tilesDone = true;
            if (!_useHeavyGate || _blockedOnExternal || _ended || _closed || _heavyLease is not null)
                disposeUnused = lease is not null;
            else
            {
                _heavyLease = lease;
                _trackerLease ??= tracker?.Enter();
            }
        }
        if (disposeUnused) lease?.Dispose();
    }

    public void Acquire()
    {
        try { AcquireSlotGateAndHeavy(); }
        finally { EndExternalWait(); }
    }

    public void ReleaseGate() { _gate?.Dispose(); _gate = null; }

    public void End()
    {
        ReleaseGate();
        ReleaseHeavyLease(markEnded: true);
        if (_holdsSlot) { encoderSlot.Release(); _holdsSlot = false; }
    }

    public bool Close(Action freeLocked)
    {
        IDisposable? heavy, trackerLease;
        lock (pageLock)
        {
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

    private void AcquireSlotGateAndHeavy()
    {
        if (!_holdsSlot)
        {
            if (!encoderSlot.Wait(0))
            {
                BeginExternalWait();
                ReleaseHeavyLease(markEnded: false);
                encoderSlot.Wait(stop.Token);
            }
            _holdsSlot = true;
        }

        EndExternalWait();
        while (true)
        {
            if (NeedsHeavyLease())
            {
                if (!heavyGate!.Wait(0))
                {
                    BeginExternalWait();
                    heavyGate.Wait(stop.Token);
                    EndExternalWait();
                }
                SetHeavyLease(new SemaphoreLease(heavyGate));
            }

            var gate = holdGate(gateWeight, stop.Token);
            var waited = !gate.IsCompleted;
            if (waited)
            {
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

    private void BeginExternalWait()
    {
        lock (pageLock) { _queued = true; _blockedOnExternal = true; Monitor.PulseAll(pageLock); }
    }

    private void EndExternalWait()
    {
        lock (pageLock) { _queued = false; _blockedOnExternal = false; }
    }

    private bool NeedsHeavyLease() { lock (pageLock) return _useHeavyGate && _tilesDone && _heavyLease is null; }

    private void SetHeavyLease(IDisposable lease)
    {
        var disposeUnused = false;
        lock (pageLock)
        {
            if (_ended || _closed || _heavyLease is not null) disposeUnused = true;
            else { _heavyLease = lease; _trackerLease ??= tracker?.Enter(); }
        }
        if (disposeUnused) lease.Dispose();
    }

    private void ReleaseHeavyLease(bool markEnded)
    {
        IDisposable? heavy, trackerLease;
        lock (pageLock)
        {
            if (markEnded) _ended = true;
            (heavy, _heavyLease) = (_heavyLease, null);
            (trackerLease, _trackerLease) = (_trackerLease, null);
        }
        heavy?.Dispose();
        trackerLease?.Dispose();
    }
}

internal sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
{
    private int _released;
    public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
}

internal sealed class HeavyEncodeTracker
{
    private readonly Lock _lock = new();
    private readonly List<Action> _waiters = [];
    private int _active;

    public bool IsActive => Volatile.Read(ref _active) > 0;

    public IDisposable Enter()
    {
        lock (_lock) _active++;
        return new OnceLease(Exit);
    }

    public IDisposable RegisterIdle(Action onIdle)
    {
        lock (_lock)
        {
            if (_active == 0) { onIdle(); return Noop.Instance; }
            _waiters.Add(onIdle);
        }
        return new OnceLease(() => { lock (_lock) _waiters.Remove(onIdle); });
    }

    private void Exit()
    {
        Action[]? callbacks = null;
        lock (_lock)
        {
            if (--_active == 0 && _waiters.Count > 0) { callbacks = [.. _waiters]; _waiters.Clear(); }
        }
        if (callbacks is not null)
            foreach (var callback in callbacks) callback();
    }

    private sealed class OnceLease(Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose(); }
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }
}
