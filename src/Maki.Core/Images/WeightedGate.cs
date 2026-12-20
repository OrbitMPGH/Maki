namespace Maki.Core.Images;

internal sealed class WeightedGate(int capacity) {
    readonly Lock _lock = new();
    readonly LinkedList<(int Weight, TaskCompletionSource Granted)> _waiters = new();
    int _available = capacity;
    public async Task WaitAsync(int weight, CancellationToken ct) {
        TaskCompletionSource granted;
        LinkedListNode<(int Weight, TaskCompletionSource Granted)> node;
        lock (_lock) {
            if (_waiters.Count == 0 && _available >= weight) { _available -= weight; return; }
            granted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            node = _waiters.AddLast((weight, granted));
        }
        await using var _ = ct.Register(() => {
            lock (_lock) {
                if (node.List is null) return;
                _waiters.Remove(node);
                Drain();
            }
            granted.TrySetCanceled(ct);
        });
        await granted.Task;
    }

    public void Resize(int delta) => Release(delta);
    public void Release(int weight) {
        lock (_lock) { _available += weight; Drain(); }
    }

    void Drain() {
        while (_waiters.First is { } first && _available >= first.Value.Weight) {
            _waiters.RemoveFirst();
            _available -= first.Value.Weight;
            first.Value.Granted.TrySetResult();
        }
    }
}
