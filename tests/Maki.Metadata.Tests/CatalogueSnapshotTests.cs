using System.Text;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// The credit and fuzzy-term indexes reload from a snapshot beside the dump. It has to answer
/// exactly as a build would, and give way to a build the moment the dump changes.
/// </summary>
public class CatalogueSnapshotTests : IDisposable
{
    private readonly DumpDbBuilder _db = new();

    public void Dispose() => _db.Dispose();

    private CatalogueIndexCache Cache(ILogger<CatalogueIndexCache>? logger = null) => new(
        new MangaBakaDumpOptions(_db.Path, Path.GetDirectoryName(_db.Path)!),
        logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogueIndexCache>.Instance);

    // The dump sits in the shared temp folder, so only this cache's own temps count; another test may be building beside it.
    private static string[] OwnTemps(CatalogueIndexCache cache) =>
        Directory.GetFiles(Path.GetDirectoryName(cache.SnapshotPath)!, Path.GetFileName(cache.SnapshotPath) + ".*.tmp");

    private void Seed() => _db
        .AddSeries(1, "Berserk", authorsJson: """["Kentaro Miura"]""", artistsJson: """["Kentaro Miura"]""",
            publishersJson: """[{"name": "Hakusensha", "type": "Original"}]""", popularity: 4)
        .AddSeries(2, "Uzumaki", authorsJson: """["Junji Ito", "Anthology"]""", publishersJson: """["Shogakukan"]""", popularity: 9)
        .AddSeries(3, "Gyo", authorsJson: """["Itō Junji"]""", popularity: 40)
        .AddSeries(4, "Vagabond", authorsJson: """["Takehiko Inoue"]""", publishersJson: """[{"name": "Kodansha"}]""")
        .BuildSearchIndex();

    private static string Fingerprint(CatalogueIndexes indexes)
    {
        var sb = new StringBuilder();
        var credits = indexes.Credits;
        sb.Append(credits.NameCount).Append('/').Append(credits.PairCount).Append('/').Append(credits.MaxSeriesId).Append('\n');
        for (var name = 0; name < credits.NameCount; name++)
        {
            sb.Append(credits.NameAt(name)).Append(':').AppendJoin(',', credits.WorksOf(name))
                .Append(':').AppendJoin(',', credits.RoleLabelsAt(name)).Append('\n');
        }

        foreach (var query in new[] { "ito", "Junji", "miura", "kodan", "zz" })
        {
            sb.AppendJoin(',', credits.Suggest(query, CreditRole.Any, 10).Select(m => $"{m.NameId}:{m.Distance}:{m.WorkCount}")).Append('\n');
        }

        var terms = indexes.Terms;
        sb.Append(terms.TermCount).Append('|');
        foreach (var token in new[] { "berserk", "bersrek", "uzumaki", "vagabnd", "gyo" })
        {
            sb.Append(terms.DocFrequency(token)).Append(':')
                .AppendJoin(',', terms.Expand(token, FuzzyOptions.Default).Select(e => $"{e.Term}/{e.Distance}/{e.DocFrequency}")).Append('|');
        }

        return sb.ToString();
    }

    [Fact]
    public async Task A_fresh_cache_reads_the_snapshot_and_answers_as_the_build_did()
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;
        Assert.True(File.Exists(first.SnapshotPath));

        var logger = new RecordingLogger();
        var reloaded = (await Cache(logger).GetAsync())!;

        Assert.Contains(logger.Messages, m => m.Contains("from their snapshot"));
        Assert.DoesNotContain(logger.Messages, m => m.StartsWith("Built the credit index"));
        Assert.Equal(Fingerprint(built), Fingerprint(reloaded));
    }

    [Fact]
    public async Task A_shared_dump_keeps_its_snapshot_in_the_instance_folder()
    {
        Seed();
        var own = Directory.CreateTempSubdirectory("maki-own-").FullName;
        try
        {
            var cache = new CatalogueIndexCache(
                new MangaBakaDumpOptions(_db.Path, own, Shared: true, SnapshotDirectory: own),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogueIndexCache>.Instance);
            await cache.GetAsync();
            await cache.SnapshotSavedForTest;

            Assert.Equal(own, Path.GetDirectoryName(cache.SnapshotPath));
            Assert.True(File.Exists(cache.SnapshotPath));
            Assert.False(File.Exists(Path.ChangeExtension(_db.Path, ".catalogue")));
        }
        finally
        {
            try { Directory.Delete(own, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task A_built_entry_maps_the_streamed_snapshot_immediately_including_key_order()
    {
        Seed();
        var cache = Cache();
        var built = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        var published = (await cache.GetAsync())!;
        var reloaded = (await Cache().GetAsync())!;

        Assert.Same(built, published);
        Assert.True(built.Credits.IsMapped);
        Assert.True(built.Credits.IsKeyOrderMapped);
        Assert.True(built.Terms.IsMapped);
        Assert.True(reloaded.Credits.IsMapped);
        Assert.True(reloaded.Credits.IsKeyOrderMapped);
        Assert.True(reloaded.Terms.IsMapped);
        Assert.Equal(Fingerprint(built), Fingerprint(reloaded));
    }

    [Fact]
    public async Task Streamed_cold_build_matches_in_memory_build_bytes_and_queries()
    {
        Seed();
        _db.AddSeries(5, "Monster", authorsJson: """["Naoki Urasawa"]""", artistsJson: """["Naoki Urasawa"]""",
            publishersJson: """[{"name": "Shogakukan"}, "Viz Media", "Anthology"]""", popularity: 2)
            .AddSeries(6, "Broken", authorsJson: "{ not json", artistsJson: """["  Kentarou Miura  ", "Anthology"]""", popularity: 15)
            .AddSeries(7, "Unicode", authorsJson: """["  Junji Ito  ", "三浦建太郎"]""", popularity: 25)
            .BuildSearchIndex();

        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db.Path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        var heapCredits = CreditIndex.Build(conn, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var heapTerms = FuzzyTermIndex.Build(conn, MangaBakaDumpService.SearchTableName, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var heapIndexes = new CatalogueIndexes(heapCredits, heapTerms);

        var cache = Cache();
        var streamed = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.True(streamed.Credits.IsMapped);
        Assert.True(streamed.Credits.IsKeyOrderMapped);
        Assert.True(streamed.Terms.IsMapped);
        Assert.Equal(Fingerprint(heapIndexes), Fingerprint(streamed));

        // Verify TryResolve / TryResolveFuzzy / CreditResolver parity across every name and variant.
        for (var i = 0; i < heapCredits.NameCount; i++)
        {
            var name = heapCredits.NameAt(i);
            Assert.True(streamed.Credits.TryResolve(name, CreditRole.Any, out var id));
            Assert.Equal(i, id);
            Assert.Equal(heapCredits.WorksOf(i), streamed.Credits.WorksOf(i));
            Assert.Equal(heapCredits.WorkCountOf(i, CreditRole.Author), streamed.Credits.WorkCountOf(i, CreditRole.Author));
            Assert.Equal(heapCredits.WorkCountOf(i, CreditRole.Artist), streamed.Credits.WorkCountOf(i, CreditRole.Artist));
            Assert.Equal(heapCredits.WorkCountOf(i, CreditRole.Publisher), streamed.Credits.WorkCountOf(i, CreditRole.Publisher));
        }

        Assert.True(streamed.Credits.TryResolve("MIURA Kentaro", CreditRole.Creator, out var miura));
        Assert.True(heapCredits.TryResolve("MIURA Kentaro", CreditRole.Creator, out var heapMiura));
        Assert.Equal(heapMiura, miura);
        Assert.True(streamed.Credits.TryResolveFuzzy("Naoki Urasaw", CreditRole.Author, 1, out var urasawa));
        Assert.True(heapCredits.TryResolveFuzzy("Naoki Urasaw", CreditRole.Author, 1, out var heapUrasawa));
        Assert.Equal(heapUrasawa, urasawa);
        Assert.False(streamed.Credits.TryResolve("Nobody At All", CreditRole.Any, out _));

        // Snapshot payload after the header must be byte-for-byte identical between streamed and heap WriteTo.
        var heapPath = Path.Combine(Path.GetDirectoryName(_db.Path)!, "heap-copy.catalogue");
        var info = new FileInfo(_db.Path);
        var key = $"{SnapshotFile.BuildIdentity}|{info.LastWriteTimeUtc.Ticks}:{info.Length}";
        SnapshotFile.Save(heapPath, CatalogueIndexCache.SnapshotMagic, key, writer =>
        {
            heapCredits.WriteTo(writer);
            heapTerms.WriteTo(writer);
        });
        Assert.Equal(File.ReadAllBytes(heapPath), File.ReadAllBytes(cache.SnapshotPath));
    }

    [Fact]
    public async Task A_legacy_v1_snapshot_is_ignored_and_rebuilt_as_v2()
    {
        Seed();
        var info = new FileInfo(_db.Path);
        var key = $"{SnapshotFile.BuildIdentity}|{info.LastWriteTimeUtc.Ticks}:{info.Length}";
        const ulong legacyV1Magic = 0x3154414345494B4D; // "MKIECAT1"
        var snapPath = Cache().SnapshotPath;
        SnapshotFile.Save(snapPath, legacyV1Magic, key, writer => writer.Write(12345));

        var logger = new RecordingLogger();
        var cache = Cache(logger);
        var built = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.Contains(logger.Messages, m => m.StartsWith("Built the credit index"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("from their snapshot"));
        Assert.True(built.Credits.IsMapped);
        Assert.True(built.Credits.IsKeyOrderMapped);
        Assert.True(built.Credits.TryResolve("Kentaro Miura", CreditRole.Author, out _));

        using var stream = new FileStream(cache.SnapshotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        Assert.Equal(CatalogueIndexCache.SnapshotMagic, reader.ReadUInt64());
    }

    [Fact]
    public async Task An_empty_dump_streams_and_reloads_cleanly()
    {
        _db.AddSeries(1, "No Credits Here");

        var first = Cache();
        var built = (await first.GetAsync())!;
        Assert.True(built.Credits.IsEmpty);
        Assert.Equal(0, built.Credits.MaxSeriesId);
        Assert.True(built.Terms.IsEmpty);
        Assert.False(built.Credits.TryResolve("Anyone", CreditRole.Any, out _));

        var logger = new RecordingLogger();
        var reloaded = (await Cache(logger).GetAsync())!;
        Assert.Contains(logger.Messages, m => m.Contains("from their snapshot"));
        Assert.True(reloaded.Credits.IsEmpty);
        Assert.Equal(0, reloaded.Credits.MaxSeriesId);
        Assert.True(reloaded.Terms.IsEmpty);
    }

    [Fact]
    public async Task An_invalidate_mid_streamed_build_does_not_publish_a_stale_snapshot_or_leave_temps()
    {
        Seed();
        var cache = Cache();
        cache.AfterCreditsBuiltForTest = () =>
        {
            cache.AfterCreditsBuiltForTest = null;
            _db.AddSeries(5, "Monster", authorsJson: """["Naoki Urasawa"]""");
            cache.Invalidate();
        };

        var built = (await cache.GetAsync())!;
        Assert.True(built.Credits.IsMapped);
        Assert.False(cache.IsLoaded);
        Assert.False(File.Exists(cache.SnapshotPath));
        Assert.Empty(OwnTemps(cache));

        var rebuilt = (await cache.GetAsync())!;
        Assert.True(rebuilt.Credits.IsMapped);
        Assert.True(rebuilt.Credits.TryResolve("Naoki Urasawa", CreditRole.Author, out _));
        Assert.True(File.Exists(cache.SnapshotPath));
    }

    [Fact]
    public async Task A_streamed_build_that_fails_part_way_leaves_no_temp_file()
    {
        Seed();
        var cache = Cache();
        cache.AfterCreditsBuiltForTest = () => throw new InvalidOperationException("Simulated failure mid build");

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync());

        Assert.False(File.Exists(cache.SnapshotPath));
        Assert.Empty(OwnTemps(cache));
    }

    [Fact]
    public async Task A_dump_without_search_table_streams_credits_and_empty_terms()
    {
        _db.AddSeries(1, "Berserk", authorsJson: """["  Kentaro Miura  "]""", publishersJson: """["Anthology"]""", popularity: 1);

        var cache = Cache();
        var streamed = (await cache.GetAsync())!;

        Assert.True(streamed.Credits.IsMapped);
        Assert.True(streamed.Credits.IsKeyOrderMapped);
        Assert.True(streamed.Credits.TryResolve("Kentaro Miura", CreditRole.Author, out _));
        Assert.True(streamed.Credits.TryResolve("Anthology", CreditRole.Publisher, out _));
        Assert.False(streamed.Credits.TryResolve("Anthology", CreditRole.Author, out _));
        Assert.True(streamed.Terms.IsEmpty);
    }

    [Fact]
    public async Task A_corrupt_positive_or_negative_max_series_id_is_ignored_and_rebuilt()
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;
        Assert.True(built.Credits.MaxSeriesId > 0);

        var info = new FileInfo(_db.Path);
        var key = $"{SnapshotFile.BuildIdentity}|{info.LastWriteTimeUtc.Ticks}:{info.Length}";

        foreach (var badMax in new long[] { -1L, 999_999L, built.Credits.MaxSeriesId - 1 })
        {
            SnapshotFile.Save(first.SnapshotPath, CatalogueIndexCache.SnapshotMagic, key, writer =>
            {
                WriteValidCreditsWithOverrides(writer, maxSeriesId: badMax);
                FuzzyTermIndex.Empty.WriteTo(writer);
            });

            var logger = new RecordingLogger();
            var rebuilt = (await Cache(logger).GetAsync())!;
            Assert.Contains(logger.Messages, m => m.StartsWith("Built the credit index"));
            Assert.Equal(Fingerprint(built), Fingerprint(rebuilt));
        }
    }

    [Theory]
    [InlineData(0, 99)] // out-of-range keyOrder id
    [InlineData(1, 0)]  // unsorted keyOrder (descending instead of ascending)
    [InlineData(0, 0)]  // duplicate keyOrder entry
    public async Task A_corrupt_key_order_preserving_length_and_trailer_is_ignored_and_rebuilt(int firstId, int secondId)
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;

        var info = new FileInfo(_db.Path);
        var key = $"{SnapshotFile.BuildIdentity}|{info.LastWriteTimeUtc.Ticks}:{info.Length}";
        SnapshotFile.Save(first.SnapshotPath, CatalogueIndexCache.SnapshotMagic, key, writer =>
        {
            WriteValidCreditsWithOverrides(writer, keyOrder: [firstId, secondId]);
            FuzzyTermIndex.Empty.WriteTo(writer);
        });

        var logger = new RecordingLogger();
        var rebuilt = (await Cache(logger).GetAsync())!;
        Assert.Contains(logger.Messages, m => m.StartsWith("Built the credit index"));
        Assert.Equal(Fingerprint(built), Fingerprint(rebuilt));
    }

    [Fact]
    public async Task Non_monotonic_interior_offsets_in_snapshot_are_ignored_and_rebuilt()
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;
        var info = new FileInfo(_db.Path);
        var key = $"{SnapshotFile.BuildIdentity}|{info.LastWriteTimeUtc.Ticks}:{info.Length}";

        // Non-monotonic workOffsets: [0, 2, 1, 2]
        SnapshotFile.Save(first.SnapshotPath, CatalogueIndexCache.SnapshotMagic, key, writer =>
        {
            WriteValidCreditsWithOverrides(writer, workOffsets: [0, 2, 1, 2]);
            FuzzyTermIndex.Empty.WriteTo(writer);
        });
        var logger1 = new RecordingLogger();
        var rebuilt1 = (await Cache(logger1).GetAsync())!;
        Assert.Contains(logger1.Messages, m => m.StartsWith("Built the credit index"));
        Assert.Equal(Fingerprint(built), Fingerprint(rebuilt1));

        // Non-monotonic TextBlob offsets: [0, 3, 1, 3]
        SnapshotFile.Save(first.SnapshotPath, CatalogueIndexCache.SnapshotMagic, key, writer =>
        {
            SnapshotFile.WriteArray<char>(writer, ['a', 'b', 'c']);
            SnapshotFile.WriteArray<int>(writer, [0, 3, 1, 3]);
            FuzzyTermIndex.Empty.WriteTo(writer);
        });
        var logger2 = new RecordingLogger();
        var rebuilt2 = (await Cache(logger2).GetAsync())!;
        Assert.Contains(logger2.Messages, m => m.StartsWith("Built the credit index"));
        Assert.Equal(Fingerprint(built), Fingerprint(rebuilt2));

        // Non-monotonic FuzzyTermIndex lengthStart
        SnapshotFile.Save(first.SnapshotPath, CatalogueIndexCache.SnapshotMagic, key, writer =>
        {
            CreditIndex.Empty.WriteTo(writer);
            SnapshotFile.WriteArray<byte>(writer, "abc"u8);
            SnapshotFile.WriteArray<int>(writer, [0, 3]);
            SnapshotFile.WriteArray<int>(writer, [1]);
            SnapshotFile.WriteArray<uint>(writer, [7u]);
            var badStarts = new int[CatalogueText.MaxComparableLength + 2];
            badStarts[2] = 1;
            badStarts[3] = 0; // goes backwards
            badStarts[^1] = 1;
            SnapshotFile.WriteArray<int>(writer, badStarts);
        });
        var logger3 = new RecordingLogger();
        var rebuilt3 = (await Cache(logger3).GetAsync())!;
        Assert.Contains(logger3.Messages, m => m.StartsWith("Built the credit index"));
        Assert.Equal(Fingerprint(built), Fingerprint(rebuilt3));
    }

    [Fact]
    public void Heap_stream_round_trip_and_native_buffer_bounds_work()
    {
        Seed();
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db.Path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        var credits = CreditIndex.Build(conn, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var terms = FuzzyTermIndex.Build(conn, MangaBakaDumpService.SearchTableName, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            credits.WriteTo(writer);
            terms.WriteTo(writer);
        }

        ms.Position = 0;
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        var restoredCredits = CreditIndex.ReadFrom(reader)!;
        var restoredTerms = FuzzyTermIndex.ReadFrom(reader)!;
        Assert.False(restoredCredits.IsMapped);
        Assert.False(restoredCredits.IsKeyOrderMapped);
        Assert.Equal(Fingerprint(new CatalogueIndexes(credits, terms)), Fingerprint(new CatalogueIndexes(restoredCredits, restoredTerms)));

        using var buf = NativeBuffer.Alloc(8);
        Assert.Equal(2, buf.AsSpan<int>(2).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => buf.AsSpan<int>(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => buf.AsSpan<int>(-1));
    }

    private static void WriteValidCreditsWithOverrides(
        BinaryWriter writer,
        int[]? keyOrder = null,
        int[]? workOffsets = null,
        long? maxSeriesId = null)
    {
        if (workOffsets is not null && workOffsets.Length == 4)
        {
            new TextBlob(["Alpha", "Beta", "Gamma"]).WriteTo(writer);
            new TextBlob(["alpha", "beta", "gamma"]).WriteTo(writer);
            new TextBlob(["alpha", "beta", "gamma"]).WriteTo(writer);
            SnapshotFile.WriteArray<int>(writer, [0, 1, 2]);
            SnapshotFile.WriteArray<CreditRole>(writer, [CreditRole.Author, CreditRole.Author, CreditRole.Author]);
            SnapshotFile.WriteArray<int>(writer, workOffsets);
            SnapshotFile.WriteArray<int>(writer, [10, 20]);
            SnapshotFile.WriteArray<CreditRole>(writer, [CreditRole.Author, CreditRole.Author]);
            writer.Write(maxSeriesId ?? 20L);
            return;
        }

        new TextBlob(["Alpha", "Beta"]).WriteTo(writer);
        new TextBlob(["alpha", "beta"]).WriteTo(writer);
        new TextBlob(["alpha", "beta"]).WriteTo(writer);
        SnapshotFile.WriteArray<int>(writer, keyOrder ?? [0, 1]);
        SnapshotFile.WriteArray<CreditRole>(writer, [CreditRole.Author, CreditRole.Author]);
        SnapshotFile.WriteArray<int>(writer, workOffsets ?? [0, 1, 2]);
        SnapshotFile.WriteArray<int>(writer, [10, 20]);
        SnapshotFile.WriteArray<CreditRole>(writer, [CreditRole.Author, CreditRole.Author]);
        writer.Write(maxSeriesId ?? 20L);
    }

    [Fact]
    public void Native_list_and_paged_list_grow_index_and_dispose_cleanly()
    {
        using var native = new NativeList<int>(2);
        for (var i = 0; i < 5_000; i++)
        {
            native.Add(i * 3);
        }

        Assert.Equal(5_000, native.Count);
        Assert.Equal(14_997, native.AsSpan()[4_999]);
        native.Dispose();
        native.Dispose(); // idempotent
        Assert.Equal(0, native.Count);

        var paged = new PagedList<string>();
        for (var i = 0; i < 9_000; i++)
        {
            paged.Add("s" + i);
        }

        Assert.Equal(9_000, paged.Count);
        Assert.Equal("s8999", paged[8_999]);
        paged[4_096] = "replaced";
        Assert.Equal("replaced", paged[4_096]);
        paged.Clear();
        Assert.Empty(paged);
    }

    [Fact]
    public async Task A_changed_dump_rebuilds_instead_of_reading_the_old_snapshot()
    {
        Seed();
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        _db.AddSeries(5, "Monster", authorsJson: """["Naoki Urasawa"]""");
        File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(1));
        var reloaded = (await Cache().GetAsync())!;

        Assert.True(reloaded.Credits.TryResolve("Naoki Urasawa", CreditRole.Author, out _));
    }

    [Fact]
    public async Task A_damaged_snapshot_is_ignored_and_rebuilt_over()
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;
        var bytes = File.ReadAllBytes(first.SnapshotPath);
        bytes[^12] ^= 0xFF;
        // Replaced rather than written in place: the live cache has the file mapped.
        File.Delete(first.SnapshotPath);
        File.WriteAllBytes(first.SnapshotPath, bytes[..^3]);

        var cache = Cache();
        var rebuilt = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.Equal(Fingerprint(built), Fingerprint(rebuilt));
        Assert.Equal(bytes.Length, new FileInfo(cache.SnapshotPath).Length);
    }

    [Fact]
    public async Task Utf16_dump_and_escaped_or_repeated_publisher_names_match_in_memory_build()
    {
        var dir = Directory.CreateTempSubdirectory("maki-cat-utf16-").FullName;
        var utf16Path = Path.Combine(dir, "mangabaka.db");
        try
        {
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={utf16Path};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA encoding = 'UTF-16le';
                    CREATE TABLE series (
                        id INTEGER PRIMARY KEY,
                        title TEXT NOT NULL,
                        state TEXT NOT NULL DEFAULT 'active',
                        type TEXT NOT NULL DEFAULT 'manga',
                        authors TEXT,
                        artists TEXT,
                        publishers TEXT,
                        popularity_global_current INTEGER
                    );
                    INSERT INTO series (id, title, authors, artists, publishers, popularity_global_current) VALUES
                        (1, 'Berserk', '["\u004Bentaro Miura"]', '["Kentaro Miura"]', '[{"name":"Old","name":"Hakusensha"}]', 4),
                        (2, 'Uzumaki', '["Junji Ito"]', NULL, '[{"name":"Shogakukan"}, "Viz \"Media\""]', 9);
                    CREATE VIRTUAL TABLE maki_search USING fts5(title, tokenize='unicode61 remove_diacritics 2');
                    INSERT INTO maki_search (rowid, title) VALUES (1, 'Berserk'), (2, 'Uzumaki');
                    """;
                cmd.ExecuteNonQuery();
            }

            using var readConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={utf16Path};Mode=ReadOnly;Pooling=False");
            readConn.Open();
            var heapCredits = CreditIndex.Build(readConn, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var heapTerms = FuzzyTermIndex.Build(readConn, MangaBakaDumpService.SearchTableName, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

            var cache = new CatalogueIndexCache(
                new MangaBakaDumpOptions(utf16Path, dir),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogueIndexCache>.Instance);
            var streamed = (await cache.GetAsync())!;

            Assert.True(streamed.Credits.TryResolve("Kentaro Miura", CreditRole.Author | CreditRole.Artist, out _));
            Assert.True(streamed.Credits.TryResolve("Hakusensha", CreditRole.Publisher, out _));
            Assert.False(streamed.Credits.TryResolve("Old", CreditRole.Publisher, out _));
            Assert.True(streamed.Credits.TryResolve("Viz \"Media\"", CreditRole.Publisher, out _));
            Assert.True(streamed.Terms.Contains("berserk"));
            Assert.Equal(Fingerprint(new CatalogueIndexes(heapCredits, heapTerms)), Fingerprint(streamed));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("""{"a":1}""", false)]
    [InlineData(""" "str" """, false)]
    [InlineData("123", false)]
    [InlineData("[]", false)]
    [InlineData("[]", true)]
    [InlineData("""["A"] trailing""", false)]
    [InlineData("""["A", ["B"], {"name":"C"}, "D"]""", false)]
    [InlineData("""[{"name":123},{"name":"A","name":null},{"name":"A","name":"B"}]""", true)]
    [InlineData("""["  ", "\u0020", "  \"A\"  "]""", false)]
    [InlineData("""[{"name":"  \"Pub\"  "}, "  Bare  "]""", true)]
    public void Credit_span_parser_matches_string_reference_parser(string json, bool publishers)
    {
        var expected = (publishers ? CreditIndex.ParsePublisherNames(json) : CreditIndex.ParseNames(json))
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
        var actual = CreditIndex.ParseSpansForTest(Encoding.UTF8.GetBytes(json), publishers);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Credit_span_parser_handles_invalid_utf8_in_escaped_json_strings_without_throwing()
    {
        // Escaped string containing an invalid UTF-8 byte (0xFF): Utf8JsonReader.GetString() throws
        // InvalidOperationException, which must fall back to U+FFFD decoding instead of failing the build.
        byte[] raw = [.. Encoding.UTF8.GetBytes("[\"foo\\\"bar"), 0xFF, .. Encoding.UTF8.GetBytes("\", \"Valid Author\"]")];
        var parsed = CreditIndex.ParseSpansForTest(raw, publishers: false);
        Assert.Equal(["foo\"bar\uFFFD", "Valid Author"], parsed);
    }

    [Fact]
    public async Task Dump_swap_between_concurrent_opens_retries_and_never_mixes_versions()
    {
        Seed();
        var v2Dir = Directory.CreateTempSubdirectory("maki-cat-v2-").FullName;
        var v2Path = Path.Combine(v2Dir, "v2.db");
        try
        {
            using (var v2 = new DumpDbBuilder())
            {
                v2.AddSeries(10, "Chainsaw Man", authorsJson: """["Tatsuki Fujimoto"]""", popularity: 1)
                    .BuildSearchIndex();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                File.Copy(v2.Path, v2Path, overwrite: true);
            }

            var swapped = 0;
            var cache = Cache();
            cache.BeforeFuzzyOpenForTest = () =>
            {
                if (Interlocked.Exchange(ref swapped, 1) == 0)
                {
                    // Simulate a dump swap landing while the concurrent build is active by replacing
                    // the file and bumping its timestamp.
                    File.Copy(v2Path, _db.Path, overwrite: true);
                    File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(2));
                }
            };

            var built = (await cache.GetAsync())!;
            Assert.True(built.Credits.TryResolve("Tatsuki Fujimoto", CreditRole.Author, out _));
            Assert.False(built.Credits.TryResolve("Kentaro Miura", CreditRole.Author, out _));
            Assert.True(built.Terms.Contains("chainsaw"));
            Assert.False(built.Terms.Contains("berserk"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(v2Dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Read_error_from_a_dump_replaced_mid_build_retries_instead_of_giving_up()
    {
        Seed();
        var v2Dir = Directory.CreateTempSubdirectory("maki-cat-v2-").FullName;
        var v2Path = Path.Combine(v2Dir, "v2.db");
        try
        {
            using (var v2 = new DumpDbBuilder())
            {
                v2.AddSeries(10, "Chainsaw Man", authorsJson: """["Tatsuki Fujimoto"]""", popularity: 1)
                    .BuildSearchIndex();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                File.Copy(v2.Path, v2Path, overwrite: true);
            }

            // An overwrite in place under an open reader, as on Linux: the first scan reads a broken
            // file and the stamp has moved; the retry finds the finished replacement.
            var calls = 0;
            var cache = Cache();
            cache.BeforeCreditsScanForTest = () =>
            {
                if (++calls == 1)
                {
                    File.WriteAllBytes(_db.Path, new byte[8192]);
                    File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(2));
                }
                else if (calls == 2)
                {
                    File.Copy(v2Path, _db.Path, overwrite: true);
                    File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(4));
                }
            };

            var built = await cache.GetAsync();
            Assert.NotNull(built);
            Assert.Equal(2, calls);
            Assert.True(built.Credits.TryResolve("Tatsuki Fujimoto", CreditRole.Author, out _));
            Assert.True(built.Terms.Contains("chainsaw"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(v2Dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Credit_scan_failure_drains_concurrent_fuzzy_task_cleanly_and_missing_fuzzy_path_returns_null()
    {
        Assert.Null(FuzzyTermIndex.ScanAndSortFromPath(
            Path.Combine(Path.GetDirectoryName(_db.Path)!, "nonexistent.db"),
            MangaBakaDumpService.SearchTableName,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            CancellationToken.None));

        Seed();
        var cache = Cache();
        var threwOnce = 0;
        cache.BeforeCreditsScanForTest = () =>
        {
            if (Interlocked.Exchange(ref threwOnce, 1) == 0)
            {
                throw new InvalidOperationException("Simulated credit scan failure");
            }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync());

        // Subsequent build after the transient failure succeeds cleanly.
        cache.BeforeCreditsScanForTest = null;
        cache.Invalidate();
        var built = (await cache.GetAsync())!;
        Assert.True(built.Credits.TryResolve("Kentaro Miura", CreditRole.Author, out _));
        Assert.True(built.Terms.Contains("berserk"));
    }

    private sealed class RecordingLogger : ILogger<CatalogueIndexCache>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
