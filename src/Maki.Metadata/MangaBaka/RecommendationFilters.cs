using System.Globalization;
using Maki.Core.Recommendations;
using Microsoft.Data.Sqlite;

namespace Maki.Metadata.MangaBaka;

/// <summary>
/// Optional constraints applied to recommendation candidates, ANDed onto the scan query.
/// Empty fields mean "no constraint". Types/statuses are the dump's raw values
/// (e.g. type "manga"/"manhwa", status "completed"/"releasing"). <see cref="Tags"/> are
/// tags_v2 vocabulary names; they're matched per-candidate in C# (not in SQL) because the
/// scans already read each candidate's tags — see the two GetSimilarAsync implementations.
/// </summary>
public record RecommendationFilters(
    int? YearMin = null,
    int? YearMax = null,
    IReadOnlyList<string>? Types = null,
    IReadOnlyList<string>? Statuses = null,
    double? MinRating = null,
    IReadOnlyList<string>? Genres = null,
    int? MinChapters = null,
    int? MaxChapters = null,
    IReadOnlyList<string>? Tags = null,
    /// <summary><see cref="ContentRating"/> vocabulary values to include. Null means no
    /// constraint at all — callers with a viewer must resolve this to the viewer's ceiling
    /// themselves (<see cref="ContentRating.Allowed"/>/<see cref="ContentRating.Clamp"/>) before
    /// building a scan with it; there is no floor left in the scan sites to fall back on. An empty
    /// list matches nothing, never everything.</summary>
    IReadOnlyList<string>? ContentRatings = null,
    /// <summary>Genre and tag rules, ANDed together and with every field above. The legacy
    /// <see cref="Genres"/>/<see cref="Tags"/> lists still apply and read as an "all" rule.</summary>
    IReadOnlyList<CatalogueRule>? Rules = null,
    /// <summary>The viewer's never-show list, set by the server from their settings and never
    /// taken from a request. Separate from <see cref="Rules"/> because an exact title search
    /// bypasses the rules but must still honour this.</summary>
    IReadOnlyList<CatalogueTerm>? Hidden = null,
    /// <summary>Creators and publishers, any of whom a series must be credited to. Resolved into
    /// <see cref="CreditIds"/> by the server before any scan reads the filters.</summary>
    IReadOnlyList<CatalogueCredit>? Credits = null,
    /// <summary><see cref="Credits"/> resolved to MangaBaka ids, server-set like <see cref="Hidden"/>.
    /// Empty means the named people exist nowhere, which matches nothing.</summary>
    IReadOnlyList<long>? CreditIds = null)
{
    public static readonly RecommendationFilters None = new();

    /// <summary>
    /// Whether anything but <see cref="ContentRatings"/> narrows the results. Compare with this, not with
    /// <see cref="None"/>: record equality compares the lists by reference, and the server attaches empty
    /// never-show, rule and credit lists to every request. Null and empty lists narrow nothing, except
    /// <see cref="CreditIds"/>, where an empty list (named people found nowhere) matches nothing.
    /// </summary>
    public bool NarrowsBeyondContentRatings =>
        YearMin is not null || YearMax is not null || Types is { Count: > 0 } || Statuses is { Count: > 0 } ||
        MinRating is not null || Genres is { Count: > 0 } || MinChapters is not null || MaxChapters is not null ||
        Tags is { Count: > 0 } || Rules is { Count: > 0 } || Hidden is { Count: > 0 } || Credits is { Count: > 0 } ||
        CreditIds is not null;

    /// <summary>
    /// A saved filter as wire filters, the server-side twin of the client's <c>filtersFromSpec</c>.
    /// Empty lists read as no constraint.
    /// </summary>
    public static RecommendationFilters FromSpec(Maki.Core.Configuration.SearchDefaultsSpec? spec)
    {
        if (spec is null)
        {
            return None;
        }

        static IReadOnlyList<T>? NonEmpty<T>(IReadOnlyList<T>? values) => values is { Count: > 0 } ? values : null;

        return new RecommendationFilters(
            spec.YearMin,
            spec.YearMax,
            NonEmpty(spec.Types),
            NonEmpty(spec.Statuses),
            spec.MinRating,
            NonEmpty(spec.Genres),
            spec.MinChapters,
            spec.MaxChapters,
            NonEmpty(spec.Tags),
            NonEmpty(spec.ContentRatings),
            NonEmpty(spec.Rules),
            Credits: NonEmpty(spec.Credits));
    }

    /// <summary>
    /// Appends parameters to <paramref name="cmd"/> and returns the SQL fragment (leading
    /// " AND …") to splice into the candidate scan's WHERE, qualified by <paramref name="alias"/>.
    /// A distinct <paramref name="prefix"/> keeps parameter names unique if called twice.
    /// </summary>
    public string BuildClause(SqliteCommand cmd, string alias, string prefix = "f")
    {
        var parts = new List<string>();

        if (YearMin is int ymin)
        {
            parts.Add($"{alias}.year >= ${prefix}_ymin");
            cmd.Parameters.AddWithValue($"${prefix}_ymin", ymin);
        }

        if (YearMax is int ymax)
        {
            parts.Add($"{alias}.year <= ${prefix}_ymax");
            cmd.Parameters.AddWithValue($"${prefix}_ymax", ymax);
        }

        if (MinRating is double mr)
        {
            parts.Add($"{alias}.rating >= ${prefix}_mr");
            cmd.Parameters.AddWithValue($"${prefix}_mr", mr);
        }

        // total_chapters is TEXT and may be fractional; CAST for a numeric compare. Rows with a
        // null/blank count fall out of a bounded range, which is the sensible thing for a filter.
        if (MinChapters is int cmin)
        {
            parts.Add($"CAST({alias}.total_chapters AS REAL) >= ${prefix}_cmin");
            cmd.Parameters.AddWithValue($"${prefix}_cmin", cmin);
        }

        if (MaxChapters is int cmax)
        {
            parts.Add($"CAST({alias}.total_chapters AS REAL) <= ${prefix}_cmax");
            cmd.Parameters.AddWithValue($"${prefix}_cmax", cmax);
        }

        // genres is a JSON array of quoted strings; a case-insensitive LIKE on the quoted name is
        // an exact membership test. All selected genres must be present (AND).
        if (Genres is { Count: > 0 })
        {
            for (var i = 0; i < Genres.Count; i++)
            {
                var name = $"${prefix}_g{i.ToString(CultureInfo.InvariantCulture)}";
                parts.Add($"{alias}.genres LIKE {name}");
                cmd.Parameters.AddWithValue(name, $"%\"{Genres[i]}\"%");
            }
        }

        // Tags cannot be tested in SQL, so every rule is reduced to its genre terms in the direction
        // that widens: an "any" rule holding a tag is dropped whole, since its genres alone would
        // narrow it. Callers that need tags exact route through the vector index instead.
        var ruleIndex = 0;
        foreach (var rule in Rules ?? [])
        {
            var genres = rule.Terms.Where(t => t.Kind == CatalogueRules.Genre).Select(t => t.Name).ToList();
            if (genres.Count == 0 || (rule.Mode == CatalogueRules.Any && genres.Count != rule.Terms.Count))
            {
                continue;
            }

            var tests = new List<string>(genres.Count);
            for (var i = 0; i < genres.Count; i++)
            {
                var name = $"${prefix}_r{ruleIndex.ToString(CultureInfo.InvariantCulture)}_{i.ToString(CultureInfo.InvariantCulture)}";
                tests.Add($"{alias}.genres LIKE {name}");
                cmd.Parameters.AddWithValue(name, $"%\"{genres[i]}\"%");
            }

            parts.Add(rule.Mode switch
            {
                CatalogueRules.Any => $"({string.Join(" OR ", tests)})",
                CatalogueRules.None => $"({alias}.genres IS NULL OR NOT ({string.Join(" OR ", tests)}))",
                _ => string.Join(" AND ", tests),
            });
            ruleIndex++;
        }

        var hiddenGenres = (Hidden ?? []).Where(t => t.Kind == CatalogueRules.Genre).ToList();
        for (var i = 0; i < hiddenGenres.Count; i++)
        {
            var name = $"${prefix}_h{i.ToString(CultureInfo.InvariantCulture)}";
            parts.Add($"({alias}.genres IS NULL OR {alias}.genres NOT LIKE {name})");
            cmd.Parameters.AddWithValue(name, $"%\"{hiddenGenres[i].Name}\"%");
        }

        // One JSON parameter rather than an IN-list: a publisher's works run to thousands of ids,
        // past what a parameter list should carry.
        if (CreditIds is not null)
        {
            parts.Add($"{alias}.id IN (SELECT value FROM json_each(${prefix}_cid))");
            cmd.Parameters.AddWithValue($"${prefix}_cid", System.Text.Json.JsonSerializer.Serialize(CreditIds));
        }

        AppendIn(cmd, parts, alias, "type", Types, $"{prefix}_t");
        AppendIn(cmd, parts, alias, "status", Statuses, $"{prefix}_s");
        AppendIn(
            cmd, parts, alias, "content_rating", ContentRating.CoversAll(ContentRatings) ? null : ContentRatings,
            $"{prefix}_cr", emptyMatchesNothing: true);

        return parts.Count > 0 ? " AND " + string.Join(" AND ", parts) : string.Empty;
    }

    /// <summary>
    /// <see cref="Rules"/> and <see cref="Hidden"/> tested against plain name lists, for the
    /// pre-index fallback scan. Exact names only: subtags and centrality need the index's tag tree
    /// and weights, so those options read as a plain name match here.
    /// </summary>
    public bool MatchesNames(IReadOnlyCollection<string> genres, IReadOnlyCollection<string> tags)
    {
        bool Held(CatalogueTerm term) =>
            (term.Kind == CatalogueRules.Genre ? genres : tags).Contains(term.Name, StringComparer.OrdinalIgnoreCase);

        return Matches(Held);
    }

    /// <summary><see cref="Rules"/> and <see cref="Hidden"/> against one title, by what it holds.</summary>
    internal bool Matches(Func<CatalogueTerm, bool> held)
    {
        foreach (var rule in Rules ?? [])
        {
            var pass = rule.Mode switch
            {
                CatalogueRules.Any => rule.Terms.Any(held),
                CatalogueRules.None => !rule.Terms.Any(held),
                _ => rule.Terms.All(held),
            };
            if (!pass)
            {
                return false;
            }
        }

        return Hidden is null || !Hidden.Any(held);
    }

    /// <summary>Whether any tag has to be tested, which only the vector index can do.</summary>
    public bool NeedsTags =>
        Tags is { Count: > 0 } ||
        (Rules?.Any(r => r.Terms.Any(t => t.Kind == CatalogueRules.Tag)) ?? false) ||
        (Hidden?.Any(t => t.Kind == CatalogueRules.Tag) ?? false);

    private static void AppendIn(
        SqliteCommand cmd, List<string> parts, string alias, string column,
        IReadOnlyList<string>? values, string prefix, bool emptyMatchesNothing = false)
    {
        if (values is null)
        {
            return;
        }

        if (values.Count == 0)
        {
            if (emptyMatchesNothing)
            {
                parts.Add("0");
            }
            return;
        }

        var names = new List<string>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var name = $"${prefix}{i.ToString(CultureInfo.InvariantCulture)}";
            names.Add(name);
            cmd.Parameters.AddWithValue(name, values[i]);
        }

        parts.Add($"{alias}.{column} IN ({string.Join(",", names)})");
    }
}
