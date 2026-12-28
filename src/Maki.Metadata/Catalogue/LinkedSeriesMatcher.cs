using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Catalogue;

/// <summary>Catalogue series for a title and the names credited beside it on another site, best first.</summary>
/// <param name="Certain">
/// The title is one the catalogue holds and no credit speaks against it, so <paramref name="Ids"/> has only
/// the series under that title. Otherwise they are suggestions.
/// </param>
/// <param name="Credits">The names the catalogue knows.</param>
public sealed record LinkedSeriesMatch(
    IReadOnlyList<long> Ids, bool Certain, IReadOnlyList<ResolvedCredit> Credits);

/// <summary>
/// Finds the series a page on another site is about. Scanlators name series themselves, so the title is
/// often not one the catalogue has; the people credited usually are, and a work credited to all of them
/// whose titles share words with the page's is nearly always the one.
/// </summary>
public sealed class LinkedSeriesMatcher(MangaBakaLocalStore store, CatalogueIndexCache catalogue)
{
    public const int MaxSuggestions = 40;

    private const int MaxCandidates = 2000;

    // An equal title beats everything; then sharing every credit beats sharing every word of the title.
    private const double ExactWeight = 10;
    private const double CreditWeight = 3;
    private const double WordWeight = 2;

    public async Task<LinkedSeriesMatch> MatchAsync(
        string title, IReadOnlyList<string> names, string maxContentRating, CancellationToken ct = default)
    {
        var candidates = new HashSet<long>();
        var works = new List<HashSet<long>>();
        var credits = new List<ResolvedCredit>();
        var people = names.Where(CreditNames.IsPerson).ToList();
        if (people.Count > 0 && await catalogue.GetAsync(ct) is { } indexes)
        {
            var seen = new HashSet<int>();
            foreach (var name in people)
            {
                var nameId = -1;
                if (!Spellings(name).Any(s => indexes.Credits.TryResolve(s, CreditRole.Creator, out nameId)) || !seen.Add(nameId))
                {
                    continue;
                }

                works.Add([.. indexes.Credits.WorksOf(nameId, CreditRole.Creator)]);
                credits.Add(new ResolvedCredit(
                    indexes.Credits.NameAt(nameId), indexes.Credits.RoleLabelsAt(nameId),
                    indexes.Credits.WorkCountOf(nameId, CreditRole.Creator)));
            }
        }

        candidates.UnionWith(await store.GetExactTitleIdsAsync(title, ct));
        foreach (var hit in await store.SearchAsync(title, maxContentRating, limit: MaxSuggestions, ct: ct))
        {
            if (long.TryParse(hit.ProviderId, out var id))
            {
                candidates.Add(id);
            }
        }

        // Works several of them share go in first, in case a prolific name fills the rest.
        candidates.UnionWith(works.SelectMany(w => w).GroupBy(id => id)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).Take(MaxCandidates));

        var wanted = CatalogueText.Normalize(title);
        var words = Words(wanted);
        var scored = (await store.GetTitledSeriesAsync(candidates, ContentRating.Allowed(maxContentRating), ct))
            .Select(series =>
            {
                var titles = series.Titles.Select(t => CatalogueText.Normalize(t)).ToList();
                var exact = wanted.Length > 0 && titles.Contains(wanted, StringComparer.Ordinal);
                var shared = works.Count(w => w.Contains(series.Id));
                var overlap = titles.Select(t => Overlap(words, Words(t))).DefaultIfEmpty(0).Max();
                var score = (exact ? ExactWeight : 0)
                    + (works.Count == 0 ? 0 : CreditWeight * shared / works.Count)
                    + WordWeight * overlap;
                return (series.Id, Exact: exact, Shared: shared, Score: score, series.Popularity);
            })
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Popularity ?? int.MaxValue)
            .ThenBy(s => s.Id)
            .ToList();

        var certain = scored.Where(s => s.Exact && (works.Count == 0 || s.Shared > 0)).ToList();
        return certain.Count > 0
            ? new LinkedSeriesMatch(certain.Select(s => s.Id).Take(MaxSuggestions).ToList(), true, credits)
            : new LinkedSeriesMatch(scored.Select(s => s.Id).Take(MaxSuggestions).ToList(), false, credits);
    }

    /// <summary>The name as written, then the two halves of one with its original in brackets: "Oda Eiichirou (尾田栄一郎)".</summary>
    private static IEnumerable<string> Spellings(string name) =>
        new[] { name }.Concat(name.Split(['(', ')', '（', '）'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static HashSet<string> Words(string normalized) =>
        [.. normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>Shared words over all words of both titles (Dice), so a short title inside a long one does not score full.</summary>
    private static double Overlap(HashSet<string> a, HashSet<string> b) =>
        a.Count == 0 || b.Count == 0 ? 0 : 2.0 * a.Count(b.Contains) / (a.Count + b.Count);
}
