namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class EmbeddingIndexJob(SeriesEmbeddingIndexer indexer, VectorIndexCache searchIndex, IAppSettings settings, ILogger<EmbeddingIndexJob> logger) : IJob {
    public static readonly JobKey Key = new("embedding-index");
    public const string ManualTriggerKey = "manual";
    public async Task Execute(IJobExecutionContext context) {

        if (!(context.MergedJobDataMap.TryGetBooleanValue(ManualTriggerKey, out var manual) && manual)) {
            logger.LogDebug("Skipping embedding index pass; it only runs when started from settings.");
            return;
        }
        if (EmbeddingModelProfile.IsOff(await settings.GetAsync(RecommendationsEmbeddingModel, context.CancellationToken))) {
            logger.LogDebug("Skipping embedding index pass; embeddings are turned off.");
            return;
        }
        try { await indexer.RunAsync(ct: context.CancellationToken); } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) {

        } catch (Exception ex) {
            logger.LogWarning(ex, "Embedding index pass failed");
            context.ReportFailure(ex);
        } finally {

            searchIndex.Invalidate();
        }
    }
}
