using System.Net;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The release catalogue: kept in step by chapter sync, filled in by <see cref="ReleaseContentsReader"/>.</summary>
public sealed class SourceReleaseTests : IDisposable
{
    private static readonly DateTime Uploaded = new(2025, 4, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    public void Dispose() => _db.Dispose();

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly FakeArchiveSource _source = new();

    private int Seed(Action<Series>? configure = null) => _db.SeedSeries(configure: configure, mappings:
        new SourceMapping { SourceName = "archives", SourceSeriesId = "series", Url = "https://archives.test/series", Enabled = true });

    private static SourceReleaseFile Volume(int volume, string group = "1r0n", long size = 100, DateTime? uploaded = null, params decimal[] named) =>
        new($"Manga/Title/Title v{volume:00} (Digital) ({group}).cbz", "en", size, uploaded ?? Uploaded, volume, volume, named);

    private static DownloadQueueService Queue() =>
        new(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);

    private Task SyncAsync(int seriesId) => new ChapterSyncService(
        _db.NewContext(), new SourceRegistry([_source]), Queue(), Sources.AllEnabled,
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance).SyncSeriesAsync(seriesId);

    private Task<ReleaseContentsRun> ReadAsync(int budget = 10, DownloadQueueService? queue = null, SourceAvailability? availability = null) =>
        new ReleaseContentsReader(_db.NewContext(), new SourceRegistry([_source]), availability ?? Sources.AllEnabled,
            queue ?? Queue(), _clock, NullLogger<ReleaseContentsReader>.Instance).RunAsync(budget, CancellationToken.None);

    private List<SourceRelease> Stored()
    {
        using var db = _db.NewContext();
        return [.. db.SourceReleases.AsNoTracking().OrderBy(r => r.Path)];
    }

    private static IReadOnlyList<string> PagesOf(params int[] chapters) => [.. chapters.Select(c => $"Title - c{c:000} (v01) - p001.jpg")];

    [Fact]
    public async Task A_source_that_needs_a_login_is_read_only_while_it_has_one()
    {
        _source.Capabilities = SourceCapabilities.NeedsLogin;
        _source.Files = [Volume(1)];
        _source.Pages = _ => PagesOf(1, 2);
        await SyncAsync(Seed());

        Assert.Equal(new ReleaseContentsRun(0, 0), await ReadAsync());
        Assert.Empty(_source.Asked);
        Assert.Equal(ReleaseContentState.Unread, Assert.Single(Stored()).Contents);

        _source.LoggedIn = true;
        Assert.Equal(1, (await ReadAsync()).Read);
    }

    [Fact]
    public async Task Sync_keeps_every_groups_archive_and_drops_the_ones_that_are_gone()
    {
        var seriesId = Seed();
        _source.Files = [Volume(1), Volume(1, "LuCaZ"), new("Manga/Title/Title v01-03 (Digital) (1r0n).cbz", "en", 300, Uploaded, 1, 3, [])];
        await SyncAsync(seriesId);
        Assert.Equal(3, Stored().Count);

        _source.Files = [Volume(1)];
        _source.Complete = false;
        await SyncAsync(seriesId);
        Assert.Equal(3, Stored().Count);

        _source.Complete = true;
        await SyncAsync(seriesId);
        Assert.Equal(Volume(1).Path, Assert.Single(Stored()).Path);
    }

    [Fact]
    public async Task Volumes_once_listed_as_chapters_leave_unless_someone_has_a_stake_in_them()
    {
        var seriesId = Seed();
        _source.Files = [Volume(1)];
        await SyncAsync(seriesId);
        int Entry(MakiDbContext db, int volume, Action<Chapter>? configure = null)
        {
            var entry = new Chapter { SeriesId = seriesId, Volume = volume, NumberRaw = $"Title v{volume:00}", Language = "en", Wanted = false };
            configure?.Invoke(entry);
            db.Chapters.Add(entry);
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                Chapter = entry, SourceMappingId = db.SourceMappings.Single().Id, SourceChapterId = Volume(volume).Path, Volume = volume
            });
            db.SaveChanges();
            return entry.Id;
        }

        int queued;
        using (var db = _db.NewContext())
        {
            Entry(db, 1);
            Entry(db, 2, c => c.Wanted = true);
            Entry(db, 3, c => c.EditedAt = DateTime.UtcNow);
            Entry(db, 4, c => c.FileRemovedAt = DateTime.UtcNow);
            queued = Entry(db, 5);
            db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, ChapterId = queued, Status = QueueStatus.Queued });
            db.SaveChanges();
        }

        // The folder now holds nothing but archives, which is an answer rather than a failed listing.
        _source.Chapters.Clear();
        await SyncAsync(seriesId);

        using var after = _db.NewContext();
        Assert.Null(after.SourceMappings.Single().LastError);
        Assert.Empty(after.ChapterSourceLinks);
        var entries = after.Chapters.Where(c => c.Number == null).ToList();
        Assert.Equal([2, 3, 4, 5], entries.Select(c => c.Volume!.Value).Order());
        Assert.All(entries, c => Assert.Null(c.DelistedAt));
        Assert.NotNull(after.Chapters.Single(c => c.Number == 100).DelistedAt);
    }

    [Fact]
    public async Task An_empty_listing_with_no_archives_keeps_the_chapters()
    {
        var seriesId = Seed();
        await SyncAsync(seriesId);
        _source.Chapters.Clear();

        await SyncAsync(seriesId);

        using var db = _db.NewContext();
        Assert.NotNull(db.SourceMappings.Single().LastError);
        Assert.Single(db.ChapterSourceLinks);
    }

    [Fact]
    public async Task A_changed_upload_forgets_its_contents_and_an_unchanged_one_keeps_them()
    {
        var seriesId = Seed();
        _source.Files = [Volume(1), Volume(2), Volume(3)];
        _source.Pages = _ => PagesOf(1, 2);
        await SyncAsync(seriesId);
        await ReadAsync();
        Assert.All(Stored(), r => Assert.Equal(ReleaseContentState.FromPages, r.Contents));

        _source.Files = [Volume(1), Volume(2, size: 200), Volume(3, uploaded: Uploaded.AddDays(1))];
        await SyncAsync(seriesId);

        var stored = Stored();
        Assert.Equal([1m, 2m], stored[0].Markers);
        Assert.All(stored.Skip(1), r => Assert.Equal((ReleaseContentState.Unread, null), (r.Contents, r.MarkersJson)));
    }

    [Fact]
    public async Task A_range_in_the_file_name_is_the_contents_and_costs_no_request()
    {
        var seriesId = Seed();
        _source.Files = [Volume(2, named: [6, 7, 8])];
        await SyncAsync(seriesId);
        await ReadAsync();

        var release = Assert.Single(Stored());
        Assert.Equal(ReleaseContentState.FromName, release.Contents);
        Assert.Equal([6m, 7m, 8m], release.Markers);
        Assert.Empty(_source.Asked);
    }

    [Fact]
    public async Task Reading_goes_first_volumes_first_within_its_budget()
    {
        var seriesId = Seed();
        _source.Files = [Volume(3), Volume(1), Volume(2)];
        _source.Pages = path => path.Contains("v01") ? PagesOf(1, 2, 3) : path.Contains("v02") ? ["cover.jpg"] : throw new ReleaseUnreadableException("7z");
        await SyncAsync(seriesId);

        Assert.Equal(new ReleaseContentsRun(2, 0), await ReadAsync(budget: 2));
        Assert.Equal([Volume(1).Path, Volume(2).Path], _source.Asked);
        await ReadAsync();
        await ReadAsync();

        Assert.Equal([ReleaseContentState.FromPages, ReleaseContentState.NoMarkers, ReleaseContentState.Unsupported], Stored().Select(r => r.Contents));
        Assert.Equal(3, _source.Asked.Count);
    }

    [Fact]
    public async Task A_failed_read_is_tried_again_later_and_less_often()
    {
        await SyncAsync(SeedWith(Volume(1)));
        _source.Pages = _ => throw new HttpRequestException("broken", null, HttpStatusCode.InternalServerError);

        Assert.Equal(new ReleaseContentsRun(0, 1), await ReadAsync());
        Assert.Equal(new ReleaseContentsRun(0, 0), await ReadAsync());
        _clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(new ReleaseContentsRun(0, 1), await ReadAsync());
        _clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(new ReleaseContentsRun(0, 0), await ReadAsync());

        _clock.Now += TimeSpan.FromHours(5);
        _source.Pages = _ => PagesOf(1);
        Assert.Equal(new ReleaseContentsRun(1, 0), await ReadAsync());
        Assert.Equal((ReleaseContentState.FromPages, 0, null), Assert.Single(Stored()) is var r ? (r.Contents, r.ContentsFailures, r.ContentsRetryAt) : default);
    }

    private int SeedWith(params SourceReleaseFile[] files)
    {
        _source.Files = [.. files];
        return Seed();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(null, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task A_problem_with_the_site_stops_the_run_and_marks_no_release(HttpStatusCode? status, bool cools)
    {
        await SyncAsync(SeedWith(Volume(1), Volume(2)));
        _source.Pages = _ => throw new HttpRequestException("no", null, status);
        var queue = Queue();

        Assert.Equal(new ReleaseContentsRun(0, 0), await ReadAsync(queue: queue));

        Assert.Single(_source.Asked);
        Assert.All(Stored(), r => Assert.Equal(ReleaseContentState.Unread, r.Contents));
        Assert.Equal(cools, queue.CooldownRemaining("archives") > TimeSpan.Zero);
        if (cools)
        {
            await ReadAsync(queue: queue);
            Assert.Single(_source.Asked);
        }
    }

    [Fact]
    public async Task Archived_series_and_switched_off_mappings_are_not_read()
    {
        await SyncAsync(SeedWith(Volume(1)));
        using (var db = _db.NewContext())
        {
            db.Series.ExecuteUpdate(s => s.SetProperty(x => x.ArchivedAt, DateTime.UtcNow));
        }

        await ReadAsync();
        using (var db = _db.NewContext())
        {
            db.Series.ExecuteUpdate(s => s.SetProperty(x => x.ArchivedAt, (DateTime?)null));
            db.SourceMappings.ExecuteUpdate(s => s.SetProperty(x => x.Enabled, false));
        }

        await ReadAsync();
        Assert.Empty(_source.Asked);
    }

    [Fact]
    public async Task What_was_read_from_a_replaced_upload_is_not_stored()
    {
        await SyncAsync(SeedWith(Volume(1)));
        _source.Pages = _ => PagesOf(1, 2);
        _source.WhileReading = () =>
        {
            using var db = _db.NewContext();
            db.SourceReleases.ExecuteUpdate(s => s.SetProperty(r => r.UploadedAt, Uploaded.AddDays(1)));
        };

        await ReadAsync();

        Assert.Equal(ReleaseContentState.Unread, Assert.Single(Stored()).Contents);
    }

    [Fact]
    public async Task A_release_is_judged_by_other_sources_and_never_by_its_own_mapping()
    {
        var seriesId = SeedWith(Volume(1, named: [1, 2, 3]), Volume(4, named: [24, 25, 26]), Volume(7, named: [50, 51, 52]));
        await SyncAsync(seriesId);
        using (var db = _db.NewContext())
        {
            var own = db.SourceMappings.Single();
            var other = db.SourceMappings.Add(new SourceMapping { SeriesId = seriesId, SourceName = "other", SourceSeriesId = "o" }).Entity;
            foreach (var number in new[] { 1, 2, 3, 24, 25, 26, 50, 51, 52 })
            {
                var chapter = db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, Language = "en" }).Entity;
                db.ChapterSourceLinks.Add(new ChapterSourceLink
                {
                    Chapter = chapter, SourceMapping = other, SourceChapterId = $"o{number}", Volume = number is >= 24 and <= 26 ? 4 : null
                });
                if (number >= 50)
                {
                    db.ChapterSourceLinks.Add(new ChapterSourceLink { Chapter = chapter, SourceMapping = own, SourceChapterId = $"a{number}", Volume = 7 });
                }
            }

            db.SaveChanges();
        }

        var judged = await new SourceReleaseCatalogue(_db.NewContext()).ForSeriesAsync(seriesId);

        Assert.Equal([ReleaseVerdict.Confirmed, ReleaseVerdict.Confirmed, ReleaseVerdict.Unconfirmed],
            judged.OrderBy(j => j.Key.VolumeStart).Select(j => j.Value));
    }
}
