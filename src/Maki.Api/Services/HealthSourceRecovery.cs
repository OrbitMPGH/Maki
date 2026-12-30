using System.Collections.Concurrent;
using System.Threading.Channels;
using Maki.Api.Jobs;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Refreshes every series whose mapping on one source is failing, from the health page's grouped
/// source warning once the site is back. Runs off the request: sixty series on a browser-driven
/// source take minutes, and the page polls <see cref="Progress"/> instead of holding a connection.
/// <para>
/// Each series goes through <see cref="RefreshMonitoredSeriesJob.RefreshSeriesAsync"/> narrowed to
/// that source's failing mapping(s), not a bare sync and not every other source on the series, so
/// chapters released during the outage are queued and announced without launching unrelated sources
/// (such as a browser-driven source) for every series.
/// </para>
/// </summary>
public class HealthSourceRecovery(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    ILogger<HealthSourceRecovery> logger) : BackgroundService
{
    public record Status(int Done, int Total);

    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, Status> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether any source recovery pass is currently queued or running.</summary>
    public bool IsBusy => !_running.IsEmpty;

    public Status? Progress(string source) => _running.GetValueOrDefault(source);

    /// <returns>False when that source is already being refreshed.</returns>
    public bool Enqueue(string source)
    {
        if (!_running.TryAdd(source, new Status(0, 0))) return false;
        _queue.Writer.TryWrite(source);
        return true;
    }

    public static IQueryable<Core.Entities.SourceMapping> Failing(MakiDbContext db, string source) =>
        db.SourceMappings.Where(m => m.SourceName == source && m.Enabled && m.LastError != null && m.Series!.ArchivedAt == null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var source in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RunAsync(source, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Refreshing failing series on {Source} failed", source);
            }
            finally
            {
                _running.TryRemove(source, out _);
            }
        }
    }

    internal async Task RunAsync(string source, CancellationToken ct)
    {
        List<(int SeriesId, int[] MappingIds)> targets;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var rows = await Failing(db, source)
                .Select(m => new { m.SeriesId, m.Id })
                .ToListAsync(ct);
            targets = rows
                .GroupBy(r => r.SeriesId)
                .Select(g => (g.Key, g.Select(x => x.Id).ToArray()))
                .ToList();
        }

        var refresh = ActivatorUtilities.CreateInstance<RefreshMonitoredSeriesJob>(services);
        var done = 0;
        _running[source] = new Status(done, targets.Count);
        try
        {
            foreach (var (seriesId, mappingIds) in targets)
            {
                try
                {
                    await refresh.RefreshSeriesAsync(seriesId, ct, mappingIds: mappingIds);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Refresh failed for series {SeriesId}", seriesId);
                }

                _running[source] = new Status(++done, targets.Count);
            }
        }
        finally
        {
            if (targets.Count > 0)
            {
                await refresh.ReleaseBrowsersIfIdleAsync();
            }
        }

        logger.LogInformation("Refreshed {Count} series failing on {Source}", targets.Count, source);

        // Without this the grouped warning keeps its old count until the next scheduled check.
        using (var scope = scopeFactory.CreateScope())
        {
            if (scope.ServiceProvider.GetService<HealthMonitor>() is { } monitor)
            {
                await monitor.RefreshAsync(ct);
            }
        }
    }
}
