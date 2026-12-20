using Maki.Core.Metadata;
using Maki.Core.Text;

namespace Maki.Metadata.MangaBaka;

public sealed record MangaBakaShortlistRow(long CanonicalId, string? State, MangaBakaRecommendation? Item, string? Type = null, bool HasAnime = false);

public sealed record TitleSearchOutcome(IReadOnlyList<MetadataSearchResult> Items, string? CorrectedQuery, IReadOnlyList<ResolvedCredit> Credits) {
    public static readonly TitleSearchOutcome Empty = new([], null, []);
}

public class MangaBakaLocalStore(
    MangaBakaDumpOptions options, ILogger<MangaBakaLocalStore> logger, CatalogueIndexCache? catalogue = null,
    CatalogueOptions? catalogueOptions = null) {
    public const int DefaultSearchLimit = 20;
    public const int UnknownOwnedPilotChapters = 3;
    const int MaxInlineIds = 10_000;
    const int MaxCachedRatings = 50_000;
    const string BrowseBaseWhere =
        "state = 'active' AND type != 'novel' AND rating IS NOT NULL AND cover_raw_url IS NOT NULL AND title NOT LIKE 'unknown title%'";

    public static readonly IReadOnlyList<(string Column, string Kind)> DirectRelationKinds = [
        ("relationships_sequel", "sequel"), ("relationships_prequel", "prequel"), ("relationships_spin_off", "spinOff"),
        ("relationships_side_story", "sideStory"), ("relationships_main_story", "mainStory")
    ];

    static readonly (string Column, string Kind)[] RelatedDisplayKinds = [
        ("relationships_sequel", "Sequel"), ("relationships_prequel", "Prequel"), ("relationships_spin_off", "Spin-off"),
        ("relationships_side_story", "Side story"), ("relationships_main_story", "Main story")
    ];

    static readonly Dictionary<string, int> TagWeightOrder = new(OrdIgnoreCase) {
        ["core"] = 0, ["defining"] = 1, ["recurrent"] = 2, ["incidental"] = 3
    };

    readonly IdleStamp _lastOpened = new();
    readonly Dictionary<long, double?> _ratings = [];
    readonly Lock _ratingsLock = new();
    readonly IdleStamp _ratingsUsed = new();
    readonly ConcurrentDictionary<long, (string Stamp, MangaBakaDetail? Detail)> _detailCache = new();
    readonly IdleStamp _detailCacheUsed = new();
    string? _ratingsStamp;
    int _openedSinceDrop;

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;
    internal int DetailCacheCount => _detailCache.Count;

    public void DropScanCache() {
        Volatile.Write(ref _openedSinceDrop, 0);
        DropCache(options.DatabasePath);
    }

    public bool DropScanCacheIfIdle(TimeSpan idleFor) {
        ForgetRatingsIfIdle(idleFor);
        if (Volatile.Read(ref _openedSinceDrop) == 0 || (idleFor > TimeSpan.Zero && _lastOpened.Idle < idleFor)) return false;
        if (Interlocked.CompareExchange(ref _openedSinceDrop, 0, 1) != 1) return false;
        DropCache(options.DatabasePath);
        return true;
    }

    public virtual Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(File.Exists(options.DatabasePath));

    public virtual string DumpStamp() {
        if (Empty(options.DatabasePath)) return "";
        var info = new FileInfo(options.DatabasePath);
        return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "";
    }

    static string IdList(IEnumerable<long> ids) => string.Join(",", ids.Select(id => id.ToString(Inv)));

    static async Task QueryAsync(
        SqliteConnection conn, string sql, Action<SqliteDataReader> onRow, CancellationToken ct,
        Action<SqliteCommand>? bind = null, int timeout = 0) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (timeout > 0) cmd.CommandTimeout = timeout;
        bind?.Invoke(cmd);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) onRow(reader);
    }

    static void AddAllowParams(SqliteCommand cmd, IReadOnlyList<string> allowed, string prefix = "$allow") {
        for (var i = 0; i < allowed.Count; i++) cmd.Parameters.AddWithValue($"{prefix}{i}", allowed[i]);
    }

    static string AllowClause(string col, IReadOnlyList<string> allowed, string prefix = "$allow") =>
        allowed.Count < ContentRating.All.Length ? $"{col} IN ({string.Join(",", allowed.Select((_, i) => $"{prefix}{i}"))})" : "1=1";

    internal record LexicalContext(
        IReadOnlyList<(long Id, int Rank)> Ranks, string? CorrectedQuery, IReadOnlySet<long> ExactTitles,
        IReadOnlyDictionary<long, int> NearTitles);

    internal async Task<LexicalContext> GetLexicalContextAsync(
        string query, string maxContentRating, IReadOnlyCollection<long>? restrictToIds = null,
        int limit = DefaultSearchLimit, CancellationToken ct = default) {
        using var conn = Open();
        var (ids, corrected, _) = await SearchCoreAsync(
            conn, query, maxContentRating, restrictToIds, limit,
            (c, m, a, r, l, t) => RunIdMatchAsync(c, m, a, r, l, t),
            items => items.Select(x => long.TryParse(x.ProviderId, Integer, Inv, out var id) ? id : 0).Where(id => id > 0).ToList(),
            id => id, logRescue: false, ct);
        return new LexicalContext(
            ids.Select((id, i) => (id, i)).ToList(), corrected,
            await GetExactTitleIdsAsync(conn, query, ct),
            await GetNearTitleIdsAsync(conn, query, ct));
    }

    public async Task<TitleSearchOutcome> SearchWithCorrectionAsync(
        string query, string maxContentRating, IReadOnlyCollection<long>? restrictToIds = null,
        int limit = DefaultSearchLimit, CancellationToken ct = default) {
        using var conn = Open();
        var (items, corrected, credits) = await SearchCoreAsync(
            conn, query, maxContentRating, restrictToIds, limit,
            (c, m, a, r, l, t) => RunMatchAsync(c, m, a, r, l, t),
            x => x, x => x.ProviderId, logRescue: true, ct);
        return new TitleSearchOutcome(items, corrected, credits);
    }

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
        string query, string maxContentRating, IReadOnlyCollection<long>? restrictToIds = null,
        int limit = DefaultSearchLimit, CancellationToken ct = default) =>
        (await SearchWithCorrectionAsync(query, maxContentRating, restrictToIds, limit, ct)).Items;

    async Task<(IReadOnlyList<T> Items, string? Corrected, IReadOnlyList<ResolvedCredit> Credits)> SearchCoreAsync<T, TKey>(
        SqliteConnection conn, string query, string maxContentRating, IReadOnlyCollection<long>? restrictToIds, int limit,
        Func<SqliteConnection, string, IReadOnlyList<string>, IReadOnlyCollection<long>?, int, CancellationToken, Task<IReadOnlyList<T>>> runMatch,
        Func<IReadOnlyList<MetadataSearchResult>, IReadOnlyList<T>> fromResults,
        Func<T, TKey> keyOf, bool logRescue, CancellationToken ct) where TKey : notnull {
        var tuning = catalogueOptions ?? CatalogueOptions.Default;
        var parsed = CatalogueQuery.Parse(query);
        CatalogueIndexes? indexes = null;
        var credits = CreditResolution.None;
        if (parsed.HasCredits && catalogue is not null) {
            indexes = await catalogue.GetAsync(ct);
            if (indexes is not null) credits = CreditResolver.Resolve(parsed, indexes.Credits, tuning);
        }
        var restriction = Intersect(restrictToIds, credits.SeriesIds);
        if (credits.Impossible || restriction is { Count: 0 }) return ([], null, credits.Credits);
        var text = Combine(parsed.FreeText, credits.ExtraFreeText);
        var allowed = ContentRating.Allowed(maxContentRating);
        if (text.Length == 0) {
            var works = restriction is null ? [] : fromResults(await ListByIdsAsync(conn, restriction, allowed, limit, ct));
            return (works, null, credits.Credits);
        }
        var match = BuildScriptMatchExpression(text);
        if (match is null) return ([], null, credits.Credits);
        var exact = await runMatch(conn, match, allowed, restriction, limit, ct);
        if (exact.Count == 0) {
            var byParts = await RunPartsMatchAsync(conn, text, allowed, restriction, limit, ct);
            if (byParts.Count > 0) return (fromResults(byParts), null, credits.Credits);
        }
        var fuzzy = tuning.Fuzzy;
        if (catalogue is null || exact.Count >= fuzzy.RescueBelow) return (exact, null, credits.Credits);
        indexes ??= catalogue.GetIfReady();
        if (indexes is null || indexes.Terms.IsEmpty) return (exact, null, credits.Credits);
        if (BuildCompoundMatchExpression(text, indexes.Terms) is { } compounds) {
            var separated = await runMatch(conn, compounds, allowed, restriction, limit, ct);
            var exactKeys = exact.Select(keyOf).ToHashSet();
            if (separated.Any(x => !exactKeys.Contains(keyOf(x))))
                return (exact.Concat(separated).DistinctBy(keyOf).Take(Max(1, limit)).ToList(), null, credits.Credits);
        }
        if (!fuzzy.Enabled || BuildFuzzyMatchExpression(text, indexes.Terms, fuzzy, out var corrected) is not { } rescue)
            return (exact, null, credits.Credits);
        var respelled = await runMatch(conn, rescue, allowed, restriction, limit, ct);
        var seen = exact.Select(keyOf).ToHashSet();
        var merged = new List<T>(exact);
        foreach (var hit in respelled) {
            if (merged.Count >= limit) break;
            if (seen.Add(keyOf(hit))) merged.Add(hit);
        }
        if (merged.Count == exact.Count) return (exact, null, credits.Credits);
        if (logRescue)
            logger.LogDebug("Title search rescued {Count} row(s) by respelling {Query} as {Corrected}",
                merged.Count - exact.Count, text, corrected);
        var showCorrected = logRescue || (exact.Count == 0 && respelled.Count > 0);
        return (merged, showCorrected ? corrected : null, credits.Credits);
    }

    static string Combine(string freeText, string extra) =>
        extra.Length == 0 ? freeText : freeText.Length == 0 ? extra : $"{freeText} {extra}";

    static IReadOnlyCollection<long>? Intersect(IReadOnlyCollection<long>? caller, long[]? fromQuery) {
        if (caller is null) return fromQuery;
        if (fromQuery is null) return caller;
        var allowed = fromQuery.ToHashSet();
        return caller.Where(allowed.Contains).ToList();
    }

    static MetadataSearchResult ReadSearchRow(SqliteDataReader r) => new(
        r.GetInt64(0).ToString(Inv), GetString(r, 1) ?? "", GetString(r, 2), GetInt(r, 3),
        MangaBakaProvider.MapStatus(GetString(r, 4)), GetString(r, 5), ParseCount(GetString(r, 6)));

    async Task<IReadOnlyList<MetadataSearchResult>> ListByIdsAsync(
        SqliteConnection conn, IReadOnlyCollection<long> ids, IReadOnlyList<string> allowed, int limit, CancellationToken ct) {
        var wanted = ids.Take(Min(MaxInlineIds, Max(limit * 5, limit))).ToList();
        if (wanted.Count == 0) return [];
        var byId = new Dictionary<long, MetadataSearchResult>(wanted.Count);
        await QueryAsync(conn,
            $"SELECT s.id, {DisplayTitleSql("s")}, s.cover_raw_url, s.year, s.status, s.description, s.total_chapters FROM series s WHERE s.id IN ({IdList(wanted)}) AND s.type != 'novel' AND {AllowClause("s.content_rating", allowed)}",
            r => byId[r.GetInt64(0)] = ReadSearchRow(r), ct, cmd => AddAllowParams(cmd, allowed));
        return wanted.Select(byId.GetValueOrDefault).OfType<MetadataSearchResult>().Take(limit).ToList();
    }

    async Task<IReadOnlyList<long>> RunIdMatchAsync(
        SqliteConnection conn, string match, IReadOnlyList<string> allowed, IReadOnlyCollection<long>? restrictToIds, int limit, CancellationToken ct) {
        using var cmd = BuildMatchCommand(conn, MangaBakaDumpService.BrowseSource(conn), "s.id", match, allowed, restrictToIds, limit);
        List<long> results = [];
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) results.Add(reader.GetInt64(0));
        return results;
    }

    SqliteCommand BuildMatchCommand(
        SqliteConnection conn, string tableName, string selectColumns, string match, IReadOnlyList<string> allowed,
        IReadOnlyCollection<long>? restrictToIds, int limit) {
        var cmd = conn.CreateCommand();
        var restriction = "1=1";
        if (restrictToIds is { Count: > 0 }) {
            var ids = restrictToIds.Count > MaxInlineIds ? restrictToIds.Take(MaxInlineIds) : restrictToIds;
            if (restrictToIds.Count > MaxInlineIds)
                logger.LogDebug("Credit restriction of {Count} ids truncated to {Cap}", restrictToIds.Count, MaxInlineIds);
            restriction = $"s.id IN ({IdList(ids)})";
        }
        cmd.CommandText = $"""
            SELECT {selectColumns}
            FROM (
                SELECT series_id, MIN(rank) AS best_rank
                FROM {MangaBakaDumpService.SearchTableName}
                WHERE {MangaBakaDumpService.SearchTableName} MATCH $query
                GROUP BY series_id
            ) m
            JOIN {tableName} s ON s.id = m.series_id
            WHERE s.type != 'novel' AND {restriction} AND {AllowClause("s.content_rating", allowed)}
            ORDER BY m.best_rank, s.popularity_global_current IS NULL, s.popularity_global_current
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$query", match);
        cmd.Parameters.AddWithValue("$limit", Max(1, limit));
        AddAllowParams(cmd, allowed);
        return cmd;
    }

    async Task<IReadOnlyList<MetadataSearchResult>> RunMatchAsync(
        SqliteConnection conn, string match, IReadOnlyList<string> allowed, IReadOnlyCollection<long>? restrictToIds, int limit, CancellationToken ct) {
        using var cmd = BuildMatchCommand(conn, "series",
            $"s.id, {DisplayTitleSql("s")}, s.cover_raw_url, s.year, s.status, s.description, s.total_chapters",
            match, allowed, restrictToIds, limit);
        List<MetadataSearchResult> results = [];
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) results.Add(ReadSearchRow(reader));
        return results;
    }

    async Task<IReadOnlyList<MetadataSearchResult>> RunPartsMatchAsync(
        SqliteConnection conn, string text, IReadOnlyList<string> allowed, IReadOnlyCollection<long>? restrictToIds, int limit, CancellationToken ct) {
        var parts = ScriptParts(text);
        if (parts.Count < 2 || !parts.Any(p => IsCjk(p[0]))) return [];
        var expressions = parts.Select((p, i) => PartExpression(p, i == parts.Count - 1)).ToList();
        List<long> ids = [];
        var unions = expressions.Select((_, i) => $"SELECT series_id, {i} AS part FROM {MangaBakaDumpService.SearchTableName} WHERE {MangaBakaDumpService.SearchTableName} MATCH $part{i}");
        await QueryAsync(conn,
            $"SELECT series_id FROM ({string.Join(" UNION ", unions)}) GROUP BY series_id HAVING COUNT(DISTINCT part) = {expressions.Count} LIMIT {MaxInlineIds}",
            r => ids.Add(r.GetInt64(0)), ct, cmd => { for (var i = 0; i < expressions.Count; i++) cmd.Parameters.AddWithValue($"$part{i}", expressions[i]); });
        var restriction = Intersect(restrictToIds, ids.ToArray());
        return restriction is not { Count: > 0 } ? []
            : await RunMatchAsync(conn, string.Join(" OR ", expressions.Select(e => $"({e})")), allowed, restriction, limit, ct);
    }

    static string PartExpression(string part, bool prefix) =>
        string.Join(" OR ", ChineseScript.Variants(part).Select(v => prefix ? $"\"{v}\" *" : $"\"{v}\""));

    internal static List<string> ScriptParts(string text) {
        List<string> parts = [];
        var cur = new StringBuilder();
        bool? cjk = null;
        void Flush() { if (cur.Length > 0) { parts.Add(cur.ToString()); cur.Clear(); } cjk = null; }
        foreach (var c in text) {
            if (!char.IsLetterOrDigit(c) && !char.IsSurrogate(c) &&
                CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)) {
                Flush();
                continue;
            }
            var isCjk = IsCjk(c);
            if (cjk is { } prev && prev != isCjk) Flush();
            cur.Append(c);
            cjk = isCjk;
        }
        Flush();
        return parts;
    }

    static bool IsCjk(char c) =>
        c is >= 'ᄀ' and <= 'ᇿ' or >= '぀' and <= 'ヿ' or >= '㄰' and <= '㆏'
            or >= 'ㇰ' and <= 'ㇿ' or >= '㐀' and <= '鿿' or >= '가' and <= '힯'
            or >= '豈' and <= '﫿' || char.IsSurrogate(c);

    internal async Task<IReadOnlySet<long>> GetExactTitleIdsAsync(string query, CancellationToken ct = default) {
        using var conn = Open();
        return await GetExactTitleIdsAsync(conn, query, ct);
    }

    async Task<IReadOnlySet<long>> GetExactTitleIdsAsync(SqliteConnection conn, string query, CancellationToken ct) {
        HashSet<long> ids = [];
        foreach (var variant in ChineseScript.Variants(query)) ids.UnionWith(await ExactTitleIdsAsync(conn, variant, ct));
        return ids;
    }

    static async Task<HashSet<long>> ExactTitleIdsAsync(SqliteConnection conn, string query, CancellationToken ct) {
        var normalized = CatalogueText.Normalize(query);
        HashSet<long> ids = [];
        if (normalized.Length == 0) return ids;
        var letters = Letters(normalized);
        await QueryAsync(conn,
            $"SELECT series_id, title FROM {MangaBakaDumpService.SearchTableName} WHERE {MangaBakaDumpService.SearchTableName} MATCH $query",
            r => {
                var title = r.GetString(1);
                if (CatalogueText.NormalizedLetterCount(title) is { } count && count != letters) return;
                if (CatalogueText.Normalize(title) == normalized) ids.Add(r.GetInt64(0));
            }, ct, cmd => cmd.Parameters.AddWithValue("$query", $"^\"{query.Replace("\"", "\"\"")}\""));
        return ids;
    }

    static int Letters(string normalized) => normalized.Count(c => c != ' ');

    internal async Task<IReadOnlyDictionary<long, int>> GetNearTitleIdsAsync(string query, CancellationToken ct = default) {
        using var conn = Open();
        return await GetNearTitleIdsAsync(conn, query, ct);
    }

    async Task<IReadOnlyDictionary<long, int>> GetNearTitleIdsAsync(SqliteConnection conn, string query, CancellationToken ct) {
        var normalized = CatalogueText.Normalize(query);
        Dictionary<long, int> matches = [];
        var fuzzy = (catalogueOptions ?? CatalogueOptions.Default).Fuzzy;
        if (!fuzzy.Enabled || catalogue is null || normalized.Length is < 4 or > 256) return matches;
        var indexes = catalogue.GetIfReady();
        if (indexes is null && File.Exists(catalogue.SnapshotPath)) indexes = await catalogue.GetAsync(ct);
        if (indexes is null) return matches;
        var tokens = CatalogueText.Tokenize(query);
        if (tokens.Length > 32) return matches;
        string? expression;
        var anchors = tokens.Distinct().Where(indexes.Terms.Contains).OrderBy(indexes.Terms.DocFrequency).Take(5).ToArray();
        if (tokens.Length > fuzzy.MaxTokens && anchors.Length >= 3) {
            List<string> branches = [];
            for (var a = 0; a < anchors.Length; a++)
                for (var b = a + 1; b < anchors.Length; b++)
                    branches.Add("(" + string.Join(" AND ", anchors.Where((_, i) => i != a && i != b).Select(t => $"\"{t}\"")) + ")");
            expression = string.Join(" OR ", branches);
        } else {
            var spelling = BuildFuzzyMatchExpression(normalized, indexes.Terms, fuzzy with { MaxTokens = 32, MinCorrectionDominance = 0, MaxTermDocFrequency = int.MaxValue }, out _);
            var compounds = BuildCompoundMatchExpression(query, indexes.Terms);
            expression = spelling is null ? compounds : compounds is null ? spelling : $"({spelling}) OR ({compounds})";
        }
        if (expression is null) return matches;
        var budget = normalized.Length < 12 ? 1 : 2;
        var letters = Letters(normalized);
        var scratch = new int[(normalized.Length + 1) * 3];
        await QueryAsync(conn,
            $"SELECT series_id, title FROM {MangaBakaDumpService.SearchTableName} WHERE {MangaBakaDumpService.SearchTableName} MATCH $query",
            r => {
                var raw = r.GetString(1);
                if (CatalogueText.NormalizedLetterCount(raw) is { } count && Abs(count - letters) > budget) return;
                var distance = CatalogueText.BoundedDistance<char>(CatalogueText.Normalize(raw).AsSpan(), normalized.AsSpan(), budget, scratch);
                if (distance <= budget) {
                    var id = r.GetInt64(0);
                    matches[id] = Min(matches.GetValueOrDefault(id, int.MaxValue), distance);
                }
            }, ct, cmd => cmd.Parameters.AddWithValue("$query", expression));
        return matches;
    }

    public virtual async Task<bool> HasSeriesAsync(long id, CancellationToken ct = default) {
        if (!await IsAvailableAsync(ct)) return false;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM series WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public virtual async Task<long?> GetHighestCreditedIdAsync(CancellationToken ct = default) {
        if (!await IsAvailableAsync(ct)) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id FROM series
            WHERE state = 'active' AND type != 'novel'
              AND (COALESCE(authors, '[]') != '[]' OR COALESCE(artists, '[]') != '[]' OR COALESCE(publishers, '[]') != '[]')
            ORDER BY id DESC LIMIT 1
            """;
        return await cmd.ExecuteScalarAsync(ct) is long id ? id : null;
    }

    public virtual async Task<HashSet<long>> GetHiddenIdsAsync(IReadOnlyCollection<long> ids, IReadOnlyList<CatalogueTerm> terms, CancellationToken ct = default) {
        HashSet<long> hidden = [];
        if (ids.Count == 0 || terms.Count == 0 || !await IsAvailableAsync(ct)) return hidden;
        using var conn = Open();
        await QueryAsync(conn, $"SELECT id, genres, tags_v2 FROM series WHERE id IN ({IdList(ids.Distinct().Take(MaxInlineIds))})", r => {
            var genres = ParseStringArray(GetString(r, 1));
            var tags = SeriesEmbeddingIndexer.ParseTags(GetString(r, 2));
            if (terms.Any(t => MatchesByName(t, genres, tags))) hidden.Add(r.GetInt64(0));
        }, ct);
        return hidden;
    }

    internal static bool MatchesByName(CatalogueTerm term, IReadOnlyList<string> genres, List<SeriesEmbeddingIndexer.ParsedTag> tags) {
        if (term.Kind == CatalogueRules.Genre) return genres.Contains(term.Name, OrdIgnoreCase);
        var minClass = VectorIndex.MinClassOf(term);
        return tags.Any(t => t.Class >= minClass && (EqI(t.Name, term.Name) || (term.Subtags && t.NamePath.Split(" > ").Contains(term.Name, OrdIgnoreCase))));
    }

    public virtual async Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) {
        if (!long.TryParse(providerId, out var id)) return null;
        using var conn = Open();
        for (var hop = 0; hop < 5; hop++) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, state, merged_with, title, native_title, description, year, status,
                       final_volume, total_chapters, authors, artists, genres, tags, cover_raw_url,
                       source_anilist_id, source_my_anime_list_id, source_manga_updates_id, has_anime,
                       anime, anime_start, anime_end, source_kitsu_id, tags_v2, titles, type, content_rating, publishers
                FROM series WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            if (GetString(reader, 1) == "merged" && long.TryParse(GetString(reader, 2), out var canonical)) {
                logger.LogInformation("MangaBaka series {Id} merged into {Canonical}; following", id, canonical);
                id = canonical;
                continue;
            }
            return GetString(reader, 25) == "novel" ? null : Map(reader);
        }
        return null;
    }

    static SeriesMetadata Map(SqliteDataReader r) {
        var id = r.GetInt64(0);
        var authors = ParseStringArray(GetString(r, 10));
        var artists = ParseStringArray(GetString(r, 11));
        var titles = ParsePrimaryTitles(GetString(r, 24));
        var publishers = ParsePublishers(GetString(r, 27));
        return new SeriesMetadata {
            ProviderId = id.ToString(Inv), Title = titles.EnglishTitle ?? GetString(r, 3) ?? "",
            OriginalTitle = titles.NativeTitle ?? GetString(r, 4), AltTitles = titles.OtherTitles,
            Description = GetString(r, 5), CoverUrl = GetString(r, 14), Year = GetInt(r, 6),
            Status = MangaBakaProvider.MapStatus(GetString(r, 7)), Type = SeriesTypes.Normalize(GetString(r, 25)),
            Genres = ParseStringArray(GetString(r, 12)),
            Tags = WithoutSpoilerTags(ParseStringArray(GetString(r, 13)), GetString(r, 23)),
            AuthorStory = authors.Count > 0 ? string.Join(", ", authors) : null,
            AuthorArt = artists.Count > 0 ? string.Join(", ", artists) : null,
            Publisher = publishers.Count > 0 ? string.Join(", ", publishers) : null,
            TotalChapters = ParseCount(GetString(r, 9)), TotalVolumes = ParseCount(GetString(r, 8)),
            WebUrl = $"https://mangabaka.org/{id}", MangaBakaId = (int)id,
            AniListId = GetInt(r, 15), MalId = GetInt(r, 16), MangaUpdatesId = GetString(r, 17),
            HasAnime = GetInt(r, 18) == 1, AnimeName = GetString(r, 19), AnimeStart = GetString(r, 20),
            AnimeEnd = GetString(r, 21), KitsuId = GetInt(r, 22), ContentRating = GetString(r, 26)
        };
    }

    public virtual async Task<IReadOnlySet<long>> GetOwnedEditionIdsAsync(IReadOnlyCollection<long> owned, IReadOnlyCollection<long> candidates, CancellationToken ct = default) {
        HashSet<long> found = [];
        if (owned.Count == 0 || candidates.Count == 0 || !File.Exists(options.DatabasePath)) return found;
        var rows = new Dictionary<long, (string? Type, string Native, double? Chapters, string? RawRels)>();
        using var conn = Open();
        await QueryAsync(conn,
            $"SELECT id, type, native_title, total_chapters, relationships_v2 FROM series WHERE id IN ({IdList(owned.Concat(candidates).Distinct())})",
            r => {
                var chapters = double.TryParse(GetString(r, 3), Float, Inv, out var n) && double.IsFinite(n) ? n : (double?)null;
                rows[r.GetInt64(0)] = (GetString(r, 1), StripWhiteSpace(GetString(r, 2)), chapters, GetString(r, 4));
            }, ct);
        var ownedSet = owned.ToHashSet();
        var ownedKeys = new HashSet<(string Type, string Native)>(OwnedKeyComparer.Instance);
        var parsedAlts = new Dictionary<long, IReadOnlyList<long>>();
        IReadOnlyList<long> AltsOf(long rowId, string? rawRels) =>
            parsedAlts.TryGetValue(rowId, out var c) ? c
            : parsedAlts[rowId] = rawRels is { Length: > 0 } && rawRels.Contains("alternative", OrdinalIgnoreCase)
                ? FranchiseGraph.AlternativeTargets(rawRels) : [];
        var reverseAlts = new Dictionary<long, List<long>>();
        foreach (var other in ownedSet) {
            if (!rows.TryGetValue(other, out var mine) || mine.Native.Length < 2) continue;
            ownedKeys.Add((mine.Type ?? "", mine.Native));
            foreach (var target in AltsOf(other, mine.RawRels)) {
                if (!reverseAlts.TryGetValue(target, out var list)) reverseAlts[target] = list = [];
                list.Add(other);
            }
        }
        if (ownedKeys.Count == 0) return found;
        foreach (var id in candidates) {
            if (ownedSet.Contains(id) || !rows.TryGetValue(id, out var pick) || pick.Native.Length < 2
                || pick.Chapters is not double length || !ownedKeys.Contains((pick.Type ?? "", pick.Native))) continue;
            bool Matches(IReadOnlyList<long> others) => others.Any(other =>
                ownedSet.Contains(other) && rows.TryGetValue(other, out var mine)
                && EqI(pick.Type, mine.Type)
                && EqI(pick.Native, mine.Native)
                && length <= (mine.Chapters ?? UnknownOwnedPilotChapters));
            if (Matches(AltsOf(id, pick.RawRels)) || (reverseAlts.TryGetValue(id, out var linked) && Matches(linked))) found.Add(id);
        }
        return found;
    }

    class OwnedKeyComparer : IEqualityComparer<(string Type, string Native)> {
        public static readonly OwnedKeyComparer Instance = new();
        public bool Equals((string Type, string Native) x, (string Type, string Native) y) =>
            EqI(x.Type, y.Type) && EqI(x.Native, y.Native);
        public int GetHashCode((string Type, string Native) obj) =>
            HashCode.Combine(OrdIgnoreCase.GetHashCode(obj.Type), OrdIgnoreCase.GetHashCode(obj.Native));
    }

    static string StripWhiteSpace(string? value) {
        if (Empty(value)) return "";
        if (!value.Any(char.IsWhiteSpace)) return value;
        Span<char> scratch = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        var len = 0;
        foreach (var c in value) if (!char.IsWhiteSpace(c)) scratch[len++] = c;
        return new string(scratch[..len]);
    }

    public virtual async Task<IReadOnlyList<long>> GetSameWorkIdsAsync(long id, int max = 50, CancellationToken ct = default) {
        if (max <= 0 || !await IsAvailableAsync(ct)) return [];
        using var conn = Open();
        var columns = FranchiseGraph.SameWorkColumns;
        var seen = new HashSet<long> { id };
        List<long> found = [];
        var frontier = new List<long> { id };
        for (var hop = 0; hop < 3 && frontier.Count > 0 && found.Count < max; hop++) {
            List<long> next = [];
            await QueryAsync(conn, $"SELECT relationships_v2, {string.Join(", ", columns)} FROM series WHERE id IN ({IdList(frontier)})", r => {
                var flat = new string?[columns.Count];
                for (var i = 0; i < flat.Length; i++) flat[i] = GetString(r, i + 1);
                foreach (var target in FranchiseGraph.SameWorkTargets(GetString(r, 0), flat))
                    if (seen.Add(target) && found.Count < max) { found.Add(target); next.Add(target); }
            }, ct);
            frontier = next;
        }
        return found;
    }

    public virtual async Task<IReadOnlyDictionary<long, IReadOnlyList<(long Id, string Kind)>>> GetDirectRelationIdsAsync(IReadOnlyCollection<long> seedIds, CancellationToken ct = default) {
        var result = new Dictionary<long, IReadOnlyList<(long Id, string Kind)>>();
        if (seedIds.Count == 0 || !await IsAvailableAsync(ct)) return result;
        using var conn = Open();
        var cols = string.Join(", ", DirectRelationKinds.Select(k => k.Column));
        foreach (var chunk in seedIds.Distinct().Chunk(MaxInlineIds))
            await QueryAsync(conn, $"SELECT id, {cols} FROM series WHERE id IN ({IdList(chunk)})", r => {
                var related = new List<(long Id, string Kind)>();
                HashSet<long> seen = [];
                for (var i = 0; i < DirectRelationKinds.Count; i++)
                    foreach (var id in ParseIdArray(GetString(r, i + 1)))
                        if (seen.Add(id)) related.Add((id, DirectRelationKinds[i].Kind));
                result[r.GetInt64(0)] = related;
            }, ct);
        return result;
    }

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) {
        if (seedIds.Count == 0) return [];
        using var conn = Open();
        var wanted = new Dictionary<long, (string Kind, string RelatedTo, long RelatedToId, string? RelatedToThumb)>();
        await QueryAsync(conn,
            $"SELECT id, {DisplayTitleSql("series")}, cover_x250_x1, {string.Join(", ", RelatedDisplayKinds.Select(k => k.Column))} FROM series WHERE id IN ({IdList(seedIds)})",
            r => {
                var (sourceId, sourceTitle, sourceThumb) = (r.GetInt64(0), GetString(r, 1) ?? "", GetString(r, 2));
                for (var i = 0; i < RelatedDisplayKinds.Length; i++)
                    foreach (var id in ParseIdArray(GetString(r, i + 3)))
                        if (!excludeIds.Contains(id)) wanted.TryAdd(id, (RelatedDisplayKinds[i].Kind, sourceTitle, sourceId, sourceThumb));
            }, ct);
        List<MangaBakaRecommendation> results = [];
        var pending = wanted.Keys.ToList();
        for (var hop = 0; hop < 3 && pending.Count > 0; hop++) {
            List<long> next = [];
            await QueryAsync(conn,
                $"SELECT id, state, merged_with, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters, description, content_rating, type, cover_x250_x1, cover_x250_x2, {ThumbHashSql(conn)} FROM series WHERE id IN ({IdList(pending)})",
                r => {
                    var id = r.GetInt64(0);
                    var rel = wanted[id];
                    if (GetString(r, 1) == "merged" && long.TryParse(GetString(r, 2), out var canonical)) {
                        if (!excludeIds.Contains(canonical) && wanted.TryAdd(canonical, rel)) next.Add(canonical);
                        return;
                    }
                    var rowRating = GetString(r, 10);
                    var ratingAllowed = contentRatings is { Count: > 0 }
                        ? ContentRating.CoversAll(contentRatings) || contentRatings.Contains(rowRating, OrdIgnoreCase)
                        : rowRating != "pornographic";
                    if (GetString(r, 1) != "active" || !ratingAllowed || GetString(r, 11) == "novel") return;
                    results.Add(new MangaBakaRecommendation(
                        id.ToString(Inv), GetString(r, 3) ?? "", GetString(r, 4), GetInt(r, 5), GetString(r, 9),
                        MangaBakaProvider.MapStatus(GetString(r, 6)), r.IsDBNull(7) ? null : r.GetDouble(7),
                        ParseCount(GetString(r, 8)), [], [], false, rel.Kind, rel.RelatedTo,
                        ThumbUrl: GetString(r, 12), ThumbUrlHiDpi: GetString(r, 13), ThumbHash: GetString(r, 14),
                        RelatedToId: rel.RelatedToId.ToString(Inv), RelatedToThumbUrl: rel.RelatedToThumb));
                }, ct);
            pending = next;
        }
        return results.OrderByDescending(r => r.Rating ?? 0).ToList();
    }

    public virtual async Task<IReadOnlyList<string>> GetRelatedTitlesAsync(long id, CancellationToken ct = default) {
        if (!await IsAvailableAsync(ct)) return [];
        using var conn = Open();
        var columns = FranchiseGraph.SameWorkColumns;
        HashSet<long> self = [];
        List<long>? targets = null;
        for (var hop = 0; hop < 5 && targets is null && self.Add(id); hop++) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT state, merged_with, relationships_v2, {string.Join(", ", columns)} FROM series WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return [];
            if (GetString(r, 0) == "merged" && long.TryParse(GetString(r, 1), out var canonical)) { id = canonical; continue; }
            targets = FranchiseGraph.RelatedTargets(GetString(r, 2), Enumerable.Range(3, columns.Count).Select(i => GetString(r, i)).ToList()).ToList();
        }
        if (targets is null) return [];
        var visited = new HashSet<long>(self);
        var pending = targets.Where(visited.Add).ToList();
        List<string> titles = [];
        for (var hop = 0; hop < 3 && pending.Count > 0; hop++) {
            List<long> next = [];
            await QueryAsync(conn,
                $"SELECT state, merged_with, title, native_title, romanized_title, titles FROM series WHERE id IN ({IdList(pending)})",
                r => {
                    if (GetString(r, 0) == "merged") {
                        if (long.TryParse(GetString(r, 1), out var canonical) && visited.Add(canonical)) next.Add(canonical);
                        return;
                    }
                    if (GetString(r, 0) != "active") return;
                    for (var i = 2; i <= 4; i++) if (GetString(r, i) is { } t && !Blank(t)) titles.Add(t);
                    titles.AddRange(ParseAllTitles(GetString(r, 5)));
                }, ct);
            pending = next;
        }
        return titles.Distinct(Ord).ToList();
    }

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, RecommendationFilters? filters = null, CancellationToken ct = default) {
        if (seedIds.Count == 0) return [];
        filters ??= RecommendationFilters.None;
        using var conn = Open();
        var genreWeight = new Dictionary<string, double>(OrdIgnoreCase);
        var tagWeight = new Dictionary<string, double>(OrdIgnoreCase);
        var authors = new HashSet<string>(OrdIgnoreCase);
        var seedRows = 0;
        await QueryAsync(conn, $"SELECT genres, tags, authors FROM series WHERE id IN ({IdList(seedIds)})", r => {
            seedRows++;
            foreach (var g in ParseStringArray(GetString(r, 0))) genreWeight[g] = genreWeight.GetValueOrDefault(g) + 1.0;
            foreach (var t in ParseStringArray(GetString(r, 1))) tagWeight[t] = tagWeight.GetValueOrDefault(t) + 1.0;
            foreach (var a in ParseStringArray(GetString(r, 2)).Where(CreditNames.IsPerson)) authors.Add(a);
        }, ct);
        if (genreWeight.Count == 0 && tagWeight.Count == 0 && authors.Count == 0) return [];
        foreach (var k in genreWeight.Keys.ToList()) genreWeight[k] /= seedRows;
        foreach (var k in tagWeight.Keys.ToList()) tagWeight[k] /= seedRows;
        var exclude = new HashSet<long>(seedIds.Concat(excludeIds));
        var top = new List<(double Score, MangaBakaRecommendation Item)>();
        var floor = double.NegativeInfinity;
        using (var scan = conn.CreateCommand()) {
            scan.CommandText = $"""
                SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters,
                       genres, tags, authors, cover_x250_x1, cover_x250_x2, {ThumbHashSql(conn)}
                FROM series WHERE state = 'active' AND rating IS NOT NULL AND type != 'novel'
                """ + filters.BuildClause(scan, "series");
            using var r = await scan.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) {
                var id = r.GetInt64(0);
                if (exclude.Contains(id)) continue;
                var rowGenres = ParseStringArray(GetString(r, 7));
                var candidateTags = ParseStringArray(GetString(r, 8));
                if (filters.Tags is { Count: > 0 } wantedTags && !wantedTags.All(t => candidateTags.Contains(t, OrdIgnoreCase))) continue;
                if (!filters.MatchesNames(rowGenres, candidateTags)) continue;
                var matchedGenres = rowGenres.Where(genreWeight.ContainsKey).OrderByDescending(g => genreWeight[g]).ToList();
                var matchedTags = candidateTags.Where(tagWeight.ContainsKey).OrderByDescending(t => tagWeight[t]).ToList();
                var authorMatch = ParseStringArray(GetString(r, 9)).Any(authors.Contains);
                if (matchedGenres.Count < 2 && !authorMatch) continue;
                var rating = r.GetDouble(5);
                var score = (2.0 * matchedGenres.Sum(g => genreWeight[g]) + matchedTags.Sum(t => tagWeight[t]) + (authorMatch ? 1.5 : 0)) * (0.5 + rating / 100.0);
                if (score <= floor) continue;
                top.Add((score, new MangaBakaRecommendation(
                    id.ToString(Inv), GetString(r, 1) ?? "", GetString(r, 2), GetInt(r, 3), null,
                    MangaBakaProvider.MapStatus(GetString(r, 4)), rating, ParseCount(GetString(r, 6)),
                    matchedGenres.Take(4).ToList(), matchedTags, authorMatch, null, null,
                    ThumbUrl: GetString(r, 10), ThumbUrlHiDpi: GetString(r, 11), ThumbHash: GetString(r, 12))));
                if (top.Count >= limit * 8) {
                    top = top.OrderByDescending(x => x.Score).Take(limit * 4).ToList();
                    floor = top[^1].Score;
                }
            }
        }
        var winners = top.OrderByDescending(x => x.Score).Take(limit).Select(x => x.Item).ToList();
        if (winners.Count > 0) {
            var descriptions = new Dictionary<string, (string? Description, string? Tags)>();
            await QueryAsync(conn, $"SELECT id, description, tags_v2 FROM series WHERE id IN ({string.Join(",", winners.Select(w => w.ProviderId))})",
                r => descriptions[r.GetInt64(0).ToString(Inv)] = (GetString(r, 1), GetString(r, 2)), ct);
            winners = winners.Select(w => {
                var d = descriptions.GetValueOrDefault(w.ProviderId);
                return w with { Description = d.Description, MatchedTags = WithoutSpoilerTags(w.MatchedTags, d.Tags).Take(4).ToList() };
            }).ToList();
        }
        return winners;
    }

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetByIdsAsync(IReadOnlyList<long> ids, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) {
        if (ids.Count == 0) return [];
        var allowed = contentRatings is { Count: > 0 } && contentRatings.Count < ContentRating.All.Length ? contentRatings : null;
        using var conn = Open();
        var byId = new Dictionary<long, MangaBakaRecommendation>(ids.Count);
        await QueryAsync(conn,
            $"SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters, description, cover_x250_x1, cover_x250_x2, genres, {ThumbHashSql(conn)} FROM series WHERE id IN ({IdList(ids.Take(MaxInlineIds))}) AND {(allowed is null ? "1=1" : AllowClause("content_rating", allowed))}",
            r => {
                var id = r.GetInt64(0);
                byId[id] = new MangaBakaRecommendation(
                    id.ToString(Inv), GetString(r, 1) ?? "", GetString(r, 2), GetInt(r, 3), GetString(r, 7),
                    MangaBakaProvider.MapStatus(GetString(r, 4)), r.IsDBNull(5) ? null : r.GetDouble(5),
                    ParseCount(GetString(r, 6)), ParseStringArray(GetString(r, 10)), [], false, null, null,
                    ThumbUrl: GetString(r, 8), ThumbUrlHiDpi: GetString(r, 9), ThumbHash: GetString(r, 11));
            }, ct, allowed is null ? null : cmd => AddAllowParams(cmd, allowed), timeout: 600);
        return ids.Select(byId.GetValueOrDefault).OfType<MangaBakaRecommendation>().ToList();
    }

    public virtual async Task<IReadOnlyDictionary<long, HopFacts>> GetHopFactsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) {
        var facts = new Dictionary<long, HopFacts>(ids.Count);
        if (ids.Count == 0 || !await IsAvailableAsync(ct)) return facts;
        using var conn = Open();
        await QueryAsync(conn,
            $"SELECT id, {DisplayTitleSql("series")}, native_title, authors, artists, tags_v2, content_rating FROM series WHERE id IN ({IdList(ids.Take(MaxInlineIds))})",
            r => facts[r.GetInt64(0)] = new HopFacts(GetString(r, 1) ?? "", GetString(r, 2), ParseStringArray(GetString(r, 3)),
                ParseStringArray(GetString(r, 4)), ParseHopTags(GetString(r, 5)), GetString(r, 6)), ct, timeout: 600);
        return facts;
    }

    internal static IReadOnlyList<HopTag> ParseHopTags(string? tagsV2Json) =>
        ParseJsonArray(tagsV2Json, el => {
            if (el.Str("name") is not { } name) return null;
            var path = el.Str("name_path");
            var sep = path?.IndexOf(" > ", Ordinal) ?? -1;
            return new HopTag(name, TagMath.ClassOf(el.Str("weight")), el.Bool("is_spoiler"),
                sep > 0 ? path![..sep] : path, el.Int("series_count") ?? int.MaxValue);
        });

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> HydratePicksAsync(
        IReadOnlyList<RankedRecommendationPick> picks, IReadOnlyDictionary<long, ReasonSeed> seeds, CancellationToken ct = default) {
        if (picks.Count == 0 || !await IsAvailableAsync(ct)) return [];
        using var conn = Open();
        return await HydratePicksAsync(conn, picks, seeds, ct);
    }

    internal static async Task<IReadOnlyList<MangaBakaRecommendation>> HydratePicksAsync(
        SqliteConnection conn, IReadOnlyList<RankedRecommendationPick> picks, IReadOnlyDictionary<long, ReasonSeed> seeds, CancellationToken ct = default) {
        if (picks.Count == 0) return [];
        var ids = picks.Select(p => p.SeriesId).Distinct().Take(MaxInlineIds).ToList();
        var rows = new Dictionary<long, (string Title, string? Cover, int? Year, string? Desc, SeriesStatus Status, double? Rating, int? Chapters, string? Thumb, string? ThumbHi, string? TagsV2, string? ThumbHash)>(ids.Count);
        await QueryAsync(conn,
            $"SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, description, status, rating, total_chapters, cover_x250_x1, cover_x250_x2, tags_v2, {ThumbHashSql(conn)} FROM series WHERE id IN ({IdList(ids)})",
            r => rows[r.GetInt64(0)] = (
                GetString(r, 1) ?? "", GetString(r, 2), GetInt(r, 3), GetString(r, 4), MangaBakaProvider.MapStatus(GetString(r, 5)),
                r.IsDBNull(6) ? null : r.GetDouble(6), ParseCount(GetString(r, 7)), GetString(r, 8), GetString(r, 9), GetString(r, 10), GetString(r, 11)),
            ct, timeout: 600);
        ReasonSeed? SeedOf(long? id) => id is { } sid && seeds.TryGetValue(sid, out var s) ? s : null;
        List<ReasonSeed>? SeedsOf(IReadOnlyList<long>? list) {
            if (list is not { Count: > 0 }) return null;
            List<ReasonSeed>? res = null;
            foreach (var id in list) if (seeds.TryGetValue(id, out var s)) (res ??= new(list.Count)).Add(s);
            return res;
        }
        var results = new List<MangaBakaRecommendation>(picks.Count);
        foreach (var p in picks) {
            if (!rows.TryGetValue(p.SeriesId, out var row)) continue;
            var feelSeed = SeedOf(p.BalancedFeelSeedId ?? p.PrimaryFeelSeedId);
            var coReadSeed = p.CoRead ? SeedOf(p.BalancedCoReadSeedId ?? p.PrimaryCoReadSeedId) : null;
            results.Add(new MangaBakaRecommendation(
                p.SeriesId.ToString(Inv), row.Title, row.Cover, row.Year, row.Desc, row.Status, row.Rating ?? p.FallbackRating,
                row.Chapters, p.MatchedGenres, WithoutSpoilerTags(p.CandidateTags, row.TagsV2).Take(4).ToList(), p.AuthorMatch,
                RelationKind: null, RelatedToTitle: null, BecauseOfTitle: feelSeed?.Title, ThumbUrl: row.Thumb, ThumbUrlHiDpi: row.ThumbHi,
                ThumbHash: row.ThumbHash, CoRecommended: p.CoRecommended, CoRead: p.CoRead, TasteMatch: p.TasteMatch,
                FranchiseId: p.FranchiseId, CoReadWithTitle: coReadSeed?.Title, BecauseOfId: feelSeed?.Id,
                CoReadWithId: coReadSeed?.Id, BecauseOfThumbUrl: feelSeed?.ThumbUrl, CoReadWithThumbUrl: coReadSeed?.ThumbUrl,
                FeelSeeds: SeedsOf(p.FeelSeedIds), CoReadSeeds: SeedsOf(p.CoReadSeedIds)) { LaneFloor = p.LaneFloor });
        }
        return results;
    }

    public virtual async Task<IReadOnlyDictionary<long, MangaBakaShortlistRow>> GetShortlistRowsAsync(IReadOnlyCollection<long> ids, IReadOnlyList<string>? contentRatings, CancellationToken ct = default) {
        Dictionary<long, MangaBakaShortlistRow> result = [];
        var wanted = ids.Where(id => id > 0).Distinct().Take(MaxInlineIds).ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct)) return result;
        using var conn = Open();
        var chains = await ResolveChainsAsync(conn, wanted, ct);
        var canonicalIds = chains.Values.Where(r => r.State == "active" && r.Type != "novel").Select(r => r.Canonical).Distinct().ToList();
        var items = canonicalIds.Count == 0 ? [] : (await GetByIdsAsync(canonicalIds, contentRatings ?? ContentRating.All, ct)).ToDictionary(r => long.Parse(r.ProviderId, Inv));
        HashSet<long> withAnime = [];
        if (items.Count > 0)
            await QueryAsync(conn, $"SELECT id FROM series WHERE id IN ({IdList(items.Keys)}) AND (anime_start IS NOT NULL OR anime_end IS NOT NULL)",
                r => withAnime.Add(r.GetInt64(0)), ct);
        foreach (var id in wanted)
            if (!chains.TryGetValue(id, out var row)) result[id] = new MangaBakaShortlistRow(id, null, null);
            else if (row.State != "active" || row.Type == "novel") result[id] = new MangaBakaShortlistRow(row.Canonical, row.State, null);
            else if (items.TryGetValue(row.Canonical, out var item)) result[id] = new MangaBakaShortlistRow(row.Canonical, row.State, item, row.Type, withAnime.Contains(row.Canonical));
        return result;
    }

    public virtual async Task<IReadOnlyDictionary<long, long>> ResolveCanonicalIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) {
        var wanted = ids.Where(id => id > 0).Distinct().ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct)) return new Dictionary<long, long>();
        using var conn = Open();
        return (await ResolveChainsAsync(conn, wanted, ct)).ToDictionary(x => x.Key, x => x.Value.Canonical);
    }

    static async Task<Dictionary<long, (long Canonical, string? State, string? Type)>> ResolveChainsAsync(SqliteConnection conn, IReadOnlyList<long> ids, CancellationToken ct) {
        var rows = new Dictionary<long, (string? State, string? MergedWith, string? Type)>();
        var pending = ids.ToList();
        for (var hop = 0; hop <= 5 && pending.Count > 0; hop++) {
            List<long> next = [];
            foreach (var chunk in pending.Chunk(MaxInlineIds))
                await QueryAsync(conn, $"SELECT id, state, merged_with, type FROM series WHERE id IN ({IdList(chunk)})", r => {
                    var row = (State: GetString(r, 1), MergedWith: GetString(r, 2), Type: GetString(r, 3));
                    rows[r.GetInt64(0)] = row;
                    if (row.State == "merged" && long.TryParse(row.MergedWith, Integer, Inv, out var target) && !rows.ContainsKey(target))
                        next.Add(target);
                }, ct);
            pending = next.Distinct().ToList();
        }
        var result = new Dictionary<long, (long Canonical, string? State, string? Type)>(ids.Count);
        foreach (var id in ids) {
            var cur = id;
            for (var hop = 0; hop <= 5 && rows.TryGetValue(cur, out var row); hop++) {
                if (row.State == "merged" && long.TryParse(row.MergedWith, Integer, Inv, out var target)) { cur = target; continue; }
                result[id] = (cur, row.State, row.Type);
                break;
            }
        }
        return result;
    }

    public virtual async Task<IReadOnlyDictionary<long, double>> GetRatingsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) {
        var ratings = new Dictionary<long, double>(ids.Count);
        if (ids.Count == 0) return ratings;
        _ratingsUsed.Touch();
        var stamp = DumpStamp();
        HashSet<long> missing = [];
        lock (_ratingsLock) {
            if (_ratingsStamp != stamp) { _ratings.Clear(); _ratingsStamp = stamp; }
            foreach (var id in ids)
                if (!_ratings.TryGetValue(id, out var known)) missing.Add(id);
                else if (known is { } score) ratings[id] = score;
        }
        if (missing.Count == 0) return ratings;
        var read = missing.ToDictionary(id => id, _ => (double?)null);
        using (var conn = Open()) {
            var source = BrowseSource(conn);
            foreach (var chunk in missing.Chunk(MaxInlineIds))
                await QueryAsync(conn, $"SELECT id, rating FROM {source} WHERE id IN ({IdList(chunk)}) AND rating IS NOT NULL", r => {
                    var (id, score) = (r.GetInt64(0), r.GetDouble(1));
                    ratings[id] = score;
                    read[id] = score;
                }, ct, timeout: 600);
        }
        lock (_ratingsLock)
            if (_ratingsStamp == stamp) {
                if (_ratings.Count + read.Count > MaxCachedRatings) _ratings.Clear();
                foreach (var (id, score) in read) _ratings[id] = score;
            }
        return ratings;
    }

    void ForgetRatingsIfIdle(TimeSpan idleFor) {
        if (idleFor > TimeSpan.Zero && _ratingsUsed.Idle < idleFor) return;
        lock (_ratingsLock) { _ratings.Clear(); _ratings.TrimExcess(); _ratingsStamp = null; }
    }

    public async Task<int> CountWithinRatingsAsync(IReadOnlyList<long> ids, IReadOnlyList<string> ratings, CancellationToken ct = default) {
        if (ids.Count == 0 || ratings.Count == 0) return 0;
        using var conn = Open();
        var total = 0;
        foreach (var chunk in ids.Chunk(MaxInlineIds)) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM series WHERE id IN ({IdList(chunk)}) AND content_rating IN ({string.Join(",", ratings.Select((_, i) => $"$r{i}"))})";
            cmd.CommandTimeout = 600;
            AddAllowParams(cmd, ratings, "$r");
            total += Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), Inv);
        }
        return total;
    }

    public async Task<IReadOnlyDictionary<long, MangaBakaAnimeCoverage>> GetAnimeCoverageAsync(IReadOnlyList<long> ids, CancellationToken ct = default) {
        var byId = new Dictionary<long, MangaBakaAnimeCoverage>(ids.Count);
        if (ids.Count == 0) return byId;
        using var conn = Open();
        await QueryAsync(conn,
            $"SELECT id, anime_start, anime_end, total_chapters FROM series WHERE id IN ({IdList(ids.Take(MaxInlineIds))}) AND (anime_start IS NOT NULL OR anime_end IS NOT NULL) AND (type IS NULL OR type <> 'novel')",
            r => byId[r.GetInt64(0)] = new MangaBakaAnimeCoverage(GetString(r, 1), GetString(r, 2), ParseCount(GetString(r, 3))), ct);
        return byId;
    }

    public virtual async Task<IReadOnlyDictionary<long, int>> GetPopularityRanksAsync(IReadOnlyList<long> ids, CancellationToken ct = default) {
        Dictionary<long, int> ranks = [];
        if (ids.Count == 0) return ranks;
        using var conn = Open();
        var source = BrowseSource(conn);
        foreach (var chunk in ids.Distinct().Chunk(MaxInlineIds))
            await QueryAsync(conn, $"SELECT id, popularity_global_current FROM {source} WHERE popularity_global_current >= 1 AND id IN ({IdList(chunk)})",
                r => ranks[r.GetInt64(0)] = (int)Min(int.MaxValue, r.GetInt64(1)), ct);
        return ranks;
    }

    public virtual async Task<IReadOnlyDictionary<long, long>> GetAiredAnimeRanksAsync(int maxRank, CancellationToken ct = default) {
        Dictionary<long, long> ranks = [];
        if (maxRank < 1) return ranks;
        using var conn = Open();
        await QueryAsync(conn,
            $"SELECT s.id, b.popularity_global_current FROM {BrowseSource(conn)} b JOIN series s ON s.id = b.id WHERE b.state = 'active' AND b.type != 'novel' AND b.rating IS NOT NULL AND b.cover_raw_url IS NOT NULL AND b.popularity_global_current BETWEEN 1 AND $max AND s.anime_start IS NOT NULL",
            r => ranks[r.GetInt64(0)] = r.GetInt64(1), ct, cmd => cmd.Parameters.AddWithValue("$max", maxRank));
        return ranks;
    }

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetBrowseAsync(
        BrowseFeed feed, int limit, string? genre = null, RecommendationFilters? filters = null,
        CancellationToken ct = default, DateOnly? releasedSince = null) {
        if (feed == BrowseFeed.GenreSpotlight && Blank(genre))
            throw new ArgumentException("GenreSpotlight requires a genre.", nameof(genre));
        filters ??= RecommendationFilters.None;
        var (where, orderBy) = feed switch {
            BrowseFeed.Trending => (BrowseBaseWhere + " AND popularity_global_current < 1000 AND popularity_global_history_1w IS NOT NULL AND popularity_global_history_1mo >= popularity_global_current AND (popularity_global_history_3mo IS NULL OR popularity_global_history_3mo >= popularity_global_current)",
                "CAST(popularity_global_history_1w AS REAL) / popularity_global_current DESC"),
            BrowseFeed.Popular => (BrowseBaseWhere + " AND popularity_global_current IS NOT NULL", "popularity_global_current ASC"),
            BrowseFeed.New => (BrowseBaseWhere + " AND published_start_date IS NOT NULL AND published_start_date <= $today", "published_start_date DESC"),
            BrowseFeed.TopRated => (BrowseBaseWhere + " AND popularity_global_current < 15000", "rating DESC"),
            BrowseFeed.PopularManhwa => (BrowseBaseWhere + " AND type = 'manhwa' AND popularity_type_current IS NOT NULL", "popularity_type_current ASC"),
            BrowseFeed.PopularManhua => (BrowseBaseWhere + " AND type = 'manhua' AND popularity_type_current IS NOT NULL", "popularity_type_current ASC"),
            BrowseFeed.GenreSpotlight => (BrowseBaseWhere + " AND popularity_global_current IS NOT NULL AND genres LIKE $genre", "popularity_global_current ASC"),
            _ => throw new ArgumentOutOfRangeException(nameof(feed), feed, null)
        };
        using var conn = Open();
        var source = BrowseSource(conn);
        var initialTake = Min(limit * 5, limit + 24);
        var ids = await ReadBrowseIdsAsync(conn, source, where, orderBy, feed, genre, filters, releasedSince, initialTake, ct);
        if (ids.Count == 0) return [];
        var results = new List<MangaBakaRecommendation>(limit);
        var seen = new HashSet<string>(OrdIgnoreCase);
        var cards = new Dictionary<long, MangaBakaRecommendation>(ids.Count);
        await HydrateBrowseCardsAsync(conn, ids, feed, cards, ct);
        foreach (var id in ids) {
            if (!cards.TryGetValue(id, out var card) || !seen.Add(card.Title.Trim())) continue;
            results.Add(card);
            if (results.Count >= limit) return results;
        }
        if (ids.Count < initialTake || initialTake >= limit * 5) return results;
        var fullIds = await ReadBrowseIdsAsync(conn, source, where, orderBy, feed, genre, filters, releasedSince, limit * 5, ct);
        results.Clear();
        seen.Clear();
        for (var cursor = 0; results.Count < limit && cursor < fullIds.Count;) {
            var end = Min(fullIds.Count, cursor + Max(32, ((limit - results.Count) * 2) + 16));
            var batch = fullIds.Skip(cursor).Take(end - cursor).Where(id => !cards.ContainsKey(id)).ToList();
            if (batch.Count > 0) await HydrateBrowseCardsAsync(conn, batch, feed, cards, ct);
            for (var i = cursor; i < end && results.Count < limit; i++)
                if (cards.TryGetValue(fullIds[i], out var card) && seen.Add(card.Title.Trim())) results.Add(card);
            cursor = end;
        }
        return results;
    }

    static async Task<List<long>> ReadBrowseIdsAsync(
        SqliteConnection conn, string source, string where, string orderBy, BrowseFeed feed, string? genre,
        RecommendationFilters filters, DateOnly? releasedSince, int take, CancellationToken ct) {
        var ids = new List<long>(take);
        using var cmd = conn.CreateCommand();
        var filterClause = filters.BuildClause(cmd, source);
        if (releasedSince is { } since) {
            filterClause += " AND published_start_date >= $since";
            cmd.Parameters.AddWithValue("$since", since.ToString("yyyy-MM-dd", Inv));
        }
        cmd.CommandText = $"SELECT id FROM {source} WHERE {where}{filterClause} ORDER BY {orderBy}, id LIMIT $take";
        cmd.Parameters.AddWithValue("$take", take);
        if (feed == BrowseFeed.New) cmd.Parameters.AddWithValue("$today", UtcNow.ToString("yyyy-MM-dd", Inv));
        else if (feed == BrowseFeed.GenreSpotlight) cmd.Parameters.AddWithValue("$genre", $"%\"{genre}\"%");
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public virtual async Task<IReadOnlyDictionary<string, IReadOnlyList<MangaBakaRecommendation>>> GetGenreBrowseBatchAsync(
        IReadOnlyList<string> genres, int limit, RecommendationFilters? filters = null, CancellationToken ct = default) {
        var result = new Dictionary<string, IReadOnlyList<MangaBakaRecommendation>>(genres.Count, OrdIgnoreCase);
        if (genres.Count == 0 || limit <= 0) return result;
        if (Empty(options.DatabasePath) || !File.Exists(options.DatabasePath)) {
            foreach (var g in genres) result[g] = await GetBrowseAsync(BrowseFeed.GenreSpotlight, limit, g, filters, ct);
            return result;
        }
        filters ??= RecommendationFilters.None;
        var initialTake = Min(limit * 5, limit + 24);
        var quoted = genres.Select(g => $"\"{g}\"").ToArray();
        var idsByGenre = Enumerable.Range(0, genres.Count).Select(_ => new List<long>(initialTake)).ToArray();
        var active = Enumerable.Range(0, genres.Count).ToList();
        List<long> distinctIds = [];
        HashSet<long> distinctSet = [];
        using var conn = Open();
        var source = BrowseSource(conn);
        using (var cmd = conn.CreateCommand()) {
            cmd.CommandText = $"SELECT id, genres FROM {source} WHERE {BrowseBaseWhere} AND popularity_global_current IS NOT NULL{filters.BuildClause(cmd, source)} ORDER BY popularity_global_current ASC, id";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) {
                var genresJson = GetString(reader, 1);
                if (Empty(genresJson)) continue;
                var id = reader.GetInt64(0);
                var matchedAny = false;
                for (var k = active.Count - 1; k >= 0; k--) {
                    var g = active[k];
                    if (genresJson.Contains(quoted[g], OrdinalIgnoreCase)) {
                        matchedAny = true;
                        idsByGenre[g].Add(id);
                        if (idsByGenre[g].Count >= initialTake) active.RemoveAt(k);
                    }
                }
                if (matchedAny && distinctSet.Add(id)) distinctIds.Add(id);
                if (active.Count == 0) break;
            }
        }
        var cards = new Dictionary<long, MangaBakaRecommendation>(distinctIds.Count);
        foreach (var chunk in distinctIds.Chunk(MaxInlineIds))
            await HydrateBrowseCardsAsync(conn, chunk, BrowseFeed.GenreSpotlight, cards, ct);
        List<string>? shortGenres = null;
        for (var g = 0; g < genres.Count; g++) {
            var ids = idsByGenre[g];
            var list = new List<MangaBakaRecommendation>(limit);
            var seen = new HashSet<string>(OrdIgnoreCase);
            foreach (var id in ids) {
                if (!cards.TryGetValue(id, out var card) || !seen.Add(card.Title.Trim())) continue;
                list.Add(card);
                if (list.Count >= limit) break;
            }
            if (list.Count < limit && ids.Count >= initialTake && initialTake < limit * 5) (shortGenres ??= []).Add(genres[g]);
            else result[genres[g]] = list;
        }
        if (shortGenres is not null)
            foreach (var g in shortGenres) result[g] = await GetBrowseAsync(BrowseFeed.GenreSpotlight, limit, g, filters, ct);
        return result;
    }

    static async Task HydrateBrowseCardsAsync(
        SqliteConnection conn, IReadOnlyCollection<long> ids, BrowseFeed feed, Dictionary<long, MangaBakaRecommendation> cards, CancellationToken ct) {
        if (ids.Count == 0) return;
        await QueryAsync(conn,
            $"SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters, description, cover_x250_x1, cover_x250_x2, popularity_global_current, popularity_global_history_1mo, {ThumbHashSql(conn)} FROM series WHERE id IN ({IdList(ids)})",
            r => {
                var id = r.GetInt64(0);
                cards[id] = new MangaBakaRecommendation(
                    id.ToString(Inv), GetString(r, 1) ?? "", GetString(r, 2), GetInt(r, 3), GetString(r, 7),
                    MangaBakaProvider.MapStatus(GetString(r, 4)), r.IsDBNull(5) ? null : r.GetDouble(5),
                    ParseCount(GetString(r, 6)), [], [], false, null, null,
                    ThumbUrl: GetString(r, 8), ThumbUrlHiDpi: GetString(r, 9), ThumbHash: GetString(r, 12)) {
                    Climb = feed == BrowseFeed.Trending ? ClimbOf(GetInt(r, 10), GetInt(r, 11)) : null
                };
            }, ct);
    }

    internal static int? ClimbOf(int? current, int? monthAgo) =>
        current is { } now && monthAgo is { } then && then > now ? then - now : null;

    public bool ReleaseDetailCacheIfIdle(TimeSpan idleFor) {
        if (_detailCache.IsEmpty || (idleFor > TimeSpan.Zero && _detailCacheUsed.Idle < idleFor)) return false;
        _detailCache.Clear();
        return true;
    }

    public async Task<MangaBakaDetail?> GetDetailAsync(long id, CancellationToken ct = default) {
        _detailCacheUsed.Touch();
        var stamp = DumpStamp();
        if (_detailCache.TryGetValue(id, out var cached) && Eq(cached.Stamp, stamp)) return cached.Detail;
        MangaBakaDetail? detail = null;
        using var conn = Open();
        for (var hop = 0; hop < 5; hop++) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, state, merged_with, title, native_title, romanized_title, description,
                       cover_raw_url, year, type, status, content_rating, rating,
                       source_anilist_rating_normalized, source_my_anime_list_rating_normalized,
                       source_manga_updates_rating_normalized, source_kitsu_rating_normalized,
                       total_chapters, final_volume, authors, artists, publishers, genres, tags_v2,
                       source_anilist_id, source_my_anime_list_id, source_manga_updates_id, has_anime,
                       anime_start, anime_end, titles, source_kitsu_id
                FROM series WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) break;
            if (GetString(r, 1) == "merged" && long.TryParse(GetString(r, 2), out var canonical)) { id = canonical; continue; }
            if (GetString(r, 9) == "novel") break;
            detail = MapDetail(r);
            break;
        }
        if (_detailCache.Count >= 64) _detailCache.Clear();
        _detailCache[id] = (stamp, detail);
        return detail;
    }

    static MangaBakaDetail MapDetail(SqliteDataReader r) {
        var id = r.GetInt64(0);
        List<MangaBakaSourceRating> sourceRatings = [];
        foreach (var (name, ord) in new[] { ("AniList", 13), ("MyAnimeList", 14), ("MangaUpdates", 15), ("Kitsu", 16) })
            if (!r.IsDBNull(ord)) sourceRatings.Add(new MangaBakaSourceRating(name, r.GetDouble(ord)));
        var links = new List<MetadataLink> { new("mangabaka", $"https://mangabaka.org/{id}") };
        var aniListId = GetInt(r, 24);
        var malId = GetInt(r, 25);
        var kitsuId = GetInt(r, 31);
        if (aniListId is int al) links.Add(new("anilist", $"https://anilist.co/manga/{al}"));
        if (malId is int mal) links.Add(new("myanimelist", $"https://myanimelist.net/manga/{mal}"));
        if (kitsuId is int kitsu) links.Add(new("kitsu", $"https://kitsu.app/manga/{kitsu}"));
        if (GetString(r, 26) is { Length: > 0 } mu) links.Add(new("mangaupdates", $"https://www.mangaupdates.com/series/{mu}"));
        var genres = ParseStringArray(GetString(r, 22));
        var titles = ParsePrimaryTitles(GetString(r, 30));
        return new MangaBakaDetail(
            id.ToString(Inv), titles.EnglishTitle ?? GetString(r, 3) ?? "", titles.NativeTitle ?? GetString(r, 4),
            GetString(r, 5), titles.OtherTitles, GetString(r, 6), GetString(r, 7), GetInt(r, 8), GetString(r, 9),
            MangaBakaProvider.MapStatus(GetString(r, 10)), GetString(r, 11), r.IsDBNull(12) ? null : r.GetDouble(12),
            sourceRatings, ParseCount(GetString(r, 17)), ParseCount(GetString(r, 18)), ParseStringArray(GetString(r, 19)),
            ParseStringArray(GetString(r, 20)), ParsePublishers(GetString(r, 21)), genres,
            ParseTags(GetString(r, 23), new HashSet<string>(genres, OrdIgnoreCase)), links,
            malId, aniListId, kitsuId, GetInt(r, 27) == 1, GetString(r, 28) ?? "", GetString(r, 29) ?? "");
    }

    static List<T> ParseJsonArray<T>(string? json, Func<JsonElement, T?> map) where T : class {
        if (Blank(json)) return [];
        try {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            List<T> list = [];
            foreach (var el in doc.RootElement.EnumerateArray())
                if (map(el) is { } item) list.Add(item);
            return list;
        } catch (JsonException) { return []; }
    }

    static IReadOnlyList<string> ParsePublishers(string? json) {
        var raw = ParseJsonArray(json, el => {
            var s = el.ValueKind == JsonValueKind.String ? el.GetString() : el.Str("name");
            return Blank(s) ? null : s.Trim();
        });
        return raw.Distinct(OrdIgnoreCase).ToList();
    }

    internal static IReadOnlyList<string> WithoutSpoilerTags(IReadOnlyList<string> tags, string? tagsV2Json) {
        if (tags.Count == 0 || Blank(tagsV2Json)) return tags;
        var spoilers = ParseJsonArray(tagsV2Json, el => el.Bool("is_spoiler") ? el.Str("name") : null).ToHashSet(OrdIgnoreCase);
        return spoilers.Count == 0 ? tags : [.. tags.Where(t => !spoilers.Contains(t))];
    }

    static IReadOnlyList<MangaBakaTag> ParseTags(string? json, HashSet<string> genres) {
        var tags = ParseJsonArray(json, el => {
            if (el.Str("name") is not { } name) return null;
            var weight = el.Str("weight") ?? "unweighted";
            if (el.Bool("is_genre") || weight == "unweighted" || genres.Contains(name)) return null;
            var desc = el.Str("description");
            return new MangaBakaTag(name, weight, Blank(desc) ? null : desc, el.Bool("is_spoiler"));
        });
        return tags.OrderBy(t => TagWeightOrder.GetValueOrDefault(t.Weight, 9)).ThenBy(t => t.Name, OrdIgnoreCase).ToList();
    }

    static IReadOnlyList<long> ParseIdArray(string? json) {
        if (Blank(json)) return [];
        try { return JsonSerializer.Deserialize<List<long>>(json) ?? []; } catch (JsonException) { return []; }
    }

    public virtual async Task<IReadOnlyDictionary<long, MangaBakaProfileRow>> GetProfileRowsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) {
        var result = new Dictionary<long, MangaBakaProfileRow>(ids.Count);
        if (ids.Count == 0) return result;
        using var conn = Open();
        foreach (var chunk in ids.Distinct().Chunk(MaxInlineIds))
            await QueryAsync(conn, $"SELECT id, {DisplayTitleSql("series")}, genres, tags_v2, authors, artists, type, year FROM series WHERE id IN ({IdList(chunk)})", r => {
                var genres = ParseStringArray(GetString(r, 2));
                var id = r.GetInt64(0);
                result[id] = new MangaBakaProfileRow(id, GetString(r, 1), genres, ParseTags(GetString(r, 3), new HashSet<string>(genres, OrdIgnoreCase)),
                    ParseStringArray(GetString(r, 4)), ParseStringArray(GetString(r, 5)), GetString(r, 6), GetInt(r, 7));
            }, ct, timeout: 600);
        return result;
    }

    public virtual async Task<IReadOnlySet<long>> FilterIdsAsync(IReadOnlyCollection<long> ids, RecommendationFilters filters, CancellationToken ct = default) {
        HashSet<long> passing = [];
        if (ids.Count == 0) return passing;
        using var conn = Open();
        foreach (var chunk in ids.Distinct().Chunk(MaxInlineIds)) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT series.id FROM series WHERE series.id IN ({IdList(chunk)})" + filters.BuildClause(cmd, "series");
            cmd.CommandTimeout = 600;
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) passing.Add(r.GetInt64(0));
        }
        return passing;
    }

    public enum ExternalSource { AniList, MyAnimeList, Kitsu }

    public virtual async Task<IReadOnlyDictionary<long, long>> GetIdsByExternalIdsAsync(ExternalSource source, IReadOnlyCollection<long> externalIds, CancellationToken ct = default) {
        var wanted = externalIds.Where(id => id > 0).Distinct().ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct)) return new Dictionary<long, long>();
        var col = source switch {
            ExternalSource.AniList => "source_anilist_id",
            ExternalSource.MyAnimeList => "source_my_anime_list_id",
            ExternalSource.Kitsu => "source_kitsu_id",
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
        };
        var result = new Dictionary<long, long>(wanted.Count);
        var pending = new List<(long External, long SeriesId)>();
        using var conn = Open();
        var table = BrowseSource(conn);
        foreach (var chunk in wanted.Chunk(500))
            await QueryAsync(conn, $"SELECT {col}, id, state, merged_with, type FROM {table} WHERE {col} IN ({IdList(chunk)})", r => {
                if (r.IsDBNull(0)) return;
                var ext = r.GetFieldType(0) == typeof(string) ? (long.TryParse(GetString(r, 0), Integer, Inv, out var p) ? p : 0) : r.GetInt64(0);
                if (ext <= 0) return;
                RecordExternalRow(ext, r, result, pending);
            }, ct, timeout: 600);
        await FollowMergedAsync(conn, pending, result, 500, ct);
        return result;
    }

    public virtual async Task<IReadOnlyDictionary<string, long>> GetIdsByMangaUpdatesIdsAsync(IReadOnlyCollection<string> slugs, CancellationToken ct = default) {
        var wanted = slugs.Where(s => !Blank(s)).Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct)) return new Dictionary<string, long>();
        var result = new Dictionary<string, long>(wanted.Count);
        var pending = new List<(string External, long SeriesId)>();
        using var conn = Open();
        var table = BrowseSource(conn);
        foreach (var chunk in wanted.Chunk(500))
            await QueryAsync(conn,
                $"SELECT lower(source_manga_updates_id), id, state, merged_with, type FROM {table} WHERE source_manga_updates_id IS NOT NULL AND lower(source_manga_updates_id) IN ({string.Join(",", chunk.Select((_, i) => $"$p{i}"))})",
                r => { if (GetString(r, 0) is { Length: > 0 } ext) RecordExternalRow(ext, r, result, pending); },
                ct, cmd => { for (var i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue($"$p{i}", chunk[i]); }, timeout: 600);
        await FollowMergedAsync(conn, pending, result, 500, ct);
        return result;
    }

    static void RecordExternalRow<TKey>(TKey external, SqliteDataReader r, Dictionary<TKey, long> result, List<(TKey, long)> pending) where TKey : notnull {
        var seriesId = r.GetInt64(1);
        if (GetString(r, 2) == "merged" && long.TryParse(GetString(r, 3), out var canonical)) pending.Add((external, canonical));
        else if (GetString(r, 4) != "novel") result.TryAdd(external, seriesId);
    }

    static async Task FollowMergedAsync<TKey>(
        SqliteConnection conn, List<(TKey External, long SeriesId)> pending, Dictionary<TKey, long> result, int chunkSize, CancellationToken ct) where TKey : notnull {
        for (var hop = 0; hop < 5 && pending.Count > 0; hop++) {
            var next = new List<(TKey External, long SeriesId)>();
            var states = new Dictionary<long, (string? State, string? MergedWith, string? Type)>();
            foreach (var chunk in pending.Select(x => x.SeriesId).Distinct().Chunk(chunkSize))
                await QueryAsync(conn, $"SELECT id, state, merged_with, type FROM series WHERE id IN ({IdList(chunk)})",
                    r => states[r.GetInt64(0)] = (GetString(r, 1), GetString(r, 2), GetString(r, 3)), ct);
            foreach (var (external, seriesId) in pending) {
                if (result.ContainsKey(external) || !states.TryGetValue(seriesId, out var row)) continue;
                if (row.State == "merged" && long.TryParse(row.MergedWith, Integer, Inv, out var canonical)) next.Add((external, canonical));
                else if (row.Type != "novel") result.TryAdd(external, seriesId);
            }
            pending = next;
        }
    }

    SqliteConnection Open() {
        var conn = OpenStamped(options.DatabasePath);
        _lastOpened.Touch();
        Volatile.Write(ref _openedSinceDrop, 1);
        return conn;
    }

    internal static SqliteConnection OpenStamped(string databasePath) {
        var before = TryStampFile(databasePath);
        var conn = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        try { conn.Open(); } catch { conn.Dispose(); throw; }
        StampConnection(conn, databasePath, before);
        return conn;
    }

    internal static async Task<SqliteConnection> OpenStampedAsync(string databasePath, CancellationToken ct) {
        var before = TryStampFile(databasePath);
        var conn = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        try { await conn.OpenAsync(ct); } catch { conn.Dispose(); throw; }
        StampConnection(conn, databasePath, before);
        return conn;
    }

    static void StampConnection(SqliteConnection conn, string databasePath, DumpFileStamp? before) {
        if (before is not null && TryStampFile(databasePath) is { } after && before == after)
            ConnectionStamps.AddOrUpdate(conn, before);
    }

    internal static string? BuildScriptMatchExpression(string query) {
        var expressions = ChineseScript.Variants(query).Select(BuildMatchExpression).OfType<string>().ToList();
        return expressions.Count switch { 0 => null, 1 => expressions[0], _ => string.Join(" OR ", expressions.Select(e => $"({e})")) };
    }

    internal static string? BuildMatchExpression(string query) {
        var tokens = SplitTokens(query);
        return tokens.Count == 0 ? null : string.Join(" ", tokens.Select((t, i) => i == tokens.Count - 1 ? $"\"{t}\" *" : $"\"{t}\""));
    }

    internal static string? BuildCompoundMatchExpression(string query, FuzzyTermIndex terms) {
        var tokens = SplitTokens(query);
        var groups = new List<string>(tokens.Count);
        var expanded = false;
        for (var i = 0; i < tokens.Count; i++) {
            var suffix = i == tokens.Count - 1 ? " *" : "";
            var branches = new List<string> { $"\"{tokens[i]}\"{suffix}" };
            var token = CatalogueText.Normalize(tokens[i]);
            if (token.Length is >= 4 and <= 40 && token.All(char.IsAsciiLetter))
                for (var split = 2; split <= token.Length - 2; split++) {
                    var (left, right) = (token[..split], token[split..]);
                    if (terms.Contains(left) && terms.Contains(right)) { branches.Add($"\"{left} {right}\"{suffix}"); expanded = true; }
                }
            groups.Add($"({string.Join(" OR ", branches)})");
        }
        return expanded ? string.Join(" AND ", groups) : null;
    }

    internal static string? BuildFuzzyMatchExpression(string query, FuzzyTermIndex terms, FuzzyOptions options, out string? correctedQuery) {
        correctedQuery = null;
        var tokens = SplitTokens(query);
        if (tokens.Count == 0 || tokens.Count > options.MaxTokens) return null;
        var groups = new List<string>(tokens.Count);
        var corrected = new List<string>(tokens.Count);
        var expandedAny = false;
        for (var i = 0; i < tokens.Count; i++) {
            var token = tokens[i];
            var branches = new List<string> { $"\"{token}\"" };
            if (i == tokens.Count - 1) branches.Add($"\"{token}\" *");
            var expansions = terms.Expand(token, options);
            foreach (var e in expansions) branches.Add($"\"{e.Term}\"");
            if (expansions.Count > 0) expandedAny = true;
            var confident = expansions.Count > 0 && terms.DocFrequency(token) == 0 && expansions.Count(e => e.Distance == expansions[0].Distance) == 1;
            corrected.Add(confident ? expansions[0].Term : token);
            groups.Add($"({string.Join(" OR ", branches)})");
        }
        if (!expandedAny) return null;
        var respelled = string.Join(" ", corrected);
        correctedQuery = string.Equals(respelled, string.Join(" ", tokens), Ordinal) ? null : respelled;
        return string.Join(" AND ", groups);
    }

    static List<string> SplitTokens(string query) =>
        query.Split(' ', '\t', '\r', '\n').Select(t => t.Replace("\"", "").Trim()).Where(t => t.Length > 0).ToList();

    static (string? EnglishTitle, string? NativeTitle, IReadOnlyList<LocalizedTitle> OtherTitles) ParsePrimaryTitles(string? json) {
        if (Blank(json)) return (null, null, []);
        try {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return (null, null, []);
            var entries = new List<(string Title, string? Language, bool IsPrimary, bool IsNative)>();
            foreach (var entry in doc.RootElement.EnumerateArray()) {
                var title = entry.Str("title");
                if (Blank(title)) continue;
                var lang = entry.Str("language")?.Trim().ToLowerInvariant();
                entries.Add((title, Empty(lang) ? null : lang, entry.Bool("is_primary"),
                    entry.ArrItems("traits").Any(t => string.Equals(t.GetString(), "native", OrdinalIgnoreCase))));
            }
            var english = entries.FirstOrDefault(e => e.IsPrimary && e.Language == "en").Title;
            var natives = entries.Where(e => e.IsPrimary && e.IsNative).ToList();
            var native = natives.FirstOrDefault(e => !(e.Language?.EndsWith("-latn", OrdinalIgnoreCase) == true)).Title ?? natives.FirstOrDefault().Title;
            List<LocalizedTitle> others = [];
            var seen = new HashSet<(string, string?)>();
            foreach (var entry in entries.Where(e => e.IsPrimary).Concat(entries.Where(e => !e.IsPrimary)))
                if (entry.Title != english && entry.Title != native && seen.Add((entry.Title, entry.Language)))
                    others.Add(new LocalizedTitle(entry.Title, entry.Language));
            return (english, native, others);
        } catch (JsonException) { return (null, null, []); }
    }

    static IEnumerable<string> ParseAllTitles(string? json) =>
        ParseJsonArray(json, e => e.Str("title") is { } t && !Blank(t) ? t : null);

    static IReadOnlyList<string> ParseStringArray(string? json) {
        if (Blank(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; } catch (JsonException) { return []; }
    }

    static int? ParseCount(string? value) =>
        Blank(value) ? null
        : int.TryParse(value, Integer, Inv, out var whole) ? whole
        : double.TryParse(value, Float, Inv, out var frac) ? (int)frac : null;

    record DumpFileStamp(string Path, long Ticks, long Length);
    static readonly ConditionalWeakTable<SqliteConnection, DumpFileStamp> ConnectionStamps = new();
    static readonly ConcurrentDictionary<string, (long Ticks, long Length, bool HasColumn)> ThumbHashColumnCache = new(Ord);
    static readonly ConcurrentDictionary<string, (long Ticks, long Length, string Table)> BrowseSourceCache = new(Ord);

    static T CachedForStamp<T>(SqliteConnection conn, ConcurrentDictionary<string, (long Ticks, long Length, T Val)> cache, Func<SqliteConnection, T> compute) {
        if (!ConnectionStamps.TryGetValue(conn, out var stamp)) return compute(conn);
        if (cache.TryGetValue(stamp.Path, out var cached) && cached.Ticks == stamp.Ticks && cached.Length == stamp.Length) return cached.Val;
        var val = compute(conn);
        if (cache.Count > 32) cache.Clear();
        cache[stamp.Path] = (stamp.Ticks, stamp.Length, val);
        return val;
    }

    internal static string BrowseSource(SqliteConnection conn) =>
        CachedForStamp(conn, BrowseSourceCache, static c => MangaBakaDumpService.BrowseSource(c));

    internal static string ThumbHashSql(SqliteConnection conn) =>
        CachedForStamp(conn, ThumbHashColumnCache, ProbeThumbHashColumn) ? "cover_raw_thumbhash" : "NULL AS cover_raw_thumbhash";

    static DumpFileStamp? TryStampFile(string? path) {
        if (Empty(path) || EqI(path, ":memory:")) return null;
        var info = new FileInfo(path);
        return info.Exists ? new DumpFileStamp(path, info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }

    static bool ProbeThumbHashColumn(SqliteConnection conn) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM series LIMIT 0";
        using var reader = cmd.ExecuteReader();
        for (var i = 0; i < reader.FieldCount; i++)
            if (string.Equals(reader.GetName(i), "cover_raw_thumbhash", OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static string DisplayTitleSql(string alias) => $"""
        COALESCE(
            (SELECT json_extract(je.value, '$.title')
             FROM json_each({alias}.titles) je
             WHERE json_extract(je.value, '$.is_primary') = 1
               AND LOWER(json_extract(je.value, '$.language')) = 'en'
             LIMIT 1),
            {alias}.title)
        """;

    static string? GetString(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static int? GetInt(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
}
