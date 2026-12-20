namespace Maki.Api.Services;

public record AvoidanceLabel(
    string Label, string Kind, int Support, double Share, double PositiveShare,
    int PositiveSupport, int ShelfCount, IReadOnlyList<AvoidanceExample> Examples);

public record AvoidanceExample(long MangaBakaId, string Title);

public class TasteAvoidanceService(
    MangaBakaLocalStore store, VectorIndexCache vectorIndex, EmbeddingStore embeddings, TasteProfileService tasteProfiles,
    ILogger<TasteAvoidanceService> logger) {
    private const int MaxLabels = 5;
    internal const int MinSupport = 3;
    internal const double MinShare = 0.5;
    internal const double MinContrast = 0.3;
    private const int CacheSlots = 40;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, (IReadOnlyList<AvoidanceLabel> Labels, DateTime At)> _cache = [];
    public async Task<IReadOnlyList<AvoidanceLabel>> LabelsAsync(
        ICurrentUser scope, IReadOnlyDictionary<long, double> avoided,
        IReadOnlyList<string> allowedRatings, CancellationToken ct = default) {
        if (avoided.Count < MinSupport || !await store.IsAvailableAsync(ct)) return [];
        // Read before the cache is consulted, and cheap because it is cached in its own right. Its
        // signature has to be in the key: a shelf that grew past a facet would otherwise leave a
        // chip standing for half an hour after the contrast that justified it stopped holding.
        var shelf = await tasteProfiles.GetAsync(scope, TasteView.Shelf, refresh: false, ct);
        var key = Fingerprint(avoided, allowedRatings, shelf);
        await _lock.WaitAsync(ct);
        try {
            if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheFor) return hit.Labels;
            var labels = await BuildAsync(avoided, allowedRatings, shelf, ct);
            _cache[key] = (labels, DateTime.UtcNow);
            foreach (var stale in _cache.Where(kv => DateTime.UtcNow - kv.Value.At >= CacheFor).Select(kv => kv.Key).ToList())
                _cache.Remove(stale);
            while (_cache.Count > CacheSlots) _cache.Remove(_cache.MinBy(kv => kv.Value.At).Key);
            return labels;
        } finally { _lock.Release(); }
    }

    private async Task<IReadOnlyList<AvoidanceLabel>> BuildAsync(
        IReadOnlyDictionary<long, double> avoided, IReadOnlyList<string> allowedRatings, TasteProfile shelf, CancellationToken ct) {
        var index = await vectorIndex.GetAsync(ct);
        if (index is null || index.Count == 0) return [];
        var entries = await store.GetByIdsAsync(avoided.Keys.ToList(), allowedRatings, ct);
        var titles = entries.Where(x => long.TryParse(x.ProviderId, out _)).ToDictionary(x => long.Parse(x.ProviderId), x => x);
        if (titles.Count < MinSupport) return [];
        var vocab = embeddings.GetVocab();
        var genreIds = TasteInsightsService.GenreIdsOf(index, titles.Values.SelectMany(x => x.MatchedGenres));
        var genreDf = TasteInsightsService.GenreDocumentFrequencies(index, genreIds);
        // Facet key -> the avoided titles carrying it. Tags are keyed "#name" and genres "@name",
        // the same way the group mining keys them, because the two vocabularies overlap and a name
        // one of them already claimed must not be counted twice.
        var members = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        var names = new Dictionary<string, (string Name, bool IsTag, long Df)>(StringComparer.Ordinal);
        foreach (var id in titles.Keys) {
            if (!index.TryGetRow(id, out var row)) continue;
            foreach (var (tagId, cls) in TagMath.Unpack(index.TagsAt(row))) {
                if (cls < TasteInsightsService.MinTagClass || !vocab.TryGetValue(tagId, out var info) || info.IsSpoiler ||
                    !TasteInsightsService.GroupCategories.Contains(info.Category) ||
                    string.IsNullOrWhiteSpace(info.Name))
                    continue;
                Record("#" + info.Name.ToLowerInvariant(), info.Name, true, info.SeriesCount, id);
            }
        }
        // Genres second and only under a name no tag claimed, for the reason the mining records:
        // "School Life" is both, and keying them separately once mined a pair naming it twice.
        var tagNames = names.Values.Where(v => v.IsTag).Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, entry) in titles)
            foreach (var genre in entry.MatchedGenres) {
                var trimmed = genre.Trim();
                if (trimmed.Length == 0 || tagNames.Contains(trimmed) ||
                    TasteInsightsService.DemographicGenres.Contains(trimmed) ||
                    !genreIds.TryGetValue(trimmed, out var genreId) ||
                    !genreDf.TryGetValue(genreId, out var df))
                    continue;
                Record("@" + trimmed.ToLowerInvariant(), trimmed, false, df, id);
            }
        // The shelf side of the contrast, keyed the same way as the avoided side so the two can be
        // compared facet by facet. A facet outside the profile's own top slice reads as absent,
        // which is the direction that can only let a chip through; the support, share and
        // specificity cuts all still have to pass.
        var positive = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var facet in shelf.Tags) positive["#" + facet.Name.ToLowerInvariant()] = facet.Support;
        foreach (var facet in shelf.Genres) positive["@" + facet.Name.ToLowerInvariant()] = facet.Support;
        var corpus = Math.Max(index.Count, names.Values.Select(v => v.Df).DefaultIfEmpty(0).Max() + 1);
        var ranked = Select(
        [.. members.Select(kv => new Candidate(names[kv.Key].Name, names[kv.Key].IsTag, names[kv.Key].Df, [.. kv.Value.Distinct()], positive.GetValueOrDefault(kv.Key)))],
        titles.ToDictionary(kv => kv.Key, kv => kv.Value.Title), corpus, shelf.SeriesCount);
        logger.LogDebug(
            "Avoidance labels: {Labels} of {Facets} facets over {Titles} avoided titles",
            ranked.Count, members.Count, titles.Count);
        return ranked;
        void Record(string key, string name, bool isTag, long df, long id) {
            names[key] = names.TryGetValue(key, out var seen)
                // Casing variants are separate vocabulary ids with separate counts; the largest is
                // the one that saw the whole catalogue.
                ? seen with { Df = Math.Max(seen.Df, df) }
                : (name, isTag, df);
            if (!members.TryGetValue(key, out var list)) members[key] = list = [];
            list.Add(id);
        }
    }

    internal sealed record Candidate(string Name, bool IsTag, long Df, IReadOnlyList<long> Carriers, int PositiveSupport = 0);
    internal static IReadOnlyList<AvoidanceLabel> Select(IReadOnlyList<Candidate> candidates, IReadOnlyDictionary<long, string> titles, long corpus, int shelfCount = 0) {
        if (titles.Count == 0) return [];
        var qualifying = new List<(AvoidanceLabel Label, double Specificity)>();
        foreach (var candidate in candidates) {
            var support = candidate.Carriers.Distinct().Count();
            var share = (double)support / titles.Count;
            var specificity = Math.Min(Math.Log((double)corpus / Math.Clamp(candidate.Df, 1, Math.Max(1, corpus - 1))), TasteGroupMining.MaxSpecificity);
            var positiveShare = shelfCount > 0 ? (double)candidate.PositiveSupport / shelfCount : 0;
            if (support < MinSupport || share < MinShare || share - positiveShare < MinContrast ||
                specificity < TasteGroupMining.MinSingleSpecificity)
                continue;
            qualifying.Add(
        (new AvoidanceLabel(
                candidate.Name, candidate.IsTag ? "tag" : "genre", support, share, positiveShare, candidate.PositiveSupport,
                shelfCount,
                candidate.Carriers.Distinct().Order().Where(titles.ContainsKey).Select(id => new AvoidanceExample(id, titles[id])).ToList()), specificity));
        }
        // Support first, because evidence is the question a reader would ask of a claim about their
        // own shelf; specificity only breaks ties between facets carried by the same titles.
        return qualifying.OrderByDescending(x => x.Label.Support).ThenByDescending(x => x.Specificity)
            .ThenBy(x => x.Label.Label, StringComparer.Ordinal)
            .Take(MaxLabels)
            .Select(x => x.Label)
            .ToList();
    }

    private static string Fingerprint(IReadOnlyDictionary<long, double> avoided, IReadOnlyList<string> allowedRatings, TasteProfile shelf) {
        // The shelf half is the facets and supports the contrast is read off, not the profile's
        // generation time: a rebuild that produced the same shelf must still hit.
        var shelfSignature = string.Join(',', shelf.Tags.Concat(shelf.Genres).Select(f => $"{f.Name}:{f.Support}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{string.Join(',', avoided.Keys.Order())}|{string.Join(',', allowedRatings)}" + $"|{shelf.SeriesCount}|{shelfSignature}")))[..32];
    }
}
