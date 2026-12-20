namespace Maki.Api.Services;

public sealed class OpdsProgressWriter(IServiceScopeFactory scopes, ILogger<OpdsProgressWriter> logger)
    : BackgroundService {
    private readonly record struct Key(int UserId, int ChapterId);
    private sealed class Pending {
        public int Page { get; set; }
        public bool AllRootFolders { get; set; }
        public int? EarlierPage { get; set; }
        public bool LastPageAfterEarlierFetch { get; set; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<Key, Pending> _pending = [];
    private readonly Channel<Key> _ready = Channel.CreateUnbounded<Key>(new UnboundedChannelOptions { SingleReader = true });
    public void Enqueue(int userId, bool allRootFolders, int chapterId, int page, int pageCount) {
        var key = new Key(userId, chapterId);
        var lastPage = page >= pageCount - 1;
        lock (_lock) {
            if (_pending.TryGetValue(key, out var pending)) {
                // Only a fetch that wrote a row makes the next one count: an earlier page does, a
                // last page does only in a one-page chapter.
                pending.LastPageAfterEarlierFetch |= lastPage && (pending.EarlierPage is not null || pageCount == 1);
                if (!lastPage) pending.EarlierPage = Math.Max(pending.EarlierPage ?? 0, page);
                pending.Page = Math.Max(pending.Page, page);
                pending.AllRootFolders = allRootFolders;
                return;
            }
            _pending[key] = new Pending { Page = page, AllRootFolders = allRootFolders, EarlierPage = lastPage ? null : page };
        }
        _ready.Writer.TryWrite(key);
    }

    internal async Task FlushAsync(CancellationToken ct) {
        while (_ready.Reader.TryRead(out var key)) await WriteAsync(key, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await foreach (var key in _ready.Reader.ReadAllAsync(stoppingToken)) {
                // Not stoppingToken: the entry is already out of the pending map, so a save cancelled
                // at shutdown would be lost rather than picked up by the flush below.
                await WriteAsync(key, CancellationToken.None);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        // Whatever arrived during shutdown is still somebody's reading.
        await FlushAsync(CancellationToken.None);
    }

    private async Task WriteAsync(Key key, CancellationToken ct) {
        Pending? pending;
        lock (_lock)
            if (!_pending.Remove(key, out pending)) return;
        try {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<DataScope>().SetUser(key.UserId, pending.AllRootFolders);
            var reader = scope.ServiceProvider.GetRequiredService<ReaderService>();
            var slice = await reader.SliceAsync(key.ChapterId, ct);
            if (slice is null) return;
            // A row a mark-unread left behind is not an earlier fetch, so a last-page prefetch after it
            // must not complete the chapter again.
            var existing = await reader.ProgressAsync(key.ChapterId, ct);
            var completed = OpdsProgressPolicy.CompletionFor(
                existing is { Watched: false, UnreadAt: null } || pending.LastPageAfterEarlierFetch, pending.Page, slice.PageCount);
            // A lone last-page prefetch writes nothing: a row would make the next prefetch complete
            // the chapter, and would resume Continue at the last page. A one-page chapter still gets
            // its row, since its first page is also its last and the next fetch has to be able to
            // finish it. An earlier page folded in after the prefetch is still saved on its own.
            var page = pending.Page;
            if (completed == false && slice.PageCount > 1) {
                if (pending.EarlierPage is not { } earlier) return;
                page = earlier;
                completed = null;
            }
            // No reading time: a page fetch says a page was asked for, not that anybody was
            // looking at it, and readers that prefetch would bill a whole chapter in one burst.
            await reader.SaveProgressAsync(slice, page, completed, ReaderService.TimeReport.None, ct);
        } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "OPDS progress write failed for chapter {ChapterId} page {Page}", key.ChapterId, pending.Page);
        }
    }
}
