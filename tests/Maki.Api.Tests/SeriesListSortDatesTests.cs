namespace Maki.Api.Tests;
public sealed class SeriesListSortDatesTests : IDisposable {
    private static readonly DateTime Older = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Newer = new(2026, 4, 2, 9, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private static SeriesController Controller(MakiDbContext db, MangaBakaLocalStore? mangaBaka = null) {
        var settings = new FakeAppSettings();
        return new SeriesController(Loc, db, null!, null!, null!, null!, null!, null!, null!, null!, null!, settings, null!, null!, null!, mangaBaka!, null!, null!, null!, null!, new SourceAvailability(settings, new SourceRegistry([])), null!, new NoUserSettings(), null!, null!, null!);
    }
    private static List<SeriesDto> Listed(IActionResult result) => [.. (IEnumerable<SeriesDto>)((OkObjectResult)result).Value!];
    private void AddProgress(int userId, int seriesId, DateTime at, bool watched = false, bool bulkMarked = false, DateTime? unreadAt = null) {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = db.Chapters.Count() + 1 };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = chapter.Id, Watched = watched, BulkMarked = bulkMarked, UnreadAt = unreadAt, StartedAt = at, UpdatedAt = at, });
        db.SaveChanges();
    }
    [Fact] public async Task Last_read_is_the_callers_newest_progress_and_null_when_never_read() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        var read = _db.SeedSeries("Read");
        var untouched = _db.SeedSeries("Untouched");
        var onlyWatched = _db.SeedSeries("Watched");
        var bobsOnly = _db.SeedSeries("Bobs");
        AddProgress(alice, read, Older);
        AddProgress(alice, read, Newer);
        AddProgress(alice, onlyWatched, Newer, watched: true);
        AddProgress(bob, bobsOnly, Newer);
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        Equal(Newer, list.Single(s => s.Id == read).LastReadAt);
        Null(list.Single(s => s.Id == untouched).LastReadAt);
        Null(list.Single(s => s.Id == onlyWatched).LastReadAt);
        Null(list.Single(s => s.Id == bobsOnly).LastReadAt);
    }
    [Fact] public async Task Last_read_skips_bulk_marks_tombstones_and_fully_incognito_series() {
        var alice = _db.SeedUser("alice");
        var mixed = _db.SeedSeries("Mixed");
        var bulkOnly = _db.SeedSeries("Bulk");
        var tombstoneOnly = _db.SeedSeries("Tombstone");
        var incognito = _db.SeedSeries("Incognito");
        AddProgress(alice, mixed, Older);
        AddProgress(alice, mixed, Newer, bulkMarked: true);
        AddProgress(alice, bulkOnly, Newer, bulkMarked: true);
        AddProgress(alice, tombstoneOnly, Newer, unreadAt: Newer);
        AddProgress(alice, incognito, Newer);
        _db.Do(seed => seed.Series.Single(s => s.Id == incognito).Incognito = IncognitoMode.Full);
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        Equal(Older, list.Single(s => s.Id == mixed).LastReadAt);
        Null(list.Single(s => s.Id == bulkOnly).LastReadAt);
        Null(list.Single(s => s.Id == tombstoneOnly).LastReadAt);
        Null(list.Single(s => s.Id == incognito).LastReadAt);
    }
    [Fact] public async Task Last_downloaded_is_the_newest_file_per_series_and_null_without_files() {
        var alice = _db.SeedUser("alice");
        var withFiles = _db.SeedSeries("With files");
        var empty = _db.SeedSeries("Empty");
        _db.Do(seed =>
{
seed.ChapterFiles.AddRange(new ChapterFile { SeriesId = withFiles, RelativePath = "a", SourceName = "x", DateAdded = Older }, new ChapterFile { SeriesId = withFiles, RelativePath = "b", SourceName = "x", DateAdded = Newer });
});
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        Equal(Newer, list.Single(s => s.Id == withFiles).LastDownloadedAt);
        Null(list.Single(s => s.Id == empty).LastDownloadedAt);
    }
    [Fact] public async Task Community_rating_is_the_dump_score_on_a_ten_point_scale_and_null_without_one() {
        var alice = _db.SeedUser("alice");
        var scored = _db.SeedSeries("Scored", configure: s => s.MangaBakaId = 10);
        var unscored = _db.SeedSeries("Unscored", configure: s => s.MangaBakaId = 11);
        var unlinked = _db.SeedSeries("Unlinked");
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db, new RatedStore(new() { [10] = 87.4 })).List(default));
        Equal(8.7, list.Single(s => s.Id == scored).CommunityRating);
        Null(list.Single(s => s.Id == unscored).CommunityRating);
        Null(list.Single(s => s.Id == unlinked).CommunityRating);
    }
    [Fact] public async Task Size_on_disk_sums_the_files_and_is_null_without_any() {
        var alice = _db.SeedUser("alice");
        var withFiles = _db.SeedSeries("With files");
        var empty = _db.SeedSeries("Empty");
        _db.Do(seed =>
{
seed.ChapterFiles.AddRange(new ChapterFile { SeriesId = withFiles, RelativePath = "a", SourceName = "x", Size = 1_000, DateAdded = Older }, new ChapterFile { SeriesId = withFiles, RelativePath = "b", SourceName = "x", Size = 2_500, DateAdded = Newer });
});
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        Equal(3_500, list.Single(s => s.Id == withFiles).SizeOnDisk);
        Null(list.Single(s => s.Id == empty).SizeOnDisk);
    }
    [Fact] public async Task File_rollup_combines_distinct_sources_size_and_newest_date_across_empty_and_named_sources() {
        var alice = _db.SeedUser("alice");
        var mixed = _db.SeedSeries("Mixed");
        var localOnly = _db.SeedSeries("LocalOnly");
        _db.Do(seed =>
{
seed.ChapterFiles.AddRange(new ChapterFile { SeriesId = mixed, RelativePath = "a", SourceName = "zeta", Size = 1_000, DateAdded = Older }, new ChapterFile { SeriesId = mixed, RelativePath = "b", SourceName = "alpha", Size = 2_000, DateAdded = Older }, new ChapterFile { SeriesId = mixed, RelativePath = "c", SourceName = "", Size = 500, DateAdded = Newer },
                new ChapterFile { SeriesId = localOnly, RelativePath = "d", SourceName = "", Size = 750, DateAdded = Older });
});
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        var mixedDto = list.Single(s => s.Id == mixed);
        Equal(["alpha", "zeta"], mixedDto.FileSources);
        Equal(3_500, mixedDto.SizeOnDisk);
        Equal(Newer, mixedDto.LastDownloadedAt);
        var localDto = list.Single(s => s.Id == localOnly);
        Empty(localDto.FileSources);
        Equal(750, localDto.SizeOnDisk);
        Equal(Older, localDto.LastDownloadedAt);
    }
    [Fact] public async Task Latest_chapter_date_is_newest_chapter_release_and_null_when_all_undated() {
        var alice = _db.SeedUser("alice");
        var dated = _db.SeedSeries("Dated");
        var undated = _db.SeedSeries("Undated");
        _db.Do(seed =>
{
seed.Chapters.AddRange(new Chapter { SeriesId = dated, Number = 1, ReleaseDate = Older }, new Chapter { SeriesId = dated, Number = 2, ReleaseDate = Newer }, new Chapter { SeriesId = dated, Number = 3, ReleaseDate = null }, new Chapter { SeriesId = undated, Number = 1, ReleaseDate = null });
});
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        Equal(Newer, list.Single(s => s.Id == dated).LatestChapterAt);
        Null(list.Single(s => s.Id == undated).LatestChapterAt);
    }
    [Fact] public async Task Next_check_is_set_only_for_series_the_refresh_will_sync() {
        var alice = _db.SeedUser("alice");
        var planned = _db.SeedSeries("Planned", configure: s => s.NextCheckAt = Newer);
        var due = _db.SeedSeries("Due");
        var unlinked = _db.SeedSeries("Unlinked", configure: s => s.NextCheckAt = Newer);
        _db.Do(seed =>
{
seed.SourceMappings.AddRange(new SourceMapping { SeriesId = planned, SourceName = "src", SourceSeriesId = "1", Enabled = true }, new SourceMapping { SeriesId = due, SourceName = "src", SourceSeriesId = "2", Enabled = true });
});
        using var db = _db.NewContext(alice);
        var list = Listed(await Controller(db).List(default));
        Equal(Newer, list.Single(s => s.Id == planned).NextCheckAt);
        Equal(Utc(2026, 1, 1), list.Single(s => s.Id == due).NextCheckAt);
        Null(list.Single(s => s.Id == unlinked).NextCheckAt);
    }
    private sealed class RatedStore(Dictionary<long, double> ratings) : MangaBakaLocalStore(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance) {
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => FromResult(true);
        public override Task<IReadOnlyDictionary<long, double>> GetRatingsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<long, double>>(ratings);
    }
    private sealed class NoUserSettings : IUserSettings {
        public int UserId => 1;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask;
    }
}
