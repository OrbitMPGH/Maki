namespace Maki.Core.Recommendations;

public record AnimeSignalRow(
    string Service, long AnimeId, long? MalAnimeId, string? Title, int? Score, AnimeWatchStatus Status, long? MangaBakaId,
    string? Format = null, DateOnly? StartDate = null, DateOnly? EndDate = null, int? Episodes = null, int? Progress = null);

public record AnimeSignalGroup(
    string Key, long? MangaBakaId, string Title, IReadOnlyList<string> Services, int AnimeCount, double Score,
    AnimeWatchStatus Status) {
    public AnimeSignalRole Role => AnimeSignalPolicy.RoleOf(Status, Score);
}

public static class AnimeSignalGrouping {
    private static int StatusRank(AnimeWatchStatus status) => status switch {
        AnimeWatchStatus.Completed => 0,
        AnimeWatchStatus.Watching => 1,
        AnimeWatchStatus.OnHold => 2,
        AnimeWatchStatus.Dropped => 3,
        _ => 4,
    };
    public static IReadOnlyList<AnimeSignalGroup> Group(IEnumerable<AnimeSignalRow> rows) =>
        rows.Where(r => r.Score is not null).GroupBy(DedupeKey, StringComparer.Ordinal).Select(MergeTrackers)
            .GroupBy(a => a.MangaBakaId is { } id ? $"manga:{id}" : $"anime:{a.Key}", StringComparer.Ordinal)
            .Select(MergeSeasons)
            .ToList();
    public static IReadOnlyList<AnimeWatchedSeason> Watched(IEnumerable<AnimeSignalRow> rows) =>
        rows.GroupBy(DedupeKey, StringComparer.Ordinal).Select(MergeTrackers)
            .Select(
        a => new AnimeWatchedSeason(
        a.AnimeId, a.MalAnimeId, a.Title, a.Services,
        a.Score is { } score ? (int)Math.Round(score, MidpointRounding.AwayFromZero) : null, a.Status, a.Format, a.StartDate,
        a.EndDate, a.Episodes, a.Progress, a.MangaBakaId))
            .ToList();
    public static IReadOnlySet<long> WatchedManga(IEnumerable<AnimeSignalRow> rows) =>
        Watched(rows)
            .Where(s => s.MangaBakaId is not null && s.Status is AnimeWatchStatus.Completed or AnimeWatchStatus.Watching)
            .Select(s => s.MangaBakaId!.Value)
            .ToHashSet();
    private static string DedupeKey(AnimeSignalRow row) =>
        row.MalAnimeId is { } mal and > 0 ? $"mal-anime:{mal}" : $"{row.Service}:{row.AnimeId}";
    private static Anime MergeTrackers(IGrouping<string, AnimeSignalRow> rows) {
        // Ordered by service so the title, the manga id and the tie-breaks do not depend on the
        // order SQLite handed the rows back: an unordered pick would make the panel's text change
        // between two requests over identical data.
        var ordered = rows.OrderBy(r => r.Service, StringComparer.Ordinal).ThenBy(r => r.AnimeId).ToList();
        var first = ordered.FirstOrDefault(r => r.Service == "anilist") ?? ordered[0];
        // Planning rows leave before the averaging, same as MergeSeasons: a reader who watched and
        // scored one tracker's entry while a stale Planning row for the same show sits on another
        // must not have that row dilute the real opinion. Only when every row is Planning (an
        // unwatched season somehow carrying a score) does the average fall back to all of them.
        var evidence = ordered.Where(r => r.Status != AnimeWatchStatus.Planning).ToList();
        if (evidence.Count == 0) evidence = ordered;
        var rank = evidence.Min(r => StatusRank(r.Status));
        return new Anime(
            rows.Key,
            first.AnimeId,
            ordered.Select(r => r.MalAnimeId).FirstOrDefault(id => id is not null),
            ordered.Select(r => r.MangaBakaId).FirstOrDefault(id => id is not null),
            ordered.Select(r => r.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? string.Empty,
            ordered.Select(r => r.Service).Distinct(StringComparer.Ordinal).ToList(),
            // Two trackers holding two scores for one show is a scrobbler that rounded differently,
            // or a rating the reader changed on one side and not the other. Either way it is one
            // opinion, so it averages rather than counting twice.
            Average(evidence.Select(r => (double?)r.Score)),
            evidence.First(r => StatusRank(r.Status) == rank).Status,
            ordered.Select(r => r.Format).FirstOrDefault(f => f is not null),
            ordered.Select(r => r.StartDate).FirstOrDefault(d => d is not null),
            ordered.Select(r => r.EndDate).FirstOrDefault(d => d is not null),
            ordered.Select(r => r.Episodes).FirstOrDefault(e => e is not null),
            ordered.Max(r => r.Progress));
    }

    private static AnimeSignalGroup MergeSeasons(IGrouping<string, Anime> anime) {
        var all = anime.OrderBy(a => a.Key, StringComparer.Ordinal).ToList();
        // Plan-to-watch entries leave before the averaging. The policy already ignores them one by
        // one, and letting them in here would be a back door to the same mistake: a score typed
        // into an unwatched season's box would drag the franchise's average with it.
        var evidence = all.Where(a => a.Status != AnimeWatchStatus.Planning).ToList();
        if (evidence.Count == 0) evidence = all;
        var rank = evidence.Min(a => StatusRank(a.Status));
        return new AnimeSignalGroup(
            anime.Key,
            all.Select(a => a.MangaBakaId).FirstOrDefault(id => id is not null),
            // The shortest title in the group. Seasons are named by suffixing the first one
            // ("Vinland Saga", "Vinland Saga Season 2"), so the shortest is the franchise as the
            // reader would name it, and it is the one line on the panel that has to read well.
            all.OrderBy(a => a.Title.Length).ThenBy(a => a.Title, StringComparer.Ordinal).Select(a => a.Title).FirstOrDefault(t => t.Length > 0) ?? string.Empty,
            all.SelectMany(a => a.Services).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList(),
            all.Count,
            evidence.Average(a => a.Score!.Value),
            evidence.First(a => StatusRank(a.Status) == rank).Status);
    }

    private static double? Average(IEnumerable<double?> scores) {
        var scored = scores.Where(s => s is not null).Select(s => s!.Value).ToList();
        return scored.Count > 0 ? scored.Average() : null;
    }

    private sealed record Anime(
        string Key, long AnimeId, long? MalAnimeId, long? MangaBakaId, string Title, IReadOnlyList<string> Services,
        double? Score, AnimeWatchStatus Status, string? Format, DateOnly? StartDate, DateOnly? EndDate, int? Episodes,
        int? Progress);
}
