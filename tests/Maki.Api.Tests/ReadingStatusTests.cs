namespace Maki.Api.Tests;
public class ReadingStatusTests : IDisposable {
    private const int User = 1;
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private sealed class Clock(DateTime now) : TimeProvider { public override DateTimeOffset GetUtcNow() => new(now); }
    private int SeedChapter(int seriesId, decimal number, DateTime addedAt) {
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{number}.cbz", DateAdded = addedAt };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = seriesId, Number = number, ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }
    private void Read(int seriesId, int chapterId, DateTime at, bool watched = false) {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress { UserId = User, SeriesId = seriesId, ChapterId = chapterId, Completed = true, Watched = watched, PageCount = 20, PageIndex = 19, StartedAt = at, UpdatedAt = at, });
        db.SaveChanges();
    }
    private void SetStatus(int seriesId, ReadingStatus status, bool auto = false, DateTime? changedAt = null) {
        using var db = _db.NewContext();
        var row = db.UserSeriesStates.FirstOrDefault(s => s.UserId == User && s.SeriesId == seriesId);
        if (row is null) {
            row = new UserSeriesState { UserId = User, SeriesId = seriesId };
            db.UserSeriesStates.Add(row);
        }
        row.Status = status;
        row.StatusAuto = auto;
        row.StatusChangedAt = changedAt ?? Now;
        row.UpdatedAt = Now;
        db.SaveChanges();
    }
    private UserSeriesState? State(int seriesId) { return _db.Query(db => db.UserSeriesStates.AsNoTracking().FirstOrDefault(s => s.UserId == User && s.SeriesId == seriesId));}
    [Fact] public void A_first_read_creates_the_row_as_Reading() { var series = _db.SeedSeries("Berserk"); Read(series, SeedChapter(series, 1, Now), Now); var state = State(series); NotNull(state); Equal(ReadingStatus.Reading, state.Status); False(state.StatusAuto); }
    [Fact] public void A_read_brings_a_dropped_series_back_to_Reading_and_keeps_the_rest_of_the_row() {
        var series = _db.SeedSeries("Berserk");
        SetStatus(series, ReadingStatus.Dropped);
        _db.Do(db => db.UserSeriesStates.Single(s => s.SeriesId == series).Rating = 8);
        Read(series, SeedChapter(series, 1, Now), Now);
        var state = State(series)!;
        Equal(ReadingStatus.Reading, state.Status);
        Equal(8, state.Rating);
    }
    [Fact] public void A_watched_tick_is_not_a_read() { var series = _db.SeedSeries("Berserk"); Read(series, SeedChapter(series, 1, Now), Now, watched: true); Null(State(series)); }
    [Fact] public void Re_saving_a_completed_chapter_or_marking_it_unread_leaves_the_status_alone() {
        var series = _db.SeedSeries("Berserk");
        var chapter = SeedChapter(series, 1, Now);
        Read(series, chapter, Now);
        SetStatus(series, ReadingStatus.Dropped);
        _db.Do(db =>
{
var row = db.ChapterProgress.Single(p => p.ChapterId == chapter); row.ReadSeconds = 30; db.SaveChanges(); row.Completed = false; row.PageIndex = 0; row.UnreadAt = Now;
});
        Equal(ReadingStatus.Dropped, State(series)!.Status);
    }
    [Fact] public void Completing_a_watched_chapter_is_a_read() {
        var series = _db.SeedSeries("Berserk");
        var chapter = SeedChapter(series, 1, Now);
        Read(series, chapter, Now, watched: true);
        SetStatus(series, ReadingStatus.OnHold);
        _db.Do(db => db.ChapterProgress.Single(p => p.ChapterId == chapter).Watched = false);
        Equal(ReadingStatus.Reading, State(series)!.Status);
    }
    [Fact] public async Task Setting_a_status_reports_only_the_series_that_changed() {
        var a = _db.SeedSeries("A");
        var b = _db.SeedSeries("B");
        SetStatus(a, ReadingStatus.Dropped);
        using var db = _db.NewContext();
        Equal([b], await new ReadingStatusService(db).SetAsync(User, [a, b], ReadingStatus.Dropped, auto: false, default));
        Equal(ReadingStatus.Dropped, State(b)!.Status);
    }
    [Fact] public async Task Setting_plan_to_read_manually_records_interaction_without_reporting_a_status_change() {
        var a = _db.SeedSeries("A");
        var b = _db.SeedSeries("B");
        using var db = _db.NewContext();
        var manualChanged = await new ReadingStatusService(db).SetAsync(User, [a], ReadingStatus.PlanToRead, auto: false, default);
        var autoChanged = await new ReadingStatusService(db).SetAsync(User, [b], ReadingStatus.PlanToRead, auto: true, default);
        Empty(manualChanged);
        var stateA = State(a);
        NotNull(stateA);
        Equal(ReadingStatus.PlanToRead, stateA.Status);
        False(stateA.StatusAuto);
        NotNull(stateA.StatusChangedAt);
        Empty(autoChanged);
        Null(State(b));
    }
    private (ReadingStatusAutoService Service, List<(ReadingStatus Status, int[] Ids)> Pushed) Rules() {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped<ContinueReadingService>();
        services.AddScoped<ReadingStatusService>();
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var pushed = new List<(ReadingStatus, int[])>();
        var service = new ReadingStatusAutoService(scopes, null!, new Clock(Now), NullLogger<ReadingStatusAutoService>.Instance) { QueuePush = (_, series, status) => pushed.Add((status, [.. series.Select(s => s.Id)])), };
        return (service, pushed);
    }
    private int SeedIdle(string title, DateTime readAt, DateTime waitingSince) { var series = _db.SeedSeries(title); var first = SeedChapter(series, 1, readAt.AddDays(-1)); SeedChapter(series, 2, waitingSince); Read(series, first, readAt); SetStatus(series, ReadingStatus.Reading, changedAt: readAt); return series; }
    [Fact] public async Task Hold_rule_pauses_a_series_left_unread_past_the_limit() {
        var idle = SeedIdle("Idle", Now.AddDays(-40), Now.AddDays(-50));
        var recent = SeedIdle("Recent", Now.AddDays(-10), Now.AddDays(-50));
        var (rules, pushed) = Rules();
        var (held, dropped) = await rules.RunForUserAsync(User, holdDays: 30, dropDays: null, default);
        Equal([idle], held);
        Empty(dropped);
        var state = State(idle)!;
        Equal(ReadingStatus.OnHold, state.Status);
        True(state.StatusAuto);
        Equal(ReadingStatus.Reading, State(recent)!.Status);
        var push = Single(pushed);
        Equal(ReadingStatus.OnHold, push.Status);
        Equal([idle], push.Ids);
    }
    [Fact] public async Task A_caught_up_series_is_left_alone() {
        var series = _db.SeedSeries("Caught up");
        var only = SeedChapter(series, 1, Now.AddDays(-200));
        Read(series, only, Now.AddDays(-100));
        var (rules, _) = Rules();
        var (held, dropped) = await rules.RunForUserAsync(User, holdDays: 30, dropDays: 60, default);
        Empty(held);
        Empty(dropped);
        Equal(ReadingStatus.Reading, State(series)!.Status);
    }
    [Fact] public async Task The_clock_starts_when_the_next_chapter_arrives() { var series = SeedIdle("Weekly", Now.AddDays(-120), Now.AddDays(-5)); var (rules, _) = Rules(); var (held, _) = await rules.RunForUserAsync(User, holdDays: 30, dropDays: null, default); Empty(held); }
    [Fact] public async Task Drop_rule_moves_an_auto_hold_on_but_not_a_hand_set_one() {
        var autoHeld = SeedIdle("Auto", Now.AddDays(-100), Now.AddDays(-110));
        var handHeld = SeedIdle("Hand", Now.AddDays(-100), Now.AddDays(-110));
        SetStatus(autoHeld, ReadingStatus.OnHold, auto: true, changedAt: Now.AddDays(-70));
        SetStatus(handHeld, ReadingStatus.OnHold, auto: false, changedAt: Now.AddDays(-95));
        var (rules, _) = Rules();
        var (_, dropped) = await rules.RunForUserAsync(User, holdDays: 30, dropDays: 90, default);
        Equal([autoHeld], dropped);
        Equal(ReadingStatus.Dropped, State(autoHeld)!.Status);
        Equal(ReadingStatus.OnHold, State(handHeld)!.Status);
    }
    [Fact] public async Task Setting_Reading_by_hand_restarts_the_clock() {
        var series = SeedIdle("Back on", Now.AddDays(-100), Now.AddDays(-110));
        SetStatus(series, ReadingStatus.Reading, changedAt: Now.AddDays(-3));
        var (rules, _) = Rules();
        var (held, dropped) = await rules.RunForUserAsync(User, holdDays: 30, dropDays: 90, default);
        Empty(held);
        Empty(dropped);
    }
    [Fact] public async Task An_auto_hold_keeps_counting_from_the_change_made_by_hand_before_it() {
        var heldYesterday = SeedIdle("Yesterday", Now.AddDays(-131), Now.AddDays(-132));
        var heldLongAgo = SeedIdle("Long ago", Now.AddDays(-191), Now.AddDays(-192));
        SetStatus(heldYesterday, ReadingStatus.OnHold, auto: true, changedAt: Now.AddDays(-1));
        SetStatus(heldLongAgo, ReadingStatus.OnHold, auto: true, changedAt: Now.AddDays(-61));
        var (rules, _) = Rules();
        var (_, dropped) = await rules.RunForUserAsync(User, holdDays: 30, dropDays: 90, default);
        Equal([heldLongAgo], dropped);
        Equal(ReadingStatus.OnHold, State(heldYesterday)!.Status);
    }
    [Fact] public async Task On_hold_and_dropped_series_leave_the_reading_rail_until_the_next_read() {
        var reading = SeedIdle("Reading", Now.AddDays(-1), Now.AddDays(-2));
        var held = SeedIdle("Held", Now.AddDays(-1), Now.AddDays(-2));
        var dropped = SeedIdle("Dropped", Now.AddDays(-1), Now.AddDays(-2));
        SetStatus(held, ReadingStatus.OnHold);
        SetStatus(dropped, ReadingStatus.Dropped);
        Equal([reading], await RailAsync());
        SeedChapter(dropped, 3, Now);
        _db.Do(db =>
{
var chapter2 = db.Chapters.Single(c => c.SeriesId == dropped && c.Number == 2).Id;
            db.ChapterProgress.Add(new ChapterProgress { UserId = User, SeriesId = dropped, ChapterId = chapter2, PageIndex = 3, PageCount = 20, StartedAt = Now, UpdatedAt = Now, });
});
        Contains(dropped, await RailAsync());
        DoesNotContain(held, await RailAsync());
    }
    private async Task<List<int>> RailAsync() {
        var context = _db.NewContext(User);
        var paths = new Maki.Api.Configuration.AppPaths(Combine(GetTempPath(), "maki-tests", "reading-status-accents"));
        var covers = new CoverService(null!, paths, new FakeAppSettings(), NullLogger<CoverService>.Instance);
        var controller = new HomeController(context, new ContinueReadingService(context), new CoverAccentCache(covers, NullLogger<CoverAccentCache>.Instance));
        var response = Ok<HomeReadingResponse>(await controller.Reading(ct: CancellationToken.None));
        return [.. response.ContinueReading.Select(i => i.SeriesId)];
    }
}
