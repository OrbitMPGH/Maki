using System.Text.Json;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <param name="Chapters">The chapter numbers the archive names, whether or not they are the series' own.</param>
/// <param name="Contents">What those numbers are worth: <c>confirmed</c>, <c>unconfirmed</c>, <c>ambiguous</c>, <c>noMarkers</c> or <c>unread</c>.</param>
/// <param name="Queued">On the queue now, a parked import included.</param>
/// <param name="Imported">A file of the series came from it.</param>
/// <param name="Blocked">The volume search leaves it alone.</param>
public sealed record DirectReleaseDto(
    string Guid, int MappingId, string Title, long? Size, DateTime? UploadedAt, string Language,
    int? VolumeStart, int? VolumeEnd, IReadOnlyList<decimal> Chapters, string Contents,
    bool Queued, bool Imported, bool Blocked);

/// <summary>
/// The volume archives a series can download straight from its linked sources (<see cref="SourceRelease"/>), as
/// releases a search ranks beside the indexer's. Reads the stored catalogue and asks no site.
/// </summary>
public class DirectReleaseService(MakiDbContext db, SourceRegistry sources, SourceAvailability availability)
{
    /// <summary>
    /// Held over checking <see cref="OnQueue"/> and putting a row on the queue. A chapter has a unique index for
    /// this; an archive has none, and two rows would download and import it twice.
    /// </summary>
    public static readonly SemaphoreSlim QueueGate = new(1, 1);

    /// <summary>The rows downloading, importing or waiting for this archive.</summary>
    public static IQueryable<DownloadQueueItem> OnQueue(MakiDbContext db, int seriesId, int? mappingId, string? path) =>
        db.DownloadQueue.Where(q => q.SeriesId == seriesId && q.Protocol == AcquisitionProtocol.Direct &&
                                    q.SourceMappingId == mappingId && q.SourceChapterId == path &&
                                    q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled);

    /// <summary>
    /// The chapters volumes on the queue were taken in place of (<see cref="ReleaseInfo.RequestedChapterIds"/>).
    /// A chapter among them is as good as queued. Read under <see cref="QueueGate"/> before queueing one.
    /// </summary>
    public static async Task<HashSet<int>> CoveredChaptersAsync(
        MakiDbContext db, IReadOnlyCollection<int> seriesIds, CancellationToken ct) =>
    [
        .. (await StandingIn(db.DownloadQueue.AsNoTracking())
            .Where(q => seriesIds.Contains(q.SeriesId) && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled)
            .Select(q => q.ReleaseInfoJson)
            .ToListAsync(ct)).SelectMany(RequestedIn)
    ];

    /// <summary>
    /// Whether a volume on the queue brings what this row would download. Not for a row that wants something of its
    /// own: one source's copy, an upgrade, a repair.
    /// </summary>
    public static async Task<bool> CoversAsync(MakiDbContext db, DownloadQueueItem item, CancellationToken ct) =>
        item is { ChapterId: { } chapterId, PreferredMappingId: null, HealthOperationId: null, UpgradeInfoJson: null } &&
        (await CoveredChaptersAsync(db, [item.SeriesId], ct)).Contains(chapterId);

    private const string RequestedField = "\"" + nameof(ReleaseInfo.RequestedChapterIds) + "\":[";

    /// <summary>The rows, settled or not, that still stand for chapters.</summary>
    public static IQueryable<DownloadQueueItem> StandingIn(IQueryable<DownloadQueueItem> rows) =>
        rows.Where(q => q.Protocol == AcquisitionProtocol.Direct && q.ReleaseInfoJson != null &&
                        q.ReleaseInfoJson.Contains(RequestedField) && !q.ReleaseInfoJson.Contains(RequestedField + "]"));

    public static IReadOnlyList<int> RequestedIn(string? releaseInfoJson) =>
        TorrentUpgradeService.ParseRelease(releaseInfoJson)?.RequestedChapterIds ?? [];

    /// <summary>Those of <paramref name="chapterIds"/> still wanted, without a file, and on no queue row.</summary>
    public static async Task<List<int>> StillNeededAsync(
        MakiDbContext db, int seriesId, IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        var covered = await CoveredChaptersAsync(db, [seriesId], ct);
        var missing = (await db.Chapters.AsNoTracking()
                .Where(c => c.SeriesId == seriesId && chapterIds.Contains(c.Id) && c.Wanted && c.ChapterFileId == null &&
                            c.FileRemovedAt == null && !db.DownloadQueue.Any(q => q.ActiveChapterId == c.Id))
                .Select(c => c.Id)
                .ToListAsync(ct))
            .ToHashSet();
        return [.. chapterIds.Where(id => missing.Contains(id) && !covered.Contains(id))];
    }

    /// <summary>
    /// Whether what was decided about a release stands for what is on offer now. A file the site replaced is
    /// another release under the same guid, and nobody has turned that one down.
    /// </summary>
    public static bool StillDecided(string decidedJson, DirectRelease? offered) =>
        offered is null || UploadIn(decidedJson) is not { } decided || decided.SameUpload(offered);

    private static readonly JsonSerializerOptions AnyCase = new() { PropertyNameCaseInsensitive = true };

    private sealed record HoldsDirect(DirectRelease? Direct);

    /// <summary>The upload in a stored search result or queue row, which are written with different casing.</summary>
    private static DirectRelease? UploadIn(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<HoldsDirect>(json, AnyCase)?.Direct;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The registered archive sources Maki may download from now: switched on, and with a login where one is needed.</summary>
    public async Task<List<string>> UsableSourcesAsync(CancellationToken ct)
    {
        var off = await availability.DisabledAsync(ct);
        var usable = new List<string>();
        foreach (var source in sources.All.Where(s => s is IArchiveReleaseSource))
        {
            if (!off.Contains(source.Name, StringComparer.OrdinalIgnoreCase) &&
                (!source.Capabilities.HasFlag(SourceCapabilities.NeedsLogin) || await SourceAvailability.HasLoginAsync(source, ct)))
            {
                usable.Add(source.Name);
            }
        }

        return usable;
    }

    /// <summary>Whether a source linked to the series could offer releases, whether or not it lists any today.</summary>
    public async Task<bool> CanServeAsync(int seriesId, CancellationToken ct)
    {
        var usable = await UsableSourcesAsync(ct);
        return usable.Count > 0 && await db.SourceMappings
            .AnyAsync(m => m.SeriesId == seriesId && m.Enabled && usable.Contains(m.SourceName), ct);
    }

    /// <summary>The series' releases, first volume first.</summary>
    public async Task<IReadOnlyList<ReleaseDto>> ListAsync(int seriesId, CancellationToken ct)
    {
        var usable = await UsableSourcesAsync(ct);
        if (usable.Count == 0)
        {
            return [];
        }

        var rows = await db.SourceReleases.AsNoTracking()
            .Where(r => r.SourceMapping!.SeriesId == seriesId && r.SourceMapping.Enabled &&
                        usable.Contains(r.SourceMapping.SourceName))
            .Select(r => new { Release = r, r.SourceMapping!.SourceName })
            .ToListAsync(ct);
        return
        [
            .. rows.OrderBy(r => r.Release.VolumeStart ?? int.MaxValue).ThenBy(r => r.Release.VolumeEnd)
                .ThenBy(r => r.Release.Path, StringComparer.Ordinal)
                .Select(r => ToDto(r.Release, r.SourceName))
        ];
    }

    public async Task<ReleaseDto?> FindAsync(int seriesId, string guid, CancellationToken ct) =>
        (await ListAsync(seriesId, ct)).FirstOrDefault(r => r.Guid == guid);

    /// <summary>Every archive the series can download, with what is known about it and what became of it.</summary>
    public async Task<IReadOnlyList<DirectReleaseDto>> OverviewAsync(int seriesId, CancellationToken ct)
    {
        var found = await ListAsync(seriesId, ct);
        if (found.Count == 0)
        {
            return [];
        }

        var contents = (await new SourceReleaseCatalogue(db).ForSeriesAsync(seriesId, ct))
            .ToDictionary(c => (c.Key.SourceMappingId, c.Key.Path), c => (c.Key.Markers, Verdict: c.Value));
        var queued = (await db.DownloadQueue.AsNoTracking()
                .Where(q => q.SeriesId == seriesId && q.Protocol == AcquisitionProtocol.Direct &&
                            q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled)
                .Select(q => new { q.SourceMappingId, q.SourceChapterId })
                .ToListAsync(ct))
            .Select(q => (q.SourceMappingId, q.SourceChapterId)).ToHashSet();
        var imported = (await db.ChapterFiles.AsNoTracking()
                .Where(f => f.SeriesId == seriesId && f.ReleaseName != null && f.SourceName != null)
                .Select(f => new { f.SourceName, f.ReleaseName })
                .ToListAsync(ct))
            .Select(f => (f.SourceName, f.ReleaseName)).ToHashSet();
        var blocked = (await db.TorrentProposals.AsNoTracking()
                .Where(p => p.SeriesId == seriesId && p.Status == TorrentProposalStatus.Dismissed)
                .Select(p => new { p.ReleaseGuid, p.ReleaseInfoJson })
                .ToListAsync(ct))
            .ToDictionary(p => p.ReleaseGuid, p => p.ReleaseInfoJson, StringComparer.Ordinal);
        return
        [
            .. found.Select(r =>
            {
                var direct = r.Direct!;
                var (chapters, verdict) = contents.GetValueOrDefault((direct.MappingId, direct.Path), ([], ReleaseVerdict.Unread));
                return new DirectReleaseDto(r.Guid, direct.MappingId, r.Title, direct.SizeBytes, direct.UploadedAt, direct.Language,
                    direct.VolumeStart, direct.VolumeEnd, chapters, JsonNamingPolicy.CamelCase.ConvertName(verdict.ToString()),
                    queued.Contains((direct.MappingId, direct.Path)),
                    imported.Contains((DirectRelease.ProvenanceOf(direct.Source), r.Title)),
                    blocked.TryGetValue(r.Guid, out var decided) && StillDecided(decided, direct));
            })
        ];
    }

    /// <summary>
    /// Adds a release to what the volume search passes over, or takes it off again. False when the source no
    /// longer lists it.
    /// </summary>
    public async Task<bool> SetBlockedAsync(int seriesId, string guid, bool blocked, int? userId, CancellationToken ct)
    {
        var row = await db.TorrentProposals.FirstOrDefaultAsync(p => p.SeriesId == seriesId && p.ReleaseGuid == guid, ct);
        if (row is null)
        {
            if (!blocked)
            {
                return true;
            }

            if (await FindAsync(seriesId, guid, ct) is not { } release)
            {
                return false;
            }

            row = new TorrentProposal
            {
                SeriesId = seriesId,
                ReleaseGuid = guid,
                ReleaseInfoJson = Stored(release),
                Title = release.Title,
                Indexer = release.Indexer,
                SizeBytes = release.Size,
                CreatedAtUtc = DateTime.UtcNow
            };
            db.TorrentProposals.Add(row);
        }
        else if (!blocked && row.Status != TorrentProposalStatus.Dismissed)
        {
            return true;
        }

        else if (blocked && await FindAsync(seriesId, guid, ct) is { } current)
        {
            row.ReleaseInfoJson = Stored(current);
        }

        // Expired blocks nothing, so the next search may find it again.
        row.Status = blocked ? TorrentProposalStatus.Dismissed : TorrentProposalStatus.Expired;
        row.ResolvedByUserId = userId;
        row.ResolvedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string Stored(ReleaseDto release) => JsonSerializer.Serialize(release, QualitySnapshot.Json);

    /// <summary>
    /// Refuses a release that cannot be downloaded as it was chosen: its source is unlinked or switched off, the
    /// archive left the site, or another upload took its place.
    /// </summary>
    public async Task EnsureCurrentAsync(int seriesId, DirectRelease release, CancellationToken ct)
    {
        var usable = await UsableSourcesAsync(ct);
        if (!usable.Contains(release.Source) || !await db.SourceMappings.AnyAsync(
                m => m.Id == release.MappingId && m.SeriesId == seriesId && m.Enabled, ct))
        {
            throw new ReleaseRefusedException(ReleaseRefusedException.DirectUnavailable,
                $"{release.Source} is not linked, enabled and signed in for the series");
        }

        var row = await db.SourceReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.SourceMappingId == release.MappingId && r.Path == release.Path, ct);
        if (row is null)
        {
            throw new ReleaseRefusedException(ReleaseRefusedException.DirectGone, "The source no longer lists the release");
        }

        if (!DirectRelease.From(row, release.Source).SameUpload(release))
        {
            throw new ReleaseRefusedException(ReleaseRefusedException.DirectChanged, "The release was replaced by another upload");
        }
    }

    private ReleaseDto ToDto(SourceRelease release, string source) => new(
        DirectRelease.GuidOf(source, release.Path), Path.GetFileNameWithoutExtension(release.FileName),
        release.SizeBytes ?? 0, sources.Find(source)?.DisplayName ?? source, null, null,
        DirectRelease.Protocol, null, null, null)
    {
        Direct = DirectRelease.From(release, source)
    };
}
