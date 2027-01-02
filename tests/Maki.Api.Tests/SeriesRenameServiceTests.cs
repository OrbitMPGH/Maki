using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Naming;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Applying the naming formats to a series already on disk. The formats themselves are covered by
/// NamingFormatterTests; what matters here is that the folder, the files and the rows they're
/// recorded in all end up agreeing, and that the guards refuse the cases that would leave them
/// disagreeing.
/// </summary>
public class SeriesRenameServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-rename-" + Guid.NewGuid().ToString("N")[..8]);

    public SeriesRenameServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private SeriesRenameService Service(MakiDbContext? db = null, AppPaths? paths = null)
    {
        var scans = new KavitaScanService(
            new KavitaClient(new StubHttpClientFactory("{}")),
            _settings,
            _db.ScopeFactory(),
            NullLogger<KavitaScanService>.Instance);

        return new SeriesRenameService(
            db ?? _db.NewContext(),
            new NamingService(_settings),
            scans,
            new TestLocalizer(),
            NullLogger<SeriesRenameService>.Instance,
            paths: paths);
    }

    /// <summary>Seeds a series with one chapter per number, and a real file on disk for each.</summary>
    private int SeedSeries(
        string title, string folderName, int? year = 1989,
        params (decimal Number, int? Volume, string Language)[] chapters)
    {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();

        var series = new Series
        {
            Title = title,
            SortTitle = title,
            Year = year,
            FolderName = folderName,
            RootFolderId = rootFolder.Id
        };
        db.Series.Add(series);
        db.SaveChanges();

        Directory.CreateDirectory(Path.Combine(_root, folderName));

        foreach (var (number, volume, language) in chapters)
        {
            var chapter = new Chapter
            {
                SeriesId = series.Id,
                Number = number,
                Volume = volume,
                Language = language
            };
            db.Chapters.Add(chapter);
            db.SaveChanges();

            var relative = Path.Combine(folderName,
                FileNameBuilder.BuildChapterFileName(series, chapter));
            File.WriteAllText(Path.Combine(_root, relative), "cbz");

            var file = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = relative,
                Size = 3,
                SourceName = "test",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();

            chapter.ChapterFileId = file.Id;
            db.SaveChanges();
        }

        return series.Id;
    }

    [Fact]
    public async Task Plan_reports_the_folder_the_default_format_wants()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));

        var plan = await Service().PlanAsync(id, CancellationToken.None);

        Assert.NotNull(plan);
        Assert.Equal("Berserk", plan!.FolderFrom);
        Assert.Equal("Berserk (1989)", plan.FolderTo);
        Assert.True(plan.FolderChanged);
        Assert.Single(plan.Files);
        Assert.Equal("Berserk (1989)/Berserk Vol.3 Ch.24.cbz", plan.Files[0].To);
    }

    /// <summary>Rewrites how the series' rows spell their folders, as another system would have.</summary>
    private void Respell(int seriesId, char separator)
    {
        using var db = _db.NewContext();
        foreach (var file in db.ChapterFiles.Where(f => f.SeriesId == seriesId).ToList())
        {
            file.RelativePath = file.RelativePath.Replace('\\', separator).Replace('/', separator);
        }

        db.SaveChanges();
    }

    [Theory]
    [InlineData('/')]
    [InlineData('\\')]
    public async Task Plan_shows_every_path_with_forward_slashes(char stored)
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        Respell(id, stored);

        var plan = await Service().PlanAsync(id, CancellationToken.None);

        var file = Assert.Single(plan!.Files);
        Assert.Equal("Berserk/Berserk Vol.3 Ch.24.cbz", file.From);
        Assert.Equal("Berserk (1989)/Berserk Vol.3 Ch.24.cbz", file.To);
    }

    [Theory]
    [InlineData('/')]
    [InlineData('\\')]
    public async Task A_name_that_differs_only_in_its_slashes_is_not_a_rename(char stored)
    {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        Respell(id, stored);

        var plan = await Service().PlanAsync(id, CancellationToken.None);

        Assert.False(plan!.HasChanges);
        Assert.Empty(plan.Files);
    }

    [Fact]
    public async Task The_plan_shown_and_the_plan_confirmed_have_one_fingerprint()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        Respell(id, '/');
        var shown = await Service().PlanAsync(id, CancellationToken.None);

        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == id);
        var confirmed = await Service().PlanAsync(series, CancellationToken.None);

        Assert.Equal(shown!.Fingerprint, confirmed.Fingerprint);
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), confirmed.Files[0].To);
    }

    [Fact]
    public async Task Plan_has_nothing_to_do_when_the_names_already_match()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));

        var plan = await Service().PlanAsync(id, CancellationToken.None);

        Assert.False(plan!.HasChanges);
        Assert.Empty(plan.Files);
    }

    [Fact]
    public async Task Rename_moves_the_folder_and_updates_the_rows()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: [(24m, 3, "en"), (25m, 3, "en")]);

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Null(result.Error);
        Assert.Empty(result.Warnings);

        Assert.False(Directory.Exists(Path.Combine(_root, "Berserk")));
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));

        using var db = _db.NewContext();
        Assert.Equal("Berserk (1989)", db.Series.Single(s => s.Id == id).FolderName);
        Assert.All(db.ChapterFiles.Where(f => f.SeriesId == id).ToList(),
            f => Assert.StartsWith("Berserk (1989)", f.RelativePath));
        Assert.All(db.ChapterFiles.Where(f => f.SeriesId == id).ToList(), f => Assert.False(f.NamedByMaki));
    }

    [Fact]
    public async Task Rename_follows_a_changed_chapter_format()
    {
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk - 024.cbz")));
        Assert.False(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));

        using var db = _db.NewContext();
        var file = db.ChapterFiles.Single(f => f.SeriesId == id);
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk - 024.cbz"), file.RelativePath);
        Assert.True(file.NamedByMaki);
    }

    [Fact]
    public async Task Rename_is_refused_while_a_download_is_in_flight()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));

        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Add(new DownloadQueueItem
            {
                SeriesId = id,
                ChapterId = db.Chapters.First(c => c.SeriesId == id).Id,
                Status = QueueStatus.Downloading
            });
            db.SaveChanges();
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("error.seriesRename.activeDownload", result.Error);
        Assert.True(Directory.Exists(Path.Combine(_root, "Berserk")));
    }

    [Fact]
    public async Task Rename_goes_ahead_when_downloads_are_only_queued()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));

        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Add(new DownloadQueueItem
            {
                SeriesId = id,
                ChapterId = db.Chapters.First(c => c.SeriesId == id).Id,
                Status = QueueStatus.Queued
            });
            db.SaveChanges();
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
    }

    [Fact]
    public async Task Rename_keeps_the_two_languages_of_one_chapter_apart()
    {
        // The same chapter in two languages, under a format with no {Chapter Language} in it.
        // FileNameBuilder appends the code for anything that isn't English, so these resolve to two
        // names rather than one — before it did, the second download overwrote the first.
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        SeedExtraChapterWithFile(id, 24m, 3, "es", "Berserk Vol.3 Ch.24 (spanish).cbz");

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        using var db = _db.NewContext();
        Assert.Equal(
            [
                Path.Combine("Berserk (1989)", "Berserk Vol.3 Ch.24 [es].cbz"),
                Path.Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"),
            ],
            db.ChapterFiles.Select(f => f.RelativePath).OrderBy(p => p).ToList());
    }

    [Fact]
    public async Task Rename_is_refused_when_two_chapters_want_one_name()
    {
        // Two rows for the same chapter in the same language — a duplicate sync leaves these, and
        // nothing in the format can tell them apart.
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        SeedExtraChapterWithFile(id, 24m, 3, "en", "Berserk Vol.3 Ch.24 (copy).cbz");

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("error.seriesRename.formatCollision", result.Error);
        Assert.NotEmpty(result.Warnings);
    }

    /// <summary>A second chapter row for a number the series already has, with a file of its own.</summary>
    private void SeedExtraChapterWithFile(
        int seriesId, decimal number, int? volume, string language, string fileName)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter
        {
            SeriesId = seriesId, Number = number, Volume = volume, Language = language
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();

        var relativePath = Path.Combine("Berserk (1989)", fileName);
        File.WriteAllText(Path.Combine(_root, relativePath), "x");

        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = relativePath,
            Size = 3,
            SourceName = "test",
            DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        chapter.ChapterFileId = file.Id;
        db.SaveChanges();
    }

    [Fact]
    public async Task Rename_refuses_to_merge_into_an_existing_folder()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        Directory.CreateDirectory(Path.Combine(_root, "Berserk (1989)"));

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Contains("error.series.destinationExists", result.Error);
    }

    // Another work of the same title and year got "[mb-id]" on create; renaming it while its own folder was
    // not on disk yet skipped every check and gave it the first series' folder.
    [Fact]
    public async Task Rename_refuses_a_folder_another_series_owns_even_without_its_own_folder()
    {
        var owner = SeedSeries("Monster", "Monster (1994)", 1994, (1m, 1, "en"));
        int id;
        using (var db = _db.NewContext())
        {
            var rootId = db.Series.Single(s => s.Id == owner).RootFolderId;
            var other = new Series
            {
                Title = "Monster", SortTitle = "Monster", Year = 1994, FolderName = "Monster (1994) [mb-123]", RootFolderId = rootId,
            };
            db.Series.Add(other);
            db.SaveChanges();
            id = other.Id;
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Contains("error.series.destinationExists", result.Error);
        using var check = _db.NewContext();
        Assert.Equal("Monster (1994) [mb-123]", check.Series.Single(s => s.Id == id).FolderName);
    }

    [Fact]
    public async Task Rename_is_a_no_op_when_nothing_changes()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));
    }

    [Fact]
    public async Task Missing_file_still_gets_its_row_repointed()
    {
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        File.Delete(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"));

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Contains(result.Warnings, w => w.Contains("error.seriesRename.fileMissingUpdated"));

        // The row has to follow the format either way: leaving it pointing at a name nothing will
        // ever be written under is worse than recording where the file should be.
        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk - 024.cbz"),
            db.ChapterFiles.Single(f => f.SeriesId == id).RelativePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rename_refuses_while_the_root_is_unreachable(bool emptyMountPoint)
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        Directory.Delete(_root, recursive: true);
        if (emptyMountPoint)
        {
            Directory.CreateDirectory(_root);
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("error.series.rootUnavailable", result.ErrorCode);
        using var db = _db.NewContext();
        Assert.Equal("Berserk", db.Series.Single(s => s.Id == id).FolderName);
        Assert.StartsWith("Berserk" + Path.DirectorySeparatorChar, db.ChapterFiles.Single(f => f.SeriesId == id).RelativePath);
    }

    [Fact]
    public async Task Rename_many_reports_an_unreachable_root_per_series()
    {
        var offline = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        using (var db = _db.NewContext())
        {
            db.RootFolders.Single(r => r.Id == db.Series.Single(s => s.Id == offline).RootFolderId).Path =
                Path.Combine(_root, "unmounted");
            db.SaveChanges();
        }

        var online = SeedSeries("Vagabond", "Vagabond", chapters: (1m, 1, "en"));

        var results = await Service().RenameManyAsync([offline, online], CancellationToken.None);

        Assert.Equal("error.series.rootUnavailable", results[0].ErrorCode);
        Assert.True(results[1].Applied);
    }

    [Fact]
    public async Task A_missing_series_folder_repoints_only_the_files_found_under_the_new_one()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: [(24m, 3, "en"), (25m, 3, "en")]);
        Directory.CreateDirectory(Path.Combine(_root, "Berserk (1989)"));
        File.Move(Path.Combine(_root, "Berserk", "Berserk Vol.3 Ch.24.cbz"),
            Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"));
        Directory.Delete(Path.Combine(_root, "Berserk"), recursive: true);

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Contains(result.Warnings, w => w.Contains("error.seriesRename.fileFailed"));
        using var db = _db.NewContext();
        var paths = db.ChapterFiles.Where(f => f.SeriesId == id).Select(f => f.RelativePath).ToList();
        Assert.Contains(Path.Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), paths);
        Assert.Contains(Path.Combine("Berserk", "Berserk Vol.3 Ch.25.cbz"), paths);
    }

    /// <summary>
    /// The folder moves first, so a file that is then skipped is under the new folder at its old
    /// name. Its row has to say so, or it names a folder that no longer exists.
    /// </summary>
    [Fact]
    public async Task Folder_rename_with_a_colliding_target_keeps_every_path_resolvable()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        var imported = SeedChapterAt(id, 25m, 3, Path.Combine("Berserk", "Berserk.v03.c25.cbz"));
        File.WriteAllText(Path.Combine(_root, "Berserk", "Berserk Vol.3 Ch.25.cbz"), "someone else");

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Contains(result.Warnings, w => w.Contains("error.seriesRename.fileSkippedExists"));

        using var db = _db.NewContext();
        Assert.All(db.ChapterFiles.Where(f => f.SeriesId == id).ToList(),
            f => Assert.True(File.Exists(Path.Combine(_root, f.RelativePath)), f.RelativePath));
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk.v03.c25.cbz"),
            db.ChapterFiles.Single(f => f.Id == imported).RelativePath);
    }

    [Fact]
    public async Task Rename_can_swap_two_chapter_filenames()
    {
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var ch24 = SeedChapterAt(id, 24m, 3, Path.Combine("Berserk (1989)", "Berserk - 025.cbz"));
        var ch25 = SeedChapterAt(id, 25m, 3, Path.Combine("Berserk (1989)", "Berserk - 024.cbz"));
        File.WriteAllText(Path.Combine(_root, "Berserk (1989)", "Berserk - 025.cbz"), "ch24");
        File.WriteAllText(Path.Combine(_root, "Berserk (1989)", "Berserk - 024.cbz"), "ch25");

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Empty(result.Warnings);
        Assert.Equal("ch24", File.ReadAllText(Path.Combine(_root, "Berserk (1989)", "Berserk - 024.cbz")));
        Assert.Equal("ch25", File.ReadAllText(Path.Combine(_root, "Berserk (1989)", "Berserk - 025.cbz")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "Berserk (1989)")).Length);

        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk - 024.cbz"),
            db.ChapterFiles.Single(f => f.Id == ch24).RelativePath);
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk - 025.cbz"),
            db.ChapterFiles.Single(f => f.Id == ch25).RelativePath);
    }

    /// <summary>
    /// The staged name a swap steps a file aside to must keep the real extension at the end, or a
    /// file that never makes it back to its own name (see StayPut) is invisible to Health and
    /// rescan, which only recognize a comic archive by its trailing extension.
    /// </summary>
    [Fact]
    public void Staged_name_keeps_the_extension_at_the_end()
    {
        var staged = SeriesRenameService.StagedName(Path.Combine(_root, "Berserk - 024.cbz"));

        Assert.EndsWith(".cbz", staged);
        Assert.Matches(@"^.*Berserk - 024\.maki-rename-[0-9a-f]{8}\.cbz$", staged);
    }

    [Fact]
    public void Case_only_move_puts_the_file_back_when_the_second_step_fails()
    {
        var from = Path.Combine(_root, "Berserk.cbz");
        File.WriteAllText(from, "cbz");
        var calls = 0;

        Assert.Throws<IOException>(() => SeriesRenameService.MovePath(
            from, Path.Combine(_root, "berserk.cbz"), (s, d) =>
            {
                if (++calls == 2)
                {
                    throw new IOException("second step failed");
                }

                File.Move(s, d);
            }));

        Assert.Equal(["Berserk.cbz"], Directory.GetFiles(_root).Select(f => Path.GetFileName(f)).ToArray());
    }

    [Fact]
    public async Task Rename_is_refused_when_the_plan_changed_since_the_preview()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var previewed = await Service().PlanAsync(id, CancellationToken.None);

        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} {Chapter Number:000}");
        var stale = await Service().RenameAsync(id, previewed!.Fingerprint, CancellationToken.None);

        Assert.False(stale.Applied);
        Assert.Equal("error.seriesRename.planChanged", stale.Error);
        Assert.Equal("error.seriesRename.planChanged", stale.ErrorCode);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));

        var current = await Service().PlanAsync(id, CancellationToken.None);
        var applied = await Service().RenameAsync(id, current!.Fingerprint, CancellationToken.None);

        Assert.True(applied.Applied);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk 024.cbz")));
    }

    /// <summary>
    /// The importer enumerates recursively, so an adopted library can hold chapters in
    /// sub-folders. Naming them by file name alone builds a source path that has never existed:
    /// the move is skipped as "missing" and the row is repointed at the new name anyway, which
    /// loses the file for the reader, OPDS and the health scan alike.
    /// </summary>
    [Fact]
    public async Task Rename_carries_a_chapter_nested_below_the_series_folder()
    {
        var id = SeedSeries("Berserk", "Berserk");
        var nested = SeedChapterAt(id, 24m, 3, Path.Combine("Berserk", "Volume 03", "raw scan.cbz"));

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Empty(result.Warnings);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));

        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"),
            db.ChapterFiles.Single(f => f.Id == nested).RelativePath);
    }

    /// <summary>
    /// What a completed torrent import asks for: name what just arrived, touch nothing else. The
    /// folder in particular has to survive, or one grabbed release rewrites every path in a series
    /// that the user never asked to reorganise.
    /// </summary>
    [Fact]
    public async Task RenameFiles_names_only_the_listed_files_and_leaves_the_folder()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        var imported = SeedChapterAt(id, 25m, 3, Path.Combine("Berserk", "Berserk.v03.c25.SOMEGROUP.cbz"));

        var result = await Service().RenameFilesAsync(id, [imported], CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Empty(result.Warnings);

        // The import's own file took the format; the folder and the chapter that was already there
        // are exactly where they were.
        Assert.True(File.Exists(Path.Combine(_root, "Berserk", "Berserk Vol.3 Ch.25.cbz")));
        Assert.True(File.Exists(Path.Combine(_root, "Berserk", "Berserk Vol.3 Ch.24.cbz")));
        Assert.False(Directory.Exists(Path.Combine(_root, "Berserk (1989)")));

        using var db = _db.NewContext();
        Assert.Equal("Berserk", db.Series.Single(s => s.Id == id).FolderName);
        Assert.Equal(Path.Combine("Berserk", "Berserk Vol.3 Ch.25.cbz"),
            db.ChapterFiles.Single(f => f.Id == imported).RelativePath);
    }

    [Fact]
    public async Task RenameFiles_with_nothing_to_name_does_not_touch_the_series()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));

        var result = await Service().RenameFilesAsync(id, [], CancellationToken.None);

        Assert.True(result.Applied);
        Assert.True(Directory.Exists(Path.Combine(_root, "Berserk")));

        using var db = _db.NewContext();
        Assert.Equal("Berserk", db.Series.Single(s => s.Id == id).FolderName);
    }

    /// <summary>
    /// A volume compilation is one file backing several chapters. Named after its first chapter it
    /// asks for the name that chapter's own file wants, and a case-sensitive filesystem answers by
    /// writing a second file beside it rather than refusing.
    /// </summary>
    [Fact]
    public async Task Compilation_is_named_after_its_volume_not_its_first_chapter()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var compilation = SeedCompilationAt(
            id, Path.Combine("Berserk (1989)", "Berserk v01 (Digital) (1r0n).cbz"),
            (1m, 1), (2m, 1), (3m, 1));

        var result = await Service().RenameFilesAsync(id, [compilation], CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Empty(result.Warnings);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.1.cbz")));

        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk Vol.1.cbz"),
            db.ChapterFiles.Single(f => f.Id == compilation).RelativePath);
    }

    /// <summary>
    /// A chapter with no volume sorted ahead of the volume's own chapters and named the file
    /// "Ch.2.1-5", which reads back as chapter 2.1 and stops being a volume.
    /// </summary>
    [Fact]
    public async Task A_chapter_without_a_volume_does_not_lead_the_span()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var compilation = SeedCompilationAt(
            id, Path.Combine("Berserk (1989)", "Berserk v01 (Digital) (Oak).cbz"),
            (1m, 1), (2m, 1), (2.1m, null), (3m, 1));

        var result = await Service().RenameFilesAsync(id, [compilation], CancellationToken.None);

        Assert.True(result.Applied);
        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk Vol.1 Ch.1-3.cbz"),
            db.ChapterFiles.Single(f => f.Id == compilation).RelativePath);
    }

    /// <summary>Half a volume can't claim the volume's name: the other half wants it too.</summary>
    [Fact]
    public async Task Compilation_covering_part_of_a_volume_keeps_its_chapter_range()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var first = SeedCompilationAt(
            id, Path.Combine("Berserk (1989)", "first half.cbz"), (1m, 1), (2m, 1));
        SeedCompilationAt(id, Path.Combine("Berserk (1989)", "second half.cbz"), (3m, 1), (4m, 1));

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Empty(result.Warnings);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.1 Ch.1-2.cbz")));
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.1 Ch.3-4.cbz")));

        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk Vol.1 Ch.1-2.cbz"),
            db.ChapterFiles.Single(f => f.Id == first).RelativePath);
    }

    /// <summary>
    /// File.Exists asks the filesystem, and a case-sensitive one calls a name that differs from an
    /// existing file only in case free — the move then leaves two files the rest of the library
    /// reads as one. (On a case-insensitive host this is what File.Exists already did.)
    /// </summary>
    [Fact]
    public async Task Rename_refuses_a_target_an_existing_file_holds_in_another_case()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var imported = SeedChapterAt(id, 25m, 3, Path.Combine("Berserk (1989)", "Berserk.v03.c25.cbz"));
        File.WriteAllText(Path.Combine(_root, "Berserk (1989)", "berserk vol.3 ch.25.cbz"), "cbz");

        var result = await Service().RenameFilesAsync(id, [imported], CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Contains(result.Warnings, w => w.Contains("error.seriesRename.fileSkippedExists"));
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk.v03.c25.cbz")));

        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk.v03.c25.cbz"),
            db.ChapterFiles.Single(f => f.Id == imported).RelativePath);
    }

    /// <summary>
    /// A row with nothing on disk still follows the folder rename, but not onto a name another
    /// file answers to — that leaves two rows describing one archive.
    /// </summary>
    [Fact]
    public async Task Missing_file_is_not_repointed_onto_a_name_something_else_holds()
    {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var missing = SeedChapterAt(id, 25m, 3, Path.Combine("Berserk (1989)", "Berserk.v03.c25.cbz"));
        File.Delete(Path.Combine(_root, "Berserk (1989)", "Berserk.v03.c25.cbz"));
        File.WriteAllText(Path.Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.25.cbz"), "someone else");

        var result = await Service().RenameFilesAsync(id, [missing], CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Contains(result.Warnings, w => w.Contains("error.seriesRename.fileSkippedExists"));

        using var db = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk.v03.c25.cbz"),
            db.ChapterFiles.Single(f => f.Id == missing).RelativePath);
    }

    /// <summary>Adds one file at an exact path, backing every chapter listed.</summary>
    private int SeedCompilationAt(
        int seriesId, string relativePath, params (decimal Number, int? Volume)[] chapters)
    {
        using var db = _db.NewContext();
        var absolute = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, "cbz");

        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = relativePath,
            Size = 3,
            SourceName = "test",
            DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();

        foreach (var (number, volume) in chapters)
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId,
                Number = number,
                Volume = volume,
                Language = "en",
                ChapterFileId = file.Id
            });
        }

        db.SaveChanges();
        return file.Id;
    }

    /// <summary>Adds one chapter backed by a file at an exact path, sub-folders and all.</summary>
    private int SeedChapterAt(int seriesId, decimal number, int? volume, string relativePath)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter
        {
            SeriesId = seriesId,
            Number = number,
            Volume = volume,
            Language = "en"
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();

        var absolute = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, "cbz");

        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = relativePath,
            Size = 3,
            SourceName = "test",
            DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();

        chapter.ChapterFileId = file.Id;
        db.SaveChanges();
        return file.Id;
    }

    [Fact]
    public async Task Plan_keeps_the_pdf_extension_on_a_placed_pdf()
    {
        var id = SeedSeries("Look Back", "Look Back");
        SeedChapterAt(id, 1m, null, Path.Combine("Look Back", "Look Back.pdf"));

        var plan = await Service().PlanAsync(id, CancellationToken.None);

        Assert.NotNull(plan);
        var file = Assert.Single(plan!.Files);
        Assert.EndsWith(".pdf", file.To);
    }

    [Fact]
    public async Task Rename_carries_the_health_inventory_to_the_new_paths()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        File.WriteAllText(Path.Combine(_root, "Berserk", "extra.cbz"), "cbz");
        int linkedId, extraId;
        using (var db = _db.NewContext())
        {
            var file = db.ChapterFiles.Single(f => f.SeriesId == id);
            var rootId = db.Series.Single(s => s.Id == id).RootFolderId;
            var linked = new HealthFile { RootFolderId = rootId, SeriesId = id, ChapterFileId = file.Id, RelativePath = file.RelativePath, ContentHash = "H" };
            var extra = new HealthFile { RootFolderId = rootId, RelativePath = Path.Combine("Berserk", "extra.cbz"), ContentHash = "E" };
            db.HealthFiles.AddRange(linked, extra);
            db.SaveChanges();
            (linkedId, extraId) = (linked.Id, extra.Id);
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        using var check = _db.NewContext();
        Assert.Equal(check.ChapterFiles.Single(f => f.SeriesId == id).RelativePath,
            check.HealthFiles.Single(f => f.Id == linkedId).RelativePath);
        Assert.Equal(Path.Combine("Berserk (1989)", "extra.cbz"), check.HealthFiles.Single(f => f.Id == extraId).RelativePath);
        Assert.DoesNotContain(check.HealthFiles, f => f.Removed);
    }

    [Fact]
    public async Task Rename_retires_the_old_row_when_the_new_path_already_has_one()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        int oldId, occupantId, fileId;
        using (var db = _db.NewContext())
        {
            var file = db.ChapterFiles.Single(f => f.SeriesId == id);
            fileId = file.Id;
            var rootId = db.Series.Single(s => s.Id == id).RootFolderId;
            var old = new HealthFile { RootFolderId = rootId, SeriesId = id, ChapterFileId = file.Id, RelativePath = file.RelativePath, ContentHash = "H" };
            var occupant = new HealthFile { RootFolderId = rootId, RelativePath = Path.Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), ContentHash = "H" };
            db.HealthFiles.AddRange(old, occupant);
            db.SaveChanges();
            db.HealthFindings.AddRange(
                new HealthFinding { FileId = old.Id, Version = old.Version, Kind = "duplicate" },
                new HealthFinding { FileId = occupant.Id, Version = occupant.Version, Kind = "duplicate" });
            db.SaveChanges();
            (oldId, occupantId) = (old.Id, occupant.Id);
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        using var check = _db.NewContext();
        Assert.True(check.HealthFiles.Single(f => f.Id == oldId).Removed);
        Assert.Equal(fileId, check.HealthFiles.Single(f => f.Id == occupantId).ChapterFileId);
        Assert.All(check.HealthFindings.ToList(), f => Assert.Equal("resolved", f.State));
    }

    [Fact]
    public async Task A_folder_rename_carries_files_that_back_no_chapter()
    {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        File.WriteAllText(Path.Combine(_root, "Berserk", "Berserk - Extra 1.cbz"), "cbz");
        int looseId;
        using (var db = _db.NewContext())
        {
            var loose = new ChapterFile { SeriesId = id, RelativePath = Path.Combine("Berserk", "Berserk - Extra 1.cbz"), Size = 3, SourceName = "import" };
            db.ChapterFiles.Add(loose);
            db.SaveChanges();
            looseId = loose.Id;
        }

        var result = await Service().RenameAsync(id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.True(File.Exists(Path.Combine(_root, "Berserk (1989)", "Berserk - Extra 1.cbz")));
        using var check = _db.NewContext();
        var row = check.ChapterFiles.Single(f => f.Id == looseId);
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk - Extra 1.cbz"), row.RelativePath);
        Assert.False(row.NamedByMaki);
    }

    [Theory]
    [InlineData("Berserk")]
    [InlineData("Old Berserk")]
    public async Task A_rename_that_is_not_saved_puts_the_folder_and_the_files_back(string folder)
    {
        var seriesId = SeedSeries("Berserk", folder, 1989, (1, null, "en"), (2, null, "en"));
        using (var db = _db.NewContext())
        {
            // The two hold each other's names, so one has to step aside first.
            var files = db.ChapterFiles.OrderBy(f => f.Id).ToList();
            (files[0].RelativePath, files[1].RelativePath) = (files[1].RelativePath, files[0].RelativePath);
            db.SaveChanges();
            File.WriteAllText(Path.Combine(_root, files[0].RelativePath), "one");
        }

        _settings.Set(SettingKeys.LibrarySeriesFolderFormat, "{Series Title}");
        var paths = new AppPaths(_root + "-config");
        using var cut = new CutOff(paths, db => db.ChangeTracker.Entries<ChapterFile>().Any(e => e.State == EntityState.Modified), _root);
        try
        {
            await cut.AssertUndoneAsync(_db, db => Service(db, paths).RenameAsync(seriesId, CancellationToken.None));

            var result = await Service(paths: paths).RenameAsync(seriesId, CancellationToken.None);

            Assert.True(result.Applied);
            Assert.Empty(result.Warnings);
            Assert.Empty(cut.Notes);
            Assert.True(Directory.Exists(Path.Combine(_root, "Berserk")));
        }
        finally
        {
            Directory.Delete(paths.ConfigDir, recursive: true);
        }
    }

    /// <summary>A name near the limit could be saved, and then neither renamed nor replaced.</summary>
    [Fact]
    public void Temporary_names_stay_within_what_a_folder_takes()
    {
        var longName = Path.Combine(_root, new string('x', 249) + ".cbz");
        foreach (var temporary in new[]
                 {
                     SeriesRenameService.StagedName(longName), SeriesRenameService.HalfwayName(longName), UpgradeTrash.StagedName(longName),
                 })
        {
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(temporary)), 1, 255);
            Assert.Equal(_root, Path.GetDirectoryName(temporary));
        }

        Assert.StartsWith(".", Path.GetFileName(UpgradeTrash.StagedName(longName)));
        Assert.EndsWith(".maki-replace", UpgradeTrash.StagedName(longName));
        Assert.Equal(Path.Combine(_root, ".1.cbz.maki-replace"), UpgradeTrash.StagedName(Path.Combine(_root, "1.cbz")));
    }
}
