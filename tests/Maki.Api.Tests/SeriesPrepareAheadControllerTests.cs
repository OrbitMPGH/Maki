namespace Maki.Api.Tests;
public sealed class SeriesPrepareAheadControllerTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private static SeriesController Controller(MakiDbContext db) => new(Loc, db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
    private static UpscalePrepareService Planner() => new(null!, null!, null!, null!, null!, TimeProvider.System, NullLogger<UpscalePrepareService>.Instance);
    private int? Stored(int seriesId) { return _db.Query(db => db.Series.Where(s => s.Id == seriesId).Select(s => s.PrepareChapters).Single());}
    [Fact] public async Task Sets_and_clears_the_count_on_the_series() {
        var editor = _db.SeedUser("editor");
        var seriesId = _db.SeedSeries();
        using (var db = _db.NewContext(editor)) { IsType<OkObjectResult>(await Controller(db).SetPrepareAhead(seriesId, new SeriesController.SetPrepareAheadRequest(12), Planner(), default)); }
        Equal(12, Stored(seriesId));
        using (var db = _db.NewContext(editor)) { await Controller(db).SetPrepareAhead(seriesId, new SeriesController.SetPrepareAheadRequest(null), Planner(), default); }
        Null(Stored(seriesId));
    }
    [Theory] [InlineData(-1)]
    [InlineData(PrepareOptions.MaxSeriesChapters + 1)]
    public async Task An_out_of_range_count_is_refused(int chapters) {
        var editor = _db.SeedUser("editor");
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext(editor);
        IsNotType<OkObjectResult>(await Controller(db).SetPrepareAhead(seriesId, new SeriesController.SetPrepareAheadRequest(chapters), Planner(), default));
        Null(Stored(seriesId));
    }
}
