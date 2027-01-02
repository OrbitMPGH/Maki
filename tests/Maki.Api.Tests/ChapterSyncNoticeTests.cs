using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Notifications;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What a sync does with rows stored before their source told notices from chapters (<see cref="INoticeSource"/>).</summary>
public class ChapterSyncNoticeTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly RecordingInbox _inbox = new();

    public void Dispose() => _db.Dispose();

    private sealed class NoticeSource : INoticeSource
    {
        private readonly FakeSource _maker = new() { Name = "a" };

        /// <summary>Off: the source as it was, with every notice listed as a chapter.</summary>
        public bool Tells { get; set; }
        public List<SourceChapter> Chapters { get; } = [];
        public List<SourceChapter> Notices { get; } = [];

        public string Name => "a";
        public string DisplayName => Name;
        public string BaseUrl => "https://a.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public SourceChapter Chapter(decimal? number, string title, string id) =>
            _maker.Chapter(number, title: title) with { SourceChapterId = id, NumberRaw = title };

        public Task<ChapterListing> ListWithNoticesAsync(string id, string? languageFilter = null, CancellationToken ct = default) =>
            Task.FromResult(Tells
                ? new ChapterListing([.. Chapters], Complete: true, Notices: [.. Notices])
                : new ChapterListing([.. Chapters, .. Notices], Complete: true));

        public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string id, string? languageFilter = null, CancellationToken ct = default) =>
            (await ListWithNoticesAsync(id, languageFilter, ct)).Chapters;

        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SourceSeriesDetail> GetSeriesAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private Task SyncAsync(ISource source, int seriesId) => new ChapterSyncService(
        _db.NewContext(),
        new SourceRegistry([source]),
        new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        Sources.AllEnabled,
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new FakeAppSettings(),
        NullLogger<ChapterSyncService>.Instance,
        inbox: _inbox).SyncSeriesAsync(seriesId);

    private int Seed() => _db.SeedSeries(mappings: new SourceMapping
    {
        SourceName = "a", SourceSeriesId = "series", Url = "https://a.test/series", Enabled = true
    });

    private void GiveFile(int seriesId, string title)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{title}.cbz", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.Chapters.Single(c => c.Title == title).ChapterFileId = file.Id;
        db.SaveChanges();
    }

    [Fact]
    public async Task A_stored_notice_goes_unless_it_has_a_file_and_never_counts_as_delisted()
    {
        var seriesId = Seed();
        var source = new NoticeSource();
        source.Chapters.Add(source.Chapter(1, "1. A", "1"));
        source.Notices.AddRange([source.Chapter(null, "Contest", "2"), source.Chapter(null, "Announcement", "3")]);
        await SyncAsync(source, seriesId);
        GiveFile(seriesId, "Announcement");

        source.Tells = true;
        await SyncAsync(source, seriesId);
        await SyncAsync(source, seriesId);

        using var db = _db.NewContext();
        Assert.Equal(["1. A", "Announcement"], db.Chapters.Select(c => c.Title).ToList().Order());
        var kept = db.Chapters.Single(c => c.Title == "Announcement");
        Assert.NotNull(kept.ChapterFileId);
        Assert.Null(kept.DelistedAt);
        Assert.DoesNotContain(_inbox.Raised, r => r.Type == Maki.Core.Inbox.InboxEventType.ChapterDelisted);
    }

    [Fact]
    public async Task A_downloaded_prologue_becomes_chapter_zero_in_place()
    {
        var seriesId = Seed();
        var source = new NoticeSource();
        source.Chapters.AddRange([source.Chapter(null, "Prologue", "1"), source.Chapter(1, "1. A", "2")]);
        await SyncAsync(source, seriesId);
        GiveFile(seriesId, "Prologue");
        int before;
        using (var db = _db.NewContext())
        {
            before = db.Chapters.Single(c => c.Title == "Prologue").Id;
        }

        source.Chapters[0] = source.Chapter(0, "Prologue", "1");
        await SyncAsync(source, seriesId);

        using var after = _db.NewContext();
        var prologue = after.Chapters.Single(c => c.Title == "Prologue");
        Assert.Equal((before, 0m, false, true), (prologue.Id, prologue.Number, prologue.IsOneShot, prologue.ChapterFileId is not null));
    }
}
