using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Security;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Tests;

public class StatsControllerTests
{
    private static StatsController Controller() => new(
        new TestLocalizer(), null!, null!, null!, null!, null!, null!, new TestCurrentUser(1),
        new UserViewResolver(new TestCurrentUser(1)));

    [Fact]
    public async Task Activity_rejects_a_date_at_the_bottom_of_the_calendar()
    {
        var result = await Controller().Activity(
            DateOnly.MinValue, new DateOnly(2026, 1, 1), utcOffsetMinutes: 60, userId: null, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("error.stats.dateOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }

    [Fact]
    public async Task Activity_rejects_an_offset_that_would_overflow_math_abs()
    {
        // Math.Abs(int.MinValue) throws OverflowException; the range check must not go through it.
        var result = await Controller().Activity(
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2),
            utcOffsetMinutes: int.MinValue, userId: null, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("error.stats.utcOffsetOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }

    [Fact]
    public async Task Years_rejects_an_offset_that_would_overflow_math_abs()
    {
        var result = await Controller().Years(utcOffsetMinutes: int.MinValue, userId: null, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("error.stats.utcOffsetOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1899)]
    [InlineData(10000)]
    public async Task Rewind_rejects_a_year_outside_the_calendar(int year)
    {
        var result = await Controller().Rewind(year, utcOffsetMinutes: 0, userId: null, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("error.stats.dateOutOfRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }

    [Fact]
    public async Task Rewind_of_somebody_else_needs_admin()
    {
        var limited = new TestCurrentUser(1, permissions: MakiPermission.None);
        var controller = new StatsController(
            new TestLocalizer(), null!, null!, null!, null!, null!, null!, limited, new UserViewResolver(limited));

        Assert.IsType<ForbidResult>(await controller.Rewind(2026, 0, userId: 2, CancellationToken.None));
    }

    [Fact]
    public async Task The_days_of_somebody_else_need_admin()
    {
        var limited = new TestCurrentUser(1, permissions: MakiPermission.None);
        var controller = new StatsController(
            new TestLocalizer(), null!, null!, null!, null!, null!, null!, limited, new UserViewResolver(limited));
        var day = new DateOnly(2026, 1, 1);

        Assert.IsType<ForbidResult>(await controller.Days(day, day, 0, userId: 2, CancellationToken.None));
        Assert.IsType<ForbidResult>(await controller.Day(day, 0, userId: 2, CancellationToken.None));
    }

    [Fact]
    public async Task Days_reject_a_range_that_ends_before_it_starts()
    {
        var result = await Controller().Days(
            new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 1), utcOffsetMinutes: 0, userId: null, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("error.stats.invalidDateRange", bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value));
    }
}
