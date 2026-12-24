using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>Small Discover rows for recurring interests outside the library's dominant themes.</summary>
public class SideInterestRailService(
    IServiceScopeFactory scopeFactory,
    RecommendationService recommendations,
    SeedWeightService seedWeights,
    VectorIndexCache vectorIndex,
    EmbeddingStore embeddings)
{
    internal sealed record Seed(long Id, string Title, IReadOnlyList<string> Genres, IReadOnlyList<string> Tags,
        IReadOnlyList<string>? CoreTags = null);
    internal sealed record Interest(string Name, bool IsTag, IReadOnlyList<Seed> Seeds);

    private sealed record CachedStoryTags(long VocabVersion, long IndexGeneration, IReadOnlyDictionary<int, string> Names);
    private sealed record CachedInterests(
        string Key,
        DateTime BuiltAt,
        IReadOnlyList<Interest> Interests,
        IReadOnlyList<(Interest Interest, RecommendationFilters Filters, FilterPlan Plan)> Planned);

    private static readonly TimeSpan InterestsCacheFor = TimeSpan.FromSeconds(60);

    // Weakly keyed by VectorIndex so it frees on idle unload, and versioned by EmbeddingStore.VocabVersion
    // and VectorIndexCache.Generation so mid-pass vocab commits and DB swaps refresh immediately.
    private readonly ConditionalWeakTable<VectorIndex, CachedStoryTags> _storyTagNames = new();
    private readonly ConcurrentDictionary<long, CachedInterests> _interestsCache = new();

    internal async Task<IReadOnlyList<Seed>> ReadSeedsAsync(ICurrentUser scope, CancellationToken ct)
    {
        if (scope.UserId <= 0) return [];
        using var child = scopeFactory.CreateScope();
        var db = child.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var allowed = ContentRating.Allowed(scope.MaxContentRating);
        var rows = await db.Series.AsNoTracking()
            .Active()
            .Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full
                && allowed.Contains(s.ContentRating ?? ContentRating.Safe)
                && !db.UserSeriesStates.Any(u => u.SeriesId == s.Id && (u.Rating ?? u.ProvisionalRating) < 5))
            .Select(s => new { s.MangaBakaId, s.Title, s.Genres, s.Tags })
            .ToListAsync(ct);
        var eligible = (await seedWeights.SnapshotAsync(db, scope, ct)).Effective.EligibleIds.ToHashSet();
        return rows.Where(s => eligible.Contains(s.MangaBakaId!.Value))
            .Select(s => new Seed(s.MangaBakaId!.Value, s.Title, s.Genres, s.Tags))
            .OrderBy(s => s.Id).DistinctBy(s => s.Id).ToList();
    }

    internal static IReadOnlyList<Interest> SelectInterests(IReadOnlyList<Seed> library)
    {
        var seeds = library.DistinctBy(s => s.Id).ToList();
        if (seeds.Count < 6) return [];
        var themes = seeds.SelectMany(s =>
                s.Tags.Select(t => (Name: t.Trim(), IsTag: true, Seed: s))
                    .Concat(s.Genres.Select(g => (Name: g.Trim(), IsTag: false, Seed: s))))
            .Where(t => t.Name.Length > 0)
            .GroupBy(t => (Name: t.Name.ToLowerInvariant(), t.IsTag))
            .Select(g => new Interest(g.First().Name, g.Key.IsTag,
                g.Select(t => t.Seed).DistinctBy(s => s.Id).OrderBy(s => s.Id).ToList()))
            .ToList();
        var dominantCounts = themes.Where(t => t.Seeds.Count >= seeds.Count * 0.5)
            .SelectMany(t => t.Seeds).GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.Count());
        // Prefer pockets furthest from the dominant themes, then recurring support. Frequency is
        // measured per distinct work, so duplicate tags and duplicate library mappings cannot vote twice.
        // Only core story tags can name a row. Keep all occurrences for the minority ceiling, so
        // a ubiquitous tag with a few core assignments cannot masquerade as a smaller interest.
        var candidates = themes.Where(t => t.IsTag && t.Seeds.Count <= seeds.Count * 0.35)
            .Select(t => t with { Seeds = t.Seeds.Where(s => s.CoreTags?.Contains(
                t.Name, StringComparer.OrdinalIgnoreCase) == true).ToList() })
            .Where(t => t.Seeds.Count >= 2)
            .OrderBy(t => t.Seeds.Average(s => dominantCounts.GetValueOrDefault(s.Id)))
            .ThenByDescending(t => t.IsTag)
            .ThenByDescending(t => t.Seeds.Count)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var selected = new List<Interest>();
        foreach (var candidate in candidates)
        {
            // A genre and its usual tag often describe the same pocket. Give that space to another
            // interest when at least half of the smaller supporting set overlaps an existing row.
            if (selected.Any(t => t.Seeds.Count(s => candidate.Seeds.Any(x => x.Id == s.Id))
                >= Math.Min(t.Seeds.Count, candidate.Seeds.Count) * 0.5)) continue;
            selected.Add(candidate);
            if (selected.Count == 2) break;
        }
        return selected;
    }

    internal static IReadOnlyList<string> CoreStoryTags(TagSlice tags, IReadOnlyDictionary<int, string> storyTagNames)
    {
        if (tags.IsEmpty || storyTagNames.Count == 0)
        {
            return [];
        }

        List<string>? matched = null;
        HashSet<string>? seen = null;
        foreach (var (id, cls) in tags)
        {
            if (cls != TagMath.Core || !storyTagNames.TryGetValue(id, out var name))
            {
                continue;
            }

            if (matched is null)
            {
                matched = [name];
            }
            else if (matched.Count == 1)
            {
                if (!string.Equals(matched[0], name, StringComparison.OrdinalIgnoreCase))
                {
                    seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { matched[0], name };
                    matched.Add(name);
                }
            }
            else if (seen!.Add(name))
            {
                matched.Add(name);
            }
        }

        return matched ?? (IReadOnlyList<string>)[];
    }

    internal IReadOnlyDictionary<int, string> StoryTagNamesFor(VectorIndex index)
    {
        var vocabVersion = embeddings.VocabVersion;
        var indexGen = vectorIndex.Generation;
        if (_storyTagNames.TryGetValue(index, out var cached)
            && cached.VocabVersion == vocabVersion
            && cached.IndexGeneration == indexGen)
        {
            return cached.Names;
        }

        var filtered = StoryTagNames(embeddings.GetVocab());
        _storyTagNames.AddOrUpdate(index, new CachedStoryTags(vocabVersion, indexGen, filtered));
        return filtered;
    }

    /// <summary>The non-spoiler story tags a side interest can be named after.</summary>
    internal static IReadOnlyDictionary<int, string> StoryTagNames(IReadOnlyDictionary<int, TagInfo> vocabulary)
    {
        var filtered = new Dictionary<int, string>();
        foreach (var (id, info) in vocabulary)
        {
            if (!info.IsSpoiler && TagMath.IsStoryCategory(info.Category))
            {
                filtered[id] = info.Name;
            }
        }

        return filtered;
    }

    public async Task<IReadOnlyList<DiscoverRail>> GetAsync(
        ICurrentUser scope, bool refresh, CancellationToken ct = default)
    {
        if (await vectorIndex.GetAsync(ct) is not { } index) return [];

        var folders = scope.AllRootFolders
            ? "all"
            : string.Join(',', scope.RootFolderIds.Order());
        var cacheKey = $"{scope.MaxContentRating}|{folders}|{vectorIndex.Generation}|{embeddings.VocabVersion}";
        IReadOnlyList<(Interest Interest, RecommendationFilters Filters, FilterPlan Plan)> planned;
        if (!refresh
            && scope.UserId > 0
            && _interestsCache.TryGetValue(scope.UserId, out var cached)
            && string.Equals(cached.Key, cacheKey, StringComparison.Ordinal)
            && DateTime.UtcNow - cached.BuiltAt < InterestsCacheFor)
        {
            planned = cached.Planned;
        }
        else
        {
            var library = await ReadSeedsAsync(scope, ct);
            if (library.Count < 6) return [];
            var storyTagNames = StoryTagNamesFor(index);
            var interests = SelectInterests(library.Select(s =>
            {
                var coreTags = index.TryGetRow(s.Id, out var row)
                    ? CoreStoryTags(index.TagsAt(row), storyTagNames) : [];
                // Include indexed core names even when the library's flat metadata is older.
                return s with { CoreTags = coreTags, Tags = s.Tags.Concat(coreTags).ToList() };
            }).ToList());
            planned = interests
                .Select(interest =>
                {
                    var filters = new RecommendationFilters(
                        Genres: interest.IsTag ? null : [interest.Name],
                        Tags: interest.IsTag ? [interest.Name] : null,
                        ContentRatings: ContentRating.Allowed(scope.MaxContentRating));
                    var plan = index.Plan(filters);
                    return (interest, filters, plan);
                })
                .Where(x => !x.plan.Impossible)
                .ToList();
            if (scope.UserId > 0)
            {
                if (_interestsCache.Count >= 64)
                {
                    _interestsCache.Clear();
                }

                _interestsCache[scope.UserId] = new CachedInterests(cacheKey, DateTime.UtcNow, interests, planned);
            }
        }

        if (planned.Count == 0) return [];
        var results = await Task.WhenAll(planned.Select(x => recommendations.GetAsync(
            new RecommendationRequest(SeedIds: x.Interest.Seeds.Select(s => s.Id).ToList(), Filters: x.Filters, Refresh: refresh, Row: SeedSource.SideInterest),
            scope, ct, PoolOrigin.Interactive, skipRelated: true, poolSizeOverride: 80)));

        var rails = new List<DiscoverRail>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < planned.Count; i++)
        {
            var (interest, filters, plan) = planned[i];
            var result = results[i];
            var ids = interest.Seeds.Select(s => s.Id).ToList();
            // Recheck against the index because the recommender's SQL fallback cannot filter tags.
            // Relations are omitted: a small interest row should not fill with sequels of its seeds.
            var items = RecommendationReasons.Balance(result.Similar.Where(item => !seen.Contains(item.ProviderId)
                    && long.TryParse(item.ProviderId, out var id) && index.TryGetRow(id, out var row)
                    && index.Matches(row, plan))
                .DistinctBy(item => item.ProviderId).Take(20).ToList());
            if (items.Count < 3) continue;
            foreach (var item in items) seen.Add(item.ProviderId);
            rails.Add(new DiscoverRail(
                $"side-interest-{(interest.IsTag ? "tag" : "genre")}-{interest.Name.ToLowerInvariant()}",
                "discover.rail.sideInterest", "SideInterest", null, items,
                Subtitle: "discover.rail.sideInterestSubtitle",
                SeedIds: ids, Filters: filters,
                TitleArgs: new { name = interest.Name },
                SubtitleArgs: new { count = interest.Seeds.Count, titles = "{titles}" },
                SubtitleTitles: [.. interest.Seeds.Take(2).Select(s => s.Title)]));
        }
        return rails;
    }
}
