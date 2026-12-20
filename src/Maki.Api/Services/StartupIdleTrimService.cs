namespace Maki.Api.Services;

public sealed class StartupIdleTrimService(
    IHostApplicationLifetime lifetime, AppIdleActivity activity, BackgroundWorkProbe background,
    ILogger<StartupIdleTrimService> logger) : IHostedService, IDisposable {
    public const string DisableVariable = "MAKI_POST_STARTUP_TRIM";
    internal static readonly TimeSpan QuietDelay = TimeSpan.FromSeconds(3);
    private CancellationTokenSource? _cts;
    private CancellationTokenRegistration _startedRegistration;
    private Task? _task;
    public Task StartAsync(CancellationToken cancellationToken) {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable(DisableVariable) == "0"
            || ArtifactIdleUnloadJob.Resolve(Environment.GetEnvironmentVariable(ArtifactIdleUnloadJob.IdleMinutesVariable)) <= 0
            || ArtifactIdleUnloadJob.ResolveCore(Environment.GetEnvironmentVariable(ArtifactIdleUnloadJob.CoreIdleMinutesVariable)) <= 0)
            return Task.CompletedTask;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        _startedRegistration = lifetime.ApplicationStarted.Register(() => {
            var token = _cts.Token;
            if (!token.IsCancellationRequested) _task = RunAsync(token);
        });
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        _startedRegistration.Dispose();
        if (_cts is not null) await _cts.CancelAsync();
        if (_task is not null) try { await _task.WaitAsync(cancellationToken); } catch (OperationCanceledException) { }
    }

    public void Dispose() {
        _startedRegistration.Dispose();
        _cts?.Dispose();
    }

    private async Task RunAsync(CancellationToken ct) {
        try {
            await Task.Delay(QuietDelay, ct);
            if (ct.IsCancellationRequested || activity.HasPendingCleanup || activity.HasInFlightRequests || background.IsBusy)
                return;
            SqlitePragmaInterceptor.ClearIdlePools();
            if (ct.IsCancellationRequested || activity.HasPendingCleanup || activity.HasInFlightRequests || background.IsBusy)
                return;
            NativeHeap.CollectFullyAndTrim();
            logger.LogDebug("Completed post-startup quiet memory cleanup");
        } catch (OperationCanceledException) { } catch (Exception ex) { logger.LogDebug(ex, "Post-startup quiet memory cleanup failed"); }
    }
}
