using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The archived list's skipped chapters, which must agree with <c>isSkipped</c> in the frontend's
/// <c>chapterTable.ts</c>: the series page marks the same chapters.
/// </summary>
public sealed class LibrarySkippedCountTests : IDisposable
{
    private const int UserId = 1;
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private int AddSeries(bool archived = true) =>
        _db.SeedSeries("S" + Guid.NewGuid().ToString("N")[..6], configure: s => s.ArchivedAt = archived ? Now : null);

    private int AddChapter(
        int seriesId, decimal? number, bool read = false, string language = "en", bool wanted = true,
        bool oneShot = false, DateTime? unreadAt = null, int userId = UserId, int? volume = null)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter
        {
            SeriesId = seriesId, Number = number, Volume = volume, Language = language, Wanted = wanted, IsOneShot = oneShot,
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        if (read)
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = userId, SeriesId = seriesId, ChapterId = chapter.Id, PageCount = 3, Completed = true,
                StartedAt = Now, UpdatedAt = Now, UnreadAt = unreadAt,
            });
            db.SaveChanges();
        }

        return chapter.Id;
    }

    private async Task<int> SkippedAsync(int seriesId)
    {
        using var db = _db.NewContext(UserId);
        var counts = await LibraryListRows.SkippedCountsAsync(db, [seriesId], default);
        return counts.GetValueOrDefault(seriesId);
    }

    [Fact]
    public async Task Counts_wanted_chapters_below_the_highest_finished_one()
    {
        var series = AddSeries();
        AddChapter(series, 1, read: true);
        AddChapter(series, 2);
        AddChapter(series, 3.5m);
        AddChapter(series, 4, wanted: false);
        AddChapter(series, null);
        AddChapter(series, 5, oneShot: true);
        AddChapter(series, 6, read: true);
        AddChapter(series, 7);

        Assert.Equal(2, await SkippedAsync(series));
    }

    [Fact]
    public async Task Where_the_numbers_start_over_the_volume_tells_what_was_passed()
    {
        var series = AddSeries();
        AddChapter(series, 1, read: true, volume: 1);
        AddChapter(series, 2, volume: 1);
        AddChapter(series, 3, read: true, volume: 1);
        AddChapter(series, 1, volume: 2);
        AddChapter(series, 2, read: true, volume: 2);
        AddChapter(series, 3, volume: 2);

        Assert.Equal(2, await SkippedAsync(series));
    }

    [Fact]
    public async Task A_number_finished_in_another_language_was_read()
    {
        var series = AddSeries();
        AddChapter(series, 1);
        AddChapter(series, 1, read: true, language: "es");
        AddChapter(series, 2);
        AddChapter(series, 3, read: true, language: "EN");

        Assert.Equal(1, await SkippedAsync(series));
    }

    [Fact]
    public async Task A_language_nothing_was_finished_in_has_nothing_skipped()
    {
        var series = AddSeries();
        AddChapter(series, 1, language: "es");
        AddChapter(series, 2, read: true);

        Assert.Equal(0, await SkippedAsync(series));
    }

    [Fact]
    public async Task Only_what_this_user_finished_and_did_not_unmark_counts()
    {
        _db.SeedUser("other");
        int other;
        using (var db = _db.NewContext())
        {
            other = db.Users.Single(u => u.UserName == "other").Id;
        }

        var series = AddSeries();
        AddChapter(series, 1);
        AddChapter(series, 2, read: true, unreadAt: Now);
        AddChapter(series, 3, read: true, userId: other);

        Assert.Equal(0, await SkippedAsync(series));
    }

    [Fact]
    public async Task The_list_counts_archived_series_only()
    {
        var archived = AddSeries();
        var active = AddSeries(archived: false);
        foreach (var series in new[] { archived, active })
        {
            AddChapter(series, 1);
            AddChapter(series, 2, read: true);
        }

        using var db = _db.NewContext(UserId);
        var settings = new FakeAppSettings();
        var rows = await LibraryListRows.BuildAsync(
            db, new SourceAvailability(settings, new SourceRegistry([])),
            new MangaBakaLocalStore(new MangaBakaDumpOptions("missing.db", "."), NullLogger<MangaBakaLocalStore>.Instance),
            settings, null, NullLogger.Instance, null, default);

        Assert.Equal(1, rows.Single(r => r.Id == archived).SkippedChapterCount);
        Assert.Equal(0, rows.Single(r => r.Id == active).SkippedChapterCount);
    }
}
