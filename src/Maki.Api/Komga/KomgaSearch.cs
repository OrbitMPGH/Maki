namespace Maki.Api.Komga;

public sealed record KomgaSearch(KomgaCondition? Condition = null, string? FullTextSearch = null);

public sealed record KomgaCondition(
    List<KomgaCondition>? AllOf = null, List<KomgaCondition>? AnyOf = null, KomgaOperator<string>? Deleted = null,
    KomgaOperator<string>? LibraryId = null, KomgaOperator<string>? SeriesId = null, KomgaOperator<string>? CollectionId = null,
    KomgaOperator<string>? ReadListId = null, KomgaOperator<string>? ReadStatus = null,
    KomgaOperator<string>? SeriesStatus = null, KomgaOperator<string>? Genre = null, KomgaOperator<string>? Tag = null,
    KomgaOperator<string>? Publisher = null, KomgaOperator<KomgaAuthorMatch>? Author = null);

public sealed record KomgaOperator<T>(string? Operator = null, T? Value = default);
public sealed record KomgaAuthorMatch(string? Name = null, string? Role = null);

public static partial class KomgaSearchQuery {
    private const string LibraryKey = "libraryId";
    private const string SeriesKey = "seriesId";
    private const string ReadStatusKey = "readStatus";
    private const string StatusKey = "seriesStatus";
    private const string GenreKey = "genre";
    private const string TagKey = "tag";
    private const string PublisherKey = "publisher";
    private const string AuthorKey = "author";
    public static KomgaSeriesQuery Series(KomgaSearch? search, string? sort) {
        var terms = Collect(search?.Condition);
        var readStatus = terms.OneOf(ReadStatusKey);
        var status = terms.OneOf(StatusKey);
        var publishers = terms.OneOf(PublisherKey);
        return new KomgaSeriesQuery(
            Text(search?.FullTextSearch), terms.Ids(LibraryKey), readStatus, status, terms.AllOf(GenreKey),
            terms.AllOf(TagKey), publishers, terms.AllOf(AuthorKey), sort);
    }

    public static KomgaBookQuery Books(KomgaSearch? search, string? sort) {
        var terms = Collect(search?.Condition);
        var readStatus = terms.OneOf(ReadStatusKey);
        var series = terms.Ids(SeriesKey);
        return new KomgaBookQuery(Text(search?.FullTextSearch), terms.Ids(LibraryKey), readStatus, sort, series);
    }

    private static string? Text(string? fullTextSearch) =>
        string.IsNullOrWhiteSpace(fullTextSearch) ? null : LuceneEscape().Replace(fullTextSearch, "$1").Trim();
    private static Terms Collect(KomgaCondition? condition) {
        var terms = new Terms();
        if (condition is not null) Visit(condition, terms);
        return terms;
    }

    private static void Visit(KomgaCondition condition, Terms terms) {
        foreach (var child in condition.AllOf ?? []) Visit(child, terms);
        if (condition.AnyOf is { Count: > 0 } alternatives) {
            var leaves = alternatives.Select(Leaf).ToList();
            if (leaves.All(l => l is not null) && leaves.Select(l => l!.Value.Key).Distinct().Count() == 1)
                terms.Require(leaves[0]!.Value.Key, leaves.Select(l => l!.Value.Value));
        }
        // Maki serves no deleted series and has no collections or read lists.
        if (condition.Deleted?.Operator == "isTrue" || Is(condition.CollectionId) is not null ||
            Is(condition.ReadListId) is not null)
            terms.MatchesNothing = true;
        if (Leaf(condition) is { } leaf) terms.Require(leaf.Key, [leaf.Value]);
    }

    private static (string Key, string Value)? Leaf(KomgaCondition c) {
        if (c.AllOf is { Count: > 0 } || c.AnyOf is { Count: > 0 }) return null;
        if (Is(c.Author) is { Name: { Length: > 0 } name } author) return (AuthorKey, $"{name},{author.Role}");
        return (Is(c.LibraryId), Is(c.SeriesId), Is(c.ReadStatus), Is(c.SeriesStatus), Is(c.Genre), Is(c.Tag),
                Is(c.Publisher)) switch {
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

    private static T? Is<T>(KomgaOperator<T>? op) where T : class => op is { Operator: "is", Value: { } value } ? value : null;
    [GeneratedRegex(@"\\(.)")]
    private static partial Regex LuceneEscape();
    private sealed class Terms {
        private readonly Dictionary<string, List<List<string>>> _groups = [];
        public bool MatchesNothing { get; set; }
        public void Require(string key, IEnumerable<string> anyOf) {
            if (!_groups.TryGetValue(key, out var groups)) _groups[key] = groups = [];
            groups.Add(anyOf.ToList());
        }
        public List<string>? OneOf(string key) {
            if (!_groups.TryGetValue(key, out var groups)) return null;
            var accepted = groups.Skip(1).Aggregate(
                new HashSet<string>(groups[0], StringComparer.OrdinalIgnoreCase),
                (set, group) => {
                    set.IntersectWith(group);
                    return set;
                });
            if (accepted.Count == 0) MatchesNothing = true;
            return groups[0].Where(accepted.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        public List<IReadOnlyCollection<string>>? AllOf(string key) =>
            _groups.TryGetValue(key, out var groups) ? [.. groups] : null;
        public List<int>? Ids(string key) {
            var values = OneOf(key);
            if (MatchesNothing) return [-1];
            return values?.Select(v => int.TryParse(v, out var id) ? id : -1).ToList();
        }
    }
}
