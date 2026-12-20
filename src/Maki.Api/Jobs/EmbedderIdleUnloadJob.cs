namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class EmbedderIdleUnloadJob(TextEmbedder embedder) : IJob {
    public static readonly JobKey Key = new("embedder-idle-unload");
    public const string IdleMinutesVariable = "MAKI_EMBED_IDLE_MINUTES";
    private const int DefaultIdleMinutes = 1;
    public Task Execute(IJobExecutionContext context) {
        var minutes = Resolve(Environment.GetEnvironmentVariable(IdleMinutesVariable));
        if (minutes > 0 && embedder.ReleaseIfIdle(TimeSpan.FromMinutes(minutes))) {
            // The session going means the typed searches or the indexing pass that used it have
            // stopped, so the heap their tensors churned is collected now. The artifact unload does
            // the same, but nothing else would after an indexing pass, or with artifact unloading off.
            NativeHeap.CollectAndTrim();
        }
        return Task.CompletedTask;
    }

    internal static int Resolve(string? value) => IdleWindow.Resolve(value, DefaultIdleMinutes);
}
