using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A replaced library file whose rows were never saved, because the save failed or the process ended. The original
/// has to end up back in the library either way.
/// </summary>
public class SwapJournalTests : IDisposable
{
    private readonly UpgradeWorld _world = new();
    private readonly int _chapterId;
    private readonly int _fileId;
    private readonly string _path;
    private readonly byte[] _original;

    public SwapJournalTests()
    {
        _world.Seed(minWidth: 140);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        (_chapterId, var fileId) = _world.Chapter(1, onDisk: true, pages: 4, width: 80);
        _fileId = fileId!.Value;
        // The name a download gives this chapter, so a plain one lands on the file.
        _path = Path.Combine(_world.Library, "Series", "Series Ch.1.cbz");
        File.Move(Path.Combine(_world.Library, "Series", "Series 001.cbz"), _path);
        using (var db = _world.Db.NewContext())
        {
            db.ChapterFiles.Single().RelativePath = "Series/Series Ch.1.cbz";
            db.SaveChanges();
        }

        _original = File.ReadAllBytes(_path);
        // Older than the trash keeps anything, which a hardlink in the trash shows as its own age.
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddDays(-60));
    }

    public void Dispose() => _world.Dispose();

    private string Notes => Path.Combine(_world.Paths.ConfigDir, "swaps");

    private string[] NotesLeft() => Directory.Exists(Notes) ? Directory.GetFiles(Notes) : [];

    private string[] Trashed() =>
        Directory.Exists(UpgradeTrash.SeriesFolder(_world.Library, _world.SeriesId))
            ? Directory.GetFiles(UpgradeTrash.SeriesFolder(_world.Library, _world.SeriesId))
            : [];

    private int QueuePlain(int? chapterId = null, string source = "o1")
    {
        using var db = _world.Db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = _world.SeriesId, ChapterId = chapterId ?? _chapterId, SourceMappingId = _world.OfficialMappingId,
            PreferredMappingId = _world.OfficialMappingId, SourceChapterId = source, QueuedAt = DateTime.UtcNow,
            Origin = DownloadOrigin.Manual
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private sealed class Killed : Exception;

    /// <summary>
    /// Runs the item and leaves things as a process that ended around the rename does: whatever was written so far stays,
    /// the note with it.
    /// </summary>
    private async Task KillAsync(int itemId, bool afterRename)
    {
        _world.MoveOver = (from, to) =>
        {
            if (afterRename)
            {
                UpgradeTrash.ReplaceFile(from, to);
            }

            throw new Killed();
        };
        await _world.ProcessAsync(itemId);
        _world.MoveOver = UpgradeTrash.ReplaceFile;
        Assert.Single(NotesLeft());
    }

    private async Task PurgeAsync()
    {
        using var db = _world.Db.NewContext();
        await new UpgradeTrashService(db, _world.Settings, NullLogger<UpgradeTrashService>.Instance, _world.Paths)
            .PurgeAsync(CancellationToken.None);
    }

    private void AssertOriginalBack()
    {
        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.Empty(Trashed());
        Assert.Empty(NotesLeft());
        using var db = _world.Db.NewContext();
        var file = Assert.Single(db.ChapterFiles);
        Assert.Equal((_fileId, (long)_original.Length, UpgradeWorld.Agg), (file.Id, file.Size, file.SourceName));
        Assert.Equal(_fileId, db.Chapters.Single(c => c.Id == _chapterId).ChapterFileId);
        Assert.Empty(db.UpgradeHistory);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task An_original_whose_replacement_was_cut_off_goes_back_before_the_purge_can_take_it(bool upgrade, bool afterRename)
    {
        var itemId = upgrade ? _world.QueueUpgrade(_chapterId, _fileId) : QueuePlain();
        await KillAsync(itemId, afterRename);
        Assert.Single(Trashed());
        Assert.Equal(!afterRename, _original.SequenceEqual(File.ReadAllBytes(_path)));

        await PurgeAsync();

        AssertOriginalBack();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_note_left_after_the_rows_were_saved_changes_nothing(bool upgrade)
    {
        var itemId = upgrade ? _world.QueueUpgrade(_chapterId, _fileId) : QueuePlain();
        string? note = null, text = null;
        _world.MoveOver = (from, to) =>
        {
            note = Assert.Single(Directory.GetFiles(Notes));
            text = File.ReadAllText(note);
            UpgradeTrash.ReplaceFile(from, to);
        };
        await _world.ProcessAsync(itemId);
        var replaced = File.ReadAllBytes(_path);
        Assert.NotEqual(_original, replaced);
        Assert.False(File.Exists(note));
        Assert.Equal(upgrade ? 1 : 0, Trashed().Length);
        File.WriteAllText(note!, text);
        if (!upgrade)
        {
            // Ended between the save and the delete of the copy it no longer needed.
            File.WriteAllBytes(Path.Combine(UpgradeTrash.SeriesFolder(_world.Library, _world.SeriesId), $"dl-{itemId}-Series Ch.1.cbz"), _original);
        }

        await PurgeAsync();

        Assert.Equal(replaced, File.ReadAllBytes(_path));
        Assert.Equal(upgrade ? 1 : 0, Trashed().Length);
        Assert.False(File.Exists(note));
    }

    [Fact]
    public async Task A_file_changed_since_the_cut_off_is_left_alone_and_the_original_gets_a_full_retention()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        byte[] other = [1, 2, 3];
        File.WriteAllBytes(_path, other);

        await PurgeAsync();

        Assert.Equal(other, File.ReadAllBytes(_path));
        Assert.Equal(_original, File.ReadAllBytes(Assert.Single(Trashed())));
        Assert.Empty(NotesLeft());
    }

    [Fact]
    public async Task A_root_folder_that_is_offline_keeps_its_note_for_later()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        var away = _world.Library + "-away";
        Directory.Move(_world.Library, away);
        Directory.CreateDirectory(_world.Library);

        await PurgeAsync();

        Assert.Single(Directory.GetFiles(Notes));
        Directory.Delete(_world.Library);
        Directory.Move(away, _world.Library);

        await PurgeAsync();

        AssertOriginalBack();
    }

    [Fact]
    public async Task A_note_that_was_cut_off_while_written_is_dropped()
    {
        Directory.CreateDirectory(Notes);
        File.WriteAllText(Path.Combine(Notes, "torn.json"), "{\"Root\":");

        await PurgeAsync();

        Assert.Empty(NotesLeft());
        Assert.Equal(_original, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_original_that_could_not_be_put_back_goes_back_once_its_share_answers(bool upgrade)
    {
        var itemId = upgrade ? _world.QueueUpgrade(_chapterId, _fileId) : QueuePlain();
        _world.MoveOver = (_, to) =>
        {
            File.Delete(to);
            throw new IOException("the share went away");
        };
        await _world.ProcessAsync(itemId);
        _world.MoveOver = UpgradeTrash.ReplaceFile;
        Assert.Equal(InboxEventType.UpgradeRestoreFailed, Assert.Single(_world.Inbox.Raised).Type);
        Assert.False(File.Exists(_path));

        await PurgeAsync();

        AssertOriginalBack();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_share_that_goes_away_during_the_swap_keeps_the_note(bool upgrade)
    {
        var itemId = upgrade ? _world.QueueUpgrade(_chapterId, _fileId) : QueuePlain();
        var away = _world.Library + "-away";
        _world.MoveOver = (from, to) =>
        {
            if (Directory.Exists(_world.Library))
            {
                UpgradeTrash.ReplaceFile(from, to);
                Directory.Move(_world.Library, away);
            }

            throw new IOException("the share went away");
        };
        await _world.ProcessAsync(itemId);
        _world.MoveOver = UpgradeTrash.ReplaceFile;
        Assert.Single(NotesLeft());
        if (Directory.Exists(_world.Library))
        {
            Directory.Delete(_world.Library, recursive: true);
        }

        Directory.Move(away, _world.Library);

        await PurgeAsync();

        AssertOriginalBack();
    }

    [Fact]
    public async Task The_purge_leaves_an_original_whose_swap_gave_up_while_it_ran()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        var trashed = Assert.Single(Trashed());

        Assert.True(SwapJournal.Names(_world.Paths, trashed));
        Assert.False(SwapJournal.Names(_world.Paths, trashed + ".other"));
    }

    [Fact]
    public async Task A_file_renamed_since_the_cut_off_gets_its_original_under_the_new_name()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        var renamed = Path.Combine(Path.GetDirectoryName(_path)!, "Renamed.cbz");
        File.Move(_path, renamed);
        using (var db = _world.Db.NewContext())
        {
            db.ChapterFiles.Single().RelativePath = "Series/Renamed.cbz";
            db.SaveChanges();
        }

        await PurgeAsync();

        Assert.False(File.Exists(_path));
        Assert.Equal(_original, File.ReadAllBytes(renamed));
        Assert.Empty(Trashed());
        Assert.Empty(NotesLeft());
    }

    [Fact]
    public async Task A_note_follows_its_root_folder_to_a_new_path()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        var trashed = Assert.Single(Trashed());
        var moved = _world.Library + "-moved";
        Directory.Move(_world.Library, moved);
        using (var db = _world.Db.NewContext())
        {
            db.RootFolders.Single().Path = moved;
            db.SaveChanges();
        }

        Assert.True(SwapJournal.Names(_world.Paths, Path.Combine(moved, Path.GetRelativePath(_world.Library, trashed))));
        await PurgeAsync();

        Assert.Equal(_original, File.ReadAllBytes(Path.Combine(moved, Path.GetRelativePath(_world.Library, _path))));
        Directory.Move(moved, _world.Library);
        AssertOriginalBack();
    }

    [Fact]
    public async Task An_original_that_cannot_be_dated_keeps_its_note()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        File.WriteAllBytes(_path, [1, 2, 3]);
        var trashed = Assert.Single(Trashed());

        using (var db = _world.Db.NewContext())
        {
            var waiting = await SwapJournal.RecoverAsync(db, _world.Paths, NullLogger.Instance, (_, _) => false, CancellationToken.None);
            Assert.Equal(Path.GetFullPath(trashed), Assert.Single(waiting));
        }

        Assert.Single(NotesLeft());
        Assert.Equal(_original, File.ReadAllBytes(trashed));

        await PurgeAsync();

        Assert.Empty(NotesLeft());
        Assert.Single(Trashed());
    }

    [Fact]
    public async Task Two_cut_off_swaps_of_one_file_go_back_to_the_first_original()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        var first = File.ReadAllBytes(_path);
        var note = Assert.Single(NotesLeft());
        _world.OfficialPages = UpgradeWorld.InlinePages(3, 170);
        _world.MoveOver = (from, to) =>
        {
            UpgradeTrash.ReplaceFile(from, to);
            throw new Killed();
        };
        await _world.ProcessAsync(QueuePlain());
        _world.MoveOver = UpgradeTrash.ReplaceFile;
        Assert.Equal(2, NotesLeft().Length);
        Assert.Equal(note, NotesLeft().Order(StringComparer.Ordinal).First());
        Assert.NotEqual(first, File.ReadAllBytes(_path));

        // While the later swap still runs, the earlier one's note waits for it.
        var later = Trashed().Single(t => File.ReadAllBytes(t).SequenceEqual(first));
        using (UpgradeTrash.KeepWhileSwapping(later))
        {
            await PurgeAsync();
        }

        Assert.Equal(2, NotesLeft().Length);

        await PurgeAsync();

        AssertOriginalBack();
    }

    [Fact]
    public async Task A_file_no_row_named_is_found_again_after_a_scan_and_a_rename()
    {
        using (var db = _world.Db.NewContext())
        {
            db.Chapters.Single(c => c.Id == _chapterId).ChapterFileId = null;
            db.ChapterFiles.Remove(db.ChapterFiles.Single());
            db.SaveChanges();
        }

        await KillAsync(QueuePlain(), afterRename: true);
        var packaged = File.ReadAllBytes(_path);
        var renamed = Path.Combine(Path.GetDirectoryName(_path)!, "Renamed.cbz");
        File.Move(_path, renamed);
        using (var db = _world.Db.NewContext())
        {
            db.ChapterFiles.Add(new ChapterFile { SeriesId = _world.SeriesId, RelativePath = "Series/Renamed.cbz", Size = packaged.Length });
            db.SaveChanges();
        }

        await PurgeAsync();

        Assert.False(File.Exists(_path));
        Assert.Equal(packaged, File.ReadAllBytes(renamed));
        Assert.Empty(Trashed());
        Assert.Empty(NotesLeft());
    }

    [Fact]
    public async Task A_file_deleted_since_the_cut_off_does_not_come_back()
    {
        await KillAsync(QueuePlain(), afterRename: true);
        File.Delete(_path);
        using (var db = _world.Db.NewContext())
        {
            db.Chapters.Single(c => c.Id == _chapterId).ChapterFileId = null;
            db.ChapterFiles.Remove(db.ChapterFiles.Single());
            db.SaveChanges();
        }

        await PurgeAsync();

        Assert.False(File.Exists(_path));
        Assert.Single(Trashed());
        Assert.Empty(NotesLeft());
    }

    [Fact]
    public void A_file_that_was_there_after_all_is_not_replaced()
    {
        var packaged = Path.Combine(_world.Library, "new.cbz");
        File.WriteAllBytes(packaged, [1, 2, 3]);

        Assert.Throws<IOException>(() => UpgradeTrash.PlaceFile(packaged, _path));

        Assert.Equal(_original, File.ReadAllBytes(_path));
        Assert.True(File.Exists(packaged));
    }

    /// <summary>Fails the save that completes the queue row, once.</summary>
    private sealed class FailCompletion : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && eventData.Context!.ChangeTracker.Entries<DownloadQueueItem>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Status == QueueStatus.Completed))
            {
                Fired = true;
                throw new DbUpdateException("the database is locked");
            }

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task A_download_over_a_file_whose_rows_were_not_saved_puts_the_file_back()
    {
        var itemId = QueuePlain();
        var failure = new FailCompletion();

        await _world.ProcessAsync(itemId, interceptor: failure);

        Assert.True(failure.Fired);
        AssertOriginalBack();
        using (var db = _world.Db.NewContext())
        {
            var item = db.DownloadQueue.Single(q => q.Id == itemId);
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.Null(item.CompletedAt);
            Assert.Null(db.ChapterFiles.Single().ReplacedAtUtc);
        }

        await _world.ProcessAsync(itemId);

        Assert.NotEqual(_original, File.ReadAllBytes(_path));
        Assert.Empty(Trashed());
        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Completed, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.Equal(new FileInfo(_path).Length, check.ChapterFiles.Single().Size);
    }

    [Fact]
    public async Task A_new_download_whose_rows_were_not_saved_leaves_nothing_behind_and_can_be_retried()
    {
        var (chapterId, _) = _world.Chapter(2, withFile: false);
        var path = Path.Combine(_world.Library, "Series", "Series 002.cbz");
        var itemId = QueuePlain(chapterId, "o2");
        var failure = new FailCompletion();
        var before = Directory.GetFiles(Path.GetDirectoryName(_path)!);

        await _world.ProcessAsync(itemId, interceptor: failure);

        Assert.True(failure.Fired);
        Assert.Equal(before, Directory.GetFiles(Path.GetDirectoryName(_path)!));
        using (var db = _world.Db.NewContext())
        {
            Assert.Equal(QueueStatus.Failed, db.DownloadQueue.Single(q => q.Id == itemId).Status);
            Assert.Null(db.Chapters.Single(c => c.Id == chapterId).ChapterFileId);
            Assert.Equal(_fileId, Assert.Single(db.ChapterFiles).Id);
            Assert.Empty(db.StatsEvents);
        }

        await _world.ProcessAsync(itemId);

        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Completed, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.NotNull(check.Chapters.Single(c => c.Id == chapterId).ChapterFileId);
        Assert.Equal(before.Length + 1, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
        Assert.Single(check.StatsEvents);
    }

    [Fact]
    public async Task A_download_over_a_file_that_cannot_be_replaced_leaves_it()
    {
        var itemId = QueuePlain();
        _world.MoveOver = (_, _) => throw new IOException("the file is open");

        await _world.ProcessAsync(itemId);

        AssertOriginalBack();
        using var db = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Failed, db.DownloadQueue.Single(q => q.Id == itemId).Status);
    }
}
