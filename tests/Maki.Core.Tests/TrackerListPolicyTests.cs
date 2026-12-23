using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Scrobbling;

namespace Maki.Core.Tests;

public class TrackerListPolicyTests
{
    private static readonly DateOnly Today = new(2026, 12, 22);

    private static DateOnly Day(int daysAgo) => Today.AddDays(-daysAgo);

    private static DateTime At(int daysAgo) => Day(daysAgo).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc);

    private static DateOnly? LastRead(RemoteListEntry entry) =>
        TrackerListPolicy.LastReadDays([entry], Today).TryGetValue(entry.RemoteId, out var day) ? day : null;

    private static RemoteListEntry Entry(ScrobbleStatus status, int? started = null, int? finished = null,
        int? progressed = null, int? edited = null, string id = "1") => new(id, status, "",
        StartedOn: started is { } s ? Day(s) : null, FinishedOn: finished is { } f ? Day(f) : null,
        ProgressedAtUtc: progressed is { } p ? At(p) : null, EditedAtUtc: edited is { } e ? At(e) : null);

    [Fact]
    public void A_finished_title_was_read_when_it_was_finished_and_never_when_it_was_edited()
    {
        Assert.Equal(Day(300), LastRead(Entry(ScrobbleStatus.Completed, started: 400, finished: 300, progressed: 200, edited: 5)));
        Assert.Equal(Day(200), LastRead(Entry(ScrobbleStatus.Completed, started: 400, progressed: 200, edited: 5)));
        Assert.Null(LastRead(Entry(ScrobbleStatus.Completed, started: 400, edited: 5)));
    }

    [Fact]
    public void A_title_being_read_or_on_hold_was_read_when_the_entry_last_moved()
    {
        Assert.Equal(Day(20), LastRead(Entry(ScrobbleStatus.Reading, started: 400, progressed: 20, edited: 5)));
        Assert.Equal(Day(5), LastRead(Entry(ScrobbleStatus.Paused, started: 400, edited: 5)));
        Assert.Equal(Day(400), LastRead(Entry(ScrobbleStatus.Reading, started: 400)));
        Assert.Null(LastRead(Entry(ScrobbleStatus.Dropped, started: 400, finished: 300, edited: 5)));
    }

    [Fact]
    public void A_date_in_the_future_is_a_typing_mistake()
    {
        Assert.Null(LastRead(Entry(ScrobbleStatus.Completed, finished: -400)));
        Assert.Equal(Day(-1), LastRead(Entry(ScrobbleStatus.Completed, finished: -1)));
    }

    [Fact]
    public void A_day_many_entries_share_is_when_the_list_was_filled_in()
    {
        RemoteListEntry[] Many(int count) =>
        [
            .. Enumerable.Range(1, count).Select(i => Entry(ScrobbleStatus.Completed, finished: 50, id: $"{i}")),
            Entry(ScrobbleStatus.Completed, finished: 60, id: "own"),
        ];

        Assert.Equal(TrackerListPolicy.BulkDayEntries, TrackerListPolicy.LastReadDays(Many(TrackerListPolicy.BulkDayEntries - 1), Today).Count);
        Assert.Equal(["own"], TrackerListPolicy.LastReadDays(Many(TrackerListPolicy.BulkDayEntries), Today).Keys);
    }

    private static MangaListSignal Row(string service, MangaListStatus status, double? score = null, int? chapters = null,
        DateOnly? day = null, long? id = 7) => new()
    {
        Service = service, RemoteId = service, MangaBakaId = id, Status = status, Score = score, ChaptersRead = chapters, LastReadOn = day,
    };

    [Fact]
    public void One_title_on_several_trackers_is_one_title()
    {
        var titles = TrackerListPolicy.Collapse(
        [
            Row("anilist", MangaListStatus.Reading, 8, 40, Day(90)),
            Row("mal", MangaListStatus.Completed, 9, 60, Day(30)),
            Row("kitsu", MangaListStatus.Dropped, null, 10),
            Row("mangabaka", MangaListStatus.Completed, 10, id: null),
        ]);

        Assert.Equal(new TrackerTitle(7, MangaListStatus.Completed, 8.5, 60, null, Day(30)), Assert.Single(titles).Value);
    }

    [Theory]
    [InlineData(MangaListStatus.Completed, 0, true)]
    [InlineData(MangaListStatus.Reading, 3, true)]
    [InlineData(MangaListStatus.Reading, null, true)]
    [InlineData(MangaListStatus.Reading, 0, false)]
    [InlineData(MangaListStatus.Paused, 0, false)]
    [InlineData(MangaListStatus.Dropped, 30, false)]
    public void A_title_seeds_once_some_of_it_was_read(MangaListStatus status, int? chapters, bool seeds)
    {
        var title = new TrackerTitle(7, status, null, chapters, null, null);

        Assert.Equal(seeds, title.Seeds);
        Assert.Equal(seeds, TrackerListPolicy.Merge(null, title)?.HasReading ?? false);
    }

    [Fact]
    public void Merging_keeps_what_was_read_further_and_later()
    {
        var local = new SeriesReadSignal(20, 25, 900, At(100));
        var title = new TrackerTitle(7, MangaListStatus.Completed, null, 60, 60, Day(200));

        var older = TrackerListPolicy.Merge(local, title)!.Value;
        var newer = TrackerListPolicy.Merge(local, title with { LastReadOn = Day(10), ChaptersRead = 5 })!.Value;

        Assert.Equal((60, 900L, At(100), true), (older.Completed, older.Seconds, older.LastReadAt, older.StatusCompleted));
        Assert.Equal((20, 25), (newer.Completed, newer.Downloaded));
        Assert.Equal(Day(10), DateOnly.FromDateTime(newer.LastReadAt!.Value));
        Assert.Equal(local, TrackerListPolicy.Merge(local, title with { Status = MangaListStatus.Dropped }));
    }
}
