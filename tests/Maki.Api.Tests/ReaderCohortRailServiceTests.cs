using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data.Identity;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The cohort rail takes its slots before hydration. A candidate list that leads with titles above
/// the reader's ceiling must not leave them with a short rail, so the ceiling has to be part of the
/// predicate that decides who takes a slot.
/// </summary>
public sealed class ReaderCohortRailServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly DumpDbBuilder _dump = new();
    private readonly string _vectorDir = Path.Combine(Path.GetTempPath(), "maki-cohort-rail-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _dump.Dispose();
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_vectorDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Ranks adult titles first and honours the predicate the rail hands it, like the real service.</summary>
    private sealed class FixedCandidates(params long[] ids) : ReaderCohortService(
        null!, null!, null!, null!, null!, NullLogger<ReaderCohortService>.Instance)
    {
        public override Task<CohortDraw?> GetDrawAsync(
            ICurrentUser scope, IReadOnlySet<long> owned, Func<long, bool>? accept, int limit, int? onlyCohort,
            CancellationToken ct = default) =>
            Task.FromResult<CohortDraw?>(new CohortDraw(
                ids.Where(id => !owned.Contains(id) && (accept?.Invoke(id) ?? true)).Take(limit)
                    .Select(id => new CohortPick(id, Cohort: 0, Share: 0.5)).ToList(),
                [new CohortGroup(0, 1.0, [])]));
    }

    private ReaderCohortRailService Rail(bool indexed = true)
    {
        _dump.AddSeries(11, "Adult One", contentRating: "pornographic", rating: 80)
            .AddSeries(12, "Adult Two", contentRating: "pornographic", rating: 80)
            .AddSeries(13, "Fine One", contentRating: "suggestive", rating: 80)
            .AddSeries(14, "Fine Two", contentRating: "safe", rating: 80);
        var options = new MangaBakaDumpOptions(_dump.Path, Path.GetTempPath());
        Directory.CreateDirectory(_vectorDir);
        var embedding = new EmbeddingOptions(_vectorDir, Path.Combine(_vectorDir, "embeddings.db"), _vectorDir,
            EmbeddingModelProfile.Base with { Dimensions = 4 });
        var vectors = new EmbeddingStore(embedding);
        vectors.EnsureSchema();
        if (indexed)
        {
            vectors.UpsertBatch(
            [
                (11L, "h", [1f, 0f, 0f, 0f]), (12L, "h", [0f, 1f, 0f, 0f]),
                (13L, "h", [0f, 0f, 1f, 0f]), (14L, "h", [0f, 0f, 0f, 1f]),
            ]);
        }

        var settings = new FakeAppSettings();
        return new ReaderCohortRailService(
            _db.ScopeFactory(),
            new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings),
            new FixedCandidates(11, 12, 13, 14),
            new VectorIndexCache(embedding, options, NullLogger<VectorIndexCache>.Instance),
            new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance),
            NullLogger<ReaderCohortRailService>.Instance);
    }

    [Fact]
    public async Task A_restricted_reader_gets_a_full_rail_when_the_best_ranked_titles_are_over_their_ceiling()
    {
        _db.SeedSeries("Owned", configure: s => s.MangaBakaId = 99);

        var rail = await Rail().GetAsync(new TestCurrentUser(1), filters: null, limit: 2);

        Assert.NotNull(rail);
        Assert.Equal(["13", "14"], rail.Items.Select(i => i.ProviderId).Order());
    }

    // Without the vector index the rail applied only the content ceiling, so a reader's never-show list and
    // Discover filters were dropped (bug hunt L18-01).
    [Fact]
    public async Task Without_the_index_the_rail_is_left_out_rather_than_offered_unfiltered()
    {
        _db.SeedSeries("Owned", configure: s => s.MangaBakaId = 99);
        var rail = Rail(indexed: false);

        // Without the index the ceiling applies only at hydration, so the draw is made deep enough to reach
        // the titles under it.
        var unfiltered = await rail.GetAsync(new TestCurrentUser(1), filters: null, limit: 4);
        var hidden = await rail.GetAsync(new TestCurrentUser(1),
            new RecommendationFilters(Hidden: [new CatalogueTerm(CatalogueRules.Genre, "Romance")]), limit: 4);

        Assert.NotNull(unfiltered);
        Assert.Null(hidden);
    }

    // The server attaches empty never-show, rule and credit lists to every request, and the check compared the
    // filters with None by record equality, which compares lists by reference: every reader lost the rail.
    [Fact]
    public async Task Without_the_index_empty_lists_still_count_as_no_filter()
    {
        _db.SeedSeries("Owned", configure: s => s.MangaBakaId = 99);

        var rail = await Rail(indexed: false).GetAsync(new TestCurrentUser(1),
            new RecommendationFilters(Rules: [], Hidden: [], Credits: []), limit: 4);

        Assert.NotNull(rail);
    }

    [Fact]
    public async Task ReaderCohortService_duplicate_dropped_copy_does_not_supply_read_evidence_for_placement()
    {
        Directory.CreateDirectory(_vectorDir);
        var cohortDb = Path.Combine(_vectorDir, "reader-cohorts.db");
        using (var conn = new SqliteConnection($"Data Source={cohortDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE cohort_item (cohort INTEGER NOT NULL, id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, id));
                CREATE TABLE item_global (id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('formatVersion', '1'), ('reserveSpec', 'none'), ('generatedAt', '2026-12-01T00:00:00Z');
                INSERT INTO cohort VALUES (0, 100, 1.0, X'01020304');
                INSERT INTO item_global VALUES (101, 40, 20, 8.0), (102, 40, 20, 8.0), (103, 40, 20, 8.0), (201, 40, 20, 8.0);
                INSERT INTO cohort_item VALUES (0, 101, 35, 15, 8.5), (0, 102, 35, 15, 8.5), (0, 103, 35, 15, 8.5), (0, 201, 35, 15, 8.5);
                """;
            cmd.ExecuteNonQuery();
        }

        // For each id 101..103: Copy A was read and Dropped; Copy B is unread and independently eligible.
        // Without EffectiveSignals filtering, ReaderCohortService would place the reader in cohort 0
        // and recommend 201 using the dropped copies' read history.
        var now = DateTime.UtcNow;
        foreach (var mbId in new[] { 101, 102, 103 })
        {
            var droppedCopy = _db.SeedSeries($"Dropped {mbId}", configure: s => s.MangaBakaId = mbId);
            var unreadCopy = _db.SeedSeries($"Unread {mbId}", configure: s => s.MangaBakaId = mbId);
            using var db = _db.NewContext();
            var file = new ChapterFile { SeriesId = droppedCopy, RelativePath = $"rc-{mbId}.cbz", DateAdded = now };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var ch = new Chapter { SeriesId = droppedCopy, Number = 1, ChapterFileId = file.Id };
            db.Chapters.Add(ch);
            db.SaveChanges();
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = droppedCopy, ChapterId = ch.Id,
                PageCount = 20, Completed = true, StartedAt = now, UpdatedAt = now,
            });
            db.SaveChanges();
            db.UserSeriesStates.Single(u => u.UserId == 1 && u.SeriesId == droppedCopy).Status = ReadingStatus.Dropped;
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = 1, SeriesId = unreadCopy, Status = ReadingStatus.PlanToRead,
                StatusChangedAt = now, UpdatedAt = now,
            });
            db.SaveChanges();
        }

        var settings = new FakeAppSettings();
        var cohorts = new ReaderCohortCache(new ReaderCohortOptions(cohortDb, _vectorDir), NullLogger<ReaderCohortCache>.Instance);
        var svc = new ReaderCohortService(
            _db.ScopeFactory(),
            new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings),
            cohorts,
            ReaderCohortTuning.Default,
            settings,
            NullLogger<ReaderCohortService>.Instance);

        var draw = await svc.GetDrawAsync(new TestCurrentUser(1), new HashSet<long> { 101, 102, 103 }, accept: null, limit: 10, onlyCohort: null);
        Assert.Null(draw);

        // Positive control: once the reader actually marks the unread copies Completed (with no
        // dropped status), the same cohort DB places them and draws pick 201.
        using (var db = _db.NewContext())
        {
            foreach (var state in db.UserSeriesStates.Where(u => u.UserId == 1 && u.Status == ReadingStatus.PlanToRead))
            {
                state.Status = ReadingStatus.Completed;
            }

            db.SaveChanges();
        }

        var placed = await svc.GetDrawAsync(new TestCurrentUser(1), new HashSet<long> { 101, 102, 103 }, accept: null, limit: 10, onlyCohort: null);
        Assert.NotNull(placed);
        Assert.Contains(placed!.Picks, p => p.Id == 201L);
    }
}
