namespace Maki.Core;

public sealed class SharedBuild<T> where T : class {
    private Task<T?>? _running;
    public bool IsRunning => Volatile.Read(ref _running) is not null;
    public Task<T?> Join(Func<T?> build) => Join(build, out _);
    public Task<T?> Join(Func<T?> build, out bool started) {
        if (Volatile.Read(ref _running) is { } running) {
            started = false;
            return running;
        }
        started = true;
        var done = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _running, done.Task);
        _ = Task.Run(() => {
            try {
                var result = build();
                Interlocked.CompareExchange(ref _running, null, done.Task);
                done.SetResult(result);
            } catch (Exception ex) {
                Interlocked.CompareExchange(ref _running, null, done.Task);
                done.SetException(ex);
            }
        });
        return done.Task;
    }

    public async Task DrainAsync() {
        if (Volatile.Read(ref _running) is not { } running) return;
        try { await running.ConfigureAwait(false); } catch (Exception) {
            // The build's own callers see its failure; a swap only needs it to have stopped reading.
        }
    }
}
