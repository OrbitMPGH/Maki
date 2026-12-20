using Maki.Core.Http;
namespace Maki.Api.Tests;
public class ChapterSyncServiceTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private ChapterSyncService BuildService(DownloadQueueService? queue, params ISource[] sources) => BuildService(Sources.AllEnabled, queue, sources);
    private ChapterSyncService BuildService(SourceAvailability availability, DownloadQueueService? queue, params ISource[] sources) => BuildService(availability, queue, new FakeAppSettings(), sources);
    private ChapterSyncService BuildService(SourceAvailability availability, DownloadQueueService? queue, IAppSettings settings, params ISource[] sources) => BuildService(availability, queue, settings, new SourceRegistry(sources));
    private ChapterSyncService BuildService(SourceAvailability availability, DownloadQueueService? queue, IAppSettings settings, SourceRegistry registry) =>
        new(_db.NewContext(), registry, queue ?? new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), availability, new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), settings, NullLogger<ChapterSyncService>.Instance);
    private static SourceMapping Mapping(string source, bool enabled = true) => new() {
        SourceName = source,
        SourceSeriesId = "series",
        Url = $"https://{source}.test/series",
        Enabled = enabled
    };
    private List<Chapter> ChaptersOf(int seriesId) { return _db.Query(db => db.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Id).ToList());}
    private List<ChapterSourceLink> LinksOf(int seriesId) { return _db.Query(db => db.ChapterSourceLinks.Where(l => l.Chapter!.SeriesId == seriesId).OrderBy(l => l.ChapterId).ToList());}
    private sealed class StubProvider : ISourceProvider {
        public IReadOnlyList<ISource> Next { get; set; } = [];
        public IReadOnlyList<ISource> Current { get; private set; } = [];
        public Task ReloadAsync(CancellationToken ct = default) { Current = Next; return CompletedTask; }
    }
    [Fact] public async Task A_provider_source_gone_after_a_reload_is_skipped_and_keeps_its_chapters() {
        var seriesId = _db.SeedSeries(mappings: Mapping("suwayomi-1"));
        var source = new FakeSource {
            Name = "suwayomi-1",
            OnListChapters = _ => [new FakeSource { Name = "suwayomi-1" }.Chapter(1)]
        };
        var provider = new StubProvider { Next = [source] };
        var registry = new SourceRegistry([], [provider]);
        await registry.ReloadAsync();
        Single(await BuildService(Sources.AllEnabled, null, new FakeAppSettings(), registry).SyncSeriesAsync(seriesId));
        provider.Next = [];
        await registry.ReloadAsync();
        Empty(await BuildService(Sources.AllEnabled, null, new FakeAppSettings(), registry).SyncSeriesAsync(seriesId));
        Single(ChaptersOf(seriesId));
        Single(LinksOf(seriesId));
        using var db = _db.NewContext();
        Null(db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
    }
    [Fact] public async Task New_chapters_are_inserted_and_returned() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [new FakeSource { Name = "fake" }.Chapter(1), new FakeSource { Name = "fake" }.Chapter(2)]
        };
        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);
        Equal(2, newIds.Count);
        var chapters = ChaptersOf(seriesId);
        Equal([1m, 2m], chapters.Select(c => c.Number));
        All(chapters, c => True(c.Wanted));
        using var db = _db.NewContext();
        NotNull(db.SourceMappings.Single(m => m.SeriesId == seriesId).ChapterSnapshotAt);
        Equal(2, db.ChapterSourceLinks.Count());
    }
    [Fact] public async Task Successful_refresh_replaces_only_the_mapping_snapshot() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var listed = new List<SourceChapter>();
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        listed.AddRange([fake.Chapter(1, title: "Old"), fake.Chapter(2)]);
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        listed.Clear();
        listed.Add(fake.Chapter(2, title: "Still listed"));
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Equal(2, ChaptersOf(seriesId).Count);
        var link = Single(LinksOf(seriesId));
        Equal(2m, ChaptersOf(seriesId).Single(c => c.Id == link.ChapterId).Number);
        Equal("Still listed", link.Title);
    }
    [Fact] public async Task Failed_refresh_preserves_the_last_successful_snapshot() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        await BuildService(null, new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1, title: "Known")] }).SyncSeriesAsync(seriesId);
        DateTime? snapshotAt;
        using (var db = _db.NewContext()) { snapshotAt = db.SourceMappings.Single(m => m.SeriesId == seriesId).ChapterSnapshotAt; }
        await BuildService(null, new FakeSource { Name = "fake", ListThrows = new InvalidOperationException("offline") }).SyncSeriesAsync(seriesId);
        using var check = _db.NewContext();
        Equal(snapshotAt, check.SourceMappings.Single(m => m.SeriesId == seriesId).ChapterSnapshotAt);
        Equal("Known", Single(check.ChapterSourceLinks).Title);
    }
    [Fact] public async Task Existing_chapter_is_enriched_not_duplicated() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1, volume: 3, title: "The Start", releaseDate: new DateTime(2020, 5, 1))] };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        var chapter = Single(ChaptersOf(seriesId));
        Equal(3, chapter.Volume);
        Equal("The Start", chapter.Title);
        Equal(new DateTime(2020, 5, 1), chapter.ReleaseDate);
    }
    [Fact] public async Task A_row_stored_under_an_older_spelling_is_rewritten_on_the_next_sync() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Language = "pt-br" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2m, Language = "zh" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 3m, Language = "en" });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1, language: "pt-BR"), fake.Chapter(2, language: "zh-Hans"), fake.Chapter(3)] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var languages = ChaptersOf(seriesId).OrderBy(c => c.Number).Select(c => c.Language).ToList();
        Equal(["pt-BR", "zh-Hans", "en"], languages);
    }
    [Fact] public async Task Volume_wildcard_matches_a_volumeless_existing_chapter() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 27m, Volume = null, Language = "en" });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(27, volume: 4)] };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        Equal(4, Single(ChaptersOf(seriesId)).Volume);
    }
    [Fact] public async Task Duplicate_rows_are_healed_keeping_the_richest_copy() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = null, Language = "en" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = 2, Title = "Vol copy", Language = "en" });
});
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var chapter = Single(ChaptersOf(seriesId));
        Equal(2, chapter.Volume);
        Equal("Vol copy", chapter.Title);
    }
    [Theory] [InlineData(QueueStatus.Queued)]
    [InlineData(QueueStatus.Downloading)]
    public async Task A_duplicate_with_a_live_download_is_kept_until_the_download_settles(QueueStatus status) {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int dupId;
        int itemId;
        using (var db = _db.NewContext()) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = 2, Language = "en" });
            var dup = new Chapter { SeriesId = seriesId, Number = 5m, Language = "en" };
            db.Chapters.Add(dup);
            db.SaveChanges();
            dupId = dup.Id;
            var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = dupId, Status = status, QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Equal(2, ChaptersOf(seriesId).Count);
        _db.Do(db =>
{
Equal(status, db.DownloadQueue.Single(q => q.Id == itemId).Status); db.DownloadQueue.Single(q => q.Id == itemId).Status = QueueStatus.Cancelled;
});
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Equal(2, Single(ChaptersOf(seriesId)).Volume);
    }
    [Fact] public async Task Rows_differing_only_by_language_spelling_are_merged() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Language = "pt-BR" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = 2, Language = "pt-br" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 6m, Language = "zh" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 6m, Language = "zh-Hans" });
});
        await BuildService(null, new FakeSource { Name = "fake", OnListChapters = _ => [] }).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        Equal(2, chapters.Count);
        Equal(2, chapters.Single(c => c.Number == 5m).Volume);
        Equal("pt-BR", chapters.Single(c => c.Number == 5m).Language);
        Equal("zh-Hans", chapters.Single(c => c.Number == 6m).Language);
    }
    [Fact] public async Task Rows_differing_by_language_spelling_are_both_kept_when_each_holds_a_file() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
var first = new ChapterFile { SeriesId = seriesId, RelativePath = "a.cbz", DateAdded = DateTime.UtcNow };
            var second = new ChapterFile { SeriesId = seriesId, RelativePath = "b.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.AddRange(first, second);
            db.SaveChanges();
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Language = "pt-BR", ChapterFileId = first.Id });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Language = "pt-br", ChapterFileId = second.Id });
});
        await BuildService(null, new FakeSource { Name = "fake", OnListChapters = _ => [] }).SyncSeriesAsync(seriesId);
        Equal(2, ChaptersOf(seriesId).Count);
    }
    [Fact] public async Task Duplicate_merge_transfers_source_snapshot_links_to_the_keeper() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        int keeperId = 0;
        _db.Do(db =>
{
var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Title = "Rich", Language = "en" };
            var duplicate = new Chapter { SeriesId = seriesId, Number = 5, Language = "en" };
            db.Chapters.AddRange(keeper, duplicate);
            db.SaveChanges();
            keeperId = keeper.Id;
            db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = duplicate.Id, SourceMappingId = mappingId, SourceChapterId = "source-5", Title = "Source title" });
});
        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);
        Equal(keeperId, Single(ChaptersOf(seriesId)).Id);
        Equal(keeperId, Single(LinksOf(seriesId)).ChapterId);
    }
    [Fact] public async Task Duplicate_merge_keeps_the_scanlation_group_on_the_moved_link() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        _db.Do(db =>
{
var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Language = "en" };
            var duplicate = new Chapter { SeriesId = seriesId, Number = 5, Language = "en" };
            db.Chapters.AddRange(keeper, duplicate);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = duplicate.Id, SourceMappingId = mappingId, SourceChapterId = "source-5", Group = "Night Scans" });
});
        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);
        Equal("Night Scans", Single(LinksOf(seriesId)).Group);
    }
    [Fact] public async Task A_file_from_the_same_source_with_no_group_takes_the_links_group() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int sameSource, otherSource, alreadyNamed;
        using (var db = _db.NewContext()) {
            ChapterFile NewFile(string name, string source, string? group = null) => new() { SeriesId = seriesId, RelativePath = name, SourceName = source, Group = group, DateAdded = DateTime.UtcNow };
            var same = NewFile("1.cbz", "fake");
            var other = NewFile("2.cbz", "import");
            var named = NewFile("3.cbz", "fake", "Old Group");
            db.ChapterFiles.AddRange(same, other, named);
            db.SaveChanges();
            db.Chapters.AddRange(new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = same.Id }, new Chapter { SeriesId = seriesId, Number = 2, Language = "en", ChapterFileId = other.Id }, new Chapter { SeriesId = seriesId, Number = 3, Language = "en", ChapterFileId = named.Id });
            db.SaveChanges();
            (sameSource, otherSource, alreadyNamed) = (same.Id, other.Id, named.Id);
        }
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(1) with { Group = "Night Scans" }, fake.Chapter(2) with { Group = "Night Scans" }, fake.Chapter(3) with { Group = "Night Scans" }]
        };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        using var check = _db.NewContext();
        Equal("Night Scans", check.ChapterFiles.Single(f => f.Id == sameSource).Group);
        Null(check.ChapterFiles.Single(f => f.Id == otherSource).Group);
        Equal("Old Group", check.ChapterFiles.Single(f => f.Id == alreadyNamed).Group);
    }
    [Fact] public async Task Distinct_explicit_volumes_are_not_treated_as_duplicates() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Volume = 1, Language = "en" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Volume = 2, Language = "en" });
});
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Equal(2, ChaptersOf(seriesId).Count);
    }
    [Fact] public async Task One_shot_matches_by_title_case_insensitive() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Omake", Language = "en" });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(null, title: "omake")] };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        Single(ChaptersOf(seriesId));
    }
    [Fact] public async Task One_shot_titled_by_a_now_numbered_label_is_promoted_in_place() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int fileId = 0;
        _db.Do(db =>
{
var file = new ChapterFile { SeriesId = seriesId, RelativePath = "Series/Episode 124.cbz" };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            fileId = file.Id;
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Episode 124", Language = "en", ChapterFileId = fileId });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(124) with { NumberRaw = "Episode 124" }]
        };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        var chapter = Single(ChaptersOf(seriesId));
        Equal(124m, chapter.Number);
        False(chapter.IsOneShot);
        Null(chapter.Title);
        Equal(fileId, chapter.ChapterFileId);
    }
    [Fact] public async Task One_shot_titled_by_a_now_numbered_label_merges_into_the_existing_number() {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake"), Mapping("other")]);
        int keeperId = 0;
        using (var db = _db.NewContext()) {
            var numbered = new Chapter { SeriesId = seriesId, Number = 224, Volume = 17, Language = "en" };
            db.Chapters.AddRange(numbered, new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Anna-chan Can't Study", Language = "en" });
            db.SaveChanges();
            keeperId = numbered.Id;
        }
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(224) with { NumberRaw = "Anna-chan Can't Study", Title = "Anna-chan Can't Study" }]
        };
        var other = new FakeSource { Name = "other", OnListChapters = _ => [fake.Chapter(224) with { SourceName = "other" }] };
        Empty(await BuildService(null, source, other).SyncSeriesAsync(seriesId));
        var chapter = Single(ChaptersOf(seriesId));
        Equal(keeperId, chapter.Id);
        Equal(224m, chapter.Number);
        Equal("Anna-chan Can't Study", chapter.Title);
        All(LinksOf(seriesId), l => Equal(keeperId, l.ChapterId));
    }
    [Fact] public async Task Untitled_unnumbered_chapters_with_different_labels_stay_distinct() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(null) with { SourceChapterId = "a", NumberRaw = "Special" }, fake.Chapter(null) with { SourceChapterId = "b", NumberRaw = "Extra" },]
        };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        var chapters = ChaptersOf(seriesId);
        Equal(["Special", "Extra"], chapters.Select(c => c.Title));
        All(chapters, c => True(c.IsOneShot));
        Equal(2, LinksOf(seriesId).Count);
    }
    [Fact] public async Task Labelled_one_shot_is_promoted_once_its_label_parses() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var listed = new List<SourceChapter> { fake.Chapter(null) with { NumberRaw = "Episode 7" } };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        listed[0] = fake.Chapter(7) with { NumberRaw = "Episode 7" };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        var chapter = Single(ChaptersOf(seriesId));
        Equal(7m, chapter.Number);
        False(chapter.IsOneShot);
    }
    [Fact] public async Task Untitled_one_shot_from_before_labelling_is_adopted_not_duplicated() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Language = "en" });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(null) with { SourceChapterId = "a", NumberRaw = "Special" }]
        };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        Equal("Special", Single(ChaptersOf(seriesId)).Title);
    }
    private int SeedFile(int seriesId, string path) {
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = path };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        return file.Id;
    }
    private void SeedProgress(int userId, int seriesId, int chapterId, int page) {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = chapterId, PageIndex = page, PageCount = 20, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.SaveChanges();
    }
    private List<ChapterProgress> ProgressOf(int seriesId) { return _db.Query(db => db.ChapterProgress.Where(p => p.SeriesId == seriesId).OrderBy(p => p.UserId).ToList());}
    [Fact] public async Task Locked_rows_no_source_lists_any_more_are_removed_unless_read_or_on_disk() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var reader = _db.SeedUser("locked-reader");
        var file = SeedFile(seriesId, "Series/locked 4.cbz");
        int readId, onDiskId;
        using (var db = _db.NewContext()) {
            var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            Chapter Locked(string label, int? fileId = null) => new() {
                SeriesId = seriesId, IsOneShot = true, Title = label, NumberRaw = label, Language = "en",
                Wanted = true, ChapterFileId = fileId,
                SourceLinks = [new ChapterSourceLink { SourceMappingId = mappingId, SourceChapterId = label }]
            };
            var read = Locked("\U0001F512 第3話");
            var onDisk = Locked("\U0001F512 第4話", file);
            db.Chapters.AddRange(Locked("\U0001F512 第2話"), Locked("(Preview) 1巻"), read, onDisk);
            db.SaveChanges();
            readId = read.Id;
            onDiskId = onDisk.Id;
        }
        SeedProgress(reader, seriesId, readId, page: 2);
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1)] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        Equal([readId, onDiskId], chapters.Where(c => c.Number is null).Select(c => c.Id));
        Contains(chapters, c => c.Number == 1);
    }
    [Fact] public async Task One_shot_with_its_own_file_is_not_promoted_onto_a_numbered_row_with_another() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var numberedFile = SeedFile(seriesId, "Series/Ch 124.cbz");
        var oneShotFile = SeedFile(seriesId, "Series/Episode 124.cbz");
        _db.Do(db =>
{
db.Chapters.AddRange(new Chapter { SeriesId = seriesId, Number = 124, Language = "en", ChapterFileId = numberedFile }, new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Episode 124", Language = "en", ChapterFileId = oneShotFile });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(124) with { NumberRaw = "Episode 124" }]
        };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        Equal(2, chapters.Count);
        Equal([numberedFile, oneShotFile], chapters.Select(c => c.ChapterFileId));
        True(chapters[1].IsOneShot);
    }
    [Fact] public async Task Duplicate_merge_moves_the_removed_rows_progress_to_the_keeper() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        var reader = _db.SeedUser("merge-reader");
        var file = SeedFile(seriesId, "Series/Ch 5.cbz");
        int keeperId = 0, dupId = 0;
        using (var db = _db.NewContext()) {
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Language = "en", ChapterFileId = file };
            var dup = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Language = "en" };
            db.Chapters.AddRange(keeper, dup);
            db.SaveChanges();
            keeperId = keeper.Id;
            dupId = dup.Id;
        }
        SeedProgress(reader, seriesId, dupId, page: 7);
        _db.Do(db =>
{
db.ChapterNotes.Add(new ChapterNote { AuthorId = reader, SeriesId = seriesId, ChapterId = dupId, PageIndex = 3, Body = "kept", CreatedAt = DateTime.UtcNow, });
});
        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);
        var chapter = Single(ChaptersOf(seriesId));
        Equal(keeperId, chapter.Id);
        Equal(file, chapter.ChapterFileId);
        var progress = Single(ProgressOf(seriesId));
        Equal(keeperId, progress.ChapterId);
        Equal(7, progress.PageIndex);
        using var check = _db.NewContext();
        var note = Single(check.ChapterNotes);
        Equal(keeperId, note.ChapterId);
        Equal(3, note.PageIndex);
    }
    [Fact] public async Task Duplicate_rows_both_read_by_one_reader_are_left_apart() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        var reader = _db.SeedUser("both-reader");
        int keeperId = 0, dupId = 0;
        using (var db = _db.NewContext()) {
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Language = "en" };
            var dup = new Chapter { SeriesId = seriesId, Number = 5, Language = "en" };
            db.Chapters.AddRange(keeper, dup);
            db.SaveChanges();
            keeperId = keeper.Id;
            dupId = dup.Id;
        }
        SeedProgress(reader, seriesId, keeperId, page: 3);
        SeedProgress(reader, seriesId, dupId, page: 9);
        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);
        Equal(2, ChaptersOf(seriesId).Count);
        Equal([3, 9], ProgressOf(seriesId).OrderBy(p => p.PageIndex).Select(p => p.PageIndex));
    }
    [Fact] public async Task Untitled_one_shot_is_adopted_by_the_listing_it_was_linked_to() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int oneShotId = 0;
        _db.Do(db =>
{
var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var oneShot = new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Language = "en" };
            db.Chapters.Add(oneShot);
            db.SaveChanges();
            oneShotId = oneShot.Id;
            db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = oneShot.Id, SourceMappingId = mappingId, SourceChapterId = "a" });
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(null) with { SourceChapterId = "b", NumberRaw = "Extra" }, fake.Chapter(null) with { SourceChapterId = "a", NumberRaw = "Special" },]
        };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        Equal(2, chapters.Count);
        Equal("Special", chapters.Single(c => c.Id == oneShotId).Title);
        Equal("Extra", chapters.Single(c => c.Id != oneShotId).Title);
    }
    [Fact] public async Task Empty_listing_keeps_existing_links_and_records_an_error() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var listed = new List<SourceChapter> { fake.Chapter(1), fake.Chapter(2) };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        var cache = new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);
        ChapterSyncService Service() => new(_db.NewContext(), new SourceRegistry([source]), new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), Sources.AllEnabled, cache, new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance);
        await Service().SyncSeriesAsync(seriesId);
        listed.Clear();
        await Service().SyncSeriesAsync(seriesId);
        Equal(2, LinksOf(seriesId).Count);
        using var db = _db.NewContext();
        NotNull(db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
        var cached = await cache.GetAsync(source, "series", null);
        Equal(2, cached.Count);
    }
    [Fact] public async Task Empty_listing_is_accepted_for_a_mapping_with_no_links() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId);
        Null(mapping.LastError);
        NotNull(mapping.ChapterSnapshotAt);
    }
    [Fact] public async Task MainOnly_mode_leaves_specials_unwanted() {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.MainOnly, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(10), fake.Chapter(10.5m)] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        True(chapters.Single(c => c.Number == 10m).Wanted);
        False(chapters.Single(c => c.Number == 10.5m).Wanted);
    }
    [Fact] public async Task Smart_mode_wants_new_chapters() {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(10), fake.Chapter(10.5m)] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        All(ChaptersOf(seriesId), c => True(c.Wanted));
    }
    [Fact] public async Task Smart_mode_honours_the_specials_setting() {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(10), fake.Chapter(10.5m)] };
        var settings = new FakeAppSettings().Set(SettingKeys.MonitoringUnmonitorSpecials, "true");
        await BuildService(Sources.AllEnabled, null, settings, source).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        True(chapters.Single(c => c.Number == 10m).Wanted);
        False(chapters.Single(c => c.Number == 10.5m).Wanted);
    }
    [Fact] public async Task Skip_chapter_zero_lists_chapter_zero_unwanted_even_under_All() {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.All, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(0), fake.Chapter(1)] };
        var settings = new FakeAppSettings().Set(SettingKeys.MonitoringSkipChapterZero, "true");
        await BuildService(Sources.AllEnabled, null, settings, source).SyncSeriesAsync(seriesId);
        var chapters = ChaptersOf(seriesId);
        False(chapters.Single(c => c.Number == 0m).Wanted);
        True(chapters.Single(c => c.Number == 1m).Wanted);
    }
    [Fact] public async Task Disabled_mapping_is_never_queried() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1)] };
        Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
        Equal(0, source.ListCalls);
        Empty(ChaptersOf(seriesId));
    }
    [Fact] public async Task Globally_disabled_source_is_never_queried_and_keeps_its_mapping_enabled() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1)] };
        Empty(await BuildService(Sources.Disabled("fake"), null, source).SyncSeriesAsync(seriesId));
        Equal(0, source.ListCalls);
        using var db = _db.NewContext();
        True(db.SourceMappings.Single(m => m.SeriesId == seriesId).Enabled);
    }
    [Fact] public async Task Numbering_clash_clears_when_every_still_live_source_fetched() {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake"), Mapping("off")]);
        _db.Do(db =>
{
var series = db.Series.Single(s => s.Id == seriesId); series.NumberingClash = "off|fake";
});
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1), fake.Chapter(2)] };
        await BuildService(Sources.Disabled("off"), null, source).SyncSeriesAsync(seriesId);
        using var check = _db.NewContext();
        Null(check.Series.Single(s => s.Id == seriesId).NumberingClash);
    }
    [Fact] public async Task Rate_limit_backs_off_the_queue_and_records_the_error() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        var source = new FakeSource { Name = "fake", ListThrows = new RateLimitException("429", Mins(2)) };
        Empty(await BuildService(queue, source).SyncSeriesAsync(seriesId));
        True(queue.CooldownRemaining("fake") > TimeSpan.Zero);
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId);
        NotNull(mapping.LastError);
        Contains("paused", mapping.LastError);
    }
    [Fact] public async Task A_source_cooling_down_after_a_rate_limit_is_not_listed() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        queue.EnterRateLimitCooldown("fake", Mins(5));
        var listed = 0;
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => { listed++; return [fake.Chapter(1)]; },
        };
        Empty(await BuildService(queue, source).SyncSeriesAsync(seriesId));
        Equal(0, listed);
        using var db = _db.NewContext();
        Contains("paused", db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
    }
    [Fact] public async Task Ordinary_source_failure_is_recorded_without_touching_the_queue() {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        var source = new FakeSource { Name = "fake", ListThrows = new InvalidOperationException("boom") };
        Empty(await BuildService(queue, source).SyncSeriesAsync(seriesId));
        Equal(TimeSpan.Zero, queue.CooldownRemaining("fake"));
        using var db = _db.NewContext();
        Equal("boom", db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
    }
    [Fact] public async Task Cross_source_numbering_clash_is_flagged() {
        var seriesId = _db.SeedSeries(mappings: [Mapping("sub"), Mapping("whole")]);
        var sub = new FakeSource {
            Name = "sub",
            OnListChapters = _ => [new FakeSource { Name = "sub" }.Chapter(1.1m), new FakeSource { Name = "sub" }.Chapter(2.1m), new FakeSource { Name = "sub" }.Chapter(3.1m)]
        };
        var whole = new FakeSource {
            Name = "whole",
            OnListChapters = _ => [new FakeSource { Name = "whole" }.Chapter(1), new FakeSource { Name = "whole" }.Chapter(2), new FakeSource { Name = "whole" }.Chapter(3)]
        };
        await BuildService(null, sub, whole).SyncSeriesAsync(seriesId);
        using var db = _db.NewContext();
        Equal("sub|whole", db.Series.Single(s => s.Id == seriesId).NumberingClash);
    }
    [Fact] public async Task Listed_page_counts_and_publisher_numbers_feed_the_fold_preview() {
        var seriesId = _db.SeedSeries(mappings: [Mapping("parts"), Mapping("whole")]);
        var partsShape = new FakeSource { Name = "parts" };
        var parts = new FakeSource {
            Name = "parts",
            Publisher = [2.1m, 2.2m],
            OnListChapters = _ => [partsShape.Chapter(1.1m) with { PageCount = 27 }, partsShape.Chapter(1.2m) with { PageCount = 23 }, partsShape.Chapter(2.1m) with { PageCount = 14 }, partsShape.Chapter(2.2m) with { PageCount = 16 },]
        };
        var wholeShape = new FakeSource { Name = "whole" };
        var whole = new FakeSource {
            Name = "whole",
            OnListChapters = _ => [wholeShape.Chapter(1) with { PageCount = 43 }, wholeShape.Chapter(2) with { PageCount = 48 }, wholeShape.Chapter(3) with { PageCount = 34 },]
        };
        await BuildService(null, parts, whole).SyncSeriesAsync(seriesId);
        using var db = _db.NewContext();
        Equal("2.1;2.2", db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "parts").PublisherNumbers);
        Equal(43, LinksOf(seriesId).Single(l => l.SourceChapterId == wholeShape.Chapter(1).SourceChapterId).PageCount);
        Equal(7, ChaptersOf(seriesId).Count);
        var preview = await new ChapterFoldPreviewService(db, Sources.AllEnabled).ForSeriesAsync(seriesId, default);
        var one = preview!.Floors.Single(f => f.Floor == 1);
        Equal("Pending", one.State);
        Equal("needsPageCheck", one.Reason);
        Equal("pageCounts", one.Nominated);
        Equal(["whole"], one.Wholes);
        Equal([1.1m, 1.2m], one.Parts["parts"]);
        Equal("pageCounts+publisherNumbering", preview.Floors.Single(f => f.Floor == 2).Nominated);
    }
    [Fact] public async Task A_fetched_page_count_stays_while_the_source_lists_the_same_upload() {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake")]);
        var shape = new FakeSource { Name = "fake" };
        var upload = shape.Chapter(5);
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [upload] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        _db.Do(db => db.ChapterSourceLinks.Single().PageCount = 41);
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Equal(41, LinksOf(seriesId).Single().PageCount);
        upload = upload with { SourceChapterId = "re-upload" };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Null(LinksOf(seriesId).Single().PageCount);
    }
    [Fact] public async Task MangaDex_uuid_is_backfilled_from_the_mapping() {
        var seriesId = _db.SeedSeries(mappings: new SourceMapping { SourceName = "mangadex", SourceSeriesId = "uuid-123", Url = "https://mangadex.test/series", Enabled = true });
        var source = new FakeSource { Name = "mangadex", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        using var db = _db.NewContext();
        Equal("uuid-123", db.Series.Single(s => s.Id == seriesId).MangaDexUuid);
    }
}
