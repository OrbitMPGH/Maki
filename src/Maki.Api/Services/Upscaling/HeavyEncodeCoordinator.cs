using Maki.Core.Images;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The locks a streamed page's encoder takes: the upscaler's encoder slot, <see cref="ImageWorkGate"/> and, once a
/// CPU page's tiles finish, the heavy-encode gate the tiles held. Lock order: the slot first, then
/// <see cref="ImageWorkGate"/> and the heavy gate taken together without blocking. Neither of those two is held while
/// waiting on the other, and the heavy gate is never held while waiting on the slot. It shares the page's monitor, so
/// <see cref="QueuedLocked"/> changes under the lock the page's tiles wait on.
/// </summary>
internal sealed class HeavyEncodeCoordinator
{
    private readonly object _lock;
    private readonly SemaphoreSlim _encoderSlot;
    private readonly SemaphoreSlim? _heavyGate;
    private readonly HeavyEncodeTracker? _tracker;
    private readonly Func<int, CancellationToken, Task<IDisposable>> _holdGate;
    private readonly int _gateWeight;
    private readonly CancellationTokenSource _stop;

    // Touched only by the encoder thread.
    private IDisposable? _gate;
    private bool _holdsSlot;

    // Guarded by _lock.
    private bool _queued;
    private bool _blockedOnExternal;
    private bool _useHeavyGate;
    private bool _tilesDone;
    private bool _ended;
    private bool _closed;
    private IDisposable? _heavyLease;
    private IDisposable? _trackerLease;

    public HeavyEncodeCoordinator(
        object pageLock,
        SemaphoreSlim encoderSlot,
        SemaphoreSlim? heavyGate,
        HeavyEncodeTracker? tracker,
        Func<int, CancellationToken, Task<IDisposable>> holdGate,
        int gateWeight,
        CancellationTokenSource stop)
    {
        _lock = pageLock;
        _encoderSlot = encoderSlot;
        _heavyGate = heavyGate;
        _tracker = tracker;
        _holdGate = holdGate;
        _gateWeight = gateWeight;
        _stop = stop;
    }

    /// <summary>The encoder waits on an external lock, so the tiles' look-ahead bound is lifted. Read under the page's lock.</summary>
    public bool QueuedLocked => _queued;

    /// <summary>The encode ended or the page was disposed. Read under the page's lock.</summary>
    public bool EndedLocked => _ended || _closed;

    public void UseHeavyGateLocked(bool useHeavyGate) => _useHeavyGate = useHeavyGate && _heavyGate is not null;

    public void UseHeavyGate(bool useHeavyGate)
    {
        lock (_lock)
        {
            UseHeavyGateLocked(useHeavyGate);
        }
    }

    /// <summary>
    /// Marks the tiles done and, when the heavy gate is in use, takes <paramref name="lease"/> and enters the tracker.
    /// Returns false when the lease was not taken. Called under the page's lock.
    /// </summary>
    public bool TilesDoneLocked(IDisposable? lease)
    {
        _tilesDone = true;
        if (!_useHeavyGate)
        {
            return false;
        }

        _heavyLease = lease;
        _trackerLease ??= _tracker?.Enter();
        return true;
    }

    /// <summary>
    /// Marks the tiles done and hands their heavy-gate lease to the encoder. The lease is released at once when the
    /// encoder waits on an external lock, already holds one, or has ended.
    /// </summary>
    public void TransferHeavyGate(IDisposable? lease)
    {
        var disposeUnused = false;
        lock (_lock)
        {
            _tilesDone = true;
            if (!_useHeavyGate || _blockedOnExternal || _ended || _closed || _heavyLease is not null)
            {
                disposeUnused = lease is not null;
            }
            else
            {
                _heavyLease = lease;
                _trackerLease ??= _tracker?.Enter();
            }
        }

        if (disposeUnused)
        {
            lease?.Dispose();
        }
    }

    /// <summary>Takes the slot, then the gate and, when needed, the heavy gate, in the order above. Encoder thread only.</summary>
    public void Acquire()
    {
        try
        {
            AcquireSlotGateAndHeavy();
        }
        finally
        {
            EndExternalWait();
        }
    }

    public void ReleaseGate()
    {
        _gate?.Dispose();
        _gate = null;
    }

    /// <summary>Releases everything the encoder holds once the encode has ended. Encoder thread only.</summary>
    public void End()
    {
        ReleaseGate();
        ReleaseHeavyLease(markEnded: true);
        if (_holdsSlot)
        {
            _encoderSlot.Release();
            _holdsSlot = false;
        }
    }

    /// <summary>
    /// Runs <paramref name="freeLocked"/> under the page's lock the first time only and drops any lease the encoder
    /// still holds. Returns false when the page was already closed.
    /// </summary>
    public bool Close(Action freeLocked)
    {
        IDisposable? heavy;
        IDisposable? tracker;
        lock (_lock)
        {
            if (_closed)
            {
                return false;
            }

            _closed = true;
            heavy = _heavyLease;
            _heavyLease = null;
            tracker = _trackerLease;
            _trackerLease = null;
            freeLocked();
        }

        heavy?.Dispose();
        tracker?.Dispose();
        return true;
    }

    private void AcquireSlotGateAndHeavy()
    {
        if (!_holdsSlot)
        {
            if (!_encoderSlot.Wait(0))
            {
                BeginExternalWait();
                ReleaseHeavyLease(markEnded: false);
                _encoderSlot.Wait(_stop.Token);
            }

            _holdsSlot = true;
        }

        EndExternalWait();
        while (true)
        {
            if (NeedsHeavyLease())
            {
                if (!_heavyGate!.Wait(0))
                {
                    BeginExternalWait();
                    _heavyGate.Wait(_stop.Token);
                    EndExternalWait();
                }

                SetHeavyLease(new SemaphoreLease(_heavyGate));
            }

            var gate = _holdGate(_gateWeight, _stop.Token);
            if (gate.IsCompleted)
            {
                _gate = gate.GetAwaiter().GetResult();
                if (!NeedsHeavyLease())
                {
                    return;
                }

                if (_heavyGate!.Wait(0))
                {
                    SetHeavyLease(new SemaphoreLease(_heavyGate));
                    return;
                }

                ReleaseGate();
                continue;
            }

            BeginExternalWait();
            ReleaseHeavyLease(markEnded: false);
            _gate = gate.GetAwaiter().GetResult();
            EndExternalWait();

            if (!NeedsHeavyLease())
            {
                return;
            }

            if (_heavyGate!.Wait(0))
            {
                SetHeavyLease(new SemaphoreLease(_heavyGate));
                return;
            }

            ReleaseGate();
        }
    }

    /// <summary>The encoder waits on an external lock, so tiles neither wait on it nor transfer a lease onto it.</summary>
    private void BeginExternalWait()
    {
        lock (_lock)
        {
            _queued = true;
            _blockedOnExternal = true;
            Monitor.PulseAll(_lock);
        }
    }

    private void EndExternalWait()
    {
        lock (_lock)
        {
            _queued = false;
            _blockedOnExternal = false;
        }
    }

    private bool NeedsHeavyLease()
    {
        lock (_lock)
        {
            return _useHeavyGate && _tilesDone && _heavyLease is null;
        }
    }

    private void SetHeavyLease(IDisposable lease)
    {
        var disposeUnused = false;
        lock (_lock)
        {
            if (_ended || _closed || _heavyLease is not null)
            {
                disposeUnused = true;
            }
            else
            {
                _heavyLease = lease;
                _trackerLease ??= _tracker?.Enter();
            }
        }

        if (disposeUnused)
        {
            lease.Dispose();
        }
    }

    private void ReleaseHeavyLease(bool markEnded)
    {
        IDisposable? heavy;
        IDisposable? tracker;
        lock (_lock)
        {
            if (markEnded)
            {
                _ended = true;
            }

            heavy = _heavyLease;
            _heavyLease = null;
            tracker = _trackerLease;
            _trackerLease = null;
        }

        heavy?.Dispose();
        tracker?.Dispose();
    }
}

/// <summary>One <see cref="SemaphoreSlim.Release()"/>, however often it is disposed.</summary>
internal sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
{
    private int _released;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            gate.Release();
        }
    }
}

/// <summary>
/// Active heavy CPU encodes (libjxl and large WebP), so light models such as Maki 2x cap overlapping tile workers
/// while one runs and widen as soon as it finishes.
/// </summary>
internal sealed class HeavyEncodeTracker
{
    private readonly Lock _lock = new();
    private readonly List<Action> _waiters = [];
    private int _active;

    public bool IsActive => Volatile.Read(ref _active) > 0;

    public IDisposable Enter()
    {
        lock (_lock)
        {
            _active++;
        }

        return new Lease(this);
    }

    public IDisposable RegisterIdle(Action onIdle)
    {
        lock (_lock)
        {
            if (_active == 0)
            {
                onIdle();
                return Noop.Instance;
            }

            _waiters.Add(onIdle);
        }

        return new Registration(this, onIdle);
    }

    private void Exit()
    {
        Action[]? callbacks = null;
        lock (_lock)
        {
            if (--_active == 0 && _waiters.Count > 0)
            {
                callbacks = [.. _waiters];
                _waiters.Clear();
            }
        }

        if (callbacks is not null)
        {
            foreach (var callback in callbacks)
            {
                callback();
            }
        }
    }

    private void Unregister(Action onIdle)
    {
        lock (_lock)
        {
            _waiters.Remove(onIdle);
        }
    }

    private sealed class Lease(HeavyEncodeTracker owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Exit();
            }
        }
    }

    private sealed class Registration(HeavyEncodeTracker owner, Action callback) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unregister(callback);
            }
        }
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();

        public void Dispose()
        {
        }
    }
}
