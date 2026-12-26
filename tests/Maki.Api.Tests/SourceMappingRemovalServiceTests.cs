using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class SourceMappingRemovalServiceTests : IDisposable
{
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();

    public void Dispose() => _db.Dispose();

    private SourceMappingRemovalService BuildService(
        SourceAvailability? availability = null,
        DownloadQueueService? queue = null,
        DownloadBatchNotifier? batches = null,
        MakiDbContext? context = null,
        RecycleBinMover? mover = null)
    {
        context ??= _db.NewContext();
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        return new(
            context,
            availability ?? Sources.AllEnabled,
            queue ?? new DownloadQueueService(null!, TimeProvider.System, null!,
                NullLogger<DownloadQueueService>.Instance),
            batches!,
            archives,
            new ChapterFileDeletion(context, archives, TimeProvider.System, TestRecycleBin.For(context, mover: mover), NullLogger<ChapterFileDeletion>.Instance),
            NullLogger<SourceMappingRemovalService>.Instance);
    }

    private static SourceMapping Mapping(string name, bool enabled = true) => new()
    {
        SourceName = name,
        SourceSeriesId = $"{name}-series",
        Url = $"https://{name}.test/series",
        Enabled = enabled
    };

    /// <summary>Removes the mapping and checks that the preview taken just before named the same numbers.</summary>
    private async Task<SourceMappingRemovalResult?> RemoveAsPreviewedAsync(int mappingId, bool deleteFiles)
    {
        var context = _db.NewContext();
        var preview = await BuildService(context: context).PreviewAsync(mappingId);
        Assert.Empty(context.ChangeTracker.Entries());

        var result = await BuildService().RemoveAsync(mappingId, deleteFiles);

        Assert.Equal(
            (result?.RemovedChapters, result?.RetainedChapters, result?.DetachedFiles),
            (preview?.RemovedChapters, preview?.RetainedChapters, preview?.DetachedFiles));
        return result;
    }

    [Fact]
    public async Task Removal_records_the_entry_so_matching_never_links_it_again()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
        }

        await BuildService().RemoveAsync(wrongId, deleteFiles: false);

        using var check = _db.NewContext();
        var rejection = Assert.Single(check.SourceMappingRejections);
        Assert.Equal((seriesId, "wrong", "wrong-series"), (rejection.SeriesId, rejection.SourceName, rejection.SourceSeriesId));
    }

    [Fact]
    public async Task Partial_cleanup_requires_snapshots_for_remaining_live_mappings()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SourceName == "wrong").Id;
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en" });
            db.SaveChanges();
        }

        var error = await Assert.ThrowsAsync<MissingChapterSnapshotsException>(
            () => BuildService().RemoveAsync(wrongId, deleteFiles: false));

        Assert.Equal("good", Assert.Single(error.Mappings).SourceName);
        var previewError = await Assert.ThrowsAsync<MissingChapterSnapshotsException>(
            () => BuildService().PreviewAsync(wrongId));
        Assert.Equal(error.Mappings, previewError.Mappings);
        using var check = _db.NewContext();
        Assert.Equal(2, check.SourceMappings.Count(m => m.SeriesId == seriesId));
        Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId));
    }

    [Fact]
    public async Task Removal_waits_for_the_series_lock()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
        }

        Task<SourceMappingRemovalResult?> removal;
        using (await SeriesLocks.SeriesAsync(seriesId, CancellationToken.None))
        {
            removal = BuildService().RemoveAsync(wrongId, deleteFiles: false);
            await Wait.UntilAsync(() => removal.IsCompleted || SeriesLocks.SeriesUsers(seriesId) >= 2,
                "the removal never asked for the series lock");
            Assert.False(removal.IsCompleted);
            using var check = _db.NewContext();
            Assert.Single(check.SourceMappings.Where(m => m.Id == wrongId));
        }

        Assert.NotNull(await removal);
        using var after = _db.NewContext();
        Assert.Empty(after.SourceMappings.Where(m => m.Id == wrongId));
    }

    [Fact]
    public async Task Removing_the_last_source_needs_no_snapshot_and_keeps_files_unlinked()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single().Id;
            var file = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = "Test Series/wrong.cbz",
                SourceName = "wrong",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter
            {
                SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id
            };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(Link(chapter.Id, wrongId, "wrong-1"));
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.Equal(1, result.RemovedChapters);
        Assert.Equal(1, result.DetachedFiles);
        using var check = _db.NewContext();
        Assert.Empty(check.SourceMappings.Where(m => m.SeriesId == seriesId));
        Assert.Empty(check.Chapters.Where(c => c.SeriesId == seriesId));
        Assert.Single(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
    }

    [Fact]
    public async Task Shared_chapter_survives_with_good_metadata_and_wrong_file_detached()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        int goodId;
        int sharedId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            var wrong = mappings.Single(m => m.SourceName == "wrong");
            var good = mappings.Single(m => m.SourceName == "good");
            wrongId = wrong.Id;
            goodId = good.Id;
            wrong.ChapterSnapshotAt = DateTime.UtcNow;
            good.ChapterSnapshotAt = DateTime.UtcNow;

            var sharedFile = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = "Test Series/shared.cbz",
                SourceName = "wrong",
                DateAdded = DateTime.UtcNow
            };
            var staleFile = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = "Test Series/stale.cbz",
                SourceName = "wrong",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.AddRange(sharedFile, staleFile);
            db.SaveChanges();

            var shared = new Chapter
            {
                SeriesId = seriesId, Number = 1, NumberRaw = "wrong-1", Volume = 9,
                Title = "Wrong title", Language = "en", ChapterFileId = sharedFile.Id
            };
            var stale = new Chapter
            {
                SeriesId = seriesId, Number = 50, Title = "Other show", Language = "en",
                ChapterFileId = staleFile.Id
            };
            db.Chapters.AddRange(shared, stale);
            db.SaveChanges();
            sharedId = shared.Id;

            db.ChapterSourceLinks.AddRange(
                Link(shared.Id, wrongId, "wrong-shared", "Wrong title", 9, "wrong-1"),
                Link(shared.Id, goodId, "good-shared", "Correct title", 1, "1"),
                Link(stale.Id, wrongId, "wrong-stale", "Other show", null, "50"));
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.Equal(1, result.RemovedChapters);
        Assert.Equal(1, result.RetainedChapters);
        Assert.Equal(2, result.DetachedFiles);
        using var check = _db.NewContext();
        var chapter = Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId));
        Assert.Equal(sharedId, chapter.Id);
        Assert.Equal("Correct title", chapter.Title);
        Assert.Equal("1", chapter.NumberRaw);
        Assert.Equal(1, chapter.Volume);
        Assert.Null(chapter.ChapterFileId);
        Assert.Equal(2, check.ChapterFiles.Count(f => f.SeriesId == seriesId));
    }

    [Fact]
    public async Task Active_work_using_removed_mapping_is_cancelled_without_requeue()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        int queueItemId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            var wrong = mappings.Single(m => m.SourceName == "wrong");
            var good = mappings.Single(m => m.SourceName == "good");
            wrongId = wrong.Id;
            good.ChapterSnapshotAt = DateTime.UtcNow;
            var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en" };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(Link(chapter.Id, good.Id, "good-1"));
            var item = new DownloadQueueItem
            {
                SeriesId = seriesId,
                ChapterId = chapter.Id,
                SourceMappingId = wrongId,
                Status = QueueStatus.Queued,
                QueuedAt = DateTime.UtcNow
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            queueItemId = item.Id;
        }

        var queue = new DownloadQueueService(null!, TimeProvider.System, null!,
            NullLogger<DownloadQueueService>.Instance);
        var cancellation = queue.WorkCancellationToken(queueItemId);
        using var batches = new DownloadBatchNotifier(
            null!, null!, new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);

        var result = await BuildService(queue: queue, batches: batches)
            .RemoveAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.True(cancellation.IsCancellationRequested);
        using var check = _db.NewContext();
        Assert.Empty(check.DownloadQueue.Where(q => q.Id == queueItemId));
        Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId));
    }

    [Fact]
    public async Task A_row_a_worker_claimed_during_the_sweep_is_cancelled_instead_of_deleted()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        int queueItemId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
            var good = mappings.Single(m => m.SourceName == "good");
            good.ChapterSnapshotAt = DateTime.UtcNow;
            var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en" };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(Link(chapter.Id, good.Id, "good-1"));
            var item = new DownloadQueueItem
            {
                SeriesId = seriesId, ChapterId = chapter.Id, SourceMappingId = wrongId, Status = QueueStatus.Queued,
                QueuedAt = DateTime.UtcNow
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            queueItemId = item.Id;
        }

        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        using var batches = new DownloadBatchNotifier(
            null!, null!, new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);
        var claim = BeforeQueueCommand.ClaimBeforeDelete(queueItemId);
        using var context = new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(claim).Options);

        var result = await BuildService(queue: queue, batches: batches, context: context)
            .RemoveAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.True(claim.Fired);
        using var check = _db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == queueItemId);
        Assert.Equal(QueueStatus.Cancelled, row.Status);
        Assert.Null(row.SourceMappingId);
        Assert.Empty(check.SourceMappings.Where(m => m.Id == wrongId));
    }

    [Fact]
    public async Task A_worker_on_its_own_connection_cannot_claim_a_row_between_the_sweep_and_the_commit()
    {
        using var fileDb = new TestDb(Path.Combine(Path.GetTempPath(), $"maki-mapping-{Guid.NewGuid():N}.db"));
        var seriesId = fileDb.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        int queueItemId;
        using (var db = fileDb.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
            mappings.Single(m => m.SourceName == "good").ChapterSnapshotAt = DateTime.UtcNow;
            var item = new DownloadQueueItem
            {
                SeriesId = seriesId, SourceMappingId = wrongId, Status = QueueStatus.Queued, QueuedAt = DateTime.UtcNow
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            queueItemId = item.Id;
        }

        // ClaimNextAsync's write, from a worker's own connection, just before the sweep deletes the row.
        var claim = $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.FetchingPages} " +
                    $"WHERE \"Id\" = {queueItemId} AND \"Status\" = {(int)QueueStatus.Queued}";
        int? claimError = null;
        var worker = new BeforeQueueCommand(
            text => text.TrimStart().StartsWith("DELETE FROM \"DownloadQueue\"", StringComparison.Ordinal),
            "SELECT 1",
            () =>
            {
                using var other = fileDb.OpenOtherConnection();
                using var command = other.CreateCommand();
                command.CommandText = claim;
                command.CommandTimeout = 1;
                try
                {
                    command.ExecuteNonQuery();
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    claimError = ex.SqliteErrorCode;
                }
            });
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        using var batches = new DownloadBatchNotifier(
            null!, null!, new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);
        using var context = new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(fileDb.Options).AddInterceptors(worker).Options);

        Assert.NotNull(await BuildService(queue: queue, batches: batches, context: context).RemoveAsync(wrongId, deleteFiles: false));

        Assert.True(worker.Fired);
        Assert.Equal(5, claimError); // SQLITE_BUSY: the sweep holds the write lock.
        using (var other = fileDb.OpenOtherConnection())
        using (var command = other.CreateCommand())
        {
            // After the commit the claim finds nothing to take.
            command.CommandText = claim;
            Assert.Equal(0, command.ExecuteNonQuery());
        }

        using var check = fileDb.NewContext();
        Assert.Empty(check.DownloadQueue.Where(q => q.Id == queueItemId));
    }

    [Fact]
    public async Task Optional_file_deletion_removes_disk_file_and_record()
    {
        var root = Path.Combine(Path.GetTempPath(), $"maki-source-remove-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "Test Series"));
        var relativePath = Path.Combine("Test Series", "wrong.cbz");
        var absolutePath = Path.Combine(root, relativePath);
        await File.WriteAllBytesAsync(absolutePath, [1, 2, 3]);

        try
        {
            var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
            int wrongId;
            using (var db = _db.NewContext())
            {
                var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId);
                series.RootFolder!.Path = root;
                wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
                var file = new ChapterFile
                {
                    SeriesId = seriesId,
                    RelativePath = relativePath,
                    SourceName = "wrong",
                    DateAdded = DateTime.UtcNow
                };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                db.Chapters.Add(new Chapter
                {
                    SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id
                });
                db.SaveChanges();
            }

            var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: true);

            Assert.NotNull(result);
            Assert.Equal(1, result.DeletedFiles);
            Assert.Equal(0, result.FailedFileDeletions);
            Assert.Empty(result.FailedFileDeletionPaths);
            Assert.False(File.Exists(absolutePath));
            using var check = _db.NewContext();
            Assert.Empty(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task File_another_series_records_keeps_its_disk_copy()
    {
        var root = Path.Combine(Path.GetTempPath(), $"maki-source-remove-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "Test Series"));
        var relativePath = Path.Combine("Test Series", "shared.cbz");
        var absolutePath = Path.Combine(root, relativePath);
        await File.WriteAllBytesAsync(absolutePath, [1, 2, 3]);

        try
        {
            var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
            var otherId = _db.SeedSeries(title: "Other Series");
            int wrongId;
            using (var db = _db.NewContext())
            {
                foreach (var series in db.Series.Include(s => s.RootFolder).Where(s => s.Id == seriesId || s.Id == otherId))
                {
                    series.RootFolder!.Path = root;
                }

                wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
                var file = new ChapterFile
                {
                    SeriesId = seriesId, RelativePath = relativePath, SourceName = "wrong", DateAdded = DateTime.UtcNow
                };
                db.ChapterFiles.AddRange(file, new ChapterFile
                {
                    SeriesId = otherId, RelativePath = relativePath, SourceName = "manual", DateAdded = DateTime.UtcNow
                });
                db.SaveChanges();
                db.Chapters.Add(new Chapter
                {
                    SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id
                });
                db.SaveChanges();
            }

            var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: true);

            Assert.NotNull(result);
            Assert.Equal(0, result.DeletedFiles);
            Assert.Equal(0, result.FailedFileDeletions);
            Assert.True(File.Exists(absolutePath));
            using var check = _db.NewContext();
            Assert.Empty(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
            Assert.Single(check.ChapterFiles.Where(f => f.SeriesId == otherId));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task File_shared_with_a_retained_chapter_is_not_detached_or_deleted()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            var wrong = mappings.Single(m => m.SourceName == "wrong");
            var good = mappings.Single(m => m.SourceName == "good");
            wrongId = wrong.Id;
            good.ChapterSnapshotAt = DateTime.UtcNow;
            var file = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = "Test Series/volume.cbz",
                SourceName = "good",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var retained = new Chapter
            {
                SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id
            };
            var removed = new Chapter
            {
                SeriesId = seriesId, Number = 50, Language = "en", ChapterFileId = file.Id
            };
            db.Chapters.AddRange(retained, removed);
            db.SaveChanges();
            db.ChapterSourceLinks.AddRange(
                Link(retained.Id, good.Id, "good-1"),
                Link(removed.Id, wrong.Id, "wrong-50"));
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: true);

        Assert.NotNull(result);
        Assert.Equal(0, result.DetachedFiles);
        Assert.Equal(0, result.DeletedFiles);
        using var check = _db.NewContext();
        var chapter = Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId));
        Assert.NotNull(chapter.ChapterFileId);
        Assert.Single(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
    }

    [Fact]
    public async Task Unsafe_file_path_is_left_as_an_unlinked_record()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var file = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = "../outside.cbz",
                SourceName = "wrong",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter
            {
                SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id
            };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(Link(chapter.Id, wrongId, "wrong-1"));
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: true);

        Assert.NotNull(result);
        Assert.Equal(1, result.FailedFileDeletions);
        Assert.Equal("../outside.cbz", Assert.Single(result.FailedFileDeletionPaths));
        using var check = _db.NewContext();
        Assert.Single(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
        Assert.Empty(check.Chapters.Where(c => c.SeriesId == seriesId));
    }

    private sealed class ScriptedMover(Func<string, MoveOutcome?> script) : RecycleBinMover
    {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback) =>
            script(source) ?? base.Move(source, target, allowLinkFallback);
    }

    private sealed class Library : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"maki-source-remove-{Guid.NewGuid():N}");

        public string Write(string relativePath)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static readonly string SharedPath = Path.Combine("Test Series", "Test Series Ch.1.cbz");
    private static readonly string OnlyWrongPath = Path.Combine("Test Series", "Test Series Ch.50.cbz");

    /// <summary>Chapter 1 is on both sources, 50 only on "wrong", and "wrong" delivered the file of each.</summary>
    private (int SeriesId, int WrongId, int SharedChapterId) SeedTwoWrongFiles(string root)
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        using var db = _db.NewContext();
        db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId).RootFolder!.Path = root;
        var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
        foreach (var m in mappings)
        {
            m.ChapterSnapshotAt = DateTime.UtcNow;
        }

        ChapterFile Wrong(string path) => new()
        {
            SeriesId = seriesId, RelativePath = path, SourceName = "wrong", PageCount = 20, DateAdded = DateTime.UtcNow
        };
        var sharedFile = Wrong(SharedPath);
        var onlyWrongFile = Wrong(OnlyWrongPath);
        db.ChapterFiles.AddRange(sharedFile, onlyWrongFile);
        db.SaveChanges();
        var shared = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = sharedFile.Id };
        var onlyWrong = new Chapter { SeriesId = seriesId, Number = 50, Language = "en", ChapterFileId = onlyWrongFile.Id };
        db.Chapters.AddRange(shared, onlyWrong);
        db.SaveChanges();
        var wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
        db.ChapterSourceLinks.AddRange(
            Link(shared.Id, wrongId, "w-1"), Link(shared.Id, mappings.Single(m => m.SourceName == "good").Id, "g-1"),
            Link(onlyWrong.Id, wrongId, "w-50"));
        db.SaveChanges();
        return (seriesId, wrongId, shared.Id);
    }

    [Fact]
    public async Task Deleted_files_go_to_the_bin_and_a_restore_leaves_them_unlinked()
    {
        using var library = new Library();
        var shared = library.Write(SharedPath);
        var onlyWrong = library.Write(OnlyWrongPath);
        var (seriesId, wrongId, sharedChapterId) = SeedTwoWrongFiles(library.Root);

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: true);

        Assert.Equal((2, 0), (result!.DeletedFiles, result.FailedFileDeletions));
        Assert.False(File.Exists(shared));
        Assert.False(File.Exists(onlyWrong));
        List<RecycleBinEntry> entries;
        using (var db = _db.NewContext())
        {
            Assert.Empty(db.ChapterFiles.Where(f => f.SeriesId == seriesId));
            entries = db.RecycleBin.OrderBy(e => e.Id).ToList();
        }

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(RecycleReason.SourceRemoval, e.Reason));
        Assert.All(entries, e => Assert.True(File.Exists(Path.Combine(library.Root, e.BinPath))));
        Assert.Equal([1m, 50m], entries.Select(e => Assert.Single(RecycleBinService.Chapters(e)).Number!.Value).Order());

        foreach (var entry in entries)
        {
            using var db = _db.NewContext();
            var restored = await TestRecycleBin.For(db).RestoreAsync(entry.Id, CancellationToken.None);
            Assert.Equal((RecycleBinService.RestoreStatus.Unlinked, 0, true), (restored.Status, restored.ChaptersLinked, restored.InSeries));
        }

        Assert.True(File.Exists(shared));
        Assert.True(File.Exists(onlyWrong));
        using var check = _db.NewContext();
        // Chapter 1 is still listed by "good" and has no file, and must not get the wrong one back.
        var kept = Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId));
        Assert.Equal((sharedChapterId, null), (kept.Id, kept.ChapterFileId));
        var files = check.ChapterFiles.Where(f => f.SeriesId == seriesId).ToList();
        Assert.Equal(new[] { SharedPath, OnlyWrongPath }.Order(), files.Select(f => f.RelativePath).Order());
        Assert.All(files, f => Assert.Equal(("wrong", 20), (f.SourceName, f.PageCount)));
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task A_bin_that_cannot_take_the_files_refuses_the_removal_and_permanent_deletes_them()
    {
        using var library = new Library();
        var shared = library.Write(SharedPath);
        var onlyWrong = library.Write(OnlyWrongPath);
        var (seriesId, wrongId, _) = SeedTwoWrongFiles(library.Root);
        var crossVolume = new ScriptedMover(_ => new MoveOutcome(MoveResult.CrossVolume));

        var refused = await Assert.ThrowsAsync<RecycleBinRefusedException>(
            () => BuildService(mover: crossVolume).RemoveAsync(wrongId, deleteFiles: true));

        Assert.Equal("error.recycleBin.crossVolume", refused.Key);
        using (var db = _db.NewContext())
        {
            Assert.Equal(2, db.SourceMappings.Count(m => m.SeriesId == seriesId));
            Assert.Equal(2, db.Chapters.Count(c => c.SeriesId == seriesId && c.ChapterFileId != null));
            Assert.Empty(db.RecycleBin);
            Assert.Empty(db.SourceMappingRejections);
        }

        var result = await BuildService(mover: crossVolume).RemoveAsync(wrongId, deleteFiles: true, permanent: true);

        Assert.Equal((2, 0), (result!.DeletedFiles, result.FailedFileDeletions));
        Assert.False(File.Exists(shared));
        Assert.False(File.Exists(onlyWrong));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        Assert.Empty(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
    }

    [Fact]
    public async Task A_bin_that_keeps_nothing_still_takes_the_files_until_the_next_purge()
    {
        using var library = new Library();
        library.Write(SharedPath);
        library.Write(OnlyWrongPath);
        var (_, wrongId, _) = SeedTwoWrongFiles(library.Root);
        var settings = new FakeAppSettings();
        await settings.SetAsync(Maki.Core.Configuration.SettingKeys.RecycleBinRetentionDays, "0");

        using var context = _db.NewContext();
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var service = new SourceMappingRemovalService(
            context, Sources.AllEnabled,
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), null!, archives,
            new ChapterFileDeletion(context, archives, TimeProvider.System, TestRecycleBin.For(context, settings), NullLogger<ChapterFileDeletion>.Instance),
            NullLogger<SourceMappingRemovalService>.Instance);

        Assert.Equal(2, (await service.RemoveAsync(wrongId, deleteFiles: true))!.DeletedFiles);

        using var check = _db.NewContext();
        Assert.All(check.RecycleBin.ToList(), e => Assert.True(File.Exists(Path.Combine(library.Root, e.BinPath))));
        Assert.Equal(2, check.RecycleBin.Count());
    }

    [Fact]
    public async Task A_file_that_will_not_move_stays_on_disk_with_its_record_and_no_chapter()
    {
        using var library = new Library();
        var shared = library.Write(SharedPath);
        var onlyWrong = library.Write(OnlyWrongPath);
        var (seriesId, wrongId, _) = SeedTwoWrongFiles(library.Root);
        var locked = new ScriptedMover(source => source == shared
            ? new MoveOutcome(MoveResult.Failed, new IOException("locked"))
            : null);

        var result = await BuildService(mover: locked).RemoveAsync(wrongId, deleteFiles: true);

        Assert.Equal((1, 1), (result!.DeletedFiles, result.FailedFileDeletions));
        Assert.Equal(SharedPath, Assert.Single(result.FailedFileDeletionPaths));
        Assert.True(File.Exists(shared));
        Assert.False(File.Exists(onlyWrong));
        using var check = _db.NewContext();
        Assert.Equal(SharedPath, Assert.Single(check.ChapterFiles.Where(f => f.SeriesId == seriesId)).RelativePath);
        Assert.Null(Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId)).ChapterFileId);
        Assert.Equal(OnlyWrongPath, Assert.Single(check.RecycleBin).RelativePath);
    }

    [Fact]
    public async Task A_missing_file_goes_with_its_record_unless_its_folder_is_missing_too()
    {
        using var library = new Library();
        library.Write(Path.Combine("Another Series", "other.cbz"));
        var (seriesId, wrongId, _) = SeedTwoWrongFiles(library.Root);

        var result = await BuildService().RemoveAsync(wrongId, deleteFiles: true);

        Assert.Equal((0, 2), (result!.DeletedFiles, result.FailedFileDeletions));
        using (var db = _db.NewContext())
        {
            Assert.Equal(2, db.ChapterFiles.Count(f => f.SeriesId == seriesId));
            Assert.Empty(db.RecycleBin);
            db.ChapterFiles.RemoveRange(db.ChapterFiles);
            db.SaveChanges();
        }

        Directory.CreateDirectory(Path.Combine(library.Root, "Test Series"));
        var (otherId, otherWrongId, _) = SeedTwoWrongFiles(library.Root);

        result = await BuildService().RemoveAsync(otherWrongId, deleteFiles: true);

        Assert.Equal((2, 0), (result!.DeletedFiles, result.FailedFileDeletions));
        using var check = _db.NewContext();
        Assert.Empty(check.ChapterFiles.Where(f => f.SeriesId == otherId));
    }

    private static ChapterSourceLink Link(
        int chapterId,
        int mappingId,
        string sourceChapterId,
        string? title = null,
        int? volume = null,
        string? numberRaw = null) =>
        new()
        {
            ChapterId = chapterId,
            SourceMappingId = mappingId,
            SourceChapterId = sourceChapterId,
            Title = title,
            Volume = volume,
            NumberRaw = numberRaw
        };

    [Fact]
    public async Task A_chapter_its_source_delisted_keeps_its_file_and_its_reads()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        var reader = _db.SeedUser("reader", Maki.Core.Security.MakiPermission.None);
        int wrongId;
        int delistedId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
            var goodId = mappings.Single(m => m.SourceName == "good").Id;
            foreach (var m in mappings)
            {
                m.ChapterSnapshotAt = DateTime.UtcNow;
            }

            var file = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = "Test Series/delisted.cbz", SourceName = "good",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var delisted = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id };
            var listed = new Chapter { SeriesId = seriesId, Number = 2, Language = "en" };
            var wrongOnly = new Chapter { SeriesId = seriesId, Number = 3, Language = "en" };
            db.Chapters.AddRange(delisted, listed, wrongOnly);
            db.SaveChanges();
            delistedId = delisted.Id;
            db.ChapterSourceLinks.AddRange(
                Link(listed.Id, goodId, "good-2"),
                Link(wrongOnly.Id, wrongId, "wrong-3"));
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = reader, SeriesId = seriesId, ChapterId = delisted.Id, PageIndex = 3, PageCount = 10,
            });
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: true);

        Assert.NotNull(result);
        Assert.Equal(1, result.RemovedChapters);
        Assert.Equal(2, result.RetainedChapters);
        using var check = _db.NewContext();
        Assert.Equal([1m, 2m], check.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Number)
            .Select(c => c.Number!.Value).ToList());
        Assert.NotNull(check.Chapters.Single(c => c.Id == delistedId).ChapterFileId);
        Assert.Single(check.ChapterProgress.IgnoreQueryFilters().Where(p => p.ChapterId == delistedId));
        Assert.Single(check.ChapterFiles.Where(f => f.SeriesId == seriesId));
    }

    [Fact]
    public async Task Removing_the_last_source_keeps_a_delisted_chapter_with_reads_and_drops_an_empty_one()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        var reader = _db.SeedUser("reader", Maki.Core.Security.MakiPermission.None);
        int wrongId;
        int readId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var read = new Chapter { SeriesId = seriesId, Number = 1, Language = "en" };
            var empty = new Chapter { SeriesId = seriesId, Number = 2, Language = "en" };
            db.Chapters.AddRange(read, empty);
            db.SaveChanges();
            readId = read.Id;
            db.ReaderBookmarks.Add(new ReaderBookmark
            {
                UserId = reader, SeriesId = seriesId, ChapterId = read.Id, PageIndex = 1, CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.Equal(1, result.RemovedChapters);
        using var check = _db.NewContext();
        Assert.Equal(readId, Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId)).Id);
        Assert.Single(check.ReaderBookmarks.IgnoreQueryFilters().Where(b => b.ChapterId == readId));
    }

    [Fact]
    public async Task A_delisted_chapter_whose_only_claim_is_a_note_is_kept()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        var reader = _db.SeedUser("reader", Maki.Core.Security.MakiPermission.None);
        int wrongId;
        int notedId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var noted = new Chapter { SeriesId = seriesId, Number = 1, Language = "en" };
            db.Chapters.AddRange(noted, new Chapter { SeriesId = seriesId, Number = 2, Language = "en" });
            db.SaveChanges();
            notedId = noted.Id;
            db.ChapterNotes.Add(new ChapterNote
            {
                AuthorId = reader, SeriesId = seriesId, ChapterId = noted.Id, Body = "theory", CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.Equal(1, result!.RemovedChapters);
        using var check = _db.NewContext();
        Assert.Equal(notedId, Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId)).Id);
        Assert.Single(check.ChapterNotes.Where(n => n.ChapterId == notedId));
    }

    [Fact]
    public async Task A_linkless_chapter_whose_only_claim_is_a_file_from_the_removed_source_goes_with_it()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var file = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = "Test Series/wrong.cbz", SourceName = "wrong",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id });
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.Equal(1, result.RemovedChapters);
        Assert.Equal(1, result.DetachedFiles);
        using var check = _db.NewContext();
        Assert.Empty(check.Chapters.Where(c => c.SeriesId == seriesId));
    }

    [Fact]
    public async Task A_chapter_only_a_disabled_mapping_lists_survives_when_it_has_a_file_or_reads()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("disabled", enabled: false)]);
        var reader = _db.SeedUser("reader", Maki.Core.Security.MakiPermission.None);
        int wrongId;
        int fileChapterId;
        int readChapterId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
            var disabled = mappings.Single(m => m.SourceName == "disabled");
            disabled.ChapterSnapshotAt = DateTime.UtcNow;
            var file = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = "Test Series/kept.cbz", SourceName = "disabled",
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var withFile = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id };
            var withReads = new Chapter { SeriesId = seriesId, Number = 2, Language = "en" };
            var bare = new Chapter { SeriesId = seriesId, Number = 3, Language = "en" };
            db.Chapters.AddRange(withFile, withReads, bare);
            db.SaveChanges();
            fileChapterId = withFile.Id;
            readChapterId = withReads.Id;
            db.ChapterSourceLinks.AddRange(
                Link(withFile.Id, disabled.Id, "d-1"), Link(withReads.Id, disabled.Id, "d-2"),
                Link(bare.Id, disabled.Id, "d-3"));
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = reader, SeriesId = seriesId, ChapterId = withReads.Id, PageIndex = 2, PageCount = 10,
            });
            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.NotNull(result);
        Assert.Equal(1, result.RemovedChapters);
        using var check = _db.NewContext();
        Assert.Equal(
            new[] { fileChapterId, readChapterId }.Order(),
            check.Chapters.Where(c => c.SeriesId == seriesId).Select(c => c.Id).AsEnumerable().Order());
        Assert.Single(check.ChapterProgress.IgnoreQueryFilters().Where(p => p.ChapterId == readChapterId));
    }

    [Fact]
    public async Task Preview_counts_the_callers_own_progress_and_the_notes_they_can_see()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        var caller = _db.SeedUser("caller");
        var other = _db.SeedUser("other");
        int wrongId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
            var goodId = mappings.Single(m => m.SourceName == "good").Id;
            foreach (var m in mappings)
            {
                m.ChapterSnapshotAt = DateTime.UtcNow;
            }

            var chapters = Enumerable.Range(1, 7)
                .Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).ToList();
            db.Chapters.AddRange(chapters);
            db.SaveChanges();
            db.ChapterSourceLinks.AddRange(chapters.Select(c => Link(c.Id, wrongId, $"w-{c.Number}")));
            // Chapter 1 stays, so what the caller has on it is not lost.
            db.ChapterSourceLinks.Add(Link(chapters[0].Id, goodId, "g-1"));

            ChapterProgress Progress(int user, int index, int page, bool completed = false, DateTime? unreadAt = null) => new()
            {
                UserId = user, SeriesId = seriesId, ChapterId = chapters[index].Id, PageIndex = page, PageCount = 10,
                Completed = completed, UnreadAt = unreadAt,
            };
            ReaderBookmark Bookmark(int user, int index, int page) => new()
            {
                UserId = user, SeriesId = seriesId, ChapterId = chapters[index].Id, PageIndex = page,
                CreatedAt = DateTime.UtcNow,
            };
            ChapterNote Note(int author, int index, NoteVisibility visibility) => new()
            {
                AuthorId = author, SeriesId = seriesId, ChapterId = chapters[index].Id, Body = "theory",
                Visibility = visibility, CreatedAt = DateTime.UtcNow,
            };
            db.ChapterProgress.AddRange(
                Progress(caller, 0, 9, completed: true),
                Progress(caller, 1, 9, completed: true),
                Progress(caller, 2, 4),
                Progress(caller, 3, 0, unreadAt: DateTime.UtcNow),
                Progress(other, 5, 9, completed: true));
            db.ReaderBookmarks.AddRange(
                Bookmark(caller, 2, 1), Bookmark(caller, 4, 1), Bookmark(caller, 4, 2), Bookmark(other, 6, 1));
            db.ChapterNotes.AddRange(
                Note(caller, 0, NoteVisibility.Private),
                Note(caller, 1, NoteVisibility.Private),
                Note(other, 1, NoteVisibility.Shared),
                Note(other, 1, NoteVisibility.Private));
            db.SaveChanges();
        }

        var preview = await BuildService(context: _db.NewContext(caller)).PreviewAsync(wrongId);

        // Chapters 2 (read), 3 (started, with a bookmark) and 5 (two bookmarks).
        Assert.Equal(new SourceMappingRemovalPreview(
            RemovedChapters: 6, RemovedWithProgress: 3, RetainedChapters: 1, DetachedFiles: 0), preview);

        await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);
        using var check = _db.NewContext(caller);
        Assert.Single(check.ChapterProgress.Where(p => p.SeriesId == seriesId));
        Assert.Empty(check.ReaderBookmarks.Where(b => b.SeriesId == seriesId));
        Assert.Single(check.ChapterNotes.Where(n => n.SeriesId == seriesId));
    }

    [Fact]
    public async Task A_chapter_folded_from_the_removed_sources_parts_goes_as_one()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("wrong"), Mapping("good")]);
        int wrongId;
        using (var db = _db.NewContext())
        {
            var mappings = db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
            wrongId = mappings.Single(m => m.SourceName == "wrong").Id;
            var goodId = mappings.Single(m => m.SourceName == "good").Id;
            foreach (var m in mappings)
            {
                m.ChapterSnapshotAt = DateTime.UtcNow;
            }

            var folded = new Chapter { SeriesId = seriesId, Number = 10, Language = "en" };
            var shared = new Chapter { SeriesId = seriesId, Number = 11, Language = "en" };
            db.Chapters.AddRange(folded, shared);
            db.SaveChanges();
            db.ChapterSourceLinks.AddRange(
                Link(folded.Id, wrongId, "w-10.1"), Link(shared.Id, wrongId, "w-11"), Link(shared.Id, goodId, "g-11"));
            foreach (var (mappingId, floor) in new[] { (wrongId, 10m), (goodId, 11m) })
            {
                db.ChapterFolds.Add(new ChapterFold
                {
                    SeriesId = seriesId, SourceMappingId = mappingId, Floor = floor, FoldedAt = DateTime.UtcNow,
                    PartsJson = ChapterFoldPart.Format(
                        [new($"{floor}.1", floor + 0.1m, null, 10), new($"{floor}.2", floor + 0.2m, null, 10)]),
                });
            }

            db.SaveChanges();
        }

        var result = await RemoveAsPreviewedAsync(wrongId, deleteFiles: false);

        Assert.Equal((1, 1), (result!.RemovedChapters, result.RetainedChapters));
        using var check = _db.NewContext();
        Assert.Equal(11m, Assert.Single(check.Chapters.Where(c => c.SeriesId == seriesId)).Number);
    }

    [Fact]
    public async Task Preview_waits_for_the_series_lock_and_lets_go_of_it()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("wrong"));
        int wrongId;
        using (var db = _db.NewContext())
        {
            wrongId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
        }

        Task<SourceMappingRemovalPreview?> preview;
        using (await SeriesLocks.SeriesAsync(seriesId, CancellationToken.None))
        {
            preview = BuildService().PreviewAsync(wrongId);
            await Wait.UntilAsync(() => preview.IsCompleted || SeriesLocks.SeriesUsers(seriesId) >= 2,
                "the preview never asked for the series lock");
            Assert.False(preview.IsCompleted);
        }

        Assert.NotNull(await preview);
        Assert.Equal(0, SeriesLocks.SeriesUsers(seriesId));
    }

    [Fact]
    public async Task Preview_of_a_mapping_that_is_gone_is_null()
    {
        Assert.Null(await BuildService().PreviewAsync(12345));
    }
}
