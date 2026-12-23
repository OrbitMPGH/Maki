using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <param name="Volume">The volume to take in place of <paramref name="ChapterIds"/>, or null to download them one by one.</param>
public sealed record SubstitutionStep(ReleaseDto? Volume, IReadOnlyList<int> ChapterIds);

/// <param name="Chapters">Chapters queued one by one.</param>
/// <param name="Volumes">Volumes queued in place of others.</param>
/// <param name="Error">A catalogue key for why some chapters were not queued.</param>
public sealed record RequestedDownloads(int Chapters, int Volumes, string? Error);

/// <summary>
/// Queues the chapters somebody asked for, "the next 10" or a Smart top-up. With
/// <see cref="SettingKeys.DownloadsVolumeSubstitution"/> on, a volume a linked source hosts
/// (<see cref="SourceRelease"/>) takes the place of the chapters in it, where it is known to hold them and is of a
/// higher tier than what their own source would give. It decides from stored data; the only thing it asks a site
/// is what is inside the few volumes that could hold the chapters and were not read yet.
/// </summary>
public partial class VolumeSubstitution(
    MakiDbContext db,
    IAppSettings settings,
    DownloadQueueService queue,
    DownloadBatchNotifier batches,
    DirectReleaseService directReleases,
    ReleaseService releases,
    ChapterSourceResolver resolver,
    SourceOrderService sourceOrder,
    SourceRegistry sources,
    ReleaseContentsReader reader,
    EventBroadcaster events,
    ILogger<VolumeSubstitution> logger)
{
    /// <summary>How many volumes one request may read, and for how long: somebody is waiting for the answer.</summary>
    public const int ReadsPerRequest = 5;

    internal TimeSpan ReadFor { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Queues <paramref name="chapterIds"/> in the order given, as one batch.</summary>
    /// <param name="answerFirst">See <see cref="DownloadQueueService.EnqueueChaptersAsync"/>.</param>
    public async Task<RequestedDownloads> QueueAsync(
        int seriesId, string title, IReadOnlyList<int> chapterIds, DownloadOrigin origin, int? userId, CancellationToken ct,
        bool answerFirst = false)
    {
        var priority = QueuePriorities.For(origin, bulk: chapterIds.Count > 1);
        var itemIds = new List<int>();
        var chaptersIn = new Dictionary<int, int>();
        string? error = null;
        await JoinAsync(seriesId, chapterIds, ct);
        try
        {
            var plan = await PlanAsync(seriesId, chapterIds, ct);
            foreach (var (index, step) in plan.Index())
            {
                if (step.Volume is not null && await GrabAsync(step) is { } volume)
                {
                    itemIds.Add(volume.Id);
                    chaptersIn[volume.Id] = DirectReleaseService.RequestedIn(volume.ReleaseInfoJson).Count;
                    continue;
                }

                if (step.Volume is not null)
                {
                    // Another request may have taken it since the plan, for other chapters.
                    await JoinAsync(seriesId, step.ChapterIds, ct);
                }

                // A volume can be claimed as soon as it is queued, so the chapters before it are resolved first.
                var volumeFollows = plan.Skip(index + 1).Any(later => later.Volume is not null);
                var result = await queue.EnqueueChaptersAsync(
                    step.ChapterIds, origin, userId, ct, priority, answerFirst && !volumeFollows);
                itemIds.AddRange(result.Queued.Select(item => item.Id));
                error = result.Error ?? error;
            }
        }
        finally
        {
            // What is on the queue is, whatever stopped the rest.
            await batches.QueuedAsync(seriesId, title, itemIds, origin, chaptersIn: chaptersIn);
        }

        return new RequestedDownloads(itemIds.Count - chaptersIn.Count, chaptersIn.Count, error);

        async Task<DownloadQueueItem?> GrabAsync(SubstitutionStep step)
        {
            try
            {
                return await releases.GrabForChaptersAsync(seriesId, step.Volume!, step.ChapterIds, origin, userId, priority, ct);
            }
            catch (ReleaseRefusedException ex)
            {
                logger.LogInformation("Not taking '{Title}' for series {SeriesId}: {Reason}", step.Volume!.Title, seriesId, ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// Adds the chapters a volume already on its way holds to those it stands for, so asking for the rest of it does
    /// not download them a second time. From then on they are covered, and fall back with the others.
    /// </summary>
    private async Task JoinAsync(int seriesId, IReadOnlyList<int> chapterIds, CancellationToken ct)
    {
        var active = DirectReleaseService.StandingIn(db.DownloadQueue)
            .Where(q => q.SeriesId == seriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                        q.Status != QueueStatus.Cancelled);
        if (chapterIds.Count == 0 || !await active.AnyAsync(ct))
        {
            return;
        }

        var contents = (await new SourceReleaseCatalogue(db).ForSeriesAsync(seriesId, ct))
            .Where(c => c.Value == ReleaseVerdict.Confirmed)
            .ToDictionary(c => (c.Key.SourceMappingId, c.Key.Path), c => c.Key);
        var joined = new List<int>();
        await DirectReleaseService.QueueGate.WaitAsync(ct);
        try
        {
            var needed = await DirectReleaseService.StillNeededAsync(db, seriesId, chapterIds, ct);
            var chapters = await db.Chapters.AsNoTracking().Where(c => needed.Contains(c.Id)).ToListAsync(ct);
            foreach (var row in await active.AsNoTracking().Select(q => new { q.Id, q.ReleaseInfoJson }).ToListAsync(ct))
            {
                if (TorrentUpgradeService.ParseRelease(row.ReleaseInfoJson) is not { Direct: { } direct } release ||
                    !contents.TryGetValue((direct.MappingId, direct.Path), out var upload) ||
                    !DirectRelease.From(upload, direct.Source).SameUpload(direct))
                {
                    continue;
                }

                var held = chapters.Where(c => Holds(direct, upload.Markers, c)).OrderBy(c => needed.IndexOf(c.Id)).ToList();
                if (held.Count == 0)
                {
                    continue;
                }

                var json = JsonSerializer.Serialize(release with
                {
                    RequestedChapterIds = [.. release.RequestedChapterIds!, .. held.Select(c => c.Id)]
                });
                // Not when it settled meanwhile: nobody would look at the chapters again.
                if (await active.Where(q => q.Id == row.Id && q.ReleaseInfoJson == row.ReleaseInfoJson)
                        .ExecuteUpdateAsync(s => s.SetProperty(q => q.ReleaseInfoJson, json), ct) > 0)
                {
                    chapters.RemoveAll(held.Contains);
                    batches.Extend(seriesId, row.Id, held.Count);
                    joined.Add(row.Id);
                }
            }
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }

        foreach (var id in joined)
        {
            await BroadcastAsync(id);
        }
    }

    /// <summary>Tells open pages which chapters a row stands for now. The row may not move again for hours.</summary>
    private async Task BroadcastAsync(int queueItemId)
    {
        try
        {
            var item = await db.DownloadQueue.AsNoTracking().Include(q => q.Series).Include(q => q.SourceMapping)
                .FirstOrDefaultAsync(q => q.Id == queueItemId, CancellationToken.None);
            if (item?.Series is { } series)
            {
                await events.QueueUpdated(QueueItemDto.FromEntity(item, chapter: null, series, QueueItemDto.SourceNameOf(item)));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not announce the chapters of queue item {Id}", queueItemId);
        }
    }

    private static bool Holds(DirectRelease release, IReadOnlyCollection<decimal> markers, Chapter chapter) =>
        SourceLanguages.Same(chapter.Language, release.Language) && (chapter.Number is { } number
            ? markers.Contains(number)
            : Chapter.IsVolumeEntry(chapter) && chapter.Volume == release.VolumeStart);

    /// <summary>What <see cref="QueueAsync"/> would queue, in order.</summary>
    public async Task<IReadOnlyList<SubstitutionStep>> PlanAsync(int seriesId, IReadOnlyList<int> chapterIds, CancellationToken ct)
    {
        if (chapterIds.Count == 0)
        {
            return [];
        }

        if (await VolumesAsync(seriesId, chapterIds, ct) is not { } volumes)
        {
            return [new SubstitutionStep(null, chapterIds)];
        }

        var steps = new List<SubstitutionStep>();
        var run = new List<int>();
        var taken = new HashSet<int>();
        foreach (var id in chapterIds)
        {
            if (taken.Contains(id))
            {
                continue;
            }

            if (volumes.TakeFor(id, taken) is not { } volume)
            {
                run.Add(id);
                continue;
            }

            if (run.Count > 0)
            {
                steps.Add(new SubstitutionStep(null, run));
                run = [];
            }

            steps.Add(volume with { ChapterIds = [.. chapterIds.Where(volume.ChapterIds.Contains)] });
            taken.UnionWith(volume.ChapterIds);
        }

        if (run.Count > 0)
        {
            steps.Add(new SubstitutionStep(null, run));
        }

        return steps;
    }

    /// <summary>The volumes that may stand in for some of these chapters, or null when none can.</summary>
    private async Task<Candidates?> VolumesAsync(int seriesId, IReadOnlyList<int> chapterIds, CancellationToken ct)
    {
        if (await settings.GetAsync(SettingKeys.DownloadsVolumeSubstitution, ct) != "true" ||
            await db.Series.AnyAsync(s => s.Id == seriesId && s.SourceOrderMode == SourceOrderMode.Manual, ct) ||
            (await DownloadQueueService.UnderReviewAsync(db, [seriesId], ct)).Count > 0)
        {
            return null;
        }

        var held = await queue.HeldSourcesAsync(ct);
        var offered = (await directReleases.ListAsync(seriesId, ct)).Where(r => !held.Contains(r.Direct!.Source)).ToList();
        if (offered.Count == 0)
        {
            return null;
        }

        var wanted = await DirectReleaseService.StillNeededAsync(db, seriesId, chapterIds, ct);
        var chapters = await db.Chapters.AsNoTracking().Where(c => wanted.Contains(c.Id)).ToListAsync(ct);
        if (chapters.Count == 0)
        {
            return null;
        }

        var tried = await TriedAsync(seriesId, ct);
        var underway = tried.Where(t => t.Active).Select(t => t.Release.Span).ToList();
        var dismissed = (await db.TorrentProposals.AsNoTracking()
                .Where(p => p.SeriesId == seriesId && p.Status == TorrentProposalStatus.Dismissed)
                .Select(p => new { p.ReleaseGuid, p.ReleaseInfoJson })
                .ToListAsync(ct))
            .ToDictionary(p => p.ReleaseGuid, p => p.ReleaseInfoJson, StringComparer.Ordinal);
        var contents = (await ContentsAsync(seriesId, offered, chapters, ct))
            .ToDictionary(c => (c.Key.SourceMappingId, c.Key.Path), c => (c.Key.Markers, Confirmed: c.Value == ReleaseVerdict.Confirmed));
        var mappingIds = offered.Select(r => r.Direct!.MappingId).ToHashSet();
        var demoted = await SourceOrderService.DemotedAsync(db, seriesId,
            await db.SourceMappings.AsNoTracking().Where(m => mappingIds.Contains(m.Id)).ToListAsync(ct), ct);
        var maxBytes = (await UpgradeOptions.LoadAsync(settings, ct)).TorrentAutoGrabMaxBytes;
        var evaluator = await sourceOrder.EvaluatorAsync(db, seriesId, ct);

        var candidates = new List<Candidate>();
        foreach (var release in offered)
        {
            var direct = release.Direct!;
            var span = direct.SpanOf(release.Title);
            var (markers, confirmed) = contents.GetValueOrDefault((direct.MappingId, direct.Path), ([], false));
            var holds = chapters.Where(c => Holds(direct, markers, c)).Select(c => c.Id).ToHashSet();
            // One try per upload: whatever became of it, a cancel or a failure included, the chapters go their own way next.
            if (demoted.GetValueOrDefault(direct.MappingId, SourceDemotion.Truncated) == SourceDemotion.Unreliable ||
                Omnibus().IsMatch(release.Title) ||
                SpanVerdicts.RefuseRequested(span, confirmed, holds.Count, release.Size, maxBytes) is not null ||
                tried.Any(t => t.Release.Guid == release.Guid && t.Release.Direct?.SameUpload(direct) != false) ||
                underway.Any(other => TorrentUpgradeRules.Overlaps(other, span)) ||
                dismissed.TryGetValue(release.Guid, out var decided) && DirectReleaseService.StillDecided(decided, direct))
            {
                continue;
            }

            var score = evaluator.Score(TorrentUpgradeRules.Candidate(release.Title, DirectRelease.ProvenanceOf(direct.Source),
                ReleaseTitleParser.Parse(release.Title).Group, isVolume: true));
            candidates.Add(new Candidate(release, span, holds, score));
        }

        return candidates.Count == 0
            ? null
            : new Candidates(evaluator.Profile, candidates, await ServersAsync(seriesId, wanted, held, evaluator, ct));
    }

    /// <summary>The series' releases, after reading those that could hold the chapters and were not read yet.</summary>
    private async Task<IReadOnlyDictionary<SourceRelease, ReleaseVerdict>> ContentsAsync(
        int seriesId, IReadOnlyList<ReleaseDto> offered, IReadOnlyList<Chapter> chapters, CancellationToken ct)
    {
        var catalogue = new SourceReleaseCatalogue(db);
        var known = await catalogue.ForSeriesAsync(seriesId, ct);
        var unread = Unread(known, offered, chapters);
        if (unread.Count == 0)
        {
            return known;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ReadFor);
        try
        {
            await reader.ReadAsync(unread, ReadsPerRequest, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Reading the volumes of series {SeriesId} took too long; going by what is known", seriesId);
        }

        return await catalogue.ForSeriesAsync(seriesId, ct);
    }

    /// <summary>
    /// The unread volumes between the last one known to end before the chapters and the first known to start after
    /// them. With none known that is from volume 1 on, which is what confirms the ones that follow.
    /// </summary>
    private static List<int> Unread(
        IReadOnlyDictionary<SourceRelease, ReleaseVerdict> known, IReadOnlyList<ReleaseDto> offered, IReadOnlyList<Chapter> chapters)
    {
        var onOffer = offered.Select(r => (r.Direct!.MappingId, r.Direct.Path)).ToHashSet();
        var unread = new List<int>();
        foreach (var language in chapters.GroupBy(c => SourceLanguages.Canonical(c.Language), StringComparer.OrdinalIgnoreCase))
        {
            var numbers = language.Where(c => c.Number is not null).Select(c => c.Number!.Value).ToList();
            var entries = language.Where(Chapter.IsVolumeEntry).Select(c => c.Volume).ToHashSet();
            var releases = known.Where(r => SourceLanguages.Same(r.Key.Language, language.Key)).ToList();
            var confirmed = releases.Where(r => r.Value == ReleaseVerdict.Confirmed).Select(r => r.Key).ToList();
            var before = numbers.Count == 0 ? null : confirmed.Where(r => r.Markers.Max() < numbers.Min()).Max(r => r.VolumeEnd ?? r.VolumeStart);
            var after = numbers.Count == 0 ? null : confirmed.Where(r => r.Markers.Min() > numbers.Max()).Min(r => r.VolumeStart);
            unread.AddRange(releases
                .Where(r => r.Value == ReleaseVerdict.Unread && r.Key.VolumeStart is { } volume &&
                            (r.Key.VolumeEnd ?? volume) == volume && onOffer.Contains((r.Key.SourceMappingId, r.Key.Path)) &&
                            (entries.Contains(volume) ||
                             numbers.Count > 0 && volume > (before ?? 0) && volume < (after ?? int.MaxValue)))
                .Select(r => r.Key.Id));
        }

        return unread;
    }

    /// <summary>
    /// The copy each chapter would most likely be downloaded from, by the stored listings, with its score. None
    /// for a chapter no source lists.
    /// </summary>
    private async Task<Dictionary<int, Server>> ServersAsync(
        int seriesId, IReadOnlyCollection<int> chapterIds, IReadOnlySet<string> held, UpgradeEvaluator evaluator, CancellationToken ct)
    {
        var order = await resolver.CandidateOrderAsync(db, seriesId, chapterIds, held, ct);
        var estimates = await SourceQualitySamples.EstimatesByReleaseAsync(db, sources, seriesId, ct);
        var links = (await db.ChapterSourceLinks.AsNoTracking()
                .Where(l => chapterIds.Contains(l.ChapterId))
                .Select(l => new { l.ChapterId, l.SourceMappingId, l.SourceChapterId, l.Group })
                .ToListAsync(ct))
            .ToLookup(l => l.ChapterId);
        var servers = new Dictionary<int, Server>();
        foreach (var chapterId in chapterIds)
        {
            foreach (var mapping in order.For(chapterId))
            {
                if (links[chapterId].FirstOrDefault(l => l.SourceMappingId == mapping.Id) is not { } link)
                {
                    continue;
                }

                var source = sources.Find(mapping.SourceName);
                var copy = evaluator.CandidateFor(mapping.SourceName, link.SourceChapterId,
                    link.Group ?? ChapterFileQualityService.SiteGroup(source), string.Empty, null, null, null, null, null);
                var estimate = estimates.GetValueOrDefault((mapping.Id, source?.IsWebRelease(link.SourceChapterId) == true));
                servers[chapterId] = new Server(mapping.Id, evaluator.Score(estimate?.Apply(copy) ?? copy));
                break;
            }
        }

        return servers;
    }

    private async Task<List<(ReleaseInfo Release, bool Active)>> TriedAsync(int seriesId, CancellationToken ct) =>
    [
        .. (await db.DownloadQueue.AsNoTracking()
            .Where(q => q.SeriesId == seriesId && q.Protocol != AcquisitionProtocol.Scraper)
            .Select(q => new { q.Status, q.ReleaseInfoJson })
            .ToListAsync(ct))
        .Select(q => (Release: TorrentUpgradeService.ParseRelease(q.ReleaseInfoJson)!,
            Active: q.Status is not (QueueStatus.Completed or QueueStatus.Failed or QueueStatus.Cancelled)))
        .Where(q => q.Release is not null)
    ];

    /// <summary>
    /// Queues the chapters a volume was taken for and will not bring now: it is out of tries, or it was imported
    /// without them. They go to their own sources with the volume's origin. Nothing after a cancel or a rejected
    /// import, which were somebody's choice.
    /// </summary>
    /// <returns>Whether none of them is left waiting: they are queued, here, no longer wanted, or an earlier call saw to them.</returns>
    public async Task<bool> FallBackAsync(int queueItemId, CancellationToken ct)
    {
        var item = await db.DownloadQueue.AsNoTracking().Include(q => q.Series).FirstOrDefaultAsync(q => q.Id == queueItemId, ct);
        if (item?.Series is not { } series || item.Status is not (QueueStatus.Failed or QueueStatus.Completed) ||
            TorrentUpgradeService.ParseRelease(item.ReleaseInfoJson) is not { RequestedChapterIds: { } requested } release)
        {
            return false;
        }

        if (requested.Count == 0)
        {
            return true;
        }

        if (item.Status == QueueStatus.Failed && await RetriesAsync(item, ct))
        {
            return false;
        }

        var needed = await DirectReleaseService.StillNeededAsync(db, item.SeriesId, requested, ct);
        var result = await queue.EnqueueChaptersAsync(needed, item.Origin, item.QueuedByUserId, ct, item.Priority);
        if (result.Error == EnqueueRefusedException.HealthReview)
        {
            // Over soon enough; the sweep asks again.
            return false;
        }

        // Only now, so a crash in between has the sweep do it again; what it queued already is skipped then.
        var json = JsonSerializer.Serialize(release with { RequestedChapterIds = [] });
        var emptied = await db.DownloadQueue.Where(q => q.Id == item.Id && q.Status == item.Status)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.ReleaseInfoJson, json), CancellationToken.None);
        // A completed row left the pages when it completed.
        if (emptied > 0 && item.Status == QueueStatus.Failed)
        {
            await BroadcastAsync(item.Id);
        }

        if (result.Queued.Count == 0)
        {
            return result.Error is null;
        }

        batches.Withdraw(item.SeriesId, item.Id, result.Queued.Count);
        await batches.QueuedAsync(item.SeriesId, series.Title, [.. result.Queued.Select(q => q.Id)], item.Origin, announce: false);
        logger.LogInformation("'{Title}' did not bring {Count} chapter(s) of series {SeriesId}; downloading them from their sources",
            item.Title, result.Queued.Count, item.SeriesId);
        return true;
    }

    /// <summary><see cref="FallBackAsync"/> for volumes that settled without it: a crash, a restart, a review.</summary>
    public async Task FallBackSettledAsync(CancellationToken ct)
    {
        var settled = await DirectReleaseService.StandingIn(db.DownloadQueue.AsNoTracking())
            .Where(q => q.Status == QueueStatus.Failed || q.Status == QueueStatus.Completed)
            .Select(q => q.Id)
            .ToListAsync(ct);
        foreach (var id in settled)
        {
            await FallBackAsync(id, ct);
        }
    }

    /// <summary>
    /// Whether the failed volume may still come: by a retry (<see cref="DownloadQueueService.RequeueEligibleFailuresAsync"/>
    /// has the same rules), or because somebody grabbed the archive again and that is on its way.
    /// </summary>
    private async Task<bool> RetriesAsync(DownloadQueueItem item, CancellationToken ct)
    {
        if (await DirectReleaseService.OnQueue(db, item.SeriesId, item.SourceMappingId, item.SourceChapterId).AnyAsync(ct))
        {
            return true;
        }

        return !await db.DownloadQueue.AnyAsync(q => q.Id > item.Id && q.Protocol == AcquisitionProtocol.Direct &&
            q.SeriesId == item.SeriesId && q.SourceMappingId == item.SourceMappingId && q.SourceChapterId == item.SourceChapterId, ct) &&
        (item.ErrorKey is null || !DownloadQueueService.PermanentErrorKeys.Contains(item.ErrorKey) &&
            !DownloadQueueService.ManualRetryOnlyErrorKeys.Contains(item.ErrorKey)) &&
        await settings.GetAsync(SettingKeys.DownloadRetryEnabled, ct) != "false" &&
        item.RetryCount < (int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), out var max) ? max : 5);
    }

    /// <summary>Several volumes in one, whatever number the name gives it.</summary>
    [GeneratedRegex(@"\bomnibus\b|\b\d-in-1\b", RegexOptions.IgnoreCase)]
    private static partial Regex Omnibus();

    private sealed record Server(int MappingId, QualityScore Score);

    private sealed record Candidate(ReleaseDto Release, ReleaseSpan Span, IReadOnlySet<int> Holds, QualityScore Score);

    private sealed class Candidates(UpgradeProfile profile, List<Candidate> all, IReadOnlyDictionary<int, Server> servers)
    {
        private readonly List<Candidate> left = [.. all
            .OrderByDescending(c => QualityScorer.Rank(profile, c.Score.Tier))
            .ThenByDescending(c => c.Score.Score)
            .ThenByDescending(c => c.Holds.Count)
            .ThenByDescending(c => c.Release.Direct!.UploadedAt)];

        /// <summary>
        /// The volume to take for a chapter and the chapters it stands in for. One that loses to their own source
        /// is out for good: judged again on what is left of it, a few chapters with a worse copy would bring it back.
        /// </summary>
        public SubstitutionStep? TakeFor(int chapterId, IReadOnlySet<int> taken)
        {
            foreach (var volume in left.Where(c => c.Holds.Contains(chapterId)).ToList())
            {
                left.Remove(volume);
                var chapters = volume.Holds.Where(id => !taken.Contains(id)).ToList();
                if (!Outranks(volume.Score, chapters))
                {
                    continue;
                }

                left.RemoveAll(c => TorrentUpgradeRules.Overlaps(c.Span, volume.Span));
                return new SubstitutionStep(volume.Release, chapters);
            }

            return null;
        }

        /// <summary>Against the best copy of the source that would serve most of them, so one better copy blocks nothing.</summary>
        private bool Outranks(QualityScore volume, IReadOnlyList<int> chapters)
        {
            var most = chapters.Select(id => servers.GetValueOrDefault(id))
                .GroupBy(s => s?.MappingId)
                .OrderByDescending(g => g.Count())
                .First();
            return most.All(s => s is null || QualityScorer.OutranksUnmeasured(profile, s.Score, volume));
        }
    }
}
