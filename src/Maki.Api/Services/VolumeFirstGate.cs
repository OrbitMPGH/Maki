using System.Collections.Concurrent;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum VolumeHoldReason { None, Searching, Proposal, Downloading }

public sealed record VolumeHold(VolumeHoldReason Reason, decimal? Through = null, int? ProposalId = null, DateTime? Until = null)
{
    public static readonly VolumeHold None = new(VolumeHoldReason.None);

    public bool Active => Reason != VolumeHoldReason.None;

    public bool Holds(Chapter chapter) => Active && (Through is not { } through || chapter.Number <= through);
}

public sealed class VolumeFirstSearches(TimeProvider time)
{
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

public sealed class VolumeFirstDeferrals
{
    private readonly ConcurrentDictionary<int, HashSet<int>> held = new();

    public void Add(int seriesId, IEnumerable<int> chapterIds)
    {
        var ids = chapterIds.ToList();
        if (ids.Count == 0) return;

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
        if (!held.TryGetValue(seriesId, out var set)) return [];

        lock (set)
        {
            return [.. set];
        }
    }

    public void Settle(int seriesId, IEnumerable<int> chapterIds)
    {
        if (!held.TryGetValue(seriesId, out var set)) return;

        lock (set)
        {
            set.ExceptWith(chapterIds);
            if (set.Count == 0) held.TryRemove(new KeyValuePair<int, HashSet<int>>(seriesId, set));
        }
    }
}

public class VolumeFirstGate(
    MakiDbContext db, IAppSettings settings, VolumeFirstSearches searches, TorrentUpgradeService torrents,
    TimeProvider time)
{
    public static readonly TimeSpan ProposalHold = TimeSpan.FromHours(48);

    public static readonly TimeSpan SearchDueHold = TimeSpan.FromHours(24);
    public static readonly TimeSpan DownloadHold = TimeSpan.FromHours(72);

    public async Task<VolumeHold> CheckAsync(int seriesId, CancellationToken ct)
    {
        if (await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) != "true") return VolumeHold.None;

        if (searches.IsRunning(seriesId)) return new VolumeHold(VolumeHoldReason.Searching);

        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
            .Select(s => s.VolumeFirstPendingAt).FirstOrDefaultAsync(ct);
        if (due is { } marked && marked > now - SearchDueHold)
            return new VolumeHold(VolumeHoldReason.Searching, Until: marked + SearchDueHold);

        var proposal = await db.TorrentProposals.AsNoTracking()
            .Where(p => p.SeriesId == seriesId && p.VolumeFirst && p.Status == TorrentProposalStatus.Pending &&
                        p.CreatedAtUtc > now - ProposalHold)
            .OrderByDescending(p => p.CreatedAtUtc)
            .Select(p => new { p.Id, p.Title, p.CreatedAtUtc })
            .FirstOrDefaultAsync(ct);
        if (proposal is not null)
            return new VolumeHold(VolumeHoldReason.Proposal,
                await torrents.CoveredThroughAsync(seriesId, proposal.Title, ct), proposal.Id,
                proposal.CreatedAtUtc + ProposalHold);

        // The flag lives in the row's JSON; a series has a handful of torrent rows at most.
        var download = (await db.DownloadQueue.AsNoTracking()
                .Where(q => q.SeriesId == seriesId && q.Protocol == AcquisitionProtocol.Torrent &&
                            q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                            q.Status != QueueStatus.Cancelled && q.QueuedAt > now - DownloadHold)
                .Select(q => new { q.Title, q.QueuedAt, q.UpgradeInfoJson })
                .ToListAsync(ct))
            .Where(q => TorrentUpgradeInfo.Parse(q.UpgradeInfoJson) is { VolumeFirst: true })
            .MaxBy(q => q.QueuedAt);
        return download is null
            ? VolumeHold.None
            : new VolumeHold(VolumeHoldReason.Downloading,
                download.Title is { Length: > 0 } title ? await torrents.CoveredThroughAsync(seriesId, title, ct) : null,
                Until: download.QueuedAt + DownloadHold);
    }
}
