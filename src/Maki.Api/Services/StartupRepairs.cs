using System.Data;
using Maki.Api.Auth;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maki.Api.Services;

/// <summary>
/// Loads all one-time startup repair and backfill <c>AppConfig</c> markers in a single query so
/// warm starts skip resolving and querying services whose markers are already recorded.
/// </summary>
internal static class StartupRepairs
{
    public static readonly string[] AllMarkerKeys =
    [
        StatsBackfillService.MarkerKey,
        UpgradeProfileSeeder.MarkerKey,
        UpgradeProfileSeeder.AnySourceMarkerKey,
        UpgradeProfileSeeder.ShortDescriptionsMarkerKey,
        SourceQualitySeeder.MarkerKey,
        ReadingSessionBackfillService.MarkerKey,
        ReadingSessionBackfillService.AttributionMarkerKey,
        SeriesCompletionBackfillService.MarkerKey,
        SeriesIdentityRepairService.MarkerKey,
        SeriesIdentityRepairService.KeyRepairMarkerKey,
        ImportPathRepairService.MarkerKey,
        OidcLoginIssuerRepairService.MarkerKey,
        ChapterFileDuplicateRepairService.MarkerKey,
        BaoziChapterRenumberRepairService.MarkerKey,
        TapasChapterRenumberRepairService.MarkerKey,
    ];

    private static readonly string[] MarkerParameterNames =
        Enumerable.Range(0, AllMarkerKeys.Length).Select(i => $"$p{i}").ToArray();

    private static readonly string PresentMarkersSql =
        $"SELECT \"Key\" FROM \"AppConfig\" WHERE \"Key\" IN ({string.Join(",", MarkerParameterNames)})";

    /// <summary>
    /// Reads all startup repair marker keys in one parameterized SQL query directly on the
    /// DbContext's connection, avoiding 15 separate EF Core LINQ compilations and query-cache
    /// entries that are never used again after boot.
    /// </summary>
    public static async Task<HashSet<string>> LoadPresentMarkersAsync(MakiDbContext db, CancellationToken ct)
    {
        var present = new HashSet<string>(AllMarkerKeys.Length, StringComparer.Ordinal);
        var conn = db.Database.GetDbConnection();
        var opened = conn.State != ConnectionState.Open;
        if (opened)
        {
            await db.Database.OpenConnectionAsync(ct);
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = PresentMarkersSql;
            for (var i = 0; i < AllMarkerKeys.Length; i++)
            {
                var param = cmd.CreateParameter();
                param.ParameterName = MarkerParameterNames[i];
                param.Value = AllMarkerKeys[i];
                cmd.Parameters.Add(param);
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                present.Add(reader.GetString(0));
            }
        }
        finally
        {
            if (opened)
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        return present;
    }

    /// <summary>
    /// Runs the pre-cover-repoint backfills and repairs whose markers are absent, in their required order.
    /// </summary>
    public static async Task RunBeforeCoverRepointAsync(
        IServiceProvider services, IReadOnlySet<string> presentMarkers, CancellationToken ct)
    {
        if (!presentMarkers.Contains(StatsBackfillService.MarkerKey))
        {
            await services.GetRequiredService<StatsBackfillService>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(UpgradeProfileSeeder.MarkerKey)
            || !presentMarkers.Contains(UpgradeProfileSeeder.AnySourceMarkerKey)
            || !presentMarkers.Contains(UpgradeProfileSeeder.ShortDescriptionsMarkerKey))
        {
            await services.GetRequiredService<UpgradeProfileSeeder>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(SourceQualitySeeder.MarkerKey))
        {
            await services.GetRequiredService<SourceQualitySeeder>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(ReadingSessionBackfillService.MarkerKey)
            || !presentMarkers.Contains(ReadingSessionBackfillService.AttributionMarkerKey))
        {
            await services.GetRequiredService<ReadingSessionBackfillService>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(SeriesCompletionBackfillService.MarkerKey))
        {
            await services.GetRequiredService<SeriesCompletionBackfillService>().RunOnceAsync(ct);
        }

        // After the backfill, so rows it just seeded are already keyed and this pass has nothing
        // left to do for them.
        if (!presentMarkers.Contains(SeriesIdentityRepairService.MarkerKey)
            || !presentMarkers.Contains(SeriesIdentityRepairService.KeyRepairMarkerKey))
        {
            await services.GetRequiredService<SeriesIdentityRepairService>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(ImportPathRepairService.MarkerKey))
        {
            await services.GetRequiredService<ImportPathRepairService>().RunOnceAsync(ct);
        }
    }

    /// <summary>
    /// Runs the post-shortlist-rekey repairs whose markers are absent, before Kestrel and Quartz start.
    /// </summary>
    public static async Task RunAfterShortlistRekeyAsync(
        IServiceProvider services, IReadOnlySet<string> presentMarkers, CancellationToken ct)
    {
        if (!presentMarkers.Contains(OidcLoginIssuerRepairService.MarkerKey))
        {
            await services.GetRequiredService<OidcLoginIssuerRepairService>().RunAfterMarkerCheckAsync(ct);
        }

        if (!presentMarkers.Contains(ChapterFileDuplicateRepairService.MarkerKey))
        {
            await services.GetRequiredService<ChapterFileDuplicateRepairService>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(BaoziChapterRenumberRepairService.MarkerKey))
        {
            await services.GetRequiredService<BaoziChapterRenumberRepairService>().RunOnceAsync(ct);
        }

        if (!presentMarkers.Contains(TapasChapterRenumberRepairService.MarkerKey))
        {
            await services.GetRequiredService<TapasChapterRenumberRepairService>().RunOnceAsync(ct);
        }
    }
}
