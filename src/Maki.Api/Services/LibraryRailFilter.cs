using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;

namespace Maki.Api.Services;

public sealed record LibraryRailRow(int Id, long? MangaBakaId, string Title, string SortTitle,
    IReadOnlyList<string> Genres, IReadOnlyList<string> Tags, string? ContentRating, int? Year, SeriesStatus Status,
    string? Type, int? TotalChapters, DateTime Added, string? AuthorStory = null, string? AuthorArt = null,
    string? Publisher = null);

public static class LibraryRailFilter
{
    public static bool MatchesLocal(LibraryRailRow s, RecommendationFilters f)
    {
        if (f.YearMin is int ymin && (s.Year is not int y1 || y1 < ymin)) return false;

        if (f.YearMax is int ymax && (s.Year is not int y2 || y2 > ymax)) return false;

        if (f.MinChapters is int cmin && (s.TotalChapters is not int c1 || c1 < cmin)) return false;

        if (f.MaxChapters is int cmax && (s.TotalChapters is not int c2 || c2 > cmax)) return false;

        // The score lives in the dump, not on the series.
        if (f.MinRating is not null) return false;

        if (f.Types is { Count: > 0 } types && !types.Contains(s.Type ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            return false;

        if (f.Statuses is { Count: > 0 } statuses &&
            !statuses.Any(st => MangaBakaProvider.MapStatus(st) is var mapped && mapped != SeriesStatus.Unknown && mapped == s.Status))
            return false;

        if (f.ContentRatings is { Count: > 0 } ratings && !ContentRating.CoversAll(ratings) &&
            !ratings.Contains(s.ContentRating ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            return false;

        // MatchesNames covers the rules only, so the legacy lists are applied here as the implicit
        // "all" rule they stand for.
        if (f.Genres is { Count: > 0 } genres && !genres.All(g => s.Genres.Contains(g, StringComparer.OrdinalIgnoreCase)))
            return false;

        if (f.Tags is { Count: > 0 } tags && !tags.All(t => s.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
            return false;

        return f.MatchesNames(s.Genres.ToList(), s.Tags.ToList());
    }

    public static bool MatchesCredits(LibraryRailRow s, RecommendationFilters f) =>
        f.Credits is not { Count: > 0 } credits || credits.Any(c => Credited(s, c));

    private static bool Credited(LibraryRailRow s, CatalogueCredit credit)
    {
        var key = CatalogueText.RomanizationKey(credit.Name);
        string?[] fields = credit.Role switch
        {
            CatalogueCredits.Author => [s.AuthorStory],
            CatalogueCredits.Artist => [s.AuthorArt],
            CatalogueCredits.Studio => [s.Publisher],
            _ => [s.AuthorStory, s.AuthorArt, s.Publisher],
        };

        return key.Length > 0 && fields.Any(field => field is not null && Names(field).Any(name => name == key));
    }

    private static IEnumerable<string> Names(string field)
    {
        var parts = field.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            yield return CatalogueText.RomanizationKey(parts[i]);
            if (i + 1 < parts.Length)
            {
                yield return CatalogueText.RomanizationKey($"{parts[i]} {parts[i + 1]}");
            }
        }
    }

    public static IReadOnlyList<int> Order(
        IEnumerable<LibraryRailRow> rows,
        string? sort,
        IReadOnlyDictionary<int, DateTime> lastRead,
        Func<LibraryRailRow, int?> popularity)
    {
        var byTitle = StringComparer.OrdinalIgnoreCase;
        string TitleOf(LibraryRailRow r) => string.IsNullOrWhiteSpace(r.SortTitle) ? r.Title : r.SortTitle;

        IEnumerable<LibraryRailRow> ordered = sort switch
        {
            CustomRailSorts.Title => rows.OrderBy(TitleOf, byTitle),
            CustomRailSorts.Read => rows
                .OrderByDescending(r => lastRead.TryGetValue(r.Id, out var at) ? at : DateTime.MinValue)
                .ThenByDescending(r => r.Added),
            CustomRailSorts.Popular => rows
                .OrderBy(r => popularity(r) ?? int.MaxValue).ThenBy(TitleOf, byTitle),
            _ => rows.OrderByDescending(r => r.Added),
        };

        return ordered.Select(r => r.Id).ToList();
    }
}
