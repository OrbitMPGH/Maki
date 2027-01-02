using System.Text.RegularExpressions;

namespace Maki.Api.Komga;

/// <summary>The body of Komga's list API (<c>POST series/list</c>, <c>POST books/list</c>, Komga 1.19+).</summary>
public sealed record KomgaSearch(KomgaCondition? Condition = null, string? FullTextSearch = null);

/// <summary>
/// One node of a Komga search condition: either a group (<c>allOf</c>, <c>anyOf</c>) or a single
/// field test. Fields that are not declared are ignored; <c>AgeRating</c> and <c>SharingLabel</c> are,
/// though Maki has neither, so excluding one shows everything and asking for one shows nothing.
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
    KomgaOperator<double?>? NumberSort = null,
    KomgaOperator<string>? Language = null,
    KomgaOperator<object>? AgeRating = null,
    KomgaOperator<string>? SharingLabel = null,
    KomgaOperator<string>? OneShot = null,
    KomgaOperator<string>? Complete = null,
    KomgaDateOperator? ReleaseDate = null,
    KomgaDateOperator? ReadDate = null);

public sealed record KomgaOperator<T>(string? Operator = null, T? Value = default)
{
    /// <summary>Komga reads <c>IS_TRUE</c> as <c>isTrue</c>, and Komgarot writes them that way.</summary>
    public string Name { get; } = KomgaSearchQuery.OperatorName(Operator);
}

/// <summary>A test of a time: <c>before</c> and <c>after</c> carry a moment, <c>isInTheLast</c> an ISO 8601 duration.</summary>
public sealed record KomgaDateOperator(string? Operator = null, string? DateTime = null, string? Duration = null)
{
    public string Name { get; } = KomgaSearchQuery.OperatorName(Operator);
}

/// <summary>One of the texts a search accepts, in any field or only in <paramref name="Field"/>.</summary>
public sealed record KomgaText(string? Field, string Text);

/// <summary>One test of a book's <c>numberSort</c>, compared as the 32-bit floats apps keep it in.</summary>
public sealed record KomgaNumberTest(string Operator, double Value)
{
    /// <returns>Null for an operator Maki does not know.</returns>
    public static KomgaNumberTest? From(KomgaOperator<double?>? op) =>
        op is { Name: "is" or "isnot" or "lessthan" or "greaterthan", Value: { } value }
            ? new KomgaNumberTest(op.Name, value)
            : null;

    public bool Accepts(double numberSort) => Operator switch
    {
        "is" => (float)numberSort == (float)Value,
        "isnot" => (float)numberSort != (float)Value,
        "lessthan" => (float)numberSort < (float)Value,
        _ => (float)numberSort > (float)Value,
    };
}

public sealed record KomgaAuthorMatch(string? Name = null, string? Role = null);

/// <summary>
/// Turns a list API search into the flat filters the <c>GET</c> lists take: every <c>allOf</c> term
/// narrows, and an <c>anyOf</c> over one field is that field's list of accepted values, which is
/// the shape the Mihon extension sends. Terms over the same field are kept apart, so two tags under
/// <c>allOf</c> need both. What has no flat form (an <c>anyOf</c> across fields, <c>isNot</c>, dates, flags) goes
/// along as it is, for <see cref="KomgaCatalogService"/> to test row by row. A field nobody knows is left
/// out, so the result is wider rather than wrongly empty.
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
        var series = terms.Ids(SeriesKey);
        // Always true, as no series is served as a one-shot, and Paperback can send it with every list.
        terms.Rest.RemoveAll(c => c.OneShot?.Name == "isfalse");
        return new KomgaSeriesQuery(
            Texts(search?.FullTextSearch), terms.Ids(LibraryKey), readStatus, status, terms.AllOf(GenreKey),
            terms.AllOf(TagKey), publishers, terms.AllOf(AuthorKey), sort, terms.Rest, series);
    }

    public static KomgaBookQuery Books(KomgaSearch? search, string? sort)
    {
        var terms = Collect(search?.Condition);
        var readStatus = terms.OneOf(ReadStatusKey);
        var series = terms.Ids(SeriesKey);
        return new KomgaBookQuery(Texts(search?.FullTextSearch), terms.Ids(LibraryKey), readStatus, sort, series,
            terms.Numbers, terms.AllOf(TagKey), terms.AllOf(AuthorKey), terms.Rest);
    }

    public static string OperatorName(string? name) => (name ?? string.Empty).Replace("_", string.Empty).ToLowerInvariant();

    public static List<KomgaText>? Plain(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : [new KomgaText(null, text.Trim())];

    /// <summary>
    /// Komga's full text search is Lucene. Of its syntax Maki reads what apps write by themselves,
    /// <c>(term) OR tag:(term)</c> from Koharia and <c>author:(name)</c> from Komgarot. Anything else is taken as
    /// plain text, with the escapes clients put before special characters removed.
    /// </summary>
    internal static List<KomgaText>? Texts(string? fullTextSearch)
    {
        if (string.IsNullOrWhiteSpace(fullTextSearch))
        {
            return null;
        }

        var texts = new List<KomgaText>();
        var at = 0;
        while (at < fullTextSearch.Length)
        {
            var match = LuceneAlternative().Match(fullTextSearch, at);
            if (!match.Success || Unescaped(match.Groups["text"].Value) is not { Length: > 0 } text)
            {
                return Plain(Unescaped(fullTextSearch));
            }

            texts.Add(new KomgaText(match.Groups["field"] is { Success: true } field ? field.Value.ToLowerInvariant() : null, text));
            at = match.Index + match.Length;
        }

        return texts;
    }

    private static string Unescaped(string text) => LuceneEscape().Replace(text, "$1").Trim();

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
            else
            {
                terms.Rest.Add(new KomgaCondition(AnyOf: alternatives));
            }
        }

        // Maki serves no deleted series and has no collections or read lists.
        if (condition.Deleted?.Name == "istrue" || Is(condition.CollectionId) is not null ||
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
        else if (condition is { AllOf: null or { Count: 0 }, AnyOf: null or { Count: 0 } } && IsTestable(condition))
        {
            terms.Rest.Add(condition);
        }
    }

    /// <summary>
    /// Keeps out the terms every app sends and Maki needs no test for (<c>deleted isFalse</c>,
    /// <c>mediaStatus</c>), which would cost the plain browse its paging in SQL.
    /// </summary>
    private static bool IsTestable(KomgaCondition c) =>
        c.LibraryId is not null || c.SeriesId is not null || c.ReadStatus is not null || c.SeriesStatus is not null ||
        c.Genre is not null || c.Tag is not null || c.Publisher is not null || c.Author is not null ||
        c.Language is not null || c.AgeRating is not null || c.SharingLabel is not null || c.OneShot is not null ||
        c.Complete is not null || c.ReleaseDate is not null || c.ReadDate is not null;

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
        op is { Name: "is", Value: { } value } ? value : null;

    [GeneratedRegex("""
        \G\s*(?:(?<field>title|tag|genre|author|writer|penciller|publisher):)?
        (?:\((?<text>(?:\\.|[^()\\])+)\)|"(?<text>(?:\\.|[^"\\])+)"|(?<text>(?:\\.|[^\s()":\\])+))
        \s*(?:\bOR\s+(?=\S)|$)
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex LuceneAlternative();

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex LuceneEscape();

    /// <summary>Each field's terms, one group per conjunct; a group holds the values it accepts.</summary>
    private sealed class Terms
    {
        private readonly Dictionary<string, List<List<string>>> _groups = [];

        public bool MatchesNothing { get; set; }

        public List<IReadOnlyCollection<KomgaNumberTest>> Numbers { get; } = [];

        public List<KomgaCondition> Rest { get; } = [];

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
