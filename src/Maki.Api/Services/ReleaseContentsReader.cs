using System.Net;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public sealed record ReleaseContentsRun(int Read, int Failed);

/// <summary>
/// Reads which chapters a source's archives hold (<see cref="SourceRelease"/>) off their page names, one small
/// request each and never the archive. Holds no series lock: a sync may replace the row meanwhile, so a result
/// is stored only while the row still names the upload it was read from.
/// </summary>
public class ReleaseContentsReader(
    MakiDbContext db,
    SourceRegistry sourceRegistry,
    SourceAvailability availability,
    DownloadQueueService queue,
    TimeProvider time,
    ILogger<ReleaseContentsReader> logger)
{
    public const int ReleasesPerRun = 60;

    private static readonly TimeSpan[] RetryAfter =
        [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromDays(1), TimeSpan.FromDays(7)];

    public Task<ReleaseContentsRun> RunAsync(int budget, CancellationToken ct) => RunAsync(db.SourceReleases, budget, ct);

    /// <summary>Reads these releases, leaving out any that were read or that failed too recently to try again.</summary>
    public Task<ReleaseContentsRun> ReadAsync(IReadOnlyCollection<int> releaseIds, int budget, CancellationToken ct) =>
        RunAsync(db.SourceReleases.Where(r => releaseIds.Contains(r.Id)), budget, ct);

    private async Task<ReleaseContentsRun> RunAsync(IQueryable<SourceRelease> releases, int budget, CancellationToken ct)
    {
        var off = await availability.DisabledAsync(ct);
        var held = await queue.HeldSourcesAsync(ct);
        int read = 0, failed = 0;
        foreach (var source in sourceRegistry.All)
        {
            if (source is not IArchiveReleaseSource archives || off.Contains(source.Name, StringComparer.OrdinalIgnoreCase) ||
                held.Contains(source.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // Signed out, every read fails, and each would push its release's next try back by up to a week.
            if (source.Capabilities.HasFlag(SourceCapabilities.NeedsLogin) && !await SourceAvailability.HasLoginAsync(source, ct))
            {
                continue;
            }

            var now = time.GetUtcNow().UtcDateTime;
            // First volumes first: a later one is confirmed by the volume before it.
            var due = await releases.AsNoTracking()
                .Where(r => r.Contents == ReleaseContentState.Unread ||
                            (r.Contents == ReleaseContentState.Failed && r.ContentsRetryAt <= now))
                .Where(r => r.SourceMapping!.SourceName == source.Name && r.SourceMapping.Enabled &&
                            r.SourceMapping.Series!.ArchivedAt == null)
                .OrderBy(r => r.VolumeStart ?? int.MaxValue).ThenBy(r => r.Id)
                .Take(budget - read - failed)
                .ToListAsync(ct);
            foreach (var release in due)
            {
                try
                {
                    var markers = VolumeChapterScanner.ChaptersInNames(await archives.ReadPageNamesAsync(release.Path, ct));
                    await StoreAsync(release, markers.Count > 0 ? ReleaseContentState.FromPages : ReleaseContentState.NoMarkers, markers, ct);
                    read++;
                }
                catch (ReleaseUnreadableException ex)
                {
                    logger.LogDebug(ex, "{Source} cannot list the pages of {Path}", source.Name, release.Path);
                    await StoreAsync(release, ReleaseContentState.Unsupported, [], ct);
                    read++;
                }
                catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
                {
                    var until = queue.EnterRateLimitCooldown(source.Name, retryAfter);
                    logger.LogInformation("Reading release contents rate-limited by {Source} until {Until:u}", source.Name, until);
                    break;
                }
                catch (HttpRequestException ex) when (ex.StatusCode is null or HttpStatusCode.Unauthorized && !ct.IsCancellationRequested)
                {
                    // The site or the login, not this archive, so no release is marked for it.
                    logger.LogInformation("Stopped reading release contents from {Source}: {Reason}", source.Name, ex.Message);
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Could not list the pages of {Path} on {Source}", release.Path, source.Name);
                    await StoreAsync(release, ReleaseContentState.Failed, [], ct);
                    failed++;
                }
            }
        }

        if (read + failed > 0)
        {
            logger.LogInformation("Read the contents of {Read} releases ({Failed} failed)", read, failed);
        }

        return new ReleaseContentsRun(read, failed);
    }

    private Task StoreAsync(SourceRelease release, ReleaseContentState state, IReadOnlyCollection<decimal> markers, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var failures = state == ReleaseContentState.Failed ? release.ContentsFailures + 1 : 0;
        DateTime? retryAt = failures == 0 ? null : now + RetryAfter[Math.Min(failures, RetryAfter.Length) - 1];
        return db.SourceReleases
            .Where(r => r.Id == release.Id && r.Contents == release.Contents &&
                        r.SizeBytes == release.SizeBytes && r.UploadedAt == release.UploadedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Contents, state)
                .SetProperty(r => r.MarkersJson, SourceRelease.FormatMarkers(markers))
                .SetProperty(r => r.ContentsReadAt, now)
                .SetProperty(r => r.ContentsFailures, failures)
                .SetProperty(r => r.ContentsRetryAt, retryAt), ct);
    }
}
