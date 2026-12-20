namespace Maki.Api.Tests;
public sealed class ReadingSessionServiceTests : IDisposable {
    private static readonly DateTime T0 = new(2026, 9, 1, 20, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    private readonly int _user;
    private readonly int _series;
    public ReadingSessionServiceTests() { _user = _db.SeedUser("sitter"); _series = _db.SeedSeries("Reading session"); }
    public void Dispose() => _db.Dispose();
    private async Task Record(int userId, int seconds, DateTime now, bool completed = false, int? scopeUser = null) {
        await using var db = scopeUser is { } s ? _db.NewContext(s) : _db.NewContext(userId);
        await new ReadingSessionService(db).RecordAsync(userId, db.Series.Find(_series)!, seconds, completed, now, default);
    }
    private List<ReadingSession> Sessions(int userId) { return _db.Query(db => db.ReadingSessions.Where(s => s.UserId == userId).OrderBy(s => s.StartedAt).ToList());}
    [Fact] public async Task AReportWithinTheGapExtendsTheSitting() { await Record(_user, 60, T0); await Record(_user, 60, T0.AddMinutes(9).AddSeconds(60)); var session = Single(Sessions(_user)); Equal(T0.AddSeconds(-60), session.StartedAt); Equal(T0.AddMinutes(10), session.EndedAt); Equal(120, session.ActiveSeconds); }
    [Fact] public async Task AReportPastTheGapStartsANewSitting() { await Record(_user, 60, T0); await Record(_user, 60, T0.AddMinutes(ReadingSessionService.GapMinutes + 1).AddSeconds(60)); var sessions = Sessions(_user); Equal(2, sessions.Count); Equal(60, sessions[1].ActiveSeconds); Equal(T0.AddMinutes(11), sessions[1].StartedAt); }
    [Fact] public async Task CompletionsCountOnTheSitting() {
        await Record(_user, 60, T0, completed: true);
        await Record(_user, 60, T0.AddMinutes(1), completed: false);
        await Record(_user, 60, T0.AddMinutes(2), completed: true);
        await Record(_user, 0, T0.AddMinutes(3), completed: true);
        var session = Single(Sessions(_user));
        Equal(3, session.ChaptersCompleted);
        Equal(180, session.ActiveSeconds);
    }
    [Fact] public async Task AnOverlappingReportPullsTheStartEarlier() {
        await Record(_user, 60, T0);
        await Record(_user, 600, T0.AddSeconds(-60));
        var session = Single(Sessions(_user));
        Equal(T0.AddSeconds(-660), session.StartedAt);
        Equal(T0, session.EndedAt);
        Equal(660, session.ActiveSeconds);
        True(session.ActiveSeconds <= (session.EndedAt - session.StartedAt).TotalSeconds);
    }
    [Fact] public async Task AZeroSecondCompletionWithNoNearbySittingIsDropped() { await Record(_user, 0, T0, completed: true); Empty(Sessions(_user)); }
    [Fact] public async Task UsersNeverShareASitting() { var other = _db.SeedUser("other"); await Record(_user, 60, T0); await Record(other, 60, T0.AddMinutes(1)); Equal(60, Single(Sessions(_user)).ActiveSeconds); Equal(60, Single(Sessions(other)).ActiveSeconds); }
    [Fact] public async Task RecordsForTheTargetUserUnderAnotherUsersScope() { var other = _db.SeedUser("other"); await Record(_user, 60, T0); await Record(_user, 60, T0.AddMinutes(2), scopeUser: other); var session = Single(Sessions(_user)); Equal(120, session.ActiveSeconds); Empty(Sessions(other)); }
    [Fact] public async Task AReportOlderThanTheLatestSittingByMoreThanTheGapStartsItsOwn() {
        await Record(_user, 60, T0);
        await Record(_user, 120, T0.AddHours(-3));
        var sessions = Sessions(_user);
        Equal(2, sessions.Count);
        Equal((T0.AddHours(-3).AddSeconds(-120), T0.AddHours(-3), 120), (sessions[0].StartedAt, sessions[0].EndedAt, sessions[0].ActiveSeconds));
        Equal((T0.AddSeconds(-60), T0, 60), (sessions[1].StartedAt, sessions[1].EndedAt, sessions[1].ActiveSeconds));
    }
    [Fact] public async Task AnOlderReportWithinTheGapBeforeTheSittingJoinsIt() { await Record(_user, 60, T0); await Record(_user, 60, T0.AddMinutes(-5)); var session = Single(Sessions(_user)); Equal(T0.AddMinutes(-6), session.StartedAt); Equal(T0, session.EndedAt); Equal(120, session.ActiveSeconds); }
    [Fact] public async Task AnOlderReportJoinsTheEarlierSittingItNeighbours() {
        await Record(_user, 60, T0.AddHours(-3));
        await Record(_user, 60, T0);
        await Record(_user, 60, T0.AddHours(-3).AddMinutes(2));
        var sessions = Sessions(_user);
        Equal(2, sessions.Count);
        Equal(120, sessions[0].ActiveSeconds);
        Equal(T0.AddHours(-3).AddMinutes(2), sessions[0].EndedAt);
        Equal(60, sessions[1].ActiveSeconds);
    }
}
