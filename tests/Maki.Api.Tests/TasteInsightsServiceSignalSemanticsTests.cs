using Maki.Metadata.Tests;
namespace Maki.Api.Tests;
public class TasteInsightsServiceSignalSemanticsTests : IDisposable {
    private const int Dim = 8;
    private static readonly DateTime Now = DateTime.UtcNow;
    private readonly TestDb _db = new();
    private readonly string _dir = Combine(GetTempPath(), $"maki-insights-{Guid.NewGuid():N}");
    private readonly DumpDbBuilder _dump = new();
    private readonly EmbeddingStore _embeddings;
    private readonly VectorIndexCache _indexCache;
    public TasteInsightsServiceSignalSemanticsTests() {
        Directory.CreateDirectory(_dir);
        var embPath = Combine(_dir, "embeddings.db");
        var embOpts = new EmbeddingOptions(_dir, embPath, _dir, EmbeddingModelProfile.Base with { Dimensions = Dim });
        var dumpOpts = new MangaBakaDumpOptions(_dump.Path, _dir);
        _embeddings = new EmbeddingStore(embOpts);
        _indexCache = new VectorIndexCache(embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance);
    }
    public void Dispose() {
        _dump.Dispose();
        _db.Dispose();
        if (Directory.Exists(_dir)) { Directory.Delete(_dir, recursive: true); }
    }
    private static float[] Unit(params float[] values) {
        var v = new float[Dim];
        Array.Copy(values, v, Math.Min(values.Length, Dim));
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) { for (var i = 0; i < v.Length; i++) v[i] /= norm; }
        return v;
    }
    private TasteInsightsService Service() {
        var settings = new FakeAppSettings();
        var behavioral = new BehavioralTasteService(TasteTuning.Default);
        var seedWeights = new SeedWeightService(behavioral, TasteTuning.Default, settings);
        var store = new MangaBakaLocalStore(new MangaBakaDumpOptions(_dump.Path, _dir), NullLogger<MangaBakaLocalStore>.Instance);
        return new TasteInsightsService(_db.ScopeFactory(), seedWeights, store, _indexCache, _embeddings, NullLogger<TasteInsightsService>.Instance);
    }
    private int SeedLibraryRead(int mbId, string type, string[] genres, ReadingStatus status = ReadingStatus.Completed, bool ignored = false, bool disliked = false) {
        var sid = _db.SeedSeries($"Series {mbId}", configure: s => { s.MangaBakaId = mbId; s.Type = type; s.Genres = [.. genres]; });
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = sid, RelativePath = $"s-{mbId}.cbz", DateAdded = Now };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var ch = new Chapter { SeriesId = sid, Number = 1, ChapterFileId = file.Id };
        db.Chapters.Add(ch);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = sid, ChapterId = ch.Id, PageIndex = 19, PageCount = 20, Completed = true, ReadSeconds = 600, StartedAt = Now.AddDays(-10), UpdatedAt = Now.AddDays(-10), });
        db.SaveChanges();
        db.UserSeriesStates.Single(u => u.UserId == 1 && u.SeriesId == sid).Status = status;
        if (ignored) {
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride { UserId = 1, ProviderId = mbId, IgnoreAsSeed = true, });
        }
        if (disliked) {
            db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = 1, ProviderId = mbId, Sentiment = RecommendationSentiment.Disliked, Revision = 1, });
        }
        db.SaveChanges();
        return sid;
    }
    [Fact] public async Task Dropped_ignored_and_disliked_series_do_not_steer_shelf_picks_side_lanes_or_group_seeds() {
        var batch = new List<(long, string, float[])>();
        for (var id = 101; id <= 104; id++) {
            _dump.AddSeries(id, $"Action Fantasy {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0.05f * (id - 100), 0f)));
            SeedLibraryRead(id, "manga", ["Action", "Fantasy"], ReadingStatus.Completed);
        }
        for (var id = 105; id <= 108; id++) {
            _dump.AddSeries(id, $"Action SciFi {id}", rating: 80, genresJson: "[\"Action\",\"Sci-Fi\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0.05f * (id - 104))));
            SeedLibraryRead(id, "manga", ["Action", "Sci-Fi"], ReadingStatus.Completed);
        }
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
        for (var id = 301; id <= 302; id++) {
            _dump.AddSeries(id, $"Unread Action {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0f)));
            _db.SeedSeries($"Unread Action {id}", configure: s => { s.MangaBakaId = id; s.Type = "manga"; s.Genres = ["Action", "Fantasy"]; });
        }
        for (var id = 303; id <= 304; id++) {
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
        NotNull(insights.SideLanes);
        var ineligible = new HashSet<long> { 201, 202, 203, 204 };
        All(insights.SideLanes!, lane => DoesNotContain(lane.SeedIds, ineligible.Contains));
        DoesNotContain(insights.SideLanes!, lane => lane.Bucket == "romance");
        NotNull(insights.ShelfPicks);
        NotEmpty(insights.ShelfPicks!);
        Contains(insights.ShelfPicks![0].MangaBakaId, new long[] { 301, 302 });
        All(insights.ShelfPicks!.Where(p => p.MangaBakaId is 303 or 304), p => True(p.Reason is not ("Romance" or "Comedy")));
        NotEmpty(insights.Groups);
        All(insights.Groups, g => DoesNotContain(g.SeedIds, ineligible.Contains));
        var romanceGroup = insights.Groups.FirstOrDefault(g => g.Tags.Contains("Romance"));
        NotNull(romanceGroup);
        Equal(4, romanceGroup!.Size);
        Empty(romanceGroup.SeedIds);
        Empty(romanceGroup.Picks);
        var actionFantasyGroup = insights.Groups.FirstOrDefault(g => g.Tags.Contains("Fantasy"));
        NotNull(actionFantasyGroup);
        Equal(4, actionFantasyGroup!.SeedIds.Count);
        Contains(actionFantasyGroup.Picks, p => p.ProviderId == "401");
    }
    [Fact] public async Task Duplicate_copy_read_and_dropped_does_not_steer_taste_insights_when_unread_copy_is_eligible() {
        var batch = new List<(long, string, float[])>();
        for (var id = 101; id <= 104; id++) {
            _dump.AddSeries(id, $"Action Fantasy {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0.05f * (id - 100), 0f)));
            SeedLibraryRead(id, "manga", ["Action", "Fantasy"], ReadingStatus.Completed);
        }
        for (var id = 105; id <= 108; id++) {
            _dump.AddSeries(id, $"Action SciFi {id}", rating: 80, genresJson: "[\"Action\",\"Sci-Fi\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0.05f * (id - 104))));
            SeedLibraryRead(id, "manga", ["Action", "Sci-Fi"], ReadingStatus.Completed);
        }
        for (var id = 201; id <= 204; id++) {
            _dump.AddSeries(id, $"Romance Dup {id}", rating: 80, genresJson: "[\"Romance\",\"Comedy\"]", type: "manhwa", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(0f, 1f, 0.02f * (id - 200), 0f)));
            SeedLibraryRead(id, "manhwa", ["Romance", "Comedy"], ReadingStatus.Dropped);
            var unreadCopy = _db.SeedSeries($"Romance Unread Dup {id}", configure: s => { s.MangaBakaId = id; s.Type = "manhwa"; s.Genres = ["Romance", "Comedy"]; });
            using var db = _db.NewContext();
            db.UserSeriesStates.Add(new UserSeriesState { UserId = 1, SeriesId = unreadCopy, Status = ReadingStatus.PlanToRead, StatusChangedAt = Now, UpdatedAt = Now, });
            db.SaveChanges();
        }
        for (var id = 301; id <= 302; id++) {
            _dump.AddSeries(id, $"Unread Action {id}", rating: 80, genresJson: "[\"Action\",\"Fantasy\"]", type: "manga", totalChapters: "20");
            batch.Add((id, $"h{id}", Unit(1f, 0f, 0f, 0f)));
            _db.SeedSeries($"Unread Action {id}", configure: s => { s.MangaBakaId = id; s.Type = "manga"; s.Genres = ["Action", "Fantasy"]; });
        }
        for (var id = 303; id <= 304; id++) {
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
        NotNull(insights.SideLanes);
        All(insights.SideLanes!, lane => DoesNotContain(lane.SeedIds, droppedDupIds.Contains));
        DoesNotContain(insights.SideLanes!, lane => lane.Bucket == "romance");
        NotNull(insights.ShelfPicks);
        NotEmpty(insights.ShelfPicks!);
        Contains(insights.ShelfPicks![0].MangaBakaId, new long[] { 301, 302 });
        All(insights.ShelfPicks!.Where(p => p.MangaBakaId is 303 or 304), p => True(p.Reason is not ("Romance" or "Comedy")));
        var romanceGroup = insights.Groups.FirstOrDefault(g => g.Tags.Contains("Romance"));
        NotNull(romanceGroup);
        Equal(4, romanceGroup!.Size);
        Empty(romanceGroup.SeedIds);
        Empty(romanceGroup.Picks);
    }
}
