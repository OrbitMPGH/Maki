namespace Maki.Api.Services;

public enum SourceMatchLane { Interactive, Background }
public class SourceMatchQueue {
    readonly Channel<int> interactive = Channel.CreateUnbounded<int>();
    readonly Channel<int> background = Channel.CreateUnbounded<int>();
    readonly Channel<int> link = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });

    readonly ConcurrentDictionary<int, Task> matching = new();
    public ChannelReader<int> LinkReader => link.Reader;
    internal bool TryBeginMatch(int seriesId, Task run) => matching.TryAdd(seriesId, run);
    internal void EndMatch(int seriesId) => matching.TryRemove(seriesId, out _);
    public int Matching => matching.Count;
    public Task MatchInProgress(int seriesId) => matching.TryGetValue(seriesId, out var run) ? run : Task.CompletedTask;

    readonly ConcurrentDictionary<int, byte> queuedInBackground = new();
    public void Enqueue(int seriesId, SourceMatchLane lane = SourceMatchLane.Interactive) {
        if (lane == SourceMatchLane.Interactive) {
            queuedInBackground.TryRemove(seriesId, out _);
            interactive.Writer.TryWrite(seriesId);
        } else {
            queuedInBackground[seriesId] = 0;
            background.Writer.TryWrite(seriesId);
        }
    }

    internal bool TakeQueuedInBackground(int seriesId) => queuedInBackground.TryRemove(seriesId, out _);
    public void EnqueueLink(int seriesId) => link.Writer.TryWrite(seriesId);
    internal bool TryReadMatch(out int seriesId) =>
        interactive.Reader.TryRead(out seriesId) || background.Reader.TryRead(out seriesId);
    public async ValueTask<int> ReadMatchAsync(CancellationToken ct) {
        while (true) {
            if (TryReadMatch(out var id)) return id;
            await Task.WhenAny(interactive.Reader.WaitToReadAsync(ct).AsTask(), background.Reader.WaitToReadAsync(ct).AsTask());
            ct.ThrowIfCancellationRequested();
        }
    }
}
