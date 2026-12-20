namespace Maki.Api.Services;

public class QuartzShutdownInterrupter(ISchedulerFactory schedulerFactory, IHostApplicationLifetime lifetime, ILogger<QuartzShutdownInterrupter> logger) : IHostedService {
    // Written by the ApplicationStopping callback, read by StopAsync. The host runs those
    // sequentially (StopApplication, then the hosted services in reverse), so there is no race.
    private Task _interrupting = Task.CompletedTask;
    public Task StartAsync(CancellationToken ct) {
        lifetime.ApplicationStopping.Register(() => _interrupting = InterruptAllAsync());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => _interrupting;
    private async Task InterruptAllAsync() {
        try {
            // CancellationToken.None throughout: this *is* the shutdown path, and cancelling the
            // cancellation would leave the jobs running — exactly the state we are here to end.
            var scheduler = await schedulerFactory.GetScheduler(CancellationToken.None);
            var running = await scheduler.GetCurrentlyExecutingJobs(CancellationToken.None);
            foreach (var job in running) {
                logger.LogInformation("Shutdown: cancelling running job {Job}", job.JobDetail.Key);
                await scheduler.Interrupt(job.JobDetail.Key, CancellationToken.None);
            }
        } catch (Exception ex) {
            // Never let this fault the shutdown path; a job that ignores its token is a slow exit,
            // an exception here would be a stuck one.
            logger.LogWarning(ex, "Failed to cancel running jobs during shutdown");
        }
    }
}
