using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What a journal left by an ended process does with the files, by how far it got and what the database says.</summary>
public sealed class MoveJournalTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "maki-journal-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;
    private readonly RootFolder _a;
    private readonly RootFolder _b;
    private readonly int _seriesId;

    public MoveJournalTests()
    {
        _paths = new AppPaths(Path.Combine(_temp, "config"));
        using var db = _db.NewContext();
        _a = new RootFolder { Path = Path.Combine(_temp, "a") };
        _b = new RootFolder { Path = Path.Combine(_temp, "b") };
        db.RootFolders.AddRange(_a, _b);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = _a.Id };
        db.Series.Add(series);
        db.SaveChanges();
        _seriesId = series.Id;
        Directory.CreateDirectory(_a.Path);
        Directory.CreateDirectory(_b.Path);
        Write(_a, "Berserk/1.cbz");
        Write(_a, "Berserk/deep/2.cbz");
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_temp, recursive: true);
    }

    private static string At(RootFolder root, string path) => Path.Combine([root.Path, .. path.Split('/')]);

    private static void Write(RootFolder root, string path, string? content = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(root, path))!);
        File.WriteAllText(At(root, path), content ?? path);
    }

    private MoveJournal Begin(MoveCommit commit, int id = 0, string? value = null, Series? previous = null) =>
        MoveJournal.Begin(_paths, commit, _seriesId, [_a, _b], NullLogger.Instance, id, value, previous);

    private string[] Notes() => Directory.Exists(MoveJournal.Folder(_paths)) ? Directory.GetFiles(MoveJournal.Folder(_paths)) : [];

    private async Task RecoverAsync()
    {
        await using var db = _db.NewContext();
        await MoveJournal.RecoverAsync(db, _paths, NullLogger.Instance, CancellationToken.None);
    }

    private void AssertWholeAt(RootFolder root, RootFolder other)
    {
        Assert.Equal("Berserk/1.cbz", File.ReadAllText(At(root, "Berserk/1.cbz")));
        Assert.Equal("Berserk/deep/2.cbz", File.ReadAllText(At(root, "Berserk/deep/2.cbz")));
        Assert.False(Directory.Exists(At(other, "Berserk")));
        Assert.Empty(Notes());
    }

    private MoveJournal BeginSeriesMove()
    {
        var journal = Begin(MoveCommit.SeriesInRoot, _b.Id);
        journal.Moving(At(_a, "Berserk"), At(_b, "Berserk"), folder: true, copies: true);
        return journal;
    }

    [Fact]
    public async Task A_folder_moved_out_of_the_root_it_was_alone_in_goes_back()
    {
        using (BeginSeriesMove())
        {
            Directory.Move(At(_a, "Berserk"), At(_b, "Berserk"));
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
    }

    [Fact]
    public async Task A_saved_move_stays()
    {
        using (BeginSeriesMove())
        {
            Directory.Move(At(_a, "Berserk"), At(_b, "Berserk"));
        }

        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == _seriesId).RootFolderId = _b.Id;
            db.SaveChanges();
        }

        await RecoverAsync();

        AssertWholeAt(_b, _a);
    }

    [Fact]
    public async Task A_copy_cut_off_half_way_goes_and_the_original_stays()
    {
        using (BeginSeriesMove())
        {
            Write(_b, "Berserk/1.cbz", "Ber");
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
    }

    [Fact]
    public async Task An_original_already_half_deleted_is_made_whole_from_the_copy()
    {
        using (BeginSeriesMove())
        {
            Write(_b, "Berserk/1.cbz");
            Write(_b, "Berserk/deep/2.cbz");
            Directory.Delete(At(_a, "Berserk/deep"), recursive: true);
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
    }

    [Fact]
    public async Task A_copy_the_original_is_shorter_than_is_not_deleted()
    {
        using (BeginSeriesMove())
        {
            Write(_b, "Berserk/1.cbz");
            Write(_a, "Berserk/1.cbz", "Ber");
        }

        await RecoverAsync();

        Assert.Equal("Berserk/1.cbz", File.ReadAllText(At(_b, "Berserk/1.cbz")));
        Assert.Single(Notes());
    }

    [Fact]
    public async Task A_root_that_is_gone_keeps_the_note_for_the_next_run()
    {
        using (BeginSeriesMove())
        {
            Directory.Move(At(_a, "Berserk"), At(_b, "Berserk"));
        }

        var away = Path.Combine(_temp, "away");
        Directory.Move(_b.Path, away);
        await RecoverAsync();
        Assert.Single(Notes());

        Directory.Move(away, _b.Path);
        await RecoverAsync();

        AssertWholeAt(_a, _b);
    }

    [Fact]
    public async Task A_running_operation_is_left_alone()
    {
        using var journal = BeginSeriesMove();
        Directory.Move(At(_a, "Berserk"), At(_b, "Berserk"));

        await RecoverAsync();

        Assert.True(File.Exists(At(_b, "Berserk/1.cbz")));
        Assert.Single(Notes());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Two_files_swapping_names_get_them_back_wherever_it_stopped(int moves)
    {
        Write(_a, "Berserk/2.cbz", "the other one");
        string one = At(_a, "Berserk/1.cbz"), two = At(_a, "Berserk/2.cbz"), aside = At(_a, "Berserk/aside.cbz");
        using (var journal = Begin(MoveCommit.SeriesRenamed))
        {
            foreach (var ((from, to, id), i) in new[] { (one, aside, 1), (two, one, 2), (aside, two, 1) }.Select((m, i) => (m, i)))
            {
                journal.Moving(from, to, fileId: id);
                if (i < moves)
                {
                    File.Move(from, to);
                }
                else
                {
                    break;
                }
            }
        }

        await RecoverAsync();

        Assert.Equal("Berserk/1.cbz", File.ReadAllText(one));
        Assert.Equal("the other one", File.ReadAllText(two));
        Assert.False(File.Exists(aside));
        Assert.Empty(Notes());
    }

    [Fact]
    public async Task Only_a_file_no_row_names_goes_back_to_where_it_was_imported_from()
    {
        var source = Path.Combine(_temp, "downloads");
        Directory.CreateDirectory(source);
        using (var journal = Begin(MoveCommit.FileRecorded))
        {
            foreach (var name in new[] { "3.cbz", "4.cbz" })
            {
                File.WriteAllText(Path.Combine(source, name), name);
                journal.Moving(Path.Combine(source, name), At(_a, "Berserk/" + name));
                File.Move(Path.Combine(source, name), At(_a, "Berserk/" + name));
            }
        }

        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Add(new ChapterFile { SeriesId = _seriesId, RelativePath = Path.Combine("Berserk", "3.cbz"), DateAdded = DateTime.UtcNow });
            db.SaveChanges();
        }

        await RecoverAsync();

        Assert.True(File.Exists(At(_a, "Berserk/3.cbz")));
        Assert.False(File.Exists(At(_a, "Berserk/4.cbz")));
        Assert.Equal("4.cbz", File.ReadAllText(Path.Combine(source, "4.cbz")));
        Assert.Empty(Notes());
    }

    [Fact]
    public async Task Another_file_that_took_the_place_since_is_not_moved()
    {
        using (var journal = Begin(MoveCommit.SeriesRenamed))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), At(_a, "Berserk/Berserk 1.cbz"), fileId: 1);
            File.Delete(At(_a, "Berserk/1.cbz"));
            Write(_a, "Berserk/Berserk 1.cbz", "something else");
        }

        await RecoverAsync();

        Assert.False(File.Exists(At(_a, "Berserk/1.cbz")));
        Assert.Equal("something else", File.ReadAllText(At(_a, "Berserk/Berserk 1.cbz")));
        Assert.Empty(Notes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replaced_file_goes_into_the_trash_only_when_the_history_names_it_there(bool saved)
    {
        var trash = $"{UpgradeTrash.FolderName}/{_seriesId}/1-1.cbz";
        using (var journal = Begin(MoveCommit.TrashRecorded))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), At(_a, trash));
        }

        if (saved)
        {
            using var db = _db.NewContext();
            var chapter = new Chapter { SeriesId = _seriesId, Number = 1, Language = "en" };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.UpgradeHistory.Add(new UpgradeHistory
            {
                SeriesId = _seriesId, ChapterId = chapter.Id, TrashPath = trash, CreatedAtUtc = DateTime.UtcNow, BeforeJson = "{}", AfterJson = "{}",
            });
            db.SaveChanges();
        }

        await RecoverAsync();

        Assert.Equal(saved, File.Exists(At(_a, trash)));
        Assert.Equal(!saved, File.Exists(At(_a, "Berserk/1.cbz")));
        Assert.Empty(Notes());
    }

    [Fact]
    public void A_step_cut_off_while_it_was_written_does_not_hide_the_ones_before()
    {
        using (var journal = Begin(MoveCommit.SeriesRenamed))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), At(_a, "Berserk/Berserk 1.cbz"), fileId: 1);
        }

        File.AppendAllText(Assert.Single(Notes()), "{\"From\":{\"Ro");

        Assert.True(MoveJournal.Names(_paths, At(_a, "Berserk/1.cbz")));
        Assert.False(MoveJournal.Names(_paths, At(_a, "Berserk/deep/2.cbz")));
    }

    [Fact]
    public void A_place_that_is_taken_is_refused_by_a_folder_move()
    {
        Write(_b, "Berserk/1.cbz", "already here");

        Assert.Throws<IOException>(() => FolderMover.Move(
            At(_a, "Berserk"), At(_b, "Berserk"), Directory.Move, path => Directory.Delete(path, recursive: true)));

        Assert.Equal("already here", File.ReadAllText(At(_b, "Berserk/1.cbz")));
        Assert.True(File.Exists(At(_a, "Berserk/1.cbz")));
    }
}
