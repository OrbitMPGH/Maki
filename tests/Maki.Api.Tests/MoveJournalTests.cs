using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Kavita;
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

    /// <summary>Every point a move between volumes can be cut off at.</summary>
    [Theory]
    [InlineData("half a copy")]
    [InlineData("the original aside")]
    [InlineData("the copy in place")]
    [InlineData("the original half deleted")]
    [InlineData("the original gone")]
    [InlineData("half taken back")]
    public async Task A_move_between_volumes_goes_back_from_wherever_it_stopped(string reached)
    {
        string from = At(_a, "Berserk"), to = At(_b, "Berserk"), staged = FolderMover.StagedName(to), aside = FolderMover.AsideName(from);
        using (BeginSeriesMove())
        {
            var copy = reached is "half a copy" or "the original aside" ? Path.GetFileName(staged) : "Berserk";
            Write(_b, copy + "/1.cbz", reached == "half a copy" ? "Ber" : "Berserk/1.cbz");
            if (reached != "half a copy")
            {
                Write(_b, copy + "/deep/2.cbz", "Berserk/deep/2.cbz");
                Directory.Move(from, aside);
            }

            if (reached is "the original half deleted" or "half taken back")
            {
                Directory.Delete(Path.Combine(aside, "deep"), recursive: true);
            }

            if (reached == "half taken back")
            {
                Directory.CreateDirectory(Path.Combine(aside, "deep"));
                File.WriteAllText(UpgradeTrash.StagedName(Path.Combine(aside, "deep", "2.cbz")), "Ber");
            }

            if (reached == "the original gone")
            {
                Directory.Delete(aside, recursive: true);
            }
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
        Assert.False(Directory.Exists(aside));
        Assert.False(Directory.Exists(staged));
        Assert.Equal(2, Directory.GetFiles(_a.Path, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task A_file_changed_in_the_new_place_before_the_move_goes_back_is_kept()
    {
        var aside = FolderMover.AsideName(At(_a, "Berserk"));
        using (BeginSeriesMove())
        {
            Write(_b, "Berserk/1.cbz", "a new file");
            Write(_b, "Berserk/deep/2.cbz");
            Directory.Move(At(_a, "Berserk"), aside);
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
        Assert.Equal("a new file", File.ReadAllText(At(_a, "Berserk/1 (2).cbz")));
        Assert.Equal(3, Directory.GetFiles(_a.Path, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>A rename that only changes the case goes through a third name.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_case_only_rename_cut_off_between_its_two_moves_goes_back(bool madeAgain)
    {
        using (var journal = Begin(MoveCommit.SeriesRenamed, value: "berserk"))
        {
            journal.Moving(At(_a, "Berserk"), At(_a, "berserk"), folder: true);
            Directory.Move(At(_a, "Berserk"), At(_a, "berserk.maki-rename"));
        }

        if (madeAgain)
        {
            Write(_a, "Berserk/3.cbz", "new");
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
        Assert.Equal("Berserk", Path.GetFileName(Assert.Single(Directory.GetDirectories(_a.Path))));
        Assert.Equal(madeAgain, File.Exists(At(_a, "Berserk/3.cbz")));
    }

    /// <summary>Only Linux can tell a mount from the folder below it.</summary>
    [Fact]
    public async Task A_root_that_lost_its_mount_keeps_the_note_whatever_is_listed_below_it()
    {
        using (BeginSeriesMove())
        {
            Directory.Move(At(_a, "Berserk"), At(_b, "Berserk"));
        }

        Write(_a, "below the mount.txt");
        var note = Assert.Single(Notes());
        var text = File.ReadAllText(note);
        Assert.Equal(OperatingSystem.IsLinux(), text.Contains("\"Mounted\":false"));
        File.WriteAllText(note, text.Replace("\"Mounted\":false", "\"Mounted\":true"));

        await RecoverAsync();

        Assert.Equal(OperatingSystem.IsLinux(), File.Exists(At(_b, "Berserk/1.cbz")));
        Assert.Equal(OperatingSystem.IsLinux(), Notes().Length == 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_somebody_else_made_at_the_destination_is_left_alone(bool betweenVolumes)
    {
        using (BeginSeriesMove())
        {
            Write(_b, "Berserk/1.cbz", "theirs");
            Write(_b, "Berserk/9.cbz", "theirs");
            if (betweenVolumes)
            {
                Write(_b, Path.GetFileName(FolderMover.StagedName(At(_b, "Berserk"))) + "/1.cbz", "Ber");
            }
        }

        await RecoverAsync();

        Assert.Equal("theirs", File.ReadAllText(At(_b, "Berserk/1.cbz")));
        Assert.Equal("theirs", File.ReadAllText(At(_b, "Berserk/9.cbz")));
        Assert.Equal("Berserk/1.cbz", File.ReadAllText(At(_a, "Berserk/1.cbz")));
        Assert.False(File.Exists(At(_a, "Berserk/9.cbz")));
        Assert.Single(Directory.GetDirectories(_b.Path));
        Assert.Empty(Notes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_made_again_at_the_old_place_gets_the_files_back(bool rename)
    {
        var to = rename ? At(_a, "Berserk (1989)") : At(_b, "Berserk");
        using (var journal = Begin(rename ? MoveCommit.SeriesRenamed : MoveCommit.SeriesInRoot, _b.Id, rename ? "Berserk (1989)" : null))
        {
            journal.Moving(At(_a, "Berserk"), to, folder: true, copies: !rename);
            Directory.Move(At(_a, "Berserk"), to);
            journal.Moved();
        }

        Write(_a, "Berserk/1.cbz", "downloaded again");
        Write(_a, "Berserk/3.cbz", "new");

        await RecoverAsync();

        Assert.Equal("downloaded again", File.ReadAllText(At(_a, "Berserk/1.cbz")));
        Assert.Equal("Berserk/1.cbz", File.ReadAllText(At(_a, "Berserk/1 (2).cbz")));
        Assert.Equal("Berserk/deep/2.cbz", File.ReadAllText(At(_a, "Berserk/deep/2.cbz")));
        Assert.Equal("new", File.ReadAllText(At(_a, "Berserk/3.cbz")));
        Assert.False(Directory.Exists(to));
        Assert.Empty(Notes());
    }

    [Theory]
    [InlineData("Berserk/1.cbz")]
    [InlineData("Berserk/.1.cbz.maki-replace")]
    [InlineData(null)]
    public async Task What_a_file_copied_to_another_volume_leaves_goes(string? left)
    {
        using (var journal = Begin(MoveCommit.SeriesInRoot, _b.Id))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), At(_b, "Berserk/1.cbz"));
            if (left is not null)
            {
                Write(_b, left, left == "Berserk/1.cbz" ? left : "Ber");
            }
        }

        await RecoverAsync();

        AssertWholeAt(_a, _b);
    }

    /// <summary>
    /// A step that cannot go back yet keeps the note. The steps that did go back must stay as they are on the next run,
    /// the folder must not go back under the file, and an older note of the series has to wait.
    /// </summary>
    [Fact]
    public async Task A_file_that_cannot_go_back_yet_does_so_on_the_next_run()
    {
        Write(_a, "Berserk/a.cbz", "one");
        Write(_a, "Berserk/b.cbz", "two");
        string At2(string name) => At(_a, "Berserk (1989)/" + name);
        using (var older = Begin(MoveCommit.SeriesRenamed, value: "other"))
        {
            older.Moving(At(_a, "Berserk/0.cbz"), At(_a, "Berserk/1.cbz"), fileId: 9);
        }

        using (var journal = Begin(MoveCommit.SeriesRenamed, value: "Berserk (1989)"))
        {
            journal.Moving(At(_a, "Berserk"), At(_a, "Berserk (1989)"), folder: true);
            Directory.Move(At(_a, "Berserk"), At(_a, "Berserk (1989)"));
            journal.Moved();
            foreach (var (from, to, id) in new[]
                     {
                         ("deep/2.cbz", "2.cbz", 1), ("a.cbz", "a~.cbz", 2), ("b.cbz", "b~.cbz", 3), ("a~.cbz", "b.cbz", 2), ("b~.cbz", "a.cbz", 3),
                     })
            {
                journal.Moving(At2(from), At2(to), fileId: id);
                File.Move(At2(from), At2(to));
            }
        }

        // A file where the folder has to be made again.
        Directory.Delete(At2("deep"));
        File.WriteAllText(At2("deep"), "in the way");

        await RecoverAsync();
        await RecoverAsync();

        Assert.Equal(2, Notes().Length);
        Assert.False(Directory.Exists(At(_a, "Berserk")));
        Assert.Equal("one", File.ReadAllText(At2("a.cbz")));
        Assert.Equal("two", File.ReadAllText(At2("b.cbz")));

        File.Delete(At2("deep"));
        await RecoverAsync();

        Assert.Equal("Berserk/deep/2.cbz", File.ReadAllText(At(_a, "Berserk/deep/2.cbz")));
        Assert.Equal("one", File.ReadAllText(At(_a, "Berserk/a.cbz")));
        Assert.Equal("two", File.ReadAllText(At(_a, "Berserk/b.cbz")));
        Assert.Equal("Berserk/1.cbz", File.ReadAllText(At(_a, "Berserk/0.cbz")));
        Assert.False(Directory.Exists(At(_a, "Berserk (1989)")));
        Assert.Empty(Notes());
    }

    [Fact]
    public void The_tmp_sweep_leaves_a_file_a_note_names()
    {
        var aside = PageConversionUndoService.AsidePath(_a.Path, 1);
        using (var journal = Begin(MoveCommit.ConversionUndone, 1))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), aside);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            File.Move(At(_a, "Berserk/1.cbz"), aside);
        }

        bool Sweep() => Maki.Api.Jobs.HousekeepingJob.SweepTmp(Path.GetDirectoryName(aside)!, new HashSet<string>(),
            DateTime.UtcNow.AddDays(60), NullLogger.Instance, CancellationToken.None, _paths);

        Assert.True(Sweep());
        Assert.True(File.Exists(aside));

        File.Delete(Assert.Single(Notes()));
        Assert.True(Sweep());
        Assert.False(File.Exists(aside));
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

    private int AddFile(string path)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = _seriesId, RelativePath = path, DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        return file.Id;
    }

    private async Task<RescanResult> RescanAsync()
    {
        await using var db = _db.NewContext();
        var settings = new FakeAppSettings();
        var registry = new Maki.Core.Sources.SourceRegistry([]);
        var linker = new CbzLinkService(db, registry,
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance),
            new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new SourceAvailability(settings, registry), TestQuality.Create(registry), settings, NullLogger<CbzLinkService>.Instance, paths: _paths);
        return await linker.RescanSeriesAsync(db.Series.Include(s => s.RootFolder).Single(s => s.Id == _seriesId));
    }

    /// <summary>A rename cut off before its save, on a share that was not there when Maki started.</summary>
    [Fact]
    public async Task A_rescan_puts_the_files_of_a_cut_off_rename_back_before_it_looks()
    {
        var row = AddFile("Berserk/1.cbz");
        using (var journal = Begin(MoveCommit.SeriesRenamed))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), At(_a, "Berserk/new.cbz"), fileId: row);
            File.Move(At(_a, "Berserk/1.cbz"), At(_a, "Berserk/new.cbz"));
        }

        var result = await RescanAsync();

        Assert.Equal(0, result.Removed);
        Assert.True(File.Exists(At(_a, "Berserk/1.cbz")));
        Assert.Empty(Notes());
        using var db = _db.NewContext();
        Assert.Equal("Berserk/1.cbz", db.ChapterFiles.Single(f => f.Id == row).RelativePath);
    }

    [Fact]
    public async Task A_rescan_lets_go_of_no_file_while_a_cut_off_move_waits_for_its_share()
    {
        var row = AddFile("Berserk/1.cbz");
        using (BeginSeriesMove())
        {
            Directory.Move(At(_a, "Berserk"), At(_b, "Berserk"));
        }

        Directory.CreateDirectory(At(_a, "Another"));
        Directory.Move(_b.Path, _b.Path + "-away");
        Assert.Equal(0, (await RescanAsync()).Removed);
        using (var db = _db.NewContext())
        {
            Assert.True(db.ChapterFiles.Any(f => f.Id == row));
        }

        Directory.Move(_b.Path + "-away", _b.Path);
        Assert.Equal(0, (await RescanAsync()).Removed);
        AssertWholeAt(_a, _b);
    }

    /// <summary>An earlier version's rescan adopted the file at its new place, so putting it back would leave that row empty.</summary>
    [Fact]
    public async Task A_file_a_rescan_gave_a_new_row_since_stays_where_it_is()
    {
        using (var journal = Begin(MoveCommit.SeriesRenamed))
        {
            journal.Moving(At(_a, "Berserk/1.cbz"), At(_a, "Berserk/new.cbz"), fileId: 4711);
            File.Move(At(_a, "Berserk/1.cbz"), At(_a, "Berserk/new.cbz"));
        }

        AddFile("Berserk/new.cbz");

        await RecoverAsync();

        Assert.True(File.Exists(At(_a, "Berserk/new.cbz")));
        Assert.Empty(Notes());
    }
}
