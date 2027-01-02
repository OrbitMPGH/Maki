using Maki.Core;
using Maki.Core.Io;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Metadata;
using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Maki.Core.Text;

namespace Maki.Metadata.MangaBaka;

/// <summary>
/// One shortlist entry's dump answer: the canonical work its stored id resolves to, that row's
/// <c>state</c> (null when the chain ends on no row), and its card when the row is active, not a
/// novel and within the caller's ceiling. <see cref="Type"/> and <see cref="HasAnime"/> describe the
/// canonical row and are only set with the card.
/// </summary>
public sealed record MangaBakaShortlistRow(
    long CanonicalId, string? State, MangaBakaRecommendation? Item, string? Type = null, bool HasAnime = false);

/// <summary>What a title search found, and the spelling it had to fall back on to find it.</summary>
/// <param name="CorrectedQuery">
/// Non-null only when the query as typed found next to nothing and a respelling did better. The UI
/// shows it as "showing results for ..."; null means these are results for exactly what was asked.
/// </param>
/// <param name="Credits">The <c>author:</c>/<c>studio:</c> terms this query resolved to, for display as chips.</param>
public sealed record TitleSearchOutcome(
    IReadOnlyList<MetadataSearchResult> Items,
    string? CorrectedQuery,
    IReadOnlyList<ResolvedCredit> Credits)
{
    public static readonly TitleSearchOutcome Empty = new([], null, []);
}

/// <summary>
/// Read-only queries against the local MangaBaka dump maintained by
/// <see cref="MangaBakaDumpService"/>. Search goes through the FTS5 index built at
/// install time (title, native/romanized titles, and every alternative title).
/// </summary>
/// <param name="catalogue">
/// Optional, and the reason typo tolerance reaches every caller at once. The Discover lexical
/// channel, the Discover title fallback, the add-series search and the command palette all funnel
/// through <see cref="SearchWithCorrectionAsync"/>, so the rescue lives here and nowhere else.
/// Null, as in the tests and the eval harness, simply means exact matching.
/// </param>
public class MangaBakaLocalStore(
    MangaBakaDumpOptions options,
    ILogger<MangaBakaLocalStore> logger,
    CatalogueIndexCache? catalogue = null,
    CatalogueOptions? catalogueOptions = null)
{
    /// <summary>Rows a title search returns when the caller does not ask for a different depth.</summary>
    public const int DefaultSearchLimit = 20;

    private readonly IdleStamp _lastOpened = new();
    private int _openedSinceDrop;

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;

    /// <summary>
    /// Asks the kernel to forget the dump's pages. For a caller that has just finished a batch of
    /// browse scans and knows it will not read the file again soon; see <see cref="PageCache"/> for
    /// why a point query must never do this.
    /// </summary>
    public void DropScanCache()
    {
        Volatile.Write(ref _openedSinceDrop, 0);
        DropCache(options.DatabasePath);
    }

    /// <summary>
    /// Drops the dump's OS page cache once nothing has opened it for <paramref name="idleFor"/>.
    /// Catches pages pulled in by search and lookup sessions once the instance goes quiet without
    /// evicting them mid-session.
    /// </summary>
    public bool DropScanCacheIfIdle(TimeSpan idleFor)
    {
        ForgetRatingsIfIdle(idleFor);
        if (Volatile.Read(ref _openedSinceDrop) == 0 || (idleFor > TimeSpan.Zero && _lastOpened.Idle < idleFor))
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _openedSinceDrop, 0, 1) != 1)
        {
            return false;
        }

        DropCache(options.DatabasePath);
        return true;
    }

    /// <summary>
    /// Backstop on how many ids a credit restriction will inline. Callers holding a
    /// <c>SearchTuning</c> cap earlier and more meaningfully, by popularity; this only stops an
    /// unbounded set from building a statement the dump has to parse.
    /// </summary>
    private const int MaxInlineIds = 10_000;

    /// <summary>False only until the first download installs the dump; the SPA stays gated until then.</summary>
    public virtual Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        Task.FromResult(File.Exists(options.DatabasePath));

    /// <summary>Write ticks and length of the dump file on disk, or empty when absent.</summary>
    public virtual string DumpStamp()
    {
        if (string.IsNullOrEmpty(options.DatabasePath))
        {
            return string.Empty;
        }

        var info = new FileInfo(options.DatabasePath);
        return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : string.Empty;
    }

    /// <summary>
    /// Title search, reporting the spelling it fell back on when the query as typed found next to
    /// nothing.
    ///
    /// <para>
    /// The exact match always runs first and its rows always come first. The rescue only runs when
    /// that pass came back under <see cref="FuzzyOptions.RescueBelow"/>, and its rows are appended
    /// rather than merged by score, so a correction can never displace a spelling that genuinely
    /// matched. Callers upstream read this order as ranks, which carries the same guarantee into
    /// the search fusion.
    /// </para>
    ///
    /// <para>
    /// One accepted deviation: the count deciding whether to rescue is taken after the
    /// content-rating filter. A query whose only exact matches sit above the caller's ceiling will
    /// therefore rescue and show weaker corrected hits instead of nothing. Counting before the
    /// filter would cost a second query on every keystroke, and weak hits are not worse than an
    /// empty page.
    /// </para>
    /// </summary>
    /// <param name="restrictToIds">
    /// Narrow to these series, as a resolved <c>author:</c> or <c>studio:</c> term does. An empty
    /// collection is not "no restriction": it is a credit that resolved to nobody, and the honest
    /// answer is nothing rather than the whole catalogue.
    /// </param>
    internal sealed record LexicalContext(
        IReadOnlyList<(long Id, int Rank)> Ranks,
        string? CorrectedQuery,
        IReadOnlySet<long> ExactTitles,
        IReadOnlyDictionary<long, int> NearTitles,
        bool PartOfTitle);

    /// <param name="exactTitles">The series titled exactly like the query, when the caller has asked for them already.</param>
    internal async Task<LexicalContext> GetLexicalContextAsync(
        string query,
        string maxContentRating,
        IReadOnlyCollection<long>? restrictToIds = null,
        int limit = DefaultSearchLimit,
        IReadOnlySet<long>? exactTitles = null,
        CancellationToken ct = default)
    {
        using var conn = Open();
        var (ranks, corrected) = await SearchLexicalIdsAsync(conn, query, maxContentRating, restrictToIds, limit, ct);
        exactTitles ??= await GetExactTitleIdsAsync(conn, query, ct);
        var nearTitles = await GetNearTitleIdsAsync(conn, query, ct);
        return new LexicalContext(ranks, corrected, exactTitles, nearTitles, await IsPartOfTitleAsync(conn, query, ct));
    }

    /// <summary>
    /// Whether some title holds the whole query as one unbroken phrase, its last word possibly unfinished:
    /// "that time I got rein" is a title being typed, not a description.
    /// </summary>
    internal async Task<bool> IsPartOfTitleAsync(string query, CancellationToken ct = default)
    {
        using var conn = Open();
        return await IsPartOfTitleAsync(conn, query, ct);
    }

    private static async Task<bool> IsPartOfTitleAsync(SqliteConnection conn, string query, CancellationToken ct)
    {
        if (CatalogueText.Tokenize(query).Length is 0 or > MaxTitlePhraseWords)
        {
            return false;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT 1 FROM {MangaBakaDumpService.SearchTableName}
            WHERE {MangaBakaDumpService.SearchTableName} MATCH $query LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$query", $"\"{query.Replace("\"", "\"\"")}\" *");
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private const int MaxTitlePhraseWords = 24;

    private async Task<(IReadOnlyList<(long Id, int Rank)> Ranks, string? CorrectedQuery)> SearchLexicalIdsAsync(
        SqliteConnection conn,
        string query,
        string maxContentRating,
        IReadOnlyCollection<long>? restrictToIds,
        int limit,
        CancellationToken ct)
    {
        var tuning = catalogueOptions ?? CatalogueOptions.Default;
        var parsed = CatalogueQuery.Parse(query);
        CatalogueIndexes? indexes = null;
        var credits = CreditResolution.None;
        if (parsed.HasCredits && catalogue is not null)
        {
            indexes = await catalogue.GetAsync(ct);
            if (indexes is not null)
            {
                credits = CreditResolver.Resolve(parsed, indexes.Credits, tuning);
            }
        }

        var restriction = Intersect(restrictToIds, credits.SeriesIds);
        if (credits.Impossible || restriction is { Count: 0 })
        {
            return ([], null);
        }

        var text = Combine(parsed.FreeText, credits.ExtraFreeText);
        var allowed = ContentRating.Allowed(maxContentRating);
        if (text.Length == 0)
        {
            if (restriction is null)
            {
                return ([], null);
            }

            var works = await ListByIdsAsync(conn, restriction, allowed, limit, ct);
            return (SelectRankedIds(works), null);
        }

        var match = BuildScriptMatchExpression(text);
        if (match is null)
        {
            return ([], null);
        }

        var exactIds = await RunIdMatchAsync(conn, match, allowed, restriction, limit, ct);
        var inside = await RunInsideMatchAsync(conn, text, exactIds.Count, allowed, restriction, limit, ct);
        if (inside.Count > 0)
        {
            return (ToRankedPairs(inside.Concat(exactIds).Distinct().Take(Math.Max(1, limit)).ToList()), null);
        }

        if (exactIds.Count == 0)
        {
            var byParts = await RunPartsMatchAsync(conn, text, allowed, restriction, limit, ct);
            if (byParts.Count > 0)
            {
                return (SelectRankedIds(byParts), null);
            }
        }

        var fuzzy = tuning.Fuzzy;
        if (catalogue is null || exactIds.Count >= fuzzy.RescueBelow)
        {
            return (ToRankedPairs(exactIds), null);
        }

        indexes ??= catalogue.GetIfReady();
        if (indexes is null || indexes.Terms.IsEmpty)
        {
            return (ToRankedPairs(exactIds), null);
        }

        var compounds = BuildCompoundMatchExpression(text, indexes.Terms);
        if (compounds is not null)
        {
            var separated = await RunIdMatchAsync(conn, compounds, allowed, restriction, limit, ct);
            if (separated.Any(id => !exactIds.Contains(id)))
            {
                return (ToRankedPairs(exactIds.Concat(separated).Distinct().Take(Math.Max(1, limit)).ToList()), null);
            }
        }

        if (!fuzzy.Enabled)
        {
            return (ToRankedPairs(exactIds), null);
        }

        var rescue = BuildFuzzyMatchExpression(text, indexes.Terms, fuzzy, out var corrected);
        if (rescue is null)
        {
            return (ToRankedPairs(exactIds), null);
        }

        var respelled = await RunIdMatchAsync(conn, rescue, allowed, restriction, limit, ct);
        var seen = exactIds.ToHashSet();
        var merged = new List<long>(exactIds);
        foreach (var id in respelled)
        {
            if (merged.Count >= limit)
            {
                break;
            }

            if (seen.Add(id))
            {
                merged.Add(id);
            }
        }

        return (ToRankedPairs(merged), exactIds.Count == 0 && respelled.Count > 0 ? corrected : null);
    }

    private static IReadOnlyList<(long Id, int Rank)> ToRankedPairs(IReadOnlyList<long> ids)
    {
        var result = new List<(long Id, int Rank)>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            result.Add((ids[i], i));
        }

        return result;
    }

    private static IReadOnlyList<(long Id, int Rank)> SelectRankedIds(IReadOnlyList<MetadataSearchResult> items)
    {
        var result = new List<(long Id, int Rank)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            if (long.TryParse(items[i].ProviderId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                result.Add((id, i));
            }
        }

        return result;
    }

    public async Task<TitleSearchOutcome> SearchWithCorrectionAsync(
        string query,
        string maxContentRating,
        IReadOnlyCollection<long>? restrictToIds = null,
        int limit = DefaultSearchLimit,
        CancellationToken ct = default)
    {
        var tuning = catalogueOptions ?? CatalogueOptions.Default;
        var parsed = CatalogueQuery.Parse(query);

        // Only touch the catalogue indexes when the query actually names somebody. An ordinary
        // title search that already matches never needs them built.
        CatalogueIndexes? indexes = null;
        var credits = CreditResolution.None;
        if (parsed.HasCredits && catalogue is not null)
        {
            indexes = await catalogue.GetAsync(ct);
            if (indexes is not null)
            {
                credits = CreditResolver.Resolve(parsed, indexes.Credits, tuning);
            }
        }

        var restriction = Intersect(restrictToIds, credits.SeriesIds);
        if (credits.Impossible || restriction is { Count: 0 })
        {
            return TitleSearchOutcome.Empty with { Credits = credits.Credits };
        }

        // Words an unquoted credit value turned out not to need are still part of the search.
        var text = Combine(parsed.FreeText, credits.ExtraFreeText);
        var allowed = ContentRating.Allowed(maxContentRating);
        using var conn = Open();

        // A bare author:"..." has nothing to match titles on, so the answer is that person's works
        // in popularity order rather than an empty page.
        if (text.Length == 0)
        {
            var works = restriction is null
                ? []
                : await ListByIdsAsync(conn, restriction, allowed, limit, ct);
            return new TitleSearchOutcome(works, null, credits.Credits);
        }

        var match = BuildScriptMatchExpression(text);
        if (match is null)
        {
            return TitleSearchOutcome.Empty with { Credits = credits.Credits };
        }

        var exact = await RunMatchAsync(conn, match, allowed, restriction, limit, ct);
        var inside = await RunInsideMatchAsync(conn, text, exact.Count, allowed, restriction, limit, ct);
        if (inside.Count > 0)
        {
            exact = (await ListByIdsAsync(conn, inside, allowed, limit, ct))
                .Concat(exact).DistinctBy(hit => hit.ProviderId).Take(Math.Max(1, limit)).ToList();
        }

        // The text rank puts "One" behind dozens of longer titles that start with it, past the end of the list.
        if (exact.Count > 0 && Intersect(restriction, [.. await GetExactTitleIdsAsync(conn, text, ct)]) is { Count: > 0 } titled)
        {
            exact = (await ListByIdsAsync(conn, await ByPopularityAsync(conn, titled, ct), allowed, limit, ct))
                .Concat(exact).DistinctBy(hit => hit.ProviderId).Take(Math.Max(1, limit)).ToList();
        }

        if (inside.Count > 0)
        {
            return new TitleSearchOutcome(exact, null, credits.Credits);
        }

        if (exact.Count == 0)
        {
            var byParts = await RunPartsMatchAsync(conn, text, allowed, restriction, limit, ct);
            if (byParts.Count > 0)
            {
                return new TitleSearchOutcome(byParts, null, credits.Credits);
            }
        }

        var fuzzy = tuning.Fuzzy;
        if (catalogue is null || exact.Count >= fuzzy.RescueBelow)
        {
            return new TitleSearchOutcome(exact, null, credits.Credits);
        }

        // Unlike a credit, a rescue only improves an answer this search already has, so it never
        // waits out a cold build (~9 s and ~52 MB after an idle unload). The build starts in the
        // background and a later search gets the rescue.
        indexes ??= catalogue.GetIfReady();
        if (indexes is null || indexes.Terms.IsEmpty)
        {
            return new TitleSearchOutcome(exact, null, credits.Credits);
        }

        // A missing separator is common in copied titles ("Asahichan" / "Asahi-chan").
        // Keep this available for long titles too, which the spelling rescue deliberately skips.
        var compounds = BuildCompoundMatchExpression(text, indexes.Terms);
        if (compounds is not null)
        {
            var separated = await RunMatchAsync(conn, compounds, allowed, restriction, limit, ct);
            var exactIds = exact.Select(hit => hit.ProviderId).ToHashSet(StringComparer.Ordinal);
            if (separated.Any(hit => !exactIds.Contains(hit.ProviderId)))
            {
                return new TitleSearchOutcome(
                    exact.Concat(separated).DistinctBy(hit => hit.ProviderId).Take(Math.Max(1, limit)).ToList(),
                    null, credits.Credits);
            }
        }

        if (!fuzzy.Enabled)
        {
            return new TitleSearchOutcome(exact, null, credits.Credits);
        }

        var rescue = BuildFuzzyMatchExpression(text, indexes.Terms, fuzzy, out var corrected);
        if (rescue is null)
        {
            return new TitleSearchOutcome(exact, null, credits.Credits);
        }

        var respelled = await RunMatchAsync(conn, rescue, allowed, restriction, limit, ct);
        var seen = exact.Select(r => r.ProviderId).ToHashSet(StringComparer.Ordinal);
        var merged = new List<MetadataSearchResult>(exact);
        foreach (var hit in respelled)
        {
            if (merged.Count >= limit)
            {
                break;
            }

            if (seen.Add(hit.ProviderId))
            {
                merged.Add(hit);
            }
        }

        if (merged.Count == exact.Count)
        {
            return new TitleSearchOutcome(exact, null, credits.Credits);
        }

        logger.LogDebug(
            "Title search rescued {Count} row(s) by respelling {Query} as {Corrected}",
            merged.Count - exact.Count, text, corrected);
        return new TitleSearchOutcome(merged, corrected, credits.Credits);
    }

    /// <summary>Joins the query's own free text with anything credit resolution handed back.</summary>
    private static string Combine(string freeText, string extra) =>
        extra.Length == 0 ? freeText : freeText.Length == 0 ? extra : $"{freeText} {extra}";

    /// <summary>
    /// Combines a caller's restriction with the one the query's own credit terms imply. Null on
    /// both sides means no restriction at all; anything else intersects, keeping the caller's order
    /// so a later truncation keeps the head of it.
    /// </summary>
    private static IReadOnlyCollection<long>? Intersect(IReadOnlyCollection<long>? caller, long[]? fromQuery)
    {
        if (caller is null)
        {
            return fromQuery;
        }

        if (fromQuery is null)
        {
            return caller;
        }

        var allowed = fromQuery.ToHashSet();
        return caller.Where(allowed.Contains).ToList();
    }

    /// <summary>
    /// Reads a set of series by id, keeping the order they were given in, which for a credit set is
    /// popularity. Over-fetches because the content-rating ceiling can drop rows anywhere in the
    /// list, so slicing to <paramref name="limit"/> up front would return a short page.
    /// </summary>
    private async Task<IReadOnlyList<MetadataSearchResult>> ListByIdsAsync(
        SqliteConnection conn,
        IReadOnlyCollection<long> ids,
        IReadOnlyList<string> allowed,
        int limit,
        CancellationToken ct)
    {
        var wanted = ids.Take(Math.Min(MaxInlineIds, Math.Max(limit * 5, limit))).ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        using var cmd = conn.CreateCommand();
        var allowedNames = allowed.Select((_, i) => $"$allow{i}").ToList();
        cmd.CommandText = $"""
            SELECT s.id, {DisplayTitleSql("s")}, s.cover_raw_url, s.year, s.status, s.description, s.total_chapters, s.type
            FROM series s
            WHERE s.id IN ({string.Join(",", wanted.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
              AND s.type != 'novel'
              AND {(allowed.Count < ContentRating.All.Length ? $"s.content_rating IN ({string.Join(",", allowedNames)})" : "1=1")}
            """;
        for (var i = 0; i < allowed.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$allow{i}", allowed[i]);
        }

        var byId = new Dictionary<long, MetadataSearchResult>(wanted.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            byId[id] = new MetadataSearchResult(
                id.ToString(CultureInfo.InvariantCulture),
                GetString(reader, 1) ?? string.Empty,
                GetString(reader, 2),
                GetInt(reader, 3),
                MangaBakaProvider.MapStatus(GetString(reader, 4)),
                GetString(reader, 5),
                ParseCount(GetString(reader, 6)),
                SeriesTypes.Normalize(GetString(reader, 7)));
        }

        return wanted
            .Select(id => byId.GetValueOrDefault(id))
            .OfType<MetadataSearchResult>()
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
        string query,
        string maxContentRating,
        IReadOnlyCollection<long>? restrictToIds = null,
        int limit = DefaultSearchLimit,
        CancellationToken ct = default) =>
        (await SearchWithCorrectionAsync(query, maxContentRating, restrictToIds, limit, ct)).Items;

    /// <summary>Runs one FTS5 expression against the title index. Shared by the exact and rescue passes.</summary>
    private async Task<List<long>> RunIdMatchAsync(
        SqliteConnection conn,
        string match,
        IReadOnlyList<string> allowed,
        IReadOnlyCollection<long>? restrictToIds,
        int limit,
        CancellationToken ct)
    {
        var source = MangaBakaDumpService.BrowseSource(conn);
        using var cmd = BuildMatchCommand(conn, source, "s.id", match, allowed, restrictToIds, limit);
        var results = new List<long>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(reader.GetInt64(0));
        }

        return results;
    }

    private SqliteCommand BuildMatchCommand(
        SqliteConnection conn,
        string tableName,
        string selectColumns,
        string match,
        IReadOnlyList<string> allowed,
        IReadOnlyCollection<long>? restrictToIds,
        int limit)
    {
        var cmd = conn.CreateCommand();
        var allowedNames = allowed.Select((_, i) => $"$allow{i}").ToList();

        var restriction = "1=1";
        if (restrictToIds is { Count: > 0 })
        {
            var ids = restrictToIds.Count > MaxInlineIds ? restrictToIds.Take(MaxInlineIds) : restrictToIds;
            if (restrictToIds.Count > MaxInlineIds)
            {
                logger.LogDebug(
                    "Credit restriction of {Count} ids truncated to {Cap}", restrictToIds.Count, MaxInlineIds);
            }

            restriction = $"s.id IN ({string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})";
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
            WHERE s.type != 'novel'
              AND {restriction}
              AND {(allowed.Count < ContentRating.All.Length ? $"s.content_rating IN ({string.Join(",", allowedNames)})" : "1=1")}
            ORDER BY m.best_rank, s.popularity_global_current IS NULL, s.popularity_global_current
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$query", match);
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        for (var i = 0; i < allowed.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$allow{i}", allowed[i]);
        }

        return cmd;
    }

    private async Task<IReadOnlyList<MetadataSearchResult>> RunMatchAsync(
        SqliteConnection conn,
        string match,
        IReadOnlyList<string> allowed,
        IReadOnlyCollection<long>? restrictToIds,
        int limit,
        CancellationToken ct)
    {
        using var cmd = BuildMatchCommand(
            conn,
            "series",
            $"s.id, {DisplayTitleSql("s")}, s.cover_raw_url, s.year, s.status, s.description, s.total_chapters, s.type",
            match, allowed, restrictToIds, limit);

        var results = new List<MetadataSearchResult>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new MetadataSearchResult(
                reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
                GetString(reader, 1) ?? string.Empty,
                GetString(reader, 2),
                GetInt(reader, 3),
                MangaBakaProvider.MapStatus(GetString(reader, 4)),
                GetString(reader, 5),
                ParseCount(GetString(reader, 6)),
                SeriesTypes.Normalize(GetString(reader, 7))));
        }

        return results;
    }

    /// <summary>
    /// The index keeps a run of CJK and Latin letters as one word, so "死亡进化BIOMEGA" matches no
    /// title even though the series is indexed as both 死亡进化 and Biomega. For a query with CJK text
    /// that found nothing, this splits it at script changes and punctuation and takes the series
    /// where every part matches one of its titles, not necessarily the same one.
    /// </summary>
    private async Task<IReadOnlyList<MetadataSearchResult>> RunPartsMatchAsync(
        SqliteConnection conn,
        string text,
        IReadOnlyList<string> allowed,
        IReadOnlyCollection<long>? restrictToIds,
        int limit,
        CancellationToken ct)
    {
        var parts = ScriptParts(text);
        if (parts.Count < 2 || !parts.Any(p => IsCjk(p[0])))
        {
            return [];
        }

        var expressions = parts.Select((p, i) => PartExpression(p, prefix: i == parts.Count - 1)).ToList();
        var ids = new List<long>();
        using (var cmd = conn.CreateCommand())
        {
            var unions = expressions.Select((_, i) =>
                $"SELECT series_id, {i} AS part FROM {MangaBakaDumpService.SearchTableName} " +
                $"WHERE {MangaBakaDumpService.SearchTableName} MATCH $part{i}");
            cmd.CommandText = $"""
                SELECT series_id FROM ({string.Join(" UNION ", unions)})
                GROUP BY series_id
                HAVING COUNT(DISTINCT part) = {expressions.Count}
                LIMIT {MaxInlineIds}
                """;
            for (var i = 0; i < expressions.Count; i++)
            {
                cmd.Parameters.AddWithValue($"$part{i}", expressions[i]);
            }

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        var restriction = Intersect(restrictToIds, ids.ToArray());
        if (restriction is not { Count: > 0 })
        {
            return [];
        }

        var any = string.Join(" OR ", expressions.Select(e => $"({e})"));
        return await RunMatchAsync(conn, any, allowed, restriction, limit, ct);
    }

    /// <summary>
    /// The index keeps a run of CJK text as one word, so "巨人" finds the titles that start with it and not
    /// "進撃の巨人". For a query of only such text this reads the titles themselves, most popular series first.
    /// It costs a pass over every title, so it runs only when the word index left room in the list, or for a
    /// few characters, where the titles that start with them are rarely the ones meant.
    /// </summary>
    private async Task<IReadOnlyList<long>> RunInsideMatchAsync(
        SqliteConnection conn,
        string text,
        int found,
        IReadOnlyList<string> allowed,
        IReadOnlyCollection<long>? restrictToIds,
        int limit,
        CancellationToken ct)
    {
        const int shortText = 4;
        if (ScriptParts(text) is not [{ Length: >= 2 } part] || !part.All(IsCjk) || (found >= limit && part.Length > shortText))
        {
            return [];
        }

        using var cmd = conn.CreateCommand();
        var variants = ChineseScript.Variants(part).ToList();
        var restriction = restrictToIds is null
            ? "1=1"
            : $"s.id IN ({string.Join(",", restrictToIds.Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})";
        cmd.CommandText = $"""
            SELECT s.id
            FROM (
                SELECT DISTINCT series_id
                FROM {MangaBakaDumpService.SearchTableName}
                WHERE {string.Join(" OR ", variants.Select((_, i) => $"instr(title, $part{i}) > 0"))}
            ) m
            JOIN {MangaBakaDumpService.BrowseSource(conn)} s ON s.id = m.series_id
            WHERE s.type != 'novel'
              AND {restriction}
              AND s.content_rating IN ({string.Join(",", allowed.Select((_, i) => $"$allow{i}"))})
            ORDER BY s.popularity_global_current IS NULL, s.popularity_global_current
            LIMIT $limit
            """;
        for (var i = 0; i < variants.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$part{i}", variants[i]);
        }

        for (var i = 0; i < allowed.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$allow{i}", allowed[i]);
        }

        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        var ids = new List<long>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    /// <summary>One part of <see cref="RunPartsMatchAsync"/>, in either Chinese script.</summary>
    private static string PartExpression(string part, bool prefix) =>
        string.Join(" OR ", ChineseScript.Variants(part).Select(v => prefix ? $"\"{v}\" *" : $"\"{v}\""));

    /// <summary>Query words split at punctuation and wherever CJK text meets other letters or digits.</summary>
    internal static List<string> ScriptParts(string text)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        bool? cjk = null;
        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c) && !char.IsSurrogate(c) &&
                CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark))
            {
                Flush();
                continue;
            }

            var isCjk = IsCjk(c);
            if (cjk is { } previous && previous != isCjk)
            {
                Flush();
            }

            current.Append(c);
            cjk = isCjk;
        }

        Flush();
        return parts;

        void Flush()
        {
            if (current.Length > 0)
            {
                parts.Add(current.ToString());
                current.Clear();
            }

            cjk = null;
        }
    }

    private static bool IsCjk(char c) =>
        c is >= 'ᄀ' and <= 'ᇿ' or >= '぀' and <= 'ヿ' or >= '㄰' and <= '㆏'
            or >= 'ㇰ' and <= 'ㇿ' or >= '㐀' and <= '鿿' or >= '가' and <= '힯'
            or >= '豈' and <= '﫿'
        || char.IsSurrogate(c);

    /// <summary>
    /// Full-title equality across every indexed variant. The caller must apply its visibility
    /// filters to these candidate ids before returning them. Independent of lexical result limits.
    /// </summary>
    internal async Task<IReadOnlySet<long>> GetExactTitleIdsAsync(string query, CancellationToken ct = default)
    {
        using var conn = Open();
        return await GetExactTitleIdsAsync(conn, query, ct);
    }

    private static async Task<List<long>> ByPopularityAsync(SqliteConnection conn, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id FROM series
            WHERE id IN ({string.Join(",", ids.Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})
            ORDER BY popularity_global_current IS NULL, popularity_global_current
            """;
        var ordered = new List<long>(ids.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ordered.Add(reader.GetInt64(0));
        }

        return ordered;
    }

    private async Task<IReadOnlySet<long>> GetExactTitleIdsAsync(
        SqliteConnection conn, string query, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var variant in ChineseScript.Variants(query))
        {
            ids.UnionWith(await ExactTitleIdsAsync(conn, variant, ct));
        }

        return ids;
    }

    private static async Task<HashSet<long>> ExactTitleIdsAsync(
        SqliteConnection conn, string query, CancellationToken ct)
    {
        var normalized = CatalogueText.Normalize(query);
        var ids = new HashSet<long>();
        if (normalized.Length == 0)
        {
            return ids;
        }

        var letters = Letters(normalized);
        using var cmd = conn.CreateCommand();
        // FTS narrows the candidates without scanning the catalogue, anchored to the start of the
        // title because an equal title starts with the phrase; a common word otherwise pulls in
        // every title containing it. Equality then rejects subtitles and longer titles.
        cmd.CommandText = $"""
            SELECT series_id, title FROM {MangaBakaDumpService.SearchTableName}
            WHERE {MangaBakaDumpService.SearchTableName} MATCH $query
            """;
        // Let unicode61 tokenize the original text. Our normalization also folds Japanese
        // voicing marks, which FTS preserves, so feeding that folded text back would miss names.
        cmd.Parameters.AddWithValue("$query", $"^\"{query.Replace("\"", "\"\"")}\"");
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var title = reader.GetString(1);
            if (CatalogueText.NormalizedLetterCount(title) is { } count && count != letters)
            {
                continue;
            }

            if (CatalogueText.Normalize(title) == normalized)
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        return ids;
    }

    private const int MaxTitleStarts = 1000;

    /// <summary>Series with a title that starts with this text as whole words.</summary>
    internal async Task<IReadOnlyCollection<long>> GetTitleStartIdsAsync(string text, CancellationToken ct = default)
    {
        var ids = new HashSet<long>();
        if (CatalogueText.Tokenize(text).Length == 0)
        {
            return ids;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT DISTINCT series_id FROM {MangaBakaDumpService.SearchTableName}
            WHERE {MangaBakaDumpService.SearchTableName} MATCH $query LIMIT {MaxTitleStarts}
            """;
        cmd.Parameters.AddWithValue("$query", $"^\"{text.Replace("\"", "\"\"")}\"");
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    /// <summary>The main, romanised and English titles of these series.</summary>
    internal async Task<IReadOnlyList<(long Id, string Title)>> GetTitlesAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var titles = new List<(long Id, string Title)>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, romanized_title FROM series WHERE id IN (SELECT value FROM json_each($ids))";
        cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            for (var column = 1; column <= 2; column++)
            {
                if (!reader.IsDBNull(column))
                {
                    titles.Add((reader.GetInt64(0), reader.GetString(column)));
                }
            }
        }

        return titles;
    }

    /// <summary>
    /// Every title the readable series among <paramref name="ids"/> go by, with their popularity rank:
    /// merged entries, novels and ratings outside <paramref name="allowed"/> are left out.
    /// </summary>
    internal async Task<IReadOnlyList<(long Id, IReadOnlyList<string> Titles, int? Popularity)>> GetTitledSeriesAsync(
        IReadOnlyCollection<long> ids, IReadOnlyList<string> allowed, CancellationToken ct = default)
    {
        var found = new List<(long, IReadOnlyList<string>, int?)>(ids.Count);
        if (ids.Count == 0)
        {
            return found;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        var rated = allowed.Count == ContentRating.All.Length
            ? ""
            : $"AND content_rating IN ({string.Join(",", allowed.Select((_, i) => $"$allow{i}"))})";
        cmd.CommandText = $"""
            SELECT id, title, romanized_title, native_title, titles, popularity_global_current FROM series
            WHERE id IN (SELECT value FROM json_each($ids)) AND state = 'active' AND type != 'novel' {rated}
            """;
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        for (var i = 0; rated.Length > 0 && i < allowed.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$allow{i}", allowed[i]);
        }

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var titles = new[] { GetString(reader, 1), GetString(reader, 2), GetString(reader, 3) }
                .OfType<string>()
                .Concat(ParseAllTitles(GetString(reader, 4)))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            found.Add((reader.GetInt64(0), titles, GetInt(reader, 5)));
        }

        return found;
    }

    private static int Letters(string normalized) => normalized.Count(c => c != ' ');

    /// <summary>Typo candidates verified against a complete title, never just matching words.</summary>
    internal async Task<IReadOnlyDictionary<long, int>> GetNearTitleIdsAsync(
        string query, CancellationToken ct = default)
    {
        using var conn = Open();
        return await GetNearTitleIdsAsync(conn, query, ct);
    }

    private async Task<IReadOnlyDictionary<long, int>> GetNearTitleIdsAsync(
        SqliteConnection conn, string query, CancellationToken ct)
    {
        var normalized = CatalogueText.Normalize(query);
        var matches = new Dictionary<long, int>();
        var fuzzy = (catalogueOptions ?? CatalogueOptions.Default).Fuzzy;
        if (!fuzzy.Enabled || catalogue is null || normalized.Length is < 4 or > 256)
        {
            return matches;
        }

        // Reload from an on-disk snapshot (tens of ms after idle unload), but never block a search
        // on a multi-second from-scratch catalogue build; GetIfReady kicks off background warming.
        var indexes = catalogue.GetIfReady();
        if (indexes is null && File.Exists(catalogue.SnapshotPath))
        {
            indexes = await catalogue.GetAsync(ct);
        }

        if (indexes is null)
        {
            return matches;
        }

        var tokens = CatalogueText.Tokenize(query);
        if (tokens.Length > 32)
        {
            return matches;
        }

        // "boxing" is spelled correctly, so "Boring" and "Bowing!" are not what it meant.
        if (tokens.Length == 1 && indexes.Terms.DocFrequency(tokens[0]) >= fuzzy.CommonWordTitles)
        {
            return matches;
        }

        string? expression;
        var anchors = tokens.Distinct().Where(indexes.Terms.Contains)
            .OrderBy(indexes.Terms.DocFrequency).Take(5).ToArray();
        if (tokens.Length > fuzzy.MaxTokens && anchors.Length >= 3)
        {
            // Long titles need not expand every word. Up to two edits can damage two words;
            // require the remaining rare words, then check the whole title below.
            var branches = new List<string>();
            for (var a = 0; a < anchors.Length; a++)
            {
                for (var b = a + 1; b < anchors.Length; b++)
                {
                    branches.Add("(" + string.Join(" AND ", anchors
                        .Where((_, i) => i != a && i != b).Select(t => $"\"{t}\"")) + ")");
                }
            }

            expression = string.Join(" OR ", branches);
        }
        else
        {
            // Reuse the spelling dictionary for short titles. Full-title distance supplies the
            // precision here, so a typo that happens to spell a common word is still eligible.
            var spelling = BuildFuzzyMatchExpression(normalized, indexes.Terms, fuzzy with
            {
                MaxTokens = 32,
                MinCorrectionDominance = 0,
                MaxTermDocFrequency = int.MaxValue,
            }, out _);
            var compounds = BuildCompoundMatchExpression(query, indexes.Terms);
            expression = spelling is null ? compounds
                : compounds is null ? spelling : $"({spelling}) OR ({compounds})";
        }

        if (expression is null)
        {
            return matches;
        }

        // One edit for short titles, two for longer ones. Adjacent swapped letters count as one.
        var budget = normalized.Length < 12 ? 1 : 2;
        var letters = Letters(normalized);

        void Keep(List<(long Id, int Distance)> found)
        {
            foreach (var (id, distance) in found)
            {
                matches[id] = Math.Min(matches.GetValueOrDefault(id, int.MaxValue), distance);
            }
        }

        var (first, stopped) = ReadNearTitles(
            conn, expression, normalized, letters, budget, long.MinValue, long.MaxValue, FewNearTitles, ct);
        Keep(first);
        if (stopped is not { } after)
        {
            return matches;
        }

        // A common word pulls in thousands of titles spread over the whole index, each a read of its
        // own while the dump is not in the file cache.
        using var last = conn.CreateCommand();
        last.CommandText = $"SELECT rowid FROM {MangaBakaDumpService.SearchTableName} ORDER BY rowid DESC LIMIT 1";
        var rows = (await last.ExecuteScalarAsync(ct) as long? ?? after) - after;
        var parts = await ReadInPartsAsync(conn, rows, (own, from, to) => ReadNearTitles(
            own, expression, normalized, letters, budget, after + from, after + to, int.MaxValue, ct).Found, ct);
        foreach (var part in parts)
        {
            Keep(part);
        }

        return matches;
    }

    /// <summary>Titles read on one connection before opening more is worth it.</summary>
    private const int FewNearTitles = 256;

    /// <summary>How many connections share a read of many scattered rows, for a disk that serves several at once.</summary>
    private static readonly int ReadParts = Math.Clamp(Environment.ProcessorCount, 1, 4);

    /// <summary>
    /// Reads <paramref name="count"/> items, numbered from 0, over several connections, each given its own
    /// stretch. <paramref name="first"/> is the connection the read began on: when a part opens another dump
    /// than that one, because an install replaced the file in between, it reads everything instead.
    /// </summary>
    internal async Task<IReadOnlyList<T>> ReadInPartsAsync<T>(
        SqliteConnection first, long count, Func<SqliteConnection, long, long, T> read, CancellationToken ct)
        where T : class
    {
        if (count <= 0)
        {
            return [];
        }

        var parts = (int)Math.Min(ReadParts, count);
        if (parts > 1 && ConnectionStamps.TryGetValue(first, out var dump))
        {
            var found = await Task.WhenAll(Enumerable.Range(0, parts).Select(part => Task.Run(() =>
            {
                using var own = Open();
                return ConnectionStamps.TryGetValue(own, out var opened) && opened == dump
                    ? read(own, count * part / parts, count * (part + 1) / parts)
                    : null;
            }, ct)));
            if (found.All(part => part is not null))
            {
                return found!;
            }
        }

        return [read(first, 0, count)];
    }

    /// <summary>
    /// The near titles among the rows after <paramref name="after"/> up to and including
    /// <paramref name="upTo"/>, and the row it stopped at when <paramref name="most"/> were read first.
    /// </summary>
    private static (List<(long Id, int Distance)> Found, long? StoppedAt) ReadNearTitles(
        SqliteConnection conn, string expression, string normalized, int letters, int budget, long after, long upTo, int most,
        CancellationToken ct)
    {
        var found = new List<(long, int)>();
        var scratch = new int[(normalized.Length + 1) * 3];
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT series_id, title, rowid FROM {MangaBakaDumpService.SearchTableName}
            WHERE {MangaBakaDumpService.SearchTableName} MATCH $query AND rowid > $after AND rowid <= $upTo
            ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$query", expression);
        cmd.Parameters.AddWithValue("$after", after);
        cmd.Parameters.AddWithValue("$upTo", upTo);
        using var reader = cmd.ExecuteReader();
        long? last = null;
        for (var read = 0; reader.Read(); read++)
        {
            ct.ThrowIfCancellationRequested();
            if (read == most)
            {
                return (found, last);
            }

            last = reader.GetInt64(2);
            // Every edit moves the letter count by at most one, so most rows a common word or the
            // last token's prefix pulls in are rejected here without being folded.
            var raw = reader.GetString(1);
            if (CatalogueText.NormalizedLetterCount(raw) is { } count && Math.Abs(count - letters) > budget)
            {
                continue;
            }

            var title = CatalogueText.Normalize(raw);
            var distance = CatalogueText.BoundedDistance<char>(title.AsSpan(), normalized.AsSpan(), budget, scratch);
            if (distance <= budget)
            {
                found.Add((reader.GetInt64(0), distance));
            }
        }

        return (found, null);
    }

    /// <summary>
    /// Whether the dump has any row for <paramref name="id"/>, whatever its state or type. Tells a
    /// series newer than the snapshot apart from one <see cref="GetAsync"/> declines (a novel).
    /// </summary>
    public virtual async Task<bool> HasSeriesAsync(long id, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
        {
            return false;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM series WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>
    /// The highest id among the rows <see cref="Catalogue.CreditIndex"/> reads credits from, without
    /// building it. Walks the primary key backwards, so it costs a handful of page reads.
    /// </summary>
    public virtual async Task<long?> GetHighestCreditedIdAsync(CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
        {
            return null;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id FROM series
            WHERE state = 'active' AND type != 'novel'
              AND (COALESCE(authors, '[]') != '[]' OR COALESCE(artists, '[]') != '[]'
                   OR COALESCE(publishers, '[]') != '[]')
            ORDER BY id DESC
            LIMIT 1
            """;
        return await cmd.ExecuteScalarAsync(ct) is long id ? id : null;
    }

    /// <summary>
    /// Which of <paramref name="ids"/> carry a never-show term, judged on each row's own genres and
    /// <c>tags_v2</c>. The stand-in for <see cref="VectorIndex.IsHidden"/> while the vector index is
    /// not loaded, so a never-show list does not have to keep 110 MB in memory to filter a rail.
    /// Terms match by name: a subtag term matches any tag with that name in its <c>name_path</c>, and
    /// a central term only tags weighted <see cref="TagMath.Defining"/> or above.
    /// </summary>
    public virtual async Task<HashSet<long>> GetHiddenIdsAsync(
        IReadOnlyCollection<long> ids, IReadOnlyList<CatalogueTerm> terms, CancellationToken ct = default)
    {
        var hidden = new HashSet<long>();
        if (ids.Count == 0 || terms.Count == 0 || !await IsAvailableAsync(ct))
        {
            return hidden;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, genres, tags_v2 FROM series
            WHERE id IN ({string.Join(",", ids.Distinct().Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})
            """;
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var genres = ParseStringArray(GetString(reader, 1));
            var tags = SeriesEmbeddingIndexer.ParseTags(GetString(reader, 2));
            if (terms.Any(term => MatchesByName(term, genres, tags)))
            {
                hidden.Add(reader.GetInt64(0));
            }
        }

        return hidden;
    }

    internal static bool MatchesByName(
        CatalogueTerm term, IReadOnlyList<string> genres, List<SeriesEmbeddingIndexer.ParsedTag> tags)
    {
        if (term.Kind == CatalogueRules.Genre)
        {
            return genres.Contains(term.Name, StringComparer.OrdinalIgnoreCase);
        }

        var minClass = VectorIndex.MinClassOf(term);
        return tags.Any(t => t.Class >= minClass &&
            (string.Equals(t.Name, term.Name, StringComparison.OrdinalIgnoreCase) ||
             (term.Subtags && t.NamePath.Split(" > ").Contains(term.Name, StringComparer.OrdinalIgnoreCase))));
    }

    public virtual async Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default)
    {
        if (!long.TryParse(providerId, out var id))
        {
            return null;
        }

        using var conn = Open();
        for (var hop = 0; hop < 5; hop++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, state, merged_with, title, native_title, description, year, status,
                       final_volume, total_chapters, authors, artists, genres, tags, cover_raw_url,
                       source_anilist_id, source_my_anime_list_id, source_manga_updates_id, has_anime,
                       anime, anime_start, anime_end, source_kitsu_id, tags_v2, titles, type, content_rating,
                       publishers
                FROM series
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            // Merged entries point at their canonical series, same as the API.
            if (GetString(reader, 1) == "merged" && long.TryParse(GetString(reader, 2), out var canonical))
            {
                logger.LogInformation("MangaBaka series {Id} merged into {Canonical}; following", id, canonical);
                id = canonical;
                continue;
            }

            if (GetString(reader, 25) == "novel")
            {
                return null;
            }

            return Map(reader);
        }

        return null;
    }

    private static SeriesMetadata Map(SqliteDataReader reader)
    {
        var id = reader.GetInt64(0);
        var authors = ParseStringArray(GetString(reader, 10));
        var artists = ParseStringArray(GetString(reader, 11));
        var titles = ParsePrimaryTitles(GetString(reader, 24));
        var publishers = ParsePublishers(GetString(reader, 27));

        return new SeriesMetadata
        {
            ProviderId = id.ToString(CultureInfo.InvariantCulture),
            Title = titles.EnglishTitle ?? GetString(reader, 3) ?? string.Empty,
            OriginalTitle = titles.NativeTitle ?? GetString(reader, 4),
            AltTitles = titles.OtherTitles,
            Description = GetString(reader, 5),
            CoverUrl = GetString(reader, 14),
            Year = GetInt(reader, 6),
            Status = MangaBakaProvider.MapStatus(GetString(reader, 7)),
            Type = SeriesTypes.Normalize(GetString(reader, 25)),
            Genres = ParseStringArray(GetString(reader, 12)),
            Tags = WithoutSpoilerTags(ParseStringArray(GetString(reader, 13)), GetString(reader, 23)),
            AuthorStory = authors.Count > 0 ? string.Join(", ", authors) : null,
            AuthorArt = artists.Count > 0 ? string.Join(", ", artists) : null,
            Publisher = publishers.Count > 0 ? string.Join(", ", publishers) : null,
            TotalChapters = ParseCount(GetString(reader, 9)),
            TotalVolumes = ParseCount(GetString(reader, 8)),
            WebUrl = $"https://mangabaka.org/{id}",
            MangaBakaId = (int)id,
            AniListId = GetInt(reader, 15),
            MalId = GetInt(reader, 16),
            MangaUpdatesId = GetString(reader, 17),
            HasAnime = GetInt(reader, 18) == 1,
            // Nulls stay null. SeriesMetadataRefreshService writes these with `?? existing`, so an
            // empty string is not the same as "the dump doesn't know": it is a value, and it wins,
            // overwriting whatever a provider had already put there.
            //
            // Which matters here more than anywhere else, because `anime` is NULL for all 558,743
            // rows of the published dump and all 558,421 of the full one. The column exists and is
            // empty, so AnimeName arrives blank from the only code that ever fills it, on every
            // series. `anime_start` and `anime_end` are real but thin: 3,126 and 2,514 rows.
            AnimeName = GetString(reader, 19),
            AnimeStart = GetString(reader, 20),
            AnimeEnd = GetString(reader, 21),
            KitsuId = GetInt(reader, 22),
            ContentRating = GetString(reader, 26)
        };
    }

    /// <summary>
    /// The <paramref name="candidates"/> that are another edition of a series in
    /// <paramref name="owned"/>: an <c>alternative</c> relation either way, the same type, the same
    /// native title, and no more chapters than the owned one (a promotional one-shot or a pilot).
    /// When the owned row's chapter count is unknown, only a candidate of at most
    /// <see cref="UnknownOwnedPilotChapters"/> chapters counts, so an owned pilot with no count never
    /// hides its full serial.
    /// <see cref="FranchiseGraph"/> leaves <c>alternative</c> out on purpose, because a different
    /// serialization is often worth offering; one under the very same native title is the same
    /// story, and the full serial of an owned pilot is kept.
    /// </summary>
    public const int UnknownOwnedPilotChapters = 3;

    /// <summary>
    /// The rows of <paramref name="ids"/>, which are in ascending order, and how many of the ids were done
    /// when <paramref name="most"/> had passed.
    /// </summary>
    private static (List<(long Id, (string? Type, string Native, double? Chapters, string? RawRels) Row)> Rows, int Done) ReadEditionRows(
        SqliteConnection conn, ReadOnlySpan<long> ids, TimeSpan most, CancellationToken ct)
    {
        var rows = new List<(long, (string?, string, double?, string?))>(ids.Length);
        var started = Stopwatch.GetTimestamp();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, type, native_title, total_chapters, relationships_v2 FROM series " +
            $"WHERE id IN ({string.Join(",", ids.ToArray())}) ORDER BY id";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var id = reader.GetInt64(0);
            var chapters = double.TryParse(GetString(reader, 3), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                && double.IsFinite(n) ? n : (double?)null;
            rows.Add((id, (GetString(reader, 1), StripWhiteSpace(GetString(reader, 2)), chapters, GetString(reader, 4))));
            if (most != Timeout.InfiniteTimeSpan && Stopwatch.GetElapsedTime(started) > most)
            {
                return (rows, ids.BinarySearch(id) + 1);
            }
        }

        return (rows, ids.Length);
    }

    /// <summary>
    /// How long one connection may take over the edition rows before four share the rest. In the file cache
    /// all of them take under 10 ms, and opening more connections made that slower; from a disk they take
    /// several hundred.
    /// </summary>
    internal TimeSpan SlowEditionRead { get; init; } = TimeSpan.FromMilliseconds(25);

    public virtual async Task<IReadOnlySet<long>> GetOwnedEditionIdsAsync(
        IReadOnlyCollection<long> owned, IReadOnlyCollection<long> candidates, CancellationToken ct = default)
    {
        var found = new HashSet<long>();
        if (owned.Count == 0 || candidates.Count == 0 || !File.Exists(options.DatabasePath))
        {
            return found;
        }

        Dictionary<long, (string? Type, string Native, double? Chapters, string? RawRels)> rows;
        using (var conn = Open())
        {
            // Everything below needs an alternative relation between an owned title and a candidate. Asking the
            // small table first leaves a few rows to read instead of a thousand, 6 KB each and far apart.
            if (FranchiseGraph.AlternativesBetween(conn, owned, candidates.Except(owned).ToHashSet()) is { } related)
            {
                if (related.To.Count == 0)
                {
                    return found;
                }

                (owned, candidates) = (related.From, related.To);
            }

            var ids = owned.Concat(candidates).Distinct().Order().ToArray();
            var (read, done) = ReadEditionRows(conn, ids, SlowEditionRead, ct);
            var parts = await ReadInPartsAsync(conn, ids.Length - done, (own, from, to) => ReadEditionRows(
                own, ids.AsSpan((done + (int)from)..(done + (int)to)), Timeout.InfiniteTimeSpan, ct).Rows, ct);
            rows = read.Concat(parts.SelectMany(p => p)).ToDictionary(r => r.Id, r => r.Row);
        }

        var ownedSet = owned.ToHashSet();
        var ownedKeys = new HashSet<(string Type, string Native)>(OwnedKeyComparer.Instance);
        var parsedAlts = new Dictionary<long, IReadOnlyList<long>>();
        IReadOnlyList<long> AltsOf(long rowId, string? rawRels)
        {
            if (parsedAlts.TryGetValue(rowId, out var cached))
            {
                return cached;
            }

            var alts = rawRels is { Length: > 0 } && rawRels.Contains("alternative", StringComparison.OrdinalIgnoreCase)
                ? FranchiseGraph.AlternativeTargets(rawRels)
                : [];
            parsedAlts[rowId] = alts;
            return alts;
        }

        var reverseAlternatives = new Dictionary<long, List<long>>();
        foreach (var other in ownedSet)
        {
            if (!rows.TryGetValue(other, out var mine) || mine.Native.Length < 2)
            {
                continue;
            }

            ownedKeys.Add((mine.Type ?? string.Empty, mine.Native));
            var alts = AltsOf(other, mine.RawRels);
            if (alts.Count == 0)
            {
                continue;
            }

            foreach (var target in alts)
            {
                if (!reverseAlternatives.TryGetValue(target, out var list))
                {
                    reverseAlternatives[target] = list = [];
                }

                list.Add(other);
            }
        }

        if (ownedKeys.Count == 0)
        {
            return found;
        }

        foreach (var id in candidates)
        {
            if (ownedSet.Contains(id) || !rows.TryGetValue(id, out var pick) || pick.Native.Length < 2
                || pick.Chapters is not double length
                || !ownedKeys.Contains((pick.Type ?? string.Empty, pick.Native)))
            {
                continue;
            }

            var alts = AltsOf(id, pick.RawRels);
            if (MatchesAny(alts, pick, length, ownedSet, rows)
                || (reverseAlternatives.TryGetValue(id, out var linked) && MatchesAny(linked, pick, length, ownedSet, rows)))
            {
                found.Add(id);
            }
        }

        return found;

        static bool MatchesAny(
            IReadOnlyList<long> others,
            (string? Type, string Native, double? Chapters, string? RawRels) pick,
            double length,
            HashSet<long> ownedSet,
            Dictionary<long, (string? Type, string Native, double? Chapters, string? RawRels)> rows)
        {
            foreach (var other in others)
            {
                if (ownedSet.Contains(other)
                    && rows.TryGetValue(other, out var mine)
                    && string.Equals(pick.Type, mine.Type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(pick.Native, mine.Native, StringComparison.OrdinalIgnoreCase)
                    && length <= (mine.Chapters ?? UnknownOwnedPilotChapters))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class OwnedKeyComparer : IEqualityComparer<(string Type, string Native)>
    {
        public static readonly OwnedKeyComparer Instance = new();

        public bool Equals((string Type, string Native) x, (string Type, string Native) y) =>
            string.Equals(x.Type, y.Type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Native, y.Native, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Type, string Native) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Type),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Native));
    }

    private static string StripWhiteSpace(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var hasWs = false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                hasWs = true;
                break;
            }
        }

        if (!hasWs)
        {
            return value;
        }

        Span<char> scratch = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        var len = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsWhiteSpace(c))
            {
                scratch[len++] = c;
            }
        }

        return new string(scratch[..len]);
    }

    /// <summary>
    /// Ids in the same work as <paramref name="id"/>, breadth-first over the dump's own same-work
    /// relations (<see cref="FranchiseGraph.SameWorkTargets"/>), excluding <paramref name="id"/>.
    ///
    /// <para>
    /// The fallback for when the vector index cannot answer: <see cref="FranchiseGraph"/>'s
    /// components live on the index, so an instance with embeddings off or an index still building
    /// has no component to read. A three-hop walk over the same relation types reaches the same
    /// members for the shapes that matter here, without building the whole graph.
    /// </para>
    /// </summary>
    public virtual async Task<IReadOnlyList<long>> GetSameWorkIdsAsync(
        long id, int max = 50, CancellationToken ct = default)
    {
        if (max <= 0 || !await IsAvailableAsync(ct))
        {
            return [];
        }

        using var conn = Open();
        var columns = FranchiseGraph.SameWorkColumns;
        var seen = new HashSet<long> { id };
        var found = new List<long>();
        var frontier = new List<long> { id };
        for (var hop = 0; hop < 3 && frontier.Count > 0 && found.Count < max; hop++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT relationships_v2, {string.Join(", ", columns)} " +
                $"FROM series WHERE id IN ({string.Join(",", frontier)})";
            var next = new List<long>();
            using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    var flat = new string?[columns.Count];
                    for (var i = 0; i < flat.Length; i++)
                    {
                        flat[i] = GetString(reader, i + 1);
                    }

                    foreach (var target in FranchiseGraph.SameWorkTargets(GetString(reader, 0), flat))
                    {
                        if (seen.Add(target) && found.Count < max)
                        {
                            found.Add(target);
                            next.Add(target);
                        }
                    }
                }
            }

            frontier = next;
        }

        return found;
    }

    /// <summary>The five direct relation columns, with the key a notification uses for each.</summary>
    public static readonly IReadOnlyList<(string Column, string Kind)> DirectRelationKinds =
    [
        ("relationships_sequel", "sequel"),
        ("relationships_prequel", "prequel"),
        ("relationships_spin_off", "spinOff"),
        ("relationships_side_story", "sideStory"),
        ("relationships_main_story", "mainStory"),
    ];

    /// <summary>
    /// The raw direct relation ids of each seed, as the dump lists them: no merge following, no
    /// filtering. A seed with no row is absent. Empty when no dump is installed.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, IReadOnlyList<(long Id, string Kind)>>> GetDirectRelationIdsAsync(
        IReadOnlyCollection<long> seedIds, CancellationToken ct = default)
    {
        var result = new Dictionary<long, IReadOnlyList<(long Id, string Kind)>>();
        if (seedIds.Count == 0 || !await IsAvailableAsync(ct))
        {
            return result;
        }

        using var conn = Open();
        foreach (var chunk in seedIds.Distinct().Chunk(MaxInlineIds))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, {string.Join(", ", DirectRelationKinds.Select(k => k.Column))}
                FROM series WHERE id IN ({string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                """;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var related = new List<(long Id, string Kind)>();
                var seen = new HashSet<long>();
                for (var i = 0; i < DirectRelationKinds.Count; i++)
                {
                    foreach (var id in ParseIdArray(GetString(reader, i + 1)))
                    {
                        if (seen.Add(id))
                        {
                            related.Add((id, DirectRelationKinds[i].Kind));
                        }
                    }
                }

                result[reader.GetInt64(0)] = related;
            }
        }

        return result;
    }

    /// <summary>
    /// Direct relations (sequels, prequels, spin-offs, side/main stories) of the given
    /// library series, excluding anything already in the library. Merged entries are
    /// followed to their canonical row; novels are always dropped, and content rating is
    /// restricted to <paramref name="contentRatings"/> when given (falling back to dropping
    /// only pornographic entries, same as before this parameter existed).
    /// </summary>
    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default)
    {
        if (seedIds.Count == 0)
        {
            return [];
        }

        var kinds = new (string Column, string Kind)[]
        {
            ("relationships_sequel", "Sequel"),
            ("relationships_prequel", "Prequel"),
            ("relationships_spin_off", "Spin-off"),
            ("relationships_side_story", "Side story"),
            ("relationships_main_story", "Main story"),
        };

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, {DisplayTitleSql("series")}, cover_x250_x1, {string.Join(", ", kinds.Select(k => k.Column))}
            FROM series WHERE id IN ({string.Join(",", seedIds)})
            """;

        // relation id → (kind, which library series it relates to); first mention wins
        var wanted = new Dictionary<long, (string Kind, string RelatedTo, long RelatedToId, string? RelatedToThumb)>();
        using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var sourceId = reader.GetInt64(0);
                var sourceTitle = GetString(reader, 1) ?? string.Empty;
                var sourceThumb = GetString(reader, 2);
                for (var i = 0; i < kinds.Length; i++)
                {
                    foreach (var id in ParseIdArray(GetString(reader, i + 3)))
                    {
                        if (!excludeIds.Contains(id))
                        {
                            wanted.TryAdd(id, (kinds[i].Kind, sourceTitle, sourceId, sourceThumb));
                        }
                    }
                }
            }
        }

        var results = new List<MangaBakaRecommendation>();
        var pending = wanted.Keys.ToList();
        for (var hop = 0; hop < 3 && pending.Count > 0; hop++)
        {
            using var fetch = conn.CreateCommand();
            fetch.CommandText = $"""
                SELECT id, state, merged_with, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating,
                       total_chapters, description, content_rating, type,
                       cover_x250_x1, cover_x250_x2, {ThumbHashSql(conn)}
                FROM series WHERE id IN ({string.Join(",", pending)})
                """;
            pending = [];

            using var reader = await fetch.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                var relation = wanted[id];
                if (GetString(reader, 1) == "merged" && long.TryParse(GetString(reader, 2), out var canonical))
                {
                    if (!excludeIds.Contains(canonical) && wanted.TryAdd(canonical, relation))
                    {
                        pending.Add(canonical);
                    }

                    continue;
                }

                var rowContentRating = GetString(reader, 10);
                var ratingAllowed = contentRatings is { Count: > 0 }
                    ? ContentRating.CoversAll(contentRatings)
                        || contentRatings.Contains(rowContentRating, StringComparer.OrdinalIgnoreCase)
                    : rowContentRating != "pornographic";
                if (GetString(reader, 1) != "active" || !ratingAllowed || GetString(reader, 11) == "novel")
                {
                    continue;
                }

                results.Add(new MangaBakaRecommendation(
                    id.ToString(CultureInfo.InvariantCulture),
                    GetString(reader, 3) ?? string.Empty,
                    GetString(reader, 4),
                    GetInt(reader, 5),
                    GetString(reader, 9),
                    MangaBakaProvider.MapStatus(GetString(reader, 6)),
                    reader.IsDBNull(7) ? null : reader.GetDouble(7),
                    ParseCount(GetString(reader, 8)),
                    [], [], false,
                    relation.Kind, relation.RelatedTo,
                    ThumbUrl: GetString(reader, 12),
                    ThumbUrlHiDpi: GetString(reader, 13),
                    ThumbHash: GetString(reader, 14),
                    RelatedToId: relation.RelatedToId.ToString(CultureInfo.InvariantCulture),
                    RelatedToThumbUrl: relation.RelatedToThumb));
            }
        }

        return results.OrderByDescending(r => r.Rating ?? 0).ToList();
    }

    /// <summary>A bound for a franchise linked in a web instead of a line.</summary>
    private const int MaxStoryWorks = 60;

    /// <summary>
    /// The whole story around a series in reading order (<see cref="StoryOrder"/>), the series itself
    /// included. Prequel and sequel links are followed up to <see cref="StoryOrder.MaxSteps"/> away, through
    /// novels and works the caller may not see, so a place left out never breaks the order; those come back
    /// without a <see cref="MangaBakaStoryItem.Pick"/>. Empty when the dump has no row for the series.
    /// </summary>
    public virtual async Task<IReadOnlyList<MangaBakaStoryItem>> GetStoryAsync(
        long id, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
        {
            return [];
        }

        using var conn = Open();
        var raw = new Dictionary<long, StoryWork>();
        var picks = new Dictionary<long, MangaBakaRecommendation>();
        // Every id met, merged ones too, with the row it stands for.
        var canonical = new Dictionary<long, long>();

        await LoadAsync([id]);
        if (Resolve(id) is not { } self)
        {
            return [];
        }

        var chain = new Dictionary<long, string>();
        var frontier = StoryOrder.Next(raw[self], null).ToList();
        for (var step = 0; step < StoryOrder.MaxSteps && frontier.Count > 0 && raw.Count < MaxStoryWorks; step++)
        {
            await LoadAsync(frontier.Select(x => x.Id));
            var reached = new List<(long Id, string Relation)>();
            foreach (var (link, relation) in frontier)
            {
                if (Resolve(link) is { } work && work != self && chain.TryAdd(work, relation))
                {
                    reached.AddRange(StoryOrder.Next(raw[work], relation));
                }
            }

            frontier = reached;
        }

        await LoadAsync(raw[self].SideStories.Concat(raw[self].SpinOffs));
        var works = raw.ToDictionary(x => x.Key, x => x.Value with
        {
            Prequels = Canonical(x.Value.Prequels),
            Sequels = Canonical(x.Value.Sequels),
            MainStories = Canonical(x.Value.MainStories),
            SideStories = Canonical(x.Value.SideStories),
            SpinOffs = Canonical(x.Value.SpinOffs),
        });
        var ids = canonical.Keys.Where(x => Resolve(x) is not null).ToLookup(x => Resolve(x)!.Value);
        return StoryOrder.Arrange(self, works, chain)
            .Select(p => new MangaBakaStoryItem(
                [.. ids[p.Id]], p.Relation, p.Id == self, picks.GetValueOrDefault(p.Id) is { } pick ? pick with { RelationKind = p.Relation } : null))
            .ToList();

        long? Resolve(long link)
        {
            for (var hop = 0; hop < 4 && canonical.TryGetValue(link, out var to); hop++)
            {
                if (to == link)
                {
                    return raw.ContainsKey(link) ? link : null;
                }

                link = to;
            }

            return null;
        }

        List<long> Canonical(IReadOnlyList<long> links) =>
            links.Select(Resolve).OfType<long>().Distinct().ToList();

        async Task LoadAsync(IEnumerable<long> wanted)
        {
            var pending = wanted.Where(x => !canonical.ContainsKey(x)).Distinct().Take(MaxStoryWorks).ToList();
            for (var hop = 0; hop < 3 && pending.Count > 0; hop++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT id, state, merged_with, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating,
                           total_chapters, content_rating, type, cover_x250_x1, cover_x250_x2, {ThumbHashSql(conn)},
                           relationships_prequel, relationships_sequel, relationships_main_story,
                           relationships_side_story, relationships_spin_off
                    FROM series WHERE id IN ({string.Join(",", pending)})
                    """;
                pending = [];
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var row = reader.GetInt64(0);
                    if (GetString(reader, 1) == "merged" && long.TryParse(GetString(reader, 2), out var target))
                    {
                        canonical[row] = target;
                        if (target != row && !canonical.ContainsKey(target))
                        {
                            pending.Add(target);
                        }

                        continue;
                    }

                    canonical[row] = row;
                    raw[row] = new StoryWork(
                        row, GetInt(reader, 5), ParseIdArray(GetString(reader, 14)), ParseIdArray(GetString(reader, 15)),
                        ParseIdArray(GetString(reader, 16)), ParseIdArray(GetString(reader, 17)), ParseIdArray(GetString(reader, 18)));

                    // The rule of GetRelatedAsync for what may be offered.
                    var rating = GetString(reader, 9);
                    var allowed = contentRatings is { Count: > 0 }
                        ? ContentRating.CoversAll(contentRatings) || contentRatings.Contains(rating, StringComparer.OrdinalIgnoreCase)
                        : rating != "pornographic";
                    if (GetString(reader, 1) != "active" || !allowed || GetString(reader, 10) == "novel")
                    {
                        continue;
                    }

                    picks[row] = new MangaBakaRecommendation(
                        row.ToString(CultureInfo.InvariantCulture),
                        GetString(reader, 3) ?? string.Empty,
                        GetString(reader, 4),
                        GetInt(reader, 5),
                        null,
                        MangaBakaProvider.MapStatus(GetString(reader, 6)),
                        reader.IsDBNull(7) ? null : reader.GetDouble(7),
                        ParseCount(GetString(reader, 8)),
                        [], [], false, null, null,
                        ThumbUrl: GetString(reader, 11),
                        ThumbUrlHiDpi: GetString(reader, 12),
                        ThumbHash: GetString(reader, 13));
                }
            }
        }
    }

    /// <summary>The year the dump says a series ended, or null when it doesn't say.</summary>
    public virtual async Task<int?> GetEndYearAsync(long id, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
        {
            return null;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT published_end_date FROM series WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        // yyyy-MM-dd, or only the year.
        return await cmd.ExecuteScalarAsync(ct) is string { Length: >= 4 } date &&
               int.TryParse(date.AsSpan(0, 4), CultureInfo.InvariantCulture, out var year)
            ? year
            : null;
    }

    /// <summary>
    /// Every title of the works one relation away from <paramref name="id"/>, of any relation type
    /// (<see cref="FranchiseGraph.RelatedTargets"/>), in every language the dump has. Merged rows are
    /// followed on both ends, and anything resolving back to the seed's merge chain is the seed itself
    /// and left out. Novels and adult entries stay in: this is about what a release title may name.
    /// </summary>
    public virtual async Task<IReadOnlyList<string>> GetRelatedTitlesAsync(long id, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
        {
            return [];
        }

        using var conn = Open();
        var columns = FranchiseGraph.SameWorkColumns;
        var self = new HashSet<long>();
        List<long>? targets = null;
        for (var hop = 0; hop < 5 && targets is null && self.Add(id); hop++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT state, merged_with, relationships_v2, {string.Join(", ", columns)} FROM series WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return [];
            }

            if (GetString(reader, 0) == "merged" && long.TryParse(GetString(reader, 1), out var canonical))
            {
                id = canonical;
                continue;
            }

            var flat = Enumerable.Range(3, columns.Count).Select(i => GetString(reader, i)).ToList();
            targets = FranchiseGraph.RelatedTargets(GetString(reader, 2), flat).ToList();
        }

        if (targets is null)
        {
            return [];
        }

        var visited = new HashSet<long>(self);
        var pending = targets.Where(visited.Add).ToList();
        var titles = new List<string>();
        for (var hop = 0; hop < 3 && pending.Count > 0; hop++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT state, merged_with, title, native_title, romanized_title, titles
                FROM series WHERE id IN ({string.Join(",", pending)})
                """;
            pending = [];

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (GetString(reader, 0) == "merged")
                {
                    if (long.TryParse(GetString(reader, 1), out var canonical) && visited.Add(canonical))
                    {
                        pending.Add(canonical);
                    }

                    continue;
                }

                if (GetString(reader, 0) != "active")
                {
                    continue;
                }

                titles.AddRange(new[] { GetString(reader, 2), GetString(reader, 3), GetString(reader, 4) }
                    .OfType<string>()
                    .Where(t => !string.IsNullOrWhiteSpace(t)));
                titles.AddRange(ParseAllTitles(GetString(reader, 5)));
            }
        }

        return titles.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Scores every rated, active, non-novel entry in the dump against the library's genre/tag/author
    /// profile and returns the best matches. Content rating is bounded only by
    /// <paramref name="filters"/> — callers must resolve it to the caller's ceiling themselves (see
    /// <see cref="ContentRating.Allowed"/>), since nothing here has a user to ask. One full-table
    /// scan (~seconds on the ~3 GB dump) — callers cache the result.
    /// </summary>
    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, RecommendationFilters? filters = null, CancellationToken ct = default)
    {
        if (seedIds.Count == 0)
        {
            return [];
        }

        filters ??= RecommendationFilters.None;
        using var conn = Open();

        // Seed profile: how common each genre/tag is across the seed set.
        var genreWeight = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var tagWeight = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var authors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seedRows = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT genres, tags, authors FROM series WHERE id IN ({string.Join(",", seedIds)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                seedRows++;
                foreach (var g in ParseStringArray(GetString(reader, 0)))
                {
                    genreWeight[g] = genreWeight.GetValueOrDefault(g) + 1.0;
                }

                foreach (var t in ParseStringArray(GetString(reader, 1)))
                {
                    tagWeight[t] = tagWeight.GetValueOrDefault(t) + 1.0;
                }

                foreach (var a in ParseStringArray(GetString(reader, 2)).Where(CreditNames.IsPerson))
                {
                    authors.Add(a);
                }
            }
        }

        if (genreWeight.Count == 0 && tagWeight.Count == 0 && authors.Count == 0)
        {
            return [];
        }

        // The share is taken over the seeds the dump actually returned, so a library with series
        // missing from the dump does not scale every genre and tag down.
        foreach (var key in genreWeight.Keys.ToList())
        {
            genreWeight[key] /= seedRows;
        }

        foreach (var key in tagWeight.Keys.ToList())
        {
            tagWeight[key] /= seedRows;
        }

        var exclude = new HashSet<long>(seedIds.Concat(excludeIds));
        var top = new List<(double Score, MangaBakaRecommendation Item)>();
        var floor = double.NegativeInfinity; // score of the worst kept candidate after a prune
        using (var scan = conn.CreateCommand())
        {
            scan.CommandText = $"""
                SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters,
                       genres, tags, authors, cover_x250_x1, cover_x250_x2, {ThumbHashSql(conn)}
                FROM series
                WHERE state = 'active' AND rating IS NOT NULL AND type != 'novel'
                """ + filters.BuildClause(scan, "series");
            using var reader = await scan.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                if (exclude.Contains(id))
                {
                    continue;
                }

                var matchedGenres = ParseStringArray(GetString(reader, 7))
                    .Where(genreWeight.ContainsKey)
                    .OrderByDescending(g => genreWeight[g])
                    .ToList();
                var candidateTags = ParseStringArray(GetString(reader, 8));
                // Tag filter: candidate must carry every selected tag. The plain `tags` column
                // only covers ~half the dump, but this scan is just the pre-index fallback.
                if (filters.Tags is { Count: > 0 } wantedTags &&
                    !wantedTags.All(t => candidateTags.Contains(t, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!filters.MatchesNames(ParseStringArray(GetString(reader, 7)), candidateTags))
                {
                    continue;
                }

                var matchedTags = candidateTags
                    .Where(tagWeight.ContainsKey)
                    .OrderByDescending(t => tagWeight[t])
                    .ToList();
                var authorMatch = ParseStringArray(GetString(reader, 9)).Any(authors.Contains);
                if (matchedGenres.Count < 2 && !authorMatch)
                {
                    continue;
                }

                var similarity =
                    2.0 * matchedGenres.Sum(g => genreWeight[g]) +
                    1.0 * matchedTags.Sum(t => tagWeight[t]) +
                    (authorMatch ? 1.5 : 0);
                var rating = reader.GetDouble(5);
                var score = similarity * (0.5 + rating / 100.0);
                if (score <= floor)
                {
                    continue;
                }

                top.Add((score, new MangaBakaRecommendation(
                    id.ToString(CultureInfo.InvariantCulture),
                    GetString(reader, 1) ?? string.Empty,
                    GetString(reader, 2),
                    GetInt(reader, 3),
                    null, // description hydrated below for the winners only
                    MangaBakaProvider.MapStatus(GetString(reader, 4)),
                    rating,
                    ParseCount(GetString(reader, 6)),
                    matchedGenres.Take(4).ToList(),
                    matchedTags,
                    authorMatch,
                    null, null,
                    ThumbUrl: GetString(reader, 10),
                    ThumbUrlHiDpi: GetString(reader, 11),
                    ThumbHash: GetString(reader, 12))));
                if (top.Count >= limit * 8)
                {
                    top = top.OrderByDescending(x => x.Score).Take(limit * 4).ToList();
                    floor = top[^1].Score;
                }
            }
        }

        var winners = top.OrderByDescending(x => x.Score).Take(limit).Select(x => x.Item).ToList();
        if (winners.Count > 0)
        {
            using var hydrate = conn.CreateCommand();
            hydrate.CommandText = $"""
                SELECT id, description, tags_v2 FROM series
                WHERE id IN ({string.Join(",", winners.Select(w => w.ProviderId))})
                """;
            var descriptions = new Dictionary<string, (string? Description, string? Tags)>();
            using var reader = await hydrate.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                descriptions[reader.GetInt64(0).ToString(CultureInfo.InvariantCulture)] =
                    (GetString(reader, 1), GetString(reader, 2));
            }

            winners = winners
                .Select(w => w with
                {
                    Description = descriptions.GetValueOrDefault(w.ProviderId).Description,
                    MatchedTags = WithoutSpoilerTags(w.MatchedTags,
                        descriptions.GetValueOrDefault(w.ProviderId).Tags).Take(4).ToList(),
                })
                .ToList();
        }

        return winners;
    }

    /// <summary>
    /// Reads a set of series as browse cards, keeping the order they were given in.
    ///
    /// <para>
    /// This is the hydration half of every path that decides <em>which</em> series to show in
    /// memory rather than in SQL: browsing the catalogue with filters, and a creator's works. The
    /// ordering is the caller's, because by the time it gets here the ranking is already decided.
    /// Column list matches <see cref="GetBrowseAsync"/>'s so the same card renders either way,
    /// thumbnails included.
    /// </para>
    /// </summary>
    /// <param name="contentRatings">
    /// The caller's allowed ratings, enforced here as well as wherever the ids were chosen. Callers
    /// that picked their ids through <c>VectorIndex.Matches</c> have already applied it; the ones
    /// that could not (a creator's works on an instance with no vector index) have nowhere else to,
    /// and a ceiling that silently stops applying when an unrelated index is missing is the kind of
    /// hole nobody notices. Null means the caller genuinely has no ceiling.
    /// </param>
    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetByIdsAsync(
        IReadOnlyList<long> ids, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var allowed = contentRatings is { Count: > 0 } && contentRatings.Count < ContentRating.All.Length
            ? contentRatings
            : null;

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters,
                   description, cover_x250_x1, cover_x250_x2, genres, {ThumbHashSql(conn)}, type
            FROM series
            WHERE id IN ({string.Join(",", ids.Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})
              AND {(allowed is null ? "1=1" : $"content_rating IN ({string.Join(",", allowed.Select((_, i) => $"$allow{i}"))})")}
            """;
        cmd.CommandTimeout = 600;
        for (var i = 0; allowed is not null && i < allowed.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$allow{i}", allowed[i]);
        }

        var byId = new Dictionary<long, MangaBakaRecommendation>(ids.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            byId[id] = new MangaBakaRecommendation(
                id.ToString(CultureInfo.InvariantCulture),
                GetString(reader, 1) ?? string.Empty,
                GetString(reader, 2),
                GetInt(reader, 3),
                GetString(reader, 7),
                MangaBakaProvider.MapStatus(GetString(reader, 4)),
                reader.IsDBNull(5) ? null : reader.GetDouble(5),
                ParseCount(GetString(reader, 6)),
                ParseStringArray(GetString(reader, 10)), [], false,
                null, null,
                ThumbUrl: GetString(reader, 8),
                ThumbUrlHiDpi: GetString(reader, 9),
                ThumbHash: GetString(reader, 11))
            {
                Type = SeriesTypes.Normalize(GetString(reader, 12)),
            };
        }

        return ids.Select(byId.GetValueOrDefault).OfType<MangaBakaRecommendation>().ToList();
    }

    /// <summary>
    /// What the rabbit hole needs to tell picks apart and explain them: the native title (for
    /// editions of one work), the credits, and the tags with their weight, spoiler flag and
    /// category, per series. Ids missing from the dump are absent from the result.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, HopFacts>> GetHopFactsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0 || !await IsAvailableAsync(ct))
        {
            return new Dictionary<long, HopFacts>();
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, {DisplayTitleSql("series")}, native_title, authors, artists, tags_v2, content_rating
            FROM series
            WHERE id IN ({string.Join(",", ids.Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})
            """;
        cmd.CommandTimeout = 600;
        var facts = new Dictionary<long, HopFacts>(ids.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            facts[reader.GetInt64(0)] = new HopFacts(
                GetString(reader, 1) ?? string.Empty,
                GetString(reader, 2),
                ParseStringArray(GetString(reader, 3)),
                ParseStringArray(GetString(reader, 4)),
                ParseHopTags(GetString(reader, 5)),
                GetString(reader, 6));
        }

        return facts;
    }

    /// <summary>Type, synopsis, status, length and rating per series, in one query. Ids missing from the dump are absent.</summary>
    public virtual async Task<IReadOnlyDictionary<long, CatalogueFacts>> GetFactsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0 || !await IsAvailableAsync(ct))
        {
            return new Dictionary<long, CatalogueFacts>();
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, type, description, status, total_chapters, content_rating
            FROM series
            WHERE id IN ({string.Join(",", ids.Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})
            """;
        var facts = new Dictionary<long, CatalogueFacts>(ids.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            facts[reader.GetInt64(0)] = new CatalogueFacts(
                SeriesTypes.Normalize(GetString(reader, 1)),
                GetString(reader, 2),
                MangaBakaProvider.MapStatus(GetString(reader, 3)),
                ParseCount(GetString(reader, 4)),
                GetString(reader, 5));
        }

        return facts;
    }

    internal static IReadOnlyList<HopTag> ParseHopTags(string? tagsV2Json)
    {
        if (string.IsNullOrWhiteSpace(tagsV2Json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(tagsV2Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var tags = new List<HopTag>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var path = element.TryGetProperty("name_path", out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString()
                    : null;
                var separator = path?.IndexOf(" > ", StringComparison.Ordinal) ?? -1;
                tags.Add(new HopTag(
                    name.GetString()!,
                    TagMath.ClassOf(element.TryGetProperty("weight", out var w) && w.ValueKind == JsonValueKind.String
                        ? w.GetString()
                        : null),
                    element.TryGetProperty("is_spoiler", out var sp) && sp.ValueKind == JsonValueKind.True,
                    separator > 0 ? path![..separator] : path,
                    element.TryGetProperty("series_count", out var c) && c.ValueKind == JsonValueKind.Number &&
                        c.TryGetInt32(out var count)
                        ? count
                        : int.MaxValue));
            }

            return tags;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> HydratePicksAsync(
        IReadOnlyList<RankedRecommendationPick> picks,
        IReadOnlyDictionary<long, ReasonSeed> seeds,
        CancellationToken ct = default)
    {
        if (picks.Count == 0 || !await IsAvailableAsync(ct))
        {
            return [];
        }

        using var conn = Open();
        return await HydratePicksAsync(conn, picks, seeds, ct);
    }

    internal static async Task<IReadOnlyList<MangaBakaRecommendation>> HydratePicksAsync(
        SqliteConnection conn,
        IReadOnlyList<RankedRecommendationPick> picks,
        IReadOnlyDictionary<long, ReasonSeed> seeds,
        CancellationToken ct = default)
    {
        if (picks.Count == 0)
        {
            return [];
        }

        var ids = picks.Select(p => p.SeriesId).Distinct().Take(MaxInlineIds).ToList();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, " +
            $"description, status, rating, total_chapters, cover_x250_x1, cover_x250_x2, tags_v2, {ThumbHashSql(conn)} " +
            $"FROM series WHERE id IN ({string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})";
        cmd.CommandTimeout = 600;

        var rows = new Dictionary<long, (
            string Title,
            string? CoverUrl,
            int? Year,
            string? Description,
            SeriesStatus Status,
            double? Rating,
            int? TotalChapters,
            string? ThumbUrl,
            string? ThumbUrlHiDpi,
            string? TagsV2,
            string? ThumbHash)>(ids.Count);
        using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                rows[id] = (
                    GetString(reader, 1) ?? string.Empty,
                    GetString(reader, 2),
                    GetInt(reader, 3),
                    GetString(reader, 4),
                    MangaBakaProvider.MapStatus(GetString(reader, 5)),
                    reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    ParseCount(GetString(reader, 7)),
                    GetString(reader, 8),
                    GetString(reader, 9),
                    GetString(reader, 10),
                    GetString(reader, 11));
            }
        }

        var results = new List<MangaBakaRecommendation>(picks.Count);
        foreach (var pick in picks)
        {
            if (!rows.TryGetValue(pick.SeriesId, out var row))
            {
                continue;
            }

            var feelSeeds = ResolveSeeds(pick.FeelSeedIds, seeds);
            var coReadSeeds = ResolveSeeds(pick.CoReadSeedIds, seeds);
            var feelSeed = ResolveChosen(pick.BalancedFeelSeedId ?? pick.PrimaryFeelSeedId, seeds);
            var coReadSeed = pick.CoRead
                ? ResolveChosen(pick.BalancedCoReadSeedId ?? pick.PrimaryCoReadSeedId, seeds)
                : null;

            results.Add(new MangaBakaRecommendation(
                pick.SeriesId.ToString(CultureInfo.InvariantCulture),
                row.Title,
                row.CoverUrl,
                row.Year,
                row.Description,
                row.Status,
                row.Rating ?? pick.FallbackRating,
                row.TotalChapters,
                pick.MatchedGenres,
                WithoutSpoilerTags(pick.CandidateTags, row.TagsV2).Take(4).ToList(),
                pick.AuthorMatch,
                RelationKind: null,
                RelatedToTitle: null,
                BecauseOfTitle: feelSeed?.Title,
                ThumbUrl: row.ThumbUrl,
                ThumbUrlHiDpi: row.ThumbUrlHiDpi,
                ThumbHash: row.ThumbHash,
                CoRecommended: pick.CoRecommended,
                CoRead: pick.CoRead,
                TasteMatch: pick.TasteMatch,
                FranchiseId: pick.FranchiseId,
                CoReadWithTitle: coReadSeed?.Title,
                BecauseOfId: feelSeed?.Id,
                CoReadWithId: coReadSeed?.Id,
                BecauseOfThumbUrl: feelSeed?.ThumbUrl,
                CoReadWithThumbUrl: coReadSeed?.ThumbUrl,
                FeelSeeds: feelSeeds,
                CoReadSeeds: coReadSeeds)
            {
                LaneFloor = pick.LaneFloor,
            });
        }

        return results;

        static ReasonSeed? ResolveChosen(long? id, IReadOnlyDictionary<long, ReasonSeed> lookup) =>
            id is { } seedId && lookup.TryGetValue(seedId, out var seed) ? seed : null;

        static List<ReasonSeed>? ResolveSeeds(IReadOnlyList<long>? ids, IReadOnlyDictionary<long, ReasonSeed> lookup)
        {
            if (ids is not { Count: > 0 })
            {
                return null;
            }

            List<ReasonSeed>? list = null;
            foreach (var id in ids)
            {
                if (lookup.TryGetValue(id, out var seed))
                {
                    (list ??= new List<ReasonSeed>(ids.Count)).Add(seed);
                }
            }

            return list;
        }
    }

    /// <summary>
    /// What a shortlist needs for each stored id: the canonical work it now is and that work's card.
    /// <para>
    /// Two steps. Canonical ids are resolved with no ceiling (<see cref="ResolveChainsAsync"/>),
    /// because a merged pointer row usually carries no rating of its own and a ceiling there would
    /// drop every merged entry. Only then are the canonical rows hydrated, under the ceiling, in the
    /// same shape as <see cref="GetByIdsAsync"/>, so a null rating is hidden under any ceiling.
    /// </para>
    /// <para>
    /// An id whose chain ends on no row, a removed row or a novel comes back with a null
    /// <see cref="MangaBakaShortlistRow.Item"/>. An id whose canonical row is active but above the
    /// ceiling is left out of the result entirely. A null ceiling hydrates everything. Empty when
    /// no dump is installed.
    /// </para>
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, MangaBakaShortlistRow>> GetShortlistRowsAsync(
        IReadOnlyCollection<long> ids, IReadOnlyList<string>? contentRatings, CancellationToken ct = default)
    {
        var result = new Dictionary<long, MangaBakaShortlistRow>();
        var wanted = ids.Where(id => id > 0).Distinct().Take(MaxInlineIds).ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct))
        {
            return result;
        }

        using var conn = Open();
        var chains = await ResolveChainsAsync(conn, wanted, ct);
        var canonicalIds = chains.Values
            .Where(r => r.State == "active" && r.Type != "novel")
            .Select(r => r.Canonical).Distinct().ToList();
        var items = canonicalIds.Count == 0
            ? new Dictionary<long, MangaBakaRecommendation>()
            : (await GetByIdsAsync(canonicalIds, contentRatings ?? ContentRating.All, ct))
                .ToDictionary(r => long.Parse(r.ProviderId, CultureInfo.InvariantCulture));

        var withAnime = new HashSet<long>();
        if (items.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id FROM series
                WHERE id IN ({string.Join(",", items.Keys.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                  AND (anime_start IS NOT NULL OR anime_end IS NOT NULL)
                """;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                withAnime.Add(reader.GetInt64(0));
            }
        }

        foreach (var id in wanted)
        {
            if (!chains.TryGetValue(id, out var row))
            {
                result[id] = new MangaBakaShortlistRow(id, null, null);
            }
            else if (row.State != "active" || row.Type == "novel")
            {
                result[id] = new MangaBakaShortlistRow(row.Canonical, row.State, null);
            }
            else if (items.TryGetValue(row.Canonical, out var item))
            {
                result[id] = new MangaBakaShortlistRow(
                    row.Canonical, row.State, item, row.Type, withAnime.Contains(row.Canonical));
            }
        }

        return result;
    }

    /// <summary>
    /// The canonical id for each of <paramref name="ids"/>, following <c>merged_with</c> up to five
    /// hops with no ceiling and no hydration, for callers that only need to know which work an id is
    /// now. An id whose chain ends on no row is absent. Empty when no dump is installed.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, long>> ResolveCanonicalIdsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var wanted = ids.Where(id => id > 0).Distinct().ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct))
        {
            return new Dictionary<long, long>();
        }

        using var conn = Open();
        return (await ResolveChainsAsync(conn, wanted, ct)).ToDictionary(x => x.Key, x => x.Value.Canonical);
    }

    /// <summary>Where each id's <c>merged_with</c> chain ends: that row's id, state and type. Chunked by <see cref="MaxInlineIds"/>.</summary>
    private static async Task<Dictionary<long, (long Canonical, string? State, string? Type)>> ResolveChainsAsync(
        SqliteConnection conn, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var rows = new Dictionary<long, (string? State, string? MergedWith, string? Type)>();
        var pending = ids.ToList();
        for (var hop = 0; hop <= 5 && pending.Count > 0; hop++)
        {
            var next = new List<long>();
            foreach (var chunk in pending.Chunk(MaxInlineIds))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT id, state, merged_with, type FROM series
                    WHERE id IN ({string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                    """;
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var row = (State: GetString(reader, 1), MergedWith: GetString(reader, 2), Type: GetString(reader, 3));
                    rows[reader.GetInt64(0)] = row;
                    if (row.State == "merged" &&
                        long.TryParse(row.MergedWith, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target) &&
                        !rows.ContainsKey(target))
                    {
                        next.Add(target);
                    }
                }
            }

            pending = next.Distinct().ToList();
        }

        var result = new Dictionary<long, (long Canonical, string? State, string? Type)>(ids.Count);
        foreach (var id in ids)
        {
            var current = id;
            for (var hop = 0; hop <= 5 && rows.TryGetValue(current, out var row); hop++)
            {
                if (row.State == "merged" &&
                    long.TryParse(row.MergedWith, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target))
                {
                    current = target;
                    continue;
                }

                result[id] = (current, row.State, row.Type);
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// The aggregate score (0–100) for each of <paramref name="ids"/> that has one. Ids the dump
    /// lacks, or holds unscored, are absent from the result.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, double>> GetRatingsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var ratings = new Dictionary<long, double>(ids.Count);
        if (ids.Count == 0)
        {
            return ratings;
        }

        _ratingsUsed.Touch();
        var stamp = DumpStamp();
        var missing = new HashSet<long>();
        lock (_ratingsLock)
        {
            if (_ratingsStamp != stamp)
            {
                _ratings.Clear();
                _ratingsStamp = stamp;
            }

            foreach (var id in ids)
            {
                if (!_ratings.TryGetValue(id, out var known))
                {
                    missing.Add(id);
                }
                else if (known is { } score)
                {
                    ratings[id] = score;
                }
            }
        }

        if (missing.Count == 0)
        {
            return ratings;
        }

        var read = missing.ToDictionary(id => id, _ => (double?)null);
        using (var conn = Open())
        {
            var source = BrowseSource(conn);
            foreach (var chunk in missing.Chunk(MaxInlineIds))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT id, rating FROM {source}
                    WHERE id IN ({string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                      AND rating IS NOT NULL
                    """;
                cmd.CommandTimeout = 600;
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var (id, score) = (reader.GetInt64(0), reader.GetDouble(1));
                    ratings[id] = score;
                    read[id] = score;
                }
            }
        }

        lock (_ratingsLock)
        {
            if (_ratingsStamp == stamp)
            {
                if (_ratings.Count + read.Count > MaxCachedRatings)
                {
                    _ratings.Clear();
                }

                foreach (var (id, score) in read)
                {
                    _ratings[id] = score;
                }
            }
        }

        return ratings;
    }

    /// <summary>
    /// Scores <see cref="GetRatingsAsync"/> has looked up, null for an id the dump lacks or holds unscored,
    /// for the dump file <see cref="_ratingsStamp"/> names. Only the ids asked about, never the whole dump.
    /// </summary>
    private readonly Dictionary<long, double?> _ratings = [];
    private readonly Lock _ratingsLock = new();
    private readonly IdleStamp _ratingsUsed = new();
    private string? _ratingsStamp;
    private const int MaxCachedRatings = 50_000;

    private void ForgetRatingsIfIdle(TimeSpan idleFor)
    {
        if (idleFor > TimeSpan.Zero && _ratingsUsed.Idle < idleFor)
        {
            return;
        }

        lock (_ratingsLock)
        {
            _ratings.Clear();
            _ratings.TrimExcess();
            _ratingsStamp = null;
        }
    }

    /// <summary>
    /// How many of <paramref name="ids"/> carry one of <paramref name="ratings"/> in the dump, by the
    /// same <c>content_rating IN</c> test <see cref="GetByIdsAsync"/> hydrates with, so a count and the
    /// page it describes agree. Reads the dump directly, so it also covers series the vector index
    /// does not hold (unscored titles, novels).
    /// </summary>
    public async Task<int> CountWithinRatingsAsync(
        IReadOnlyList<long> ids, IReadOnlyList<string> ratings, CancellationToken ct = default)
    {
        if (ids.Count == 0 || ratings.Count == 0)
        {
            return 0;
        }

        using var conn = Open();
        var total = 0;
        foreach (var chunk in ids.Chunk(MaxInlineIds))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT COUNT(*) FROM series
                WHERE id IN ({string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                  AND content_rating IN ({string.Join(",", ratings.Select((_, i) => $"$r{i}"))})
                """;
            cmd.CommandTimeout = 600;
            for (var i = 0; i < ratings.Count; i++)
            {
                cmd.Parameters.AddWithValue($"$r{i}", ratings[i]);
            }

            total += Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        return total;
    }

    /// <summary>
    /// The anime range and chapter count for each id that has one, for resolving where an anime
    /// ends on titles that are not in the library. Novels are left out, as in <see cref="GetDetailAsync"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, MangaBakaAnimeCoverage>> GetAnimeCoverageAsync(
        IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<long, MangaBakaAnimeCoverage>();
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, anime_start, anime_end, total_chapters
            FROM series
            WHERE id IN ({string.Join(",", ids.Take(MaxInlineIds).Select(id => id.ToString(CultureInfo.InvariantCulture)))})
              AND (anime_start IS NOT NULL OR anime_end IS NOT NULL)
              AND (type IS NULL OR type <> 'novel')
            """;

        var byId = new Dictionary<long, MangaBakaAnimeCoverage>(ids.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            byId[reader.GetInt64(0)] = new MangaBakaAnimeCoverage(
                GetString(reader, 1), GetString(reader, 2), ParseCount(GetString(reader, 3)));
        }

        return byId;
    }

    /// <summary>
    /// MangaBaka's current global popularity rank (1 = most popular) for each id that has one, read
    /// off the browse table, so unrated, inactive and novel rows the vector index leaves out still
    /// get their rank. Ids without a rank are absent.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, int>> GetPopularityRanksAsync(
        IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var ranks = new Dictionary<long, int>();
        if (ids.Count == 0)
        {
            return ranks;
        }

        using var conn = Open();
        var source = BrowseSource(conn);
        foreach (var chunk in ids.Distinct().Chunk(MaxInlineIds))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT id, popularity_global_current FROM {source} " +
                $"WHERE popularity_global_current >= 1 AND id IN ({string.Join(",", chunk)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ranks[reader.GetInt64(0)] = (int)Math.Min(int.MaxValue, reader.GetInt64(1));
            }
        }

        return ranks;
    }

    /// <summary>
    /// Popularity rank of each series inside <paramref name="maxRank"/> whose anime has aired, read
    /// off <c>anime_start</c>: <c>has_anime</c> alone also marks announced shows nobody could have
    /// watched. The ranks come from the browse table's popularity index and the anime range from
    /// <c>series</c> by id, so this is a few hundred point reads rather than a scan.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, long>> GetAiredAnimeRanksAsync(
        int maxRank, CancellationToken ct = default)
    {
        var ranks = new Dictionary<long, long>();
        if (maxRank < 1)
        {
            return ranks;
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id, b.popularity_global_current
            FROM {BrowseSource(conn)} b JOIN series s ON s.id = b.id
            WHERE b.state = 'active' AND b.type != 'novel' AND b.rating IS NOT NULL
              AND b.cover_raw_url IS NOT NULL AND b.popularity_global_current IS NOT NULL
              AND b.popularity_global_current BETWEEN 1 AND $max
              AND s.anime_start IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$max", maxRank);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ranks[reader.GetInt64(0)] = reader.GetInt64(1);
        }

        return ranks;
    }

    /// <summary>
    /// A catalogue-browse rail for the Discover page: the dump's most-popular / newest /
    /// trending / top-rated titles, independent of the user's library. Each rail is a single
    /// indexed-free full scan (~1.5s), so callers cache the results. Results are deduped by
    /// normalized title (popularity/date data lives on source-linked rows, not the merged
    /// canonical, and a title can appear as several active rows) keeping the best per the rail's
    /// ordering. Reuses <see cref="MangaBakaRecommendation"/> so the same card/detail/add flow
    /// works — the relation and matched-genre/tag fields are left empty.
    /// </summary>
    /// <param name="releasedSince">Leave out anything first published before this day, or undated.</param>
    /// <remarks>
    /// Saved browse rail snapshots outlive updates under <see cref="SnapshotFormats.Rails"/>; bump
    /// it whenever query ordering, rating filters, or wire trimming changes.
    /// </remarks>
    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetBrowseAsync(
        BrowseFeed feed, int limit, string? genre = null,
        RecommendationFilters? filters = null, CancellationToken ct = default, DateOnly? releasedSince = null)
    {
        if (feed == BrowseFeed.GenreSpotlight && string.IsNullOrWhiteSpace(genre))
        {
            throw new ArgumentException("GenreSpotlight requires a genre.", nameof(genre));
        }

        filters ??= RecommendationFilters.None;

        // Common quality gate: active, real title, has a cover. Every rail also needs a rating
        // (drops the long tail of unscored junk and powers the card's ★ badge). Content rating is
        // bounded only by filters — callers with no per-viewer ceiling (the cached global rails)
        // must pass one explicitly rather than relying on a hardcoded floor here.
        const string baseWhere =
            "state = 'active' AND type != 'novel' " +
            "AND rating IS NOT NULL AND cover_raw_url IS NOT NULL AND title NOT LIKE 'unknown title%'";

        // popularity_global_current / popularity_type_current: 1 = most popular.
        // popularity_global_history_*: rank at that horizon, so history / current > 1 = climbing.
        var (where, orderBy) = feed switch
        {
            // Trending ranks on the *ratio* of two ranks, not their difference, and over a
            // shallow slice of the catalogue. Rank positions are far denser in the tail than at the
            // head, so a plain (history - current) is not a measure of momentum at all: a title
            // drifting 60000 -> 15000 scores 45000 while a genuine mover going 30 -> 10 scores 20,
            // which means the rail could only ever be filled by whatever sat just under the ceiling.
            // In practice that band is dominated by one genre cluster, so the whole rail was too.
            // The ratio is scale-free (it orders identically to the log-rank delta) and the tighter
            // ceiling keeps the comparison inside a band where a rank move means the same thing at
            // both ends of it. Written as a ratio rather than log() because SQLite's math functions
            // are a compile-time option, and the ordering is the same either way.
            //
            // The ratio is taken over the WEEK, and the month and quarter are a gate rather than
            // the measure. A month-wide ratio answers "did this climb at some point in the last
            // month", which keeps a title that spiked three weeks ago and has been sinking ever
            // since: Rebuild World sat 11th on the old sort at 1159 -> 917 over the month while
            // actually falling that week, 895 -> 917. The week is the only leg that says the climb
            // is still happening. The longer legs then have to agree it is a climb and not a blip,
            // which is what stops a one-week bounce inside a long slide from reaching the rail.
            // A null quarter is a title that had no rank a quarter ago, i.e. new, and is judged on
            // the legs that exist rather than dropped.
            //
            // The gate prunes the in-band pool from 975 rows to 307 but does not currently change
            // the head, because anything climbing hard this week is climbing over the month too.
            // That is what a guard looks like when nothing is attacking it; it is kept for the
            // blip case above, which the pool does contain.
            //
            // The ceiling is 1000 rather than the 3000 the month-wide sort used, because a ratio is
            // easier to earn the deeper you sit: 2430 -> 2153 is 277 places and 1.13x, while
            // 58 -> 53 is 5 places and 1.09x. At 3000 that put 8 of the top 12 on titles first
            // published this year, most of them under 25 chapters, at a median rail rank of #1215 —
            // a rail of things nobody can evaluate yet. Measured over the ceilings:
            //
            //   ceiling   pool   safe-only pool   2026 titles in top 12   median rank in rail
            //      3000    782             509                    8/12                  #1215
            //      2000    532             356                    6/12                   #794
            //      1000    307             213                    5/12                   #561
            //       600    205             155                    3/12                   #230
            //       300    111              90                    0/12                   #211
            //
            // 1000 halves the churn without turning the rail into "popular titles that moved a
            // little", which is what 300 produces and which Popular already covers. Below 600 the
            // pool also stops being safe: the rail over-fetches limit * 5 = 100 rows to survive
            // title-dedupe, and a Safe-only viewer has just 90 to draw from at 300.
            BrowseFeed.Trending => (
                baseWhere + " AND popularity_global_current IS NOT NULL " +
                "AND popularity_global_history_1w IS NOT NULL " +
                "AND popularity_global_history_1mo IS NOT NULL " +
                "AND popularity_global_history_1mo >= popularity_global_current " +
                "AND (popularity_global_history_3mo IS NULL " +
                "     OR popularity_global_history_3mo >= popularity_global_current) " +
                "AND popularity_global_current < 1000",
                "CAST(popularity_global_history_1w AS REAL) / popularity_global_current DESC"),
            BrowseFeed.Popular => (
                baseWhere + " AND popularity_global_current IS NOT NULL",
                "popularity_global_current ASC"),
            BrowseFeed.New => (
                baseWhere + " AND published_start_date IS NOT NULL AND published_start_date <= $today",
                "published_start_date DESC"),
            BrowseFeed.TopRated => (
                baseWhere + " AND popularity_global_current IS NOT NULL AND popularity_global_current < 15000",
                "rating DESC"),
            BrowseFeed.PopularManhwa => (
                baseWhere + " AND type = 'manhwa' AND popularity_type_current IS NOT NULL",
                "popularity_type_current ASC"),
            BrowseFeed.PopularManhua => (
                baseWhere + " AND type = 'manhua' AND popularity_type_current IS NOT NULL",
                "popularity_type_current ASC"),
            // genres is a JSON array of quoted strings; LIKE on the quoted name is an exact
            // membership test (case-insensitive for ASCII, which covers the genre vocabulary).
            BrowseFeed.GenreSpotlight => (
                baseWhere + " AND popularity_global_current IS NOT NULL AND genres LIKE $genre",
                "popularity_global_current ASC"),
            _ => throw new ArgumentOutOfRangeException(nameof(feed), feed, null),
        };

        using var conn = Open();

        // The ids come from the browse table (or series, before the job has backfilled it) in rail
        // order; the card columns are then read from series by id. Over-fetch so title-dedupe still
        // leaves `limit` rows even when filters thin the set.
        var source = BrowseSource(conn);
        var initialTake = Math.Min(limit * 5, limit + 24);
        var ids = await ReadBrowseIdsAsync(conn, source, where, orderBy, feed, genre, filters, releasedSince, initialTake, ct);

        if (ids.Count == 0)
        {
            return [];
        }

        // Hydrate the first limit + 24 ids, and only re-query deeper (up to limit * 5) if title
        // deduplication falls short and more rows exist in the browse table.
        var results = new List<MangaBakaRecommendation>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cards = new Dictionary<long, MangaBakaRecommendation>(ids.Count);
        await HydrateBrowseCardsAsync(conn, ids, feed, cards, ct);

        foreach (var id in ids)
        {
            if (!cards.TryGetValue(id, out var card) || !seen.Add(card.Title.Trim()))
            {
                continue; // first sighting is best per the ORDER BY; skip later duplicates
            }

            results.Add(card);
            if (results.Count >= limit)
            {
                return results;
            }
        }

        if (ids.Count < initialTake || initialTake >= limit * 5)
        {
            return results;
        }

        var fullIds = await ReadBrowseIdsAsync(conn, source, where, orderBy, feed, genre, filters, releasedSince, limit * 5, ct);
        // Walk fullIds from the start so tied sort keys follow the exact same order as a single
        // limit * 5 query, while reusing cards already hydrated during pass 1.
        results.Clear();
        seen.Clear();
        var cursor = 0;
        while (results.Count < limit && cursor < fullIds.Count)
        {
            var chunkSize = Math.Max(32, ((limit - results.Count) * 2) + 16);
            var end = Math.Min(fullIds.Count, cursor + chunkSize);
            var batch = new List<long>(end - cursor);
            for (var i = cursor; i < end; i++)
            {
                if (!cards.ContainsKey(fullIds[i]))
                {
                    batch.Add(fullIds[i]);
                }
            }

            if (batch.Count > 0)
            {
                await HydrateBrowseCardsAsync(conn, batch, feed, cards, ct);
            }

            for (var i = cursor; i < end && results.Count < limit; i++)
            {
                if (!cards.TryGetValue(fullIds[i], out var card) || !seen.Add(card.Title.Trim()))
                {
                    continue;
                }

                results.Add(card);
            }

            cursor = end;
        }

        return results;
    }

    private static async Task<List<long>> ReadBrowseIdsAsync(
        SqliteConnection conn,
        string source,
        string where,
        string orderBy,
        BrowseFeed feed,
        string? genre,
        RecommendationFilters filters,
        DateOnly? releasedSince,
        int take,
        CancellationToken ct)
    {
        var ids = new List<long>(take);
        using var cmd = conn.CreateCommand();
        var filterClause = filters.BuildClause(cmd, source);
        if (releasedSince is { } since)
        {
            filterClause += " AND published_start_date >= $since";
            cmd.Parameters.AddWithValue("$since", since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        cmd.CommandText = $"""
            SELECT id FROM {source}
            WHERE {where}{filterClause}
            ORDER BY {orderBy}, id
            LIMIT $take
            """;
        cmd.Parameters.AddWithValue("$take", take);
        if (feed == BrowseFeed.New)
        {
            cmd.Parameters.AddWithValue("$today", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        else if (feed == BrowseFeed.GenreSpotlight)
        {
            cmd.Parameters.AddWithValue("$genre", $"%\"{genre}\"%");
        }

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    /// <summary>
    /// Collects popularity-ranked candidate ids for multiple genres in a single pass over the browse
    /// table (stopping once every genre reaches <c>limit + 24</c>) and hydrates the deduplicated union
    /// of distinct series once in batch. Any genre that still falls short after title deduplication
    /// falls back to <see cref="GetBrowseAsync"/> for its deeper tail.
    /// </summary>
    /// <remarks>
    /// Saved genre rail snapshots outlive updates under <see cref="SnapshotFormats.Rails"/>; bump
    /// it whenever query ordering, rating filters, or wire trimming changes.
    /// </remarks>
    public virtual async Task<IReadOnlyDictionary<string, IReadOnlyList<MangaBakaRecommendation>>> GetGenreBrowseBatchAsync(
        IReadOnlyList<string> genres, int limit, RecommendationFilters? filters = null, CancellationToken ct = default)
    {
        var result = new Dictionary<string, IReadOnlyList<MangaBakaRecommendation>>(genres.Count, StringComparer.OrdinalIgnoreCase);
        if (genres.Count == 0 || limit <= 0)
        {
            return result;
        }

        if (string.IsNullOrEmpty(options.DatabasePath) || !File.Exists(options.DatabasePath))
        {
            foreach (var g in genres)
            {
                result[g] = await GetBrowseAsync(BrowseFeed.GenreSpotlight, limit, g, filters, ct);
            }

            return result;
        }

        filters ??= RecommendationFilters.None;
        const string baseWhere =
            "state = 'active' AND type != 'novel' " +
            "AND rating IS NOT NULL AND cover_raw_url IS NOT NULL AND title NOT LIKE 'unknown title%' " +
            "AND popularity_global_current IS NOT NULL";

        var initialTake = Math.Min(limit * 5, limit + 24);
        var quoted = new string[genres.Count];
        var idsByGenre = new List<long>[genres.Count];
        var active = new List<int>(genres.Count);
        for (var g = 0; g < genres.Count; g++)
        {
            quoted[g] = $"\"{genres[g]}\"";
            idsByGenre[g] = new List<long>(initialTake);
            active.Add(g);
        }

        var distinctIds = new List<long>();
        var distinctSet = new HashSet<long>();

        using var conn = Open();
        var source = BrowseSource(conn);
        using (var cmd = conn.CreateCommand())
        {
            var filterClause = filters.BuildClause(cmd, source);
            cmd.CommandText = $"""
                SELECT id, genres FROM {source}
                WHERE {baseWhere}{filterClause}
                ORDER BY popularity_global_current ASC, id
                """;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var genresJson = GetString(reader, 1);
                if (string.IsNullOrEmpty(genresJson))
                {
                    continue;
                }

                var id = reader.GetInt64(0);
                var matchedAny = false;
                for (var k = active.Count - 1; k >= 0; k--)
                {
                    var g = active[k];
                    if (genresJson.Contains(quoted[g], StringComparison.OrdinalIgnoreCase))
                    {
                        matchedAny = true;
                        var list = idsByGenre[g];
                        list.Add(id);
                        if (list.Count >= initialTake)
                        {
                            active.RemoveAt(k);
                        }
                    }
                }

                if (matchedAny && distinctSet.Add(id))
                {
                    distinctIds.Add(id);
                }

                if (active.Count == 0)
                {
                    break;
                }
            }
        }

        var cards = new Dictionary<long, MangaBakaRecommendation>(distinctIds.Count);
        if (distinctIds.Count > 0)
        {
            foreach (var chunk in distinctIds.Chunk(MaxInlineIds))
            {
                await HydrateBrowseCardsAsync(conn, chunk, BrowseFeed.GenreSpotlight, cards, ct);
            }
        }

        List<string>? shortGenres = null;
        for (var g = 0; g < genres.Count; g++)
        {
            var ids = idsByGenre[g];
            var list = new List<MangaBakaRecommendation>(limit);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (!cards.TryGetValue(id, out var card) || !seen.Add(card.Title.Trim()))
                {
                    continue;
                }

                list.Add(card);
                if (list.Count >= limit)
                {
                    break;
                }
            }

            if (list.Count < limit && ids.Count >= initialTake && initialTake < limit * 5)
            {
                (shortGenres ??= []).Add(genres[g]);
            }
            else
            {
                result[genres[g]] = list;
            }
        }

        if (shortGenres is not null)
        {
            foreach (var g in shortGenres)
            {
                result[g] = await GetBrowseAsync(BrowseFeed.GenreSpotlight, limit, g, filters, ct);
            }
        }

        return result;
    }

    private static async Task HydrateBrowseCardsAsync(
        SqliteConnection conn,
        IReadOnlyCollection<long> ids,
        BrowseFeed feed,
        Dictionary<long, MangaBakaRecommendation> cards,
        CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        using var hydrate = conn.CreateCommand();
        hydrate.CommandText = $"""
            SELECT id, {DisplayTitleSql("series")}, cover_raw_url, year, status, rating, total_chapters, description,
                   cover_x250_x1, cover_x250_x2, popularity_global_current, popularity_global_history_1mo,
                   {ThumbHashSql(conn)}
            FROM series
            WHERE id IN ({string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
            """;
        using var reader = await hydrate.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            cards[id] = new MangaBakaRecommendation(
                id.ToString(CultureInfo.InvariantCulture),
                GetString(reader, 1) ?? string.Empty,
                GetString(reader, 2),
                GetInt(reader, 3),
                GetString(reader, 7),
                MangaBakaProvider.MapStatus(GetString(reader, 4)),
                reader.IsDBNull(5) ? null : reader.GetDouble(5),
                ParseCount(GetString(reader, 6)),
                [], [], false,
                null, null,
                ThumbUrl: GetString(reader, 8),
                ThumbUrlHiDpi: GetString(reader, 9),
                ThumbHash: GetString(reader, 12))
            {
                Climb = feed == BrowseFeed.Trending ? ClimbOf(GetInt(reader, 10), GetInt(reader, 11)) : null,
            };
        }
    }

    /// <summary>Places climbed from a month ago to now; null when either rank is missing or it fell.</summary>
    internal static int? ClimbOf(int? current, int? monthAgo) =>
        current is { } now && monthAgo is { } then && then > now ? then - now : null;

    /// <summary>
    /// Rich detail for one series (full description, categorized tags, cross-links, per-source
    /// ratings, publishers) for the Discover detail card. Follows merged rows to the canonical
    /// entry, same as <see cref="GetAsync"/>. Returns null when the id is unknown.
    /// </summary>
    private readonly ConcurrentDictionary<long, (string Stamp, MangaBakaDetail? Detail)> _detailCache = new();
    private readonly IdleStamp _detailCacheUsed = new();

    /// <summary>Drops cached detail rows when nothing has read them for <paramref name="idleFor"/>.</summary>
    public bool ReleaseDetailCacheIfIdle(TimeSpan idleFor)
    {
        if (_detailCache.IsEmpty || (idleFor > TimeSpan.Zero && _detailCacheUsed.Idle < idleFor))
        {
            return false;
        }

        _detailCache.Clear();
        return true;
    }

    internal int DetailCacheCount => _detailCache.Count;

    public async Task<MangaBakaDetail?> GetDetailAsync(long id, CancellationToken ct = default)
    {
        _detailCacheUsed.Touch();
        var stamp = DumpStamp();
        if (_detailCache.TryGetValue(id, out var cached) && string.Equals(cached.Stamp, stamp, StringComparison.Ordinal))
        {
            return cached.Detail;
        }

        MangaBakaDetail? detail = null;
        using var conn = Open();
        for (var hop = 0; hop < 5; hop++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, state, merged_with, title, native_title, romanized_title, description,
                       cover_raw_url, year, type, status, content_rating, rating,
                       source_anilist_rating_normalized, source_my_anime_list_rating_normalized,
                       source_manga_updates_rating_normalized, source_kitsu_rating_normalized,
                       total_chapters, final_volume, authors, artists, publishers, genres, tags_v2,
                       source_anilist_id, source_my_anime_list_id, source_manga_updates_id, has_anime,
                       anime_start, anime_end, titles, source_kitsu_id
                FROM series
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                break;
            }

            if (GetString(reader, 1) == "merged" && long.TryParse(GetString(reader, 2), out var canonical))
            {
                id = canonical;
                continue;
            }

            if (GetString(reader, 9) == "novel")
            {
                break;
            }

            detail = MapDetail(reader);
            break;
        }

        if (_detailCache.Count >= 64)
        {
            _detailCache.Clear();
        }

        _detailCache[id] = (stamp, detail);
        return detail;
    }

    private static MangaBakaDetail MapDetail(SqliteDataReader reader)
    {
        var id = reader.GetInt64(0);

        var sourceRatings = new List<MangaBakaSourceRating>();
        void AddRating(string source, int ordinal)
        {
            if (!reader.IsDBNull(ordinal))
            {
                sourceRatings.Add(new MangaBakaSourceRating(source, reader.GetDouble(ordinal)));
            }
        }

        AddRating("AniList", 13);
        AddRating("MyAnimeList", 14);
        AddRating("MangaUpdates", 15);
        AddRating("Kitsu", 16);

        var links = new List<MetadataLink> { new("mangabaka", $"https://mangabaka.org/{id}") };
        var aniListId = GetInt(reader, 24);
        if (aniListId is int aniList)
        {
            links.Add(new("anilist", $"https://anilist.co/manga/{aniList}"));
        }

        var malId = GetInt(reader, 25);
        if (malId is int mal)
        {
            links.Add(new("myanimelist", $"https://myanimelist.net/manga/{mal}"));
        }

        var kitsuId = GetInt(reader, 31);
        if (kitsuId is int kitsu)
        {
            links.Add(new("kitsu", $"https://kitsu.app/manga/{kitsu}"));
        }

        if (GetString(reader, 26) is { Length: > 0 } mangaUpdates)
        {
            links.Add(new("mangaupdates", $"https://www.mangaupdates.com/series/{mangaUpdates}"));
        }

        var genres = ParseStringArray(GetString(reader, 22));
        var genreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
        var titles = ParsePrimaryTitles(GetString(reader, 30));

        return new MangaBakaDetail(
            id.ToString(CultureInfo.InvariantCulture),
            titles.EnglishTitle ?? GetString(reader, 3) ?? string.Empty,
            titles.NativeTitle ?? GetString(reader, 4),
            GetString(reader, 5),
            titles.OtherTitles,
            GetString(reader, 6),
            GetString(reader, 7),
            GetInt(reader, 8),
            GetString(reader, 9),
            MangaBakaProvider.MapStatus(GetString(reader, 10)),
            GetString(reader, 11),
            reader.IsDBNull(12) ? null : reader.GetDouble(12),
            sourceRatings,
            ParseCount(GetString(reader, 17)),
            ParseCount(GetString(reader, 18)),
            ParseStringArray(GetString(reader, 19)),
            ParseStringArray(GetString(reader, 20)),
            ParsePublishers(GetString(reader, 21)),
            genres,
            ParseTags(GetString(reader, 23), genreSet),
            links,
            malId,
            aniListId,
            kitsuId,
            GetInt(reader, 27) == 1,
            GetString(reader, 28) ?? string.Empty,
            GetString(reader, 29) ?? string.Empty);
    }

    /// <summary>Publisher entries are objects (<c>{"name","note","type"}</c>); we surface the names.</summary>
    private static IReadOnlyList<string> ParsePublishers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var names = new List<string>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var name = element.ValueKind == JsonValueKind.Object &&
                           element.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()?.Trim()
                    : element.ValueKind == JsonValueKind.String ? element.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }

            return names;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Drops the tags this series marks as spoilers. The flat <c>tags</c> column carries no
    /// spoiler information — MangaBaka only records it per entry in <c>tags_v2</c>, and it is
    /// genuinely per series, not per tag name: across a 4k-series sample 252 names appear both
    /// ways ("Love Triangle" is a spoiler for 140 series and ordinary for 225), so a global
    /// spoiler word list would both over- and under-hide. Names are matched case-insensitively.
    /// <para>
    /// Subtractive rather than rebuilt from <c>tags_v2</c> so the tag set stays exactly what it
    /// was, minus the spoilers. Series with no <c>tags_v2</c> (~4% of the dump) keep every tag —
    /// there is nothing to tell us which are spoilers — as does the API fallback path, which
    /// never returns the column at all.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<string> WithoutSpoilerTags(IReadOnlyList<string> tags, string? tagsV2Json)
    {
        if (tags.Count == 0 || string.IsNullOrWhiteSpace(tagsV2Json))
        {
            return tags;
        }

        HashSet<string> spoilers;
        try
        {
            using var doc = JsonDocument.Parse(tagsV2Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return tags;
            }

            spoilers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Object &&
                    element.TryGetProperty("is_spoiler", out var sp) && sp.ValueKind is JsonValueKind.True &&
                    element.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    spoilers.Add(name.GetString()!);
                }
            }
        }
        catch (JsonException)
        {
            return tags;
        }

        return spoilers.Count == 0 ? tags : [.. tags.Where(t => !spoilers.Contains(t))];
    }

    /// <summary>
    /// Weighted tags from <c>tags_v2</c>: objects with name/weight/is_genre/description. We drop
    /// genre tags (already surfaced separately and as the <c>genres</c> column) and the noisy
    /// <c>unweighted</c> bucket, keeping the core/defining/recurrent/incidental ones the site shows.
    /// </summary>
    private static IReadOnlyList<MangaBakaTag> ParseTags(string? json, HashSet<string> genres)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var tags = new List<MangaBakaTag>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var name = nameEl.GetString()!;
                var weight = element.TryGetProperty("weight", out var w) && w.ValueKind == JsonValueKind.String
                    ? w.GetString()!
                    : "unweighted";
                var isGenre = element.TryGetProperty("is_genre", out var g) &&
                              g.ValueKind is JsonValueKind.True;
                if (isGenre || weight == "unweighted" || genres.Contains(name))
                {
                    continue;
                }

                var description = element.TryGetProperty("description", out var d) &&
                                  d.ValueKind == JsonValueKind.String &&
                                  !string.IsNullOrWhiteSpace(d.GetString())
                    ? d.GetString()
                    : null;
                // MangaBaka hides these behind a blur — they reveal story spoilers.
                var isSpoiler = element.TryGetProperty("is_spoiler", out var sp) &&
                                sp.ValueKind is JsonValueKind.True;
                tags.Add(new MangaBakaTag(name, weight, description, isSpoiler));
            }

            // Present in the site's order: most-relevant buckets first.
            var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["core"] = 0,
                ["defining"] = 1,
                ["recurrent"] = 2,
                ["incidental"] = 3,
            };
            return tags
                .OrderBy(t => order.GetValueOrDefault(t.Weight, 9))
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<long> ParseIdArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<long>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Dump rows for a caller's own library, reduced to the columns a taste profile aggregates over.
    /// <para>
    /// Reads the dump's own <c>series</c> table rather than the in-memory vector index on purpose:
    /// the index only holds active, rated, non-novel rows, and a series the user owns should not
    /// vanish from their own profile because the candidate filter excluded it.
    /// </para>
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, MangaBakaProfileRow>> GetProfileRowsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<long, MangaBakaProfileRow>();
        }

        using var conn = Open();
        var result = new Dictionary<long, MangaBakaProfileRow>(ids.Count);

        // Ids are inlined rather than parameterised (they are longs read out of our own database, so
        // there is nothing to inject) and chunked at the same backstop the credit restriction uses,
        // so a very large library cannot build a statement SQLite refuses to parse.
        foreach (var chunk in ids.Distinct().Chunk(MaxInlineIds))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT id, {DisplayTitleSql("series")}, genres, tags_v2, authors, artists, type, year " +
                $"FROM series WHERE id IN ({string.Join(",", chunk)})";
            cmd.CommandTimeout = 600;

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var genres = ParseStringArray(GetString(reader, 2));
                var genreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
                var id = reader.GetInt64(0);
                result[id] = new MangaBakaProfileRow(
                    id,
                    GetString(reader, 1),
                    genres,
                    // Same parse the detail view uses, so the profile and the series modal agree on
                    // which tags exist and which of them this series marks as spoilers.
                    ParseTags(GetString(reader, 3), genreSet),
                    ParseStringArray(GetString(reader, 4)),
                    ParseStringArray(GetString(reader, 5)),
                    GetString(reader, 6),
                    GetInt(reader, 7));
            }
        }

        return result;
    }

    /// <summary>
    /// The ids among <paramref name="ids"/> that pass <paramref name="filters"/> in SQL. Tags are
    /// not tested here (see <see cref="RecommendationFilters.BuildClause"/>); callers match those
    /// by name.
    /// </summary>
    public virtual async Task<IReadOnlySet<long>> FilterIdsAsync(
        IReadOnlyCollection<long> ids, RecommendationFilters filters, CancellationToken ct = default)
    {
        var passing = new HashSet<long>();
        if (ids.Count == 0)
        {
            return passing;
        }

        using var conn = Open();
        foreach (var chunk in ids.Distinct().Chunk(MaxInlineIds))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT series.id FROM series WHERE series.id IN ({string.Join(",", chunk)})" +
                filters.BuildClause(cmd, "series");
            cmd.CommandTimeout = 600;

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                passing.Add(reader.GetInt64(0));
            }
        }

        return passing;
    }

    /// <summary>
    /// <see cref="FilterIdsAsync"/> with the tags tested too, on each row's own <c>tags_v2</c>, so a tag's
    /// level and subtags count as they do in the vector index.
    /// </summary>
    public async Task<IReadOnlySet<long>> FilterIdsWithTagsAsync(
        IReadOnlyCollection<long> ids, RecommendationFilters filters, CancellationToken ct = default)
    {
        var candidates = await FilterIdsAsync(ids, filters, ct);
        if (candidates.Count == 0 || !filters.NeedsTags)
        {
            return candidates;
        }

        var passing = new HashSet<long>();
        using var conn = Open();
        foreach (var chunk in candidates.Chunk(MaxInlineIds))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT id, genres, tags_v2 FROM series WHERE id IN ({string.Join(",", chunk)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var genres = ParseStringArray(GetString(reader, 1));
                var tags = SeriesEmbeddingIndexer.ParseTags(GetString(reader, 2));
                if (filters.Matches(term => MatchesByName(term, genres, tags)) &&
                    (filters.Tags ?? []).All(wanted =>
                        tags.Any(t => string.Equals(t.Name, wanted, StringComparison.OrdinalIgnoreCase))))
                {
                    passing.Add(reader.GetInt64(0));
                }
            }
        }

        return passing;
    }

    /// <summary>Which provider's manga ids a lookup is keyed on.</summary>
    public enum ExternalSource { AniList, MyAnimeList, Kitsu }

    /// <summary>
    /// External manga id -> canonical MangaBaka id, for the ids that resolve.
    /// <para>
    /// Chunked <c>IN (...)</c> rather than a temp table or a join, because queries open the dump
    /// read-only. Each column has a partial index (<c>mb_ext_*</c> on the browse table), built by
    /// <see cref="MangaBakaDumpService"/> on the staged file at install and backfilled on the live
    /// one at startup, so a chunk is an index lookup rather than a scan.
    /// </para>
    /// Merged rows are followed to their canonical series the same way <see cref="GetAsync"/> does,
    /// and novels are dropped, so a light-novel relation picked up from a provider cannot enter the
    /// recommender as a manga seed.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, long>> GetIdsByExternalIdsAsync(
        ExternalSource source, IReadOnlyCollection<long> externalIds, CancellationToken ct = default)
    {
        var wanted = externalIds.Where(id => id > 0).Distinct().ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct))
        {
            return new Dictionary<long, long>();
        }

        var column = source switch
        {
            ExternalSource.AniList => "source_anilist_id",
            ExternalSource.MyAnimeList => "source_my_anime_list_id",
            ExternalSource.Kitsu => "source_kitsu_id",
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
        };
        var result = new Dictionary<long, long>(wanted.Count);
        var pending = new List<(long External, long SeriesId)>();

        using var conn = Open();
        var table = BrowseSource(conn);
        const int chunkSize = 500;
        for (var offset = 0; offset < wanted.Count; offset += chunkSize)
        {
            var chunk = wanted.Skip(offset).Take(chunkSize).ToList();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT {column}, id, state, merged_with, type
                FROM {table}
                WHERE {column} IN ({string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                """;
            cmd.CommandTimeout = 600;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }

                // The dump stores these as text on some rows and as integers on others.
                var external = reader.GetFieldType(0) == typeof(string)
                    ? long.TryParse(GetString(reader, 0), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
                        ? p : 0
                    : reader.GetInt64(0);
                if (external <= 0)
                {
                    continue;
                }

                var seriesId = reader.GetInt64(1);
                if (GetString(reader, 2) == "merged" && long.TryParse(GetString(reader, 3), out var canonical))
                {
                    pending.Add((external, canonical));
                    continue;
                }

                if (GetString(reader, 4) == "novel")
                {
                    continue;
                }

                result.TryAdd(external, seriesId);
            }
        }

        await FollowMergedAsync(conn, pending, result, chunkSize, ct);
        return result;
    }

    /// <summary>
    /// MangaUpdates slug -> canonical MangaBaka id. <c>source_manga_updates_id</c> is text, so this is a
    /// separate parameterized lookup rather than another column in the numeric one. Slugs are lowercase
    /// base36 and the dump is lowercase apart from a couple of stray rows, so both sides are compared
    /// lowercased, through the expression index <c>mb_ext_mangaupdates</c>. The <c>IS NOT NULL</c> term
    /// is what lets SQLite prove the partial index applies. Keys of the result are lowercase.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<string, long>> GetIdsByMangaUpdatesIdsAsync(
        IReadOnlyCollection<string> slugs, CancellationToken ct = default)
    {
        var wanted = slugs
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
        if (wanted.Count == 0 || !await IsAvailableAsync(ct))
        {
            return new Dictionary<string, long>();
        }

        var result = new Dictionary<string, long>(wanted.Count);
        var pending = new List<(string External, long SeriesId)>();

        using var conn = Open();
        var source = BrowseSource(conn);
        const int chunkSize = 500;
        for (var offset = 0; offset < wanted.Count; offset += chunkSize)
        {
            var chunk = wanted.Skip(offset).Take(chunkSize).ToList();
            using var cmd = conn.CreateCommand();
            var names = new List<string>(chunk.Count);
            for (var i = 0; i < chunk.Count; i++)
            {
                names.Add($"$p{i}");
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            }

            cmd.CommandText = $"""
                SELECT lower(source_manga_updates_id), id, state, merged_with, type
                FROM {source}
                WHERE source_manga_updates_id IS NOT NULL
                  AND lower(source_manga_updates_id) IN ({string.Join(",", names)})
                """;
            cmd.CommandTimeout = 600;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var external = GetString(reader, 0);
                if (string.IsNullOrEmpty(external))
                {
                    continue;
                }

                var seriesId = reader.GetInt64(1);
                if (GetString(reader, 2) == "merged" && long.TryParse(GetString(reader, 3), out var canonical))
                {
                    pending.Add((external, canonical));
                    continue;
                }

                if (GetString(reader, 4) == "novel")
                {
                    continue;
                }

                result.TryAdd(external, seriesId);
            }
        }

        await FollowMergedAsync(conn, pending, result, chunkSize, ct);
        return result;
    }

    private static async Task FollowMergedAsync<TKey>(
        SqliteConnection conn, List<(TKey External, long SeriesId)> pending, Dictionary<TKey, long> result,
        int chunkSize, CancellationToken ct) where TKey : notnull
    {
        for (var hop = 0; hop < 5 && pending.Count > 0; hop++)
        {
            var next = new List<(TKey External, long SeriesId)>();
            var ids = pending.Select(x => x.SeriesId).Distinct().ToList();
            var states = new Dictionary<long, (string? State, string? MergedWith, string? Type)>(ids.Count);
            for (var offset = 0; offset < ids.Count; offset += chunkSize)
            {
                var chunk = ids.Skip(offset).Take(chunkSize).ToList();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT id, state, merged_with, type FROM series
                    WHERE id IN ({string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                    """;
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    states[reader.GetInt64(0)] = (GetString(reader, 1), GetString(reader, 2), GetString(reader, 3));
                }
            }

            foreach (var (external, seriesId) in pending)
            {
                if (result.ContainsKey(external) || !states.TryGetValue(seriesId, out var row))
                {
                    continue;
                }

                if (row.State == "merged" && long.TryParse(row.MergedWith, NumberStyles.Integer, CultureInfo.InvariantCulture, out var canonical))
                {
                    next.Add((external, canonical));
                }
                else if (row.Type != "novel")
                {
                    result.TryAdd(external, seriesId);
                }
            }

            pending = next;
        }
    }

    private SqliteConnection Open()
    {
        // Pooling=False keeps handles off the file so the nightly swap can replace it.
        var conn = OpenStamped(options.DatabasePath);
        _lastOpened.Touch();
        Volatile.Write(ref _openedSinceDrop, 1);
        return conn;
    }

    internal static SqliteConnection OpenStamped(string databasePath)
    {
        var before = TryStampFile(databasePath);
        var conn = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        try
        {
            conn.Open();
        }
        catch
        {
            conn.Dispose();
            throw;
        }

        if (before is not null && TryStampFile(databasePath) is { } after && before == after)
        {
            ConnectionStamps.AddOrUpdate(conn, before);
        }

        return conn;
    }

    internal static async Task<SqliteConnection> OpenStampedAsync(string databasePath, CancellationToken ct)
    {
        var before = TryStampFile(databasePath);
        var conn = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        try
        {
            await conn.OpenAsync(ct);
        }
        catch
        {
            conn.Dispose();
            throw;
        }

        if (before is not null && TryStampFile(databasePath) is { } after && before == after)
        {
            ConnectionStamps.AddOrUpdate(conn, before);
        }

        return conn;
    }

    /// <summary>
    /// <see cref="BuildMatchExpression"/> for the query as typed, OR'd with its Simplified and
    /// Traditional Chinese forms, since the index holds each title in the script it was written in.
    /// </summary>
    internal static string? BuildScriptMatchExpression(string query)
    {
        var expressions = ChineseScript.Variants(query).Select(BuildMatchExpression).OfType<string>().ToList();
        return expressions.Count switch
        {
            0 => null,
            1 => expressions[0],
            _ => string.Join(" OR ", expressions.Select(e => $"({e})")),
        };
    }

    /// <summary>Turns free text into an FTS5 expression: each token quoted, last token as prefix.</summary>
    internal static string? BuildMatchExpression(string query)
    {
        var tokens = SplitTokens(query);
        if (tokens.Count == 0)
        {
            return null;
        }

        return string.Join(" ", tokens.Select((t, i) => i == tokens.Count - 1 ? $"\"{t}\" *" : $"\"{t}\""));
    }

    /// <summary>Allow joined words to match adjacent title words, using the title vocabulary.</summary>
    internal static string? BuildCompoundMatchExpression(string query, FuzzyTermIndex terms)
    {
        var tokens = SplitTokens(query);
        var groups = new List<string>(tokens.Count);
        var expanded = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var suffix = i == tokens.Count - 1 ? " *" : string.Empty;
            var branches = new List<string> { $"\"{tokens[i]}\"{suffix}" };
            var token = CatalogueText.Normalize(tokens[i]);
            // Bound the number of splits, and leave scripts without word separators alone.
            if (token.Length is >= 4 and <= 40 && token.All(char.IsAsciiLetter))
            {
                for (var split = 2; split <= token.Length - 2; split++)
                {
                    var left = token[..split];
                    var right = token[split..];
                    if (terms.Contains(left) && terms.Contains(right))
                    {
                        // A phrase requires adjacency in the same title variant. An AND here
                        // would also find unrelated words scattered through a long title.
                        branches.Add($"\"{left} {right}\"{suffix}");
                        expanded = true;
                    }
                }
            }

            groups.Add($"({string.Join(" OR ", branches)})");
        }

        return expanded ? string.Join(" AND ", groups) : null;
    }

    /// <summary>
    /// The same expression, with each token widened to the spellings it could have been. Null when
    /// nothing was worth respelling, which is the common case and the signal not to run a second
    /// query.
    ///
    /// <para>
    /// The shape is an AND of per-token ORs:
    /// <c>("bersek" OR "berserk") AND ("saga")</c>. That is not cosmetic. Flattening it into one
    /// large OR returns every title containing any spelling of any token, which on a two-word query
    /// is most of the catalogue in popularity order. If this expression ever looks noisy enough to
    /// tidy up, that is the tidy-up to avoid.
    /// </para>
    ///
    /// <para>
    /// The prefix star stays on the original last token and is never applied to an expansion. A
    /// prefix is already a guess about what the user had not finished typing; putting one on a
    /// corrected spelling compounds two guesses.
    /// </para>
    /// </summary>
    internal static string? BuildFuzzyMatchExpression(
        string query, FuzzyTermIndex terms, FuzzyOptions options, out string? correctedQuery)
    {
        correctedQuery = null;
        var tokens = SplitTokens(query);

        // Past a handful of tokens the query is a sentence, the dense channel is the one answering
        // it, and expanding every word just multiplies branches.
        if (tokens.Count == 0 || tokens.Count > options.MaxTokens)
        {
            return null;
        }

        var groups = new List<string>(tokens.Count);
        var corrected = new List<string>(tokens.Count);
        var expandedAny = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var isLast = i == tokens.Count - 1;
            var branches = new List<string> { $"\"{token}\"" };
            if (isLast)
            {
                branches.Add($"\"{token}\" *");
            }

            var expansions = terms.Expand(token, options);
            foreach (var expansion in expansions)
            {
                branches.Add($"\"{expansion.Term}\"");
            }

            if (expansions.Count > 0)
            {
                expandedAny = true;
            }

            // What to *show* is not what to search for. Every expansion goes into the query, because
            // OR-ing a few extra spellings costs nothing and the ranking sorts it out, but the
            // "showing results for" line is a claim about what the user meant and has to be right.
            //
            // Two rules, both learned from being wrong. A token the index already contains was
            // spelled fine, whatever else was worth OR-ing in: "vinland sga" reported itself as
            // "island sea" while correctly returning Vinland Saga. And a token with several
            // candidates at the same edit distance has no single answer, only a most-common one:
            // "sga" is one edit from both "saga" and "sea", and document frequency picks "sea".
            // When either applies the word is left as typed, so the line understates rather than
            // misleads.
            var confident =
                expansions.Count > 0 &&
                terms.DocFrequency(token) == 0 &&
                expansions.Count(e => e.Distance == expansions[0].Distance) == 1;
            corrected.Add(confident ? expansions[0].Term : token);

            groups.Add($"({string.Join(" OR ", branches)})");
        }

        if (!expandedAny)
        {
            return null;
        }

        // Every rewritten token turned out to be a word the index already knows, so there is nothing
        // to tell the user they mistyped even though the widened query may still find more.
        var respelled = string.Join(" ", corrected);
        correctedQuery = string.Equals(respelled, string.Join(" ", tokens), StringComparison.Ordinal)
            ? null
            : respelled;
        return string.Join(" AND ", groups);
    }

    /// <summary>Query text split the way both match builders need it, with FTS5 quoting stripped.</summary>
    private static List<string> SplitTokens(string query) =>
        query
            .Split(' ', '\t', '\r', '\n')
            .Select(t => t.Replace("\"", string.Empty).Trim())
            .Where(t => t.Length > 0)
            .ToList();

    /// <summary>
    /// <c>titles</c> is JSON: <c>[{"title","note","traits":[],"language","is_primary"}, …]</c>, and
    /// every entry carries the language it is written in. The primary <c>en</c> entry becomes the
    /// display title, the primary entry tagged <c>native</c> becomes the original-script title, and
    /// <em>everything else</em> is kept with its language code — primary entries first, then the
    /// non-primary alternate spellings, which is the order they are worth reading in.
    /// <para>
    /// The languages are the point. This used to drop every entry that was neither English nor
    /// native before even looking at <c>is_primary</c>, so a row's Vietnamese, Spanish and Russian
    /// primary titles never reached a <c>Series</c> at all and the only alt titles that survived
    /// were untagged English respellings. They are what a display-language preference and
    /// ComicInfo's <c>LocalizedSeries</c> select from.
    /// </para>
    /// </summary>
    private static (string? EnglishTitle, string? NativeTitle, IReadOnlyList<LocalizedTitle> OtherTitles)
        ParsePrimaryTitles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (null, null, []);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (null, null, []);
            }

            var entries = new List<(string Title, string? Language, bool IsPrimary, bool IsNative)>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                var title = entry.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var language = entry.TryGetProperty("language", out var langEl) && langEl.ValueKind == JsonValueKind.String
                    ? langEl.GetString()?.Trim().ToLowerInvariant()
                    : null;

                entries.Add((
                    title,
                    string.IsNullOrEmpty(language) ? null : language,
                    entry.TryGetProperty("is_primary", out var primaryEl) && primaryEl.ValueKind == JsonValueKind.True,
                    entry.TryGetProperty("traits", out var traitsEl)
                        && traitsEl.ValueKind == JsonValueKind.Array
                        && traitsEl.EnumerateArray().Any(t =>
                            string.Equals(t.GetString(), "native", StringComparison.OrdinalIgnoreCase))));
            }

            var english = entries
                .FirstOrDefault(e => e.IsPrimary && e.Language == "en")
                .Title;

            // A romanization is tagged native too ("ja-Latn"), and it is listed before the real
            // Japanese entry often enough that taking the first native one put a romanization in
            // OriginalTitle — which is the one field that is supposed to be the original script.
            var natives = entries.Where(e => e.IsPrimary && e.IsNative).ToList();
            var native = (natives.FirstOrDefault(e => !IsRomanization(e.Language)).Title
                ?? natives.FirstOrDefault().Title);

            var others = new List<LocalizedTitle>();
            var seen = new HashSet<(string, string?)>();
            foreach (var entry in entries.Where(e => e.IsPrimary).Concat(entries.Where(e => !e.IsPrimary)))
            {
                if (entry.Title == english || entry.Title == native)
                {
                    continue;
                }

                if (seen.Add((entry.Title, entry.Language)))
                {
                    others.Add(new LocalizedTitle(entry.Title, entry.Language));
                }
            }

            return (english, native, others);
        }
        catch (JsonException)
        {
            return (null, null, []);
        }
    }

    /// <summary>Every title in a <c>titles</c> JSON array, primary or not, in any language.</summary>
    private static IEnumerable<string> ParseAllTitles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return doc.RootElement.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("title", out var t) &&
                             t.ValueKind == JsonValueKind.String ? t.GetString() : null)
                .OfType<string>()
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>A BCP-47 code whose script subtag is Latin — MangaBaka's romanizations ("ja-Latn").</summary>
    private static bool IsRomanization(string? language) =>
        language is not null && language.EndsWith("-latn", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Chapter/volume counts are TEXT in the dump and occasionally fractional ("112.5").</summary>
    private static int? ParseCount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            return whole;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fractional)
            ? (int)fractional
            : null;
    }

    private sealed record DumpFileStamp(string Path, long Ticks, long Length);

    private static readonly ConditionalWeakTable<SqliteConnection, DumpFileStamp> ConnectionStamps = new();

    private static readonly ConcurrentDictionary<string, (long Ticks, long Length, bool HasColumn)>
        ThumbHashColumnCache = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, (long Ticks, long Length, string Table)>
        BrowseSourceCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Cached mirror of <see cref="MangaBakaDumpService.BrowseSource"/> keyed by the dump file's
    /// path, length and write time so hot browse and lookup queries do not probe <c>sqlite_master</c>
    /// on every connection open.
    /// </summary>
    internal static string BrowseSource(SqliteConnection conn)
    {
        if (ConnectionStamps.TryGetValue(conn, out var stamp))
        {
            if (BrowseSourceCache.TryGetValue(stamp.Path, out var cached)
                && cached.Ticks == stamp.Ticks && cached.Length == stamp.Length)
            {
                return cached.Table;
            }

            var table = MangaBakaDumpService.BrowseSource(conn);
            if (BrowseSourceCache.Count > 32)
            {
                BrowseSourceCache.Clear();
            }

            BrowseSourceCache[stamp.Path] = (stamp.Ticks, stamp.Length, table);
            return table;
        }

        return MangaBakaDumpService.BrowseSource(conn);
    }

    private static DumpFileStamp? TryStampFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || string.Equals(path, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var info = new FileInfo(path);
        return info.Exists ? new DumpFileStamp(path, info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }

    /// <summary>
    /// <c>cover_raw_thumbhash</c> when this connection's <c>series</c> has it, else a NULL in its
    /// place, so a dump without the column loses the placeholders rather than every card.
    /// </summary>
    internal static string ThumbHashSql(SqliteConnection conn)
    {
        if (ConnectionStamps.TryGetValue(conn, out var stamp))
        {
            if (ThumbHashColumnCache.TryGetValue(stamp.Path, out var cached)
                && cached.Ticks == stamp.Ticks && cached.Length == stamp.Length)
            {
                return cached.HasColumn ? "cover_raw_thumbhash" : "NULL AS cover_raw_thumbhash";
            }

            var hasColumn = ProbeThumbHashColumn(conn);
            if (ThumbHashColumnCache.Count > 32)
            {
                ThumbHashColumnCache.Clear();
            }

            ThumbHashColumnCache[stamp.Path] = (stamp.Ticks, stamp.Length, hasColumn);
            return hasColumn ? "cover_raw_thumbhash" : "NULL AS cover_raw_thumbhash";
        }

        return ProbeThumbHashColumn(conn) ? "cover_raw_thumbhash" : "NULL AS cover_raw_thumbhash";
    }

    private static bool ProbeThumbHashColumn(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM series LIMIT 0";
        using var reader = cmd.ExecuteReader();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), "cover_raw_thumbhash", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// SQL for the display title of <paramref name="alias"/>.series: the primary "en" entry from
    /// its <c>titles</c> JSON when there is one, else the dump's raw <c>title</c> column. Mirrors
    /// <see cref="ParsePrimaryTitles"/> so bulk rails (browse/search/recommendations), which can't
    /// afford to parse JSON in .NET per row of a full-table scan, still show the same title a
    /// single-series fetch would.
    /// </summary>
    internal static string DisplayTitleSql(string alias) => $"""
        COALESCE(
            (SELECT json_extract(je.value, '$.title')
             FROM json_each({alias}.titles) je
             WHERE json_extract(je.value, '$.is_primary') = 1
               AND LOWER(json_extract(je.value, '$.language')) = 'en'
             LIMIT 1),
            {alias}.title)
        """;

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? GetInt(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
