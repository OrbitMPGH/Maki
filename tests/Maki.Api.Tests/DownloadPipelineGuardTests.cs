using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Resolution picking the chapter's own language, a rate-limited listing surfacing as a rate limit,
/// Smart skipping chapters still backing off, and the set-based bulk enqueue.
/// </summary>
public class DownloadPipelineGuardTests : IDisposable
{
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();

    private static SourceMapping Mapping(string source, int priority = 1) => new()
    {
        SourceName = source, SourceSeriesId = "s", Url = $"https://{source}.test", Priority = priority, Enabled = true,
    };

    private Chapter SeedChapter(int seriesId, decimal? number, string language = "en", string? title = null)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = number, Language = language, Title = title };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter;
    }

    [Theory]
    [InlineData("es", "es-1")]
    [InlineData("en", "en-1")]
    public async Task Resolve_picks_the_listing_in_the_chapter_language(string language, string expected)
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("multi")]);
        var chapter = SeedChapter(seriesId, 1m, language);
        var resolver = Sources.Resolver(new SourceRegistry([new FakeSource
        {
            Name = "multi",
            OnListChapters = _ =>
            [
                new("multi", "s", "en-1", "1", 1m, 2, null, "en", null),
                new("multi", "s", "es-1", "1", 1m, 2, null, "es", null),
            ],
        }]));

        using var db = _db.NewContext();
        var resolved = await resolver.ResolveAsync(db, chapter, null, CancellationToken.None);

        Assert.Equal(expected, resolved.SourceChapterId);
    }

    /// <summary>
    /// The first source lists the chapters given, the second all of them. Returns the upload found for
    /// volume 2 chapter 2, linked on the first source to <paramref name="linked"/>.
    /// </summary>
    private async Task<string> ResolveVolume2Chapter2Async(
        (int? Volume, decimal Number)[] first, (int? Volume, decimal Number)[] stored, string? linked = null,
        (int? Volume, decimal Number)? linkedTo = null)
    {
        static string Id(string source, int? volume, decimal number) => $"{source}-v{volume}c{number:0}";
        static SourceChapter Listed(string source, int? volume, decimal number) =>
            new(source, "s", Id(source, volume, number), $"{number:0}", number, volume, null, "en", null);
        var seriesId = _db.SeedSeries(mappings: [Mapping("first", 1), Mapping("second", 2)]);
        using (var seed = _db.NewContext())
        {
            var mapping = seed.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "first");
            foreach (var (volume, number) in stored)
            {
                var chapter = new Chapter { SeriesId = seriesId, Volume = volume, Number = number, Language = "en" };
                if (linked is not null && (volume, number) == (linkedTo ?? (2, 2m)))
                {
                    chapter.SourceLinks = [new ChapterSourceLink { SourceMapping = mapping, SourceChapterId = linked, NumberRaw = "2" }];
                }

                seed.Chapters.Add(chapter);
            }

            seed.SaveChanges();
        }

        var resolver = Sources.Resolver(new SourceRegistry([
            new FakeSource { Name = "first", OnListChapters = _ => [.. first.Select(c => Listed("first", c.Volume, c.Number))] },
            new FakeSource { Name = "second", OnListChapters = _ => [.. stored.Select(c => Listed("second", c.Volume, c.Number))] }]));
        using var db = _db.NewContext();
        var wanted = db.Chapters.Single(c => c.SeriesId == seriesId && c.Volume == 2 && c.Number == 2);
        return (await resolver.ResolveAsync(db, wanted, null, CancellationToken.None)).SourceChapterId;
    }

    [Fact]
    public async Task Resolve_asks_the_next_source_when_the_first_has_the_number_only_in_another_volume()
    {
        (int?, decimal)[] stored = [(1, 1m), (1, 2m), (2, 1m), (2, 2m)];

        Assert.Equal("second-v2c2", await ResolveVolume2Chapter2Async([(1, 1m), (1, 2m), (2, 1m)], stored));
        // Without volumes it does not say which chapter 2 it has, unless the last refresh put it there.
        Assert.Equal("second-v2c2", await ResolveVolume2Chapter2Async([(null, 1m), (null, 2m)], stored));
        Assert.Equal("first-vc2", await ResolveVolume2Chapter2Async([(null, 1m), (null, 2m)], stored, linked: "first-vc2"));
    }

    [Fact]
    public async Task Resolve_takes_the_number_alone_where_sources_only_disagree_on_the_volume()
    {
        Assert.Equal("first-v1c2", await ResolveVolume2Chapter2Async([(1, 1m), (1, 2m)], [(1, 1m), (2, 2m)]));
    }

    [Fact]
    public async Task Resolve_asks_the_next_source_for_a_number_in_several_volumes_without_their_first_chapters()
    {
        (int?, decimal)[] listed = [(null, 1m), (null, 2m), (2, 3m)];

        Assert.Equal("second-v2c2", await ResolveVolume2Chapter2Async(listed, [(1, 1m), (1, 2m), (2, 2m), (2, 3m)]));
        // The only volume stored with this number, but the entry is another chapter's.
        Assert.Equal("second-v2c2", await ResolveVolume2Chapter2Async(
            listed, [(1, 1m), (null, 2m), (2, 2m), (2, 3m)], linked: "first-vc2", linkedTo: (null, 2m)));
    }

    [Fact]
    public async Task Resolve_takes_a_new_upload_by_number_where_only_another_language_starts_over()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("plain", 1)]);
        using (var seed = _db.NewContext())
        {
            var mapping = seed.SourceMappings.Single(m => m.SeriesId == seriesId);
            seed.Chapters.AddRange(
                new Chapter { SeriesId = seriesId, Volume = 1, Number = 1, Language = "fr" },
                new Chapter { SeriesId = seriesId, Volume = 2, Number = 1, Language = "fr" },
                new Chapter
                {
                    SeriesId = seriesId, Volume = 6, Number = 52, Language = "en",
                    SourceLinks = [new ChapterSourceLink { SourceMapping = mapping, SourceChapterId = "old", NumberRaw = "52" }],
                });
            seed.SaveChanges();
        }

        var resolver = Sources.Resolver(new SourceRegistry([new FakeSource
        {
            Name = "plain", OnListChapters = _ => [new SourceChapter("plain", "s", "new", "52", 52, null, null, "en", null)],
        }]));
        using var db = _db.NewContext();
        var wanted = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 52);

        Assert.Equal("new", (await resolver.ResolveAsync(db, wanted, null, CancellationToken.None)).SourceChapterId);
    }

    [Fact]
    public async Task Resolve_does_not_stand_in_another_language_for_a_missing_one()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("multi")]);
        var oneShot = SeedChapter(seriesId, null, "es", "Extra");
        var resolver = Sources.Resolver(new SourceRegistry([new FakeSource
        {
            Name = "multi",
            OnListChapters = _ => [new("multi", "s", "en-extra", null, null, null, "Extra", "en", null)],
        }]));

        using var db = _db.NewContext();
        await Assert.ThrowsAsync<ChapterUnavailableException>(
            () => resolver.ResolveAsync(db, oneShot, null, CancellationToken.None));
    }

    [Fact]
    public async Task A_rate_limited_listing_surfaces_as_a_rate_limit_naming_the_source()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("busy")]);
        var chapter = SeedChapter(seriesId, 1m);
        var resolver = Sources.Resolver(new SourceRegistry([new FakeSource
        {
            Name = "busy",
            ListThrows = new RateLimitException("429", TimeSpan.FromMinutes(2)),
        }]));

        using var db = _db.NewContext();
        var ex = await Assert.ThrowsAsync<SourceRateLimitedException>(
            () => resolver.ResolveAsync(db, chapter, null, CancellationToken.None));

        Assert.Equal("busy", ex.SourceName);
        Assert.Equal(TimeSpan.FromMinutes(2), ex.RetryAfter);
    }

    private void SeedRow(int seriesId, int chapterId, QueueStatus status, int retries, DateTime? nextAttempt,
        DownloadOrigin origin = DownloadOrigin.Unknown, string? errorKey = null)
    {
        using var db = _db.NewContext();
        db.DownloadQueue.Add(new DownloadQueueItem
        {
            SeriesId = seriesId, ChapterId = chapterId, Protocol = AcquisitionProtocol.Scraper, Status = status,
            RetryCount = retries, NextAttempt = nextAttempt, QueuedAt = DateTime.UtcNow, Origin = origin, ErrorKey = errorKey,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Smart_skips_chapters_whose_last_attempt_failed_and_is_not_due()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var seriesId = _db.SeedSeries();
        var backingOff = SeedChapter(seriesId, 1m);
        var exhausted = SeedChapter(seriesId, 2m);
        var due = SeedChapter(seriesId, 3m);
        var retriedSince = SeedChapter(seriesId, 4m);
        SeedRow(seriesId, backingOff.Id, QueueStatus.Failed, 1, now.AddMinutes(5));
        SeedRow(seriesId, exhausted.Id, QueueStatus.Failed, 5, null);
        SeedRow(seriesId, due.Id, QueueStatus.Failed, 1, now.AddMinutes(-1));
        SeedRow(seriesId, retriedSince.Id, QueueStatus.Failed, 5, null);
        SeedRow(seriesId, retriedSince.Id, QueueStatus.Cancelled, 0, null);

        using var db = _db.NewContext();
        var chapters = db.Chapters.Where(c => c.SeriesId == seriesId).ToList();
        var skipped = await SmartDownloadJob.BackingOffAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None);

        Assert.Equal(new HashSet<int> { backingOff.Id, exhausted.Id }, skipped);
        Assert.Equal([due.Id, retriedSince.Id], Chapter.NextWanted(chapters, 2, skipped));
    }

    [Theory]
    [InlineData(QueueStatus.Queued, 0, 0, true)]
    [InlineData(QueueStatus.Failed, 1, 5, true)]
    [InlineData(QueueStatus.Failed, 1, -1, false)]
    [InlineData(QueueStatus.Failed, 5, 5, false)]
    [InlineData(QueueStatus.Cancelled, 0, 0, false)]
    public async Task Smart_waits_for_its_previous_batch_before_queueing_the_next(
        QueueStatus status, int retries, int nextAttemptMinutes, bool waits)
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var seriesId = _db.SeedSeries();
        var chapter = SeedChapter(seriesId, 1m);
        SeedChapter(seriesId, 2m);
        SeedRow(seriesId, chapter.Id, status, retries, now.AddMinutes(nextAttemptMinutes), DownloadOrigin.SmartDownload);

        using var db = _db.NewContext();
        var chapters = db.Chapters.Where(c => c.SeriesId == seriesId).ToList();

        Assert.Equal(waits, await SmartDownloadJob.PreviousBatchPendingAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None));
    }

    [Fact]
    public async Task Smart_is_not_held_back_by_a_chapter_parked_for_early_access()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var seriesId = _db.SeedSeries();
        var locked = SeedChapter(seriesId, 1m);
        SeedChapter(seriesId, 2m);
        SeedRow(seriesId, locked.Id, QueueStatus.Waiting, 0, now.AddHours(4), DownloadOrigin.SmartDownload,
            ChapterDownloadProcessor.EarlyAccessKey);

        using var db = _db.NewContext();
        var chapters = db.Chapters.Where(c => c.SeriesId == seriesId).ToList();

        Assert.False(await SmartDownloadJob.PreviousBatchPendingAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None));
        Assert.Contains(locked.Id, await SmartDownloadJob.BackingOffAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None));
    }

    [Fact]
    public async Task Smart_does_not_requeue_a_paywalled_chapter_or_walk_past_it()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var seriesId = _db.SeedSeries();
        var before = SeedChapter(seriesId, 1m);
        var paywalled = SeedChapter(seriesId, 2m);
        SeedChapter(seriesId, 3m);
        SeedChapter(seriesId, 4m);
        var oneShot = SeedChapter(seriesId, null, title: "Extra");
        SeedRow(seriesId, paywalled.Id, QueueStatus.Failed, 0, null, DownloadOrigin.SmartDownload,
            DownloadFailureReason.NeedsPurchase);

        using var db = _db.NewContext();
        var chapters = db.Chapters.Where(c => c.SeriesId == seriesId).ToList();
        var skipped = await SmartDownloadJob.BackingOffAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None);
        var walls = await SmartDownloadJob.WaitingOnManualRetryAsync(db, chapters, CancellationToken.None);

        Assert.False(await SmartDownloadJob.PreviousBatchPendingAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None));
        Assert.Equal(new HashSet<int> { paywalled.Id }, skipped);
        Assert.Equal([before.Id, oneShot.Id],
            Chapter.NextWanted(SmartDownloadJob.BeforeWall(chapters, walls), 10, skipped));
    }

    [Theory]
    [InlineData("error.download.upgradeTargetGone", DownloadOrigin.Upgrade)]
    [InlineData(DownloadFailureReason.NeedsPurchase, DownloadOrigin.Upgrade)]
    public async Task A_failed_upgrade_does_not_hold_a_missing_chapter_out_of_Smart(string errorKey, DownloadOrigin origin)
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var seriesId = _db.SeedSeries();
        var chapter = SeedChapter(seriesId, 1m);
        SeedRow(seriesId, chapter.Id, QueueStatus.Failed, 0, null, origin, errorKey);

        using var db = _db.NewContext();
        var chapters = db.Chapters.Where(c => c.SeriesId == seriesId).ToList();

        Assert.Empty(await SmartDownloadJob.BackingOffAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None));
        Assert.Empty(await SmartDownloadJob.WaitingOnManualRetryAsync(db, chapters, CancellationToken.None));
    }

    [Fact]
    public async Task Smart_is_not_held_back_by_a_download_somebody_else_queued()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var seriesId = _db.SeedSeries();
        var chapter = SeedChapter(seriesId, 1m);
        SeedRow(seriesId, chapter.Id, QueueStatus.Queued, 0, null, DownloadOrigin.Manual);

        using var db = _db.NewContext();
        var chapters = db.Chapters.Where(c => c.SeriesId == seriesId).ToList();

        Assert.False(await SmartDownloadJob.PreviousBatchPendingAsync(db, chapters, maxAttempts: 5, now, CancellationToken.None));
    }

    [Fact]
    public async Task Bulk_enqueue_queues_in_order_with_one_sort_order_each_and_skips_active_chapters()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake")]);
        var first = SeedChapter(seriesId, 1m);
        var active = SeedChapter(seriesId, 2m);
        var third = SeedChapter(seriesId, 3m);
        SeedRow(seriesId, active.Id, QueueStatus.Queued, 0, null);
        var queue = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, Sources.SingleChapterResolver(null, "fake"),
            NullLogger<DownloadQueueService>.Instance);

        var result = await queue.EnqueueChaptersAsync(
            [third.Id, active.Id, first.Id], DownloadOrigin.Manual, queuedByUserId: 1);

        Assert.Null(result.Error);
        Assert.Equal([third.Id, first.Id], result.Queued.Select(q => q.ChapterId!.Value));
        Assert.True(result.Queued[0].SortOrder < result.Queued[1].SortOrder);
        Assert.All(result.Queued, q => Assert.Equal(DownloadOrigin.Manual, q.Origin));
    }

    [Fact]
    public async Task Bulk_enqueue_skips_an_unmapped_series_and_says_why_but_queues_the_rest()
    {
        var mapped = _db.SeedSeries(title: "Mapped", mappings: [Mapping("fake")]);
        var unmapped = _db.SeedSeries(title: "Unmapped");
        var ok = SeedChapter(mapped, 1m);
        var orphan = SeedChapter(unmapped, 1m);
        var queue = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, Sources.SingleChapterResolver(null, "fake"),
            NullLogger<DownloadQueueService>.Instance);

        var result = await queue.EnqueueChaptersAsync([orphan.Id, ok.Id], DownloadOrigin.Manual, null);

        Assert.Equal("error.download.noEnabledMapping", result.Error);
        Assert.Equal(ok.Id, Assert.Single(result.Queued).ChapterId);
    }
}
