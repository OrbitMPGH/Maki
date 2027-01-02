using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ZstdSharp;

namespace Maki.Metadata.Tests;

public class CompactGraphWireTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-compact-wire-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Coread_compact_round_trip_is_bit_exact_with_sqlite()
    {
        var dbPath = Path.Combine(_dir, "coread-edges.db");
        SeedCoreadDb(dbPath, pairCount: 1500);

        var legacyCache = new CoReadCache(new CoReadOptions(dbPath, _dir), NullLogger<CoReadCache>.Instance);
        var legacy = (await legacyCache.GetAsync())!;

        var wirePath = Path.Combine(_dir, "coread.mkbin");
        CompactGraphWire.EncodeCoreadFromSqlite(dbPath, wirePath);

        var durableDir = Directory.CreateDirectory(Path.Combine(_dir, "coread-durable")).FullName;
        var durableDbPath = Path.Combine(durableDir, "coread-edges.db");
        var durableCache = new CoReadCache(new CoReadOptions(durableDbPath, durableDir), NullLogger<CoReadCache>.Instance);
        var stagedDurable = Path.Combine(durableDir, "staged.mkpairs");

        var decodedPairs = CompactGraphWire.DecodeCoreadToDurable(
            wirePath, stagedDurable, CoReadCache.SnapshotMagic, maxSupportedFormatVersion: 1, minPairs: 100, advertisedPairs: 1500);
        Assert.Equal(1500, decodedPairs);
        await durableCache.SwapDurableAsync(stagedDurable);

        Assert.True(durableCache.HasArtifact);
        Assert.False(File.Exists(durableDbPath));
        Assert.True(File.Exists(durableCache.DurablePath));

        var compact = (await durableCache.GetAsync())!;
        AssertPairGraphsIdentical(legacy, compact);
    }

    [Fact]
    public async Task Reco_compact_round_trip_is_bit_exact_with_sqlite_including_mal_rescaling()
    {
        var dbPath = Path.Combine(_dir, "reco-edges.db");
        SeedRecoDb(dbPath, pairCount: 1200);

        var legacyCache = new RecoGraphCache(new RecoGraphOptions(dbPath, _dir), NullLogger<RecoGraphCache>.Instance);
        var legacy = (await legacyCache.GetAsync())!;

        var wirePath = Path.Combine(_dir, "reco.mkbin");
        CompactGraphWire.EncodeRecoFromSqlite(dbPath, wirePath);

        var durableDir = Directory.CreateDirectory(Path.Combine(_dir, "reco-durable")).FullName;
        var durableDbPath = Path.Combine(durableDir, "reco-edges.db");
        var durableCache = new RecoGraphCache(new RecoGraphOptions(durableDbPath, durableDir), NullLogger<RecoGraphCache>.Instance);
        var stagedDurable = Path.Combine(durableDir, "staged.mkpairs");

        var decodedPairs = CompactGraphWire.DecodeRecoToDurable(
            wirePath, stagedDurable, RecoGraphCache.SnapshotMagic, maxSupportedFormatVersion: 1, minPairs: 100, advertisedPairs: 1200);
        Assert.Equal(1200, decodedPairs);
        await durableCache.SwapDurableAsync(stagedDurable);

        Assert.True(durableCache.HasArtifact);
        Assert.False(File.Exists(durableDbPath));
        var compact = (await durableCache.GetAsync())!;
        AssertPairGraphsIdentical(legacy, compact);
    }

    [Fact]
    public async Task Ease_compact_round_trip_is_bit_exact_with_sqlite()
    {
        var dbPath = Path.Combine(_dir, "ease-table.db");
        SeedEaseDb(dbPath, itemCount: 120, perSeed: 12);

        var legacyCache = new EaseCache(new EaseOptions(dbPath, _dir), NullLogger<EaseCache>.Instance);
        var legacy = (await legacyCache.GetAsync())!;

        var wirePath = Path.Combine(_dir, "ease.mkbin");
        CompactGraphWire.EncodeEaseFromSqlite(dbPath, wirePath);

        var durableDir = Directory.CreateDirectory(Path.Combine(_dir, "ease-durable")).FullName;
        var durableDbPath = Path.Combine(durableDir, "ease-table.db");
        var durableCache = new EaseCache(new EaseOptions(durableDbPath, durableDir), NullLogger<EaseCache>.Instance);
        var stagedDurable = Path.Combine(durableDir, "staged.mkweights");

        var decodedWeights = CompactGraphWire.DecodeEaseToDurable(
            wirePath, stagedDurable, EaseCache.SnapshotMagic, maxSupportedFormatVersion: 1, minWeights: 100, advertisedWeights: 120 * 12);
        Assert.Equal(120 * 12, decodedWeights);
        await durableCache.SwapDurableAsync(stagedDurable);

        Assert.True(durableCache.HasArtifact);
        Assert.False(File.Exists(durableDbPath));
        var compact = (await durableCache.GetAsync())!;

        Assert.Equal(legacy.Count, compact.Count);
        Assert.Equal(legacy.WeightCount, compact.WeightCount);
        for (var id = 1L; id <= 120; id++)
        {
            Assert.True(legacy.TryGetSeed(id, out var sA));
            Assert.True(compact.TryGetSeed(id, out var sB));
            var tA = legacy.TargetsAt(sA);
            var tB = compact.TargetsAt(sB);
            var wA = legacy.WeightsAt(sA);
            var wB = compact.WeightsAt(sB);
            Assert.Equal(tA.Length, tB.Length);
            Assert.Equal(wA.Length, wB.Length);
            for (var i = 0; i < tA.Length; i++)
            {
                Assert.Equal(tA[i], tB[i]);
                Assert.Equal(BitConverter.SingleToInt32Bits(wA[i]), BitConverter.SingleToInt32Bits(wB[i]));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cohorts_compact_round_trip_is_bit_exact_with_sqlite_in_narrow_and_wide_count_modes(bool wideCounts)
    {
        var dbPath = Path.Combine(_dir, wideCounts ? "cohorts-wide.db" : "cohorts-narrow.db");
        var cohortRows = SeedCohortsDb(dbPath, seriesCount: 150, cohortCount: 6, wideCounts: wideCounts);

        var legacyCache = new ReaderCohortCache(new ReaderCohortOptions(dbPath, _dir), NullLogger<ReaderCohortCache>.Instance);
        var legacy = (await legacyCache.GetAsync())!;

        var wirePath = Path.Combine(_dir, wideCounts ? "cohorts-wide.mkbin" : "cohorts-narrow.mkbin");
        CompactGraphWire.EncodeCohortsFromSqlite(dbPath, wirePath);

        var durableDir = Directory.CreateDirectory(Path.Combine(_dir, wideCounts ? "cohorts-wide-dur" : "cohorts-narrow-dur")).FullName;
        var durableDbPath = Path.Combine(durableDir, "reader-cohorts.db");
        var durableCache = new ReaderCohortCache(new ReaderCohortOptions(durableDbPath, durableDir), NullLogger<ReaderCohortCache>.Instance);
        var stagedDurable = Path.Combine(durableDir, "staged.mkcohorts");

        var decodedRows = CompactGraphWire.DecodeCohortsToDurable(
            wirePath, stagedDurable, ReaderCohortCache.SnapshotMagic, maxSupportedFormatVersion: 1, minCohortItems: 50, advertisedCohortItems: cohortRows);
        Assert.Equal(cohortRows, decodedRows);
        await durableCache.SwapDurableAsync(stagedDurable);

        Assert.True(durableCache.HasArtifact);
        Assert.False(File.Exists(durableDbPath));
        var compact = (await durableCache.GetAsync())!;

        Assert.Equal(!wideCounts, compact.IsNarrowCounts);
        Assert.True(compact.IsDictMeans);
        Assert.Equal(legacy.CohortCount, compact.CohortCount);
        Assert.Equal(legacy.Count, compact.Count);
        Assert.Equal(legacy.EntryCount, compact.EntryCount);
        Assert.Equal(legacy.TotalReaders, compact.TotalReaders);
        Assert.Equal(legacy.CompletionP99, compact.CompletionP99);
        Assert.Equal(legacy.CohortReaders, compact.CohortReaders);

        for (var id = 1L; id <= 150; id++)
        {
            Assert.True(legacy.TryGetSlot(id, out var slotA));
            Assert.True(compact.TryGetSlot(id, out var slotB));
            Assert.Equal(legacy.GlobalCompletionsAt(slotA), compact.GlobalCompletionsAt(slotB));
            Assert.Equal(legacy.GlobalRatersAt(slotA), compact.GlobalRatersAt(slotB));
            Assert.Equal(
                MeanBits(legacy.GlobalMeanAt(slotA)),
                MeanBits(compact.GlobalMeanAt(slotB)));

            var eA = legacy.EntriesAt(slotA).ToList();
            var eB = compact.EntriesAt(slotB).ToList();
            Assert.Equal(eA.Count, eB.Count);
            for (var i = 0; i < eA.Count; i++)
            {
                Assert.Equal(eA[i].Cohort, eB[i].Cohort);
                Assert.Equal(eA[i].Completions, eB[i].Completions);
                Assert.Equal(eA[i].Raters, eB[i].Raters);
                Assert.Equal(MeanBits(eA[i].Mean), MeanBits(eB[i].Mean));
            }
        }
    }

    [Fact]
    public async Task All_four_installers_prefer_compact_delete_legacy_db_and_fall_back_when_unsupported()
    {
        // 1) CoRead installer: compact install deletes pre-existing legacy .db, reloads without .db.
        var coreadDir = Directory.CreateDirectory(Path.Combine(_dir, "inst-coread")).FullName;
        var coreadSrc = Path.Combine(_dir, "src-coread.db");
        SeedCoreadDb(coreadSrc, pairCount: 1500);
        var coreadWire = Path.Combine(_dir, "src-coread.mkbin");
        CompactGraphWire.EncodeCoreadFromSqlite(coreadSrc, coreadWire);
        var coreadDbPath = Path.Combine(coreadDir, "coread-edges.db");
        File.Copy(coreadSrc, coreadDbPath);

        var coreadCache = new CoReadCache(new CoReadOptions(coreadDbPath, coreadDir), NullLogger<CoReadCache>.Instance);
        var coreadHandler = MakeCompactHandler(
            new
            {
                pairCount = 1500L,
                seriesCount = 100L,
                userCount = 1000L,
                schemaVersion = 1,
                formatVersion = 1,
                generatedAt = "2026-12-18T00:00:00Z",
                fileName = "coread-edges.db.zst",
                url = "https://example.test/coread-edges.db.zst",
                sizeBytes = 0L,
                uncompressedBytes = 0L,
                sha256 = "",
                uncompressedSha256 = "",
                compact = MakeCompactEntry("coread-edges.mkbin.zst", "https://example.test/coread-edges.mkbin.zst", coreadWire),
            },
            ("https://example.test/coread-edges.mkbin.zst", CompressFile(coreadWire)),
            ("https://example.test/coread-edges.db.zst", CompressFile(coreadSrc)));

        var coreadInstaller = new CoReadInstaller(
            new StubHttpClientFactory(coreadHandler),
            new CoReadOptions(coreadDbPath, coreadDir),
            coreadCache,
            new FakeAppSettings(),
            NullLogger<CoReadInstaller>.Instance);

        var coreadResult = await coreadInstaller.InstallAsync(force: true);
        Assert.True(coreadResult.Installed, coreadResult.Reason);
        Assert.True(File.Exists(coreadCache.DurablePath));
        Assert.False(File.Exists(coreadDbPath));
        Assert.Contains("https://example.test/coread-edges.mkbin.zst", coreadHandler.RequestedUrls);
        Assert.DoesNotContain("https://example.test/coread-edges.db.zst", coreadHandler.RequestedUrls);
        Assert.NotNull(await coreadCache.GetAsync());

        // Unsupported wireVersion falls back to legacy .db.zst and removes stale durable file.
        var coreadLegacyZst = CompressFile(coreadSrc);
        var coreadFallbackHandler = MakeCompactHandler(
            new
            {
                pairCount = 1500L,
                seriesCount = 100L,
                userCount = 1000L,
                schemaVersion = 1,
                formatVersion = 1,
                generatedAt = "2026-12-19T00:00:00Z",
                fileName = "coread-edges.db.zst",
                url = "https://example.test/coread-edges.db.zst",
                sizeBytes = (long)coreadLegacyZst.Length,
                uncompressedBytes = new FileInfo(coreadSrc).Length,
                sha256 = Sha256Hex(coreadLegacyZst),
                uncompressedSha256 = Sha256Hex(File.ReadAllBytes(coreadSrc)),
                compact = MakeCompactEntry("coread-edges.mkbin.zst", "https://example.test/coread-edges.mkbin.zst", coreadWire, wireVersion: 99),
            },
            ("https://example.test/coread-edges.db.zst", coreadLegacyZst));

        var coreadFallbackInstaller = new CoReadInstaller(
            new StubHttpClientFactory(coreadFallbackHandler),
            new CoReadOptions(coreadDbPath, coreadDir),
            coreadCache,
            new FakeAppSettings(),
            NullLogger<CoReadInstaller>.Instance);

        var fallbackResult = await coreadFallbackInstaller.InstallAsync(force: true);
        Assert.True(fallbackResult.Installed, fallbackResult.Reason);
        Assert.True(File.Exists(coreadDbPath));
        Assert.False(File.Exists(coreadCache.DurablePath));
        Assert.Contains("https://example.test/coread-edges.db.zst", coreadFallbackHandler.RequestedUrls);

        // 2) RecoGraph installer
        var recoDir = Directory.CreateDirectory(Path.Combine(_dir, "inst-reco")).FullName;
        var recoSrc = Path.Combine(_dir, "src-reco.db");
        SeedRecoDb(recoSrc, pairCount: 1200);
        var recoWire = Path.Combine(_dir, "src-reco.mkbin");
        CompactGraphWire.EncodeRecoFromSqlite(recoSrc, recoWire);
        var recoDbPath = Path.Combine(recoDir, "reco-edges.db");
        var recoCache = new RecoGraphCache(new RecoGraphOptions(recoDbPath, recoDir), NullLogger<RecoGraphCache>.Instance);
        var recoHandler = MakeCompactHandler(
            new
            {
                pairCount = 1200L,
                seriesCount = 100L,
                reciprocalCount = 400L,
                providers = "anilist,mal",
                schemaVersion = 1,
                formatVersion = 1,
                generatedAt = "2026-12-18T00:00:00Z",
                fileName = "reco-edges.db.zst",
                url = "https://example.test/reco-edges.db.zst",
                sizeBytes = 0L,
                uncompressedBytes = 0L,
                sha256 = "",
                uncompressedSha256 = "",
                compact = MakeCompactEntry("reco-edges.mkbin.zst", "https://example.test/reco-edges.mkbin.zst", recoWire),
            },
            ("https://example.test/reco-edges.mkbin.zst", CompressFile(recoWire)));
        var recoInstaller = new RecoGraphInstaller(
            new StubHttpClientFactory(recoHandler),
            new RecoGraphOptions(recoDbPath, recoDir),
            recoCache,
            new FakeAppSettings(),
            NullLogger<RecoGraphInstaller>.Instance);
        var recoRes = await recoInstaller.InstallAsync(force: true);
        Assert.True(recoRes.Installed, recoRes.Reason);
        Assert.True(File.Exists(recoCache.DurablePath));
        Assert.False(File.Exists(recoDbPath));
        Assert.NotNull(await recoCache.GetAsync());

        // 3) Ease installer (meets MinWeights = 100,000 floor)
        var easeDir = Directory.CreateDirectory(Path.Combine(_dir, "inst-ease")).FullName;
        var easeSrc = Path.Combine(_dir, "src-ease.db");
        SeedEaseDb(easeSrc, itemCount: 2000, perSeed: 50);
        var easeWire = Path.Combine(_dir, "src-ease.mkbin");
        CompactGraphWire.EncodeEaseFromSqlite(easeSrc, easeWire);
        var easeDbPath = Path.Combine(easeDir, "ease-table.db");
        var easeCache = new EaseCache(new EaseOptions(easeDbPath, easeDir), NullLogger<EaseCache>.Instance);
        var easeHandler = MakeCompactHandler(
            new
            {
                weightCount = 100_000L,
                itemCount = 2000L,
                trainingFold = "all",
                trainedReaders = 5000L,
                schemaVersion = 1,
                formatVersion = 1,
                generatedAt = "2026-12-18T00:00:00Z",
                fileName = "ease-table.db.zst",
                url = "https://example.test/ease-table.db.zst",
                sizeBytes = 0L,
                uncompressedBytes = 0L,
                sha256 = "",
                uncompressedSha256 = "",
                compact = MakeCompactEntry("ease-table.mkbin.zst", "https://example.test/ease-table.mkbin.zst", easeWire),
            },
            ("https://example.test/ease-table.mkbin.zst", CompressFile(easeWire)));
        var easeInstaller = new EaseInstaller(
            new StubHttpClientFactory(easeHandler),
            new EaseOptions(easeDbPath, easeDir),
            easeCache,
            new FakeAppSettings(),
            NullLogger<EaseInstaller>.Instance);
        var easeRes = await easeInstaller.InstallAsync(force: true);
        Assert.True(easeRes.Installed, easeRes.Reason);
        Assert.True(File.Exists(easeCache.DurablePath));
        Assert.False(File.Exists(easeDbPath));
        Assert.NotNull(await easeCache.GetAsync());

        // 4) ReaderCohort installer (meets MinCohortItems = 1000 floor)
        var cohortDir = Directory.CreateDirectory(Path.Combine(_dir, "inst-cohorts")).FullName;
        var cohortSrc = Path.Combine(_dir, "src-cohorts.db");
        var cohortRows = SeedCohortsDb(cohortSrc, seriesCount: 500, cohortCount: 6, wideCounts: false);
        Assert.True(cohortRows >= 1000);
        var cohortWire = Path.Combine(_dir, "src-cohorts.mkbin");
        CompactGraphWire.EncodeCohortsFromSqlite(cohortSrc, cohortWire);
        var cohortDbPath = Path.Combine(cohortDir, "reader-cohorts.db");
        var cohortCache = new ReaderCohortCache(new ReaderCohortOptions(cohortDbPath, cohortDir), NullLogger<ReaderCohortCache>.Instance);
        var cohortHandler = MakeCompactHandler(
            new
            {
                cohortItemCount = (long)cohortRows,
                itemCount = 500L,
                cohortCount = 6,
                trainedReaders = 5000L,
                trainingFold = "all",
                schemaVersion = 1,
                formatVersion = 1,
                generatedAt = "2026-12-18T00:00:00Z",
                fileName = "reader-cohorts.db.zst",
                url = "https://example.test/reader-cohorts.db.zst",
                sizeBytes = 0L,
                uncompressedBytes = 0L,
                sha256 = "",
                uncompressedSha256 = "",
                compact = MakeCompactEntry("reader-cohorts.mkbin.zst", "https://example.test/reader-cohorts.mkbin.zst", cohortWire),
            },
            ("https://example.test/reader-cohorts.mkbin.zst", CompressFile(cohortWire)));
        var cohortInstaller = new ReaderCohortInstaller(
            new StubHttpClientFactory(cohortHandler),
            new ReaderCohortOptions(cohortDbPath, cohortDir),
            cohortCache,
            new FakeAppSettings(),
            NullLogger<ReaderCohortInstaller>.Instance);
        var cohortRes = await cohortInstaller.InstallAsync(force: true);
        Assert.True(cohortRes.Installed, cohortRes.Reason);
        Assert.True(File.Exists(cohortCache.DurablePath));
        Assert.False(File.Exists(cohortDbPath));
        Assert.NotNull(await cohortCache.GetAsync());
    }

    [Fact]
    public void Wire_decoder_rejects_corrupt_truncated_trailing_and_wrong_kind_files()
    {
        var dbPath = Path.Combine(_dir, "reject-coread.db");
        SeedCoreadDb(dbPath, pairCount: 200);
        var wirePath = Path.Combine(_dir, "reject-coread.mkbin");
        CompactGraphWire.EncodeCoreadFromSqlite(dbPath, wirePath);
        var original = File.ReadAllBytes(wirePath);

        // Wrong kind (decoding coread wire as reco)
        Assert.Throws<InvalidDataException>(() =>
            CompactGraphWire.DecodeRecoToDurable(wirePath, Path.Combine(_dir, "bad1.mkpairs"), RecoGraphCache.SnapshotMagic, 1, 10, 200));

        // Truncated wire
        var truncPath = Path.Combine(_dir, "trunc.mkbin");
        File.WriteAllBytes(truncPath, original[..^5]);
        Assert.ThrowsAny<Exception>(() =>
            CompactGraphWire.DecodeCoreadToDurable(truncPath, Path.Combine(_dir, "bad2.mkpairs"), CoReadCache.SnapshotMagic, 1, 10, 200));

        // Trailing garbage bytes
        var trailPath = Path.Combine(_dir, "trail.mkbin");
        File.WriteAllBytes(trailPath, [.. original, 0xAB]);
        Assert.Throws<InvalidDataException>(() =>
            CompactGraphWire.DecodeCoreadToDurable(trailPath, Path.Combine(_dir, "bad3.mkpairs"), CoReadCache.SnapshotMagic, 1, 10, 200));

        // Wrong magic
        var badMagic = (byte[])original.Clone();
        badMagic[0] ^= 0xFF;
        var badMagicPath = Path.Combine(_dir, "badmagic.mkbin");
        File.WriteAllBytes(badMagicPath, badMagic);
        Assert.Throws<InvalidDataException>(() =>
            CompactGraphWire.DecodeCoreadToDurable(badMagicPath, Path.Combine(_dir, "bad4.mkpairs"), CoReadCache.SnapshotMagic, 1, 10, 200));

        // Unsupported wireVersion (byte offset 9..10: 8-byte magic + 1-byte kind + 2-byte wireVersion)
        var badVer = (byte[])original.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(9), 99);
        var badVerPath = Path.Combine(_dir, "badver.mkbin");
        File.WriteAllBytes(badVerPath, badVer);
        Assert.ThrowsAny<Exception>(() =>
            CompactGraphWire.DecodeCoreadToDurable(badVerPath, Path.Combine(_dir, "bad5.mkpairs"), CoReadCache.SnapshotMagic, 1, 10, 200));

        // Advertised count mismatch (< 95% of expected)
        Assert.Throws<InvalidOperationException>(() =>
            CompactGraphWire.DecodeCoreadToDurable(wirePath, Path.Combine(_dir, "bad6.mkpairs"), CoReadCache.SnapshotMagic, 1, 10, 500));

        // Below minimum floor
        Assert.Throws<InvalidOperationException>(() =>
            CompactGraphWire.DecodeCoreadToDurable(wirePath, Path.Combine(_dir, "bad7.mkpairs"), CoReadCache.SnapshotMagic, 1, 300, 200));
    }

    [Fact]
    public void Wire_encoder_rejects_reserved_and_fold_limited_databases()
    {
        var easeDb = Path.Combine(_dir, "ease-fold.db");
        SeedEaseDb(easeDb, itemCount: 50, perSeed: 5);
        using (var conn = new SqliteConnection($"Data Source={easeDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE meta SET value = 'train' WHERE key = 'trainingFold'";
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<InvalidOperationException>(() =>
            CompactGraphWire.EncodeEaseFromSqlite(easeDb, Path.Combine(_dir, "ease-fold.mkbin")));

        var cohortDb = Path.Combine(_dir, "cohort-res.db");
        SeedCohortsDb(cohortDb, seriesCount: 50, cohortCount: 3, wideCounts: false);
        using (var conn = new SqliteConnection($"Data Source={cohortDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO meta VALUES ('tasteReserveSpec', 'maki-reserve-v2:1500')";
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<InvalidOperationException>(() =>
            CompactGraphWire.EncodeCohortsFromSqlite(cohortDb, Path.Combine(_dir, "cohort-res.mkbin")));
    }

    [Fact]
    public void PackedTags_narrow_and_wide_are_bit_exact_across_all_tagmath_operations()
    {
        byte[]?[] narrowBlobs =
        [
            null,
            TagMath.Pack([(0, TagMath.Unweighted), (1, TagMath.Incidental), (42, TagMath.Recurrent), (13_106, TagMath.Core)]),
            TagMath.Pack([(10, TagMath.Defining), (42, TagMath.Core), (10, TagMath.Incidental)]),
            [],
        ];

        var narrow = PackedTags.From(narrowBlobs);
        Assert.True(narrow.IsNarrow);
        Assert.True(narrow.IsValid);

        var wideOffsets = new int[narrowBlobs.Length + 1];
        for (var i = 0; i < narrowBlobs.Length; i++)
        {
            wideOffsets[i + 1] = wideOffsets[i] + (narrowBlobs[i]?.Length ?? 0);
        }

        var wideBytes = new byte[wideOffsets[^1]];
        for (var i = 0; i < narrowBlobs.Length; i++)
        {
            narrowBlobs[i]?.CopyTo(wideBytes, wideOffsets[i]);
        }

        var wide = PackedTags.FromWide(wideBytes, wideOffsets);
        Assert.False(wide.IsNarrow);
        Assert.True(wide.IsValid);

        // Out-of-range id triggers wide fallback automatically
        var overflowBlobs = new byte[]?[] { TagMath.Pack([(13_107, TagMath.Core)]) };
        Assert.False(PackedTags.From(overflowBlobs).IsNarrow);

        // Out-of-range class triggers wide fallback automatically
        var badClassBlobs = new byte[]?[] { TagMath.Pack([(5, 5)]) };
        Assert.False(PackedTags.From(badClassBlobs).IsNarrow);

        // Malformed blob length triggers wide fallback automatically
        var malformed = PackedTags.From([new byte[] { 1, 2, 3, 4 }]);
        Assert.False(malformed.IsNarrow);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, malformed[0].ToWideBlob());

        var vocab = new Dictionary<int, TagInfo>
        {
            [0] = new("Zero", 10, false, "Themes", "Themes > Zero"),
            [1] = new("One", 20, false, "Themes", "Themes > One"),
            [10] = new("Ten", 30, false, "Settings", "Settings > Ten"),
            [42] = new("FortyTwo", 5, false, "Themes", "Themes > Sub > FortyTwo"),
            [13_106] = new("Max", 2, false, "Work Info", "Work Info > Max"),
        };
        double Idf(int id) => vocab.TryGetValue(id, out var info) ? Math.Log(1000.0 / info.SeriesCount) : 1.0;
        var tree = TagMath.TagTree.Build(vocab, decay: 0.5, includeSelf: false, activeCount: 1000);
        var profile = TagMath.BuildProfile([(narrowBlobs[1]!, 1.0), (narrowBlobs[2]!, 0.5)], Idf, tree: tree);
        var lookup = TagMath.TagScoreLookup.Build(vocab, 1000, storyBoost: 1.5, formatBoost: 1.2);
        var prepared = lookup.Prepare(profile);

        for (var row = 0; row < narrowBlobs.Length; row++)
        {
            var nSlice = narrow[row];
            var wSlice = wide[row];
            Assert.Equal(wSlice.ToWideBlob(), nSlice.ToWideBlob());
            Assert.Equal(TagMath.Unpack(wSlice), TagMath.Unpack(nSlice));
            Assert.Equal(TagMath.MaxClassOf(wSlice, [10, 42]), TagMath.MaxClassOf(nSlice, [10, 42]));
            Assert.Equal(TagMath.ContainsAny(wSlice, [10, 42], TagMath.Defining), TagMath.ContainsAny(nSlice, [10, 42], TagMath.Defining));
            Assert.Equal(TagMath.ContainsAll(wSlice, [[42], [10]]), TagMath.ContainsAll(nSlice, [[42], [10]]));
            Assert.Equal(
                BitConverter.DoubleToInt64Bits(TagMath.Score(wSlice, profile, Idf)),
                BitConverter.DoubleToInt64Bits(TagMath.Score(nSlice, profile, Idf)));
            Assert.Equal(
                BitConverter.DoubleToInt64Bits(TagMath.Score(wSlice, profile, Idf, tree: tree)),
                BitConverter.DoubleToInt64Bits(TagMath.Score(nSlice, profile, Idf, tree: tree)));
            Assert.Equal(
                BitConverter.DoubleToInt64Bits(TagMath.Score(wSlice, prepared, lookup)),
                BitConverter.DoubleToInt64Bits(TagMath.Score(nSlice, prepared, lookup)));
            Assert.Equal(
                BitConverter.DoubleToInt64Bits(TagMath.Score(wSlice, prepared, lookup, tree: tree)),
                BitConverter.DoubleToInt64Bits(TagMath.Score(nSlice, prepared, lookup, tree: tree)));
        }
    }

    [Fact]
    public async Task PackedGenres_and_PackedTags_narrow_streamed_build_matches_snapshot_rewrite_byte_for_byte()
    {
        var dumpPath = Path.Combine(_dir, "narrow-dump.db");
        var vecPath = Path.Combine(_dir, "narrow-vec.db");
        using (var conn = new SqliteConnection($"Data Source={dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                    status TEXT, year INTEGER, total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, published_start_date TEXT);
                INSERT INTO series VALUES (1,'active',85,'safe','manga','completed',2020,'10','["Drama","Action","Drama"]','["Miura"]','["Miura"]',10,'2020-01-01');
                INSERT INTO series VALUES (2,'active',75,'safe','manhwa','releasing',2021,'20','["Action"]','["Oda"]','[]',20,'2021-01-01');
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new EmbeddingStore(new EmbeddingOptions(_dir, vecPath, _dir, EmbeddingModelProfile.Base));
        store.EnsureSchema();
        store.UpsertBatch([(1L, "h1", [0.5f, 0.5f, 0.5f, 0.5f]), (2L, "h2", [0.2f, 0.8f, 0.1f, 0.0f])]);
        store.UpsertTagsBatch([
            (1L, TagMath.Pack([(5, TagMath.Core), (13_106, TagMath.Defining)])),
            (2L, TagMath.Pack([(0, TagMath.Unweighted), (42, TagMath.Recurrent)])),
        ]);

        var cache = new VectorIndexCache(
            new EmbeddingOptions(_dir, vecPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(dumpPath, _dir),
            NullLogger<VectorIndexCache>.Instance);

        var built = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.Equal([0, 1, 0], built.GenresAt(0).ToArray());
        Assert.True(built.TagsAt(0).IsNarrow);
        Assert.Equal([(5, TagMath.Core), (13_106, TagMath.Defining)], TagMath.Unpack(built.TagsAt(0)));
        Assert.Equal([(0, TagMath.Unweighted), (42, TagMath.Recurrent)], TagMath.Unpack(built.TagsAt(1)));

        string key;
        using (var fs = File.OpenRead(cache.SnapshotPath))
        using (var br = new BinaryReader(fs, Encoding.UTF8))
        {
            Assert.Equal(VectorIndexSnapshot.SnapshotMagic, br.ReadUInt64());
            key = br.ReadString();
        }

        var parts = VectorIndexSnapshot.TryRead(cache.SnapshotPath, key)!;
        Assert.True(parts.Columns.Genres.IsNarrow);
        Assert.True(parts.Columns.Tags.IsNarrow);

        var rewritten = Path.Combine(_dir, "rewritten.vecindex");
        VectorIndexSnapshot.Write(rewritten, key, parts);
        Assert.Equal(File.ReadAllBytes(cache.SnapshotPath), File.ReadAllBytes(rewritten));

        // Wide genre fallback when > 256 genres exist
        var wideGenres = PackedGenres.From([[0, 256, 300], []]);
        Assert.False(wideGenres.IsNarrow);
        Assert.True(wideGenres.IsValid);
        Assert.Equal([0, 256, 300], wideGenres[0].ToArray());
    }

    private static int? MeanBits(float? mean) => mean.HasValue ? BitConverter.SingleToInt32Bits(mean.Value) : null;

    private static void AssertPairGraphsIdentical(PairGraphIndex a, PairGraphIndex b)
    {
        Assert.Equal(a.Count, b.Count);
        Assert.Equal(a.EdgeCount, b.EdgeCount);
        for (var node = 0; node < a.Count; node++)
        {
            Assert.Equal(a.IdAt(node), b.IdAt(node));
            var ea = a.EdgesAt(node);
            var eb = b.EdgesAt(node);
            Assert.Equal(ea.Length, eb.Length);
            for (var i = 0; i < ea.Length; i++)
            {
                Assert.Equal(a.IdAt(ea.Neighbour(i)), b.IdAt(eb.Neighbour(i)));
                Assert.Equal(BitConverter.SingleToInt32Bits(ea.Weight(i)), BitConverter.SingleToInt32Bits(eb.Weight(i)));
            }
        }
    }

    private static void SeedCoreadDb(string path, int pairCount)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, strength REAL NOT NULL, co_readers INTEGER NOT NULL, PRIMARY KEY (a_id, b_id));
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('reserveSpec', 'none'),
                    ('generatedAt', '2026-12-18T00:00:00Z'), ('userCount', '1000');
                """;
            cmd.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO pair VALUES ($a, $b, $s, $c)";
            var pA = ins.Parameters.Add("$a", SqliteType.Integer);
            var pB = ins.Parameters.Add("$b", SqliteType.Integer);
            var pS = ins.Parameters.Add("$s", SqliteType.Real);
            var pC = ins.Parameters.Add("$c", SqliteType.Integer);
            var written = 0;
            for (var a = 1; written < pairCount; a++)
            {
                for (var b = a + 1; b <= a + 30 && written < pairCount; b++)
                {
                    pA.Value = a;
                    pB.Value = b;
                    pS.Value = 0.05 + ((((a * 31) + (b * 17)) % 950) / 1000.0);
                    pC.Value = 5 + (written % 100);
                    ins.ExecuteNonQuery();
                    written++;
                }
            }
        }

        tx.Commit();
    }

    private static void SeedRecoDb(string path, int pairCount)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                    anilist_votes INTEGER NOT NULL, mal_votes INTEGER NOT NULL,
                    reciprocal INTEGER NOT NULL, PRIMARY KEY (a_id, b_id));
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('reserveSpec', 'none'),
                    ('generatedAt', '2026-12-18T00:00:00Z'), ('providers', 'anilist,mal');
                """;
            cmd.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO pair VALUES ($a, $b, $av, $mv, $r)";
            var pA = ins.Parameters.Add("$a", SqliteType.Integer);
            var pB = ins.Parameters.Add("$b", SqliteType.Integer);
            var pAv = ins.Parameters.Add("$av", SqliteType.Integer);
            var pMv = ins.Parameters.Add("$mv", SqliteType.Integer);
            var pR = ins.Parameters.Add("$r", SqliteType.Integer);
            var written = 0;
            for (var a = 1; written < pairCount; a++)
            {
                for (var b = a + 1; b <= a + 25 && written < pairCount; b++)
                {
                    pA.Value = a;
                    pB.Value = b;
                    var mode = written % 3;
                    pAv.Value = mode == 0 ? 1 + (written % 40) : 0;
                    pMv.Value = mode != 0 ? 1 + (written % 15) : 0;
                    pR.Value = written % 2;
                    ins.ExecuteNonQuery();
                    written++;
                }
            }
        }

        tx.Commit();
    }

    private static void SeedEaseDb(string path, int itemCount, int perSeed)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id));
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('reserveSpec', 'none'),
                    ('generatedAt', '2026-12-18T00:00:00Z'), ('trainingFold', 'all'), ('trainedReaders', '5000');
                """;
            cmd.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO weight VALUES ($s, $t, $w)";
            var pS = ins.Parameters.Add("$s", SqliteType.Integer);
            var pT = ins.Parameters.Add("$t", SqliteType.Integer);
            var pW = ins.Parameters.Add("$w", SqliteType.Real);
            for (var s = 1; s <= itemCount; s++)
            {
                for (var k = 1; k <= perSeed; k++)
                {
                    var t = ((s + (k * 3) - 1) % itemCount) + 1;
                    if (t == s)
                    {
                        t = (t % itemCount) + 1;
                    }

                    var w = ((s * 17) + (k * 13)) % 2 == 0
                        ? 0.001f + (k * 0.0137f)
                        : -(0.002f + (k * 0.0073f));
                    pS.Value = s;
                    pT.Value = t;
                    pW.Value = w;
                    ins.ExecuteNonQuery();
                }
            }
        }

        tx.Commit();
    }

    private static int SeedCohortsDb(string path, int seriesCount, int cohortCount, bool wideCounts)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL);
                CREATE TABLE cohort_item (id INTEGER NOT NULL, cohort INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (id, cohort));
                CREATE TABLE item_global (id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('reserveSpec', 'none'),
                    ('tasteReserveSpec', 'none'), ('tasteTrainingFold', 'all'),
                    ('generatedAt', '2026-12-18T00:00:00Z'), ('trainingFold', 'all'),
                    ('trainedReaders', '5000'), ('completionP99', '350');
                """;
            cmd.ExecuteNonQuery();
        }

        for (var c = 0; c < cohortCount; c++)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO cohort VALUES ($c, $r)";
            ins.Parameters.AddWithValue("$c", c);
            ins.Parameters.AddWithValue("$r", 500 + (c * 100));
            ins.ExecuteNonQuery();
        }

        using var insGlobal = conn.CreateCommand();
        insGlobal.Transaction = tx;
        insGlobal.CommandText = "INSERT INTO item_global VALUES ($id, $c, $r, $m)";
        var gId = insGlobal.Parameters.Add("$id", SqliteType.Integer);
        var gC = insGlobal.Parameters.Add("$c", SqliteType.Integer);
        var gR = insGlobal.Parameters.Add("$r", SqliteType.Integer);
        var gM = insGlobal.Parameters.Add("$m", SqliteType.Real);

        using var insRow = conn.CreateCommand();
        insRow.Transaction = tx;
        insRow.CommandText = "INSERT INTO cohort_item VALUES ($id, $co, $c, $r, $m)";
        var rId = insRow.Parameters.Add("$id", SqliteType.Integer);
        var rCo = insRow.Parameters.Add("$co", SqliteType.Integer);
        var rC = insRow.Parameters.Add("$c", SqliteType.Integer);
        var rR = insRow.Parameters.Add("$r", SqliteType.Integer);
        var rM = insRow.Parameters.Add("$m", SqliteType.Real);

        var cohortRows = 0;
        for (var id = 1; id <= seriesCount; id++)
        {
            var baseCount = wideCounts && id == 1 ? 80_000 : 10 + (id % 400);
            gId.Value = id;
            gC.Value = baseCount;
            gR.Value = baseCount / 2;
            gM.Value = id % 7 == 0 ? DBNull.Value : (double)(float)(55.0 + ((id * 1.3719) % 40.0));
            insGlobal.ExecuteNonQuery();

            for (var c = 0; c < cohortCount; c++)
            {
                if ((id + c) % 2 == 0)
                {
                    continue;
                }

                rId.Value = id;
                rCo.Value = c;
                rC.Value = (wideCounts && id == 1 && c == 1) ? 70_000 : 5 + ((id + c) % 100);
                rR.Value = 5 + (((id * 3) + c) % 40);
                rM.Value = (id + c) % 5 == 0 ? DBNull.Value : (double)(float)(60.0 + (((id * 11) + (c * 7)) % 39) + 0.123456f);
                insRow.ExecuteNonQuery();
                cohortRows++;
            }
        }

        tx.Commit();
        return cohortRows;
    }

    [Theory]
    [InlineData(CompactArtifactKind.TasteVectors, 128)]
    [InlineData(CompactArtifactKind.FeelVectors, 256)]
    public void ItemVectors_WireRoundTrip_IsBitExact(CompactArtifactKind kind, int dimensions)
    {
        var dbPath = Path.Combine(_dir, $"iv-{kind}.db");
        var wirePath = Path.Combine(_dir, $"iv-{kind}.mkbin");
        var durablePath = Path.Combine(_dir, $"iv-{kind}.mkvec");
        SeedItemVectorsDb(dbPath, itemCount: 1100, dimensions: dimensions, scaleOffset: 0.01f);

        CompactGraphWire.EncodeItemVectorsFromSqlite(dbPath, wirePath, kind);
        var magic = kind == CompactArtifactKind.FeelVectors
            ? DurableVectorLayer.FeelMagic
            : DurableVectorLayer.TasteMagic;
        var decoded = CompactGraphWire.DecodeItemVectorsToDurable(
            wirePath, durablePath, kind, magic,
            maxSupportedSchemaVersion: 1, maxSupportedFormatVersion: 1,
            minItems: 1000, advertisedItems: 1100, minDimensions: 16, maxDimensions: 2048);

        Assert.Equal(1100, decoded);
        var layer = DurableVectorLayer.TryRead(durablePath, magic);
        Assert.NotNull(layer);
        Assert.Equal(dimensions, layer!.Dimensions);
        Assert.Equal(1100, layer.Count);

        var subsetIds = Enumerable.Range(1, 500).Select(i => (long)(i * 2)).ToArray();
        var projected = layer.ProjectOnto(subsetIds, out var covered);
        Assert.NotNull(projected);
        Assert.Equal(500, covered);
        Assert.Equal(500, projected!.Covered);

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, scale, vec FROM item_vectors WHERE id = $id";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        for (var r = 0; r < subsetIds.Length; r += 25)
        {
            pId.Value = subsetIds[r];
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            var expectedScale = (float)reader.GetDouble(1);
            var expectedVec = (byte[])reader.GetValue(2);
            Assert.Equal(expectedScale, projected.ScaleAt(r));
            var actual = projected.VectorAt(r);
            for (var d = 0; d < dimensions; d++)
            {
                Assert.Equal((sbyte)expectedVec[d], actual[d]);
            }
        }
    }

    [Fact]
    public async Task TasteAndFeelInstallers_CompactInstall_DecouplesAndSkipsVecindexRebuild()
    {
        var dumpPath = Path.Combine(_dir, "mangabaka.db");
        var embDbPath = Path.Combine(_dir, "embeddings.db");
        var tasteDbPath = Path.Combine(_dir, "taste-vectors.db");
        var feelDbPath = Path.Combine(_dir, "feel-vectors.db");
        var stagingDir = Path.Combine(_dir, "staging");
        Directory.CreateDirectory(stagingDir);

        SeedMiniDumpDb(dumpPath, count: 1050);
        SeedEmbeddingsDb(embDbPath, count: 1050, dimensions: 256, modelVersion: EmbeddingModelProfile.Base.Version, sha1Hashes: true, wideTag: false);

        var tasteSrc1 = Path.Combine(_dir, "taste-src-1.db");
        var tasteSrc2 = Path.Combine(_dir, "taste-src-2.db");
        var feelSrc1 = Path.Combine(_dir, "feel-src-1.db");
        SeedItemVectorsDb(tasteSrc1, itemCount: 1050, dimensions: 128, scaleOffset: 0.01f);
        SeedItemVectorsDb(tasteSrc2, itemCount: 1050, dimensions: 128, scaleOffset: 0.05f);
        SeedItemVectorsDb(feelSrc1, itemCount: 1050, dimensions: 256, scaleOffset: 0.02f);

        var tasteWire1 = Path.Combine(_dir, "taste1.mkbin");
        var tasteWire2 = Path.Combine(_dir, "taste2.mkbin");
        var feelWire1 = Path.Combine(_dir, "feel1.mkbin");
        CompactGraphWire.EncodeItemVectorsFromSqlite(tasteSrc1, tasteWire1, CompactArtifactKind.TasteVectors);
        CompactGraphWire.EncodeItemVectorsFromSqlite(tasteSrc2, tasteWire2, CompactArtifactKind.TasteVectors);
        CompactGraphWire.EncodeItemVectorsFromSqlite(feelSrc1, feelWire1, CompactArtifactKind.FeelVectors);

        // Pre-place legacy SQLite files to verify compact install cleans them up.
        File.Copy(tasteSrc1, tasteDbPath);
        File.Copy(feelSrc1, feelDbPath);

        var embOptions = new EmbeddingOptions(
            Path.Combine(_dir, "models"), embDbPath, stagingDir, EmbeddingModelProfile.Base);
        var dumpOptions = new MangaBakaDumpOptions(dumpPath, stagingDir);
        var tasteOptions = new TasteVectorOptions(tasteDbPath, stagingDir);
        var feelOptions = new FeelVectorOptions(feelDbPath, stagingDir);
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, tasteOptions, feelOptions);
        var settings = new FakeAppSettings();

        // Install compact taste v1 and feel v1.
        var tasteUrl1 = "https://example.test/taste1.mkbin.zst";
        var tasteManifest1 = new TasteVectorManifest
        {
            SchemaVersion = 1, FormatVersion = 1, ItemCount = 1050, Dimensions = 128,
            TrainedReaders = 5000, TrainingFold = "all", GeneratedAt = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc),
            Url = "https://example.test/legacy-unused.db.zst",
            Compact = MakeCompactEntry("taste1.mkbin.zst", tasteUrl1, tasteWire1),
        };
        var tasteHandler1 = MakeCompactHandler(tasteManifest1, (tasteUrl1, CompressFile(tasteWire1)));
        var tasteInstaller1 = new TasteVectorInstaller(
            new StubHttpClientFactory(tasteHandler1), tasteOptions, cache, settings, NullLogger<TasteVectorInstaller>.Instance);
        var tasteRes1 = await tasteInstaller1.InstallAsync(force: true);
        Assert.True(tasteRes1.Installed, tasteRes1.Reason);
        Assert.True(File.Exists(tasteOptions.DurablePath));
        Assert.False(File.Exists(tasteDbPath));

        var feelUrl1 = "https://example.test/feel1.mkbin.zst";
        var feelManifest1 = new FeelVectorManifest
        {
            SchemaVersion = 1, FormatVersion = 1, ItemCount = 1050, Dimensions = 256,
            TrainedReaders = 5000, TrainingFold = "all", GeneratedAt = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc),
            Url = "https://example.test/legacy-unused.db.zst",
            Compact = MakeCompactEntry("feel1.mkbin.zst", feelUrl1, feelWire1),
        };
        var feelHandler1 = MakeCompactHandler(feelManifest1, (feelUrl1, CompressFile(feelWire1)));
        var feelInstaller1 = new FeelVectorInstaller(
            new StubHttpClientFactory(feelHandler1), feelOptions, cache, settings, NullLogger<FeelVectorInstaller>.Instance);
        var feelRes1 = await feelInstaller1.InstallAsync(force: true);
        Assert.True(feelRes1.Installed, feelRes1.Reason);
        Assert.True(File.Exists(feelOptions.DurablePath));
        Assert.False(File.Exists(feelDbPath));

        var idx1 = await cache.GetAsync();
        Assert.NotNull(idx1);
        Assert.NotNull(idx1!.Taste);
        Assert.NotNull(idx1.Feel);
        Assert.Equal(1050, idx1.Taste!.Covered);
        Assert.Equal(1050, idx1.Feel!.Covered);
        var scaleBefore = idx1.Taste.ScaleAt(0);
        await cache.SnapshotSavedForTest;

        // Verify vecindex file exists and record its timestamp before swapping taste v2.
        Assert.True(File.Exists(cache.SnapshotPath));
        var snapStampBefore = new FileInfo(cache.SnapshotPath).LastWriteTimeUtc.Ticks;
        var snapLengthBefore = new FileInfo(cache.SnapshotPath).Length;

        // Install compact taste v2 -> must NOT delete or rebuild embeddings.vecindex!
        var tasteUrl2 = "https://example.test/taste2.mkbin.zst";
        var tasteManifest2 = tasteManifest1 with
        {
            GeneratedAt = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc),
            Compact = MakeCompactEntry("taste2.mkbin.zst", tasteUrl2, tasteWire2),
        };
        var tasteHandler2 = MakeCompactHandler(tasteManifest2, (tasteUrl2, CompressFile(tasteWire2)));
        var tasteInstaller2 = new TasteVectorInstaller(
            new StubHttpClientFactory(tasteHandler2), tasteOptions, cache, settings, NullLogger<TasteVectorInstaller>.Instance)
        {
            Time = new AdvanceTimeProvider(TimeSpan.FromDays(1)),
        };
        var tasteRes2 = await tasteInstaller2.InstallAsync(force: false);
        Assert.True(tasteRes2.Installed, tasteRes2.Reason);
        Assert.True(File.Exists(cache.SnapshotPath));

        var idx2 = await cache.GetAsync();
        Assert.NotNull(idx2);
        Assert.NotNull(idx2!.Taste);
        Assert.NotEqual(scaleBefore, idx2.Taste!.ScaleAt(0));
        // Snapshot file was reused, not rewritten.
        Assert.Equal(snapStampBefore, new FileInfo(cache.SnapshotPath).LastWriteTimeUtc.Ticks);
        Assert.Equal(snapLengthBefore, new FileInfo(cache.SnapshotPath).Length);
    }

    [Fact]
    public async Task Embeddings_CompactBaseAndOverlay_ParityWithLegacyAndOverlayOps()
    {
        var dumpPath = Path.Combine(_dir, "emb-dump.db");
        var legacyEmbPath = Path.Combine(_dir, "legacy-embeddings.db");
        var compactEmbPath = Path.Combine(_dir, "compact", "embeddings.db");
        var stagingDir = Path.Combine(_dir, "emb-staging");
        Directory.CreateDirectory(Path.GetDirectoryName(compactEmbPath)!);
        Directory.CreateDirectory(stagingDir);

        SeedMiniDumpDb(dumpPath, count: 1050);
        SeedEmbeddingsDb(legacyEmbPath, count: 1050, dimensions: 256, modelVersion: EmbeddingModelProfile.Base.Version, sha1Hashes: true, wideTag: false);

        var wirePath = Path.Combine(_dir, "embeddings.mkbin");
        CompactGraphWire.EncodeEmbeddingsFromSqlite(legacyEmbPath, wirePath, 256, EmbeddingModelProfile.Base.Version);
        var compactUrl = "https://example.test/embeddings.mkbin.zst";
        var manifest = new PrebuiltIndexManifest
        {
            ModelVersion = EmbeddingModelProfile.Base.Version,
            Dimensions = 256,
            RowCount = 1050,
            GeneratedAt = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc),
            Url = "https://example.test/legacy-unused.db.zst",
            Compact = MakeCompactEntry("embeddings.mkbin.zst", compactUrl, wirePath),
        };

        var compactOptions = new EmbeddingOptions(
            Path.Combine(_dir, "models"), compactEmbPath, stagingDir, EmbeddingModelProfile.Base);
        var dumpOptions = new MangaBakaDumpOptions(dumpPath, stagingDir);
        var compactStore = new EmbeddingStore(compactOptions);
        var compactCache = new VectorIndexCache(compactOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var status = new EmbeddingIndexStatus();
        var settings = new FakeAppSettings();

        var handler = MakeCompactHandler(manifest, (compactUrl, CompressFile(wirePath)));
        var installer = new PrebuiltIndexInstaller(
            new StubHttpClientFactory(handler), compactOptions, compactStore, compactCache, status, settings, NullLogger<PrebuiltIndexInstaller>.Instance);
        var res = await installer.InstallAsync(force: true);
        Assert.True(res.Installed, res.Reason);
        Assert.True(File.Exists(compactOptions.DurableBasePath));
        // Fresh compact install creates NO embeddings.db until local writes happen.
        Assert.False(File.Exists(compactEmbPath));

        // Compare EmbeddingStore metadata and reads against legacy DB.
        Assert.Equal(1050, compactStore.Count());
        Assert.Equal(EmbeddingModelProfile.Base.Version, compactStore.GetModelVersion());
        var legacyOptions = new EmbeddingOptions(
            Path.Combine(_dir, "models"), legacyEmbPath, stagingDir, EmbeddingModelProfile.Base);
        var legacyStore = new EmbeddingStore(legacyOptions);
        Assert.Equal(legacyStore.GetHashes(), compactStore.GetHashes());
        Assert.Equal(legacyStore.GetTaggedIds(), compactStore.GetTaggedIds());
        Assert.Equal(legacyStore.GetVocab(), compactStore.GetVocab());
        Assert.Equal(legacyStore.GetTagVectorIds(), compactStore.GetTagVectorIds());
        Assert.Equal(legacyStore.GetTagBlobs([1, 2, 10, 500]), compactStore.GetTagBlobs([1, 2, 10, 500]));

        // Compare built VectorIndex bit-for-bit against legacy SQLite VectorIndex!
        var legacyCache = new VectorIndexCache(legacyOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var legacyIdx = await legacyCache.GetAsync();
        var compactIdx = await compactCache.GetAsync();
        Assert.NotNull(legacyIdx);
        Assert.NotNull(compactIdx);
        Assert.Equal(legacyIdx!.Count, compactIdx!.Count);
        for (var r = 0; r < legacyIdx.Count; r++)
        {
            Assert.Equal(legacyIdx.IdAt(r), compactIdx.IdAt(r));
            Assert.Equal(legacyIdx.VectorAt(r), compactIdx.VectorAt(r));
            Assert.Equal(legacyIdx.TagsAt(r).ToWideBlob(), compactIdx.TagsAt(r).ToWideBlob());
        }

        // Local overlay writes on top of embeddings.mkemb: UpsertBatch + PruneExcept + UpsertVocab no-op.
        compactStore.UpsertVocab(legacyStore.GetVocab());
        Assert.False(File.Exists(compactEmbPath)); // Unchanged vocab must not create overlay DB.

        // Add a brand-new series id 2000 and update existing id 1.
        var newVec = Enumerable.Range(0, 256).Select(d => d == 0 ? 1f : 0f).ToArray();
        compactStore.UpsertBatch([(2000L, "deadbeef00000000000000000000000000000001", newVec)]);
        Assert.True(File.Exists(compactEmbPath));
        Assert.Equal(1051, compactStore.Count());
        Assert.NotNull(compactStore.GetVector(2000L));

        // Prune id 5 (from durable base) while keeping the rest + 2000.
        var keep = Enumerable.Range(1, 1050).Select(i => (long)i).Where(i => i != 5).Append(2000L).ToList();
        var pruned = compactStore.PruneExcept(keep);
        Assert.Equal(1, pruned);
        Assert.Equal(1050, compactStore.Count());
        Assert.Null(compactStore.GetVector(5));
        Assert.False(compactStore.GetHashes().ContainsKey(5));

        // VectorIndex rebuilt with overlay excludes pruned id 5.
        compactCache.Invalidate();
        var afterPrune = await compactCache.GetAsync();
        Assert.NotNull(afterPrune);
        Assert.False(afterPrune!.TryGetRow(5, out _));
        Assert.Equal(1049, afterPrune.Count); // id 2000 is not in dump
    }

    [Fact]
    public void Embeddings_WireRoundTrip_SupportsNonSha1AndWideTags()
    {
        var dbPath = Path.Combine(_dir, "emb-narrow.db");
        var wirePath = Path.Combine(_dir, "emb-narrow.mkbin");
        var durablePath = Path.Combine(_dir, "emb-narrow.mkemb");
        SeedEmbeddingsDb(dbPath, count: 60, dimensions: 64, modelVersion: "tiny-64", sha1Hashes: false, wideTag: true);

        CompactGraphWire.EncodeEmbeddingsFromSqlite(dbPath, wirePath, 64, "tiny-64");
        var rows = CompactGraphWire.DecodeEmbeddingsToDurable(
            wirePath, durablePath, "tiny-64", 64, minRows: 10, advertisedRows: 60);

        Assert.Equal(60, rows);
        var durable = DurableEmbeddingBase.TryRead(durablePath);
        Assert.NotNull(durable);
        Assert.False(durable!.IsPacked4Bit);
        Assert.False(durable.HashesAreSha1);
        Assert.False(durable.Tags.IsNarrow);
        Assert.Equal("custom-hash-1", durable.HashAt(0));
        Assert.Equal(20_000, durable.TagsAt(0)[0].Id);
    }

    [Fact]
    public async Task SemanticRecommender_CompactBaseOnlyAndColdIndexOverlay_MatchesLegacyRecommendations()
    {
        var dumpPath = Path.Combine(_dir, "reco-dump.db");
        var legacyEmbPath = Path.Combine(_dir, "reco-legacy.db");
        var compactOnlyDir = Path.Combine(_dir, "reco-compact-only");
        var upgradedDir = Path.Combine(_dir, "reco-upgraded");
        var stagingDir = Path.Combine(_dir, "reco-staging");
        Directory.CreateDirectory(compactOnlyDir);
        Directory.CreateDirectory(upgradedDir);
        Directory.CreateDirectory(stagingDir);

        SeedMiniDumpDb(dumpPath, count: 1050);
        SeedEmbeddingsDb(legacyEmbPath, count: 1050, dimensions: 256, modelVersion: EmbeddingModelProfile.Base.Version, sha1Hashes: true, wideTag: false);

        var wirePath = Path.Combine(_dir, "reco-emb.mkbin");
        CompactGraphWire.EncodeEmbeddingsFromSqlite(legacyEmbPath, wirePath, 256, EmbeddingModelProfile.Base.Version);
        var compactUrl = "https://example.test/reco-emb.mkbin.zst";

        // Manifest with NO legacy Url verifies compact-only manifests are accepted too.
        var manifest = new PrebuiltIndexManifest
        {
            ModelVersion = EmbeddingModelProfile.Base.Version,
            Dimensions = 256,
            RowCount = 1050,
            GeneratedAt = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc),
            Url = null,
            Compact = MakeCompactEntry("reco-emb.mkbin.zst", compactUrl, wirePath),
        };

        var dumpOptions = new MangaBakaDumpOptions(dumpPath, stagingDir);

        // 1. Fresh compact install (NO embeddings.db on disk at all).
        var compactOnlyEmbPath = Path.Combine(compactOnlyDir, "embeddings.db");
        var compactOnlyOptions = new EmbeddingOptions(
            Path.Combine(_dir, "models"), compactOnlyEmbPath, stagingDir, EmbeddingModelProfile.Base);
        var compactOnlyStore = new EmbeddingStore(compactOnlyOptions);
        var compactOnlyCache = new VectorIndexCache(compactOnlyOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var compactOnlyInstaller = new PrebuiltIndexInstaller(
            new StubHttpClientFactory(MakeCompactHandler(manifest, (compactUrl, CompressFile(wirePath)))),
            compactOnlyOptions, compactOnlyStore, compactOnlyCache, new EmbeddingIndexStatus(), new FakeAppSettings(),
            NullLogger<PrebuiltIndexInstaller>.Instance);
        var installRes = await compactOnlyInstaller.InstallAsync(force: true);
        Assert.True(installRes.Installed, installRes.Reason);
        Assert.False(File.Exists(compactOnlyEmbPath));

        var compactOnlyRecommender = new SemanticRecommender(
            compactOnlyOptions, dumpOptions, compactOnlyStore, compactOnlyCache,
            new RecoGraphCache(new RecoGraphOptions(Path.Combine(compactOnlyDir, "reco.db"), stagingDir), NullLogger<RecoGraphCache>.Instance),
            RecoGraphTuning.Default,
            new CoReadCache(new CoReadOptions(Path.Combine(compactOnlyDir, "coread.db"), stagingDir), NullLogger<CoReadCache>.Instance),
            CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance);

        var freshPicks = await compactOnlyRecommender.GetSimilarAsync(
            seedIds: [1L, 2L, 3L], excludeIds: [1L, 2L, 3L], limit: 15);
        Assert.NotEmpty(freshPicks);
        Assert.False(File.Exists(compactOnlyEmbPath)); // Recommending must not create embeddings.db.

        // 2. Upgraded install (embeddings.mkemb + empty embeddings.db overlay) with COLD VectorIndex
        // so PrepareSharedSetupAsync runs GetSeedTagBlobsCached(..., index: null).
        var upgradedEmbPath = Path.Combine(upgradedDir, "embeddings.db");
        File.Copy(legacyEmbPath, upgradedEmbPath);
        var upgradedOptions = new EmbeddingOptions(
            Path.Combine(_dir, "models"), upgradedEmbPath, stagingDir, EmbeddingModelProfile.Base);
        var upgradedStore = new EmbeddingStore(upgradedOptions);
        var upgradedCache = new VectorIndexCache(upgradedOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var upgradedInstaller = new PrebuiltIndexInstaller(
            new StubHttpClientFactory(MakeCompactHandler(manifest, (compactUrl, CompressFile(wirePath)))),
            upgradedOptions, upgradedStore, upgradedCache, new EmbeddingIndexStatus(), new FakeAppSettings(),
            NullLogger<PrebuiltIndexInstaller>.Instance);
        var upgradeRes = await upgradedInstaller.InstallAsync(force: true);
        Assert.True(upgradeRes.Installed, upgradeRes.Reason);

        var upgradedRecommender = new SemanticRecommender(
            upgradedOptions, dumpOptions, upgradedStore, upgradedCache,
            new RecoGraphCache(new RecoGraphOptions(Path.Combine(upgradedDir, "reco.db"), stagingDir), NullLogger<RecoGraphCache>.Instance),
            RecoGraphTuning.Default,
            new CoReadCache(new CoReadOptions(Path.Combine(upgradedDir, "coread.db"), stagingDir), NullLogger<CoReadCache>.Instance),
            CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance);

        var coldUpgradedPicks = await upgradedRecommender.GetSimilarAsync(
            seedIds: [1L, 2L, 3L], excludeIds: [1L, 2L, 3L], limit: 15);
        Assert.Equal(freshPicks.Select(p => p.ProviderId), coldUpgradedPicks.Select(p => p.ProviderId));
        Assert.Contains(coldUpgradedPicks, p => p.MatchedTags.Count > 0);
        Assert.Equal(freshPicks.Select(p => string.Join(',', p.MatchedTags)), coldUpgradedPicks.Select(p => string.Join(',', p.MatchedTags)));
    }

    [Fact]
    public async Task SwapDurableBaseAsync_FailureRollsBackAndPreservesLiveData()
    {
        var dumpPath = Path.Combine(_dir, "swap-dump.db");
        var embPath = Path.Combine(_dir, "swap-fail", "embeddings.db");
        var stagingDir = Path.Combine(_dir, "swap-staging");
        Directory.CreateDirectory(Path.GetDirectoryName(embPath)!);
        Directory.CreateDirectory(stagingDir);

        SeedMiniDumpDb(dumpPath, count: 60);
        SeedEmbeddingsDb(embPath, count: 60, dimensions: 256, modelVersion: EmbeddingModelProfile.Base.Version, sha1Hashes: true, wideTag: false);

        var wirePath = Path.Combine(_dir, "swap-emb.mkbin");
        var stagedMkemb = Path.Combine(stagingDir, "swap-emb.mkemb.partial");
        CompactGraphWire.EncodeEmbeddingsFromSqlite(embPath, wirePath, 256, EmbeddingModelProfile.Base.Version);
        CompactGraphWire.DecodeEmbeddingsToDurable(wirePath, stagedMkemb, EmbeddingModelProfile.Base.Version, 256, minRows: 10, advertisedRows: 60);

        var embOptions = new EmbeddingOptions(
            Path.Combine(_dir, "models"), embPath, stagingDir, EmbeddingModelProfile.Base);
        var dumpOptions = new MangaBakaDumpOptions(dumpPath, stagingDir);
        var store = new EmbeddingStore(embOptions);
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance)
        {
            BeforeEmptyOverlayForTest = () => throw new IOException("injected failure before overlay wipe"),
        };

        await Assert.ThrowsAsync<IOException>(() => cache.SwapDurableBaseAsync(stagedMkemb, store));

        // Legacy embeddings.db must still be untouched and readable, and no half-installed .mkemb left behind.
        Assert.False(File.Exists(embOptions.DurableBasePath));
        Assert.Equal(60, store.Count());
        Assert.NotNull(store.GetVector(1));
    }

    [Fact]
    public void EmbeddingStore_ModelMismatch_NotMaskedByEmptyOverlay()
    {
        var embDir = Path.Combine(_dir, "model-switch");
        var stagingDir = Path.Combine(_dir, "model-switch-staging");
        Directory.CreateDirectory(embDir);
        Directory.CreateDirectory(stagingDir);
        var embPath = Path.Combine(embDir, "embeddings.db");

        var oldSrc = Path.Combine(_dir, "old-model.db");
        SeedEmbeddingsDb(oldSrc, count: 60, dimensions: 256, modelVersion: "old-model-256", sha1Hashes: true, wideTag: false);
        var wire = Path.Combine(_dir, "old-model.mkbin");
        CompactGraphWire.EncodeEmbeddingsFromSqlite(oldSrc, wire, 256, "old-model-256");

        var newProfile = EmbeddingModelProfile.Base with { Version = "new-model-256" };
        var opts = new EmbeddingOptions(Path.Combine(_dir, "models"), embPath, stagingDir, newProfile);
        CompactGraphWire.DecodeEmbeddingsToDurable(wire, opts.DurableBasePath, "old-model-256", 256, minRows: 10, advertisedRows: 60);

        var store = new EmbeddingStore(opts);
        // Trigger an overlay write under the new model profile; base model version must stay visible until full SetModelVersion.
        store.UpsertTagsBatch([(1L, TagMath.Pack([(1, (byte)2)]))]);
        store.EnsureSchema();
        Assert.Equal("old-model-256", store.GetModelVersion());

        // Corrupt durable meta returns null without throwing.
        var corruptPath = Path.Combine(_dir, "corrupt.mkemb");
        File.WriteAllBytes(corruptPath, [0x4D, 0x4B, 0x45, 0x4D, 0x42, 0x44, 0x30, 0x31, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Null(DurableEmbeddingBase.TryReadMeta(corruptPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptDurableFile_IsRepairedByInstaller_AndNewerLegacyNotShadowed(bool knownLayout)
    {
        var dir = Path.Combine(_dir, "corrupt-and-downgrade");
        Directory.CreateDirectory(dir);
        var srcDb = Path.Combine(_dir, "coread-repair-src.db");
        var wire = Path.Combine(_dir, "coread-repair.mkbin");
        SeedCoreadDb(srcDb, pairCount: 1200);
        CompactGraphWire.EncodeCoreadFromSqlite(srcDb, wire);

        var liveDb = Path.Combine(dir, "coread-edges.db");
        var cache = new CoReadCache(new CoReadOptions(liveDb, dir), NullLogger<CoReadCache>.Instance);

        // Load deletes a corrupt file only when its layout is known. HasArtifact is false for both, so the
        // installer repairs them even without force.
        using (var writer = new BinaryWriter(File.Create(cache.DurablePath)))
        {
            if (knownLayout)
            {
                writer.Write(CoReadCache.SnapshotMagic);
                writer.Write(CompactGraphWire.DurableSnapshotKey);
            }

            writer.Write(Encoding.ASCII.GetBytes("corrupt-durable-bytes"));
        }

        Assert.Null(await cache.GetAsync());
        Assert.Equal(!knownLayout, File.Exists(cache.DurablePath));
        Assert.False(cache.HasArtifact);

        var settings = new FakeAppSettings();
        await settings.SetAsync("recommendations.coreadgeneratedat", "2026-12-19T00:00:00.0000000Z");
        var compactUrl = "https://example.test/coread-repair.mkbin.zst";
        var handler = MakeCompactHandler(
            new
            {
                pairCount = 1200L,
                seriesCount = 100L,
                userCount = 1000L,
                schemaVersion = 1,
                formatVersion = 1,
                generatedAt = "2026-12-19T00:00:00Z",
                compact = MakeCompactEntry("coread-repair.mkbin.zst", compactUrl, wire),
            },
            (compactUrl, CompressFile(wire)));
        var installer = new CoReadInstaller(
            new StubHttpClientFactory(handler),
            new CoReadOptions(liveDb, dir),
            cache,
            settings,
            NullLogger<CoReadInstaller>.Instance);
        var repaired = await installer.InstallAsync(force: false);
        Assert.True(repaired.Installed, repaired.Reason);
        Assert.NotNull(await cache.GetAsync());

        // Downgrade/re-upgrade: a newer legacy .db beside an older durable file is NOT shadowed.
        File.SetLastWriteTimeUtc(cache.DurablePath, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newerSrc = Path.Combine(_dir, "coread-newer-legacy.db");
        SeedCoreadDb(newerSrc, pairCount: 1500);
        File.Copy(newerSrc, liveDb, overwrite: true);
        File.SetLastWriteTimeUtc(liveDb, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));
        var freshCache = new CoReadCache(new CoReadOptions(liveDb, dir), NullLogger<CoReadCache>.Instance);
        var loaded = await freshCache.GetAsync();
        Assert.NotNull(loaded);
        Assert.Equal(1500, loaded!.EdgeCount / 2);
    }

    [Theory]
    [InlineData("coread")]
    [InlineData("votes")]
    [InlineData("cohorts")]
    public async Task ADownloadedFileThatCannotBeReadForAMoment_IsKeptAndUsedLater(string which)
    {
        var (path, _, open) = await PlaceDurableAsync(which);
        var before = await File.ReadAllBytesAsync(path);
        var failed = open();
        Assert.True(failed.HasArtifact());
        // Stops readers and not a deletion: on Windows an unshared file could not be deleted either.
        var share = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, share))
        {
            // Nobody has failed to load it yet, so there is no reason to fetch it again.
            Assert.True(failed.HasArtifact());
            Assert.Null(await failed.Load());
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        // If no later try has worked by then, the next install replaces the file.
        Assert.False(failed.HasArtifact());
        // The failed read is remembered for some minutes, by the cache that made it.
        var later = open();
        Assert.True(later.HasArtifact());
        Assert.NotNull(await later.Load());
    }

    [Theory]
    [InlineData("coread", "layout")]
    [InlineData("coread", "cut short")]
    [InlineData("coread", "damaged")]
    [InlineData("votes", "layout")]
    [InlineData("votes", "cut short")]
    [InlineData("votes", "damaged")]
    [InlineData("cohorts", "layout")]
    [InlineData("cohorts", "cut short")]
    [InlineData("cohorts", "damaged")]
    public async Task ADownloadedFileThisBuildCannotUse_CountsAsMissing_AndOnlyADamagedOneIsDeleted(string which, string what)
    {
        var (path, header, open) = await PlaceDurableAsync(which);
        var file = await File.ReadAllBytesAsync(path);
        switch (what)
        {
            case "layout":
                file[7] = (byte)'9';
                break;
            case "cut short":
                file = file[..^20];
                break;
            default:
                // The first count of the body.
                file.AsSpan(header, sizeof(int)).Fill(0xFF);
                break;
        }

        await File.WriteAllBytesAsync(path, file);

        // Only the content of a damaged file gives it away, so that one is found out by loading it.
        Assert.Equal(what == "damaged", open().HasArtifact());
        Assert.Null(await open().Load());
        Assert.Equal(what == "layout", File.Exists(path));
        Assert.False(open().HasArtifact());
    }

    [Theory]
    [InlineData("coread")]
    [InlineData("votes")]
    [InlineData("cohorts")]
    public async Task ADamagedDatabase_CountsAsMissingOnceALoadHasFailed(string which)
    {
        var (path, _, open) = await PlaceDurableAsync(which);
        File.Delete(path);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "live.db"), "this is not a sqlite file");

        var cache = open();
        Assert.True(cache.HasArtifact());
        Assert.Null(await cache.Load());
        Assert.False(cache.HasArtifact());
    }

    /// <summary>
    /// An installed durable file of one crowd artifact: its path, the length of its header, and how to
    /// open a cache over it that has not read it yet.
    /// </summary>
    private async Task<(string Path, int Header, Func<(Func<bool> HasArtifact, Func<Task<object?>> Load)> Open)> PlaceDurableAsync(string which)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, $"{which}-{Guid.NewGuid():N}")).FullName;
        var source = Path.Combine(dir, "source.db");
        var wire = Path.Combine(dir, "source.mkbin");
        var staged = Path.Combine(dir, "staged");
        var live = Path.Combine(dir, "live.db");
        var header = sizeof(ulong) + 1 + Encoding.UTF8.GetByteCount(CompactGraphWire.DurableSnapshotKey);
        switch (which)
        {
            case "coread":
                CoReadCache CoRead() => new(new CoReadOptions(live, dir), NullLogger<CoReadCache>.Instance);
                SeedCoreadDb(source, pairCount: 1200);
                CompactGraphWire.EncodeCoreadFromSqlite(source, wire);
                CompactGraphWire.DecodeCoreadToDurable(wire, staged, CoReadCache.SnapshotMagic, maxSupportedFormatVersion: 1, minPairs: 100, advertisedPairs: 1200);
                await CoRead().SwapDurableAsync(staged);
                return (CoRead().DurablePath, header, () =>
                {
                    var cache = CoRead();
                    return (() => cache.HasArtifact, async () => await cache.GetAsync());
                });
            case "votes":
                RecoGraphCache Votes() => new(new RecoGraphOptions(live, dir), NullLogger<RecoGraphCache>.Instance);
                SeedRecoDb(source, pairCount: 1200);
                CompactGraphWire.EncodeRecoFromSqlite(source, wire);
                CompactGraphWire.DecodeRecoToDurable(wire, staged, RecoGraphCache.SnapshotMagic, maxSupportedFormatVersion: 1, minPairs: 100, advertisedPairs: 1200);
                await Votes().SwapDurableAsync(staged);
                return (Votes().DurablePath, header, () =>
                {
                    var cache = Votes();
                    return (() => cache.HasArtifact, async () => await cache.GetAsync());
                });
            default:
                ReaderCohortCache Cohorts() => new(new ReaderCohortOptions(live, dir), NullLogger<ReaderCohortCache>.Instance);
                var rows = SeedCohortsDb(source, seriesCount: 150, cohortCount: 6, wideCounts: false);
                CompactGraphWire.EncodeCohortsFromSqlite(source, wire);
                CompactGraphWire.DecodeCohortsToDurable(wire, staged, ReaderCohortCache.SnapshotMagic, maxSupportedFormatVersion: 1, minCohortItems: 50, advertisedCohortItems: rows);
                await Cohorts().SwapDurableAsync(staged);
                return (Cohorts().DurablePath, header, () =>
                {
                    var cache = Cohorts();
                    return (() => cache.HasArtifact, async () => await cache.GetAsync());
                });
        }
    }

    private static void SeedItemVectorsDb(string path, int itemCount, int dimensions, float scaleOffset)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES
                    ('schemaVersion', '1'), ('formatVersion', '1'), ('reserveSpec', 'none'),
                    ('generatedAt', '2026-12-18T00:00:00Z'), ('trainingFold', 'all'),
                    ('trainedReaders', '5000'), ('dimensions', '{dimensions}');
                """;
            cmd.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO item_vectors VALUES ($id, $s, $v)";
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pS = ins.Parameters.Add("$s", SqliteType.Real);
            var pV = ins.Parameters.Add("$v", SqliteType.Blob);
            var vec = new byte[dimensions];
            for (var id = 1; id <= itemCount; id++)
            {
                for (var d = 0; d < dimensions; d++)
                {
                    vec[d] = (byte)(sbyte)(((id * 13 + d * 7) % 255) - 127);
                }

                pId.Value = id;
                pS.Value = scaleOffset + ((id % 50) * 0.001f);
                pV.Value = vec;
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    private static void SeedMiniDumpDb(string path, int count)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, title TEXT, titles TEXT, native_title TEXT, romanized_title TEXT,
                    cover_raw_url TEXT, cover_x250_x1 TEXT, cover_x250_x2 TEXT, cover_raw_thumbhash TEXT,
                    description TEXT, tags_v2 TEXT, state TEXT, rating REAL, total_chapters TEXT,
                    type TEXT, status TEXT, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, content_rating TEXT, year INTEGER,
                    published_start_date TEXT);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO series VALUES ($id, $title, NULL, $title, $title, NULL, NULL, NULL, NULL,
                    'A test manga description.', NULL, 'active', 80.5, '24', 'manga', 'completed',
                    '["Action","Drama"]', '["Author A"]', '["Artist B"]', $pop, 'safe', 2020, '2020-05-01')
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pTitle = ins.Parameters.Add("$title", SqliteType.Text);
            var pPop = ins.Parameters.Add("$pop", SqliteType.Integer);
            for (var id = 1; id <= count; id++)
            {
                pId.Value = id;
                pTitle.Value = $"Series {id}";
                pPop.Value = id;
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    private static void SeedEmbeddingsDb(string path, int count, int dimensions, string modelVersion, bool sha1Hashes, bool wideTag)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE series_vectors (id INTEGER PRIMARY KEY, hash TEXT NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE series_tags (id INTEGER PRIMARY KEY, tags BLOB NOT NULL);
                CREATE TABLE tag_vocab (id INTEGER PRIMARY KEY, name TEXT NOT NULL, series_count INTEGER NOT NULL, is_spoiler INTEGER NOT NULL, category TEXT NOT NULL DEFAULT '', name_path TEXT NOT NULL DEFAULT '');
                CREATE TABLE tag_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var m = conn.CreateCommand())
        {
            m.Transaction = tx;
            m.CommandText = "INSERT INTO meta VALUES ('model_version', $mv), ('content_version', 'cv-1'), ('vector_count', $vc)";
            m.Parameters.AddWithValue("$mv", modelVersion);
            m.Parameters.AddWithValue("$vc", $"{count}:cv-1");
            m.ExecuteNonQuery();
        }

        using (var iv = conn.CreateCommand())
        {
            iv.Transaction = tx;
            iv.CommandText = "INSERT INTO tag_vocab VALUES (1, 'Action', 500, 0, 'Themes', 'Themes > Action'), (2, 'Mystery', 300, 0, 'Themes', 'Themes > Mystery')";
            iv.ExecuteNonQuery();
        }

        var tvVec = new byte[dimensions];
        for (var d = 0; d < dimensions; d++)
        {
            tvVec[d] = (byte)(sbyte)(((d * 11) % 255) - 127);
        }

        using (var itv = conn.CreateCommand())
        {
            itv.Transaction = tx;
            itv.CommandText = "INSERT INTO tag_vectors VALUES (1, 0.015, $v), (2, 0.02, $v)";
            itv.Parameters.AddWithValue("$v", tvVec);
            itv.ExecuteNonQuery();
        }

        using var sv = conn.CreateCommand();
        sv.Transaction = tx;
        sv.CommandText = "INSERT INTO series_vectors VALUES ($id, $h, $s, $v)";
        var pId = sv.Parameters.Add("$id", SqliteType.Integer);
        var pH = sv.Parameters.Add("$h", SqliteType.Text);
        var pS = sv.Parameters.Add("$s", SqliteType.Real);
        var pV = sv.Parameters.Add("$v", SqliteType.Blob);

        using var st = conn.CreateCommand();
        st.Transaction = tx;
        st.CommandText = "INSERT INTO series_tags VALUES ($id, $t)";
        var tId = st.Parameters.Add("$id", SqliteType.Integer);
        var tBlob = st.Parameters.Add("$t", SqliteType.Blob);

        var vec = new byte[dimensions];
        for (var id = 1; id <= count; id++)
        {
            for (var d = 0; d < dimensions; d++)
            {
                vec[d] = (byte)(sbyte)(((id * 19 + d * 5) % 255) - 127);
            }

            pId.Value = id;
            pH.Value = sha1Hashes
                ? Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"series-{id}")))
                : $"custom-hash-{id}";
            pS.Value = 0.01f + ((id % 40) * 0.0005f);
            pV.Value = vec;
            sv.ExecuteNonQuery();

            var tags = wideTag && id == 1
                ? TagMath.Pack([(20_000, (byte)3), (1, (byte)2)])
                : TagMath.Pack([(1, (byte)(id % 4)), (2, (byte)((id + 1) % 4))]);
            tId.Value = id;
            tBlob.Value = tags;
            st.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static byte[] CompressFile(string path)
    {
        using var compressor = new Compressor(3);
        return compressor.Wrap(File.ReadAllBytes(path)).ToArray();
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static CompactArtifactManifest MakeCompactEntry(string fileName, string url, string wirePath, int wireVersion = CompactGraphWire.CurrentWireVersion)
    {
        var raw = File.ReadAllBytes(wirePath);
        var compressed = CompressFile(wirePath);
        return new CompactArtifactManifest
        {
            WireVersion = wireVersion,
            FileName = fileName,
            Url = url,
            SizeBytes = compressed.Length,
            UncompressedBytes = raw.Length,
            Sha256 = Sha256Hex(compressed),
            UncompressedSha256 = Sha256Hex(raw),
        };
    }

    private static RoutingHandler MakeCompactHandler(object manifestObj, params (string Url, byte[] Body)[] files)
    {
        var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestObj, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        }));
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (url, body) in files)
        {
            map[url] = body;
        }

        return new RoutingHandler(manifestBytes, map);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class AdvanceTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
    }

    private sealed class RoutingHandler(byte[] manifest, Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            RequestedUrls.Add(url);
            if (url.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(manifest),
                });
            }

            return Task.FromResult(files.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
