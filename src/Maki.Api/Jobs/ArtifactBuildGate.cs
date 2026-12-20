namespace Maki.Api.Jobs;

public sealed class ArtifactBuildGate(ILogger<ArtifactBuildGate> logger) {
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Lock _sync = new();
    TaskCompletionSource _idle = Completed();
    int _waiting;
    int _built;
    int _collections;
    internal int Collections => Volatile.Read(ref _collections);
    public bool IsIdle {
        get {
            lock (_sync) return _idle.Task.IsCompleted;
        }
    }

    public Task WaitUntilIdleAsync(CancellationToken ct) {
        Task idle;
        lock (_sync) idle = _idle.Task;
        return idle.WaitAsync(ct);
    }

    static TaskCompletionSource Completed() {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        return done;
    }

    public async Task<BuildLease> EnterAsync(string what, CancellationToken ct) {
        if (!await _gate.WaitAsync(0, ct)) {
            Interlocked.Increment(ref _waiting);
            try {
                logger.LogDebug("{Job} is waiting for another artifact build to finish", what);
                await _gate.WaitAsync(ct);
            } finally { Interlocked.Decrement(ref _waiting); }
        }
        lock (_sync)
            if (_idle.Task.IsCompleted) _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return new BuildLease(this);
    }

    void Release() {
        if (Volatile.Read(ref _waiting) == 0 && Interlocked.Exchange(ref _built, 0) == 1) {
            NativeHeap.CollectAndTrim();
            Interlocked.Increment(ref _collections);
        }
        if (Volatile.Read(ref _waiting) == 0) lock (_sync) _idle.TrySetResult();
        _gate.Release();
    }

    public sealed class BuildLease : IDisposable {
        readonly ArtifactBuildGate _owner;
        int _released;
        internal BuildLease(ArtifactBuildGate owner) => _owner = owner;
        public void MarkBuilt() => Volatile.Write(ref _owner._built, 1);
        public void Dispose() {

            if (Interlocked.Exchange(ref _released, 1) == 0) _owner.Release();
        }
    }
}
