namespace Maki.Api.Services;

public class AchievementEvaluationQueue(IServiceScopeFactory scopes, ILogger<AchievementEvaluationQueue> logger)
    : BackgroundService {
    readonly object _lock = new();
    readonly HashSet<int> _pending = [];
    readonly Channel<int> _ready = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
    internal int Pending { get { lock (_lock) return _pending.Count; } }
    public virtual void Enqueue(int userId) {
        lock (_lock) if (!_pending.Add(userId)) return;
        _ready.Writer.TryWrite(userId);
    }

    internal async Task FlushAsync(CancellationToken ct) {
        while (_ready.Reader.TryRead(out var userId)) await EvaluateAsync(userId, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await foreach (var userId in _ready.Reader.ReadAllAsync(stoppingToken))
                await EvaluateAsync(userId, stoppingToken);
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    async Task EvaluateAsync(int userId, CancellationToken ct) {
        lock (_lock) _pending.Remove(userId);
        try { await EvaluateUserAsync(userId, ct); } catch (Exception e) when (!ct.IsCancellationRequested) {
            logger.LogWarning(e, "Achievement evaluation failed for user {UserId}", userId);
        }
    }

    protected virtual async Task EvaluateUserAsync(int userId, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<UserMetricsService>().Invalidate(userId);
        await scope.ServiceProvider.GetRequiredService<AchievementService>().EvaluateAsync(userId, ct);
    }
}
