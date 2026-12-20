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
    static int StatusRank(AnimeWatchStatus status) => status switch {
        AnimeWatchStatus.Completed => 0,
        AnimeWatchStatus.Watching => 1,
        AnimeWatchStatus.OnHold => 2,
        AnimeWatchStatus.Dropped => 3,
        _ => 4,
    };
    public static IReadOnlyList<AnimeSignalGroup> Group(IEnumerable<AnimeSignalRow> rows) =>
        rows.Where(r => r.Score is not null).GroupBy(DedupeKey, Ord).Select(MergeTrackers)
            .GroupBy(a => a.MangaBakaId is { } id ? $"manga:{id}" : $"anime:{a.Key}", Ord)
            .Select(MergeSeasons)
            .ToList();
    public static IReadOnlyList<AnimeWatchedSeason> Watched(IEnumerable<AnimeSignalRow> rows) =>
        rows.GroupBy(DedupeKey, Ord).Select(MergeTrackers)
            .Select(
        a => new AnimeWatchedSeason(
        a.AnimeId, a.MalAnimeId, a.Title, a.Services,
        a.Score is { } score ? (int)Round(score, MidpointRounding.AwayFromZero) : null, a.Status, a.Format, a.StartDate,
        a.EndDate, a.Episodes, a.Progress, a.MangaBakaId))
            .ToList();
    public static IReadOnlySet<long> WatchedManga(IEnumerable<AnimeSignalRow> rows) =>
        Watched(rows)
            .Where(s => s.MangaBakaId is not null && s.Status is AnimeWatchStatus.Completed or AnimeWatchStatus.Watching)
            .Select(s => s.MangaBakaId!.Value)
            .ToHashSet();
    static string DedupeKey(AnimeSignalRow row) =>
        row.MalAnimeId is { } mal and > 0 ? $"mal-anime:{mal}" : $"{row.Service}:{row.AnimeId}";
    static Anime MergeTrackers(IGrouping<string, AnimeSignalRow> rows) {

        var ordered = rows.OrderBy(r => r.Service, Ord).ThenBy(r => r.AnimeId).ToList();
        var first = ordered.FirstOrDefault(r => r.Service == "anilist") ?? ordered[0];

        var evidence = ordered.Where(r => r.Status != AnimeWatchStatus.Planning).ToList();
        if (evidence.Count == 0) evidence = ordered;
        var rank = evidence.Min(r => StatusRank(r.Status));
        return new Anime(
            rows.Key,
            first.AnimeId,
            ordered.Select(r => r.MalAnimeId).FirstOrDefault(id => id is not null),
            ordered.Select(r => r.MangaBakaId).FirstOrDefault(id => id is not null),
            ordered.Select(r => r.Title).FirstOrDefault(t => !Blank(t)) ?? "",
            ordered.Select(r => r.Service).Distinct(Ord).ToList(),

            Average(evidence.Select(r => (double?)r.Score)),
            evidence.First(r => StatusRank(r.Status) == rank).Status,
            ordered.Select(r => r.Format).FirstOrDefault(f => f is not null),
            ordered.Select(r => r.StartDate).FirstOrDefault(d => d is not null),
            ordered.Select(r => r.EndDate).FirstOrDefault(d => d is not null),
            ordered.Select(r => r.Episodes).FirstOrDefault(e => e is not null),
            ordered.Max(r => r.Progress));
    }

    static AnimeSignalGroup MergeSeasons(IGrouping<string, Anime> anime) {
        var all = anime.OrderBy(a => a.Key, Ord).ToList();

        var evidence = all.Where(a => a.Status != AnimeWatchStatus.Planning).ToList();
        if (evidence.Count == 0) evidence = all;
        var rank = evidence.Min(a => StatusRank(a.Status));
        return new AnimeSignalGroup(
            anime.Key,
            all.Select(a => a.MangaBakaId).FirstOrDefault(id => id is not null),

            all.OrderBy(a => a.Title.Length).ThenBy(a => a.Title, Ord).Select(a => a.Title).FirstOrDefault(t => t.Length > 0) ?? "",
            all.SelectMany(a => a.Services).Distinct(Ord).OrderBy(s => s, Ord).ToList(),
            all.Count,
            evidence.Average(a => a.Score!.Value),
            evidence.First(a => StatusRank(a.Status) == rank).Status);
    }

    static double? Average(IEnumerable<double?> scores) {
        var scored = scores.Where(s => s is not null).Select(s => s!.Value).ToList();
        return scored.Count > 0 ? scored.Average() : null;
    }

    record Anime(
        string Key, long AnimeId, long? MalAnimeId, long? MangaBakaId, string Title, IReadOnlyList<string> Services,
        double? Score, AnimeWatchStatus Status, string? Format, DateOnly? StartDate, DateOnly? EndDate, int? Episodes,
        int? Progress);
}
