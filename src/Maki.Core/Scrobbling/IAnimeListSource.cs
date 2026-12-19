using static Maki.Core.Scrobbling.TrackerJson;

namespace Maki.Core.Scrobbling;

public record AnimeListEntry(
    long AnimeId,
    string Title,
    int? Score,
    AnimeWatchStatus Status,
    long? AniListMangaId = null,
    long? MalMangaId = null,
    bool RelationsResolved = false,
    long? MalAnimeId = null,
    string? Format = null,
    DateOnly? StartDate = null,
    DateOnly? EndDate = null,
    int? Episodes = null,
    int? Progress = null,
    DateTime? ListUpdatedAtUtc = null);

public static class AnimeListFields
{
    private static readonly HashSet<string> Formats = ["TV", "TV_SHORT", "ONA", "MOVIE", "OVA", "SPECIAL", "MUSIC"];

    public static string? NormalizeFormat(string? raw)
    {
        var upper = raw?.Trim().ToUpperInvariant();
        return upper is not null && Formats.Contains(upper) ? upper : null;
    }

    public static DateOnly? DateOf(int? year, int? month, int? day) =>
        year is { } y and >= 1 and <= 9999 && month is { } m and >= 1 and <= 12 && day is { } d and >= 1 &&
        d <= DateTime.DaysInMonth(y, m)
            ? new DateOnly(y, m, d)
            : null;

    public static DateOnly? ParseFullDate(string? raw) =>
        DateOnly.TryParseExact(raw?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    public static DateTime? FromUnixSeconds(long? seconds) =>
        seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime : null;

    public static DateTime? ParseTimestamp(string? raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.UtcDateTime
            : null;
}

public record AnimeRelatedManga(long? AniListMangaId, long? MalMangaId);

public record AnimeListResult(IReadOnlyList<AnimeListEntry> Entries, bool Truncated = false);

public interface IAnimeListSource
{
    Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default);
    Task<AnimeRelatedManga?> RelatedMangaAsync(int userId, long animeId, CancellationToken ct = default);
}

public readonly record struct AnimeMangaRelation(
    string RelationType, long Id, long? IdMal, string MediaType, string? Format);

public static class AnimeRelationPicker
{
    private static int RelationRank(string relationType) => relationType.ToUpperInvariant() switch
    {
        "SOURCE" => 0,
        "ADAPTATION" => 1,
        "PARENT" => 2,
        "ALTERNATIVE" => 3,
        _ => int.MaxValue,
    };

    // AniList files light novels under type: MANGA; drop them so manga adaptations win over source novels.
    private static int FormatRank(string? format) => (format ?? "").ToUpperInvariant() switch
    {
        "MANGA" => 0,
        "ONE_SHOT" => 1,
        "NOVEL" or "LIGHT_NOVEL" => int.MaxValue,
        _ => 2,
    };

    public static AnimeMangaRelation? Pick(IEnumerable<AnimeMangaRelation> edges) =>
        edges
            .Where(e => string.Equals(e.MediaType, "MANGA", StringComparison.OrdinalIgnoreCase))
            .Where(e => RelationRank(e.RelationType) != int.MaxValue && FormatRank(e.Format) != int.MaxValue)
            .OrderBy(e => FormatRank(e.Format))
            .ThenBy(e => RelationRank(e.RelationType))
            .Select(e => (AnimeMangaRelation?)e)
            .FirstOrDefault();

    internal static IEnumerable<AnimeMangaRelation> ReadRelations(JsonElement media)
    {
        if (!TryArray(GetObject(media, "relations"), "edges", out var edges)) yield break;

        foreach (var edge in edges.EnumerateArray())
        {
            var node = GetObject(edge, "node");
            if (GetInt(node, "id") is not { } id) continue;

            yield return new AnimeMangaRelation(
                GetString(edge, "relationType") ?? "",
                id,
                GetInt(node, "idMal"),
                GetString(node, "type") ?? "",
                GetString(node, "format"));
        }
    }
}
