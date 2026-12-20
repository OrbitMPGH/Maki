namespace Maki.Api.Services;

public enum SourceMatchState { Searching, Matched, NoMatch, Failed }
public readonly record struct SourceMatchStep(string SourceName, SourceMatchState State);
public sealed record SourceCandidate(ISource Source, string SourceSeriesId, string? LanguageFilter, int Priority = 0);

public partial class SourceMatchService(
    MakiDbContext db, SourceRegistry sourceRegistry, IAppSettings settings,
    SourceAvailability sourceAvailability, SourceExternalIdCache externalIdCache, SourceMatchSearchCache searchCache,
    RivalTitleProvider rivalTitles, ILogger<SourceMatchService> logger, DownloadQueueService? queue = null) {
    const double MatchThreshold = 0.6;
    internal const double NearMissFloor = 0.4;
    const double NearMissWordSimilarity = 0.8;
    static readonly HashSet<string> FillerWords =
    [
        "the", "a", "an", "of", "and", "to", "in", "on", "at", "for", "with", "is", "my", "x", "no", "wa", "ga", "wo", "o", "ni",
        "de", "mo", "na", "e"];
    const int NearMissDescriptionLength = 280;
    const int MaxExternalIdLookups = 3;
    const int MaxParallelSources = 6;
    [GeneratedRegex(@"[^a-z0-9]")]
    private static partial Regex NonAlphanumeric();
    public static string Normalize(string title) => NonAlphanumeric().Replace(title.ToLowerInvariant(), "");
    static string? DisambiguatingOriginalTitle(Series series) {
        if (Blank(series.OriginalTitle)) return null;

        var normalizedOriginal = Compact(series.OriginalTitle);
        var normalizedTitle = Compact(series.Title);
        var isGenericPrefix = normalizedOriginal.Length > 0 && normalizedOriginal.Length < normalizedTitle.Length
            && normalizedTitle.StartsWith(normalizedOriginal, Ordinal);
        return isGenericPrefix ? null : series.OriginalTitle;
    }

    static string Compact(string title) => ScrobbleMatching.NormalizeTitle(title).Replace(" ", "");
    public static List<ISource> OrderSources(IReadOnlyCollection<ISource> all, string? priorityCsv) {
        var preferred = (Blank(priorityCsv) ? SourceQualityBaseline.DefaultPriorityOrder : priorityCsv)
            .Split(',', RemoveEmptyEntries | TrimEntries)
            .Select(name => all.FirstOrDefault(s => EqI(s.Name, name)))
            .Where(s => s is not null)
            .Cast<ISource>()
            .ToList();
        return preferred.Concat(all.Where(s => !preferred.Contains(s))).ToList();
    }

    internal static Dictionary<string, string> ExternalIdsOf(Series series) =>
        SourceExternalIds.From(
        (ExternalIdService.MangaBaka, series.MangaBakaId?.ToString()), (ExternalIdService.Mal, series.MalId?.ToString()),
        (ExternalIdService.AniList, series.AniListId?.ToString()), (ExternalIdService.Kitsu, series.KitsuId?.ToString()),
        (ExternalIdService.MangaUpdates, series.MangaUpdatesId), (ExternalIdService.MangaDex, series.MangaDexUuid));
    internal record MatchTarget(
        string Title, string? OriginalTitle, IReadOnlyDictionary<string, string> ExternalIds, IReadOnlyList<string> Authors,
        IReadOnlyList<LocalizedTitle> AltTitles, IReadOnlyList<string> Rivals) {
        static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> NoDismissals =
            new Dictionary<string, IReadOnlySet<string>>();
        public IReadOnlyDictionary<string, IReadOnlySet<string>> Dismissed { get; init; } = NoDismissals;
        public static MatchTarget For(Series series, IReadOnlyList<string> rivals) =>
            new(series.Title, DisambiguatingOriginalTitle(series), ExternalIdsOf(series),
                [.. AuthorNames(series.AuthorStory).Concat(AuthorNames(series.AuthorArt)).Distinct()],
                [.. series.AltTitles], rivals);
        public bool SameAs(MatchTarget other) =>
            Title == other.Title && OriginalTitle == other.OriginalTitle && AltTitles.SequenceEqual(other.AltTitles) &&
            Authors.SequenceEqual(other.Authors) &&
            Rivals.ToHashSet(Ord).SetEquals(other.Rivals) &&
            ExternalIds.Count == other.ExternalIds.Count &&
            ExternalIds.All(pair => other.ExternalIds.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    Task<IReadOnlyList<string>> RivalTitlesAsync(Series series, CancellationToken ct) =>
        rivalTitles.ForAsync(db, series, ReleaseTitleMatcher.Titles(series.Title, series.OriginalTitle, series.AltTitles), ct);
    async Task<CrossIdVerdict> CrossIdPassAsync(ISource source, MatchTarget target, IReadOnlyList<SourceSeriesResult> results, CancellationToken ct) {
        var rejected = new HashSet<string>(Ord);
        var ours = target.ExternalIds;
        if (ours.Count == 0 || results.Count == 0) return new CrossIdVerdict(null, null, rejected);

        foreach (var result in results)
            switch (SourceExternalIds.Compare(ours, result.ExternalIds)) {
                case ExternalIdVerdict.Match: return new CrossIdVerdict(result, result.ExternalIds, rejected);
                case ExternalIdVerdict.Mismatch: rejected.Add(result.SourceSeriesId); break;
            }

        var lookups = results.Where(r => !rejected.Contains(r.SourceSeriesId)).OrderByDescending(r => TitleScore(target, r.Title))
            .Take(MaxExternalIdLookups)
            .ToList();
        foreach (var result in lookups) {
            IReadOnlyDictionary<string, string>? theirs;
            try { theirs = await externalIdCache.GetAsync(source, result.SourceSeriesId, ct); } catch (Exception ex) when (!ct.IsCancellationRequested) {

                logger.LogDebug(ex, "Cross-id lookup failed on {Source} for {SourceId}", source.Name, result.SourceSeriesId);
                continue;
            }
            switch (SourceExternalIds.Compare(ours, theirs)) {
                case ExternalIdVerdict.Match:
                    return new CrossIdVerdict(result, SourceExternalIds.Merge(result.ExternalIds, theirs), rejected);
                case ExternalIdVerdict.Mismatch:
                    logger.LogDebug(
                        "Ruled out {Source} result '{Result}' for {Title}: cross-site ids disagree",
                        source.Name, result.Title, target.Title);
                    rejected.Add(result.SourceSeriesId);
                    break;
            }
        }
        return new CrossIdVerdict(null, null, rejected);
    }

    record CrossIdVerdict(SourceSeriesResult? Confirmed, IReadOnlyDictionary<string, string>? ConfirmedIds, HashSet<string> Rejected);
    internal static IEnumerable<string> AuthorNames(string? credits) =>
        (credits ?? "")
            .Split([',', '/', '&', ';'], RemoveEmptyEntries | TrimEntries)
            .Select(name => string.Join(' ', AuthorWord().Matches(name.ToLowerInvariant()).Select(m => m.Value).Order(Ord)))
            .Where(name => name.Length > 0);
    internal static bool AuthorsAgree(IReadOnlyList<string> ours, string? theirs) =>
        ours.Count > 0 && AuthorNames(theirs).Any(ours.Contains);
    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex AuthorWord();
    static double TitleScore(MatchTarget target, string candidateTitle) {
        var score = ScrobbleMatching.TitleSimilarity(target.Title, candidateTitle);
        return target.OriginalTitle is null
            ? score
            : Max(score, ScrobbleMatching.TitleSimilarity(target.OriginalTitle, candidateTitle));
    }

    async Task<List<string>> SeedFromCrossRefsAsync(
        Series series, List<ISource> orderedSources, IReadOnlyCollection<string> disabledSources, List<string> alreadyMapped,
        IReadOnlyDictionary<string, string> crossRefs, SourceLanguagePreference languages, CancellationToken ct) {
        List<string> seeded = [];
        if (crossRefs.Count == 0) return seeded;
        foreach (var (source, priority) in orderedSources.Select((s, i) => (s, i + 1))) {
            if (!ExternalIdService.SourceSeriesIdServices.Contains(source.Name) ||
                !crossRefs.TryGetValue(source.Name, out var sourceSeriesId) ||
                alreadyMapped.Contains(source.Name) ||
                disabledSources.Contains(source.Name, OrdIgnoreCase))
                continue;
            if (await db.SourceMappings.AnyAsync(m => m.SeriesId == series.Id && m.SourceName == source.Name, ct)) continue;
            try {

                var detail = await source.GetSeriesAsync(sourceSeriesId, ct);
                db.SourceMappings.Add(
        new SourceMapping {
                    SeriesId = series.Id, SourceName = source.Name, SourceSeriesId = detail.SourceSeriesId, Url = detail.Url,
                    LanguageFilter = SourceLanguagePreference.SeedFilter(source, languages), Priority = priority, Enabled = true,
                    Origin = SourceMappingOrigin.CrossId});
                seeded.Add(source.Name);
                logger.LogInformation(
                    "Linked {Title} to {Source} ({SourceId}) from another source's cross-reference",
                    series.Title, source.Name, detail.SourceSeriesId);
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                logger.LogDebug(ex, "Cross-reference to {Source} ({SourceId}) did not resolve for {Title}",
                    source.Name, sourceSeriesId, series.Title);
            }
        }
        return seeded;
    }

    internal record SourceOutcome(
        ISource Source, int Priority, SourceSeriesResult? Match, SourceMappingOrigin Origin,
        IReadOnlyDictionary<string, string>? ConfirmedIds, bool Failed = false, SourceSeriesResult? NearMiss = null,
        double NearMissScore = 0);
    async Task<SourceOutcome> SearchOneAsync(
        ISource source, int priority, MatchTarget target, SourceLanguagePreference languages,
        IProgress<SourceMatchStep>? progress, CancellationToken ct) {
        var nothing = new SourceOutcome(source, priority, null, SourceMappingOrigin.TitleSearch, null);

        if (queue?.CooldownRemaining(source.Name) > TimeSpan.Zero) {
            progress?.Report(new SourceMatchStep(source.Name, SourceMatchState.Failed));
            return nothing with { Failed = true };
        }
        try {

            var results = Wanted(await source.SearchAsync(target.Title, ct), languages);
            var namedRivals = new Dictionary<string, string?>(Ord);
            var outcome = await JudgeAsync(source, priority, target, results, namedRivals, ct);

            if (outcome.Match is null)
                foreach (var term in NativeSearchTerms(source, target)) {
                    try {
                        var more = Wanted(await source.SearchAsync(term, ct), languages);
                        results = [.. results.Concat(more.Where(m => !results.Any(r => r.SourceSeriesId == m.SourceSeriesId)))];
                    } catch (Exception ex) when (!ct.IsCancellationRequested && !RateLimitDetector.IsRateLimit(ex, out _)) {
                        logger.LogDebug(ex, "Search for {Term} on {Source} failed", term, source.Name);
                        continue;
                    }
                    outcome = await JudgeAsync(source, priority, target, results, namedRivals, ct);
                    if (outcome.Match is not null) break;
                }
            progress?.Report(new SourceMatchStep(source.Name, outcome.Match is null ? SourceMatchState.NoMatch : SourceMatchState.Matched));
            return outcome;
        } catch (Exception ex) {
            if (!ct.IsCancellationRequested && RateLimitDetector.IsRateLimit(ex, out var retryAfter)) {

                queue?.EnterRateLimitCooldown(source.Name, retryAfter);
            }
            logger.LogWarning(ex, "Source search failed on {Source} for {Title}", source.Name, target.Title);
            progress?.Report(new SourceMatchStep(source.Name, SourceMatchState.Failed));
            return nothing with { Failed = true };
        }
    }

    static List<SourceSeriesResult> Wanted(IReadOnlyList<SourceSeriesResult> results, SourceLanguagePreference languages) =>
        [.. results.Where(r => languages.Wants(r.Language))];
    async Task<SourceOutcome> JudgeAsync(
        ISource source, int priority, MatchTarget target, IReadOnlyList<SourceSeriesResult> results,
        Dictionary<string, string?> namedRivals, CancellationToken ct) {
        var verdict = await CrossIdPassAsync(source, target, results, ct);
        if (verdict.Confirmed is not null)
            return new SourceOutcome(source, priority, verdict.Confirmed, SourceMappingOrigin.CrossId, verdict.ConfirmedIds);

        var usable = results.Where(r => !verdict.Rejected.Contains(r.SourceSeriesId))
            .Where(r => !r.UserGenerated || AuthorsAgree(target.Authors, r.Author))
            .ToList();

        string[] queries = [target.Title, .. NativeTitles(source, target)];
        List<ScrobbleCandidate> candidates = [];
        foreach (var result in usable) {
            if (!namedRivals.TryGetValue(result.SourceSeriesId, out var rival)) {
                rival = NamesRival(queries, target.Rivals, result.Title);
                namedRivals[result.SourceSeriesId] = rival;
                if (rival is not null)
                    logger.LogInformation(
                        "Skipping {Source} result {Title} ({Id}): it names related work {Rival} better than the series",
                        source.Name, result.Title, result.SourceSeriesId, rival);
            }
            if (rival is not null) continue;
            candidates.Add(new ScrobbleCandidate(result.SourceSeriesId, result.Title, [], result.Url));
        }
        var best = ScrobbleMatching.BestCandidate(queries, candidates, MatchThreshold);
        if (best is not null)
            return new SourceOutcome(source, priority, usable.First(r => r.SourceSeriesId == best.Id), SourceMappingOrigin.TitleSearch, null);
        string[] allTitles =
        [
            .. new[] { target.Title, target.OriginalTitle }.Concat(target.AltTitles.Select(t => t.Title)).OfType<string>().Where(t => !Blank(t)).Distinct(OrdIgnoreCase),
        ];
        if (candidates.FirstOrDefault(c => JoinsTwoOfItsTitles(allTitles, c.Title)) is { } joined)
            return new SourceOutcome(source, priority, usable.First(r => r.SourceSeriesId == joined.Id), SourceMappingOrigin.TitleSearch, null);
        var turnedDown = target.Dismissed.GetValueOrDefault(source.Name);
        var near = candidates.Where(c => turnedDown?.Contains(c.Id) != true)
            .Select(
        c => (Candidate: c, Score: queries.Where(q => SharesItsWords(q, c.Title)).Select(q => ScrobbleMatching.TitleSimilarity(q, c.Title)).DefaultIfEmpty(0).Max()))
            .Where(x => x.Score >= NearMissFloor)
            .OrderByDescending(x => x.Score)
            .Cast<(ScrobbleCandidate Candidate, double Score)?>()
            .FirstOrDefault();
        return new SourceOutcome(source, priority, null, SourceMappingOrigin.TitleSearch, null,
            NearMiss: near is { } n ? usable.First(r => r.SourceSeriesId == n.Candidate.Id) : null,
            NearMissScore: near?.Score ?? 0);
    }

    internal static bool JoinsTwoOfItsTitles(IReadOnlyList<string> titles, string resultTitle) {
        var words = ScrobbleMatching.NormalizeTitle(resultTitle).Split(' ', RemoveEmptyEntries);
        for (var k = 1; k < words.Length; k++)
            if (ScrobbleMatching.MatchScore(titles, string.Join(' ', words[..k]), JoinedHalfThreshold) > 0 &&
                ScrobbleMatching.MatchScore(titles, string.Join(' ', words[k..]), JoinedHalfThreshold) > 0)
                return true;
        return false;
    }

    const double JoinedHalfThreshold = 0.85;
    internal static bool SharesItsWords(string a, string b) {
        var wa = MeaningfulWords(a);
        var wb = MeaningfulWords(b);
        if (wa.Count == 0 || wb.Count == 0) return false;
        var (fewer, more) = wa.Count <= wb.Count ? (wa, wb) : (wb, wa);

        var unpaired = more.Except(fewer).ToList();
        var matched = fewer.Count(more.Contains);
        foreach (var word in fewer.Where(w => !more.Contains(w))) {
            var partner = unpaired.FirstOrDefault(o => ScrobbleMatching.TitleSimilarity(word, o) >= NearMissWordSimilarity);
            if (partner is not null) {
                unpaired.Remove(partner);
                matched++;
            }
        }
        return matched * 3 >= fewer.Count * 2 && matched * 2 >= more.Count;
    }

    static List<string> MeaningfulWords(string title) {
        var words = ScrobbleMatching.NormalizeTitle(title).Split(' ', RemoveEmptyEntries);
        var meaningful = words.Where(w => w.Length > 1 && !FillerWords.Contains(w)).Distinct().ToList();
        return meaningful.Count > 0 ? meaningful : [.. words.Distinct()];
    }

    internal static string? NamesRival(IReadOnlyList<string> queries, IReadOnlyList<string> rivals, string resultTitle) {
        if (rivals.Count == 0) return null;
        var ours = ScrobbleMatching.MatchScore(queries, resultTitle, MatchThreshold);
        if (ours < MatchThreshold) return null;
        var (rival, score) = rivals.Select(r => (Title: r, Score: ScrobbleMatching.MatchScore([r], resultTitle, MatchThreshold)))
            .MaxBy(r => r.Score);
        return score > ours ? rival : null;
    }

    static List<string> NativeTitles(ISource source, MatchTarget target) {
        List<string> titles = [];
        if (target.OriginalTitle is not null) titles.Add(target.OriginalTitle);
        if (PublishesEnglish(source)) titles.AddRange(EnglishAltTitles(target));
        else if (LocalizedTitle.Pick(target.AltTitles, source.SupportedLanguages) is { } alt &&
            !titles.Contains(alt, OrdIgnoreCase))
            titles.Insert(0, alt);
        return titles;
    }

    static List<string> NativeSearchTerms(ISource source, MatchTarget target) {
        if (PublishesEnglish(source)) return EnglishAltTitles(target);
        List<string> terms = [];
        if (LocalizedTitle.Pick(target.AltTitles, source.SupportedLanguages) is { } alt) terms.Add(alt);
        if (target.OriginalTitle is { } original && ScriptFits(original, source) &&
            !terms.Contains(original, OrdIgnoreCase))
            terms.Add(original);
        return [.. terms.Where(t => !EqI(t, target.Title))];
    }

    static bool ScriptFits(string title, ISource source) {
        var kana = title.Any(c => c is >= '\u3040' and <= '\u30FF');
        var hangul = title.Any(c => c is (>= '\uAC00' and <= '\uD7AF') or (>= '\u1100' and <= '\u11FF') or (>= '\u3130' and <= '\u318F'));
        var han = title.Any(c => c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'));
        return source.SupportedLanguages.Any(language => language.Split('-')[0].ToLowerInvariant() switch {
            "ja" => kana || han,
            "ko" => hangul || han,
            "zh" => han,
            _ => false,
        });
    }

    internal static List<string> EnglishAltTitles(MatchTarget target) {
        var seen = new HashSet<string>(Ord) { Compact(target.Title) };
        return [.. target.AltTitles.Where(t => LocalizedTitle.Matches(t.Language, "en") && !Blank(t.Title))
            .Select(t => t.Title.Trim())
            .Where(t => Compact(t).Length > 0 && seen.Add(Compact(t)))
            .Take(MaxEnglishAltSearches)];
    }

    const int MaxEnglishAltSearches = 2;
    static bool PublishesEnglish(ISource source) => source.SupportedLanguages.Any(l => LocalizedTitle.Matches(l, "en"));
    static async Task<T> WithGate<T>(SemaphoreSlim gate, Func<Task<T>> work, CancellationToken ct) {
        await gate.WaitAsync(ct);
        try { return await work(); } finally { gate.Release(); }
    }

    record SearchRun(List<ISource> OrderedSources, List<string> DisabledSources, SourceLanguagePreference Languages, SourceOutcome[] Outcomes);
    async Task<SearchRun> SearchSourcesAsync(
        MatchTarget target, IReadOnlySet<string> skip, IReadOnlyDictionary<string, SourceOutcome>? known,
        IProgress<SourceMatchStep>? progress, CancellationToken ct,
        Action<SourceOutcome, SourceLanguagePreference>? settled = null) {
        var baseOrder = OrderSources(sourceRegistry.All, await settings.GetAsync(SourcePriorityOrder, ct));

        var languages = await SourceLanguagePreference.LoadAsync(settings, ct);
        var orderedSources = SourceLanguagePreference.Rank(baseOrder, languages);
        var disabledSources = await sourceAvailability.DisabledAsync(ct);

        var work = orderedSources.Select((source, index) => (Source: source, Priority: index + 1))
            .Where(item => !disabledSources.Contains(item.Source.Name, OrdIgnoreCase)
                           && !skip.Contains(item.Source.Name)

                           && item.Source is not CustomSource { HasSearch: false })
            .ToList();
        foreach (var (source, _) in work)
            progress?.Report(new SourceMatchStep(source.Name, SourceMatchState.Searching));

        using var gate = new SemaphoreSlim(MaxParallelSources, MaxParallelSources);
        var outcomes = await Task.WhenAll(work.Select(async item => {
            SourceOutcome outcome;
            if (known?.TryGetValue(item.Source.Name, out var earlier) == true && languages.Wants(earlier.Match?.Language)) {
                progress?.Report(new SourceMatchStep(item.Source.Name, earlier.Match is null ? SourceMatchState.NoMatch : SourceMatchState.Matched));

                outcome = earlier with { Priority = item.Priority };
            } else
                outcome = await WithGate(gate, () => SearchOneAsync(item.Source, item.Priority, target, languages, progress, ct), ct);
            settled?.Invoke(outcome, languages);
            return outcome;
        }));
        return new SearchRun(orderedSources, disabledSources, languages, outcomes);
    }

    public async Task FindCandidatesAsync(Series series, ChannelWriter<SourceCandidate> found, CancellationToken ct = default) {
        Exception? error = null;
        try {
            var target = MatchTarget.For(series, await RivalTitlesAsync(series, ct));
            var run = await SearchSourcesAsync(
                target, new HashSet<string>(OrdIgnoreCase), null, null, ct,
                (outcome, languages) => {
                    if (outcome.Match is { } match)
                        found.TryWrite(
                            new SourceCandidate(outcome.Source, match.SourceSeriesId, SourceLanguagePreference.SeedFilter(outcome.Source, languages), outcome.Priority));
                });
            if (series.MangaBakaId is { } mangaBakaId) searchCache.Store(mangaBakaId, target, run.Outcomes);
        } catch (Exception ex) { error = ex; } finally { found.TryComplete(error); }
    }

    async Task RecordNearMissesAsync(
        Series series, SourceOutcome[] outcomes, List<string> mapped,
        IReadOnlyDictionary<string, IReadOnlySet<string>> dismissed, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == series.Id, ct)) return;
        var existing = await db.SourceNearMisses.Where(n => n.SeriesId == series.Id).ToListAsync(ct);
        var now = UtcNow;
        foreach (var outcome in outcomes.Where(o => !o.Failed)) {
            var name = outcome.Source.Name;
            var live = existing
                .Where(n => n.DismissedAt is null && EqI(n.SourceName, name))
                .ToList();
            var linked = outcome.Match is not null || mapped.Contains(name, OrdIgnoreCase);
            var fresh = linked ? null : outcome.NearMiss;
            if (fresh is not null && dismissed.GetValueOrDefault(name)?.Contains(fresh.SourceSeriesId) == true) fresh = null;
            if (fresh is not null && live.Any(n => n.SourceSeriesId == fresh.SourceSeriesId)) continue;
            db.SourceNearMisses.RemoveRange(live);
            if (fresh is null) continue;
            var description = fresh.Description?.Trim();
            db.SourceNearMisses.Add(
        new SourceNearMiss {
                SeriesId = series.Id, SourceName = name, SourceSeriesId = fresh.SourceSeriesId, Title = fresh.Title,
                Url = fresh.Url, CoverUrl = fresh.CoverUrl, Author = fresh.Author, Language = fresh.Language,
                Description = description is { Length: > NearMissDescriptionLength } ? description[..NearMissDescriptionLength].TrimEnd() + "..." : description,
                Score = outcome.NearMissScore, CreatedAt = now});
        }
        db.SourceNearMisses.RemoveRange(existing.Where(n => n.DismissedAt is null && mapped.Contains(n.SourceName, OrdIgnoreCase)));
    }

    public async Task<List<string>> AutoMatchAsync(Series series, CancellationToken ct = default, IProgress<SourceMatchStep>? progress = null) {
        List<string> mapped = [];

        var crossRefs = new Dictionary<string, string>(OrdIgnoreCase);

        var alreadyMapped = new HashSet<string>(
            await db.SourceMappings.Where(m => m.SeriesId == series.Id).Select(m => m.SourceName).ToListAsync(ct),
            OrdIgnoreCase);

        var dismissed = (await db.SourceNearMisses.Where(n => n.SeriesId == series.Id && n.DismissedAt != null)
                .Select(n => new { n.SourceName, n.SourceSeriesId })
                .ToListAsync(ct))
            .GroupBy(n => n.SourceName, OrdIgnoreCase)
            .ToDictionary(
                g => g.Key, g => (IReadOnlySet<string>)g.Select(n => n.SourceSeriesId).ToHashSet(Ord),
                OrdIgnoreCase);
        var target = MatchTarget.For(series, await RivalTitlesAsync(series, ct)) with { Dismissed = dismissed };
        var known = series.MangaBakaId is { } mangaBakaId ? searchCache.Take(mangaBakaId, target) : null;
        if (known is not null)
            logger.LogInformation("Reusing {Count} source result(s) from the preview of {Title}", known.Count, series.Title);
        var (orderedSources, disabledSources, languages, outcomes) =
            await SearchSourcesAsync(target, alreadyMapped, known, progress, ct);

        foreach (var outcome in outcomes.OrderBy(o => o.Priority)) {
            if (outcome.Match is null) continue;

            if (await db.SourceMappings.AnyAsync(m => m.SeriesId == series.Id && m.SourceName == outcome.Source.Name, ct))
                continue;
            if (outcome.Origin == SourceMappingOrigin.CrossId) {

                crossRefs = SourceExternalIds.Merge(outcome.ConfirmedIds, crossRefs);
                logger.LogInformation(
                    "Matched {Title} to {Source} ({SourceId}) by cross-site id",
                    series.Title, outcome.Source.Name, outcome.Match.SourceSeriesId);
            } else
                logger.LogInformation("Auto-matched {Title} to {Source} ({SourceId})",
                    series.Title, outcome.Source.Name, outcome.Match.SourceSeriesId);
            db.SourceMappings.Add(
        new SourceMapping {
                SeriesId = series.Id, SourceName = outcome.Source.Name, SourceSeriesId = outcome.Match.SourceSeriesId,
                Url = outcome.Match.Url, LanguageFilter = SourceLanguagePreference.SeedFilter(outcome.Source, languages),
                Priority = outcome.Priority, Enabled = true, Origin = outcome.Origin});
            mapped.Add(outcome.Source.Name);
        }
        mapped.AddRange(await SeedFromCrossRefsAsync(series, orderedSources, disabledSources, mapped, crossRefs, languages, ct));
        if (mapped.Count == 0) {
            await SaveNearMissesAsync(series, outcomes, mapped, dismissed, ct);
            return mapped;
        }

        if (!await db.Series.AnyAsync(s => s.Id == series.Id, ct)) {
            foreach (var entry in db.ChangeTracker.Entries()
                         .Where(e => e.State == EntityState.Added && e.Entity is SourceMapping or SourceNearMiss)
                         .ToList())
                entry.State = EntityState.Detached;
            logger.LogInformation("Series {Id} was deleted during source matching; dropping {Count} match(es)", series.Id, mapped.Count);
            mapped.Clear();
            return mapped;
        }
        await db.SaveChangesAsync(ct);
        await SaveNearMissesAsync(series, outcomes, mapped, dismissed, ct);
        return mapped;
    }

    async Task SaveNearMissesAsync(
        Series series, SourceOutcome[] outcomes, List<string> mapped,
        IReadOnlyDictionary<string, IReadOnlySet<string>> dismissed, CancellationToken ct) {
        await RecordNearMissesAsync(series, outcomes, mapped, dismissed, ct);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException ex) {
            foreach (var entry in db.ChangeTracker.Entries<SourceNearMiss>().ToList()) entry.State = EntityState.Detached;
            logger.LogInformation(ex, "Could not save near-miss suggestions for series {Id}", series.Id);
        }
    }
}
