using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>
/// Runs <see cref="DownloadOrigin.Upgrade"/> items through the real processor against a file on disk.
/// The existing file is 4 pages from "agg" at 80px; the profile's width format sits at 150px.
/// </summary>
public class ChapterDownloadProcessorUpgradeTests : IDisposable
{
    private readonly UpgradeWorld _world = new();
    private int _chapterId;
    private int _fileId;
    private string _path = "";
    private byte[] _original = [];

    public ChapterDownloadProcessorUpgradeTests()
    {
        _world.Seed(minWidth: 150);
        var (chapterId, fileId) = _world.Chapter(1, onDisk: true, pages: 4, width: 80);
        _chapterId = chapterId;
        _fileId = fileId!.Value;
        _path = Path.Combine(_world.Library, "Series", "Series 001.cbz");
        _original = File.ReadAllBytes(_path);
    }

    public void Dispose() => _world.Dispose();

    private int QueueUpgrade() => _world.QueueUpgrade(_chapterId, _fileId);

    private async Task RunAsync(int itemId) =>
        Assert.Equal(DownloadOutcome.Settled, await _world.ProcessAsync(itemId));

    private string TmpPath(int itemId) => Path.Combine(_world.Library, ".maki", "tmp", $"{itemId}.cbz");

    private string TrashDir => Path.Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString());

    [Fact]
    public async Task A_copy_that_loses_on_full_measurement_leaves_the_library_untouched()
    {
        // The probe said official at 160px; the full chapter turns out to be missing half its pages.
        _world.OfficialPages = UpgradeWorld.InlinePages(2, 160);
        var writeTime = File.GetLastWriteTimeUtc(_path);
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.Equal(writeTime, File.GetLastWriteTimeUtc(_path));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.False(Directory.Exists(TrashDir));

        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Assert.Equal(QueueStatus.Completed, item.Status);
        Assert.Null(item.ErrorKey);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal(UpgradeReasons.FewerPages, info.Reason);
        Assert.Equal(2, info.After!.PageCount);
        var attempt = db.UpgradeAttempts.Single();
        Assert.Equal(UpgradeReasons.FewerPages, attempt.Reason);
        Assert.Equal("o1", attempt.SourceChapterId);
        Assert.Empty(db.UpgradeHistory);
        var file = db.ChapterFiles.Single(f => f.Id == _fileId);
        Assert.Equal(QualityTier.Aggregator, file.Tier);
        Assert.Null(file.ReplacedAtUtc);
        Assert.Empty(_world.Inbox.RaisedForSeries);
    }

    [Fact]
    public async Task A_winning_copy_replaces_the_file_at_the_same_path_and_trashes_the_old_one()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        await _world.Archives.GetAsync(_fileId, _original.Length, 0, _path);
        var loadsBefore = _world.Archives.Loads;
        DateTime dateAdded;
        using (var db = _world.Db.NewContext())
        {
            var before = db.ChapterFiles.Single(f => f.Id == _fileId);
            dateAdded = before.DateAdded;
            before.ChapterMarks = "4|1:0";
            db.SaveChanges();
        }

        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        var trashed = Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Assert.Equal(_original, File.ReadAllBytes(trashed));
        Assert.NotEqual(_original, File.ReadAllBytes(_path));
        Assert.Equal(160, ChapterFileMeasurer.MeasureArchive(_path, 0, CancellationToken.None).MedianWidth);
        Assert.False(File.Exists(TmpPath(itemId)));

        await _world.Archives.GetAsync(_fileId, _original.Length, 0, _path);
        Assert.Equal(loadsBefore + 1, _world.Archives.Loads);

        using var check = _world.Db.NewContext();
        var file = check.ChapterFiles.Single(f => f.Id == _fileId);
        Assert.Equal("Series/Series 001.cbz", file.RelativePath);
        Assert.Equal(QualityTier.Official, file.Tier);
        Assert.Equal(UpgradeWorld.Official, file.SourceName);
        Assert.Equal("o1", file.SourceChapterId);
        Assert.Equal(160, file.MedianWidth);
        // 160 px pages are too narrow for a verdict, but the check ran on the new bytes.
        Assert.Null(file.UpscaleFactor);
        Assert.NotNull(file.UpscaleCheckedAtUtc);
        Assert.Equal(new FileInfo(_path).Length, file.Size);
        Assert.NotNull(file.ReplacedAtUtc);
        // Picked on the old file's pages.
        Assert.Null(file.ChapterMarks);
        Assert.Equal(dateAdded, file.DateAdded);
        Assert.Single(check.ChapterFiles);
        Assert.Equal(_fileId, check.Chapters.Single(c => c.Id == _chapterId).ChapterFileId);

        var history = check.UpgradeHistory.Single();
        Assert.Equal($".maki-trash/{_world.SeriesId}/{_fileId}-Series 001.cbz", history.TrashPath);
        Assert.Equal(_original.Length, history.TrashBytes);
        Assert.Equal("aggregator", QualitySnapshot.Parse(history.BeforeJson)!.Tier);
        Assert.Equal(80, QualitySnapshot.Parse(history.BeforeJson)!.MedianWidth);
        Assert.Equal("4|1:0", QualitySnapshot.Parse(history.BeforeJson)!.ChapterMarks);
        Assert.Equal("official", QualitySnapshot.Parse(history.AfterJson)!.Tier);
        Assert.Equal(itemId, history.QueueItemId);

        var item = check.DownloadQueue.Single(q => q.Id == itemId);
        Assert.Equal(QueueStatus.Completed, item.Status);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Assert.Equal(UpgradeOutcomes.Applied, info.Outcome);
        Assert.Equal(history.Id, info.HistoryId);

        Assert.Empty(check.StatsEvents);
        var raised = Assert.Single(_world.Inbox.RaisedForSeries);
        Assert.Equal(InboxEventType.ChapterUpgraded, raised.Type);
        Assert.Equal("inbox.upgrade.chapter", raised.Message.Key);
    }

    [Fact]
    public async Task A_winning_copy_takes_over_the_old_files_permissions()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(_path, mode);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        AssertApplied(itemId);
        Assert.Equal(mode, File.GetUnixFileMode(_path));
        Assert.Equal(mode, File.GetUnixFileMode(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
    }

    [Fact]
    public async Task A_hardlinked_old_file_is_kept_in_the_trash_and_its_other_link_keeps_its_bytes()
    {
        var seeding = Path.Combine(_world.Root, "torrents", "seeding.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(seeding)!);
        File.Delete(_path);
        File.WriteAllBytes(seeding, _original);
        var placement = FileLinker.Place(seeding, _path, preferHardlink: true);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        Assert.Equal(_original, File.ReadAllBytes(seeding));
        Assert.Equal(_original, File.ReadAllBytes(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        Assert.NotEqual(_original, File.ReadAllBytes(_path));
        Assert.Equal(FilePlacement.Hardlinked, placement);
    }

    private void AssertLeftAsItWas(int itemId, string errorKey)
    {
        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.Empty(Directory.Exists(TrashDir) ? Directory.EnumerateFiles(TrashDir) : []);
        Assert.Empty(_world.Inbox.Raised);
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Equal(errorKey, item.ErrorKey);
        Assert.Empty(db.UpgradeHistory);
        Assert.Equal(QualityTier.Aggregator, db.ChapterFiles.Single(f => f.Id == _fileId).Tier);
    }

    private void AssertApplied(int itemId)
    {
        Assert.Equal(_original, File.ReadAllBytes(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        Assert.Equal(160, ChapterFileMeasurer.MeasureArchive(_path, 0, CancellationToken.None).MedianWidth);
        Assert.False(File.Exists(TmpPath(itemId)));
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Assert.True(item.Status == QueueStatus.Completed, $"{item.Status} {item.ErrorKey}");
        Assert.Equal(UpgradeOutcomes.Applied, UpgradeInfo.Parse(item.UpgradeInfoJson)!.Outcome);
        Assert.Single(db.UpgradeHistory);
    }

    [Fact]
    public async Task An_overwrite_that_keeps_failing_leaves_the_original_in_place_and_no_trash_copy()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var tries = 0;
        _world.MoveOver = (_, _) =>
        {
            tries++;
            throw new IOException("the share went away");
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        Assert.Equal(UpgradeTrash.MoveBackoff.Length + 1, tries);
        AssertLeftAsItWas(itemId, "error.download.upgradeMoveFailed");
    }

    [Fact]
    public async Task An_overwrite_that_reports_a_failure_but_landed_counts_as_done()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.MoveOver = (from, to) =>
        {
            File.Move(from, to, overwrite: true);
            throw new IOException("an NFS retransmit");
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        AssertApplied(itemId);
    }

    /// <summary>
    /// Fails the save that completes the queue row, once the history row has been written, or with
    /// <paramref name="atHistory"/> the save that writes the history row, once.
    /// </summary>
    private sealed class FailCompletion(bool atHistory = false) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private bool _historyWritten;

        public bool Fired { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"UpgradeHistory\"", StringComparison.Ordinal))
            {
                if (atHistory && !Fired)
                {
                    Fired = true;
                    throw new IOException("the process died here");
                }

                _historyWritten = true;
            }
            else if (_historyWritten && command.CommandText.Contains("UPDATE \"DownloadQueue\"", StringComparison.Ordinal))
            {
                _historyWritten = false;
                Fired = true;
                throw new IOException("the process died here");
            }

            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_history_row_and_the_completed_queue_row_commit_together(bool atHistory)
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        var failure = new FailCompletion(atHistory);

        try
        {
            await _world.ProcessAsync(itemId, interceptor: failure);
        }
        catch (IOException)
        {
        }

        Assert.True(failure.Fired);
        using var db = _world.Db.NewContext();
        Assert.Empty(db.UpgradeHistory);
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Assert.NotEqual(QueueStatus.Completed, item.Status);
        Assert.Null(item.CompletedAt);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson);
        Assert.NotEqual(UpgradeOutcomes.Applied, info?.Outcome);
        Assert.Null(info?.HistoryId);

        // The row still describes the original, and the original is back at the library path to match it.
        Assert.Equal(_original, File.ReadAllBytes(_path));
        var file = db.ChapterFiles.Single(f => f.Id == _fileId);
        Assert.Equal(_original.Length, file.Size);
        Assert.Equal(4, file.PageCount);
        Assert.Null(file.ReplacedAtUtc);
        Assert.Empty(Directory.GetFiles(TrashDir));
        Assert.Empty(_world.Inbox.Raised);
    }

    [Fact]
    public async Task Rows_that_did_not_commit_and_an_original_that_cannot_be_put_back_keep_it_in_the_trash_and_tell_an_admin()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-60));
        var itemId = QueueUpgrade();
        _world.MoveOver = (from, to) =>
        {
            if (from != TmpPath(itemId))
            {
                throw new IOException("the share went away");
            }

            UpgradeTrash.ReplaceFile(from, to);
        };

        try
        {
            await _world.ProcessAsync(itemId, interceptor: new FailCompletion(atHistory: true));
        }
        catch (IOException)
        {
        }

        var trashed = Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Assert.Equal(_original, File.ReadAllBytes(trashed));
        Assert.True(File.GetLastWriteTimeUtc(trashed) > DateTime.UtcNow.AddMinutes(-5));
        var raised = Assert.Single(_world.Inbox.Raised);
        Assert.Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Assert.Equal(InboxEventTypes.UpgradeRestoreFailedKey, raised.Message.Key);
    }

    [Fact]
    public async Task A_trash_name_an_older_row_still_names_is_not_reused_after_its_file_was_removed_by_hand()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var stale = $".maki-trash/{_world.SeriesId}/{_fileId}-Series 001.cbz";
        using (var db = _world.Db.NewContext())
        {
            var chapterId = db.Chapters.First(c => c.ChapterFileId == _fileId).Id;
            db.UpgradeHistory.Add(new UpgradeHistory
            {
                SeriesId = _world.SeriesId, ChapterId = chapterId, ChapterFileId = _fileId, TrashPath = stale,
                TrashBytes = 10, CreatedAtUtc = DateTime.UtcNow.AddDays(-60)
            });
            db.SaveChanges();
        }

        var itemId = QueueUpgrade();
        await RunAsync(itemId);

        using (var db = _world.Db.NewContext())
        {
            var newest = db.UpgradeHistory.Where(h => h.QueueItemId == itemId).Single();
            Assert.NotEqual(stale, newest.TrashPath);
            await new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance)
                .PurgeAsync(CancellationToken.None);
        }

        Assert.Equal(_original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(TrashDir))));
    }

    [Fact]
    public async Task A_packaged_copy_that_vanished_mid_swap_is_not_taken_for_a_landed_overwrite()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.MoveOver = (from, _) =>
        {
            File.Delete(from);
            throw new FileNotFoundException("quarantined", from);
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        AssertLeftAsItWas(itemId, "error.download.upgradeMoveFailed");
    }

    [Fact]
    public async Task An_overwrite_that_failed_halfway_puts_the_original_back_from_the_trash()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        // Across mounts nothing hardlinks, so the trash holds a copy of its own.
        _world.Hardlink = (_, _) => false;
        var itemId = QueueUpgrade();
        _world.MoveOver = (from, to) =>
        {
            if (from == TmpPath(itemId))
            {
                // A copy across mounts that stopped partway: the library file is truncated, the source stays.
                File.WriteAllBytes(to, [0x50, 0x4B]);
                throw new IOException("no space left on device");
            }

            UpgradeTrash.ReplaceFile(from, to);
        };

        await RunAsync(itemId);

        AssertLeftAsItWas(itemId, "error.download.upgradeMoveFailed");
    }

    [Fact]
    public async Task An_original_that_cannot_be_put_back_stays_in_the_trash_and_an_admin_is_told()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        _world.MoveOver = (_, to) =>
        {
            File.WriteAllBytes(to, [0x50, 0x4B]);
            throw new IOException("the share went away");
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        Assert.Equal(_original, File.ReadAllBytes(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        var raised = Assert.Single(_world.Inbox.Raised);
        Assert.Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Assert.Equal(InboxEventTypes.UpgradeRestoreFailedKey, raised.Message.Key);
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Equal("error.download.upgradeMoveFailed", item.ErrorKey);
        Assert.Empty(db.UpgradeHistory);
    }

    [Fact]
    public async Task An_original_whose_trash_copy_vanished_is_not_reported_as_kept_in_the_trash()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        _world.MoveOver = (_, to) =>
        {
            File.WriteAllBytes(to, [0x50, 0x4B]);
            foreach (var trashed in Directory.GetFiles(TrashDir))
            {
                File.Delete(trashed);
            }

            throw new IOException("the share went away");
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        var raised = Assert.Single(_world.Inbox.Raised);
        Assert.Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Assert.Equal("inbox.upgrade.restoreFailedGone", raised.Message.Key);
        Assert.False(raised.Message.Params!.ContainsKey("trashPath"));
    }

    [Fact]
    public async Task A_hardlinked_original_that_cannot_be_put_back_survives_the_next_purge()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-60));
        _world.MoveOver = (_, to) =>
        {
            // A rename that took the library name away and then reported a failure.
            if (File.Exists(to))
            {
                File.Delete(to);
            }

            throw new IOException("the share went away");
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        var trashed = Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Assert.Equal(InboxEventType.UpgradeRestoreFailed, Assert.Single(_world.Inbox.Raised).Type);
        Assert.False(UpgradeTrash.IsSwapping(trashed));
        using (var db = _world.Db.NewContext())
        {
            await new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance)
                .PurgeAsync(CancellationToken.None);
        }

        Assert.Equal(_original, File.ReadAllBytes(trashed));
    }

    [Fact]
    public async Task A_trash_copy_that_vanished_is_not_taken_for_a_restore()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        var itemId = QueueUpgrade();
        _world.MoveOver = (from, to) =>
        {
            if (from == TmpPath(itemId))
            {
                File.WriteAllBytes(to, [0x50, 0x4B]);
            }
            else if (File.Exists(from))
            {
                File.Delete(from);
            }

            throw new IOException("the share went away");
        };

        await RunAsync(itemId);

        Assert.Equal(InboxEventType.UpgradeRestoreFailed, Assert.Single(_world.Inbox.Raised).Type);
    }

    [Fact]
    public async Task The_trash_purge_running_mid_swap_keeps_the_original_no_row_names_yet()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var swept = false;
        _world.MoveOver = (from, to) =>
        {
            // The hardlinked original still carries the library file's write time here; make that old.
            var trashed = Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz");
            File.SetLastWriteTimeUtc(trashed, DateTime.UtcNow.AddDays(-60));
            using (var db = _world.Db.NewContext())
            {
                new UpgradeTrashService(db, _world.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance)
                    .PurgeAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            swept = true;
            Assert.True(File.Exists(trashed));
            File.Move(from, to, overwrite: true);
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        Assert.True(swept);
        AssertApplied(itemId);
        Assert.False(UpgradeTrash.IsSwapping(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
    }

    [Fact]
    public async Task Without_hardlinks_that_hold_up_the_original_is_copied_into_the_trash()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var links = new List<string>();
        _world.Hardlink = (_, target) =>
        {
            links.Add(target);
            return false;
        };
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        AssertApplied(itemId);
        // Only the probe asked, and only in .maki/tmp: never a library file.
        Assert.StartsWith(Path.Combine(_world.Library, ".maki", "tmp"), Assert.Single(links));
        Assert.False(HardLinks.IsShared(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
    }

    [Fact]
    public async Task Without_hardlinks_or_room_for_a_copy_the_upgrade_fails_and_the_library_is_untouched()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Hardlink = (_, _) => false;
        _world.FreeSpace = _ => 1024;
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        AssertLeftAsItWas(itemId, "error.download.disk");
    }

    [Fact]
    public async Task An_upgrade_waiting_while_its_series_moved_to_another_root_lands_in_the_new_root()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        var newLibrary = Path.Combine(_world.Root, "library2");

        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, CancellationToken.None))
        {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2,
                "the upgrade never asked for the series lock");
            Assert.False(run.IsCompleted);

            Directory.CreateDirectory(newLibrary);
            Directory.Move(Path.Combine(_world.Library, "Series"), Path.Combine(newLibrary, "Series"));
            using var db = _world.Db.NewContext();
            var root = new RootFolder { Path = newLibrary };
            db.RootFolders.Add(root);
            db.SaveChanges();
            db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId = root.Id;
            db.SaveChanges();
        }

        Assert.Equal(DownloadOutcome.Settled, await run);
        var moved = Path.Combine(newLibrary, "Series", "Series 001.cbz");
        Assert.Equal(160, ChapterFileMeasurer.MeasureArchive(moved, 0, CancellationToken.None).MedianWidth);
        Assert.Equal(_original,
            File.ReadAllBytes(Path.Combine(newLibrary, ".maki-trash", _world.SeriesId.ToString(), $"{_fileId}-Series 001.cbz")));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.False(File.Exists(Path.Combine(newLibrary, ".maki", "tmp", $"{itemId}.cbz")));
        Assert.False(Directory.Exists(TrashDir));
        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Completed, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.Single(check.UpgradeHistory);
    }

    [Fact]
    public async Task An_upgrade_whose_chapter_was_removed_while_it_waited_leaves_the_file_alone()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();

        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, CancellationToken.None))
        {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2,
                "the upgrade never asked for the series lock");
            Assert.False(run.IsCompleted);

            using var db = _world.Db.NewContext();
            db.Chapters.Remove(db.Chapters.Single(c => c.Id == _chapterId));
            db.SaveChanges();
        }

        Assert.Equal(DownloadOutcome.Settled, await run);
        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.False(Directory.Exists(TrashDir));
        using var check = _world.Db.NewContext();
        Assert.Empty(check.DownloadQueue);
        Assert.Empty(check.UpgradeHistory);
    }

    [Fact]
    public async Task A_target_that_is_gone_fails_cleanly()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.Delete(_path);
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        Assert.False(File.Exists(_path));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.False(Directory.Exists(TrashDir));
        using (var db = _world.Db.NewContext())
        {
            var item = db.DownloadQueue.Single(q => q.Id == itemId);
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.Equal("error.download.upgradeTargetGone", item.ErrorKey);
            Assert.Null(item.NextAttempt);
            Assert.Equal(0, item.RetryCount);
            Assert.Empty(db.UpgradeHistory);
        }

        Assert.Equal(0, await _world.Queue.RequeueEligibleFailuresAsync(5));
        using var after = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Failed, after.DownloadQueue.Single(q => q.Id == itemId).Status);
    }

    [Fact]
    public async Task A_file_entering_the_trash_ages_from_that_moment_not_from_its_old_mtime()
    {
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-90));
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);

        await RunAsync(QueueUpgrade());

        var trashed = Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz");
        Assert.True(File.GetLastWriteTimeUtc(trashed) > DateTime.UtcNow.AddMinutes(-5));

        // Orphan it, so only the sweep of unreferenced files could remove it.
        using (var db = _world.Db.NewContext())
        {
            db.UpgradeHistory.RemoveRange(db.UpgradeHistory);
            db.SaveChanges();
        }

        async Task PurgeAsync()
        {
            using var db = _world.Db.NewContext();
            await new UpgradeTrashService(db, _world.Settings,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default);
        }

        await PurgeAsync();
        Assert.True(File.Exists(trashed));

        File.SetLastWriteTimeUtc(trashed, DateTime.UtcNow.AddDays(-20));
        await PurgeAsync();
        Assert.False(File.Exists(trashed));
    }

    [Fact]
    public async Task A_file_another_chapter_was_linked_to_since_the_scan_is_not_replaced()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        using (var db = _world.Db.NewContext())
        {
            db.Chapters.Add(new Maki.Core.Entities.Chapter
            {
                SeriesId = _world.SeriesId, Number = 2, ChapterFileId = _fileId,
            });
            db.SaveChanges();
        }

        await RunAsync(itemId);

        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.False(File.Exists(TmpPath(itemId)));
        using var check = _world.Db.NewContext();
        var info = UpgradeInfo.Parse(check.DownloadQueue.Single(q => q.Id == itemId).UpgradeInfoJson)!;
        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal(UpgradeReasons.SharedFile, info.Reason);
        Assert.Empty(check.UpgradeHistory);
    }

    [Fact]
    public async Task A_pdf_target_is_rejected_and_left_alone()
    {
        var (chapterId, fileId) = _world.Chapter(5, onDisk: true, pages: 4, width: 80, extension: "pdf");
        var pdf = Path.Combine(_world.Library, "Series", "Series 005.pdf");
        var bytes = File.ReadAllBytes(pdf);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = _world.QueueUpgrade(chapterId, fileId!.Value, "o5");

        await RunAsync(itemId);

        Assert.Equal(bytes, File.ReadAllBytes(pdf));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.False(Directory.Exists(TrashDir));
        using var db = _world.Db.NewContext();
        var item = db.DownloadQueue.Single(q => q.Id == itemId);
        Assert.Equal(QueueStatus.Completed, item.Status);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal(UpgradeReasons.UnsupportedFile, info.Reason);
        Assert.Empty(db.UpgradeHistory);
    }

    [Fact]
    public async Task An_upgrade_failure_sends_nothing_outbound()
    {
        _world.OfficialPages = _ => new Maki.Core.Sources.ChapterPages([]);
        var itemId = QueueUpgrade();

        await RunAsync(itemId);

        using var db = _world.Db.NewContext();
        Assert.Equal("error.download.noPages", db.DownloadQueue.Single(q => q.Id == itemId).ErrorKey);
        Assert.Empty(_world.Notifications.Sent);
        Assert.Equal(_original, File.ReadAllBytes(_path));
    }

    [Fact]
    public async Task An_upgrade_batch_sends_nothing_outbound_in_any_branch()
    {
        var clock = new StoppedClock(DateTimeOffset.UtcNow);
        var notifications = new RecordingNotifications();
        var inbox = new RecordingInbox();
        using var batches = new DownloadBatchNotifier(notifications, inbox, new TestLocalizer(),
            new TestUserLocaleResolver(), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadBatchNotifier>.Instance);

        await batches.QueuedAsync(1, "Series", [1, 2], DownloadOrigin.Upgrade);
        Assert.True(await batches.CompletedAsync(1, 1));
        Assert.True(await batches.FailedAsync(1, 2, "error.download.noPages"));

        await batches.QueuedAsync(2, "Other", [3, 4], DownloadOrigin.Upgrade);
        await batches.CompletedAsync(2, 3);
        clock.Now = clock.Now.AddHours(2);
        await batches.SweepStaleAsync();

        await batches.QueuedAsync(3, "Third", [5, 6], DownloadOrigin.Upgrade);
        await batches.CompletedAsync(3, 5);
        await batches.CompletedAsync(3, 6);

        Assert.Empty(notifications.Sent);
        Assert.Contains(inbox.RaisedForSeries, r => r.SeriesId == 3 && r.Type == InboxEventType.ChapterUpgraded);
        Assert.Contains(inbox.RaisedForSeries, r => r.SeriesId == 1 && r.Type == InboxEventType.DownloadFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_chapter_read_while_its_upgrade_waited_is_left_alone_unless_upgrade_now_asked(bool requested)
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true");
        var itemId = _world.QueueUpgrade(_chapterId, _fileId, requested: requested);
        using (var db = _world.Db.NewContext())
        {
            db.Users.Add(new Maki.Data.Identity.MakiUser
            {
                Id = 7, UserName = "reader7", NormalizedUserName = "READER7",
                SecurityStamp = Guid.NewGuid().ToString(), ConcurrencyStamp = Guid.NewGuid().ToString(),
            });
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 7, SeriesId = _world.SeriesId, ChapterId = _chapterId, Completed = true,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        await RunAsync(itemId);

        if (requested)
        {
            Assert.Equal(UpgradeOutcomes.Applied, Info(itemId).Outcome);
            return;
        }

        Assert.Equal(UpgradeReasons.AlreadyRead, Info(itemId).Reason);
        AssertUntouched(itemId);
    }

    private int QueueForced(bool ignoreGuards = false, int? mappingId = null, string sourceChapterId = "o1") =>
        _world.QueueForced(_chapterId, _fileId, mappingId ?? _world.OfficialMappingId, sourceChapterId, ignoreGuards);

    /// <summary>Pages that pass validation but carry no dimensions the measurer can read.</summary>
    private static Func<Maki.Core.Sources.SourceChapter, Maki.Core.Sources.ChapterPages> AvifPages(int count)
    {
        var avif = new byte[256];
        avif[3] = 0x1C;
        "ftypavif"u8.CopyTo(avif.AsSpan(4));
        return c => new Maki.Core.Sources.ChapterPages([.. Enumerable.Range(0, count)
            .Select(i => new Maki.Core.Sources.PageRequest($"https://{c.SourceName}.test/{i}.avif", Data: avif))]);
    }

    private UpgradeInfo Info(int itemId)
    {
        using var db = _world.Db.NewContext();
        return UpgradeInfo.Parse(db.DownloadQueue.Single(q => q.Id == itemId).UpgradeInfoJson)!;
    }

    private void AssertUntouched(int itemId)
    {
        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.False(File.Exists(TmpPath(itemId)));
        Assert.False(Directory.Exists(TrashDir));
        using var db = _world.Db.NewContext();
        Assert.Empty(db.UpgradeHistory);
        Assert.Empty(db.UpgradeAttempts);
    }

    [Fact]
    public async Task A_forced_pick_that_scores_lower_still_replaces_the_file_without_a_memo_or_inbox_row()
    {
        // Same tier as the file and below the profile's width format, so the upgrader would never take it.
        _world.AggPages = UpgradeWorld.InlinePages(4, 60);
        var itemId = QueueForced(mappingId: _world.AggMappingId, sourceChapterId: "a1");

        await RunAsync(itemId);

        Assert.Equal(_original, File.ReadAllBytes(Path.Combine(TrashDir, $"{_fileId}-Series 001.cbz")));
        Assert.Equal(60, ChapterFileMeasurer.MeasureArchive(_path, 0, CancellationToken.None).MedianWidth);
        Assert.False(File.Exists(TmpPath(itemId)));
        using var db = _world.Db.NewContext();
        var history = db.UpgradeHistory.Single();
        Assert.Equal(itemId, history.QueueItemId);
        var info = Info(itemId);
        Assert.Equal(UpgradeOutcomes.Applied, info.Outcome);
        Assert.True(info.Force);
        Assert.Equal(history.Id, info.HistoryId);
        Assert.Equal(QueueStatus.Completed, db.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.NotNull(db.ChapterFiles.Single(f => f.Id == _fileId).ReplacedAtUtc);
        Assert.Empty(db.UpgradeAttempts);
        Assert.Empty(db.StatsEvents);
        Assert.Empty(_world.Inbox.RaisedForSeries);
        Assert.Empty(_world.Inbox.Raised);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forced_pick_that_cannot_be_measured_is_rejected_unless_guards_are_ignored(bool ignoreGuards)
    {
        _world.OfficialPages = AvifPages(4);
        var itemId = QueueForced(ignoreGuards);

        await RunAsync(itemId);

        var info = Info(itemId);
        if (ignoreGuards)
        {
            Assert.Equal(UpgradeOutcomes.Applied, info.Outcome);
            Assert.NotEqual(_original, File.ReadAllBytes(_path));
            return;
        }

        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal(UpgradeReasons.Unmeasurable, info.Reason);
        AssertUntouched(itemId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forced_pick_on_a_protected_file_is_rejected_unless_guards_are_ignored(bool ignoreGuards)
    {
        using (var db = _world.Db.NewContext())
        {
            db.ChapterFiles.Single(f => f.Id == _fileId).Trusted = true;
            db.SaveChanges();
        }

        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueForced(ignoreGuards);

        await RunAsync(itemId);

        var info = Info(itemId);
        if (ignoreGuards)
        {
            Assert.Equal(UpgradeOutcomes.Applied, info.Outcome);
            return;
        }

        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal("trusted", info.Reason);
        AssertUntouched(itemId);
    }

    [Fact]
    public async Task A_forced_pick_with_too_few_pages_is_rejected()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(2, 160);
        var itemId = QueueForced();

        await RunAsync(itemId);

        Assert.Equal(UpgradeReasons.FewerPages, Info(itemId).Reason);
        AssertUntouched(itemId);
    }

    [Fact]
    public async Task A_forced_pick_on_a_pdf_is_rejected_even_when_guards_are_ignored()
    {
        var (chapterId, fileId) = _world.Chapter(5, onDisk: true, pages: 4, width: 80, extension: "pdf");
        var pdf = Path.Combine(_world.Library, "Series", "Series 005.pdf");
        var bytes = File.ReadAllBytes(pdf);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = _world.QueueForced(chapterId, fileId!.Value, _world.OfficialMappingId, "o5", ignoreGuards: true);

        await RunAsync(itemId);

        Assert.Equal(bytes, File.ReadAllBytes(pdf));
        var info = Info(itemId);
        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal(UpgradeReasons.UnsupportedFile, info.Reason);
        AssertUntouched(itemId);
    }

    [Fact]
    public async Task A_series_without_a_profile_can_still_be_force_replaced()
    {
        using (var db = _world.Db.NewContext())
        {
            db.Series.Single(s => s.Id == _world.SeriesId).UpgradeProfileId = null;
            db.SaveChanges();
        }

        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueForced();

        await RunAsync(itemId);

        Assert.Equal(UpgradeOutcomes.Applied, Info(itemId).Outcome);
        Assert.NotEqual(_original, File.ReadAllBytes(_path));
        using var check = _world.Db.NewContext();
        var history = check.UpgradeHistory.Single();
        Assert.Equal(0, history.ProfileId);
        Assert.Equal(QualityTier.Official, check.ChapterFiles.Single(f => f.Id == _fileId).Tier);
    }

    [Fact]
    public async Task A_forced_pick_whose_target_is_gone_sends_nothing_outbound()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        File.Delete(_path);
        var itemId = QueueForced();

        await RunAsync(itemId);

        using var db = _world.Db.NewContext();
        Assert.Equal("error.download.upgradeTargetGone", db.DownloadQueue.Single(q => q.Id == itemId).ErrorKey);
        Assert.Empty(_world.Notifications.Sent);
    }

    [Fact]
    public async Task A_forced_pick_on_a_file_shared_with_another_chapter_is_rejected_even_when_guards_are_ignored()
    {
        var (otherId, _) = _world.Chapter(2, withFile: false);
        using (var db = _world.Db.NewContext())
        {
            db.Chapters.Single(c => c.Id == otherId).ChapterFileId = _fileId;
            db.SaveChanges();
        }

        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueForced(ignoreGuards: true);

        await RunAsync(itemId);

        var info = Info(itemId);
        Assert.Equal(UpgradeOutcomes.Rejected, info.Outcome);
        Assert.Equal("shared_file", info.Reason);
        AssertUntouched(itemId);
    }

    [Fact]
    public async Task An_upgrade_a_user_asked_for_stays_out_of_the_inbox_and_keeps_their_id_on_the_history()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        var itemId = QueueUpgrade();
        using (var db = _world.Db.NewContext())
        {
            db.DownloadQueue.Single(q => q.Id == itemId).QueuedByUserId = 5;
            db.SaveChanges();
        }

        await RunAsync(itemId);

        Assert.Equal(UpgradeOutcomes.Applied, Info(itemId).Outcome);
        Assert.Empty(_world.Inbox.RaisedForSeries);
        using var check = _world.Db.NewContext();
        Assert.Equal(5, check.UpgradeHistory.Single().QueuedByUserId);
    }

    [Fact]
    public async Task A_normal_download_records_the_source_chapter_id()
    {
        _world.OfficialPages = UpgradeWorld.InlinePages(3, 40);
        var (chapterId, _) = _world.Chapter(2, withFile: false);
        int itemId;
        using (var db = _world.Db.NewContext())
        {
            var item = new DownloadQueueItem
            {
                SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = _world.OfficialMappingId,
                SourceChapterId = "o2", QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }

        await RunAsync(itemId);

        using var check = _world.Db.NewContext();
        var file = check.Chapters.Include(c => c.ChapterFile).Single(c => c.Id == chapterId).ChapterFile!;
        Assert.Equal("o2", file.SourceChapterId);
        Assert.Null(file.ReplacedAtUtc);
        Assert.Single(check.StatsEvents);
        Assert.Empty(check.UpgradeHistory);
    }
}
