namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class EmbedderIdleUnloadJob(TextEmbedder embedder) : IJob {
    public static readonly JobKey Key = new("embedder-idle-unload");
    public const string IdleMinutesVariable = "MAKI_EMBED_IDLE_MINUTES";
    const int DefaultIdleMinutes = 1;
    public Task Execute(IJobExecutionContext context) {
        var minutes = Resolve(Environment.GetEnvironmentVariable(IdleMinutesVariable));
        if (minutes > 0 && embedder.ReleaseIfIdle(Mins(minutes))) {

            NativeHeap.CollectAndTrim();
        }
        return Task.CompletedTask;
    }

    internal static int Resolve(string? value) => IdleWindow.Resolve(value, DefaultIdleMinutes);
}
