namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class DiscoverCacheWarmJob(
    DiscoverService discover, VectorIndexCache searchIndex, CatalogueIndexCache catalogueIndex, MangaBakaDumpOptions dumpOptions,
    EmbeddingOptions embeddingOptions, TasteVectorOptions tasteOptions, IAppSettings settings, IServiceScopeFactory scopeFactory,
    ArtifactBuildGate gate, ILogger<DiscoverCacheWarmJob> logger, FeelVectorOptions? feelOptions = null) : IJob {
    public static readonly JobKey Key = new("discover-cache-warm");
    public const string ScheduledTriggerName = "discover-cache-warm-trigger";
    internal static readonly TimeSpan RecentUse = TimeSpan.FromHours(6);
    public async Task Execute(IJobExecutionContext context) {
        try {
            // One heavy build at a time across every job here; see ArtifactBuildGate.
            using var build = await gate.EnterAsync(nameof(DiscoverCacheWarmJob), context.CancellationToken);

            foreach (var ceiling in await CeilingsInUseAsync(context.CancellationToken)) {
                await discover.GetFeedsAsync(refresh: true, ceiling, context.CancellationToken);
                await discover.GetGenreFeedsAsync(refresh: true, ceiling, context.CancellationToken);
            }
            // Scheduled runs only refresh an index somebody already has loaded: building one for an
            // instance nobody is browsing costs ~9s of CPU and ~145 MB, only for the idle unload to
            // drop it again, and the freed memory used to stay with the process. A run triggered
            // after a dump install builds an index ahead of time only if something read it within
            // RecentUse, so the nightly install stops pushing idle instances into the used state.
            // The first scheduled run after startup builds both when their source files changed
            // since the last warm (a dump, vector database or taste file installed while the process
            // was down).
            var stamp = SourceStamp();
            var installed = context.Trigger.Key.Name != ScheduledTriggerName;
            var staleAfterRestart = !installed && context.PreviousFireTimeUtc is null
                && stamp != await settings.GetAsync(SettingKeys.DiscoverWarmedStamp, context.CancellationToken);
            var warmCatalogue = catalogueIndex.IsLoaded || staleAfterRestart || (installed && catalogueIndex.UsedWithin(RecentUse));
            var warmSearch = searchIndex.IsLoaded || staleAfterRestart || (installed && searchIndex.UsedWithin(RecentUse));
            // Warm the catalogue indexes before pinning VectorIndex so a cold catalogue build never
            // stacks on top of VectorIndex residency. Drop any stale VectorIndex first as well.
            if (warmCatalogue) {
                searchIndex.ReleaseIfStale();
                if (!catalogueIndex.IsCurrent) build.MarkBuilt();
                await catalogueIndex.GetAsync(context.CancellationToken);
            }
            if (warmSearch) {
                if (!searchIndex.IsCurrent) build.MarkBuilt();
                await searchIndex.GetAsync(context.CancellationToken);
            }
            // Saved after every successful run, not only a full one. The stamp exists to catch files that
            // changed while the process was down; one replaced while it was up (the nightly vector and
            // taste installs) is already in the process's hands, and any index built later reads it.
            // Saving only after a full warm left the stamp behind every nightly install, so the first
            // restart after each one rebuilt both indexes for nothing.
            await settings.SetAsync(SettingKeys.DiscoverWarmedStamp, stamp, context.CancellationToken);
        } catch (LocalCatalogueUnavailableException) {
            // No local MangaBaka database - nothing to warm.
        } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) {
            // Shutdown. Not a failure: the catch below would log one, and rethrowing would make
            // Quartz log a job error on every restart that happened to land mid-run.
        } catch (Exception ex) {
            logger.LogWarning(ex, "Discover cache warm-up failed");
            context.ReportFailure(ex);
        }
    }

    private string SourceStamp() =>
        string.Join(
        '|',
        new[] { dumpOptions.DatabasePath, embeddingOptions.VectorDbPath, tasteOptions.DatabasePath, feelOptions?.DatabasePath }.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => new FileInfo(path!)).Select(info => info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "-"));
    private async Task<IReadOnlyList<string>> CeilingsInUseAsync(CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var stored = await db.Users.Where(u => !u.Disabled && !u.PendingSetup).Select(u => u.MaxContentRating).Distinct().ToListAsync(ct);
        // Resolved through Allowed() so unset or unrecognised values collapse onto the same key
        // DiscoverService.Ceiling would give them, rather than warming an entry nothing looks up.
        return stored.Select(r => ContentRating.Allowed(r)[^1]).Append(ContentRating.Default)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
