using Maki.Core.Paths;
using Maki.Core.Storage;
namespace Maki.Api.Tests;
public class ChapterDownloadProcessorUpgradeTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    private int _chapterId;
    private int _fileId;
    private string _path = "";
    private byte[] _original = [];
    public ChapterDownloadProcessorUpgradeTests() { _world.Seed(minWidth: 150); var (chapterId, fileId) = _world.Chapter(1, onDisk: true, pages: 4, width: 80); _chapterId = chapterId; _fileId = fileId!.Value; _path = Combine(_world.Library, "Series", "Series 001.cbz"); _original = File.ReadAllBytes(_path); }
    public void Dispose() => _world.Dispose();
    private int QueueUpgrade() => _world.QueueUpgrade(_chapterId, _fileId);
    private async Task RunAsync(int itemId) => Equal(DownloadOutcome.Settled, await _world.ProcessAsync(itemId));
    private string TmpPath(int itemId) => Combine(_world.Library, ".maki", "tmp", $"{itemId}.cbz");
    private string TrashDir => Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString());
    [Fact] public async Task A_copy_that_loses_on_full_measurement_leaves_the_library_untouched() {
        _world.OfficialPages = UpgradeWorld.InlinePages(2, 160);
        var writeTime = File.GetLastWriteTimeUtc(_path);
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        Equal(_original, File.ReadAllBytes(_path));
        Equal(writeTime, File.GetLastWriteTimeUtc(_path));
        False(File.Exists(TmpPath(itemId)));
        False(Directory.Exists(TrashDir));
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Equal(QueueStatus.Completed, item.Status);
        Null(item.ErrorKey);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal(UpgradeReasons.FewerPages, info.Reason);
        Equal(2, info.After!.PageCount);
        var attempt = db.UpgradeAttempts.Single();
        Equal(UpgradeReasons.FewerPages, attempt.Reason);
        Equal("o1", attempt.SourceChapterId);
        Empty(db.UpgradeHistory);
        var file = db.ChapterFiles.Single(f => f.Id == _fileId);
        Equal(QualityTier.Aggregator, file.Tier);
        Null(file.ReplacedAtUtc);
        Empty(_world.Inbox.RaisedForSeries);
    }
    [Fact] public async Task A_winning_copy_replaces_the_file_at_the_same_path_and_trashes_the_old_one() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        await _world.Archives.GetAsync(_fileId, _original.Length, _path);
        var loadsBefore = _world.Archives.Loads;
        DateTime dateAdded;
        using (var db = _world.Db.NewContext()) { dateAdded = db.ChapterFiles.Single(f => f.Id == _fileId).DateAdded; }
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        var trashed = Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Equal(_original, File.ReadAllBytes(trashed));
        NotEqual(_original, File.ReadAllBytes(_path));
        Equal(160, ChapterFileMeasurer.MeasureArchive(_path, 0, default).MedianWidth);
        False(File.Exists(TmpPath(itemId)));
        await _world.Archives.GetAsync(_fileId, _original.Length, _path);
        Equal(loadsBefore + 1, _world.Archives.Loads);
        using var check = _world.Db.NewContext();
        var file = check.ChapterFiles.Single(f => f.Id == _fileId);
        Equal("Series/Series 001.cbz", file.RelativePath);
        Equal(QualityTier.Official, file.Tier);
        Equal(UpgradeWorld.Official, file.SourceName);
        Equal("o1", file.SourceChapterId);
        Equal(160, file.MedianWidth);
        Null(file.UpscaleFactor);
        NotNull(file.UpscaleCheckedAtUtc);
        Equal(new FileInfo(_path).Length, file.Size);
        NotNull(file.ReplacedAtUtc);
        Equal(dateAdded, file.DateAdded);
        Single(check.ChapterFiles);
        Equal(_fileId, check.Chapters.Single(c => c.Id == _chapterId).ChapterFileId);
        var history = check.UpgradeHistory.Single();
        Equal($".maki-trash/{_world.SeriesId}/{_fileId}-Series 001.cbz", history.TrashPath);
        Equal(_original.Length, history.TrashBytes);
        Equal("aggregator", QualitySnapshot.Parse(history.BeforeJson)!.Tier);
        Equal(80, QualitySnapshot.Parse(history.BeforeJson)!.MedianWidth);
        Equal("official", QualitySnapshot.Parse(history.AfterJson)!.Tier);
        Equal(itemId, history.QueueItemId);
        var item = check.DownloadQueue.Single(q => q.Id == itemId);
        Equal(QueueStatus.Completed, item.Status);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Equal(UpgradeOutcomes.Applied, info.Outcome);
        Equal(history.Id, info.HistoryId);
        Empty(check.StatsEvents);
        var raised = Single(_world.Inbox.RaisedForSeries);
        Equal(InboxEventType.ChapterUpgraded, raised.Type);
        Equal("inbox.upgrade.chapter", raised.Message.Key);
    }
    [Fact] public async Task A_hardlinked_old_file_is_kept_in_the_trash_and_its_other_link_keeps_its_bytes() {
        var seeding = Combine(_world.Root, "torrents", "seeding.cbz");
        Directory.CreateDirectory(GetDirectoryName(seeding)!);
        File.Delete(_path);
        File.WriteAllBytes(seeding, _original);
        var placement = FileLinker.Place(seeding, _path, preferHardlink: true);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        Equal(_original, File.ReadAllBytes(seeding));
        Equal(_original, File.ReadAllBytes(Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        NotEqual(_original, File.ReadAllBytes(_path));
        Equal(FilePlacement.Hardlinked, placement);
    }
    private void AssertLeftAsItWas(int itemId, string errorKey) {
        Equal(_original, File.ReadAllBytes(_path));
        False(File.Exists(TmpPath(itemId)));
        Empty(Directory.Exists(TrashDir) ? Directory.EnumerateFiles(TrashDir) : []);
        Empty(_world.Inbox.Raised);
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Equal(QueueStatus.Failed, item.Status);
        Equal(errorKey, item.ErrorKey);
        Empty(db.UpgradeHistory);
        Equal(QualityTier.Aggregator, db.ChapterFiles.Single(f => f.Id == _fileId).Tier);
    }
    private void AssertApplied(int itemId) {
        Equal(_original, File.ReadAllBytes(Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        Equal(160, ChapterFileMeasurer.MeasureArchive(_path, 0, default).MedianWidth);
        False(File.Exists(TmpPath(itemId)));
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        True(item.Status == QueueStatus.Completed, $"{item.Status} {item.ErrorKey}");
        Equal(UpgradeOutcomes.Applied, UpgradeInfo.Parse(item.UpgradeInfoJson)!.Outcome);
        Single(db.UpgradeHistory);
    }
    [Fact] public async Task An_overwrite_that_keeps_failing_leaves_the_original_in_place_and_no_trash_copy() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var tries = 0;
        _world.MoveOver = (_, _) => { tries++; throw new IOException("the share went away"); };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        Equal(UpgradeTrash.MoveBackoff.Length + 1, tries);
        AssertLeftAsItWas(itemId, "error.download.upgradeMoveFailed");
    }
    [Fact] public async Task An_overwrite_that_reports_a_failure_but_landed_counts_as_done() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.MoveOver = (from, to) => { File.Move(from, to, overwrite: true); throw new IOException("an NFS retransmit"); };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        AssertApplied(itemId);
    }
    private sealed class FailCompletion(bool atHistory = false) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor {
        private bool _historyWritten;
        public bool Fired { get; private set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default) {
            if (command.CommandText.Contains("INSERT INTO \"UpgradeHistory\"", Ordinal)) {
                if (atHistory && !Fired) { Fired = true; throw new IOException("the process died here"); }
                _historyWritten = true;
            } else if (_historyWritten && command.CommandText.Contains("UPDATE \"DownloadQueue\"", Ordinal)) { _historyWritten = false; Fired = true; throw new IOException("the process died here"); }
            return ValueTask.FromResult(result);
        }
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task The_history_row_and_the_completed_queue_row_commit_together(bool atHistory) {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        var failure = new FailCompletion(atHistory);
        try { await _world.ProcessAsync(itemId, interceptor: failure); }
        catch (IOException) {
        }
        True(failure.Fired);
        using var db = _world.Db.NewContext();
        Empty(db.UpgradeHistory);
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        NotEqual(QueueStatus.Completed, item.Status);
        Null(item.CompletedAt);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson);
        NotEqual(UpgradeOutcomes.Applied, info?.Outcome);
        Null(info?.HistoryId);
        Equal(_original, File.ReadAllBytes(_path));
        var file = db.ChapterFiles.Single(f => f.Id == _fileId);
        Equal(_original.Length, file.Size);
        Equal(4, file.PageCount);
        Null(file.ReplacedAtUtc);
        Empty(Directory.GetFiles(TrashDir));
        Empty(_world.Inbox.Raised);
    }
    [Fact] public async Task Rows_that_did_not_commit_and_an_original_that_cannot_be_put_back_keep_it_in_the_trash_and_tell_an_admin() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-60));
        var itemId = QueueUpgrade();
        _world.MoveOver = (from, to) => {
            if (from != TmpPath(itemId)) { throw new IOException("the share went away"); }
            UpgradeTrash.ReplaceFile(from, to);
        };
        try { await _world.ProcessAsync(itemId, interceptor: new FailCompletion(atHistory: true)); }
        catch (IOException) {
        }
        var trashed = Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Equal(_original, File.ReadAllBytes(trashed));
        True(File.GetLastWriteTimeUtc(trashed) > DateTime.UtcNow.AddMinutes(-5));
        var raised = Single(_world.Inbox.Raised);
        Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Equal(InboxEventTypes.UpgradeRestoreFailedKey, raised.Message.Key);
    }
    [Fact] public async Task A_trash_name_an_older_row_still_names_is_not_reused_after_its_file_was_removed_by_hand() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var stale = $".maki-trash/{_world.SeriesId}/{_fileId}-Series 001.cbz";
        _world.Db.Do(db =>
{
var chapterId = db.Chapters.First(c => c.ChapterFileId == _fileId).Id;
            db.UpgradeHistory.Add(new UpgradeHistory { SeriesId = _world.SeriesId, ChapterId = chapterId, ChapterFileId = _fileId, TrashPath = stale, TrashBytes = 10, CreatedAtUtc = DateTime.UtcNow.AddDays(-60) });
});
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        using (var db = _world.Db.NewContext()) { var newest = db.UpgradeHistory.Where(h => h.QueueItemId == itemId).Single(); NotEqual(stale, newest.TrashPath); await new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default); }
        Equal(_original, File.ReadAllBytes(Single(Directory.GetFiles(TrashDir))));
    }
    [Fact] public async Task A_packaged_copy_that_vanished_mid_swap_is_not_taken_for_a_landed_overwrite() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.MoveOver = (from, _) => { File.Delete(from); throw new FileNotFoundException("quarantined", from); };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        AssertLeftAsItWas(itemId, "error.download.upgradeMoveFailed");
    }
    [Fact] public async Task An_overwrite_that_failed_halfway_puts_the_original_back_from_the_trash() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        var itemId = QueueUpgrade();
        _world.MoveOver = (from, to) => {
            if (from == TmpPath(itemId)) { File.WriteAllBytes(to, [0x50, 0x4B]); throw new IOException("no space left on device"); }
            UpgradeTrash.ReplaceFile(from, to);
        };
        await RunAsync(itemId);
        AssertLeftAsItWas(itemId, "error.download.upgradeMoveFailed");
    }
    [Fact] public async Task An_original_that_cannot_be_put_back_stays_in_the_trash_and_an_admin_is_told() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        _world.MoveOver = (_, to) => { File.WriteAllBytes(to, [0x50, 0x4B]); throw new IOException("the share went away"); };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        Equal(_original, File.ReadAllBytes(Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        var raised = Single(_world.Inbox.Raised);
        Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Equal(InboxEventTypes.UpgradeRestoreFailedKey, raised.Message.Key);
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Equal(QueueStatus.Failed, item.Status);
        Equal("error.download.upgradeMoveFailed", item.ErrorKey);
        Empty(db.UpgradeHistory);
    }
    [Fact] public async Task An_original_whose_trash_copy_vanished_is_not_reported_as_kept_in_the_trash() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        _world.MoveOver = (_, to) => {
            File.WriteAllBytes(to, [0x50, 0x4B]);
            foreach (var trashed in Directory.GetFiles(TrashDir)) { File.Delete(trashed); }
            throw new IOException("the share went away");
        };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        var raised = Single(_world.Inbox.Raised);
        Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Equal("inbox.upgrade.restoreFailedGone", raised.Message.Key);
        False(raised.Message.Params!.ContainsKey("trashPath"));
    }
    [Fact] public async Task A_hardlinked_original_that_cannot_be_put_back_survives_the_next_purge() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-60));
        _world.MoveOver = (_, to) => {
            if (File.Exists(to)) { File.Delete(to); }
            throw new IOException("the share went away");
        };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        var trashed = Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Equal(InboxEventType.UpgradeRestoreFailed, Single(_world.Inbox.Raised).Type);
        False(UpgradeTrash.IsSwapping(trashed));
        using (var db = _world.Db.NewContext()) { await new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default); }
        Equal(_original, File.ReadAllBytes(trashed));
    }
    [Fact] public async Task A_trash_copy_that_vanished_is_not_taken_for_a_restore() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        var itemId = QueueUpgrade();
        _world.MoveOver = (from, to) => {
            if (from == TmpPath(itemId)) { File.WriteAllBytes(to, [0x50, 0x4B]); }
            else if (File.Exists(from)) { File.Delete(from); }
            throw new IOException("the share went away");
        };
        await RunAsync(itemId);
        Equal(InboxEventType.UpgradeRestoreFailed, Single(_world.Inbox.Raised).Type);
    }
    [Fact] public async Task The_trash_purge_running_mid_swap_keeps_the_original_no_row_names_yet() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var swept = false;
        _world.MoveOver = (from, to) => {
            var trashed = Combine(TrashDir, $"{_fileId}-Series 001.cbz");
            File.SetLastWriteTimeUtc(trashed, DateTime.UtcNow.AddDays(-60));
            using (var db = _world.Db.NewContext()) { new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default).GetAwaiter().GetResult(); }
            swept = true;
            True(File.Exists(trashed));
            File.Move(from, to, overwrite: true);
        };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        True(swept);
        AssertApplied(itemId);
        False(UpgradeTrash.IsSwapping(Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
    }
    [Fact] public async Task Without_hardlinks_that_hold_up_the_original_is_copied_into_the_trash() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var links = new List<string>();
        _world.Hardlink = (_, target) => { links.Add(target); return false; };
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        AssertApplied(itemId);
        StartsWith(Combine(_world.Library, ".maki", "tmp"), Single(links));
        False(HardLinks.IsShared(Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
    }
    [Fact] public async Task Without_hardlinks_or_room_for_a_copy_the_upgrade_fails_and_the_library_is_untouched() { _world.OfficialPages = UpgradeWorld.InlinePages(4, 160); _world.Hardlink = (_, _) => false; _world.FreeSpace = _ => 1024; var itemId = QueueUpgrade(); await RunAsync(itemId); AssertLeftAsItWas(itemId, "error.download.disk"); }
    [Fact] public async Task An_upgrade_waiting_while_its_series_moved_to_another_root_lands_in_the_new_root() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        var newLibrary = Combine(_world.Root, "library2");
        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, default)) {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2, "the upgrade never asked for the series lock");
            False(run.IsCompleted);
            Directory.CreateDirectory(newLibrary);
            Directory.Move(Combine(_world.Library, "Series"), Combine(newLibrary, "Series"));
            using var db = _world.Db.NewContext();
            var root = new RootFolder { Path = newLibrary };
            db.RootFolders.Add(root);
            db.SaveChanges();
            db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId = root.Id;
            db.SaveChanges();
        }
        Equal(DownloadOutcome.Settled, await run);
        Equal(160, ChapterFileMeasurer.MeasureArchive(Combine(newLibrary, "Series", "Series 001.cbz"), 0, default).MedianWidth);
        Equal(_original, File.ReadAllBytes(Combine(newLibrary, ".maki-trash", _world.SeriesId.ToString(), $"{_fileId}-Series 001.cbz")));
        False(File.Exists(TmpPath(itemId)));
        False(File.Exists(Combine(newLibrary, ".maki", "tmp", $"{itemId}.cbz")));
        False(Directory.Exists(TrashDir));
        using var check = _world.Db.NewContext();
        Equal(QueueStatus.Completed, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Single(check.UpgradeHistory);
    }
    [Fact] public async Task An_upgrade_whose_chapter_was_removed_while_it_waited_leaves_the_file_alone() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, default)) {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2, "the upgrade never asked for the series lock");
            False(run.IsCompleted);
            using var db = _world.Db.NewContext();
            db.Chapters.Remove(db.Chapters.Single(c => c.Id == _chapterId));
            db.SaveChanges();
        }
        Equal(DownloadOutcome.Settled, await run);
        Equal(_original, File.ReadAllBytes(_path));
        False(File.Exists(TmpPath(itemId)));
        False(Directory.Exists(TrashDir));
        using var check = _world.Db.NewContext();
        Empty(check.DownloadQueue);
        Empty(check.UpgradeHistory);
    }
    [Fact] public async Task A_target_that_is_gone_fails_cleanly() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.Delete(_path);
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        False(File.Exists(_path));
        False(File.Exists(TmpPath(itemId)));
        False(Directory.Exists(TrashDir));
        using (var db = _world.Db.NewContext()) { var item = db.DownloadQueue.Single(q => q.Id == itemId); Equal(QueueStatus.Failed, item.Status); Equal("error.download.upgradeTargetGone", item.ErrorKey); Null(item.NextAttempt); Equal(0, item.RetryCount); Empty(db.UpgradeHistory); }
        Equal(0, await _world.Queue.RequeueEligibleFailuresAsync(5));
        using var after = _world.Db.NewContext();
        Equal(QueueStatus.Failed, after.DownloadQueue.Single(q => q.Id == itemId).Status);
    }
    [Fact] public async Task A_file_entering_the_trash_ages_from_that_moment_not_from_its_old_mtime() {
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-90));
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        await RunAsync(QueueUpgrade());
        var trashed = Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        True(File.GetLastWriteTimeUtc(trashed) > DateTime.UtcNow.AddMinutes(-5));
        _world.Db.Do(db => db.UpgradeHistory.RemoveRange(db.UpgradeHistory));
        async Task PurgeAsync() { using var db = _world.Db.NewContext(); await new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default); }
        await PurgeAsync();
        True(File.Exists(trashed));
        File.SetLastWriteTimeUtc(trashed, DateTime.UtcNow.AddDays(-20));
        await PurgeAsync();
        False(File.Exists(trashed));
    }
    [Fact] public async Task A_file_another_chapter_was_linked_to_since_the_scan_is_not_replaced() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        _world.Db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = _world.SeriesId, Number = 2, ChapterFileId = _fileId, });
});
        await RunAsync(itemId);
        Equal(_original, File.ReadAllBytes(_path));
        False(File.Exists(TmpPath(itemId)));
        using var check = _world.Db.NewContext();
        var info = UpgradeInfo.Parse(check.DownloadQueue.Single(q => q.Id == itemId).UpgradeInfoJson)!;
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal(UpgradeReasons.SharedFile, info.Reason);
        Empty(check.UpgradeHistory);
    }
    [Fact] public async Task A_pdf_target_is_rejected_and_left_alone() {
        var (chapterId, fileId) = _world.Chapter(5, onDisk: true, pages: 4, width: 80, extension: "pdf");
        var pdf = Combine(_world.Library, "Series", "Series 005.pdf");
        var bytes = File.ReadAllBytes(pdf);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = _world.QueueUpgrade(chapterId, fileId!.Value, "o5");
        await RunAsync(itemId);
        Equal(bytes, File.ReadAllBytes(pdf));
        False(File.Exists(TmpPath(itemId)));
        False(Directory.Exists(TrashDir));
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Equal(QueueStatus.Completed, item.Status);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal(UpgradeReasons.UnsupportedFile, info.Reason);
        Empty(db.UpgradeHistory);
    }
    [Fact] public async Task An_upgrade_failure_sends_nothing_outbound() {
        _world.OfficialPages = _ => new ChapterPages([]);
        var itemId = QueueUpgrade();
        await RunAsync(itemId);
        using var db = _world.Db.NewContext();
        Equal("error.download.noPages", db.DownloadQueue.Single(q => q.Id == itemId).ErrorKey);
        Empty(_world.Notifications.Sent);
        Equal(_original, File.ReadAllBytes(_path));
    }
    [Fact] public async Task An_upgrade_batch_sends_nothing_outbound_in_any_branch() {
        var clock = new StoppedClock(DateTimeOffset.UtcNow);
        var notifications = new RecordingNotifications();
        var inbox = new RecordingInbox();
        using var batches = new DownloadBatchNotifier(notifications, inbox, Loc, LocaleRes, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadBatchNotifier>.Instance);
        await batches.QueuedAsync(1, "Series", [1, 2], DownloadOrigin.Upgrade);
        True(await batches.CompletedAsync(1, 1));
        True(await batches.FailedAsync(1, 2, "error.download.noPages"));
        await batches.QueuedAsync(2, "Other", [3, 4], DownloadOrigin.Upgrade);
        await batches.CompletedAsync(2, 3);
        clock.Now = clock.Now.AddHours(2);
        await batches.SweepStaleAsync();
        await batches.QueuedAsync(3, "Third", [5, 6], DownloadOrigin.Upgrade);
        await batches.CompletedAsync(3, 5);
        await batches.CompletedAsync(3, 6);
        Empty(notifications.Sent);
        Contains(inbox.RaisedForSeries, r => r.SeriesId == 3 && r.Type == InboxEventType.ChapterUpgraded);
        Contains(inbox.RaisedForSeries, r => r.SeriesId == 1 && r.Type == InboxEventType.DownloadFailed);
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task A_chapter_read_while_its_upgrade_waited_is_left_alone_unless_upgrade_now_asked(bool requested) {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true");
        var itemId = _world.QueueUpgrade(_chapterId, _fileId, requested: requested);
        _world.Db.Do(db =>
{
db.Users.Add(new MakiUser { Id = 7, UserName = "reader7", NormalizedUserName = "READER7", SecurityStamp = Guid.NewGuid().ToString(), ConcurrencyStamp = Guid.NewGuid().ToString(), });
            db.ChapterProgress.Add(new ChapterProgress { UserId = 7, SeriesId = _world.SeriesId, ChapterId = _chapterId, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow, });
});
        await RunAsync(itemId);
        if (requested) { Equal(UpgradeOutcomes.Applied, Info(itemId).Outcome); return; }
        Equal(UpgradeReasons.AlreadyRead, Info(itemId).Reason);
        AssertUntouched(itemId);
    }
    private int QueueForced(bool ignoreGuards = false, int? mappingId = null, string sourceChapterId = "o1") => _world.QueueForced(_chapterId, _fileId, mappingId ?? _world.OfficialMappingId, sourceChapterId, ignoreGuards);
    private static Func<SourceChapter, ChapterPages> AvifPages(int count) {
        var avif = new byte[256];
        avif[3] = 0x1C;
        "ftypavif"u8.CopyTo(avif.AsSpan(4));
        return c => new ChapterPages([.. Enumerable.Range(0, count).Select(i => new PageRequest($"https://{c.SourceName}.test/{i}.avif", Data: avif))]);
    }
    private UpgradeInfo Info(int itemId) { using var db = _world.Db.NewContext(); return UpgradeInfo.Parse(db.DownloadQueue.Single(q => q.Id == itemId).UpgradeInfoJson)!; }
    private void AssertUntouched(int itemId) { Equal(_original, File.ReadAllBytes(_path)); False(File.Exists(TmpPath(itemId))); False(Directory.Exists(TrashDir)); using var db = _world.Db.NewContext(); Empty(db.UpgradeHistory); Empty(db.UpgradeAttempts); }
    [Fact] public async Task A_forced_pick_that_scores_lower_still_replaces_the_file_without_a_memo_or_inbox_row() {
        _world.AggPages = UpgradeWorld.InlinePages(4, 60);
        var itemId = QueueForced(mappingId: _world.AggMappingId, sourceChapterId: "a1");
        await RunAsync(itemId);
        Equal(_original, File.ReadAllBytes(Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        Equal(60, ChapterFileMeasurer.MeasureArchive(_path, 0, default).MedianWidth);
        False(File.Exists(TmpPath(itemId)));
        using var db = _world.Db.NewContext();
        var history = db.UpgradeHistory.Single();
        Equal(itemId, history.QueueItemId);
        var info = Info(itemId);
        Equal(UpgradeOutcomes.Applied, info.Outcome);
        True(info.Force);
        Equal(history.Id, info.HistoryId);
        Equal(QueueStatus.Completed, db.DownloadQueue.Single(q => q.Id == itemId).Status);
        NotNull(db.ChapterFiles.Single(f => f.Id == _fileId).ReplacedAtUtc);
        Empty(db.UpgradeAttempts);
        Empty(db.StatsEvents);
        Empty(_world.Inbox.RaisedForSeries);
        Empty(_world.Inbox.Raised);
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task A_forced_pick_that_cannot_be_measured_is_rejected_unless_guards_are_ignored(bool ignoreGuards) {
        _world.OfficialPages = AvifPages(4);
        var itemId = QueueForced(ignoreGuards);
        await RunAsync(itemId);
        var info = Info(itemId);
        if (ignoreGuards) { Equal(UpgradeOutcomes.Applied, info.Outcome); NotEqual(_original, File.ReadAllBytes(_path)); return; }
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal(UpgradeReasons.Unmeasurable, info.Reason);
        AssertUntouched(itemId);
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task A_forced_pick_on_a_protected_file_is_rejected_unless_guards_are_ignored(bool ignoreGuards) {
        _world.Db.Do(db => db.ChapterFiles.Single(f => f.Id == _fileId).Trusted = true);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueForced(ignoreGuards);
        await RunAsync(itemId);
        var info = Info(itemId);
        if (ignoreGuards) { Equal(UpgradeOutcomes.Applied, info.Outcome); return; }
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal("trusted", info.Reason);
        AssertUntouched(itemId);
    }
    [Fact] public async Task A_forced_pick_with_too_few_pages_is_rejected() { _world.OfficialPages = UpgradeWorld.InlinePages(2, 160); var itemId = QueueForced(); await RunAsync(itemId); Equal(UpgradeReasons.FewerPages, Info(itemId).Reason); AssertUntouched(itemId); }
    [Fact] public async Task A_forced_pick_on_a_pdf_is_rejected_even_when_guards_are_ignored() {
        var (chapterId, fileId) = _world.Chapter(5, onDisk: true, pages: 4, width: 80, extension: "pdf");
        var pdf = Combine(_world.Library, "Series", "Series 005.pdf");
        var bytes = File.ReadAllBytes(pdf);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = _world.QueueForced(chapterId, fileId!.Value, _world.OfficialMappingId, "o5", ignoreGuards: true);
        await RunAsync(itemId);
        Equal(bytes, File.ReadAllBytes(pdf));
        var info = Info(itemId);
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal(UpgradeReasons.UnsupportedFile, info.Reason);
        AssertUntouched(itemId);
    }
    [Fact] public async Task A_series_without_a_profile_can_still_be_force_replaced() {
        _world.Db.Do(db => db.Series.Single(s => s.Id == _world.SeriesId).UpgradeProfileId = null);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueForced();
        await RunAsync(itemId);
        Equal(UpgradeOutcomes.Applied, Info(itemId).Outcome);
        NotEqual(_original, File.ReadAllBytes(_path));
        using var check = _world.Db.NewContext();
        var history = check.UpgradeHistory.Single();
        Equal(0, history.ProfileId);
        Equal(QualityTier.Official, check.ChapterFiles.Single(f => f.Id == _fileId).Tier);
    }
    [Fact] public async Task A_forced_pick_whose_target_is_gone_sends_nothing_outbound() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.Delete(_path);
        var itemId = QueueForced();
        await RunAsync(itemId);
        using var db = _world.Db.NewContext();
        Equal("error.download.upgradeTargetGone", db.DownloadQueue.Single(q => q.Id == itemId).ErrorKey);
        Empty(_world.Notifications.Sent);
    }
    [Fact] public async Task A_forced_pick_on_a_file_shared_with_another_chapter_is_rejected_even_when_guards_are_ignored() {
        var (otherId, _) = _world.Chapter(2, withFile: false);
        _world.Db.Do(db => db.Chapters.Single(c => c.Id == otherId).ChapterFileId = _fileId);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueForced(ignoreGuards: true);
        await RunAsync(itemId);
        var info = Info(itemId);
        Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Equal("shared_file", info.Reason);
        AssertUntouched(itemId);
    }
    [Fact] public async Task An_upgrade_a_user_asked_for_stays_out_of_the_inbox_and_keeps_their_id_on_the_history() {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        _world.Db.Do(db => db.DownloadQueue.Single(q => q.Id == itemId).QueuedByUserId = 5);
        await RunAsync(itemId);
        Equal(UpgradeOutcomes.Applied, Info(itemId).Outcome);
        Empty(_world.Inbox.RaisedForSeries);
        using var check = _world.Db.NewContext();
        Equal(5, check.UpgradeHistory.Single().QueuedByUserId);
    }
    [Fact] public async Task A_normal_download_records_the_source_chapter_id() {
        _world.OfficialPages = UpgradeWorld.InlinePages(3, 40);
        var (chapterId, _) = _world.Chapter(2, withFile: false);
        int itemId;
        using (var db = _world.Db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = _world.OfficialMappingId, SourceChapterId = "o2", QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }
        await RunAsync(itemId);
        using var check = _world.Db.NewContext();
        var file = check.Chapters.Include(c => c.ChapterFile).Single(c => c.Id == chapterId).ChapterFile!;
        Equal("o2", file.SourceChapterId);
        Null(file.ReplacedAtUtc);
        Single(check.StatsEvents);
        Empty(check.UpgradeHistory);
    }
}
