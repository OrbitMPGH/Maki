using Microsoft.Data.Sqlite;

namespace Maki.Metadata.Tests;

/// <summary>
/// Builds a temp SQLite file with the subset of the MangaBaka dump schema that
/// Maki queries (the real dump has ~130 columns; tests only need these).
///
/// <para>
/// Add a column here rather than hand-rolling another fake schema. Two already exist in this test
/// project (see SemanticRecommenderTests and VectorIndexCacheTests) and the split is why
/// GetDetailAsync and GetBrowseAsync went untested for so long: the columns they select were simply
/// absent from the builder every other test used.
/// </para>
/// </summary>
public sealed class DumpDbBuilder : IDisposable
{
    private static readonly Lazy<byte[]> EmptyDumpBytes = new(BuildEmptyDumpBytes);

    private SqliteConnection? _batchConn;
    private SqliteTransaction? _batchTx;

    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"maki-test-{Guid.NewGuid():N}.db");

    public DumpDbBuilder()
    {
        File.WriteAllBytes(Path, EmptyDumpBytes.Value);
    }

    private static byte[] BuildEmptyDumpBytes()
    {
        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"maki-dump-template-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={temp};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA synchronous = OFF;
                    PRAGMA journal_mode = MEMORY;
                    CREATE TABLE series (
                        id INTEGER PRIMARY KEY,
                        state TEXT,
                        merged_with TEXT,
                        title TEXT,
                        native_title TEXT,
                        romanized_title TEXT,
                        titles TEXT,
                        description TEXT,
                        year INTEGER,
                        status TEXT,
                        type TEXT,
                        content_rating TEXT,
                        final_volume TEXT,
                        total_chapters TEXT,
                        authors TEXT,
                        artists TEXT,
                        publishers TEXT,
                        rating REAL,
                        source_anilist_rating_normalized REAL,
                        source_my_anime_list_rating_normalized REAL,
                        source_manga_updates_rating_normalized REAL,
                        source_kitsu_rating_normalized REAL,
                        cover_x250_x1 TEXT,
                        cover_x250_x2 TEXT,
                        cover_raw_thumbhash TEXT,
                        genres TEXT,
                        tags TEXT,
                        tags_v2 TEXT,
                        cover_raw_url TEXT,
                        source_anilist_id INTEGER,
                        source_my_anime_list_id INTEGER,
                        source_kitsu_id INTEGER,
                        source_manga_updates_id TEXT,
                        popularity_global_current INTEGER,
                        popularity_global_history_1w INTEGER,
                        popularity_global_history_1mo INTEGER,
                        popularity_global_history_3mo INTEGER,
                        popularity_type_current INTEGER,
                        published_start_date TEXT,
                        published_end_date TEXT,
                        anime TEXT,
                        has_anime INTEGER,
                        anime_start TEXT,
                        anime_end TEXT,
                        relationships_v2 TEXT,
                        relationships_sequel TEXT,
                        relationships_prequel TEXT,
                        relationships_spin_off TEXT,
                        relationships_side_story TEXT,
                        relationships_main_story TEXT
                    )
                    """;
                cmd.ExecuteNonQuery();
            }

            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Runs multiple <see cref="AddSeries"/> calls on one connection and transaction so bulk seeding
    /// does not open, commit and close SQLite per row.
    /// </summary>
    public IDisposable BeginBatch()
    {
        if (_batchConn is not null)
        {
            throw new InvalidOperationException("A batch is already open.");
        }

        _batchConn = Open();
        _batchTx = _batchConn.BeginTransaction();
        return new BatchScope(this);
    }

    private void EndBatch()
    {
        try
        {
            _batchTx?.Commit();
        }
        finally
        {
            _batchTx?.Dispose();
            _batchTx = null;
            _batchConn?.Dispose();
            _batchConn = null;
        }
    }

    private sealed class BatchScope(DumpDbBuilder owner) : IDisposable
    {
        public void Dispose() => owner.EndBatch();
    }

    public DumpDbBuilder AddSeries(
        long id,
        string title,
        string state = "active",
        string? mergedWith = null,
        string? nativeTitle = null,
        string? romanizedTitle = null,
        string? titlesJson = null,
        string? description = null,
        int? year = null,
        string? status = null,
        string? type = "manga",
        string? contentRating = "safe",
        string? finalVolume = null,
        string? totalChapters = null,
        string? authorsJson = null,
        string? artistsJson = null,
        string? publishersJson = null,
        double? rating = null,
        string? genresJson = null,
        string? tagsJson = null,
        string? tagsV2Json = null,
        string? coverUrl = null,
        int? aniListId = null,
        int? malId = null,
        int? kitsuId = null,
        string? mangaUpdatesId = null,
        int? popularity = null,
        int? popularityHistory1W = null,
        int? popularityHistory1Mo = null,
        int? popularityHistory3Mo = null,
        string? anime = null,
        bool hasAnime = false,
        string? animeStart = null,
        string? animeEnd = null,
        string? relationshipsV2 = null,
        string? sequels = null,
        string? publishedStartDate = null,
        int? popularityType = null)
    {
        var ownsConn = _batchConn is null;
        var conn = _batchConn ?? Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = _batchTx;
            cmd.CommandText = """
            INSERT INTO series (id, state, merged_with, title, native_title, romanized_title, titles,
                description, year, status, type, content_rating, final_volume, total_chapters, authors, artists,
                publishers, rating, genres, tags, tags_v2,
                cover_raw_url, source_anilist_id, source_my_anime_list_id, source_kitsu_id, source_manga_updates_id,
                popularity_global_current, popularity_global_history_1w,
                popularity_global_history_1mo, popularity_global_history_3mo,
                anime, has_anime, anime_start, anime_end,
                relationships_v2, relationships_sequel, published_start_date, popularity_type_current)
            VALUES ($id, $state, $mergedWith, $title, $nativeTitle, $romanizedTitle, $titles,
                $description, $year, $status, $type, $contentRating, $finalVolume, $totalChapters, $authors, $artists,
                $publishers, $rating, $genres, $tags, $tagsV2,
                $coverUrl, $aniListId, $malId, $kitsuId, $mangaUpdatesId, $popularity, $popularityHistory1W,
                $popularityHistory1Mo, $popularityHistory3Mo,
                $anime, $hasAnime, $anime_start, $anime_end,
                $relationshipsV2, $sequels, $publishedStartDate, $popularityType)
            """;
        cmd.Parameters.AddWithValue("$publishedStartDate", (object?)publishedStartDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$popularityType", (object?)popularityType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relationshipsV2", (object?)relationshipsV2 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sequels", (object?)sequels ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$mergedWith", (object?)mergedWith ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$nativeTitle", (object?)nativeTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$romanizedTitle", (object?)romanizedTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$titles", (object?)titlesJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$description", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$type", (object?)type ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$contentRating", (object?)contentRating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$finalVolume", (object?)finalVolume ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$totalChapters", (object?)totalChapters ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$authors", (object?)authorsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$artists", (object?)artistsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$publishers", (object?)publishersJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rating", (object?)rating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$genres", (object?)genresJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tags", (object?)tagsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tagsV2", (object?)tagsV2Json ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$coverUrl", (object?)coverUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$aniListId", (object?)aniListId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$malId", (object?)malId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$kitsuId", (object?)kitsuId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mangaUpdatesId", (object?)mangaUpdatesId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$popularity", (object?)popularity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$popularityHistory1W", (object?)popularityHistory1W ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$popularityHistory1Mo", (object?)popularityHistory1Mo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$popularityHistory3Mo", (object?)popularityHistory3Mo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("anime", (object?)anime ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hasAnime", (object?)(hasAnime ? 1 : 0) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$anime_start", (object?)animeStart ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$anime_end", (object?)animeEnd ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        }
        finally
        {
            if (ownsConn)
            {
                conn.Dispose();
            }
        }
        return this;
    }

    /// <summary>Fills further columns of a row <see cref="AddSeries"/> wrote, such as the other relation lists.</summary>
    public DumpDbBuilder Set(long id, params (string Column, string Value)[] values)
    {
        using var conn = Open();
        foreach (var (column, value) in values)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE series SET {column} = $value WHERE id = $id";
            cmd.Parameters.AddWithValue("$value", value);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        return this;
    }

    /// <summary>Bulk rows to satisfy the dump service's minimum-row-count sanity check.</summary>
    public DumpDbBuilder AddFillerSeries(int count, long startId = 100_000)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO series (id, state, title, type, content_rating) VALUES ($id, 'active', $title, 'manga', 'safe')";
        var id = cmd.CreateParameter();
        id.ParameterName = "$id";
        cmd.Parameters.Add(id);
        var title = cmd.CreateParameter();
        title.ParameterName = "$title";
        cmd.Parameters.Add(title);
        for (var i = 0; i < count; i++)
        {
            id.Value = startId + i;
            title.Value = $"Filler Series {i}";
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return this;
    }

    /// <summary>Builds the same FTS5 index the dump service creates after a download.</summary>
    public DumpDbBuilder BuildSearchIndex()
    {
        using var conn = Open();
        MangaBaka.MangaBakaDumpService.BuildSearchIndex(conn);
        return this;
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={Path};Pooling=False");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public void Dispose()
    {
        _batchTx?.Dispose();
        _batchTx = null;
        _batchConn?.Dispose();
        _batchConn = null;
        // The catalogue cache keeps its snapshot beside the dump.
        foreach (var file in new[] { Path, System.IO.Path.ChangeExtension(Path, ".catalogue"), System.IO.Path.ChangeExtension(Path, ".standings") })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }
}
