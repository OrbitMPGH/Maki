namespace Maki.Api.Services;

public sealed class OpdsProgressWriter(IServiceScopeFactory scopes, ILogger<OpdsProgressWriter> logger)
    : BackgroundService {
    readonly record struct Key(int UserId, int ChapterId);
    class Pending {
        public int Page { get; set; }
        public bool AllRootFolders { get; set; }
        public int? EarlierPage { get; set; }
        public bool LastPageAfterEarlierFetch { get; set; }
    }

    readonly object _lock = new();
    readonly Dictionary<Key, Pending> _pending = [];
    readonly Channel<Key> _ready = Channel.CreateUnbounded<Key>(new UnboundedChannelOptions { SingleReader = true });
    public void Enqueue(int userId, bool allRootFolders, int chapterId, int page, int pageCount) {
        var key = new Key(userId, chapterId);
        var lastPage = page >= pageCount - 1;
        lock (_lock) {
            if (_pending.TryGetValue(key, out var pending)) {

                pending.LastPageAfterEarlierFetch |= lastPage && (pending.EarlierPage is not null || pageCount == 1);
                if (!lastPage) pending.EarlierPage = Max(pending.EarlierPage ?? 0, page);
                pending.Page = Max(pending.Page, page);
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

                await WriteAsync(key, CancellationToken.None);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }

        await FlushAsync(CancellationToken.None);
    }

    async Task WriteAsync(Key key, CancellationToken ct) {
        Pending? pending;
        lock (_lock)
            if (!_pending.Remove(key, out pending)) return;
        try {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<DataScope>().SetUser(key.UserId, pending.AllRootFolders);
            var reader = scope.ServiceProvider.GetRequiredService<ReaderService>();
            var slice = await reader.SliceAsync(key.ChapterId, ct);
            if (slice is null) return;

            var existing = await reader.ProgressAsync(key.ChapterId, ct);
            var completed = OpdsProgressPolicy.CompletionFor(
                existing is { Watched: false, UnreadAt: null } || pending.LastPageAfterEarlierFetch, pending.Page, slice.PageCount);

            var page = pending.Page;
            if (completed == false && slice.PageCount > 1) {
                if (pending.EarlierPage is not { } earlier) return;
                page = earlier;
                completed = null;
            }

            await reader.SaveProgressAsync(slice, page, completed, ReaderService.TimeReport.None, ct);
        } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "OPDS progress write failed for chapter {ChapterId} page {Page}", key.ChapterId, pending.Page);
        }
    }
}
