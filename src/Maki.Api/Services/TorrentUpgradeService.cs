using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Inbox;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Scrobbling;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <param name="Parsed">The title as the verdict read it: a trailing chapter number is already in the span.</param>
/// <param name="WholeSeries">A digital pack naming no span, judged against every chapter of the series.</param>
/// <param name="Language">The one chapter language the verdict judged.</param>
/// <param name="RivalTitle">The related work the title named better than this series, when that is why it did not match.</param>
public sealed record TorrentCandidateView(ReleaseDto Release, ParsedReleaseTitle Parsed, bool TitleMatched,
    QualityTier Tier, int Score, SpanVerdict Verdict, bool WholeSeries = false, string? Language = null,
    string? RivalTitle = null);

/// <summary>The shape of <see cref="TorrentProposal.SpanJson"/>.</summary>
public sealed record StoredReleaseSpan(NumberRange? Volumes, IReadOnlyList<NumberRange>? ChapterSegments, bool WholeSeries = false)
{
    public ReleaseSpan ToSpan() => new(Volumes, ChapterSegments ?? []);
}

/// <param name="Grabbed">The queue item an auto-grab created.</param>
/// <param name="ProposalId">The pending proposal the search left.</param>
/// <param name="Reason">A <see cref="VolumeSearchReasons"/> code, or null when the search ran.</param>
public sealed record SeriesVolumeSearchResult(bool Searched, int ResultCount, int? Grabbed, int? ProposalId, string? Reason);

public static class VolumeSearchReasons
{
    public const string Disabled = "not_eligible_disabled";
    public const string NoProfile = "not_eligible_no_profile";
    public const string ProfileDisabled = "not_eligible_profile_disabled";
    public const string Cutoff = "not_eligible_cutoff";
    public const string NothingBelowCutoff = "not_eligible_nothing_below_cutoff";
    public const string PendingProposal = "not_eligible_pending_proposal";
    public const string Incognito = "not_eligible_incognito";
    public const string NoIndexer = "not_eligible_no_indexer";
    public const string Recent = "not_eligible_recent";
    public const string NotFound = "not_eligible_not_found";
    public const string SearchFailed = "search_failed";
    public const string GrabFailed = "grab_failed";
}

/// <summary>The instance settings a volume search reads, loaded once per job run rather than per series.</summary>
public sealed record VolumeSearchSettings(UpgradeOptions Options, bool IndexerConfigured, bool ClientConfigured = true);

public enum ProposalActionError
{
    None,
    NotFound,
    Resolved,

    /// <summary>Automatic approval only: the release, judged against the library now, no longer upgrades or adds anything.</summary>
    NoLongerNeeded
}

/// <summary>The per-chapter rules a torrent release is judged by, shared by the search and the import plan.</summary>
public static class TorrentUpgradeRules
{
    /// <param name="provenance"><c>torrent:{indexer}</c> or <c>direct:{source}</c>, as the imported file's source reads.</param>
    public static QualityCandidate Candidate(string title, string provenance, string? group, bool isVolume) => new(
        QualityTierResolver.Resolve(null, title, title, isVolume),
        provenance, null, group, title, null, null, null, null, null);

    /// <summary>
    /// Whether a release Maki approved itself may take this chapter off its file: the release is at least
    /// as good as the file (<see cref="QualityScorer.IsUnmeasuredAtLeastAsGood"/>). A file the profile
    /// cannot score keeps its chapter.
    /// </summary>
    public static bool AtLeastAsGood(UpgradeEvaluator evaluator, Chapter chapter, ChapterFile file, QualityScore candidate) =>
        evaluator.Evaluate(file, chapter.Language) is { } current &&
        QualityScorer.IsUnmeasuredAtLeastAsGood(evaluator.Profile, current.Score, file.Trusted, candidate);

    /// <summary>
    /// A chapter with a file is an upgrade when the profile would take the release over it. Nothing is
    /// measured before the download, so the file's measured points are left out of the comparison
    /// rather than counted against a release that has none; the post-download guard checks the pages.
    /// A chapter without a file is only ever classified, never wanted by this. One read file cleanup is
    /// about to delete (<paramref name="removalScheduled"/>) is never an upgrade.
    /// </summary>
    public static ChapterSpanState StateOf(UpgradeEvaluator evaluator, Chapter chapter, ChapterFile? file, QualityScore candidate,
        bool removalScheduled = false)
    {
        if (file is null)
        {
            return chapter.Wanted && chapter.FileRemovedAt == null ? ChapterSpanState.Missing : ChapterSpanState.Skipped;
        }

        if (removalScheduled || file.Trusted || evaluator.Evaluate(file, chapter.Language) is not { } current)
        {
            return ChapterSpanState.AlreadyMet;
        }

        return QualityScorer.IsUnmeasuredUpgrade(evaluator.Profile, current.Score, file.Trusted, candidate)
            ? ChapterSpanState.Upgrade
            : ChapterSpanState.AlreadyMet;
    }

    /// <summary>
    /// The rows of one language: English when the series has any, otherwise the language with the most
    /// files, then the most rows, then the first code in ordinal order. Null language for no rows.
    /// </summary>
    public static (string? Language, List<Chapter> Chapters) PrimaryLanguage(List<Chapter> chapters)
    {
        var language = chapters.Any(c => ChapterFileLanguage.Of(c) == FileNameBuilder.DefaultLanguage)
            ? FileNameBuilder.DefaultLanguage
            : chapters
                .GroupBy(ChapterFileLanguage.Of, StringComparer.Ordinal)
                .OrderByDescending(g => g.Where(c => c.ChapterFileId != null).Select(c => c.ChapterFileId).Distinct().Count())
                .ThenByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key)
                .FirstOrDefault();
        return (language, [.. chapters.Where(c => ChapterFileLanguage.Of(c) == language)]);
    }

    /// <summary>
    /// Whether two releases may cover some of the same chapters. Only volumes against volumes and
    /// chapters against chapters can be told apart; an empty span (a whole-series pack, or a title that
    /// read nothing) or a volume against a chapter span counts as overlapping.
    /// </summary>
    public static bool Overlaps(ReleaseSpan a, ReleaseSpan b)
    {
        if (a.IsEmpty || b.IsEmpty)
        {
            return true;
        }

        if (a.Volumes is { } va && b.Volumes is { } vb)
        {
            return Intersect(va, vb);
        }

        if (a.ChapterSegments.Count > 0 && b.ChapterSegments.Count > 0)
        {
            return a.ChapterSegments.Any(x => b.ChapterSegments.Any(y => Intersect(x, y)));
        }

        return true;
    }

    private static bool Intersect(NumberRange x, NumberRange y) => x.Start <= y.End && y.Start <= x.End;

    /// <summary>
    /// Whether a release has seeders enough to be taken unattended (<c>upgrades.torrentMinSeeders</c>).
    /// A release whose indexer reports no count passes; one with none never does, whatever the setting.
    /// </summary>
    public static bool EnoughSeeders(int? seeders, int minSeeders) => seeders is not { } count || count >= Math.Max(1, minSeeders);

    /// <summary>
    /// The release the volume search may take unattended: the first auto-grab in ranking order that has
    /// enough seeders (or does not say) and does not overlap a torrent still in flight for the series.
    /// </summary>
    public static TorrentCandidateView? AutoGrabPick(
        IEnumerable<TorrentCandidateView> ranked, IReadOnlyList<ReleaseSpan> inFlight,
        int minSeeders = UpgradeOptions.DefaultMinSeeders) =>
        ranked.FirstOrDefault(v => v.Verdict.Outcome == SpanOutcome.AutoGrab &&
                                   EnoughSeeders(v.Release.Seeders, minSeeders) &&
                                   !inFlight.Any(span => Overlaps(span, v.Parsed.Span)));

    /// <summary>
    /// What one search may take unattended. One torrent, or the volumes a linked source lists one archive
    /// each, up to <paramref name="maxBytes"/> together: taken one per weekly search, a long series would
    /// need a year. A volume a better torrent also covers is left for a later search.
    /// </summary>
    public static List<TorrentCandidateView> AutoGrabPicks(
        IReadOnlyList<TorrentCandidateView> ranked, IReadOnlyList<ReleaseSpan> inFlight, int minSeeders, long maxBytes)
    {
        if (AutoGrabPick(ranked, inFlight, minSeeders) is not { } first)
        {
            return [];
        }

        return first.Release.Direct is null
            ? [first]
            : [first, .. MoreDirect(ranked, first, inFlight, minSeeders, maxBytes, v => v.Verdict.Outcome == SpanOutcome.AutoGrab)];
    }

    /// <summary>The direct releases after <paramref name="first"/> that overlap nothing taken and fit the size limit with it.</summary>
    public static List<TorrentCandidateView> MoreDirect(
        IReadOnlyList<TorrentCandidateView> ranked, TorrentCandidateView first, IReadOnlyList<ReleaseSpan> inFlight,
        int minSeeders, long maxBytes, Func<TorrentCandidateView, bool> allowed)
    {
        var more = new List<TorrentCandidateView>();
        var taken = new List<ReleaseSpan>([.. inFlight, first.Parsed.Span]);
        var left = maxBytes - first.Release.Size;
        foreach (var view in ranked.SkipWhile(v => !ReferenceEquals(v, first)).Skip(1).Where(allowed))
        {
            if (taken.Any(span => Overlaps(span, view.Parsed.Span)))
            {
                continue;
            }

            if (view.Release.Direct is null)
            {
                if (EnoughSeeders(view.Release.Seeders, minSeeders))
                {
                    taken.Add(view.Parsed.Span);
                }
            }
            else if (view.Release.Size <= left)
            {
                more.Add(view);
                taken.Add(view.Parsed.Span);
                left -= view.Release.Size;
            }
        }

        return more;
    }

    /// <summary>
    /// Best score first. At the same score a source's own archives come before torrents, in volume order: they
    /// need no seeders and no client. A torrent covering more chapters than all of them together still leads.
    /// Without any, the best seeded torrent does.
    /// </summary>
    public static List<TorrentCandidateView> Rank(IEnumerable<TorrentCandidateView> views)
    {
        static int Useful(TorrentCandidateView v) => v.Verdict.UpgradeCount + v.Verdict.MissingCount;

        var ranked = new List<TorrentCandidateView>();
        foreach (var level in views.GroupBy(v => v.Score).OrderByDescending(g => g.Key))
        {
            var torrents = level.Where(v => v.Release.Direct is null)
                .OrderByDescending(v => v.Release.Seeders ?? 0).ToList();
            var direct = level.Where(v => v.Release.Direct is not null)
                .OrderBy(v => v.Parsed.Span.Volumes?.Start ?? decimal.MaxValue)
                .ThenBy(v => v.Parsed.Span.Volumes?.End ?? decimal.MaxValue)
                .ToList();
            var distinct = new List<TorrentCandidateView>();
            foreach (var view in direct.Where(v => v.Verdict.Outcome != SpanOutcome.Ignore))
            {
                if (!distinct.Any(d => Overlaps(d.Parsed.Span, view.Parsed.Span)))
                {
                    distinct.Add(view);
                }
            }

            var together = distinct.Sum(Useful);
            ranked.AddRange(torrents.Where(t => Useful(t) > together));
            ranked.AddRange(direct);
            ranked.AddRange(torrents.Where(t => Useful(t) <= together));
        }

        return ranked;
    }
}

/// <summary>
/// The chapters without a file a search may count as missing: the wanted ones no source lists, so a
/// chapter a scraper can fetch stays with the scrapers. Empty for a series that knows no chapters and
/// has no source to list them. <see cref="Upgrades"/> false keeps every file from reading as an
/// upgrade, for a search that runs while the upgrade switches are off.
/// </summary>
public sealed record MissingScope(IReadOnlySet<int> ChapterIds, bool Upgrades = true);

/// <summary>
/// Finds torrent volume releases that would replace a series' below-cutoff files, and grabs them or
/// proposes them. Chapters without a file are only ever counted: a volume that would add chapters the
/// user does not have becomes a proposal, and <see cref="Chapter.Wanted"/> is never written. The
/// missing search (<c>upgrades.missingSearch</c>) runs the same search for wanted chapters no source
/// lists, which nothing else would ever fetch.
/// </summary>
public class TorrentUpgradeService(
    MakiDbContext db,
    UpgradeEvaluationService evaluation,
    ReleaseService releases,
    InboxService inbox,
    IAppSettings settings,
    TimeProvider time,
    RivalTitleProvider rivalTitles,
    ILogger<TorrentUpgradeService> logger,
    SourceRegistry? sources = null,
    SourceAvailability? availability = null,
    DirectReleaseService? directReleases = null)
{
    public static readonly TimeSpan SearchInterval = TimeSpan.FromDays(7);

    /// <summary>How soon a series whose search or grab failed is tried again, instead of waiting out the interval.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromDays(1);
    private const int MaxPlaceholders = 2000;

    /// <param name="judgeAdditions">
    /// Judge a release that only adds chapters, and propose a volume release whose volumes cannot be
    /// placed, instead of ignoring both. A new series' volume-first search does, and with "volume first"
    /// on so do the searches someone runs by hand. Otherwise only the missing search judges additions,
    /// and only of the chapters no source lists (<paramref name="missing"/>).
    /// </param>
    /// <param name="missing">Narrows what counts as missing to the chapters no source lists; null counts every one.</param>
    public async Task<IReadOnlyList<TorrentCandidateView>> EvaluateAsync(
        int seriesId, IReadOnlyList<ReleaseDto> found, CancellationToken ct, bool judgeAdditions = false,
        MissingScope? missing = null)
    {
        var series = await db.Series.AsNoTracking().Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null || found.Count == 0)
        {
            return [];
        }

        var evaluator = await evaluation.ForSeriesAsync(seriesId, ct);
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        var library = evaluator is null ? null : await LibraryAsync(series, ct, missing);
        var fileLanguages = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => c.Language)
            .Distinct()
            .ToListAsync(ct);
        var ourTitles = ReleaseTitleMatcher.Titles(series.Title, series.OriginalTitle, series.AltTitles);
        var rivals = await rivalTitles.ForAsync(db, series, ourTitles, ct);
        var direct = found.Any(r => r.Direct is not null)
            ? await DirectJudgeAsync(series, evaluator, options, missing, judgeAdditions, ct)
            : null;

        var views = new List<TorrentCandidateView>();
        foreach (var release in found)
        {
            if (release.Direct is not null)
            {
                views.Add(await direct!(release));
                continue;
            }

            var (parsed, trailing) = WithTrailingChapter(ReleaseTitleParser.Parse(release.Title), ourTitles);
            var match = ReleaseTitleMatcher.Match(parsed, ourTitles, rivals);
            var matched = match.Matched;
            if (match.Rival is not null)
            {
                logger.LogDebug("Release {Release} names {Rival} rather than series {SeriesId}",
                    release.Title, match.Rival, seriesId);
            }
            var wholeSeries = parsed.Span.IsEmpty && parsed.IsDigital && matched;
            var markersOff = parsed.Span.IsEmpty &&
                             !ReleaseTitleParser.Parse(release.Title, NameParsingProfile.AllLanguages).Span.IsEmpty;
            var candidate = TorrentUpgradeRules.Candidate(release.Title, $"torrent:{release.Indexer}", parsed.Group,
                parsed.Span.Volumes is not null || wholeSeries);
            if (evaluator is null || library is null)
            {
                views.Add(new TorrentCandidateView(release, parsed, matched, candidate.Tier, 0,
                    WithMarkersOff(new SpanVerdict(SpanOutcome.Ignore, [SpanVerdictReasons.NoProfile], 0, 0, 0, 0, 0, []), markersOff),
                    wholeSeries, RivalTitle: match.Rival));
                continue;
            }

            var score = evaluator.Score(candidate);
            var (chapters, mappingKnown) = wholeSeries
                ? (library.All(evaluator, score), true)
                : library.Covered(parsed.Span, evaluator, score);
            var verdict = SpanVerdicts.Evaluate(new SpanVerdictInput(parsed.Span, matched, mappingKnown, chapters,
                release.Size, options.TorrentAutoGrabMaxBytes, options.VolumeMissingTolerance, wholeSeries, judgeAdditions));
            if (trailing)
            {
                verdict = verdict.AtMostProposal(SpanVerdictReasons.TrailingNumber);
            }

            verdict = WithMarkersOff(WithRival(verdict, match.Rival), markersOff);
            verdict = ReleaseLanguage.Judge(fileLanguages, release.Title) switch
            {
                { Ignore: true } judged => verdict with { Outcome = SpanOutcome.Ignore, Reasons = [judged.Reason] },
                { } judged => verdict.AtMostProposal(judged.Reason),
                null => verdict
            };

            views.Add(new TorrentCandidateView(release, parsed, matched, candidate.Tier, score.Score, verdict, wholeSeries,
                library.Language, match.Rival));
        }

        return views;
    }

    /// <summary>
    /// Judges the archives a linked source lists. The mapping says which series they are and the catalogue
    /// which volumes and language, so the title is not asked. Where the archive's chapter numbers are known to
    /// be the series' own, it covers exactly those chapters; otherwise it is judged by its volumes, like a torrent.
    /// </summary>
    private async Task<Func<ReleaseDto, Task<TorrentCandidateView>>> DirectJudgeAsync(
        Series series, UpgradeEvaluator? evaluator, UpgradeOptions options, MissingScope? missing, bool judgeAdditions,
        CancellationToken ct)
    {
        var contents = (await new SourceReleaseCatalogue(db).ForSeriesAsync(series.Id, ct))
            .ToDictionary(c => (c.Key.SourceMappingId, c.Key.Path), c => (c.Key.Markers, Verdict: c.Value));
        var languages = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == series.Id)
            .Select(c => new { c.Language, OnFile = c.ChapterFileId != null })
            .Distinct()
            .ToListAsync(ct);
        var known = (languages.Any(l => l.OnFile) ? languages.Where(l => l.OnFile) : languages)
            .Select(l => string.IsNullOrWhiteSpace(l.Language) ? FileNameBuilder.DefaultLanguage : l.Language)
            .ToList();
        var libraries = new Dictionary<string, LibraryState>(StringComparer.Ordinal);

        return async release =>
        {
            var direct = release.Direct!;
            var span = direct.SpanOf(release.Title);
            var parsed = ReleaseTitleParser.Parse(release.Title) with { Span = span };
            var candidate = TorrentUpgradeRules.Candidate(release.Title, DirectRelease.ProvenanceOf(direct.Source),
                parsed.Group, span.Volumes is not null);
            if (evaluator is null)
            {
                return new TorrentCandidateView(release, parsed, true, candidate.Tier, 0,
                    new SpanVerdict(SpanOutcome.Ignore, [SpanVerdictReasons.NoProfile], 0, 0, 0, 0, 0, []));
            }

            if (!libraries.TryGetValue(direct.Language, out var library))
            {
                libraries[direct.Language] = library = await LibraryAsync(series, ct, missing, language: direct.Language);
            }

            var score = evaluator.Score(candidate);
            var (markers, judged) = contents.GetValueOrDefault((direct.MappingId, direct.Path), ([], ReleaseVerdict.Unread));
            var (chapters, mappingKnown) = judged == ReleaseVerdict.Confirmed && span.Volumes is { } volumes
                ? (library.Holding(markers, volumes, evaluator, score), true)
                : library.Covered(span, evaluator, score);
            var verdict = SpanVerdicts.Evaluate(new SpanVerdictInput(span, true, mappingKnown, chapters,
                release.Size, options.TorrentAutoGrabMaxBytes, options.VolumeMissingTolerance, MissingOnlyOk: judgeAdditions));
            if (judged == ReleaseVerdict.Ambiguous)
            {
                verdict = verdict.AtMostProposal(SpanVerdictReasons.ContentsAmbiguous);
            }

            if (known.Count > 0 && !known.Any(l => SourceLanguages.Same(l, direct.Language)))
            {
                verdict = verdict with { Outcome = SpanOutcome.Ignore, Reasons = [SpanVerdictReasons.LanguageMismatch] };
            }
            else if (known.Count == 0 && !SourceLanguages.Same(direct.Language, SourceLanguages.Default))
            {
                verdict = verdict.AtMostProposal(SpanVerdictReasons.LanguageUnknown);
            }

            return new TorrentCandidateView(release, parsed, true, candidate.Tier, score.Score, verdict,
                Language: library.Language ?? direct.Language);
        };
    }

    /// <summary>Names the reason a title did not match when a related work is the one it names.</summary>
    private static SpanVerdict WithRival(SpanVerdict verdict, string? rival) =>
        rival is not null && verdict.Reasons.Contains(SpanVerdictReasons.TitleUncertain)
            ? verdict with
            {
                Reasons = [.. verdict.Reasons.Select(r => r == SpanVerdictReasons.TitleUncertain ? SpanVerdictReasons.TitleRelatedSeries : r)]
            }
            : verdict;

    /// <summary>Tells the results page a release would read with a marker language that is switched off.</summary>
    private static SpanVerdict WithMarkersOff(SpanVerdict verdict, bool markersOff) =>
        markersOff ? verdict with { Reasons = [.. verdict.Reasons, SpanVerdictReasons.MarkersOff] } : verdict;

    /// <summary>
    /// A number ending the release title is a chapter unless the series' own title ends in it
    /// ("Mob Psycho 100"). As a chapter, the title without it joins the candidates the matcher sees.
    /// Such a guess is never enough to grab on its own, so the caller caps the verdict at a proposal.
    /// </summary>
    private static (ParsedReleaseTitle Parsed, bool Trailing) WithTrailingChapter(ParsedReleaseTitle parsed,
        IReadOnlyList<string> titles)
    {
        if (parsed.TrailingNumber is not { } number || parsed.TitleWithoutTrailingNumber is not { } stripped)
        {
            return (parsed, false);
        }

        if (titles.Any(t => EndsWithNumber(t, number)))
        {
            return (parsed, false);
        }

        return (parsed with
        {
            TitleCandidates = [.. parsed.TitleCandidates, stripped],
            Span = parsed.Span with { ChapterSegments = [.. parsed.Span.ChapterSegments, new NumberRange(number, number)] }
        }, true);
    }

    private static bool EndsWithNumber(string? title, decimal number)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var last = ScrobbleMatching.NormalizeTitle(title).Split(' ')[^1];
        return decimal.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value == number;
    }

    /// <summary>
    /// Leaves a pending proposal for the release, or refreshes the one already pending. Null when the
    /// user dismissed this release before or already grabbed it.
    /// </summary>
    public async Task<TorrentProposal?> ProposeAsync(
        int seriesId, TorrentCandidateView best, CancellationToken ct, bool volumeFirst = false)
    {
        var release = best.Release with { Parsed = null };
        var row = await db.TorrentProposals.FirstOrDefaultAsync(p => p.SeriesId == seriesId && p.ReleaseGuid == release.Guid, ct);
        if (row is { Status: TorrentProposalStatus.Dismissed or TorrentProposalStatus.Accepted } &&
            DirectReleaseService.StillDecided(row.ReleaseInfoJson, release.Direct))
        {
            return null;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var fresh = row is null || row.Status != TorrentProposalStatus.Pending;
        if (row is null)
        {
            row = new TorrentProposal { SeriesId = seriesId, ReleaseGuid = release.Guid };
            db.TorrentProposals.Add(row);
        }

        var verdict = best.Verdict;
        row.ReleaseInfoJson = JsonSerializer.Serialize(release, QualitySnapshot.Json);
        row.Title = release.Title;
        row.Indexer = release.Indexer;
        row.SizeBytes = release.Size;
        row.SpanJson = JsonSerializer.Serialize(new StoredReleaseSpan(best.Parsed.Span.Volumes,
            best.Parsed.Span.ChapterSegments, best.WholeSeries), QualitySnapshot.Json);
        row.ReasonsJson = JsonSerializer.Serialize(verdict.Reasons);
        row.UpgradeCount = verdict.UpgradeCount;
        row.AlreadyMetCount = verdict.AlreadyMetCount;
        row.SkippedCount = verdict.SkippedCount;
        row.MissingCount = verdict.MissingCount;
        row.UnknownCount = verdict.UnknownCount;
        row.Score = best.Score;
        row.Status = TorrentProposalStatus.Pending;
        row.QueueItemId = null;
        row.ResolvedByUserId = null;
        row.ResolvedAtUtc = null;
        if (fresh)
        {
            row.CreatedAtUtc = now;
        }

        row.VolumeFirst = volumeFirst || (!fresh && row.VolumeFirst);

        await db.SaveChangesAsync(ct);
        if (fresh)
        {
            inbox.RaiseForSeries(InboxEventType.TorrentProposalPending, new InboxMessage(
                Key: "inbox.upgrade.torrentProposal",
                Params: InboxMessage.Args(new
                {
                    replaced = verdict.ReplacedFileIds.Count,
                    missing = verdict.MissingCount,
                    sizeBytes = release.Size
                }),
                SeriesId: seriesId,
                Url: $"/series/{seriesId}?tab=chapters"), seriesId);
        }

        return row;
    }

    /// <summary>
    /// One search for the series, of the indexer and its linked sources' archives, then the best auto-grab is queued or the best proposal left.
    /// The manual trigger ignores the weekly interval and passes <paramref name="ignoreGlobalSwitch"/>
    /// so an admin can try a series with the instance switches off; the job passes neither.
    /// </summary>
    /// <param name="run">The job's settings, read once per run; null reads them here.</param>
    /// <param name="volumeFirst">
    /// The search a new series with no files gets with "volume first" on: right after its sources are
    /// matched, or from the job for a bulk add. It follows the upgrade eligibility like the manual search
    /// (instance switches ignored, so with them off it only proposes), and what it leaves holds source
    /// downloads back (<see cref="VolumeFirstGate"/>).
    /// </param>
    /// <param name="missing">
    /// With <c>upgrades.missingSearch</c> on, also look for the wanted chapters no source lists
    /// (<see cref="MissingScopeAsync"/>). That part ignores the upgrade switches, which then only decide
    /// whether files count as upgrades.
    /// </param>
    public async Task<SeriesVolumeSearchResult> SearchSeriesAsync(
        int seriesId, CancellationToken ct, bool respectInterval = false, bool ignoreGlobalSwitch = false,
        VolumeSearchSettings? run = null, bool volumeFirst = false, bool missing = false)
    {
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null)
        {
            return NotEligible(VolumeSearchReasons.NotFound);
        }

        run ??= await LoadSettingsAsync(ct);
        var options = run.Options;
        var evaluator = await evaluation.ForSeriesAsync(seriesId, ct);
        // Someone searching by hand with volume first on also wants releases that only add chapters.
        var judgeAll = volumeFirst || (ignoreGlobalSwitch && await VolumeFirstOnAsync(ct));
        var scope = missing && options.MissingSearch && !judgeAll
            ? await MissingScopeAsync(series, run, evaluator, ignoreGlobalSwitch, ct)
            : null;
        var judgeAdditions = judgeAll || scope is not null;
        var eligible = await EligibilityAsync(series, run, evaluator, respectInterval,
            ignoreGlobalSwitch || volumeFirst, judgeAdditions, scope, ct);
        if (eligible is not null)
        {
            // The weekly job would otherwise walk every such series again each day. A change that makes
            // one eligible waits out the interval, the same as a series that was searched.
            if (respectInterval && eligible is VolumeSearchReasons.Incognito or VolumeSearchReasons.NoProfile
                    or VolumeSearchReasons.ProfileDisabled or VolumeSearchReasons.Cutoff
                    or VolumeSearchReasons.NothingBelowCutoff)
            {
                await StampSearchedAsync(seriesId);
            }

            return NotEligible(eligible);
        }

        // A manual search with the instance switches off may look and propose, never grab on its own.
        // The missing search has its own switch: with the upgrade ones off it counts no upgrades instead.
        var switchesOff = (scope is null || ignoreGlobalSwitch) && (!options.Enabled || !options.VolumeSearch);

        var failed = false;
        try
        {
            ReleaseSearchResult result;
            try
            {
                result = await releases.SearchAsync(seriesId, null, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                                           && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Volume search for '{Title}' failed", series.Title);
                failed = true;
                return new SeriesVolumeSearchResult(true, 0, null, null, VolumeSearchReasons.SearchFailed);
            }

            var blocked = await BlockedGuidsAsync(seriesId, result.Releases, ct);
            var views = (await EvaluateAsync(seriesId, result.Releases, ct, judgeAdditions, scope))
                .Where(v => !blocked.Contains(v.Release.Guid))
                .Select(v => switchesOff ? v with { Verdict = v.Verdict.AtMostProposal(SpanVerdictReasons.UpgradesDisabled) } : v)
                .ToList();
            // Without a download client a torrent can only fail, which must not cost the series the volumes its source has.
            if (!run.ClientConfigured && views.Any(v => v.Release.Direct is not null))
            {
                views.RemoveAll(v => v.Release.Direct is null);
            }

            views = TorrentUpgradeRules.Rank(views);
            failed = result.IndexerFailed;

            var inFlight = await InFlightSpansAsync(seriesId, ct);
            int? grabbed = null;
            foreach (var grab in TorrentUpgradeRules.AutoGrabPicks(views, inFlight, options.TorrentMinSeeders, options.TorrentAutoGrabMaxBytes))
            {
                try
                {
                    var info = InfoFor(evaluator!, grab, null);
                    info.VolumeFirst = volumeFirst;
                    var item = await releases.GrabAsync(seriesId, grab.Release with { Parsed = null }, DownloadOrigin.Upgrade,
                        null, info.Serialize(), ct);
                    logger.LogInformation("Volume search grabbed '{Release}' for '{Title}'", grab.Release.Title, series.Title);
                    grabbed ??= item.Id;
                    failed = false;
                }
                catch (TorrentClientException ex) when (ex.Failure == TorrentClientFailure.HeldOutsideLabel)
                {
                    // The user's client setup, not an outage and not a bad release: retrying tomorrow
                    // would refuse the same upload again, so the series waits out the normal interval.
                    logger.LogWarning("Could not grab '{Release}' for '{Title}': {Reason}. Move it to Maki's category or remove it from the client",
                        grab.Release.Title, series.Title, ex.Message);
                    return new SeriesVolumeSearchResult(true, result.Releases.Count, null, null, VolumeSearchReasons.GrabFailed);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                                               && !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not grab '{Release}' for '{Title}'", grab.Release.Title, series.Title);
                    if (grabbed is not null)
                    {
                        break;
                    }

                    failed = true;
                    return new SeriesVolumeSearchResult(true, result.Releases.Count, null, null, VolumeSearchReasons.GrabFailed);
                }
            }

            if (grabbed is not null)
            {
                return new SeriesVolumeSearchResult(true, result.Releases.Count, grabbed, null, null);
            }

            // A search with the switches off marks every release upgrades_disabled, which the rule never allows.
            bool Approvable(TorrentCandidateView v) =>
                options.AutoApprove && v.Verdict.Outcome == SpanOutcome.Proposal &&
                ProposalAutoApproval.Allows(v.Verdict.Reasons, v.Release.Size, v.Parsed.IsDigital, options.AutoApproveMaxBytes) &&
                TorrentUpgradeRules.EnoughSeeders(v.Release.Seeders, options.TorrentMinSeeders);

            foreach (var proposal in views.Where(v => v.Verdict.Outcome == SpanOutcome.Proposal))
            {
                if (await ProposeAsync(seriesId, proposal, ct, volumeFirst) is { } row)
                {
                    if (Approvable(proposal) && await TryAutoApproveAsync(row, series.Title, ct) is { } approvedItem)
                    {
                        failed = false;
                        if (proposal.Release.Direct is not null)
                        {
                            foreach (var more in TorrentUpgradeRules.MoreDirect(views, proposal, inFlight,
                                         options.TorrentMinSeeders, options.AutoApproveMaxBytes, Approvable))
                            {
                                if (await ProposeAsync(seriesId, more, ct, volumeFirst) is { } next &&
                                    await TryAutoApproveAsync(next, series.Title, ct) is null)
                                {
                                    break;
                                }
                            }
                        }

                        return new SeriesVolumeSearchResult(true, result.Releases.Count, approvedItem, null, null);
                    }

                    return new SeriesVolumeSearchResult(true, result.Releases.Count, null, row.Id, null);
                }
            }

            return new SeriesVolumeSearchResult(true, result.Releases.Count, null, null, null);
        }
        finally
        {
            // An indexer or download client outage must not push the series out by the whole interval.
            await StampSearchedAsync(seriesId, failed ? RetryAfterFailure - SearchInterval : TimeSpan.Zero);
        }
    }

    /// <summary>
    /// The highest chapter number a release covers in the series, so volume first holds only those and
    /// lets later chapters download. Null when that cannot be told (no span, or volumes the series
    /// cannot place), which holds every chapter.
    /// </summary>
    /// <param name="direct">The release when a linked source has it, whose archive may say which chapters it holds.</param>
    public async Task<decimal?> CoveredThroughAsync(
        int seriesId, string releaseTitle, CancellationToken ct, DirectRelease? direct = null)
    {
        if (direct is not null)
        {
            var (release, judged) = (await new SourceReleaseCatalogue(db).ForSeriesAsync(seriesId, ct))
                .FirstOrDefault(r => r.Key.SourceMappingId == direct.MappingId && r.Key.Path == direct.Path);
            if (release is not null && judged == ReleaseVerdict.Confirmed)
            {
                return release.Markers.Max();
            }
        }

        var span = direct?.SpanOf(releaseTitle) ?? ReleaseTitleParser.Parse(releaseTitle).Span;
        if (span.IsEmpty)
        {
            return null;
        }

        var series = await db.Series.AsNoTracking().Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        return series is null ? null : (await LibraryAsync(series, ct, judgesFiles: false)).Through(span);
    }

    public async Task<VolumeSearchSettings> LoadSettingsAsync(CancellationToken ct) => new(
        await UpgradeOptions.LoadAsync(settings, ct),
        (await IndexerSettingsStore.LoadAsync(settings, ct)).IsConfigured,
        !string.IsNullOrWhiteSpace((await DownloadClientSettingsStore.LoadAsync(settings, ct)).Url));

    /// <summary>Whether the series has anything to search: the indexer, or a linked source that lists archives.</summary>
    private async Task<bool> SearchableAsync(int seriesId, VolumeSearchSettings run, CancellationToken ct) =>
        run.IndexerConfigured || (directReleases is not null && await directReleases.CanServeAsync(seriesId, ct));

    /// <param name="offset">Added to now; negative values make the series eligible again sooner.</param>
    private Task StampSearchedAsync(int seriesId, TimeSpan offset = default)
    {
        var stamp = time.GetUtcNow().UtcDateTime + offset;
        return db.Series.Where(s => s.Id == seriesId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastVolumeSearchUtc, stamp), CancellationToken.None);
    }

    /// <summary>Queues the proposal's release with the verdict as it reads against the library now.</summary>
    public async Task<(int? QueueItemId, ProposalActionError Error)> GrabProposalAsync(
        int proposalId, int? userId, CancellationToken ct, bool autoApproved = false)
    {
        var row = await db.TorrentProposals.FirstOrDefaultAsync(p => p.Id == proposalId, ct);
        if (row is null)
        {
            return (null, ProposalActionError.NotFound);
        }

        if (row.Status != TorrentProposalStatus.Pending)
        {
            return (null, ProposalActionError.Resolved);
        }

        var release = JsonSerializer.Deserialize<ReleaseDto>(row.ReleaseInfoJson, QualitySnapshot.Json)!;
        var evaluator = await evaluation.ForSeriesAsync(row.SeriesId, ct);
        var (judgeAdditions, missing) = await AdditionsAsync(row.SeriesId, row.VolumeFirst, ct);
        var view = (await EvaluateAsync(row.SeriesId, [release], ct, judgeAdditions, missing)).FirstOrDefault();
        // The stored reasons are from when it was proposed; since then its chapters may have been read
        // (upgrades.unreadOnly), upgraded another way, or put on course for read file cleanup.
        if (autoApproved && view?.Verdict.Reasons.Contains(SpanVerdictReasons.NothingToUpgrade) == true)
        {
            return (null, ProposalActionError.NoLongerNeeded);
        }

        var info = evaluator is not null && view is not null
            ? InfoFor(evaluator, view, row.Id)
            : new TorrentUpgradeInfo { ProposalId = row.Id, Reasons = [SpanVerdictReasons.NoProfile] };
        info.AutoApproved = autoApproved;
        info.VolumeFirst = row.VolumeFirst;

        DownloadQueueItem item;
        try
        {
            item = await releases.GrabAsync(row.SeriesId, release, DownloadOrigin.Upgrade, userId, info.Serialize(), ct);
        }
        catch (ReleaseRefusedException ex) when (ex.Key is ReleaseRefusedException.DirectGone or ReleaseRefusedException.DirectChanged)
        {
            // Nobody can take this upload any more, and a pending proposal keeps the series from being searched.
            row.Status = TorrentProposalStatus.Expired;
            row.ResolvedAtUtc = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            throw;
        }

        row.Status = TorrentProposalStatus.Accepted;
        row.QueueItemId = item.Id;
        row.ResolvedByUserId = userId;
        row.ResolvedAtUtc = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return (item.Id, ProposalActionError.None);
    }

    /// <summary>The most proposals one sweep approves, so a long backlog does not flood the download client at once.</summary>
    public const int MaxAutoApprovalsPerSweep = 10;

    private async Task<int?> TryAutoApproveAsync(TorrentProposal row, string title, CancellationToken ct)
    {
        try
        {
            var (queueItemId, error) = await GrabProposalAsync(row.Id, null, ct, autoApproved: true);
            if (queueItemId is { } item)
            {
                logger.LogInformation("Approved '{Release}' for '{Title}' automatically", row.Title, title);
                return item;
            }

            logger.LogDebug("Proposal {Id} for '{Title}' was not approved automatically: {Error}", row.Id, title, error);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                                       && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not approve '{Release}' for '{Title}' automatically; it stays a proposal",
                row.Title, title);
            return null;
        }
    }

    /// <summary>
    /// With automatic approval on, approves the pending proposals that were left before it was switched
    /// on, or while the release was still being judged. Same rule as a fresh search; the rest keep waiting.
    /// </summary>
    public async Task<int> AutoApprovePendingAsync(CancellationToken ct)
    {
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        if (!options.AutoApprove || !options.Enabled || !options.VolumeSearch)
        {
            return 0;
        }

        var approved = 0;
        var pending = await db.TorrentProposals.AsNoTracking()
            .Where(p => p.Status == TorrentProposalStatus.Pending)
            .OrderBy(p => p.CreatedAtUtc)
            .ToListAsync(ct);
        foreach (var row in pending)
        {
            if (approved >= MaxAutoApprovalsPerSweep)
            {
                break;
            }

            var stored = StoredRelease(row.ReleaseInfoJson);
            var reasons = JsonSerializer.Deserialize<string[]>(row.ReasonsJson) ?? [];
            if (!ProposalAutoApproval.Allows(reasons, row.SizeBytes, ReleaseTitleParser.Parse(row.Title).IsDigital,
                    options.AutoApproveMaxBytes) ||
                !TorrentUpgradeRules.EnoughSeeders(stored?.Seeders, options.TorrentMinSeeders))
            {
                continue;
            }

            // Reasons stored before the language check, or before the series got files in another
            // language, say nothing about it, so the release is judged again against the files now.
            var fileLanguages = await db.Chapters.AsNoTracking()
                .Where(c => c.SeriesId == row.SeriesId && c.ChapterFileId != null)
                .Select(c => c.Language)
                .Distinct()
                .ToListAsync(ct);
            var otherLanguage = stored?.Direct is { } direct
                ? fileLanguages.Count > 0 && !fileLanguages.Any(l => SourceLanguages.Same(
                    string.IsNullOrWhiteSpace(l) ? FileNameBuilder.DefaultLanguage : l, direct.Language))
                : ReleaseLanguage.Judge(fileLanguages, row.Title) is not null;
            if (otherLanguage)
            {
                continue;
            }

            if (await TryAutoApproveAsync(row, row.Title, ct) is not null)
            {
                approved++;
            }
        }

        return approved;
    }

    public async Task<ProposalActionError> DismissAsync(int proposalId, int? userId, CancellationToken ct)
    {
        var row = await db.TorrentProposals.FirstOrDefaultAsync(p => p.Id == proposalId, ct);
        if (row is null)
        {
            return ProposalActionError.NotFound;
        }

        if (row.Status != TorrentProposalStatus.Pending)
        {
            return ProposalActionError.Resolved;
        }

        row.Status = TorrentProposalStatus.Dismissed;
        row.ResolvedByUserId = userId;
        row.ResolvedAtUtc = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return ProposalActionError.None;
    }

    /// <summary>Pending proposals older than the expiry go to Expired, which is no memo: the release may be proposed again.</summary>
    public async Task<int> ExpireAsync(int expiryDays, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var cutoff = now.AddDays(-expiryDays);
        return await db.TorrentProposals.IgnoreQueryFilters()
            .Where(p => p.Status == TorrentProposalStatus.Pending && p.CreatedAtUtc < cutoff)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.Status, TorrentProposalStatus.Expired)
                .SetProperty(p => p.ResolvedAtUtc, now), ct);
    }

    /// <summary>
    /// Series the job may search, least recently searched first: outside the weekly interval and
    /// without a pending proposal. The remaining rules are checked per series by the search itself.
    /// </summary>
    /// <param name="directOnly">Only the series with archives on a linked source, for an instance without an indexer.</param>
    public async Task<List<int>> CandidateSeriesAsync(CancellationToken ct, bool directOnly = false)
    {
        var cutoff = time.GetUtcNow().UtcDateTime - SearchInterval;
        var rows = await (directOnly ? await WithDirectReleasesAsync(ct) : db.Series.IgnoreQueryFilters())
            .Active()
            .Where(s => s.LastVolumeSearchUtc == null || s.LastVolumeSearchUtc < cutoff)
            .Where(s => !db.TorrentProposals.IgnoreQueryFilters()
                .Any(p => p.SeriesId == s.Id && p.Status == TorrentProposalStatus.Pending))
            .Select(s => new { s.Id, s.LastVolumeSearchUtc })
            .ToListAsync(ct);
        return [.. rows.OrderBy(r => r.LastVolumeSearchUtc is not null).ThenBy(r => r.LastVolumeSearchUtc).ThenBy(r => r.Id).Select(r => r.Id)];
    }

    private async Task<IQueryable<Series>> WithDirectReleasesAsync(CancellationToken ct)
    {
        List<string> usable = directReleases is null ? [] : await directReleases.UsableSourcesAsync(ct);
        return db.Series.IgnoreQueryFilters().Where(s => db.SourceReleases.IgnoreQueryFilters().Any(r =>
            r.SourceMapping!.SeriesId == s.Id && r.SourceMapping.Enabled && usable.Contains(r.SourceMapping.SourceName)));
    }

    private static SeriesVolumeSearchResult NotEligible(string reason) => new(false, 0, null, null, reason);

    private static TorrentUpgradeInfo InfoFor(UpgradeEvaluator evaluator, TorrentCandidateView view, int? proposalId) => new()
    {
        ProposalId = proposalId,
        ProfileId = evaluator.Profile.Id,
        ProfileVersion = evaluator.Profile.Version,
        ReplacedFileIds = [.. view.Verdict.ReplacedFileIds],
        Reasons = [.. view.Verdict.Reasons],
        Language = view.Language
    };

    /// <summary>
    /// The part of the eligibility that the instance, the series and its profile decide, before any file
    /// or chapter is looked at: no indexer, incognito, no profile, upgrades off or a cutoff below Volume.
    /// </summary>
    /// <param name="forMissing">
    /// For the missing search, which has its own switch and is no upgrade: only a profile that refuses
    /// volumes outright stops it.
    /// </param>
    private async Task<string?> SettingsRefusalAsync(
        Series series, VolumeSearchSettings run, UpgradeEvaluator? evaluator, bool ignoreGlobalSwitch,
        CancellationToken ct, bool forMissing = false)
    {
        var options = run.Options;
        if (!ignoreGlobalSwitch && !forMissing && (!options.Enabled || !options.VolumeSearch))
        {
            return VolumeSearchReasons.Disabled;
        }

        if (!await SearchableAsync(series.Id, run, ct))
        {
            return VolumeSearchReasons.NoIndexer;
        }

        if (series.Incognito != IncognitoMode.Off && !options.ScanIncognito)
        {
            return VolumeSearchReasons.Incognito;
        }

        if (evaluator is null)
        {
            return VolumeSearchReasons.NoProfile;
        }

        if (forMissing)
        {
            return QualityScorer.Allows(evaluator.Profile, QualityTier.Volume) ? null : VolumeSearchReasons.Cutoff;
        }

        if (!evaluator.Profile.UpgradesEnabled)
        {
            return VolumeSearchReasons.ProfileDisabled;
        }

        // A cutoff on the tier alone that stops below Volume never asks for one. With a score to reach
        // as well, a file at any tier can still be short of the cutoff, so the files decide below.
        var profile = evaluator.Profile;
        if (!QualityScorer.Allows(profile, QualityTier.Volume) ||
            profile.UpgradeUntilScore == 0 &&
            QualityScorer.Rank(profile, profile.Cutoff) < QualityScorer.Rank(profile, QualityTier.Volume))
        {
            return VolumeSearchReasons.Cutoff;
        }

        return null;
    }

    /// <summary>
    /// Whether a new series could take a volume release at all, so volume first holds back only series
    /// its search would look at. Asked before the first sync, so it leaves the files and chapters out.
    /// </summary>
    public async Task<bool> VolumeFirstCanTakeVolumesAsync(int seriesId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        return series is not null &&
               await SettingsRefusalAsync(series, await LoadSettingsAsync(ct), await evaluation.ForSeriesAsync(seriesId, ct),
                   ignoreGlobalSwitch: true, ct) is null;
    }

    private async Task<string?> EligibilityAsync(
        Series series, VolumeSearchSettings run, UpgradeEvaluator? evaluator, bool respectInterval,
        bool ignoreGlobalSwitch, bool judgeAdditions, MissingScope? missing, CancellationToken ct)
    {
        if (await SettingsRefusalAsync(series, run, evaluator, ignoreGlobalSwitch, ct, forMissing: missing is not null) is { } refused)
        {
            return refused;
        }

        if (await db.TorrentProposals.AnyAsync(p => p.SeriesId == series.Id && p.Status == TorrentProposalStatus.Pending, ct))
        {
            return VolumeSearchReasons.PendingProposal;
        }

        if (respectInterval && series.LastVolumeSearchUtc is { } last && last > time.GetUtcNow().UtcDateTime - SearchInterval)
        {
            return VolumeSearchReasons.Recent;
        }

        if (missing is not null)
        {
            return null;
        }

        // The best any volume release could score, put through the same rule the verdict uses.
        var volume = evaluator!.OptimisticScore(new QualityCandidate(QualityTier.Volume, null, null, null, null,
            null, null, null, null, null));
        var chapters = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null && !c.ChapterFile!.Trusted)
            .Include(c => c.ChapterFile)
            .ToListAsync(ct);
        var removing = await ReadFileCleanupService.PendingAsync(db, settings, series.Id, ct);
        var read = chapters.Count == 0 ? [] : await UpgradeReadChapters.HeldBackAsync(db, settings, series.Id, ct);
        if (chapters.Any(c => TorrentUpgradeRules.StateOf(evaluator, c, c.ChapterFile, volume,
                removing.ContainsKey(c.Id) || read.Contains(c.Id)) == ChapterSpanState.Upgrade))
        {
            return null;
        }

        // A search that judges additions looks at a series with nothing to upgrade but chapters missing,
        // which is every new series.
        return judgeAdditions &&
               await db.Chapters.AnyAsync(c => c.SeriesId == series.Id && c.Wanted && c.ChapterFileId == null &&
                                               c.FileRemovedAt == null, ct)
            ? null
            : VolumeSearchReasons.NothingBelowCutoff;
    }

    public async Task<bool> VolumeFirstOnAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) == "true";

    public async Task<int> MinSeedersAsync(CancellationToken ct) => (await UpgradeOptions.LoadAsync(settings, ct)).TorrentMinSeeders;

    /// <summary>The most series one tick of the missing search queries, on top of the weekly interval per series.</summary>
    public const int MissingSearchesPerRun = 3;

    /// <summary>
    /// The additions a judgement of the series' releases weighs, for a search that did not run one:
    /// every missing chapter with volume first, else the ones no source lists with the missing search on.
    /// </summary>
    public async Task<(bool JudgeAdditions, MissingScope? Missing)> AdditionsAsync(
        int seriesId, bool volumeFirst, CancellationToken ct)
    {
        if (volumeFirst || await VolumeFirstOnAsync(ct))
        {
            return (true, null);
        }

        if (await settings.GetAsync(SettingKeys.UpgradesMissingSearch, ct) == "false" ||
            await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct) is not { } series)
        {
            return (false, null);
        }

        var scope = await UnlistedScopeAsync(series, upgrades: true, ct);
        return (scope is not null, scope);
    }

    /// <summary>
    /// What the missing search may count for the series, or null when it has nothing to look for: a
    /// series that monitors nothing, or whose wanted chapters a source can fetch.
    /// </summary>
    private async Task<MissingScope?> MissingScopeAsync(
        Series series, VolumeSearchSettings run, UpgradeEvaluator? evaluator, bool ignoreGlobalSwitch, CancellationToken ct) =>
        await UnlistedScopeAsync(series, await SettingsRefusalAsync(series, run, evaluator, ignoreGlobalSwitch, ct) is null, ct);

    private async Task<MissingScope?> UnlistedScopeAsync(Series series, bool upgrades, CancellationToken ct)
    {
        if (series.MonitorNewItems == NewChapterMonitorMode.None || series.ArchivedAt is not null)
        {
            return null;
        }

        var unavailable = await UnavailableSourcesAsync(ct);
        var ids = await UnlistedMissing(db.Chapters, unavailable)
            .Where(c => c.SeriesId == series.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        var nothingKnown = ids.Count == 0 &&
                           !await db.Chapters.AnyAsync(c => c.SeriesId == series.Id, ct) &&
                           !await db.SourceMappings.AnyAsync(m => m.SeriesId == series.Id && m.Enabled &&
                                                                  !unavailable.Contains(m.SourceName) &&
                                                                  !db.SourceReleases.Any(r => r.SourceMappingId == m.Id), ct);
        return ids.Count > 0 || nothingKnown ? new MissingScope(ids.ToHashSet(), upgrades) : null;
    }

    /// <summary>Wanted chapters without a file that no enabled mapping on an available source lists.</summary>
    private static IQueryable<Chapter> UnlistedMissing(IQueryable<Chapter> chapters, List<string> unavailable) =>
        chapters.Where(c => c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null &&
                            !c.SourceLinks.Any(l => l.SourceMapping!.Enabled &&
                                                    !unavailable.Contains(l.SourceMapping.SourceName)));

    /// <summary>
    /// Series ids with no chapter rows and no source that could list any: nothing to wait for but a release.
    /// A source that lists only volume archives is no such source.
    /// </summary>
    private IQueryable<int> NothingKnown(List<string> unavailable) =>
        db.Series.IgnoreQueryFilters()
            .Where(s => !db.Chapters.IgnoreQueryFilters().Any(c => c.SeriesId == s.Id) &&
                        !db.SourceMappings.IgnoreQueryFilters()
                            .Any(m => m.SeriesId == s.Id && m.Enabled && !unavailable.Contains(m.SourceName) &&
                                      !db.SourceReleases.IgnoreQueryFilters().Any(r => r.SourceMappingId == m.Id)))
            .Select(s => s.Id);

    /// <summary>Sources a mapping cannot list from: switched off, or no longer registered.</summary>
    private async Task<List<string>> UnavailableSourcesAsync(CancellationToken ct)
    {
        List<string> unavailable = availability is null ? [] : [.. await availability.DisabledAsync(ct)];
        if (sources is not null)
        {
            var mapped = await db.SourceMappings.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.Enabled)
                .Select(m => m.SourceName)
                .Distinct()
                .ToListAsync(ct);
            unavailable.AddRange(mapped.Where(name => sources.Find(name) is null));
        }

        return unavailable;
    }

    /// <summary>
    /// Monitored series the missing search may query, least recently searched first: outside the weekly
    /// interval, no pending proposal, no source match or volume-first search still to come, and either
    /// a wanted chapter no source lists or no chapters and no source at all.
    /// </summary>
    /// <param name="directOnly">As for <see cref="CandidateSeriesAsync"/>, or without a download client.</param>
    public async Task<List<int>> MissingCandidatesAsync(CancellationToken ct, bool directOnly = false)
    {
        var cutoff = time.GetUtcNow().UtcDateTime - SearchInterval;
        var unavailable = await UnavailableSourcesAsync(ct);
        var unlisted = UnlistedMissing(db.Chapters.IgnoreQueryFilters(), unavailable);
        var nothingKnown = NothingKnown(unavailable);
        var rows = await (directOnly ? await WithDirectReleasesAsync(ct) : db.Series.IgnoreQueryFilters())
            .Active()
            .Where(s => s.MonitorNewItems != NewChapterMonitorMode.None && !s.SourceMatchPending &&
                        s.VolumeFirstPendingAt == null)
            .Where(s => s.LastVolumeSearchUtc == null || s.LastVolumeSearchUtc < cutoff)
            .Where(s => !db.TorrentProposals.IgnoreQueryFilters()
                .Any(p => p.SeriesId == s.Id && p.Status == TorrentProposalStatus.Pending))
            .Where(s => unlisted.Any(c => c.SeriesId == s.Id) || nothingKnown.Contains(s.Id))
            .Select(s => new { s.Id, s.LastVolumeSearchUtc })
            .ToListAsync(ct);
        return [.. rows.OrderBy(r => r.LastVolumeSearchUtc is not null).ThenBy(r => r.LastVolumeSearchUtc).ThenBy(r => r.Id).Select(r => r.Id)];
    }

    public static ReleaseDto? StoredRelease(string releaseInfoJson)
    {
        try
        {
            return JsonSerializer.Deserialize<ReleaseDto>(releaseInfoJson, QualitySnapshot.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Bulk-added series waiting for their volume-first search (<see cref="Series.VolumeFirstPendingAt"/>),
    /// oldest first, at most <paramref name="limit"/>. Marks past <see cref="VolumeFirstGate.SearchDueHold"/>
    /// are cleared instead: their sources have taken over, and a later search would only fetch twice.
    /// </summary>
    public async Task<List<int>> VolumeFirstDueAsync(int limit, CancellationToken ct)
    {
        var lapsed = time.GetUtcNow().UtcDateTime - VolumeFirstGate.SearchDueHold;
        await db.Series.IgnoreQueryFilters()
            .Where(s => s.VolumeFirstPendingAt != null && s.VolumeFirstPendingAt <= lapsed)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.VolumeFirstPendingAt, (DateTime?)null), ct);
        return await db.Series.IgnoreQueryFilters()
            .Active()
            .Where(s => s.VolumeFirstPendingAt != null)
            .OrderBy(s => s.VolumeFirstPendingAt)
            .ThenBy(s => s.Id)
            .Take(limit)
            .Select(s => s.Id)
            .ToListAsync(ct);
    }

    /// <summary>The volume-first search of a bulk-added series; its mark goes whatever the search found.</summary>
    public async Task<SeriesVolumeSearchResult> SearchPendingVolumeFirstAsync(int seriesId, CancellationToken ct)
    {
        try
        {
            return await SearchSeriesAsync(seriesId, ct, volumeFirst: true);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                await db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.VolumeFirstPendingAt, (DateTime?)null),
                        CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Releases the user dismissed, reverted or turned down at import, and ones already downloading for
    /// the series. A turned-down import no proposal row names, as versions that did not write one left it, is
    /// written down as dismissed here, so clearing the queue history does not let the search grab it again.
    /// </summary>
    /// <param name="found">What the search offers: a decision about an upload its source has replaced blocks nothing.</param>
    private async Task<HashSet<string>> BlockedGuidsAsync(int seriesId, IReadOnlyList<ReleaseDto> found, CancellationToken ct)
    {
        var offered = found.Where(r => r.Direct is not null).ToLookup(r => r.Guid, r => r.Direct, StringComparer.Ordinal);
        var proposals = await db.TorrentProposals
            .Where(p => p.SeriesId == seriesId)
            .Select(p => new { p.ReleaseGuid, p.Status, p.ReleaseInfoJson })
            .ToListAsync(ct);
        var torrents = await db.DownloadQueue
            .Where(q => q.SeriesId == seriesId && q.Protocol != AcquisitionProtocol.Scraper && q.ReleaseInfoJson != null &&
                        (q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled ||
                         q.Status == QueueStatus.Cancelled && q.ErrorKey == RejectedImportKey))
            .Select(q => new { q.Status, Json = q.ReleaseInfoJson! })
            .ToListAsync(ct);
        var blocked = proposals
            .Where(p => p.Status is TorrentProposalStatus.Dismissed or TorrentProposalStatus.Accepted &&
                        DirectReleaseService.StillDecided(p.ReleaseInfoJson, offered[p.ReleaseGuid].FirstOrDefault()))
            .Select(p => p.ReleaseGuid)
            .ToHashSet(StringComparer.Ordinal);
        var recorded = proposals.Select(p => p.ReleaseGuid).ToHashSet(StringComparer.Ordinal);
        var declined = false;
        foreach (var row in torrents)
        {
            if (ParseRelease(row.Json) is not { } info)
            {
                continue;
            }

            if (row.Status == QueueStatus.Cancelled)
            {
                // Whatever the proposal row says is the later word: unblocking leaves it Expired.
                if (!recorded.Add(info.Guid))
                {
                    continue;
                }

                await DeclineAsync(db, seriesId, row.Json, null, time.GetUtcNow().UtcDateTime, ct);
                declined = true;
            }

            blocked.Add(info.Guid);
        }

        if (declined)
        {
            await db.SaveChangesAsync(ct);
        }

        return blocked;
    }

    /// <summary>The spans of the series' releases still downloading or waiting for an import decision.</summary>
    private async Task<List<ReleaseSpan>> InFlightSpansAsync(int seriesId, CancellationToken ct)
    {
        var rows = await db.DownloadQueue
            .Where(q => q.SeriesId == seriesId && q.Protocol != AcquisitionProtocol.Scraper && q.ReleaseInfoJson != null &&
                        q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled)
            .Select(q => q.ReleaseInfoJson)
            .ToListAsync(ct);
        return [.. rows.Select(ParseRelease).OfType<ReleaseInfo>().Select(info => info.Span)];
    }

    /// <summary>The error a parked import the user rejected is cancelled with.</summary>
    private const string RejectedImportKey = "error.download.importRejected";

    /// <summary>
    /// Records the release on a torrent queue row as dismissed for the series, unsaved, so the volume
    /// search never grabs or proposes it again. For a release the user reverted or turned down: the
    /// torrent counterpart of the scraper's <c>reverted_by_user</c> memo.
    /// </summary>
    public static async Task DeclineAsync(MakiDbContext db, int seriesId, string? releaseInfoJson, int? userId,
        DateTime nowUtc, CancellationToken ct)
    {
        if (ParseRelease(releaseInfoJson) is not { Guid.Length: > 0 } release)
        {
            return;
        }

        var row = db.TorrentProposals.Local.FirstOrDefault(p => p.SeriesId == seriesId && p.ReleaseGuid == release.Guid)
                  ?? await db.TorrentProposals.IgnoreQueryFilters()
                      .FirstOrDefaultAsync(p => p.SeriesId == seriesId && p.ReleaseGuid == release.Guid, ct);
        if (row is { Status: TorrentProposalStatus.Dismissed } && DirectReleaseService.StillDecided(row.ReleaseInfoJson, release.Direct))
        {
            return;
        }

        if (row is null)
        {
            row = new TorrentProposal
            {
                SeriesId = seriesId,
                ReleaseGuid = release.Guid,
                ReleaseInfoJson = releaseInfoJson!,
                Title = release.Title,
                Indexer = release.Indexer,
                CreatedAtUtc = nowUtc
            };
            db.TorrentProposals.Add(row);
        }
        else if (release.Direct is not null)
        {
            row.ReleaseInfoJson = releaseInfoJson!;
        }

        row.Status = TorrentProposalStatus.Dismissed;
        row.ResolvedByUserId = userId;
        row.ResolvedAtUtc = nowUtc;
    }

    public static ReleaseInfo? ParseRelease(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ReleaseInfo>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <param name="judgesFiles">False for a caller that only reads which chapters a span covers, so the
    /// read file cleanup schedule and the read chapters are not looked up.</param>
    /// <param name="language">Only this language's chapters; null picks the series' own.</param>
    private async Task<LibraryState> LibraryAsync(Series series, CancellationToken ct, MissingScope? missing = null,
        bool judgesFiles = true, string? language = null)
    {
        var all = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == series.Id)
            .Include(c => c.ChapterFile)
            .ToListAsync(ct);
        if (language is not null)
        {
            all.RemoveAll(c => !SourceLanguages.Same(ChapterFileLanguage.Of(c), language));
        }

        (language, var chapters) = TorrentUpgradeRules.PrimaryLanguage(all);
        var removing = judgesFiles ? await ReadFileCleanupService.PendingAsync(db, settings, series.Id, ct) : [];

        // A volume file already in the library says which volume its chapters belong to, by its name
        // and by the chapter markers in its page names, even where the chapter rows carry no volume.
        var inferred = new Dictionary<int, int>();
        var rootPath = series.RootFolder?.Path;
        foreach (var file in chapters.Where(c => c.ChapterFile is not null).Select(c => c.ChapterFile!).DistinctBy(f => f.Id))
        {
            var parsed = ReleaseNameParser.ParseFileName(file.RelativePath);
            if (!parsed.IsVolume || parsed.VolumeEnd is { } end && end != parsed.Volume)
            {
                continue;
            }

            var covered = chapters.Where(c => c.ChapterFileId == file.Id).ToList();
            if (rootPath is not null && LibraryPaths.Resolve(rootPath, file.RelativePath) is { } path && File.Exists(path)
                && UpgradeTrash.IsReplaceable(path))
            {
                try
                {
                    covered.AddRange(TorrentImportService.ChaptersCoveredBy(chapters, parsed, CbzReader.PageNames(path)));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not read the page names of {Path}", path);
                }
            }

            foreach (var chapter in covered.Where(c => c.Volume is null))
            {
                inferred.TryAdd(chapter.Id, parsed.Volume!.Value);
            }
        }

        // Scraped chapter rows carry no volume. The map comes from the same mapping the linker's volume
        // backfill reads, so the import can place every chapter the verdict counts.
        if (chapters.Any(c => c.Volume is null && c.Number is not null)
            && await VolumeMapAsync(series.Id, ct) is { Count: > 0 } byNumber)
        {
            foreach (var chapter in chapters.Where(c => c.Volume is null && c.Number is not null))
            {
                if (!inferred.ContainsKey(chapter.Id) && byNumber.TryGetValue(chapter.Number!.Value, out var volume))
                {
                    inferred[chapter.Id] = volume;
                }
            }
        }

        // A chapter everyone has read, under upgrades.unreadOnly, counts as met like one cleanup is about to delete.
        var heldBack = removing.Keys.ToHashSet();
        if (judgesFiles)
        {
            heldBack.UnionWith(await UpgradeReadChapters.HeldBackAsync(db, settings, series.Id, ct));
        }

        return new LibraryState(language, chapters, inferred, heldBack, missing);
    }

    private static readonly TimeSpan VolumeMapLifetime = TimeSpan.FromHours(12);
    internal static readonly ConcurrentDictionary<(string Source, string Id), (DateTimeOffset At, IReadOnlyDictionary<decimal, int> Map)> VolumeMaps = new();

    /// <summary>Drops the volume maps past their lifetime, which a read only skips, and returns how many went.</summary>
    public static int DropExpiredVolumeMaps(DateTimeOffset now)
    {
        var dropped = 0;
        foreach (var pair in VolumeMaps)
        {
            if (now - pair.Value.At >= VolumeMapLifetime && VolumeMaps.TryRemove(pair))
            {
                dropped++;
            }
        }

        return dropped;
    }

    /// <summary>Chapter number to volume from the series' first enabled volume-capable mapping, kept for a while; empty when it cannot be had.</summary>
    private async Task<IReadOnlyDictionary<decimal, int>> VolumeMapAsync(int seriesId, CancellationToken ct)
    {
        if (sources is null)
        {
            return new Dictionary<decimal, int>();
        }

        List<string> disabled = availability is null ? [] : await availability.DisabledAsync(ct);
        var mappings = await db.SourceMappings.AsNoTracking()
            .Where(m => m.SeriesId == seriesId && m.Enabled && !disabled.Contains(m.SourceName))
            .OrderBy(m => m.Priority)
            .Select(m => new { m.SourceName, m.SourceSeriesId })
            .ToListAsync(ct);
        foreach (var mapping in mappings)
        {
            if (sources.Find(mapping.SourceName) is not IChapterVolumeSource source)
            {
                continue;
            }

            var key = (mapping.SourceName, mapping.SourceSeriesId);
            if (VolumeMaps.TryGetValue(key, out var cached) && time.GetUtcNow() - cached.At < VolumeMapLifetime)
            {
                return cached.Map;
            }

            try
            {
                var map = await source.GetChapterVolumesAsync(mapping.SourceSeriesId, ct);
                VolumeMaps[key] = (time.GetUtcNow(), map);
                return map;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Could not read the volume map of {Source} {Id}", mapping.SourceName, mapping.SourceSeriesId);
                return new Dictionary<decimal, int>();
            }
        }

        return new Dictionary<decimal, int>();
    }

    private sealed class LibraryState(
        string? language, List<Chapter> chapters, Dictionary<int, int> inferred, HashSet<int> removing,
        MissingScope? missing)
    {
        public string? Language => language;

        private int? VolumeOf(Chapter chapter) => chapter.Volume ?? (inferred.TryGetValue(chapter.Id, out var v) ? v : null);

        private ChapterSpanState StateOf(Chapter chapter, UpgradeEvaluator evaluator, QualityScore score) =>
            TorrentUpgradeRules.StateOf(evaluator, chapter, chapter.ChapterFile, score, removing.Contains(chapter.Id)) switch
            {
                ChapterSpanState.Missing when missing is not null && !missing.ChapterIds.Contains(chapter.Id) =>
                    ChapterSpanState.Skipped,
                ChapterSpanState.Upgrade when missing is { Upgrades: false } => ChapterSpanState.AlreadyMet,
                var state => state
            };

        public List<SpanChapter> All(UpgradeEvaluator evaluator, QualityScore score) =>
        [
            .. chapters.Select(c => new SpanChapter(c.Number ?? 0, VolumeOf(c), StateOf(c, evaluator, score), c.ChapterFileId))
        ];

        /// <summary>
        /// The chapters an archive names as its contents, and any entry for the volume itself. A number the
        /// series lacks is no doubt about the release, so it is not counted.
        /// </summary>
        public List<SpanChapter> Holding(IReadOnlyCollection<decimal> numbers, NumberRange volumes, UpgradeEvaluator evaluator, QualityScore score) =>
        [
            .. chapters
                .Where(c => c.Number is { } n ? numbers.Contains(n) : Chapter.IsVolumeEntry(c) && c.Volume >= volumes.Start && c.Volume <= volumes.End)
                .Select(c => new SpanChapter(c.Number ?? 0,
                    VolumeOf(c) is { } v && v >= volumes.Start && v <= volumes.End ? v : (int)volumes.Start, StateOf(c, evaluator, score), c.ChapterFileId))
        ];

        public decimal? Through(ReleaseSpan span)
        {
            decimal? through = span.ChapterSegments.Count > 0 ? span.ChapterSegments.Max(s => s.End) : null;
            if (span.Volumes is not { } volumes)
            {
                return through;
            }

            var first = (int)decimal.Ceiling(volumes.Start);
            var last = (int)decimal.Floor(volumes.End);
            var placed = chapters.Where(c => c.Number is not null && VolumeOf(c) is not null).ToList();
            if (Enumerable.Range(first, Math.Max(0, last - first + 1)).Any(v => placed.All(c => VolumeOf(c) != v)))
            {
                return null;
            }

            var inVolumes = placed.Where(c => VolumeOf(c) >= volumes.Start && VolumeOf(c) <= volumes.End)
                .Max(c => c.Number);
            return through is { } t && inVolumes is { } n ? Math.Max(t, n) : inVolumes ?? through;
        }

        public (List<SpanChapter> Chapters, bool MappingKnown) Covered(ReleaseSpan span, UpgradeEvaluator evaluator, QualityScore score)
        {
            var result = new List<SpanChapter>();
            foreach (var chapter in chapters)
            {
                var volume = VolumeOf(chapter);
                var inVolumes = span.Volumes is { } vr && volume is { } v && v >= vr.Start && v <= vr.End;
                var inSegments = chapter.Number is { } n && span.ChapterSegments.Any(s => n >= s.Start && n <= s.End);
                if (!inVolumes && !inSegments)
                {
                    continue;
                }

                result.Add(new SpanChapter(chapter.Number ?? 0, volume, StateOf(chapter, evaluator, score),
                    chapter.ChapterFileId));
            }

            var numbers = chapters.Where(c => c.Number is not null).Select(c => c.Number!.Value).ToHashSet();
            foreach (var segment in span.ChapterSegments)
            {
                var start = decimal.Ceiling(segment.Start);
                var end = Math.Min(decimal.Floor(segment.End), start + MaxPlaceholders);
                for (var n = start; n <= end; n++)
                {
                    if (!numbers.Contains(n))
                    {
                        result.Add(new SpanChapter(n, null, ChapterSpanState.Unknown, null));
                    }
                }
            }

            var known = true;
            if (span.Volumes is { } volumes)
            {
                var first = (int)decimal.Ceiling(volumes.Start);
                var last = (int)Math.Min(decimal.Floor(volumes.End), first + MaxPlaceholders);
                // A volume entry a source listed says the volume exists, not which chapters are in it.
                var mapped = chapters.Where(c => c.ChapterFileId is not null || !Chapter.IsVolumeEntry(c))
                    .Select(VolumeOf).OfType<int>().ToHashSet();
                for (var v = first; v <= last && known; v++)
                {
                    known = mapped.Contains(v);
                }
            }

            return (result, known);
        }
    }
}
