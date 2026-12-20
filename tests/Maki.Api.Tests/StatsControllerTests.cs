namespace Maki.Api.Tests;
public class StatsControllerTests {
    private static StatsController Controller() => new(Loc, null!, null!, null!, null!, new UserViewResolver(new TestCurrentUser(1)));
    [Fact] public async Task Activity_rejects_a_date_at_the_bottom_of_the_calendar() {
        var result = await Controller().Activity(DateOnly.MinValue, new DateOnly(2026, 1, 1), utcOffsetMinutes: 60, userId: null, default);
        var bad = BadReq(result);
        Equal("error.stats.dateOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }
    [Fact] public async Task Activity_rejects_an_offset_that_would_overflow_math_abs() {
        var result = await Controller().Activity(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2), utcOffsetMinutes: int.MinValue, userId: null, default);
        var bad = BadReq(result);
        Equal("error.stats.utcOffsetOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }
    [Fact]
    public async Task Years_rejects_an_offset_that_would_overflow_math_abs() { var result = await Controller().Years(utcOffsetMinutes: int.MinValue, userId: null, default); var bad = BadReq(result); Equal("error.stats.utcOffsetOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value)); }
}
