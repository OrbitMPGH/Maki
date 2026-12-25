using Maki.Api.Services;
using Maki.Core.Entities;

namespace Maki.Api.Tests;

public class SourceDiscoveryScheduleTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Fixed(double value) : Random
    {
        public override double NextDouble() => value;
    }

    private static readonly Random Middle = new Fixed(0.5);

    [Theory]
    [InlineData(1, 14)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(4, 90)]
    [InlineData(9, 90)]
    public void Each_miss_waits_longer_up_to_ninety_days(int streak, int days)
    {
        var state = new SourceSearchState { NoMatchStreak = streak - 1 };

        SourceDiscoverySchedule.Record(state, SourceSearchOutcome.NoMatch, young: false, Now, Middle);

        Assert.Equal(streak, state.NoMatchStreak);
        Assert.Equal(Now.AddDays(days), state.NextSearchAt);
        Assert.Equal(Now, state.LastAttemptAt);
    }

    [Fact]
    public void A_young_series_waits_half_as_long()
    {
        var state = new SourceSearchState();

        SourceDiscoverySchedule.Record(state, SourceSearchOutcome.NearMiss, young: true, Now, Middle);

        Assert.Equal(Now.AddDays(7), state.NextSearchAt);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 7)]
    [InlineData(8, 7)]
    public void A_failure_retries_within_a_week_and_leaves_the_miss_streak(int streak, int days)
    {
        var state = new SourceSearchState { NoMatchStreak = 2, FailureStreak = streak - 1 };

        SourceDiscoverySchedule.Record(state, SourceSearchOutcome.Failed, young: true, Now, Middle);

        Assert.Equal(Now.AddDays(days), state.NextSearchAt);
        Assert.Equal(2, state.NoMatchStreak);
        Assert.Equal(streak, state.FailureStreak);
    }

    [Fact]
    public void An_answer_clears_the_failure_streak()
    {
        var state = new SourceSearchState { FailureStreak = 3 };

        SourceDiscoverySchedule.Record(state, SourceSearchOutcome.NoMatch, young: false, Now, Middle);

        Assert.Equal(0, state.FailureStreak);
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(0.999999, 1.2)]
    public void Jitter_stays_within_a_fifth_either_way(double roll, double factor)
    {
        var wait = SourceDiscoverySchedule.Jittered(TimeSpan.FromDays(10), new Fixed(roll));

        Assert.Equal(10 * factor, wait.TotalDays, 3);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(6, true)]
    public void The_first_search_and_every_third_recheck_run_every_fallback(int? streak, bool full) =>
        Assert.Equal(full, SourceDiscoverySchedule.RunsFullSearch(
            streak is { } s ? new SourceSearchState { NoMatchStreak = s } : null));

    [Fact]
    public void A_series_is_young_by_add_date_or_start_year()
    {
        Assert.True(SourceDiscoverySchedule.IsYoung(new Series { Added = Now.AddDays(-30) }, Now));
        Assert.True(SourceDiscoverySchedule.IsYoung(new Series { Added = Now.AddYears(-3), Year = 2025 }, Now));
        Assert.False(SourceDiscoverySchedule.IsYoung(new Series { Added = Now.AddYears(-3), Year = 2019 }, Now));
    }
}
