using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Catalogue;

/// <summary>Catalogue series for a title and the names credited beside it on another site, best first.</summary>
/// <param name="Certain">
/// The title is one the catalogue holds and no credit speaks against it, so <paramref name="Ids"/> has only
/// the series under that title. Otherwise they are suggestions.
/// </param>
/// <param name="Credits">The names the catalogue knows, counting only works the rating allows; a name with none is left out.</param>
/// <param name="AboveRating">A series with this title exists, but the rating leaves it out.</param>
public sealed record LinkedSeriesMatch(
    IReadOnlyList<long> Ids, bool Certain, IReadOnlyList<ResolvedCredit> Credits, bool AboveRating = false);

/// <summary>
/// Finds the series a page on another site is about. Scanlators name series themselves, so the title is
/// often not one the catalogue has; the people credited usually are, and a work credited to all of them
/// whose titles share words with the page's is nearly always the one.
/// </summary>
public sealed class LinkedSeriesMatcher(MangaBakaLocalStore store, CatalogueIndexCache catalogue)
{
    private const int MaxTitleHits = 40;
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
        var allowed = ContentRating.Allowed(maxContentRating);
        var restricted = allowed.Count < ContentRating.All.Length;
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

                var made = indexes.Credits.WorksOf(nameId, CreditRole.Creator);
                works.Add([.. made]);
                var visible = restricted ? await store.CountWithinRatingsAsync(made, allowed, ct) : made.Length;
                if (visible > 0)
                {
                    credits.Add(new ResolvedCredit(
                        indexes.Credits.NameAt(nameId), indexes.Credits.RoleLabelsAt(nameId), visible));
                }
            }
        }

        var titled = await store.GetExactTitleIdsAsync(title, ct);
        candidates.UnionWith(titled);
        foreach (var hit in await store.SearchAsync(title, maxContentRating, limit: MaxTitleHits, ct: ct))
        {
            if (long.TryParse(hit.ProviderId, out var id))
            {
                candidates.Add(id);
            }
        }

        // Works several of them share go in first, in case a prolific name fills the rest.
        candidates.UnionWith(works.SelectMany(w => w).GroupBy(id => id)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).Take(MaxCandidates));

        var words = Words(CatalogueText.Normalize(title));
        var scored = (await store.GetTitledSeriesAsync(candidates, allowed, ct))
            .Select(series =>
            {
                var exact = titled.Contains(series.Id);
                var shared = works.Count(w => w.Contains(series.Id));
                var overlap = series.Titles.Select(t => Overlap(words, Words(CatalogueText.Normalize(t)))).DefaultIfEmpty(0).Max();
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
        if (certain.Count > 0)
        {
            return new LinkedSeriesMatch(certain.Select(s => s.Id).ToList(), true, credits);
        }

        var hidden = restricted && titled.Count > 0 &&
            (await store.GetTitledSeriesAsync(titled, ContentRating.All, ct))
            .Select(s => s.Id).Except(scored.Select(s => s.Id))
            .Any(id => works.Count == 0 || works.Any(w => w.Contains(id)));
        return new LinkedSeriesMatch(scored.Select(s => s.Id).ToList(), false, credits, hidden);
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
