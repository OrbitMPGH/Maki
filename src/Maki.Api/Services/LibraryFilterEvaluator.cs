namespace Maki.Api.Services;

public sealed record LibraryFilterContext(bool ReadTracking, string? MaxContentRating, DateTime Now);

public static class LibraryFilterEvaluator {
    const string All = "all";
    public static List<SeriesDto> Apply(IEnumerable<SeriesDto> rows, LibraryFilterSpec spec, LibraryFilterContext context) {
        var matching = rows.Where(s => s.ArchivedAt is null && Matches(s, spec, context)).ToList();
        var sort = Empty(spec.Sort) || spec.Sort == "archived" ? "added" : spec.Sort;
        var descending = spec.SortDir is "asc" or "desc" ? spec.SortDir == "desc" : DefaultDescending(sort);

        var ordered = matching.Order(Comparer(sort, descending)).ToList();
        return Search(ordered, spec.Query);
    }

    public static bool Matches(SeriesDto s, LibraryFilterSpec f, LibraryFilterContext context) {
        if (f.Status != All && s.Status != f.Status) return false;
        if (f.Types is { Count: > 0 } types && (s.Type is null || !types.Contains(s.Type))) return false;
        if (f.ReadingStatuses is { Count: > 0 } statuses && !statuses.Contains(s.ReadingStatus)) return false;
        if (f.UntaggedOnly) {
            if (s.TagIds.Count > 0) return false;
        } else {
            if (f.TagIds is { Count: > 0 } tagIds && !MatchesSet(tagIds, s.TagIds, f.TagMatch)) return false;
            if (f.ExcludeTagIds is { Count: > 0 } excluded && excluded.Any(s.TagIds.Contains)) return false;
        }
        if (f.Genres is { Count: > 0 } genres && !MatchesSet(genres, s.Genres, f.GenreMatch)) return false;
        if (f.ExcludeGenres is { Count: > 0 } excludedGenres && excludedGenres.Any(s.Genres.Contains)) return false;
        if (f.MetadataTags is { Count: > 0 } metaTags && !MatchesSet(metaTags, s.MetadataTags, f.MetadataTagMatch)) return false;

        var allowed = ContentRating.Allowed(context.MaxContentRating);
        if (f.ContentRatings?.Where(allowed.Contains).ToList() is { Count: > 0 } ratings &&
            (s.ContentRating is null || !ratings.Contains(s.ContentRating)))
            return false;
        var shown = s.Rating ?? s.ProvisionalRating;
        if (f.RatingState == "unrated" && shown is not null) return false;
        if (f.RatingState == "rated" && (shown is not double r || r < f.RatingMin || r > f.RatingMax)) return false;
        if ((f.CommunityRatingMin > 0 || f.CommunityRatingMax < 10) &&
            (s.CommunityRating is not double score || score < f.CommunityRatingMin || score > f.CommunityRatingMax))
            return false;
        if (f.Monitored != All && s.Monitored != (f.Monitored == "monitored")) return false;
        if (f.QualityProfile != All &&
            (f.QualityProfile == "default"
                ? s.UpgradeProfileId is not null
                : s.UpgradeProfileId?.ToString(Inv) != f.QualityProfile))
            return false;
        if (f.Completeness != All && (f.Completeness == "behind" ? Missing(s) <= 0 : Missing(s) > 0)) return false;
        if ((f.YearMin is not null || f.YearMax is not null) && (s.Year is not int year || year < f.YearMin || year > f.YearMax))
            return false;
        if (f.Credits is { Count: > 0 } credits && !CreditsOf(s).Any(credits.Contains)) return false;
        if (f.Publishers is { Count: > 0 } publishers && (s.Publisher is null || !publishers.Contains(s.Publisher))) return false;
        if (f.RootFolderIds is { Count: > 0 } folders && !folders.Contains(s.RootFolderId)) return false;
        if (f.Incognito != All && (s.Incognito != "Off") != (f.Incognito == "on")) return false;
        if (f.Muted != All && (s.NotificationMode == "Muted") != (f.Muted == "muted")) return false;
        if (f.Anime != All && s.HasAnime != (f.Anime == "has")) return false;
        if (f.NumberingClash != All && (s.NumberingClash is not null) != (f.NumberingClash == "clash")) return false;
        if (f.Overrides is { Count: > 0 } overrides &&
            !((overrides.Contains("readCleanup") && s.ReadFileCleanup != "Default") ||
              (overrides.Contains("pageConversion") && s.PageConversion != "Default")))
            return false;
        if (f.AddedWithinDays is int days && s.Added < context.Now.AddDays(-days)) return false;
        if (f.SourceState != All && !MatchesSourceState(s, f.SourceState)) return false;
        if (f.Sources is { Count: > 0 } sources && !MatchesSet(sources, s.Sources, f.SourceMatch)) return false;
        if (f.FileSources is { Count: > 0 } fileSources && !MatchesSet(fileSources, s.FileSources, f.FileSourceMatch))
            return false;
        if (f.ChapterMin is not null || f.ChapterMax is not null) {
            var n = ChapterCount(s, f.ChapterMode);
            if (n < f.ChapterMin || n > f.ChapterMax) return false;
        }
        if (f.ReadMin > 0 || f.ReadMax < 100) {
            var pct = (int)Round(Progress(s, context.ReadTracking).ReadPct ?? 0, MidpointRounding.AwayFromZero);
            if (pct < f.ReadMin || pct > f.ReadMax) return false;
        }
        return true;
    }

    static bool MatchesSet<T>(IReadOnlyCollection<T> wanted, IReadOnlyCollection<T> has, string mode) =>
        mode == All ? wanted.All(has.Contains) : wanted.Any(has.Contains);
    static bool MatchesSourceState(SeriesDto s, string state) => state switch {
        "none" => s.Sources.Count == 0,
        "hasDisabled" => s.Sources.Count > s.EnabledSources.Count,
        "noneEnabled" => s.Sources.Count > 0 && s.EnabledSources.Count == 0,
        "hasEnabled" => s.EnabledSources.Count > 0,
        _ => true,
    };
    static int Obtained(SeriesDto s) => s.ChapterFileCount + s.RemovedChapterCount;
    static int Missing(SeriesDto s) =>
        (s.WantedChapterCount != 0 ? s.WantedChapterCount : s.KnownChapterCount) - Obtained(s);
    static int ChapterCount(SeriesDto s, string mode) =>
        mode == "total" ? (s.WantedChapterCount != 0 ? s.WantedChapterCount : s.KnownChapterCount) : s.ChapterFileCount;
    static IEnumerable<string> CreditsOf(SeriesDto s) =>
        new[] { s.AuthorStory, s.AuthorArt }.SelectMany(c => (c ?? "").Split(',')).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct();
    readonly record struct ProgressShape(int Have, double? ReadPct, int? Unread);
    static ProgressShape Progress(SeriesDto s, bool readTracking) {
        var scoped = s.ProgressTotal > 0;
        var have = scoped ? s.ProgressHave : Obtained(s);
        var readable = scoped ? s.ProgressReadable ?? have : have;
        var read = scoped ? s.ProgressRead : s.ReadChapterCount;
        var tracked = readTracking && read is not null && readable > 0;
        return new ProgressShape(
            have, tracked ? Min(100, (double)read!.Value / readable * 100) : null,
            tracked ? Max(0, readable - read!.Value) : null);
    }

    static int Unread(SeriesDto s) => Max(0, s.ChapterFileCount - (s.ReadChapterCount ?? 0));
    static readonly string[] StatusOrder = ["Ongoing", "Hiatus", "Completed", "Cancelled", "Unknown"];
    static int StatusRank(string status) {
        var i = Array.IndexOf(StatusOrder, status);
        return i == -1 ? StatusOrder.Length : i;
    }

    static bool DefaultDescending(string sort) => sort is not ("title" or "status" or "author");
    static string TitleSortKey(SeriesDto s) {
        if (s.DisplayTitle == s.Title) return s.SortTitle;
        var lowered = s.DisplayTitle.ToLowerInvariant();
        var article = new[] { "the ", "a ", "an " }.FirstOrDefault(lowered.StartsWith);
        return article is null ? lowered : lowered[article.Length..];
    }

    static string? AuthorOf(SeriesDto s) {
        var name = (Empty(s.AuthorStory) ? s.AuthorArt ?? "" : s.AuthorStory).Trim();
        return name.Length == 0 ? null : name.ToLowerInvariant();
    }

    static double? Ticks(DateTime? at) => at?.Ticks;
    static IComparer<SeriesDto> Comparer(string sort, bool descending) {
        var sign = descending ? -1 : 1;
        Comparison<SeriesDto> nullable(Func<SeriesDto, double?> pick) => (a, b) => {
            var (x, y) = (pick(a), pick(b));
            if (x is null || y is null) return x is null ? (y is null ? 0 : 1) : -1;
            return x.Value.CompareTo(y.Value) * sign;
        };
        Comparison<SeriesDto> by(Func<SeriesDto, double> pick) => (a, b) => pick(a).CompareTo(pick(b)) * sign;
        var text = StringComparer.Create(Inv, CompareOptions.None);
        Comparison<SeriesDto> comparison = sort switch {
            "title" => (a, b) => text.Compare(TitleSortKey(a), TitleSortKey(b)) * sign,
            "incomplete" => by(s => Missing(s)),
            "status" => by(s => StatusRank(s.Status)),
            "read" => nullable(s => Ticks(s.LastReadAt)),
            "rating" => nullable(s => s.Rating ?? s.ProvisionalRating),
            "downloaded" => nullable(s => Ticks(s.LastDownloadedAt)),
            "year" => nullable(s => s.Year),
            "score" => nullable(s => s.CommunityRating),
            "unread" => by(s => Unread(s)),
            "released" => nullable(s => Ticks(s.LatestChapterAt)),
            "chapters" => by(s => ChapterCount(s, "total")),
            "author" => (a, b) => {
                var (x, y) = (AuthorOf(a), AuthorOf(b));
                if (x is null || y is null) return x is null ? (y is null ? 0 : 1) : -1;
                return text.Compare(x, y) * sign;
            },
            _ => by(s => s.Added.Ticks),
        };
        return System.Collections.Generic.Comparer<SeriesDto>.Create(comparison);
    }

    static readonly Regex NonWord = new(@"[^\p{L}\p{N}]+", Compiled);
    static string Normalize(string text) {
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var stripped = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed) {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
                stripped.Append(c);
        }
        return NonWord.Replace(stripped.ToString().ToLowerInvariant(), " ").Trim();
    }

    static bool TitleMatches(string query, string[] queryWords, string querySpaced, string queryCompact, string title) {
        if (title.ToLowerInvariant().Contains(query, Ordinal)) return true;
        var spaced = Normalize(title);
        var words = spaced.Length == 0 ? [] : spaced.Split(' ');
        var compact = string.Concat(words);
        if ((querySpaced.Length > 0 && spaced.Contains(querySpaced, Ordinal)) ||
            (queryCompact.Length > 0 && compact.Contains(queryCompact, Ordinal)))
            return true;
        return queryWords.Length > 0 && queryWords.All(word =>
            words.Any(w => w.StartsWith(word, Ordinal) || (word.Length >= 3 && w.Contains(word, Ordinal))));
    }

    static List<SeriesDto> Search(List<SeriesDto> rows, string? query) {
        var raw = (query ?? "").Trim().ToLowerInvariant();
        if (raw.Length == 0) return rows;
        var spaced = Normalize(query!);
        var words = spaced.Length == 0 ? [] : spaced.Split(' ');
        var compact = string.Concat(words);
        return rows
            .Where(s => new[] { s.Title, s.DisplayTitle, s.OriginalTitle }.Concat(s.AltTitleNames ?? [])
                .Any(t => !Empty(t) && TitleMatches(raw, words, spaced, compact, t)))
            .ToList();
    }
}
