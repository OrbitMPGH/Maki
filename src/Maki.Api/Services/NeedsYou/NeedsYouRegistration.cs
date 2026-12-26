using Maki.Core.Configuration;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;

namespace Maki.Api.Services.NeedsYou;

public static class NeedsYouRegistration
{
    internal static readonly Type[] Collectors =
    [
        typeof(FailedDownloadsCollector), typeof(ImportWaitingCollector), typeof(DownloadsPausedCollector),
        typeof(DiskFullCollector), typeof(TorrentErrorCollector),
        typeof(DropFolderPendingCollector), typeof(DropFolderOfflineCollector),
        typeof(SeriesRequestCollector),
        typeof(FolderOfflineCollector), typeof(DiskLowCollector), typeof(ConnectionDownCollector), typeof(CheckFailedCollector),
        typeof(SeriesWithoutSourceCollector), typeof(SourceFailingCollector), typeof(FileProblemCollector),
        typeof(RepairReviewCollector), typeof(RepairFailedCollector),
        typeof(TrackerSignedOutCollector), typeof(TrackerWritesFailingCollector), typeof(TrackerEntryGoneCollector),
        typeof(TrackerNoMatchCollector), typeof(KavitaDownCollector),
    ];

    public static IServiceCollection AddNeedsYou(this IServiceCollection services)
    {
        foreach (var collector in Collectors)
        {
            services.AddScoped(typeof(INeedsYouCollector), collector);
        }

        // Built by hand: a public service cannot take the internal collectors in a public constructor.
        return services.AddScoped(sp => new NeedsYouService(
            sp.GetServices<INeedsYouCollector>(), sp.GetRequiredService<MakiDbContext>(), sp.GetRequiredService<ICurrentUser>(),
            sp.GetRequiredService<IUserSettings>(), sp.GetServices<IScrobbleTracker>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NeedsYouService>>()));
    }
}
