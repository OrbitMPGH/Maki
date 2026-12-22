using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>Why best quality first put a source behind every other one.</summary>
public enum SourceDemotion
{
    /// <summary>Its downloads keep failing, see <see cref="SourceReliability"/>.</summary>
    Unreliable,

    /// <summary>Its page counts look like a preview, see <see cref="SourcePageCounts"/>.</summary>
    Truncated
}

/// <summary>The order a series' downloads try its sources in, and why.</summary>
/// <param name="SeriesMode">The series' own setting; null follows <paramref name="DefaultMode"/>.</param>
/// <param name="Scores">Per mapping id, only in <see cref="SourceOrderMode.Quality"/>.</param>
/// <param name="Demoted">Per mapping id moved behind every other source whatever its score, only in <see cref="SourceOrderMode.Quality"/>.</param>
public sealed record SourceOrderResult(
    SourceOrderMode? SeriesMode,
    SourceOrderMode DefaultMode,
    IReadOnlyList<SourceMapping> Ordered,
    IReadOnlyDictionary<int, QualityScore> Scores,
    IReadOnlyDictionary<int, SourceDemotion> Demoted)
{
    public SourceOrderMode Mode => SeriesMode ?? DefaultMode;
}

/// <summary>
/// Decides which source a download tries first. In <see cref="SourceOrderMode.Manual"/> that is the
/// priority the user set. In <see cref="SourceOrderMode.Quality"/> it is <see cref="SourceRanking"/>
/// under the series' upgrade profile, scoring each source on its recent measurements
/// (<see cref="SourceQualitySamples"/>); a series with no profile is ranked under the default tier
/// order at the starter weights, so the mode still means something before any profile is picked.
/// A source this series has not measured ranks after every allowed source it has, whatever its tier:
/// the usual reason is that sampling it failed or hit a rate limit, so a guess must not beat a measurement.
/// Among the unmeasured, one is judged by its record across the library, and one never measured
/// anywhere gets the lowest measured points there are: below the reference is the norm, so scoring it
/// as average would put it ahead of nearly every source that has been measured. Whatever the
/// score, a source that keeps failing its downloads goes last (<see cref="SourceReliability"/>), and so does
/// one whose page counts look like a preview (<see cref="SourcePageCounts"/>).
/// </summary>
public class SourceOrderService(SourceRegistry registry, ChapterFileQualityService quality)
{
    public async Task<SourceOrderMode> DefaultModeAsync(MakiDbContext db, CancellationToken ct) =>
        Parse(await db.AppConfig.AsNoTracking()
            .Where(c => c.Key == SettingKeys.DownloadSourceOrder)
            .Select(c => c.Value)
            .FirstOrDefaultAsync(ct)) ?? SourceOrderMode.Manual;

    /// <summary>Best first. <paramref name="mappings"/> are the candidates the caller already filtered.</summary>
    /// <param name="force">Order under this mode whatever the series is set to, to show what switching would do.</param>
    public async Task<SourceOrderResult> OrderAsync(
        MakiDbContext db, int seriesId, IReadOnlyCollection<SourceMapping> mappings, CancellationToken ct,
        SourceOrderMode? force = null)
    {
        var seriesMode = await db.Series.AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => s.SourceOrderMode)
            .FirstOrDefaultAsync(ct);
        var defaultMode = await DefaultModeAsync(db, ct);
        var manual = mappings.OrderBy(m => m.Priority).ThenBy(m => m.Id).ToList();
        if ((force ?? seriesMode ?? defaultMode) != SourceOrderMode.Quality || mappings.Count == 0)
        {
            return new SourceOrderResult(seriesMode, defaultMode, manual, new Dictionary<int, QualityScore>(),
                new Dictionary<int, SourceDemotion>());
        }

        var evaluator = await EvaluatorAsync(db, seriesId, ct);
        var estimates = await SourceQualitySamples.EstimatesAsync(db, seriesId, ct);
        var unmeasured = mappings.Where(m => !estimates.ContainsKey(m.Id)).Select(m => m.SourceName).Distinct().ToList();
        var library = unmeasured.Count == 0
            ? []
            : await SourceQualitySamples.LibraryEstimatesAsync(db, ct, SourceQualitySamples.Keep * 5, unmeasured);
        var scores = new Dictionary<int, QualityScore>();
        foreach (var mapping in mappings)
        {
            var group = ChapterFileQualityService.SiteGroup(registry.Find(mapping.SourceName));
            var candidate = evaluator.CandidateFor(mapping.SourceName, null, group, string.Empty, null, null, null, null, null);
            var estimate = estimates.GetValueOrDefault(mapping.Id)
                           ?? (library.TryGetValue(mapping.SourceName, out var known) ? known.Estimate : null);
            if (estimate is not null)
            {
                scores[mapping.Id] = evaluator.Score(estimate.Apply(candidate));
                continue;
            }

            var score = evaluator.Score(candidate);
            var (resolution, compression) = MeasuredQuality.PessimisticPoints(evaluator.Profile);
            scores[mapping.Id] = score with
            {
                Score = score.Score + resolution + compression,
                ResolutionPoints = resolution,
                CompressionPoints = compression
            };
        }

        var byId = mappings.ToDictionary(m => m.Id);
        var ranked = SourceRanking.Order(evaluator.Profile,
            mappings.Select(m => new SourceRanking.Entry(m.Id, m.Priority, scores[m.Id], estimates.ContainsKey(m.Id))));
        var demoted = await DemotedAsync(db, seriesId, mappings, ct);
        var ordered = SourceReliability.Demote([.. ranked.Select(e => byId[e.MappingId])], m => demoted.ContainsKey(m.Id));
        return new SourceOrderResult(seriesMode, defaultMode, ordered, scores, demoted);
    }

    /// <summary>
    /// <see cref="OrderAsync"/> per chapter. A chapter's web release goes ahead of every source that doesn't
    /// measure better, in either mode, unless the series itself is set to manual, its profile rules the Official
    /// tier out, or its source keeps failing or looks truncated. Reads stored links only.
    /// </summary>
    /// <param name="held">Paused or cooling-down sources, which go last.</param>
    public async Task<ChapterSourceOrder> OrderForChaptersAsync(
        MakiDbContext db, int seriesId, IReadOnlyCollection<SourceMapping> mappings, IReadOnlyCollection<int> chapterIds,
        IReadOnlySet<string>? held, CancellationToken ct)
    {
        var order = await OrderAsync(db, seriesId, mappings, ct);
        return new ChapterSourceOrder(order.Ordered, await WebReleasesAsync(db, seriesId, order, chapterIds, ct), held);
    }

    private async Task<IReadOnlyDictionary<int, ChapterSourceOrder.WebRelease>> WebReleasesAsync(
        MakiDbContext db, int seriesId, SourceOrderResult order, IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        var releases = new Dictionary<int, ChapterSourceOrder.WebRelease>();
        var sources = order.Ordered
            .Select(m => (Mapping: m, Source: registry.Find(m.SourceName)))
            .Where(s => s.Source is not null)
            .ToDictionary(s => s.Mapping.Id, s => (s.Mapping, Source: s.Source!));
        if (order.SeriesMode == SourceOrderMode.Manual || !sources.Values.Any(s => s.Source is IWebReleaseSource))
        {
            return releases;
        }

        var mappingIds = sources.Keys.ToList();
        var links = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => chapterIds.Contains(l.ChapterId) && mappingIds.Contains(l.SourceMappingId))
            .Select(l => new { l.ChapterId, l.SourceMappingId, l.SourceChapterId, l.Group })
            .ToListAsync(ct);
        var web = links.Where(l => sources[l.SourceMappingId].Source.IsWebRelease(l.SourceChapterId)).ToList();
        if (web.Count == 0)
        {
            return releases;
        }

        var evaluator = await EvaluatorAsync(db, seriesId, ct);
        var profile = evaluator.Profile;
        if (!QualityScorer.Allows(profile, QualityTier.Official))
        {
            return releases;
        }

        var demoted = order.Mode == SourceOrderMode.Quality
            ? order.Demoted
            : await DemotedAsync(db, seriesId, [.. order.Ordered], ct);
        var estimates = await SourceQualitySamples.EstimatesByReleaseAsync(db, registry, seriesId, ct);
        var now = DateTime.UtcNow;
        var byChapter = links.ToLookup(l => l.ChapterId);
        foreach (var link in web.Where(l => !demoted.ContainsKey(l.SourceMappingId)))
        {
            var score = Score(link.SourceMappingId, link.SourceChapterId, link.Group, reliable: false);
            // Nothing can be shown to measure better than a copy that has not been measured.
            var beatenBy = byChapter[link.ChapterId].Where(other =>
                score is not null &&
                other.SourceMappingId != link.SourceMappingId && !demoted.ContainsKey(other.SourceMappingId) &&
                Score(other.SourceMappingId, other.SourceChapterId, other.Group, reliable: true) is { } theirs &&
                QualityScorer.Allows(profile, theirs.Tier) &&
                // Whichever copy the profile would swap the other for wins at once, so neither is fetched twice.
                (Replaces(score, theirs) || theirs.Score > score.Score && !Replaces(theirs, score)));
            releases.TryAdd(link.ChapterId, new(link.SourceMappingId, beatenBy.Select(l => l.SourceMappingId).ToHashSet()));
        }

        return releases;

        bool Replaces(QualityScore current, QualityScore candidate) =>
            QualityScorer.IsUpgrade(profile, current, null, trusted: false, candidate, candidateWidth: 1, null);

        QualityScore? Score(int mappingId, string sourceChapterId, string? group, bool reliable)
        {
            var (mapping, source) = sources[mappingId];
            var estimate = estimates.GetValueOrDefault((mappingId, source.IsWebRelease(sourceChapterId)));
            return estimate is null || (reliable && !estimate.IsReliable(now))
                ? null
                : evaluator.Score(estimate.Apply(evaluator.CandidateFor(mapping.SourceName, sourceChapterId,
                    group ?? ChapterFileQualityService.SiteGroup(source), string.Empty, null, null, null, null, null)));
        }
    }

    /// <summary>The series' own profile, or the default tier order at the starter weights when it has none.</summary>
    internal async Task<UpgradeEvaluator> EvaluatorAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        await new UpgradeEvaluationService(db, quality).ForSeriesAsync(seriesId, ct)
        ?? new UpgradeEvaluator(DefaultProfile(), [], quality);

    /// <summary>The mappings that go last whatever they score, and why.</summary>
    internal static async Task<Dictionary<int, SourceDemotion>> DemotedAsync(
        MakiDbContext db, int seriesId, IReadOnlyCollection<SourceMapping> mappings, CancellationToken ct)
    {
        var outcomes = await OutcomesAsync(db, mappings, ct);
        var truncated = SourcePageCounts.Truncated(await SourceQualitySamples.OfChapters(db).AsNoTracking()
            .Where(q => q.SeriesId == seriesId && q.PageCount > 0)
            .Select(q => new SourcePageCounts.Sample(q.SourceMappingId, q.ChapterId, q.PageCount, q.MedianWidth, q.MedianHeight))
            .ToListAsync(ct));
        var demoted = new Dictionary<int, SourceDemotion>();
        foreach (var mapping in mappings)
        {
            if (SourceReliability.IsUnreliable(outcomes[mapping.Id]))
            {
                demoted[mapping.Id] = SourceDemotion.Unreliable;
            }
            else if (truncated.Contains(mapping.Id))
            {
                demoted[mapping.Id] = SourceDemotion.Truncated;
            }
        }

        return demoted;
    }

    /// <summary>
    /// How each mapping's downloads have gone over the reliability window: on this series once that record
    /// says something (enough failures to judge, or more downloads that worked than failed), otherwise
    /// across the library, so a source that fails everywhere is not trusted on a series where it has
    /// only failed once or twice yet. Failures are the attempts logged in <see cref="SourceFailure"/>,
    /// not Failed queue rows, which a failover or a retry moves off the source that failed.
    /// </summary>
    private static async Task<Dictionary<int, SourceReliability.Outcome>> OutcomesAsync(
        MakiDbContext db, IReadOnlyCollection<SourceMapping> mappings, CancellationToken ct)
    {
        var names = mappings.Select(m => m.SourceName).Distinct().ToList();
        var since = DateTime.UtcNow - SourceReliability.Window;
        var failed = await db.SourceFailures.AsNoTracking()
            .Where(f => f.OccurredAtUtc >= since && names.Contains(f.SourceMapping!.SourceName))
            .GroupBy(f => new { f.SourceMappingId, f.SourceMapping!.SourceName })
            .Select(g => new Tally(g.Key.SourceMappingId, g.Key.SourceName, 0, g.Count()))
            .ToListAsync(ct);
        var completed = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status == QueueStatus.Completed && q.CompletedAt >= since &&
                        q.SourceMapping != null && names.Contains(q.SourceMapping.SourceName))
            .GroupBy(q => new { SourceMappingId = q.SourceMappingId!.Value, q.SourceMapping!.SourceName })
            .Select(g => new Tally(g.Key.SourceMappingId, g.Key.SourceName, g.Count(), 0))
            .ToListAsync(ct);
        List<Tally> counts = [.. failed, .. completed];

        static SourceReliability.Outcome Sum(IEnumerable<Tally> tallies) =>
            tallies.Aggregate(new SourceReliability.Outcome(0, 0), (sum, t) => new(sum.Completed + t.Completed, sum.Failed + t.Failed));

        var result = new Dictionary<int, SourceReliability.Outcome>();
        foreach (var mapping in mappings)
        {
            var here = Sum(counts.Where(c => c.MappingId == mapping.Id));
            result[mapping.Id] = here.Failed >= SourceReliability.MinFailures || here.Completed > here.Failed
                ? here
                : Sum(counts.Where(c => c.SourceName == mapping.SourceName));
        }

        return result;
    }

    private sealed record Tally(int MappingId, string SourceName, int Completed, int Failed);

    public static SourceOrderMode? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "manual" => SourceOrderMode.Manual,
        "quality" => SourceOrderMode.Quality,
        _ => null
    };

    public static string Name(SourceOrderMode mode) => mode == SourceOrderMode.Quality ? "quality" : "manual";

    private static UpgradeProfile DefaultProfile()
    {
        var profile = new UpgradeProfile
        {
            ResolutionWeight = UpgradeProfileSeeder.MeasuredWeight,
            CompressionWeight = UpgradeProfileSeeder.MeasuredWeight
        };
        UpgradeProfileDefaults.Normalise(profile);
        return profile;
    }
}
