using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Embedding;

public class SeriesEmbeddingIndexer(
    MangaBakaDumpOptions dumpOptions,
    EmbeddingOptions options,
    EmbeddingStore store,
    TextEmbedder embedder,
    EmbeddingIndexStatus status,
    ILogger<SeriesEmbeddingIndexer> logger)
{
    // Per forward pass. 32 on CPU, larger on a GPU, which idles between passes at that size.
    private int BatchSize => options.BatchSize;
    private const int SortWindowBatches = 8;
    private const int ProgressEvery = 2048;

    private const string CandidateWhere =
        "state = 'active' AND rating IS NOT NULL " +
        "AND type != 'novel' AND description IS NOT NULL AND length(description) > 20";

    public record IndexResult(int Scanned, int Embedded, int Skipped);

    public async Task<int> CountRecommendableAsync(CancellationToken ct = default)
    {
        if (!File.Exists(dumpOptions.DatabasePath)) return 0;
        try
        {
            using var conn = new SqliteConnection($"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM series WHERE {CandidateWhere}";
            cmd.CommandTimeout = 600;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }
        finally
        {
            // A full scan of the series table that nothing reads again soon.
            PageCache.DropAfterScan(dumpOptions.DatabasePath);
        }
    }

    private int _warming;
    private volatile bool _warmFailed;

    public void WarmRecommendableTotal()
    {
        if (_warmFailed || Interlocked.CompareExchange(ref _warming, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                status.SetTotal(await CountRecommendableAsync());
            }
            catch (Exception ex)
            {
                _warmFailed = true;
                logger.LogDebug(ex, "Recommendable count failed");
            }
            finally { Volatile.Write(ref _warming, 0); }
        });
    }

    public async Task<IndexResult> RunAsync(int? limit = null, CancellationToken ct = default)
    {
        if (!File.Exists(dumpOptions.DatabasePath))
        {
            logger.LogDebug("Embedding index skipped — MangaBaka dump not present");
            return new IndexResult(0, 0, 0);
        }

        status.Begin();
        var scannedDump = false;
        try
        {
            if (!await embedder.EnsureReadyAsync(ct))
            {
                logger.LogWarning("Embedding index skipped — embedder not ready");
                // A server message catalogue key, not display text: this project has no ILocalizer
                // (see AGENTS.md's directory ownership), and EmbeddingIndexStatus.LastError is read
                // by SettingsController and rendered there.
                status.End(0, 0, "install.embeddingModel.notAvailable");
                return new IndexResult(0, 0, 0);
            }

            status.SetPhase("indexing");
            if (limit is null)
            {
                status.SetTotal(await CountRecommendableAsync(ct));
            }

            store.EnsureSchema();
            // Series vectors notice a model change through their hashes; tag names are only ever
            // embedded once, so a full pass under a new model has to throw the old ones away.
            var modelChanged = !string.Equals(
                store.GetModelVersion(), options.ModelVersion, StringComparison.OrdinalIgnoreCase);
            if (limit is null && modelChanged) store.ClearTagVectors();

            var existing = store.GetHashes();
            var tagged = store.GetTaggedIds();

            var scanned = 0;
            var skipped = 0;
            var embedded = 0;
            var nextProgressAt = ProgressEvery;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var pendingIds = new List<long>();
            var pendingHashes = new List<string>();
            var pendingTexts = new List<string>();
            var pendingTags = new List<byte[]>();
            var tagBackfill = new List<(long Id, byte[] Tags)>(); // unchanged text, missing tag row
            var vocab = new Dictionary<int, TagInfo>();
            // Full passes prune afterwards, so remember every candidate we saw. A limited pass
            // only sees a slice and must not prune, so don't pay for the set.
            var candidateIds = limit is null ? new List<long>() : null;

            using var conn = new SqliteConnection($"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            scannedDump = true;

            // The MangaUpdates description is a second, independent plot summary present only in the
            // "full" dump. Where it exists it's the better text to embed (measured: preferring it
            // lifts MRR markedly), so include the column when the dump carries it and fall back to
            // MangaBaka's own description otherwise.
            var hasMangaUpdates = ColumnExists(conn, "series", "source_manga_updates_response_description");
            var muSelect = hasMangaUpdates ? ", source_manga_updates_response_description" : string.Empty;

            using var cmd = conn.CreateCommand();
            // Only embed series we could actually recommend (see CandidateWhere) — matches
            // SemanticRecommender's candidate filter, so no vector is wasted.
            cmd.CommandText =
                $"SELECT id, title, genres, description, tags_v2, publishers{muSelect} FROM series WHERE {CandidateWhere}"
                + (limit is { } n ? $" LIMIT {n}" : string.Empty);
            cmd.CommandTimeout = 600;

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                scanned++;
                var id = reader.GetInt64(0);
                candidateIds?.Add(id);
                var tags = ParseTags(GetString(reader, 4));
                foreach (var t in tags)
                {
                    vocab.TryAdd(t.Id, new TagInfo(t.Name, t.SeriesCount, t.IsSpoiler, t.Category, t.NamePath));
                }

                var tagBlob = TagMath.Pack(tags.Select(t => (t.Id, t.Class)).ToList());
                var mangaUpdates = hasMangaUpdates ? CleanHtml(GetString(reader, 6)) : null;
                var description = mangaUpdates is { Length: > 30 } ? mangaUpdates : GetString(reader, 3);
                // Empty unless the profile asks for facets, in which case it is part of the text and
                // therefore part of the hash, so turning it on re-embeds the catalogue.
                var facets = options.Model.PassageFacets
                    ? BuildFacets(tags, GetString(reader, 5))
                    : string.Empty;
                // The passage prefix is part of the embedded text, so it is inside the hash: adopting
                // a model that wants one re-embeds the catalogue, which is correct, since a passage
                // embedded without it is not comparable to a query embedded with its counterpart.
                var text = options.Model.PassagePrefix + BuildText(GetString(reader, 1), description, facets);
                var hash = Hash(text, tagBlob);
                if (existing.TryGetValue(id, out var stored) && stored == hash)
                {
                    skipped++;
                    if (!tagged.Contains(id))
                    {
                        tagBackfill.Add((id, tagBlob));
                    }

                    continue;
                }

                pendingIds.Add(id);
                pendingHashes.Add(hash);
                pendingTexts.Add(text);
                pendingTags.Add(tagBlob);

                if (pendingTexts.Count >= BatchSize * SortWindowBatches)
                {
                    embedded += Flush(pendingIds, pendingHashes, pendingTexts, pendingTags);
                    status.Report(scanned, embedded);
                    // A threshold, not "embedded % ProgressEvery == 0": the count advances by whole
                    // batches, so an exact-multiple test silently logs nothing at all for any batch
                    // size that doesn't divide ProgressEvery (100 steps straight over 2048).
                    if (embedded >= nextProgressAt)
                    {
                        nextProgressAt = embedded + ProgressEvery;
                        var rate = embedded / Math.Max(elapsed.Elapsed.TotalSeconds, 0.001);
                        logger.LogInformation(
                            "Embedding index progress: {Embedded} embedded, {Skipped} unchanged, {Rate:F0}/s",
                            embedded, skipped, rate);
                    }
                }
            }

            embedded += Flush(pendingIds, pendingHashes, pendingTexts, pendingTags);
            store.UpsertTagsBatch(tagBackfill);
            store.UpsertVocab(vocab);
            EmbedTagNames(vocab, ct);

            if (candidateIds is not null)
            {
                var pruned = store.PruneExcept(candidateIds);
                if (pruned > 0)
                {
                    logger.LogInformation("Embedding index pruned {Pruned} series no longer recommendable", pruned);
                }

                // Reconcile the total against what this pass actually saw — the cached count came
                // from a separate query and can disagree if the dump was swapped in between.
                status.SetTotal(scanned);

                // Only a full pass has re-embedded every row, so only it can say the file is now
                // this model's throughout.
                if (modelChanged)
                {
                    store.SetModelVersion(options.ModelVersion);
                    try
                    {
                        store.Compact();
                    }
                    catch (SqliteException ex)
                    {
                        logger.LogWarning(ex, "Embedding index compaction after the model change failed; the file keeps its old size");
                    }
                }
            }

            status.Report(scanned, embedded);
            logger.LogInformation(
                "Embedding index done: scanned {Scanned}, embedded {Embedded}, unchanged {Skipped}",
                scanned, embedded, skipped);
            status.End(embedded, skipped, null);
            return new IndexResult(scanned, embedded, skipped);
        }
        catch (Exception ex)
        {
            // "Cancelled" is Maki's own word and goes through the catalogue; ex.Message is a raw
            // exception and stays as-is, same rule CoReadInstaller and its siblings follow.
            status.End(0, 0, ex is OperationCanceledException ? "install.embeddingModel.cancelled" : ex.Message);
            throw;
        }
        finally
        {
            if (scannedDump) PageCache.DropAfterScan(dumpOptions.DatabasePath);
        }
    }

    private void EmbedTagNames(IReadOnlyDictionary<int, TagInfo> vocab, CancellationToken ct)
    {
        if (vocab.Count == 0) return;
        var existing = store.GetTagVectorIds();
        var missing = vocab.Where(kv => !existing.Contains(kv.Key)).ToList();
        if (missing.Count == 0) return;
        var embedded = new List<(int Id, float[] Vector)>(missing.Count);
        for (var i = 0; i < missing.Count; i += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = missing.Skip(i).Take(BatchSize).ToList();
            // Tag names are indexed the same way passages are, so they take the same prefix.
            var vectors = embedder.EmbedBatch(batch.Select(kv => options.Model.PassagePrefix + kv.Value.Name).ToList());
            for (var j = 0; j < batch.Count; j++)
            {
                embedded.Add((batch[j].Key, vectors[j]));
            }
        }

        store.UpsertTagVectors(embedded);
        logger.LogInformation("Embedded {Count} tag name(s) for search", embedded.Count);
    }

    private int Flush(List<long> ids, List<string> hashes, List<string> texts, List<byte[]> tags)
    {
        if (texts.Count == 0) return 0;
        var order = Enumerable.Range(0, texts.Count).OrderBy(i => texts[i].Length).ToArray();
        var rows = new List<(long, string, float[])>(texts.Count);
        var tagRows = new List<(long, byte[])>(texts.Count);
        foreach (var chunk in order.Chunk(BatchSize))
        {
            var vectors = embedder.EmbedBatch(chunk.Select(i => texts[i]).ToList());
            for (var j = 0; j < chunk.Length; j++)
            {
                rows.Add((ids[chunk[j]], hashes[chunk[j]], vectors[j]));
                tagRows.Add((ids[chunk[j]], tags[chunk[j]]));
            }
        }

        store.UpsertBatch(rows);
        store.UpsertTagsBatch(tagRows);
        var n = texts.Count;
        ids.Clear();
        hashes.Clear();
        texts.Clear();
        tags.Clear();
        return n;
    }

    internal sealed record ParsedTag(
        int Id, string Name, byte Class, bool IsSpoiler, long SeriesCount, string Category,
        string NamePath = "");

    internal static string RootOf(string namePath)
    {
        var cut = namePath.IndexOf('>');
        return (cut < 0 ? namePath : namePath[..cut]).Trim();
    }

    internal static List<ParsedTag> ParseTags(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var tags = new List<ParsedTag>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return tags;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object ||
                    !el.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id) ||
                    !el.TryGetProperty("name", out var nameProp) || nameProp.GetString() is not { Length: > 0 } name)
                {
                    continue;
                }

                var cls = TagMath.ClassOf(
                    el.TryGetProperty("weight", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null);
                var spoiler = el.TryGetProperty("is_spoiler", out var s) && s.ValueKind == JsonValueKind.True;
                var count = el.TryGetProperty("series_count", out var c) && c.TryGetInt64(out var sc) ? sc : 0;
                var namePath = el.TryGetProperty("name_path", out var np) && np.GetString() is { Length: > 0 } path
                    ? path
                    : string.Empty;
                tags.Add(new ParsedTag(
                    id, name, cls, spoiler, count, namePath.Length == 0 ? string.Empty : RootOf(namePath),
                    namePath));
            }

            return tags;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string BuildText(string? title, string? description, string facets = "")
    {
        var head = string.IsNullOrWhiteSpace(title) ? string.Empty : $"{title}. ";
        var middle = facets.Length == 0 ? string.Empty : facets + " ";
        return head + middle + (description ?? string.Empty);
    }

    private const int FacetTagLimit = 6;

    internal static string BuildFacets(IReadOnlyList<ParsedTag> tags, string? publishersJson)
    {
        var parts = new List<string>(4);

        var demographic = tags
            .Where(t => !t.IsSpoiler && t.Category.Equals("Audience Demographics", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Class)
            .Select(t => t.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        if (demographic.Count > 0)
        {
            parts.Add(string.Join(", ", demographic) + ".");
        }

        var format = tags
            .Where(t => !t.IsSpoiler
                && (t.NamePath.StartsWith("Work Info > Publication Medium", StringComparison.OrdinalIgnoreCase)
                    || t.NamePath.StartsWith("Work Info > Page Layout", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Class)
            .Select(t => t.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();
        if (format.Count > 0)
        {
            parts.Add(string.Join(", ", format) + ".");
        }

        var house = OriginalPublishers(publishersJson);
        if (house.Count > 0)
        {
            parts.Add($"Published by {string.Join(" and ", house)}.");
        }

        // Heaviest first, and among equals the rarer one, so a work's distinguishing tags beat the
        // ones half the catalogue carries. Story categories only: the other roots describe the cast.
        var story = tags
            .Where(t => !t.IsSpoiler && t.Class >= TagMath.Defining && TagMath.IsStoryCategory(t.Category))
            .OrderByDescending(t => t.Class)
            .ThenBy(t => t.SeriesCount)
            .Select(t => t.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(FacetTagLimit)
            .ToList();
        if (story.Count > 0)
        {
            parts.Add(string.Join(", ", story) + ".");
        }

        return string.Join(" ", parts);
    }

    internal static List<string> OriginalPublishers(string? json)
    {
        var names = new List<string>(2);
        if (string.IsNullOrWhiteSpace(json)) return names;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return names;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object
                    || !el.TryGetProperty("type", out var type)
                    || !string.Equals(type.GetString(), "Original", StringComparison.OrdinalIgnoreCase)
                    || !el.TryGetProperty("name", out var name)
                    || name.GetString() is not { Length: > 0 } value
                    || names.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                names.Add(value);
                if (names.Count == 2) break;
            }
        }
        catch (JsonException)
        {
            // Same contract as ParseTags: a row we cannot read contributes no facets.
        }

        return names;
    }

    internal static string? CleanHtml(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var stripped = Regex.Replace(text, "<[^>]+>", " ").Replace("&nbsp;", " ");
        return Regex.Replace(stripped, @"\s+", " ").Trim();
    }

    private static bool ColumnExists(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private string Hash(string text, byte[] tagBlob)
    {
        // The tag blob is part of the hash so tag-only changes (which don't alter the themes
        // clause) still refresh the stored tag row on the next pass.
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(
            options.ModelVersion + "\n" + text + "\n" + Convert.ToHexStringLower(SHA1.HashData(tagBlob))));
        return Convert.ToHexStringLower(bytes);
    }

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
