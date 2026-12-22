using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Data.Identity;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Tests;

/// <summary>
/// Wave 1 signal semantics for <see cref="SeedWeightService"/>: Dropped exclusion and precedence,
/// multi-user shared-library gating, and immediate cache invalidation via SignalRevision.
/// </summary>
public class SeedWeightServiceSignalSemanticsTests : IDisposable
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private SeedWeightService Service(IMemoryCache? cache = null) =>
        new(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, new FakeAppSettings(), cache: cache);

    private int SeedSeries(int mangaBakaId, int? totalChapters = 30) =>
        _db.SeedSeries($"Series {mangaBakaId}", configure: s =>
        {
            s.MangaBakaId = mangaBakaId;
            s.TotalChapters = totalChapters;
        });

    [Fact]
    public async Task Dropped_series_leaves_positive_seeds_without_entering_avoided()
    {
        var active = SeedSeries(101);
        var dropped = SeedSeries(202);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = 1,
                SeriesId = dropped,
                Status = ReadingStatus.Dropped,
                StatusChangedAt = Now,
                UpdatedAt = Now,
            });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.Equal([101L, 202L], snap.Effective.LibraryIds);
        Assert.Equal([101L, 202L], snap.Observed.EligibleIds);
        Assert.Equal([101L], snap.Effective.EligibleIds);
        Assert.DoesNotContain(202L, snap.Effective.Weights.Keys);
        Assert.Empty(snap.Avoided);
        Assert.True(active > 0);
    }

    [Fact]
    public async Task Auto_dropped_series_leaves_positive_seeds_without_entering_avoided()
    {
        var active = SeedSeries(101);
        var autoDropped = SeedSeries(202);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = 1,
                SeriesId = autoDropped,
                Status = ReadingStatus.Dropped,
                StatusAuto = true,
                StatusChangedAt = Now,
                UpdatedAt = Now,
            });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.Equal([101L], snap.Effective.EligibleIds);
        Assert.Empty(snap.Avoided);
        Assert.True(active > 0);
    }

    [Fact]
    public async Task Dropped_series_with_low_rating_or_dislike_enters_avoided()
    {
        var lowRatedDrop = SeedSeries(101);
        var dislikedDrop = SeedSeries(202);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.AddRange(
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = lowRatedDrop,
                    Status = ReadingStatus.Dropped,
                    Rating = 3,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = dislikedDrop,
                    Status = ReadingStatus.Dropped,
                    UpdatedAt = Now,
                });
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1,
                ProviderId = 202,
                Sentiment = RecommendationSentiment.Disliked,
                Revision = 1,
            });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.Empty(snap.Effective.EligibleIds);
        Assert.True(snap.Avoided[101] > 0);
        Assert.Equal(1.0, snap.Avoided[202]);
    }

    [Fact]
    public async Task Dropped_precedence_beats_high_rating_and_prior_like_while_ignore_still_wins_over_avoid()
    {
        var highRatedDrop = SeedSeries(101);
        var likedDrop = SeedSeries(202);
        var ignoredLowDrop = SeedSeries(303);
        var droppedCopy = SeedSeries(404);
        var activeCopy = SeedSeries(404);

        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.AddRange(
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = highRatedDrop,
                    Status = ReadingStatus.Dropped,
                    Rating = 9,
                    AddedToLibraryAtUtc = Now,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = likedDrop,
                    Status = ReadingStatus.Dropped,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = ignoredLowDrop,
                    Status = ReadingStatus.Dropped,
                    Rating = 2,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = droppedCopy,
                    Status = ReadingStatus.Dropped,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = activeCopy,
                    Status = ReadingStatus.Reading,
                    UpdatedAt = Now,
                });
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1,
                ProviderId = 202,
                Sentiment = RecommendationSentiment.Liked,
                Revision = 1,
            });
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride
            {
                UserId = 1,
                ProviderId = 303,
                IgnoreAsSeed = true,
            });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.Equal([404L], snap.Effective.EligibleIds);
        Assert.DoesNotContain(101L, snap.Effective.Weights.Keys);
        Assert.DoesNotContain(202L, snap.Effective.Weights.Keys);
        Assert.Empty(snap.Avoided);
    }

    [Fact]
    public async Task Multi_user_excludes_untouched_series_until_reader_interacts()
    {
        var secondUser = _db.SeedUser("reader2");
        var untouched = SeedSeries(101);
        var addedByMe = SeedSeries(202);
        var ratedByMe = SeedSeries(303);
        var statusSetByMe = SeedSeries(404);
        var completedByMe = SeedSeries(505);
        var likedByMe = SeedSeries(606);

        using (var db = _db.NewContext())
        {
            // User 1 added series 101; reader2 has never touched it.
            db.UserSeriesStates.AddRange(
                new UserSeriesState
                {
                    UserId = 1,
                    SeriesId = untouched,
                    AddedToLibraryAtUtc = Now,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = secondUser,
                    SeriesId = addedByMe,
                    AddedToLibraryAtUtc = Now,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = secondUser,
                    SeriesId = ratedByMe,
                    Rating = 8,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = secondUser,
                    SeriesId = statusSetByMe,
                    Status = ReadingStatus.OnHold,
                    StatusChangedAt = Now,
                    UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = secondUser,
                    SeriesId = completedByMe,
                    Status = ReadingStatus.Completed,
                    StatusChangedAt = Now,
                    UpdatedAt = Now,
                });
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = secondUser,
                ProviderId = 606,
                Sentiment = RecommendationSentiment.Liked,
                Revision = 1,
            });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: secondUser);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(secondUser));

        // All visible server series remain excluded as owned candidates in LibraryIds,
        // while untouched series 101 does not seed reader2's recommendations.
        Assert.Equal([101L, 202L, 303L, 404L, 505L, 606L], snap.Effective.LibraryIds);
        Assert.Equal([202L, 303L, 404L, 505L, 606L], snap.Effective.EligibleIds);
        Assert.True(likedByMe > 0);
    }

    [Fact]
    public async Task Single_user_keeps_untouched_series_as_positive_seeds_even_with_disabled_accounts()
    {
        var disabledId = _db.SeedUser("disabled");
        using (var db = _db.NewContext())
        {
            db.Users.Single(u => u.Id == disabledId).Disabled = true;
            db.SaveChanges();
        }

        SeedSeries(101);
        SeedSeries(202);

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.Equal([101L, 202L], snap.Effective.EligibleIds);
    }

    [Fact]
    public async Task Reading_status_change_immediately_refreshes_cached_seed_snapshot()
    {
        var s1 = SeedSeries(101);
        SeedSeries(202);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = Service(cache);

        using (var readDb = _db.NewContext(userId: 1))
        {
            var before = await svc.SnapshotAsync(readDb, new TestCurrentUser(1));
            Assert.Equal([101L, 202L], before.Effective.EligibleIds);
        }

        using (var writeDb = _db.NewContext(userId: 1))
        {
            var statuses = new ReadingStatusService(writeDb);
            await statuses.SetAsync(1, [s1], ReadingStatus.Dropped, auto: false, CancellationToken.None);
        }

        using (var readDb2 = _db.NewContext(userId: 1))
        {
            var after = await svc.SnapshotAsync(readDb2, new TestCurrentUser(1));
            Assert.Equal([202L], after.Effective.EligibleIds);
        }
    }

    [Fact]
    public async Task Duplicate_catalogue_id_dropped_copy_does_not_mark_untouched_duplicate_eligible_or_leak_weight()
    {
        var secondUser = _db.SeedUser("reader2");
        var droppedCopy = SeedSeries(101);
        var untouchedDuplicate = SeedSeries(101);

        using (var db = _db.NewContext())
        {
            // User 1 read and dropped copy X, and had previously Liked 101; reader2 added copy Y.
            for (var i = 1; i <= 15; i++)
            {
                var file = new ChapterFile { SeriesId = droppedCopy, RelativePath = $"drop-{i}.cbz", DateAdded = Now };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                var ch = new Chapter { SeriesId = droppedCopy, Number = i, ChapterFileId = file.Id };
                db.Chapters.Add(ch);
                db.SaveChanges();
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = 1, SeriesId = droppedCopy, ChapterId = ch.Id,
                    PageIndex = 19, PageCount = 20, Completed = true, ReadSeconds = 600,
                    StartedAt = Now, UpdatedAt = Now,
                });
            }

            db.SaveChanges();
            db.UserSeriesStates.Single(u => u.UserId == 1 && u.SeriesId == droppedCopy).Status = ReadingStatus.Dropped;
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = secondUser, SeriesId = untouchedDuplicate, AddedToLibraryAtUtc = Now, UpdatedAt = Now,
            });
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 101, Sentiment = RecommendationSentiment.Liked, Revision = 1,
            });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.DoesNotContain(101L, snap.Effective.EligibleIds);
        Assert.DoesNotContain(101L, snap.Effective.Weights.Keys);
        Assert.Contains(101L, snap.Observed.EligibleIds);
    }

    [Fact]
    public async Task Duplicate_catalogue_id_inaccessible_root_folder_does_not_leak_reading_signal()
    {
        var secondUser = _db.SeedUser("reader2");
        int visibleFolder, hiddenFolder;
        using (var db = _db.NewContext())
        {
            var rf1 = new RootFolder { Path = "/visible" };
            var rf2 = new RootFolder { Path = "/hidden" };
            db.RootFolders.AddRange(rf1, rf2);
            db.SaveChanges();
            visibleFolder = rf1.Id;
            hiddenFolder = rf2.Id;
            db.UserRootFolders.Add(new UserRootFolder { UserId = secondUser, RootFolderId = visibleFolder });
            db.SaveChanges();
        }

        var visibleCopy = _db.SeedSeries("Visible Copy", configure: s => { s.MangaBakaId = 101; s.RootFolderId = visibleFolder; });
        var hiddenCopy = _db.SeedSeries("Hidden Copy", configure: s => { s.MangaBakaId = 101; s.RootFolderId = hiddenFolder; });

        using (var db = _db.NewContext())
        {
            for (var i = 1; i <= 15; i++)
            {
                var file = new ChapterFile { SeriesId = hiddenCopy, RelativePath = $"hid-{i}.cbz", DateAdded = Now };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                var ch = new Chapter { SeriesId = hiddenCopy, Number = i, ChapterFileId = file.Id };
                db.Chapters.Add(ch);
                db.SaveChanges();
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = secondUser, SeriesId = hiddenCopy, ChapterId = ch.Id,
                    PageIndex = 19, PageCount = 20, Completed = true, ReadSeconds = 600,
                    StartedAt = Now, UpdatedAt = Now,
                });
            }

            db.SaveChanges();
        }

        var restrictedScope = new TestCurrentUser(secondUser, allRootFolders: false, rootFolderIds: new HashSet<int> { visibleFolder });
        using var readDb = _db.NewContext(userId: secondUser, allRootFolders: false);
        var snap = await Service().SnapshotAsync(readDb, restrictedScope);

        Assert.True(visibleCopy > 0);
        Assert.DoesNotContain(101L, snap.Signals.Keys);
        Assert.DoesNotContain(101L, snap.Effective.EligibleIds);
        Assert.DoesNotContain(101L, snap.Effective.Weights.Keys);
    }

    [Fact]
    public async Task Duplicate_catalogue_id_independently_touched_active_copy_uses_only_its_own_signal()
    {
        var secondUser = _db.SeedUser("reader2");
        var droppedCopy = SeedSeries(101);
        var activeCopy = SeedSeries(101);

        using (var db = _db.NewContext())
        {
            for (var i = 1; i <= 20; i++)
            {
                var file = new ChapterFile { SeriesId = droppedCopy, RelativePath = $"d2-{i}.cbz", DateAdded = Now };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                var ch = new Chapter { SeriesId = droppedCopy, Number = i, ChapterFileId = file.Id };
                db.Chapters.Add(ch);
                db.SaveChanges();
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = 1, SeriesId = droppedCopy, ChapterId = ch.Id,
                    PageIndex = 19, PageCount = 20, Completed = true, ReadSeconds = 600,
                    StartedAt = Now, UpdatedAt = Now,
                });
            }

            db.SaveChanges();
            db.UserSeriesStates.Single(u => u.UserId == 1 && u.SeriesId == droppedCopy).Status = ReadingStatus.Dropped;
            // Independently touched active copy with no reading progress of its own, just a personal status.
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = 1, SeriesId = activeCopy, Status = ReadingStatus.PlanToRead,
                StatusChangedAt = Now, UpdatedAt = Now,
            });
            db.SaveChanges();
        }

        Assert.True(secondUser > 0);
        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        Assert.Equal([101L], snap.Effective.EligibleIds);
        // Must NOT inherit the dropped copy's 20-chapter behavioral weight or signal.
        Assert.DoesNotContain(101L, snap.Effective.Weights.Keys);
        Assert.NotNull(snap.EffectiveSignals);
        Assert.DoesNotContain(101L, snap.EffectiveSignals!.Keys);
    }

    [Fact]
    public async Task Status_only_completed_does_not_inflate_provisional_rating_confidence()
    {
        var statusCompleted = SeedSeries(101, totalChapters: null);
        var unreadBaseline = SeedSeries(202, totalChapters: null);

        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.AddRange(
                new UserSeriesState
                {
                    UserId = 1, SeriesId = statusCompleted, Status = ReadingStatus.Completed,
                    ProvisionalRating = 9, StatusChangedAt = Now, UpdatedAt = Now,
                },
                new UserSeriesState
                {
                    UserId = 1, SeriesId = unreadBaseline, Status = ReadingStatus.Reading,
                    ProvisionalRating = 9, StatusChangedAt = Now, UpdatedAt = Now,
                });
            db.SaveChanges();
        }

        using var readDb = _db.NewContext(userId: 1);
        var snap = await Service().SnapshotAsync(readDb, new TestCurrentUser(1));

        // Both have 0 measured completed chapters, so provisional confidence must be identical.
        Assert.Equal(0, snap.Signals[101].Completed);
        Assert.True(snap.Signals[101].StatusCompleted);
        Assert.Equal(snap.Effective.Weights[202], snap.Effective.Weights[101]);
    }

    [Fact]
    public async Task Manual_plan_to_read_marks_untouched_shared_series_eligible_and_refreshes_cache()
    {
        var secondUser = _db.SeedUser("reader2");
        var noRowSeries = SeedSeries(101);
        var unstampedRowSeries = SeedSeries(202);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = secondUser, SeriesId = unstampedRowSeries, Status = ReadingStatus.PlanToRead,
                StatusAuto = false, StatusChangedAt = null, UpdatedAt = Now,
            });
            db.SaveChanges();
        }

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = Service(cache);

        using (var readDb = _db.NewContext(userId: secondUser))
        {
            var before = await svc.SnapshotAsync(readDb, new TestCurrentUser(secondUser));
            Assert.Empty(before.Effective.EligibleIds);
        }

        using (var writeDb = _db.NewContext(userId: secondUser))
        {
            await new ReadingStatusService(writeDb).SetAsync(
                secondUser, [noRowSeries, unstampedRowSeries], ReadingStatus.PlanToRead, auto: false, CancellationToken.None);
        }

        using (var readDb2 = _db.NewContext(userId: secondUser))
        {
            var after = await svc.SnapshotAsync(readDb2, new TestCurrentUser(secondUser));
            Assert.Equal([101L, 202L], after.Effective.EligibleIds);
        }
    }

    [Fact]
    public async Task Automatic_reading_and_completion_promotions_bump_signal_revision_and_refresh_cache()
    {
        var secondUser = _db.SeedUser("reader2");
        var series = SeedSeries(101);
        int chapterId;
        using (var db = _db.NewContext())
        {
            var file = new ChapterFile { SeriesId = series, RelativePath = "auto-1.cbz", DateAdded = Now };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var ch = new Chapter { SeriesId = series, Number = 1, ChapterFileId = file.Id };
            db.Chapters.Add(ch);
            db.SaveChanges();
            chapterId = ch.Id;
        }

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = Service(cache);

        // Warm the cache while series 101 is untouched on this multi-user instance.
        using (var readDb = _db.NewContext(userId: secondUser))
        {
            var before = await svc.SnapshotAsync(readDb, new TestCurrentUser(secondUser));
            Assert.Empty(before.Effective.EligibleIds);
        }

        // First read triggers MakiDbContext PromoteToReadingSql -> must bump SignalRevision immediately.
        using (var writeDb = _db.NewContext(userId: secondUser))
        {
            writeDb.ChapterProgress.Add(new ChapterProgress
            {
                UserId = secondUser, SeriesId = series, ChapterId = chapterId,
                PageIndex = 5, PageCount = 20, Completed = false, StartedAt = Now, UpdatedAt = Now,
            });
            await writeDb.SaveChangesAsync();
        }

        using (var readDb2 = _db.NewContext(userId: secondUser))
        {
            var afterRead = await svc.SnapshotAsync(readDb2, new TestCurrentUser(secondUser));
            Assert.Equal([101L], afterRead.Effective.EligibleIds);
            Assert.False(afterRead.Signals.TryGetValue(101L, out var s) && s.StatusCompleted);
        }

        // Automatic completion promotion -> must also bump SignalRevision immediately.
        using (var promoteDb = _db.NewContext(userId: secondUser))
        {
            await promoteDb.PromoteToCompletedAsync(secondUser, series, CancellationToken.None);
        }

        using (var readDb3 = _db.NewContext(userId: secondUser))
        {
            var afterComplete = await svc.SnapshotAsync(readDb3, new TestCurrentUser(secondUser));
            Assert.True(afterComplete.Signals[101L].StatusCompleted);
            Assert.True(afterComplete.Effective.Weights[101L] > TasteWeights.Neutral);
        }
    }
}
