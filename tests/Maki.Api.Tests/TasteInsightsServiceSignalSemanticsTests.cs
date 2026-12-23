using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Data.Identity;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Wave 1 signal precedence in <see cref="TasteInsightsService"/>: Dropped, ignored, and disliked
/// series stay in descriptive charts (observed membership) while leaving positive recommendation
/// inputs (ShelfPicks, SideLanes, and TasteGroup SeedIds/Picks).
/// </summary>
public class TasteInsightsServiceSignalSemanticsTests : IDisposable
{
    private const int Dim = 8;
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly TestDb _db = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-insights-{Guid.NewGuid():N}");
    private readonly DumpDbBuilder _dump = new();
    private readonly EmbeddingStore _embeddings;
    private readonly VectorIndexCache _indexCache;

    public TasteInsightsServiceSignalSemanticsTests()
    {
        Directory.CreateDirectory(_dir);
        var embPath = Path.Combine(_dir, "embeddings.db");
        var embOpts = new EmbeddingOptions(_dir, embPath, _dir, EmbeddingModelProfile.Base with { Dimensions = Dim });
        var dumpOpts = new MangaBakaDumpOptions(_dump.Path, _dir);
        _embeddings = new EmbeddingStore(embOpts);
        _indexCache = new VectorIndexCache(embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance);
    }

    public void Dispose()
    {
        _dump.Dispose();
        _db.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static float[] Unit(params float[] values)
    {
        var v = new float[Dim];
        Array.Copy(values, v, Math.Min(values.Length, Dim));
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0)
        {
            for (var i = 0; i < v.Length; i++) v[i] /= norm;
        }

        return v;
    }

    private TasteInsightsService Service()
    {
        var settings = new FakeAppSettings();
        var behavioral = new BehavioralTasteService(TasteTuning.Default);
        var seedWeights = new SeedWeightService(behavioral, TasteTuning.Default, settings);
        var store = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_dump.Path, _dir), NullLogger<MangaBakaLocalStore>.Instance);
        return new TasteInsightsService(
            _db.ScopeFactory(), seedWeights, store, _indexCache, _embeddings,
            NullLogger<TasteInsightsService>.Instance);
    }

    private int SeedLibraryRead(int mbId, string type, string[] genres, ReadingStatus status = ReadingStatus.Completed,
        bool ignored = false, bool disliked = false)
    {
        var sid = _db.SeedSeries($"Series {mbId}", configure: s =>
        {
            s.MangaBakaId = mbId;
            s.Type = type;
            s.Genres = [.. genres];
        });
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = sid, RelativePath = $"s-{mbId}.cbz", DateAdded = Now };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var ch = new Chapter { SeriesId = sid, Number = 1, ChapterFileId = file.Id };
        db.Chapters.Add(ch);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = 1, SeriesId = sid, ChapterId = ch.Id,
            PageIndex = 19, PageCount = 20, Completed = true, ReadSeconds = 600,
            StartedAt = Now.AddDays(-10), UpdatedAt = Now.AddDays(-10),
        });
        db.SaveChanges();
        db.UserSeriesStates.Single(u => u.UserId == 1 && u.SeriesId == sid).Status = status;
        if (ignored)
        {
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride
            {
                UserId = 1, ProviderId = mbId, IgnoreAsSeed = true,
            });
        }

        if (disliked)
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = mbId, Sentiment = RecommendationSentiment.Disliked, Revision = 1,
            });
        }

        db.SaveChanges();
        return sid;
    }

    [Fact]
    public async Task Dropped_ignored_and_disliked_series_do_not_steer_shelf_picks_side_lanes_or_group_seeds()
    {
        var batch = new List<(long, string, float[])>();

        // 4 active read Action+Fantasy manga (ids 101..104) along axis 0, and 4 active read
        // Action+Sci-Fi manga (ids 105..108) near axis 0; each pair holds 4/12 = 33% (<= MaxShare).
        for (var id = 101; id <= 104; id++)
        {
            _dump.AddSeries(id, $"Action Fantasy {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0.05f * (id - 100), 0f)));
            SeedLibraryRead(id, "manga", ["Action", "Fantasy"], ReadingStatus.Completed);
        }

        for (var id = 105; id <= 108; id++)
        {
            _dump.AddSeries(id, $"Action SciFi {id}", rating: 80, genresJson: "[\"Action\",\"Sci-Fi\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0.05f * (id - 104))));
            SeedLibraryRead(id, "manga", ["Action", "Sci-Fi"], ReadingStatus.Completed);
        }

        // 4 read Romance+Comedy manhwa (ids 201..204) along axis 1: ALL ineligible for positive seeding
        // (2 Dropped without negative rating, 1 ignored, 1 disliked).
        // As a side lane (manhwa+romance = 4/12 = 33%), they WOULD form a side lane and steer
        // ShelfPicks + group SeedIds if TasteInsightsService failed to intersect with Effective.EligibleIds.
        _dump.AddSeries(201, "Dropped Romance 1", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
        _dump.AddSeries(202, "Dropped Romance 2", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
        _dump.AddSeries(203, "Ignored Romance 3", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
        _dump.AddSeries(204, "Disliked Romance 4", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
        batch.Add((201, "h201", Unit(0f, 1f, 0.02f, 0f)));
        batch.Add((202, "h202", Unit(0f, 1f, 0.04f, 0f)));
        batch.Add((203, "h203", Unit(0f, 1f, 0.06f, 0f)));
        batch.Add((204, "h204", Unit(0f, 1f, 0.08f, 0f)));
        SeedLibraryRead(201, "manhwa", ["Romance", "Comedy"], ReadingStatus.Dropped);
        SeedLibraryRead(202, "manhwa", ["Romance", "Comedy"], ReadingStatus.Dropped);
        SeedLibraryRead(203, "manhwa", ["Romance", "Comedy"], ReadingStatus.Completed, ignored: true);
        SeedLibraryRead(204, "manhwa", ["Romance", "Comedy"], ReadingStatus.Completed, disliked: true);

        // Unread shelf candidates for ShelfPicks: 2 Action-aligned, 2 Romance-aligned.
        for (var id = 301; id <= 302; id++)
        {
            _dump.AddSeries(id, $"Unread Action {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0f)));
            _db.SeedSeries($"Unread Action {id}", configure: s => { s.MangaBakaId = id; s.Type = "manga"; s.Genres = ["Action", "Fantasy"]; });
        }

        for (var id = 303; id <= 304; id++)
        {
            _dump.AddSeries(id, $"Unread Romance {id}", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(0f, 1f, 0f, 0f)));
            _db.SeedSeries($"Unread Romance {id}", configure: s => { s.MangaBakaId = id; s.Type = "manhwa"; s.Genres = ["Romance", "Comedy"]; });
        }

        // Unowned catalogue items in Action+Fantasy and Romance+Comedy for group Picks.
        _dump.AddSeries(401, "Cat Action", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
        _dump.AddSeries(402, "Cat Romance", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
        batch.Add((401, "h401", Unit(1f, 0f, 0f, 0f)));
        batch.Add((402, "h402", Unit(0f, 1f, 0f, 0f)));

        _embeddings.EnsureSchema();
        _embeddings.UpsertBatch(batch);

        var insights = await Service().GetAsync(new TestCurrentUser(1), TasteView.Read, refresh: true);

        // 1. SideLanes: the ineligible Romance manhwa titles must NOT form a side lane.
        Assert.NotNull(insights.SideLanes);
        var ineligible = new HashSet<long> { 201, 202, 203, 204 };
        Assert.All(insights.SideLanes!, lane => Assert.DoesNotContain(lane.SeedIds, ineligible.Contains));
        Assert.DoesNotContain(insights.SideLanes!, lane => lane.Bucket == "romance");

        // 2. ShelfPicks: positive centroid & reason counts must exclude all 4 Romance titles, so
        // Action unread picks lead and Romance unread picks get no Romance/Comedy reason.
        Assert.NotNull(insights.ShelfPicks);
        Assert.NotEmpty(insights.ShelfPicks!);
        Assert.Contains(insights.ShelfPicks![0].MangaBakaId, new long[] { 301, 302 });
        Assert.All(insights.ShelfPicks!.Where(p => p.MangaBakaId is 303 or 304),
            p => Assert.True(p.Reason is not ("Romance" or "Comedy")));

        // 3. Groups: descriptive Romance+Comedy group may still exist from observed membership,
        // but its SeedIds and Picks must be empty (0 effective members), and NO group may include
        // ineligible SeedIds.
        Assert.NotEmpty(insights.Groups);
        Assert.All(insights.Groups, g => Assert.DoesNotContain(g.SeedIds, ineligible.Contains));
        var romanceGroup = insights.Groups.FirstOrDefault(g => g.Tags.Contains("Romance"));
        Assert.NotNull(romanceGroup);
        Assert.Equal(4, romanceGroup!.Size);
        Assert.Empty(romanceGroup.SeedIds);
        Assert.Empty(romanceGroup.Picks);

        var actionFantasyGroup = insights.Groups.FirstOrDefault(g => g.Tags.Contains("Fantasy"));
        Assert.NotNull(actionFantasyGroup);
        Assert.Equal(4, actionFantasyGroup!.SeedIds.Count);
        Assert.Contains(actionFantasyGroup.Picks, p => p.ProviderId == "401");

        // 4. A title read on a linked tracker is no news either.
        using (var db = _db.NewContext())
        {
            db.MangaListSignals.Add(new MangaListSignal { UserId = 1, Service = "mal", RemoteId = "9", MangaBakaId = 401, Status = MangaListStatus.Dropped });
            await UserSettingsStore.SetAsync(db, 1, SettingKeys.RecommendationsMangaListsSourceKey("mal"), "true");
        }

        var linked = await Service().GetAsync(new TestCurrentUser(1), TasteView.Read, refresh: true);
        Assert.DoesNotContain(linked.Groups.SelectMany(g => g.Picks), p => p.ProviderId == "401");
    }

    [Fact]
    public async Task Duplicate_copy_read_and_dropped_does_not_steer_taste_insights_when_unread_copy_is_eligible()
    {
        var batch = new List<(long, string, float[])>();

        for (var id = 101; id <= 104; id++)
        {
            _dump.AddSeries(id, $"Action Fantasy {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0.05f * (id - 100), 0f)));
            SeedLibraryRead(id, "manga", ["Action", "Fantasy"], ReadingStatus.Completed);
        }

        for (var id = 105; id <= 108; id++)
        {
            _dump.AddSeries(id, $"Action SciFi {id}", rating: 80, genresJson: "[\"Action\",\"Sci-Fi\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0.05f * (id - 104))));
            SeedLibraryRead(id, "manga", ["Action", "Sci-Fi"], ReadingStatus.Completed);
        }

        // For ids 201..204: Copy A is read and Dropped; Copy B is unread but independently eligible
        // (manual PlanToRead), so Effective.EligibleIds contains 201..204 while EffectiveSignals does not.
        for (var id = 201; id <= 204; id++)
        {
            _dump.AddSeries(id, $"Romance Dup {id}", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(0f, 1f, 0.02f * (id - 200), 0f)));
            SeedLibraryRead(id, "manhwa", ["Romance", "Comedy"], ReadingStatus.Dropped);
            var unreadCopy = _db.SeedSeries($"Romance Unread Dup {id}", configure: s =>
            {
                s.MangaBakaId = id;
                s.Type = "manhwa";
                s.Genres = ["Romance", "Comedy"];
            });
            using var db = _db.NewContext();
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = 1,
                SeriesId = unreadCopy,
                Status = ReadingStatus.PlanToRead,
                StatusChangedAt = Now,
                UpdatedAt = Now,
            });
            db.SaveChanges();
        }

        for (var id = 301; id <= 302; id++)
        {
            _dump.AddSeries(id, $"Unread Action {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0f)));
            _db.SeedSeries($"Unread Action {id}", configure: s => { s.MangaBakaId = id; s.Type = "manga"; s.Genres = ["Action", "Fantasy"]; });
        }

        for (var id = 303; id <= 304; id++)
        {
            _dump.AddSeries(id, $"Unread Romance {id}", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(0f, 1f, 0f, 0f)));
            _db.SeedSeries($"Unread Romance {id}", configure: s => { s.MangaBakaId = id; s.Type = "manhwa"; s.Genres = ["Romance", "Comedy"]; });
        }

        _dump.AddSeries(401, "Cat Action", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
        _dump.AddSeries(402, "Cat Romance", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
        batch.Add((401, "h401", Unit(1f, 0f, 0f, 0f)));
        batch.Add((402, "h402", Unit(0f, 1f, 0f, 0f)));

        _embeddings.EnsureSchema();
        _embeddings.UpsertBatch(batch);

        var insights = await Service().GetAsync(new TestCurrentUser(1), TasteView.Read, refresh: true);

        var droppedDupIds = new HashSet<long> { 201, 202, 203, 204 };
        Assert.NotNull(insights.SideLanes);
        Assert.All(insights.SideLanes!, lane => Assert.DoesNotContain(lane.SeedIds, droppedDupIds.Contains));
        Assert.DoesNotContain(insights.SideLanes!, lane => lane.Bucket == "romance");

        Assert.NotNull(insights.ShelfPicks);
        Assert.NotEmpty(insights.ShelfPicks!);
        Assert.Contains(insights.ShelfPicks![0].MangaBakaId, new long[] { 301, 302 });
        Assert.All(insights.ShelfPicks!.Where(p => p.MangaBakaId is 303 or 304),
            p => Assert.True(p.Reason is not ("Romance" or "Comedy")));

        var romanceGroup = insights.Groups.FirstOrDefault(g => g.Tags.Contains("Romance"));
        Assert.NotNull(romanceGroup);
        Assert.Equal(4, romanceGroup!.Size);
        Assert.Empty(romanceGroup.SeedIds);
        Assert.Empty(romanceGroup.Picks);
    }
}
