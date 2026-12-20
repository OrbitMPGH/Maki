namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class DiscoverCacheWarmJob(
    DiscoverService discover, VectorIndexCache searchIndex, CatalogueIndexCache catalogueIndex, MangaBakaDumpOptions dumpOptions,
    EmbeddingOptions embeddingOptions, TasteVectorOptions tasteOptions, IAppSettings settings, IServiceScopeFactory scopeFactory,
    ArtifactBuildGate gate, ILogger<DiscoverCacheWarmJob> logger, FeelVectorOptions? feelOptions = null) : IJob {
    public static readonly JobKey Key = new("discover-cache-warm");
    public const string ScheduledTriggerName = "discover-cache-warm-trigger";
    internal static readonly TimeSpan RecentUse = Hours(6);
    public async Task Execute(IJobExecutionContext context) {
        try {

            using var build = await gate.EnterAsync(nameof(DiscoverCacheWarmJob), context.CancellationToken);

            foreach (var ceiling in await CeilingsInUseAsync(context.CancellationToken)) {
                await discover.GetFeedsAsync(refresh: true, ceiling, context.CancellationToken);
                await discover.GetGenreFeedsAsync(refresh: true, ceiling, context.CancellationToken);
            }

            var stamp = SourceStamp();
            var installed = context.Trigger.Key.Name != ScheduledTriggerName;
            var staleAfterRestart = !installed && context.PreviousFireTimeUtc is null
                && stamp != await settings.GetAsync(DiscoverWarmedStamp, context.CancellationToken);
            var warmCatalogue = catalogueIndex.IsLoaded || staleAfterRestart || (installed && catalogueIndex.UsedWithin(RecentUse));
            var warmSearch = searchIndex.IsLoaded || staleAfterRestart || (installed && searchIndex.UsedWithin(RecentUse));

            if (warmCatalogue) {
                searchIndex.ReleaseIfStale();
                if (!catalogueIndex.IsCurrent) build.MarkBuilt();
                await catalogueIndex.GetAsync(context.CancellationToken);
            }
            if (warmSearch) {
                if (!searchIndex.IsCurrent) build.MarkBuilt();
                await searchIndex.GetAsync(context.CancellationToken);
            }

            await settings.SetAsync(DiscoverWarmedStamp, stamp, context.CancellationToken);
        } catch (LocalCatalogueUnavailableException) {

        } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) {

        } catch (Exception ex) {
            logger.LogWarning(ex, "Discover cache warm-up failed");
            context.ReportFailure(ex);
        }
    }

    string SourceStamp() =>
        string.Join(
        '|',
        new[] { dumpOptions.DatabasePath, embeddingOptions.DurableBasePath, embeddingOptions.VectorDbPath, tasteOptions.ActivePath, feelOptions?.ActivePath }.Where(path => !Blank(path)).Select(path => new FileInfo(path!)).Select(info => info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "-"));
    async Task<IReadOnlyList<string>> CeilingsInUseAsync(CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var stored = await db.Users.Where(u => !u.Disabled && !u.PendingSetup).Select(u => u.MaxContentRating).Distinct().ToListAsync(ct);

        return stored.Select(r => ContentRating.Allowed(r)[^1]).Append(ContentRating.Default)
            .Distinct(Ord)
            .ToList();
    }
}
