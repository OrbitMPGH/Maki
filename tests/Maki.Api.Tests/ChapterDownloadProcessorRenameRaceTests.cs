namespace Maki.Api.Tests;
public class ChapterDownloadProcessorRenameRaceTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    public void Dispose() => _world.Dispose();
    [Fact] public async Task A_download_waiting_on_a_rename_lands_in_the_renamed_folder() {
        _world.Seed();
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        _world.OfficialPages = UpgradeWorld.InlinePages(3, 100);
        Directory.CreateDirectory(_world.Library);
        int itemId;
        using (var db = _world.Db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = _world.OfficialMappingId, PreferredMappingId = _world.OfficialMappingId, SourceChapterId = "o1", QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }
        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, default)) {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2, "the download never asked for the series lock to import");
            False(run.IsCompleted);
            using var db = _world.Db.NewContext();
            db.Series.Single(s => s.Id == _world.SeriesId).FolderName = "Renamed";
            db.SaveChanges();
        }
        Equal(DownloadOutcome.Settled, await run);
        using var check = _world.Db.NewContext();
        var done = check.DownloadQueue.Single(q => q.Id == itemId);
        True(done.Status == QueueStatus.Completed, $"{done.Status} {done.ErrorKey}");
        var file = Single(check.ChapterFiles);
        StartsWith("Renamed", file.RelativePath);
        True(File.Exists(Combine(_world.Library, file.RelativePath)));
    }
}
