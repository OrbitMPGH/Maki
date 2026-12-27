using System.Text.RegularExpressions;

namespace Maki.Api.Komga;

/// <summary>The body of Komga's list API (<c>POST series/list</c>, <c>POST books/list</c>, Komga 1.19+).</summary>
public sealed record KomgaSearch(KomgaCondition? Condition = null, string? FullTextSearch = null);

/// <summary>
/// One node of a Komga search condition: either a group (<c>allOf</c>, <c>anyOf</c>) or a single
/// field test. Fields Maki has no equivalent for are not declared and so are ignored.
/// </summary>
public sealed record KomgaCondition(
    List<KomgaCondition>? AllOf = null,
    List<KomgaCondition>? AnyOf = null,
    KomgaOperator<string>? Deleted = null,
    KomgaOperator<string>? LibraryId = null,
    KomgaOperator<string>? SeriesId = null,
    KomgaOperator<string>? CollectionId = null,
    KomgaOperator<string>? ReadListId = null,
    KomgaOperator<string>? ReadStatus = null,
    KomgaOperator<string>? SeriesStatus = null,
    KomgaOperator<string>? Genre = null,
    KomgaOperator<string>? Tag = null,
    KomgaOperator<string>? Publisher = null,
    KomgaOperator<KomgaAuthorMatch>? Author = null,
    KomgaOperator<double?>? NumberSort = null);

public sealed record KomgaOperator<T>(string? Operator = null, T? Value = default);

/// <summary>One test of a book's <c>numberSort</c>, compared as the 32-bit floats apps keep it in.</summary>
public sealed record KomgaNumberTest(string Operator, double Value)
{
    /// <returns>Null for an operator Maki does not know.</returns>
    public static KomgaNumberTest? From(KomgaOperator<double?>? op) =>
        op is { Operator: "is" or "isNot" or "lessThan" or "greaterThan", Value: { } value }
            ? new KomgaNumberTest(op.Operator, value)
            : null;

    public bool Accepts(double numberSort) => Operator switch
    {
        "is" => (float)numberSort == (float)Value,
        "isNot" => (float)numberSort != (float)Value,
        "lessThan" => (float)numberSort < (float)Value,
        _ => (float)numberSort > (float)Value,
    };
}

public sealed record KomgaAuthorMatch(string? Name = null, string? Role = null);

/// <summary>
/// Turns a list API search into the flat filters the <c>GET</c> lists take: every <c>allOf</c> term
/// narrows, and an <c>anyOf</c> over one field is that field's list of accepted values, which is
/// the shape the Mihon extension sends. Terms over the same field are kept apart, so two tags under
/// <c>allOf</c> need both. Terms with no flat form (an <c>anyOf</c> across fields, an operator other
/// than <c>is</c> on anything but a number) are left out, so the result is wider rather than wrongly empty.
/// </summary>
public static partial class KomgaSearchQuery
{
    private const string LibraryKey = "libraryId";
    private const string SeriesKey = "seriesId";
    private const string ReadStatusKey = "readStatus";
    private const string StatusKey = "seriesStatus";
    private const string GenreKey = "genre";
    private const string TagKey = "tag";
    private const string PublisherKey = "publisher";
    private const string AuthorKey = "author";

    public static KomgaSeriesQuery Series(KomgaSearch? search, string? sort)
    {
        var terms = Collect(search?.Condition);
        var readStatus = terms.OneOf(ReadStatusKey);
        var status = terms.OneOf(StatusKey);
        var publishers = terms.OneOf(PublisherKey);
        return new KomgaSeriesQuery(
            Text(search?.FullTextSearch), terms.Ids(LibraryKey), readStatus, status, terms.AllOf(GenreKey),
            terms.AllOf(TagKey), publishers, terms.AllOf(AuthorKey), sort);
    }

    public static KomgaBookQuery Books(KomgaSearch? search, string? sort)
    {
        var terms = Collect(search?.Condition);
        var readStatus = terms.OneOf(ReadStatusKey);
        var series = terms.Ids(SeriesKey);
        return new KomgaBookQuery(Text(search?.FullTextSearch), terms.Ids(LibraryKey), readStatus, sort, series,
            terms.Numbers);
    }

    /// <summary>Komga's full text search is Lucene, so clients escape its syntax; Maki matches the plain text.</summary>
    private static string? Text(string? fullTextSearch) =>
        string.IsNullOrWhiteSpace(fullTextSearch) ? null : LuceneEscape().Replace(fullTextSearch, "$1").Trim();

    private static Terms Collect(KomgaCondition? condition)
    {
        var terms = new Terms();
        if (condition is not null)
        {
            Visit(condition, terms);
        }

        return terms;
    }

    private static void Visit(KomgaCondition condition, Terms terms)
    {
        foreach (var child in condition.AllOf ?? [])
        {
            Visit(child, terms);
        }

        if (condition.AnyOf is { Count: > 0 } alternatives)
        {
            var leaves = alternatives.Select(Leaf).ToList();
            var numbers = alternatives.Select(NumberLeaf).ToList();
            if (numbers.All(n => n is not null))
            {
                terms.Numbers.Add(numbers.OfType<KomgaNumberTest>().ToList());
            }
            else if (leaves.All(l => l is not null) && leaves.Select(l => l!.Value.Key).Distinct().Count() == 1)
            {
                terms.Require(leaves[0]!.Value.Key, leaves.Select(l => l!.Value.Value));
            }
        }

        // Maki serves no deleted series and has no collections or read lists.
        if (condition.Deleted?.Operator == "isTrue" || Is(condition.CollectionId) is not null ||
            Is(condition.ReadListId) is not null)
        {
            terms.MatchesNothing = true;
        }

        if (NumberLeaf(condition) is { } number)
        {
            terms.Numbers.Add([number]);
        }

        if (Leaf(condition) is { } leaf)
        {
            terms.Require(leaf.Key, [leaf.Value]);
        }
    }

    private static KomgaNumberTest? NumberLeaf(KomgaCondition c) =>
        c.AllOf is { Count: > 0 } || c.AnyOf is { Count: > 0 } ? null : KomgaNumberTest.From(c.NumberSort);

    private static (string Key, string Value)? Leaf(KomgaCondition c)
    {
        if (c.AllOf is { Count: > 0 } || c.AnyOf is { Count: > 0 })
        {
            return null;
        }

        if (Is(c.Author) is { Name: { Length: > 0 } name } author)
        {
            return (AuthorKey, $"{name},{author.Role}");
        }

        return (Is(c.LibraryId), Is(c.SeriesId), Is(c.ReadStatus), Is(c.SeriesStatus), Is(c.Genre), Is(c.Tag),
                Is(c.Publisher)) switch
        {
            ({ } v, _, _, _, _, _, _) => (LibraryKey, v),
            (_, { } v, _, _, _, _, _) => (SeriesKey, v),
            (_, _, { } v, _, _, _, _) => (ReadStatusKey, v),
            (_, _, _, { } v, _, _, _) => (StatusKey, v),
            (_, _, _, _, { } v, _, _) => (GenreKey, v),
            (_, _, _, _, _, { } v, _) => (TagKey, v),
            (_, _, _, _, _, _, { } v) => (PublisherKey, v),
            _ => null,
        };
    }

    private static T? Is<T>(KomgaOperator<T>? op) where T : class =>
        op is { Operator: "is", Value: { } value } ? value : null;

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex LuceneEscape();

    /// <summary>Each field's terms, one group per conjunct; a group holds the values it accepts.</summary>
    private sealed class Terms
    {
        private readonly Dictionary<string, List<List<string>>> _groups = [];

        public bool MatchesNothing { get; set; }

        public List<IReadOnlyCollection<KomgaNumberTest>> Numbers { get; } = [];

        public void Require(string key, IEnumerable<string> anyOf)
        {
            if (!_groups.TryGetValue(key, out var groups))
            {
                _groups[key] = groups = [];
            }

            groups.Add(anyOf.ToList());
        }

        /// <summary>
        /// For a field a row has one value of: the values every group accepts. None left means
        /// nothing can match.
        /// </summary>
        public List<string>? OneOf(string key)
        {
            if (!_groups.TryGetValue(key, out var groups))
            {
                return null;
            }

            var accepted = groups.Skip(1).Aggregate(
                new HashSet<string>(groups[0], StringComparer.OrdinalIgnoreCase),
                (set, group) =>
                {
                    set.IntersectWith(group);
                    return set;
                });
            if (accepted.Count == 0)
            {
                MatchesNothing = true;
            }

            return groups[0].Where(accepted.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>For a field a row can have many values of: every group has to match.</summary>
        public List<IReadOnlyCollection<string>>? AllOf(string key) =>
            _groups.TryGetValue(key, out var groups) ? [.. groups] : null;

        /// <summary>An id no row has stands in for "nothing matches", as an unparseable one already does.</summary>
        public List<int>? Ids(string key)
        {
            var values = OneOf(key);
            if (MatchesNothing)
            {
                return [-1];
            }

            return values?.Select(v => int.TryParse(v, out var id) ? id : -1).ToList();
        }
    }
}
