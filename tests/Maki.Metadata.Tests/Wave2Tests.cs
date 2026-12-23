using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// Wave 2 scoring, eligible-candidate normalization, pre-clamp norm audit, EASE caption
/// attribution guard, and co-read status provenance tests.
/// </summary>
public class Wave2Tests : SemanticRecommenderTestBase
{
    private static float[] Unit(params float[] v)
    {
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return norm > 0 ? [.. v.Select(x => x / norm)] : v;
    }

    [Fact]
    public void EaseScorer_NormalizeEligible_scales_by_eligible_max_and_captures_raw_max()
    {
        var table = EaseTable.Build([
            (1L, 10L, 2.0f), // ineligible high score
            (1L, 20L, 0.5f), // eligible positive max
            (1L, 30L, -0.25f), // eligible negative
        ]);

        var raw = new ChannelNormAudit.RawMax();
        using var scores = EaseScorer.ScorePaged(
            table, [1L], null, EaseTuning.Default,
            isEligible: id => id != 10L,
            rawMax: raw);

        Assert.Equal(2.0, raw.GlobalMax, 4);
        Assert.Equal(10L, raw.GlobalMaxId);
        Assert.Equal(0.5, raw.EligibleMax, 4);
        Assert.Equal(0.5, raw.Divisor, 4);

        Assert.True(table.TryGetItem(10L, out var i10));
        Assert.True(table.TryGetItem(20L, out var i20));
        Assert.True(table.TryGetItem(30L, out var i30));
        Assert.Equal(1.0, scores.Get(i10), 4); // clamped to 1.0
        Assert.Equal(1.0, scores.Get(i20), 4); // normalized by eligible max
        Assert.Equal(-0.5, scores.Get(i30), 4); // scaled cleanly against eligible max
    }

    [Fact]
    public void EaseScorer_NormalizeEligible_returns_empty_when_all_positive_ineligible_or_negative_only()
    {
        var table = EaseTable.Build([
            (1L, 10L, 2.0f),
            (1L, 20L, -0.5f),
        ]);

        // Only negative eligible candidate survives -> no positive eligible max -> empty fallback.
        var raw = new ChannelNormAudit.RawMax();
        using var scores = EaseScorer.ScorePaged(
            table, [1L], null, EaseTuning.Default,
            isEligible: id => id == 20L,
            rawMax: raw);

        Assert.Equal(0, scores.TouchedCount);
        Assert.Equal(2.0, raw.GlobalMax, 4);
        Assert.Equal(10L, raw.GlobalMaxId);
        Assert.Equal(0.0, raw.EligibleMax, 4);

        // No eligible candidates at all -> empty fallback.
        using var none = EaseScorer.ScorePaged(
            table, [1L], null, EaseTuning.Default,
            isEligible: _ => false);
        Assert.Equal(0, none.TouchedCount);
    }

    [Fact]
    public async Task CoReadAndGraphScorers_NormalizeEligible_scale_by_eligible_max_and_capture_raw_max()
    {
        var graphPath = Path.Combine(_dir, "norm-graph.db");
        using (var conn = new SqliteConnection($"Data Source={graphPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                    support INTEGER NOT NULL DEFAULT 5, strength REAL NOT NULL,
                    PRIMARY KEY (a_id, b_id)
                ) WITHOUT ROWID;
                INSERT INTO pair (a_id, b_id, strength) VALUES
                    (1, 10, 100.0),
                    (1, 20, 25.0),
                    (1, 30, 5.0);
                """;
            cmd.ExecuteNonQuery();
        }

        var graph = await new CoReadCache(new CoReadOptions(graphPath, _dir), NullLogger<CoReadCache>.Instance).GetAsync();
        Assert.NotNull(graph);

        var coRaw = new ChannelNormAudit.RawMax();
        using var coScores = CoReadScorer.ScorePaged(
            graph!, [1L], null, CoReadTuning.Default,
            isEligible: id => id != 10L,
            rawMax: coRaw);
        Assert.Equal(100.0, coRaw.GlobalMax, 4);
        Assert.Equal(10L, coRaw.GlobalMaxId);
        Assert.Equal(25.0, coRaw.EligibleMax, 4);
        Assert.True(graph!.TryGetNode(20L, out var n20));
        Assert.True(graph.TryGetNode(30L, out var n30));
        Assert.Equal(1.0, coScores.Get(n20), 4);
        Assert.Equal(0.2, coScores.Get(n30), 4);

        var grRaw = new ChannelNormAudit.RawMax();
        using var grScores = RecoGraphScorer.ScorePaged(
            graph, [1L], null, RecoGraphTuning.Default with { DegreePenalty = 0 },
            isEligible: id => id != 10L,
            rawMax: grRaw);
        Assert.Equal(Math.Log(101.0), grRaw.GlobalMax, 4);
        Assert.Equal(10L, grRaw.GlobalMaxId);
        Assert.Equal(Math.Log(26.0), grRaw.EligibleMax, 4);
        Assert.Equal(1.0, grScores.Get(n20), 4);
        Assert.Equal(Math.Log(6.0) / Math.Log(26.0), grScores.Get(n30), 4);

        // All positive candidates ineligible -> empty fallback on both graph scorers.
        using var coEmpty = CoReadScorer.ScorePaged(graph, [1L], null, CoReadTuning.Default, _ => false);
        using var grEmpty = RecoGraphScorer.ScorePaged(graph, [1L], null, RecoGraphTuning.Default, _ => false);
        Assert.Equal(0, coEmpty.TouchedCount);
        Assert.Equal(0, grEmpty.TouchedCount);
    }

    [Fact]
    public async Task NormalizeEligible_handles_filtered_excluded_and_unindexed_max_with_preclamp_audit()
    {
        // Two seeds (1, 100) so EASE runs; excluded 2, filtered-out manga 3, eligible manhwa 4, plus unindexed id 99999.
        Add(1, "Seed 1", type: "manga");
        Add(100, "Seed 2", type: "manga");
        Add(2, "Excluded", type: "manhwa");
        Add(3, "Filtered Out Manga", type: "manga");
        Add(4, "Eligible Manhwa", type: "manhwa");
        WriteDump();

        var store = Store();
        var v1 = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        var v2 = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 0.9f : i == 1 ? 0.4f : 0f).ToArray());
        store.UpsertBatch([(1L, "h1", v1), (100L, "h100", v1), (2L, "h2", v2), (3L, "h3", v2), (4L, "h4", v2)]);

        // Unindexed 99999 has raw max 4.0, filtered manga 3 has 2.0, excluded 2 has 1.5, eligible manhwa 4 has 0.5.
        var easePath = WriteEase(
            (1L, 99999L, 4.0f),
            (1L, 3L, 2.0f),
            (1L, 2L, 1.5f),
            (1L, 4L, 0.5f));
        var rec = Recommender(
            easePath: easePath,
            easeTuning: EaseTuning.Default,
            tuning: RecommenderTuning.Default with { NormalizeEligibleChannels = true });
        var audit = new ChannelNormAudit();
        var filters = RecommendationFilters.None with { Types = ["manhwa"] };

        var features = new List<EmbeddingMath.CandidateFeatures>();
        await rec.GetSimilarPoolWithTraceAsync(
            seedIds: [1L, 100L],
            excludeIds: [2L],
            limit: 10,
            depth: 10,
            filters: filters,
            features: features,
            funnel: null,
            feel: false,
            normAudit: audit);

        // Eligible manhwa 4 gets full 1.0 EASE score despite unindexed/filtered/excluded higher raw scores.
        var f4 = Assert.Single(features, f => f.Id == 4L);
        Assert.Equal(1.0, f4.Ease, 4);

        // Post-clamp audit reports 0 ineligible max (all eligible scaled to 1.0), while pre-clamp raw audit
        // still independently detects that the raw global max (unindexed 99999 = 4.0) was 8x higher than eligible 0.5!
        Assert.Equal(1, audit.Ease.ActiveRequests);
        Assert.Equal(0, audit.Ease.MaxIneligibleRequests);
        Assert.Equal(1, audit.Ease.RawMaxIneligibleRequests);
        Assert.Equal(1, audit.Ease.RawMaxUnindexedRequests);
        Assert.Single(audit.Ease.RawIneligibleMaxRatios);
        Assert.Equal(0.125, audit.Ease.RawIneligibleMaxRatios[0], 4);
    }

    [Fact]
    public void EaseTable_CompletionOnly_parses_statuses_and_survives_snapshot_roundtrip()
    {
        Assert.True(EaseTable.IsCompletionOnlyStatuses(null));
        Assert.True(EaseTable.IsCompletionOnlyStatuses(""));
        Assert.True(EaseTable.IsCompletionOnlyStatuses("COMPLETED"));
        Assert.True(EaseTable.IsCompletionOnlyStatuses("completed"));
        Assert.True(EaseTable.IsCompletionOnlyStatuses("COMPLETED=1.0"));
        Assert.False(EaseTable.IsCompletionOnlyStatuses("COMPLETED,CURRENT=0.5"));
        Assert.False(EaseTable.IsCompletionOnlyStatuses("CURRENT"));

        var mixed = EaseTable.Build([(1L, 2L, 0.8f)], completionOnly: false);
        Assert.False(mixed.CompletionOnly);

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            mixed.WriteTo(writer);
        }

        ms.Position = 0;
        using var reader = new BinaryReader(ms);
        var loaded = EaseTable.ReadFrom(reader);
        Assert.NotNull(loaded);
        Assert.False(loaded!.CompletionOnly);
    }

    [Fact]
    public async Task AttributeEase_suppresses_completion_caption_for_mixed_status_table_without_changing_order()
    {
        Add(1, "Seed");
        Add(100, "Seed Two");
        Add(2, "Ease Pick");
        Add(3, "Other Pick");
        WriteDump();

        var store = Store();
        var v1 = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        var v2 = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 0.8f : i == 1 ? 0.6f : 0f).ToArray());
        store.UpsertBatch([(1L, "h1", v1), (100L, "h100", v1), (2L, "h2", v2), (3L, "h3", v2)]);

        var compEasePath = WriteEaseWithStatuses("ease-comp.db", "COMPLETED", (1L, 2L, 1.0f));
        var mixedEasePath = WriteEaseWithStatuses("ease-mixed.db", "COMPLETED,CURRENT=0.5", (1L, 2L, 1.0f));

        var compRec = Recommender(easePath: compEasePath, easeTuning: EaseTuning.Default);
        var mixedRec = Recommender(easePath: mixedEasePath, easeTuning: EaseTuning.Default);

        var compPicks = await compRec.GetSimilarAsync([1L, 100L], [], limit: 5, coGraph: false, coRead: false, taste: false, ease: true, feel: false);
        var mixedPicks = await mixedRec.GetSimilarAsync([1L, 100L], [], limit: 5, coGraph: false, coRead: false, taste: false, ease: true, feel: false);

        // Ranking order is identical; only the caption attribution changes.
        Assert.Equal(compPicks.Select(p => p.ProviderId), mixedPicks.Select(p => p.ProviderId));

        // Completion-only EASE attributes CoRead; mixed-status EASE does NOT claim "Readers who finished ... also finished this".
        Assert.True(compPicks[0].CoRead);
        Assert.Equal("Seed", compPicks[0].CoReadWithTitle);
        Assert.False(mixedPicks[0].CoRead);
        Assert.Null(mixedPicks[0].CoReadWithTitle);

        // Asymmetric EASE (COMPLETED input, mixed targetStatuses) must also suppress completion captions.
        var asymEasePath = WriteEaseWithStatuses("ease-asym.db", "COMPLETED", "COMPLETED,PLANNING=0.25", (1L, 2L, 1.0f));
        var asymCache = new EaseCache(new EaseOptions(asymEasePath), NullLogger<EaseCache>.Instance);
        var asymTable = await asymCache.GetAsync();
        Assert.NotNull(asymTable);
        Assert.False(asymTable!.CompletionOnly);
    }

    [Fact]
    public void CoReadInstaller_ValidateStaged_refuses_non_completed_statuses()
    {
        var mixedPath = Path.Combine(_dir, "coread-mixed.db");
        var compPath = Path.Combine(_dir, "coread-comp.db");
        WriteCoReadArtifact(mixedPath, "COMPLETED,CURRENT");
        WriteCoReadArtifact(compPath, "COMPLETED");

        var manifest = new CoReadManifest
        {
            SchemaVersion = 1,
            FormatVersion = 1,
            Url = "https://example.invalid/coread.db.zst",
            PairCount = 1500,
        };

        var ex = Assert.Throws<InvalidOperationException>(() => CoReadInstaller.ValidateStaged(mixedPath, manifest));
        Assert.Contains("COMPLETED,CURRENT", ex.Message);

        Assert.Equal(1500, CoReadInstaller.ValidateStaged(compPath, manifest));
    }

    [Fact]
    public void Weights_surface_presets_are_explicit_and_distinct()
    {
        Assert.Equal(1.0, EmbeddingMath.Weights.SeriesRail.Genre);
        Assert.Equal(2.0, EmbeddingMath.Weights.SeriesRail.Tag);
        Assert.Equal(0.5, EmbeddingMath.Weights.SeriesRail.Quality);
        Assert.False(EmbeddingMath.Weights.SeriesRail.NormalizeEligible);

        Assert.Equal(0.45, EmbeddingMath.Weights.PersonalShelf.Genre);
        Assert.Equal(1.45, EmbeddingMath.Weights.PersonalShelf.Tag);
        Assert.Equal(0.60, EmbeddingMath.Weights.PersonalShelf.Author);
        Assert.Equal(0.0, EmbeddingMath.Weights.PersonalShelf.Quality);
        Assert.Equal(2.30, EmbeddingMath.Weights.PersonalShelf.Taste);
        Assert.Equal(8.0, EmbeddingMath.Weights.PersonalShelf.Ease);
        Assert.Equal(16.0, EmbeddingMath.Weights.PersonalShelf.EaseWithFactors);
        foreach (var (row, blend, common) in new[]
        {
            (EmbeddingMath.Weights.RecentRow, new EmbeddingMath.Weights(), 20.0),
            (EmbeddingMath.Weights.PersonalShelfRow, EmbeddingMath.Weights.PersonalShelf, 12.0),
        })
        {
            Assert.Equal(blend with { Ease = 0.0, EaseWithFactors = 4.0, FactorShare = 0.85, CommonWithFactors = common }, row);
        }

        Assert.Equal(new EmbeddingMath.Weights(FactorShare: 0.85), EmbeddingMath.Weights.ChosenSeeds);
        Assert.Equal(0.0, EmbeddingMath.Weights.PersonalShelf.FactorShare);
        Assert.Equal(0.0, EmbeddingMath.Weights.PersonalShelf.CommonWithFactors);
        Assert.Equal(0.0, EmbeddingMath.Weights.SeriesRail.Ease);
        Assert.True(EmbeddingMath.Weights.PersonalShelf.NormalizeEligible);
    }

    [Fact]
    public async Task NormAudit_records_zero_eligible_positive_requests_when_all_raw_positives_are_ineligible()
    {
        Add(1, "Seed 1", type: "manga");
        Add(100, "Seed 2", type: "manga");
        Add(2, "Excluded", type: "manhwa");
        Add(3, "Eligible Manhwa", type: "manhwa");
        WriteDump();

        var store = Store();
        var v1 = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        var v2 = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 0.9f : i == 1 ? 0.4f : 0f).ToArray());
        store.UpsertBatch([(1L, "h1", v1), (100L, "h100", v1), (2L, "h2", v2), (3L, "h3", v2)]);

        // Only excluded title 2 has a positive EASE weight; eligible title 3 is negative.
        var easePath = WriteEase((1L, 2L, 1.5f), (1L, 3L, -0.5f));
        var rec = Recommender(
            easePath: easePath,
            easeTuning: EaseTuning.Default,
            tuning: RecommenderTuning.Default with { NormalizeEligibleChannels = true });
        var audit = new ChannelNormAudit();

        await rec.GetSimilarPoolWithTraceAsync(
            seedIds: [1L, 100L],
            excludeIds: [2L],
            limit: 10,
            depth: 10,
            filters: RecommendationFilters.None with { Types = ["manhwa"] },
            funnel: null,
            feel: false,
            normAudit: audit);

        Assert.Equal(1, audit.Ease.ActiveRequests);
        Assert.Equal(1, audit.Ease.RawPositiveZeroEligibleRequests);
        Assert.Equal(1, audit.Ease.RawMaxIneligibleRequests);
        Assert.Equal(1, audit.Ease.RawMaxExcludedRequests);
        Assert.Single(audit.Ease.RawIneligibleMaxRatios);
        Assert.Equal(0.0, audit.Ease.RawIneligibleMaxRatios[0], 4);
    }

    [Fact]
    public async Task Zeroed_TasteVectorTuning_disables_taste_even_with_PersonalShelf_weights()
    {
        Add(1, "Seed");
        Add(2, "Candidate A");
        Add(3, "Candidate B");
        WriteDump();

        var store = Store();
        var v = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        store.UpsertBatch([(1L, "h1", v), (2L, "h2", v), (3L, "h3", v)]);

        // Give candidate 3 a strong taste vector alignment while keeping content vectors identical.
        var tastePath = Path.Combine(_dir, "taste-zero-test.db");
        using (var conn = new SqliteConnection($"Data Source={tastePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta (key, value) VALUES ('schemaVersion', '1'), ('dimensions', '4'), ('trainingFold', 'all');
                """;
            cmd.ExecuteNonQuery();
            void InsertVec(long id, sbyte[] vec)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO item_vectors (id, scale, vec) VALUES ($id, 0.01, $v)";
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$v", Array.ConvertAll(vec, b => unchecked((byte)b)));
                ins.ExecuteNonQuery();
            }

            InsertVec(1, [100, 0, 0, 0]);
            InsertVec(2, [0, 100, 0, 0]);
            InsertVec(3, [100, 0, 0, 0]);
        }

        var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        var tasteOpts = new TasteVectorOptions(tastePath, _dir);
        SemanticRecommender BuildWithTaste(TasteVectorTuning tasteTuning) => new(
            Options(),
            dump,
            new EmbeddingStore(Options()),
            new VectorIndexCache(Options(), dump, NullLogger<VectorIndexCache>.Instance, tasteOptions: tasteOpts),
            new RecoGraphCache(new RecoGraphOptions(Path.Combine(_dir, "absent-reco.db"), _dir), NullLogger<RecoGraphCache>.Instance),
            RecoGraphTuning.Default,
            new CoReadCache(new CoReadOptions(Path.Combine(_dir, "absent-coread.db"), _dir), NullLogger<CoReadCache>.Instance),
            CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            tasteTuning: tasteTuning);

        // Sanity check: with TasteVectorTuning.Weight > 0, candidate 3 gets positive Taste score.
        var enabledFeatures = new List<EmbeddingMath.CandidateFeatures>();
        await BuildWithTaste(TasteVectorTuning.Default).GetSimilarPoolAsync(
            seedIds: [1L],
            excludeIds: [],
            limit: 5,
            depth: 5,
            weights: EmbeddingMath.Weights.PersonalShelf,
            coGraph: false,
            coRead: false,
            taste: true,
            ease: false,
            features: enabledFeatures,
            feel: false);
        Assert.True(Assert.Single(enabledFeatures, f => f.Id == 3L).Taste > 0.5);

        // With TasteVectorTuning.Weight == 0, Taste must stay off even though PersonalShelf.Taste == 2.30.
        var disabledFeatures = new List<EmbeddingMath.CandidateFeatures>();
        await BuildWithTaste(TasteVectorTuning.Default with { Weight = 0 }).GetSimilarPoolAsync(
            seedIds: [1L],
            excludeIds: [],
            limit: 5,
            depth: 5,
            weights: EmbeddingMath.Weights.PersonalShelf,
            coGraph: false,
            coRead: false,
            taste: true,
            ease: false,
            features: disabledFeatures,
            feel: false);

        Assert.NotEmpty(disabledFeatures);
        Assert.All(disabledFeatures, f => Assert.Equal(0.0, f.Taste, 6));
    }

    [Fact]
    public async Task EaseCache_preserves_CompletionOnly_on_both_streamed_snapshot_and_in_memory_paths()
    {
        foreach (var (label, statuses, targetStatuses, expected) in new (string, string, string?, bool)[]
        {
            ("comp", "COMPLETED", null, true),
            ("mixed", "COMPLETED,CURRENT=0.5", null, false),
            ("asym", "COMPLETED", "COMPLETED,PLANNING=0.25", false),
        })
        {
            // Sorted rows -> streamed MKCEASE4 snapshot path (IsMapped == true).
            var sortedPath = WriteEaseWithStatuses($"streamed-{label}.db", statuses, targetStatuses,
                (1L, 10L, 0.5f), (2L, 10L, 0.25f));
            var sortedCache = new EaseCache(new EaseOptions(sortedPath), NullLogger<EaseCache>.Instance);
            var sortedTable = await sortedCache.GetAsync();
            Assert.NotNull(sortedTable);
            Assert.True(sortedTable!.IsMapped);
            Assert.Equal(expected, sortedTable.CompletionOnly);

            // Reload from the persisted MKCEASE4 snapshot to verify the byte survives disk roundtrip.
            var reloadedCache = new EaseCache(new EaseOptions(sortedPath), NullLogger<EaseCache>.Instance);
            var reloadedTable = await reloadedCache.GetAsync();
            Assert.NotNull(reloadedTable);
            Assert.Equal(expected, reloadedTable!.CompletionOnly);

            // Unsorted rows -> in-memory fallback path (IsMapped == false).
            var unsortedPath = Path.Combine(_dir, $"unsorted-{label}.db");
            using (var conn = new SqliteConnection($"Data Source={unsortedPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL);
                    CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO meta (key, value) VALUES ('statuses', $st), ('trainingFold', 'all');
                    INSERT INTO weight VALUES (2, 10, 0.25), (1, 10, 0.5);
                    """;
                cmd.Parameters.AddWithValue("$st", statuses);
                cmd.ExecuteNonQuery();
                if (targetStatuses is not null)
                {
                    using var tcmd = conn.CreateCommand();
                    tcmd.CommandText = "INSERT INTO meta (key, value) VALUES ('targetStatuses', $ts)";
                    tcmd.Parameters.AddWithValue("$ts", targetStatuses);
                    tcmd.ExecuteNonQuery();
                }
            }

            var unsortedCache = new EaseCache(new EaseOptions(unsortedPath), NullLogger<EaseCache>.Instance);
            var unsortedTable = await unsortedCache.GetAsync();
            await unsortedCache.SnapshotSavedForTest;
            Assert.NotNull(unsortedTable);
            Assert.False(unsortedTable!.IsMapped);
            Assert.Equal(expected, unsortedTable.CompletionOnly);
        }
    }

    [Fact]
    public void Wave2_artifact_tags_and_EASE_format_version_protect_pre_Wave2_clients()
    {
        // Separate release tags keep v0.41.0 and older clients on their legacy completion-only EASE
        // and pre-Wave-2 page-share tables.
        Assert.Equal("ease-table-v2-latest", EaseInstaller.ReleaseTag);
        Assert.Equal("page-share-v2-latest", PageShareInstaller.ReleaseTag);
        Assert.Equal("page-share-feel-v2-latest", PageShareInstaller.FeelReleaseTag);
        Assert.Equal(2, EaseInstaller.SupportedFormatVersion);

        // Pre-Wave-2 clients (maxSupportedFormatVersion == 1) refuse a formatVersion 2 mixed-status
        // EASE manifest and staged DB, while Wave 2 clients accept both format 1 and format 2.
        Assert.True(ArtifactChecks.IsManifestFormatNewer(2, maxSupportedFormatVersion: 1));
        Assert.False(ArtifactChecks.IsManifestFormatNewer(1, maxSupportedFormatVersion: 2));
        Assert.False(ArtifactChecks.IsManifestFormatNewer(2, maxSupportedFormatVersion: 2));

        var fmt2Path = WriteEaseWithStatuses("ease-fmt2.db", "COMPLETED,CURRENT=0.5", null, (1L, 2L, 0.8f));
        using (var conn = new SqliteConnection($"Data Source={fmt2Path};Pooling=False"))
        {
            conn.Open();
            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE meta SET value = '2' WHERE key = 'formatVersion'";
            upd.ExecuteNonQuery();

            Assert.Throws<InvalidOperationException>(() =>
                ArtifactChecks.RequireCompatibleFormat(conn, maxSupportedFormatVersion: 1, "EASE table"));
            ArtifactChecks.RequireCompatibleFormat(conn, EaseInstaller.SupportedFormatVersion, "EASE table");
        }
    }

    private string WriteEaseWithStatuses(string fileName, string statuses, params (long Seed, long Target, float Weight)[] rows) =>
        WriteEaseWithStatuses(fileName, statuses, targetStatuses: null, rows);

    private string WriteEaseWithStatuses(string fileName, string statuses, string? targetStatuses, params (long Seed, long Target, float Weight)[] rows)
    {
        var path = Path.Combine(_dir, fileName);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE weight (
                seed_id INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                weight  REAL    NOT NULL,
                PRIMARY KEY (seed_id, item_id)
            ) WITHOUT ROWID;
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta (key, value) VALUES
                ('schemaVersion', '1'),
                ('formatVersion', '1'),
                ('statuses', $st),
                ('trainingFold', 'all'),
                ('reserveSpec', 'none');
            """;
        cmd.Parameters.AddWithValue("$st", statuses);
        cmd.ExecuteNonQuery();

        if (targetStatuses is not null)
        {
            using var tcmd = conn.CreateCommand();
            tcmd.CommandText = "INSERT INTO meta (key, value) VALUES ('targetStatuses', $ts)";
            tcmd.Parameters.AddWithValue("$ts", targetStatuses);
            tcmd.ExecuteNonQuery();
        }

        foreach (var (s, t, w) in rows)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO weight (seed_id, item_id, weight) VALUES ($s, $t, $w)";
            ins.Parameters.AddWithValue("$s", s);
            ins.Parameters.AddWithValue("$t", t);
            ins.Parameters.AddWithValue("$w", w);
            ins.ExecuteNonQuery();
        }

        return path;
    }

    private static void WriteCoReadArtifact(string path, string statuses)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using var schema = conn.CreateCommand();
        schema.Transaction = tx;
        schema.CommandText = """
            CREATE TABLE pair (
                a_id     INTEGER NOT NULL,
                b_id     INTEGER NOT NULL,
                support  INTEGER NOT NULL,
                strength REAL    NOT NULL,
                PRIMARY KEY (a_id, b_id)
            ) WITHOUT ROWID;
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta (key, value) VALUES
                ('schemaVersion', '1'),
                ('formatVersion', '1'),
                ('trainingFold', 'all'),
                ('reserveSpec', 'none'),
                ('statuses', $st);
            """;
        schema.Parameters.AddWithValue("$st", statuses);
        schema.ExecuteNonQuery();

        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO pair (a_id, b_id, support, strength) VALUES ($a, $b, 5, 0.5)";
        var pa = ins.Parameters.Add("$a", SqliteType.Integer);
        var pb = ins.Parameters.Add("$b", SqliteType.Integer);
        for (var i = 1; i <= 1500; i++)
        {
            pa.Value = i;
            pb.Value = i + 100_000;
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }
}
