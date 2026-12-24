using Maki.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>A save compares the tracked rows with what was loaded once, and what it stamps itself is still written.</summary>
public sealed class SaveDetectsOnceTests : IDisposable
{
    private const int Owner = 1;
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_save_looks_for_changes_once_and_writes_its_own_stamps(bool async)
    {
        var seriesId = _db.SeedSeries();
        int fileId, removedId, readId;
        using (var db = _db.NewContext())
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = "c1.cbz", SourceName = "Test", DateAdded = DateTime.UtcNow };
            var removed = new Chapter { SeriesId = seriesId, Number = 1m, FileRemovedAt = DateTime.UtcNow };
            var read = new Chapter { SeriesId = seriesId, Number = 2m };
            db.AddRange(file, removed, read);
            db.SaveChanges();
            (fileId, removedId, readId) = (file.Id, removed.Id, read.Id);
        }

        using (var db = _db.NewContext(Owner))
        {
            var chapters = await db.Chapters.Where(c => c.SeriesId == seriesId).ToListAsync();
            chapters.Single(c => c.Id == removedId).ChapterFileId = fileId;
            db.ChapterProgress.Add(new ChapterProgress
            {
                SeriesId = seriesId, ChapterId = readId, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            var scans = 0;
            db.ChangeTracker.DetectingAllChanges += (_, _) => scans++;

            _ = async ? await db.SaveChangesAsync() : db.SaveChanges();

            Assert.Equal(1, scans);
            Assert.True(db.ChangeTracker.AutoDetectChangesEnabled);
        }

        using (var db = _db.NewContext(Owner))
        {
            var linked = await db.Chapters.SingleAsync(c => c.Id == removedId);
            Assert.Equal(fileId, linked.ChapterFileId);
            Assert.Null(linked.FileRemovedAt);
            var progress = await db.ChapterProgress.SingleAsync();
            Assert.Equal(Owner, progress.UserId);
            Assert.NotNull(progress.CompletedAt);

            progress.Completed = false;
            await db.SaveChangesAsync();
        }

        using var after = _db.NewContext(Owner);
        Assert.Null((await after.ChapterProgress.SingleAsync()).CompletedAt);
    }

    [Fact]
    public async Task A_save_that_fails_leaves_change_detection_on()
    {
        using var db = _db.NewContext();
        db.Chapters.Add(new Chapter { SeriesId = 987654, Number = 1m });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.True(db.ChangeTracker.AutoDetectChangesEnabled);
    }
}
