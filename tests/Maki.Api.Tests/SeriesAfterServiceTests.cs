using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data.Identity;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What the series page suggests after a finished series, and what it keeps to itself.</summary>
public sealed class SeriesAfterServiceTests : IDisposable
{
    private const int Seed = 10;
    private const int Sequel = 11;
    private const int SameAuthor = 12;
    private const int Feel = 13;
    private const int NextFeel = 14;
    private const string Author = """["Yoshitoki Ooima"]""";

    private readonly TestDb _db = new();
    private readonly DumpDbBuilder _dump = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-after-tests", Guid.NewGuid().ToString("N"));
    private readonly int _user;
    private readonly int _series;
    private readonly List<long> _pool = [Feel, NextFeel];

    public SeriesAfterServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _user = _db.SeedUser();
        _series = _db.SeedSeries("Seed", configure: s =>
        {
            s.Status = SeriesStatus.Completed;
            s.MangaBakaId = Seed;
        });
        _dump.AddSeries(Seed, "Seed", authorsJson: Author, sequels: $"[{Sequel}]", popularity: 1);
        _dump.AddSeries(Sequel, "Sequel", year: 2016, popularity: 5);
        _dump.AddSeries(SameAuthor, "Same author", authorsJson: Author, totalChapters: "204", popularity: 2);
        _dump.AddSeries(Feel, "Feel", totalChapters: "44", popularity: 3);
        _dump.AddSeries(NextFeel, "Next feel", contentRating: "erotica", popularity: 4);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _dump.Dispose();
        _db.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }

    private sealed class PoolRecommender(List<long> pool) : SemanticRecommender(
        new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base),
        new MangaBakaDumpOptions("", ""),
        new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)),
        null!, null!, RecoGraphTuning.Default, null!, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance)
    {
        public override bool IsReady() => true;
        public override string? IndexStamp => "test";
        public override int VoteGraphGeneration => 0;

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            int limit, RecommendationFilters? filters = null, double obscurity = 0,
            IReadOnlyDictionary<long, double>? seedWeights = null,
            IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool? feel = null, CancellationToken ct = default, bool useRanker = false, bool rankerOnLanes = false) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>([.. pool.Select(id =>
                new MangaBakaRecommendation($"{id}", $"Series {id}", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null))]);
    }

    private sealed class NothingHidden(int userId) : IUserSettings
    {
        public int UserId => userId;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private async Task<SeriesAfterDto?> AfterAsync(
        DateTime? finishedAt = null, string ceiling = "erotica", bool allRootFolders = true)
    {
        var options = new MangaBakaDumpOptions(_dump.Path, _dir);
        var store = new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance);
        var catalogue = new CatalogueIndexCache(options, NullLogger<CatalogueIndexCache>.Instance);
        await catalogue.GetAsync();
        var db = _db.NewContext(_user, allRootFolders);
        var user = new TestCurrentUser(_user, allRootFolders: allRootFolders, maxContentRating: ceiling);
        return await new SeriesAfterService(
            db, user, store,
            new SimilarSeriesService(new PoolRecommender(_pool), new FakeAppSettings(), NullLogger<SimilarSeriesService>.Instance),
            catalogue,
            new RecommendationFeedbackService(db, store, user, new TestLocalizer()),
            new HiddenContentService(new NothingHidden(_user), null!, catalogue, store)).ForAsync(_series, finishedAt, default);
    }

    private static string[] Kinds(SeriesAfterDto? after) => [.. (after?.Picks ?? []).Select(p => $"{p.Kind} {p.Item.ProviderId}")];

    private int Own(int mangaBakaId, Action<UserSeriesState>? state = null)
    {
        var id = _db.SeedSeries($"Owned {mangaBakaId}", configure: s => s.MangaBakaId = mangaBakaId);
        using var db = _db.NewContext();
        var row = new UserSeriesState { UserId = _user, SeriesId = id };
        state?.Invoke(row);
        db.UserSeriesStates.Add(row);
        db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task The_story_comes_first_then_the_author_then_the_feel()
    {
        Assert.Equal([$"story {Sequel}", $"author {SameAuthor}", $"feel {Feel}"], Kinds(await AfterAsync()));
    }

    [Fact]
    public async Task An_owned_series_is_offered_to_read_and_a_finished_one_is_not()
    {
        var owned = Own(Sequel);
        Own(SameAuthor, s => s.Status = ReadingStatus.Completed);

        var after = await AfterAsync();

        Assert.Equal([$"story {Sequel}", $"feel {Feel}"], Kinds(after));
        Assert.Equal(owned, after!.Picks[0].SeriesId);
        Assert.Null(after.Picks[1].SeriesId);
    }

    [Fact]
    public async Task A_series_in_a_folder_the_reader_may_not_see_is_not_offered_to_add()
    {
        Own(Sequel);
        using (var db = _db.NewContext())
        {
            var folder = db.Series.Where(s => s.Id == _series).Select(s => s.RootFolderId).Single();
            db.UserRootFolders.Add(new UserRootFolder { UserId = _user, RootFolderId = folder });
            db.SaveChanges();
        }

        Assert.Equal([$"author {SameAuthor}", $"feel {Feel}"], Kinds(await AfterAsync(allRootFolders: false)));
    }

    [Fact]
    public async Task Of_two_copies_the_one_that_is_not_archived_counts()
    {
        var archived = Own(Sequel);
        var kept = Own(Sequel);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == archived).ArchivedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        Assert.Equal(kept, (await AfterAsync())!.Picks[0].SeriesId);
    }

    [Fact]
    public async Task What_the_reader_dismissed_or_may_not_see_stays_out()
    {
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = _user, ProviderId = Sequel, Suppression = RecommendationSuppression.Hidden,
            });
            db.SaveChanges();
        }

        _dump.AddSeries(20, "Adult by the same author", authorsJson: Author, contentRating: "erotica", popularity: 1);

        Assert.Equal([$"author {SameAuthor}", $"feel {Feel}"], Kinds(await AfterAsync(ceiling: "safe")));
    }

    [Fact]
    public async Task Not_now_lasts_until_the_series_is_finished_again()
    {
        var finished = new DateTime(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = _user, SeriesId = _series, ArchiveHintDismissedAt = finished.AddHours(1),
            });
            db.SaveChanges();
        }

        Assert.Null(await AfterAsync(finished));
        Assert.Null(await AfterAsync());
        Assert.NotNull(await AfterAsync(finished.AddDays(30)));
    }

    [Fact]
    public async Task Without_anything_to_suggest_there_is_no_panel()
    {
        _pool.Clear();
        Own(Sequel, s => s.Status = ReadingStatus.Dropped);
        Own(SameAuthor, s => s.Status = ReadingStatus.Dropped);

        Assert.Null(await AfterAsync());
    }
}
