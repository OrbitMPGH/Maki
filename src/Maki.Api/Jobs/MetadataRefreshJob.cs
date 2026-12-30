using System.Data;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Metadata;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Daily metadata re-sync: status changes (Ongoing → Completed) matter for the
/// ComicInfo Count field, and overview/genres drift over time.
/// <para>
/// Series are refreshed <see cref="ChunkSize"/> at a time, each chunk loaded, applied and saved in one
/// scope and one transaction: a save per series cost a transaction each over a library of thousands. A
/// restart part way through keeps the chunks it finished. A chunk whose save fails (a row edited or
/// deleted meanwhile) is done again one series at a time, so that costs the one series rather than the pass.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public class MetadataRefreshJob(
    IServiceScopeFactory scopeFactory,
    ILogger<MetadataRefreshJob> logger) : IJob
{
    /// <summary>Series refreshed and saved together.</summary>
    internal const int ChunkSize = 50;

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;

        List<int> staleIds;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var cutoff = DateTime.UtcNow.AddHours(-20);
            staleIds = await db.Series
                .Where(s => s.MangaBakaId != null &&
                            (s.LastMetadataRefresh == null || s.LastMetadataRefresh < cutoff))
                .Select(s => s.Id)
                .ToListAsync(ct);
        }

        var done = 0;
        foreach (var chunk in staleIds.Chunk(ChunkSize))
        {
            if (ct.IsCancellationRequested)
            {
                logger.LogInformation("Metadata refresh cancelled after {Done} of {Total} series", done, staleIds.Count);
                return;
            }

            try
            {
                done += await RefreshChunkAsync(chunk, ct);
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Shutdown, not a bad series. Without this the catch below reads it as a failure
                // and carries straight on to the next one, so cancelling never ends the pass.
                logger.LogInformation("Metadata refresh cancelled after {Done} of {Total} series", done, staleIds.Count);
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Metadata refresh of {Count} series failed together; retrying one at a time", chunk.Length);
            }

            foreach (var seriesId in chunk)
            {
                if (ct.IsCancellationRequested)
                {
                    logger.LogInformation("Metadata refresh cancelled after {Done} of {Total} series", done, staleIds.Count);
                    return;
                }

                try
                {
                    if (await RefreshSeriesAsync(seriesId, ct))
                    {
                        done++;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    logger.LogInformation("Metadata refresh cancelled after {Done} of {Total} series", done, staleIds.Count);
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    logger.LogDebug("Series {SeriesId} changed or was deleted during metadata refresh; skipped", seriesId);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Metadata refresh failed for series {SeriesId}", seriesId);
                }
            }
        }

        if (done > 0)
        {
            logger.LogInformation("Refreshed metadata for {Count} series", done);
        }
    }

    /// <summary>
    /// Refreshes <paramref name="seriesIds"/> in one scope and one save. Every lookup runs first; the rows are
    /// then read, applied and saved inside one write transaction (<c>BEGIN IMMEDIATE</c>), so a hand edit and
    /// its lock saved while the provider was asked are what gets applied against, and one saved while the
    /// chunk applies waits for its commit and lands on top. Throws when the lookups or the save fail, leaving
    /// nothing saved. The status announcements go out after the commit and a failure there is only logged,
    /// since the rows are saved and a second pass would see no change to announce.
    /// </summary>
    internal async Task<int> RefreshChunkAsync(IReadOnlyList<int> seriesIds, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var metadataRefresh = scope.ServiceProvider.GetRequiredService<SeriesMetadataRefreshService>();

        var keys = await db.Series.AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id) && s.MangaBakaId != null)
            .Select(s => new { s.Id, s.MangaBakaId })
            .ToListAsync(ct);
        var found = new Dictionary<int, SeriesMetadata>(keys.Count);
        foreach (var key in keys)
        {
            if (await metadataRefresh.LookupAsync(new Series { Id = key.Id, MangaBakaId = key.MangaBakaId }, ct) is { } metadata)
            {
                found[key.Id] = metadata;
            }
        }

        if (found.Count == 0)
        {
            return 0;
        }

        var ids = found.Keys.ToList();
        List<Series> series;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            series = await db.Series.Where(s => ids.Contains(s.Id)).ToListAsync(ct);
            foreach (var row in series)
            {
                var (mangaBakaId, key) = (row.MangaBakaId, SeriesIdentity.For(row));
                await metadataRefresh.ApplyAsync(row, found[row.Id], includeCover: false, SeriesMetadataField.None, ct);
                await SeriesIdentityService.SettleRefreshAsync(db, row, mangaBakaId, key, ct);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        if (series.Count > 0)
        {
            ReleaseOutlookService.Invalidate();
            ChapterFoldPreviewService.Invalidate();
        }

        try
        {
            // Committed already: a shutdown must not drop the announcements of rows the next pass sees as fresh.
            await metadataRefresh.PublishChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not announce the status changes of {Count} refreshed series", series.Count);
        }

        return series.Count;
    }

    internal async Task<bool> RefreshSeriesAsync(int seriesId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var metadataRefresh = scope.ServiceProvider.GetRequiredService<SeriesMetadataRefreshService>();

        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null || await metadataRefresh.LookupAsync(series, ct) is not { } metadata)
        {
            return false;
        }

        // The lookup is the slow part. A hand edit and its lock saved while it ran must be seen
        // before applying, or the refresh would write over a field it loaded as unlocked.
        await db.Entry(series).ReloadAsync(ct);
        if (db.Entry(series).State == EntityState.Detached)
        {
            return false;
        }

        var (mangaBakaId, key) = (series.MangaBakaId, SeriesIdentity.For(series));
        await metadataRefresh.ApplyAsync(series, metadata, includeCover: false, SeriesMetadataField.None, ct);

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await SeriesIdentityService.SettleRefreshAsync(db, series, mangaBakaId, key, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        ReleaseOutlookService.Invalidate();
        ChapterFoldPreviewService.Invalidate();

        await metadataRefresh.PublishChangesAsync(ct);
        return true;
    }
}
