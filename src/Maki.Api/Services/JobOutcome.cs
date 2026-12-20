namespace Maki.Api.Services;

public sealed record JobFailure(string Message);

public static class JobOutcome {
    public static void ReportFailure(this IJobExecutionContext context, Exception ex) =>
        context.Result = new JobFailure(ex.Message);
    // Fire instance ids an admin stopped from the Health page, until the listener sees the run end.
    private static readonly ConcurrentDictionary<string, byte> Stopped = new();
    public static bool WasInterrupted(IJobExecutionContext context) => context.CancellationToken.IsCancellationRequested;
    public static void MarkStopped(string fireInstanceId) => Stopped[fireInstanceId] = 0;
    public static void Unmark(string fireInstanceId) => Stopped.TryRemove(fireInstanceId, out _);
    public static bool StoppedByAdmin(IJobExecutionContext context) =>
        context.CancellationToken.IsCancellationRequested && Stopped.ContainsKey(context.FireInstanceId);
    public static void Forget(IJobExecutionContext context) => Stopped.TryRemove(context.FireInstanceId, out _);
    public static bool Failed(IJobExecutionContext context, JobExecutionException? jobException) =>
        jobException != null || context.Result is JobFailure;
}
