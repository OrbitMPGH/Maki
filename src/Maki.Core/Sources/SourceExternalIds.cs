namespace Maki.Core.Sources;

public static class ExternalIdService {
    public const string MangaBaka = "mangabaka";
    public const string Mal = "mal";
    public const string AniList = "anilist";
    public const string Kitsu = "kitsu";
    public const string MangaUpdates = "mangaupdates";
    public const string MangaDex = "mangadex";
    public const string WeebCentral = "weebcentral";

    public static readonly IReadOnlyList<string> SourceSeriesIdServices = [MangaDex, WeebCentral];
}

public enum ExternalIdVerdict { NoEvidence, Match, Mismatch }

public static partial class SourceExternalIds {
    [GeneratedRegex(@"myanimelist\.net/manga/(\d+)", IgnoreCase)]
    private static partial Regex MalLink();
    [GeneratedRegex(@"anilist\.co/manga/(\d+)", IgnoreCase)]
    private static partial Regex AniListLink();
    [GeneratedRegex(@"kitsu\.(?:io|app)/manga/(\d+)", IgnoreCase)]
    private static partial Regex KitsuLink();

    [GeneratedRegex(@"mangaupdates\.com/series/([a-z0-9]+)(?:/|$)", IgnoreCase)]
    private static partial Regex MangaUpdatesLink();
    [GeneratedRegex(@"mangadex\.org/title/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})", IgnoreCase)]
    private static partial Regex MangaDexLink();
    [GeneratedRegex(@"mangabaka\.(?:org|dev)/(?:series/|manga/)?(\d+)", IgnoreCase)]
    private static partial Regex MangaBakaLink();
    static readonly (string Service, Regex Pattern)[] LinkPatterns =
    [
        (ExternalIdService.Mal, MalLink()), (ExternalIdService.AniList, AniListLink()), (ExternalIdService.Kitsu, KitsuLink()),
        (ExternalIdService.MangaUpdates, MangaUpdatesLink()), (ExternalIdService.MangaDex, MangaDexLink()),
        (ExternalIdService.MangaBaka, MangaBakaLink())];
    public static Dictionary<string, string> FromUrls(IEnumerable<string?> urls) {
        var found = new Dictionary<string, string>(OrdIgnoreCase);
        foreach (var url in urls) {
            if (Blank(url)) continue;
            foreach (var (service, pattern) in LinkPatterns)
                if (!found.ContainsKey(service) && pattern.Match(url) is { Success: true } m)
                    Set(found, service, m.Groups[1].Value);
        }
        return found;
    }

    public static Dictionary<string, string> From(params (string Service, string? Id)[] pairs) {
        var map = new Dictionary<string, string>(OrdIgnoreCase);
        foreach (var (service, id) in pairs) Set(map, service, id);
        return map;
    }

    public static void Set(IDictionary<string, string> map, string service, string? id) {
        if (!Blank(id) && id.Trim() is var trimmed && IsComparable(service, trimmed)) map[service] = trimmed;
    }

    public static bool IsComparable(string service, string id) => service switch {
        ExternalIdService.MangaUpdates => id.All(char.IsLetterOrDigit) && id.Any(char.IsLetter),
        ExternalIdService.MangaDex => Guid.TryParse(id, out _),
        ExternalIdService.WeebCentral => id.Length > 0 && id.All(char.IsLetterOrDigit),
        _ => id.All(char.IsAsciiDigit),
    };
    public static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? extra) {
        var merged = new Dictionary<string, string>(OrdIgnoreCase);
        foreach (var map in new[] { first, extra }) {
            if (map is null) continue;
            foreach (var (service, id) in map) Set(merged, service, id);
        }
        return merged;
    }

    public static ExternalIdVerdict Compare(IReadOnlyDictionary<string, string>? ours, IReadOnlyDictionary<string, string>? theirs) {
        if (ours is null || theirs is null || ours.Count == 0 || theirs.Count == 0) return ExternalIdVerdict.NoEvidence;
        var shared = 0;
        foreach (var (service, id) in ours) {
            if (!theirs.TryGetValue(service, out var other) || Blank(other)) continue;
            shared++;
            if (string.Equals(id.Trim(), other.Trim(), OrdinalIgnoreCase)) return ExternalIdVerdict.Match;
        }
        return shared > 0 ? ExternalIdVerdict.Mismatch : ExternalIdVerdict.NoEvidence;
    }
}
