using System.Collections.Concurrent;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum VolumeHoldReason { None, Searching, Proposal, Downloading }

/// <summary>
/// What volume first holds back for a series. <see cref="Through"/> null holds every chapter;
/// otherwise only chapters numbered up to it, so chapters past the release's last volume still
/// download from sources.
/// </summary>
public sealed record VolumeHold(VolumeHoldReason Reason, decimal? Through = null, int? ProposalId = null, DateTime? Until = null)
{
    public static readonly VolumeHold None = new(VolumeHoldReason.None);

    public bool Active => Reason != VolumeHoldReason.None;

    public bool Holds(Chapter chapter) => Active && (Through is not { } through || chapter.Number <= through);
}

/// <summary>
/// The volume-first searches running in this process, read by <see cref="VolumeFirstGate"/>. A search
/// counts as running for at most <see cref="Deadline"/> from its start, whatever happens to it, so a
/// search that hangs or whose release was never disposed cannot hold a series for ever.
/// </summary>
public sealed class VolumeFirstSearches(TimeProvider time)
{
    /// <summary>The longest a series waits on its search; the match worker cancels the search here too.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<int, Run> running = new();

    public bool IsRunning(int seriesId) =>
        running.TryGetValue(seriesId, out var run) && time.GetUtcNow() - run.Started < Deadline;

    public IDisposable Begin(int seriesId)
    {
        var run = new Run(this, seriesId, time.GetUtcNow());
        running[seriesId] = run;
        return run;
    }

    private sealed class Run(VolumeFirstSearches owner, int seriesId, DateTimeOffset started) : IDisposable
    {
        public DateTimeOffset Started { get; } = started;

        // Only the latest run for a series clears it, so an older one ending never ends a newer hold.
        public void Dispose() => owner.running.TryRemove(new KeyValuePair<int, Run>(seriesId, this));
    }
}

/// <summary>
/// New chapters the monitored refresh left alone because a volume release covered them, so the refresh
/// can queue them once the hold ends without the release having brought them. In memory only: after a
/// restart they stay wanted and wait for Download all wanted or Smart Download.
/// </summary>
public sealed class VolumeFirstDeferrals
{
    private readonly ConcurrentDictionary<int, HashSet<int>> held = new();

    public void Add(int seriesId, IEnumerable<int> chapterIds)
    {
        var ids = chapterIds.ToList();
        if (ids.Count == 0)
        {
            return;
        }

        held.AddOrUpdate(seriesId, _ => [.. ids], (_, set) =>
        {
            lock (set)
            {
                set.UnionWith(ids);
            }

            return set;
        });
    }

    public IReadOnlyList<int> SeriesIds => [.. held.Keys];

    public IReadOnlyList<int> For(int seriesId)
    {
        if (!held.TryGetValue(seriesId, out var set))
        {
            return [];
        }

        lock (set)
        {
            return [.. set];
        }
    }

    /// <summary>Forgets chapters that were queued, downloaded or are no longer wanted.</summary>
    public void Settle(int seriesId, IEnumerable<int> chapterIds)
    {
        if (!held.TryGetValue(seriesId, out var set))
        {
            return;
        }

        lock (set)
        {
            set.ExceptWith(chapterIds);
            if (set.Count == 0)
            {
                held.TryRemove(new KeyValuePair<int, HashSet<int>>(seriesId, set));
            }
        }
    }
}

/// <summary>
/// With "volume first" on, automatic source downloads (monitor refresh and Smart Download) of a new
/// series wait while a volume release may still bring the same chapters: while its volume-first search
/// runs or, for a bulk add, waits for the job (<see cref="SearchDueHold"/>), while a proposal that
/// search left waits for an answer (<see cref="ProposalHold"/>) and while a
/// release it grabbed, or a proposal of it someone grabbed, downloads (<see cref="DownloadHold"/>).
/// Proposals and downloads of the ordinary upgrade search never hold anything. Only chapters the release
/// covers wait; anything past its last volume goes on as usual. Downloads started by hand, request
/// approvals and health repairs are never held.
/// </summary>
public class VolumeFirstGate(
    MakiDbContext db, IAppSettings settings, VolumeFirstSearches searches, TorrentUpgradeService torrents,
    TimeProvider time)
{
    public static readonly TimeSpan ProposalHold = TimeSpan.FromHours(48);

    /// <summary>How long a bulk-added series waits for the volume search job to reach it.</summary>
    public static readonly TimeSpan SearchDueHold = TimeSpan.FromHours(24);
    public static readonly TimeSpan DownloadHold = TimeSpan.FromHours(72);

    public async Task<VolumeHold> CheckAsync(int seriesId, CancellationToken ct)
    {
        if (await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) != "true")
        {
            return VolumeHold.None;
        }

        if (searches.IsRunning(seriesId))
        {
            return new VolumeHold(VolumeHoldReason.Searching);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
            .Select(s => s.VolumeFirstPendingAt).FirstOrDefaultAsync(ct);
        if (due is { } marked && marked > now - SearchDueHold)
        {
            return new VolumeHold(VolumeHoldReason.Searching, Until: marked + SearchDueHold);
        }

        var proposal = await db.TorrentProposals.AsNoTracking()
            .Where(p => p.SeriesId == seriesId && p.VolumeFirst && p.Status == TorrentProposalStatus.Pending &&
                        p.CreatedAtUtc > now - ProposalHold)
            .OrderByDescending(p => p.CreatedAtUtc)
            .Select(p => new { p.Id, p.Title, p.CreatedAtUtc, p.ReleaseInfoJson })
            .FirstOrDefaultAsync(ct);
        if (proposal is not null)
        {
            return new VolumeHold(VolumeHoldReason.Proposal,
                await torrents.CoveredThroughAsync(seriesId, proposal.Title, ct,
                    TorrentUpgradeService.StoredRelease(proposal.ReleaseInfoJson)?.Direct), proposal.Id,
                proposal.CreatedAtUtc + ProposalHold);
        }

        // The flag lives in the row's JSON; a series has a handful of release rows at most.
        var downloads = (await db.DownloadQueue.AsNoTracking()
                .Where(q => q.SeriesId == seriesId && q.Protocol != AcquisitionProtocol.Scraper &&
                            q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                            q.Status != QueueStatus.Cancelled && q.QueuedAt > now - DownloadHold)
                .Select(q => new { q.Title, q.QueuedAt, q.UpgradeInfoJson, q.ReleaseInfoJson })
                .ToListAsync(ct))
            .Where(q => TorrentUpgradeInfo.Parse(q.UpgradeInfoJson) is { VolumeFirst: true })
            .ToList();
        if (downloads.Count == 0)
        {
            return VolumeHold.None;
        }

        // A source's volumes come one row each, so together they hold through the last chapter of any of them.
        decimal? through = 0;
        foreach (var download in downloads)
        {
            var last = download.Title is { Length: > 0 } title
                ? await torrents.CoveredThroughAsync(seriesId, title, ct, TorrentUpgradeService.ParseRelease(download.ReleaseInfoJson)?.Direct)
                : null;
            if (last is null)
            {
                through = null;
                break;
            }

            through = Math.Max(through.Value, last.Value);
        }

        return new VolumeHold(VolumeHoldReason.Downloading, through, Until: downloads.Max(q => q.QueuedAt) + DownloadHold);
    }
}
