namespace Maki.Api.Services;

public class QuartzShutdownInterrupter(ISchedulerFactory schedulerFactory, IHostApplicationLifetime lifetime, ILogger<QuartzShutdownInterrupter> logger) : IHostedService {

    Task _interrupting = Task.CompletedTask;
    public Task StartAsync(CancellationToken ct) {
        lifetime.ApplicationStopping.Register(() => _interrupting = InterruptAllAsync());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => _interrupting;
    async Task InterruptAllAsync() {
        try {

            var scheduler = await schedulerFactory.GetScheduler(CancellationToken.None);
            var running = await scheduler.GetCurrentlyExecutingJobs(CancellationToken.None);
            foreach (var job in running) {
                logger.LogInformation("Shutdown: cancelling running job {Job}", job.JobDetail.Key);
                await scheduler.Interrupt(job.JobDetail.Key, CancellationToken.None);
            }
        } catch (Exception ex) {

            logger.LogWarning(ex, "Failed to cancel running jobs during shutdown");
        }
    }
}
