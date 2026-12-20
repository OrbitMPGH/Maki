namespace Maki.Api.Tests;
[Collection(OneRunPerProcessCollection.Name)]
public class ChapterReplaceTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    public ChapterReplaceTests() => _world.Seed();
    public void Dispose() => _world.Dispose();
    private ChapterController Controller(MakiDbContext db, MakiPermission permissions) => new(Loc, db, _world.Queue, _world.Archives, _world.Registry, _world.Availability, new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), _world.Batches(), new TestCurrentUser(1, permissions: permissions), NullLogger<ChapterController>.Instance);
    private UpgradeEvaluationService Evaluation(MakiDbContext db) => new(db, TestQuality.Create(_world.Registry));
    private DownloadQueueItem Row(int chapterId) { using var db = _world.Db.NewContext(); return db.DownloadQueue.AsNoTracking().Single(q => q.ChapterId == chapterId); }
    [Theory] [InlineData(MakiPermission.DownloadChapters, false)]
    [InlineData(MakiPermission.DownloadChapters | MakiPermission.ManageDownloadQueue, true)]
    public async Task Download_from_on_a_chapter_with_a_file_queues_a_forced_replacement(MakiPermission permissions, bool ignoreGuards) {
        var (chapterId, fileId) = _world.Chapter(1);
        using var db = _world.Db.NewContext();
        IsType<OkObjectResult>(await Controller(db, permissions).DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.OfficialMappingId), Evaluation(db), default));
        var row = Row(chapterId);
        Equal(DownloadOrigin.Manual, row.Origin);
        var info = UpgradeInfo.Parse(row.UpgradeInfoJson)!;
        True(info.Force);
        Equal(ignoreGuards, info.IgnoreGuards);
        Equal(fileId, info.ChapterFileId);
        Equal(_world.ProfileId, info.ProfileId);
        Equal("aggregator", info.Before.Tier);
        Equal(800, info.Before.MedianWidth);
        Equal(UpgradeWorld.Official, info.Predicted.SourceName);
        Equal("official", info.Predicted.Tier);
        Equal(UpgradeOutcomes.Pending, info.Outcome);
    }
    [Fact] public async Task Download_from_a_globally_switched_off_source_is_refused() {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        _world.Settings.Set(SettingKeys.SourcesDisabled, UpgradeWorld.Official);
        using var db = _world.Db.NewContext();
        var result = await Controller(db, MakiPermission.Admin).DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.OfficialMappingId), Evaluation(db), default);
        var refused = BadReq(result);
        Equal("error.sourceMapping.sourceDisabled", refused.Value!.GetType().GetProperty("code")!.GetValue(refused.Value));
        False(_world.Db.NewContext().DownloadQueue.Any());
    }
    [Fact] public async Task Download_from_on_a_chapter_without_a_file_queues_a_plain_download() {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        using var db = _world.Db.NewContext();
        IsType<OkObjectResult>(await Controller(db, MakiPermission.Admin).DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.OfficialMappingId), Evaluation(db), default));
        Null(Row(chapterId).UpgradeInfoJson);
    }
    [Fact] public async Task Download_from_on_a_file_shared_with_another_chapter_queues_a_plain_download() {
        var (chapterId, fileId) = _world.Chapter(1);
        var (otherId, _) = _world.Chapter(2, withFile: false);
        _world.Db.Do(seed => seed.Chapters.Single(c => c.Id == otherId).ChapterFileId = fileId);
        using var db = _world.Db.NewContext();
        await Controller(db, MakiPermission.Admin).DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.OfficialMappingId), Evaluation(db), default);
        Null(Row(chapterId).UpgradeInfoJson);
    }
    [Fact] public async Task Download_from_on_a_pdf_queues_a_plain_download() {
        var (chapterId, fileId) = _world.Chapter(1);
        _world.Db.Do(seed =>
{
var file = seed.ChapterFiles.Single(f => f.Id == fileId); file.RelativePath = ChangeExtension(file.RelativePath, ".pdf");
});
        using var db = _world.Db.NewContext();
        await Controller(db, MakiPermission.Admin).DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.OfficialMappingId), Evaluation(db), default);
        Null(Row(chapterId).UpgradeInfoJson);
    }
    [Fact] public async Task Download_from_stores_the_replacement_on_a_row_it_re_pins() {
        var (chapterId, fileId) = _world.Chapter(1);
        _world.Db.Do(seed =>
{
seed.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, Status = QueueStatus.Queued, QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual });
});
        using var db = _world.Db.NewContext();
        await Controller(db, MakiPermission.DownloadChapters).DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.OfficialMappingId), Evaluation(db), default);
        var info = UpgradeInfo.Parse(Row(chapterId).UpgradeInfoJson)!;
        True(info.Force);
        Equal(fileId, info.ChapterFileId);
    }
    [Fact] public async Task A_pick_over_a_queued_automatic_upgrade_makes_it_the_users_forced_replacement() {
        var (chapterId, fileId) = _world.Chapter(1);
        using (var scanDb = _world.Db.NewContext())
        using (var batches = _world.Batches()) { Equal(1, (await _world.Scanner(scanDb, batches).ScanSeriesAsync(_world.SeriesId, default)).Enqueued); }
        var queued = Row(chapterId);
        Equal(DownloadOrigin.Upgrade, queued.Origin);
        Equal(QueueStatus.Queued, queued.Status);
        using (var check = _world.Db.NewContext()) { Single(check.UpgradeAttempts); }
        using var db = _world.Db.NewContext();
        var controller = new ChapterController(Loc, db, _world.Queue, _world.Archives, _world.Registry, _world.Availability, new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), _world.Batches(), new TestCurrentUser(7, permissions: MakiPermission.DownloadChapters), NullLogger<ChapterController>.Instance);
        IsType<OkObjectResult>(await controller.DownloadFrom(chapterId, new DownloadChapterFromRequest(_world.AggMappingId), Evaluation(db), default));
        var row = Row(chapterId);
        Equal(queued.Id, row.Id);
        Equal(DownloadOrigin.Manual, row.Origin);
        Equal(7, row.QueuedByUserId);
        Equal(_world.AggMappingId, row.PreferredMappingId);
        var info = UpgradeInfo.Parse(row.UpgradeInfoJson)!;
        True(info.Force);
        Equal(fileId, info.ChapterFileId);
        using var after = _world.Db.NewContext();
        Empty(after.UpgradeAttempts);
    }
    [Theory] [InlineData(MakiPermission.DownloadChapters, false)]
    [InlineData(MakiPermission.Admin, true)]
    public async Task Redownload_queues_a_forced_replacement_for_every_chapter(MakiPermission permissions, bool ignoreGuards) {
        var (first, firstFile) = _world.Chapter(1);
        var (second, secondFile) = _world.Chapter(2);
        _world.OfficialListing = id => [new SourceChapter(UpgradeWorld.Official, id, "o1", "1", 1m, null, null, "en", null), new SourceChapter(UpgradeWorld.Official, id, "o2", "2", 2m, null, null, "en", null)];
        using var db = _world.Db.NewContext();
        IsType<OkObjectResult>(await Controller(db, permissions).Redownload(new RedownloadRequest(_world.SeriesId, UpgradeWorld.Official), Evaluation(db), default));
        foreach (var (chapterId, fileId) in new[] { (first, firstFile), (second, secondFile) }) { var info = UpgradeInfo.Parse(Row(chapterId).UpgradeInfoJson)!; True(info.Force); Equal(ignoreGuards, info.IgnoreGuards); Equal(fileId, info.ChapterFileId); Equal(UpgradeWorld.Official, info.Predicted.SourceName); }
    }
}
