using Maki.Api.Services;
using Maki.Core.Entities;
using System.Text.Json;
namespace Maki.Api.Tests;
public class HealthTransitionTests
{
    [Fact]
    public void Connectivity_requires_two_failures_and_persisted_state_survives_restart()
    {
        var row = new HealthCheckRecord();
        Assert.False(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow));
        Assert.True(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow));
        var restored = JsonSerializer.Deserialize<HealthCheckRecord>(JsonSerializer.Serialize(row))!;
        Assert.False(HealthTransitions.Observe(restored, "error", true, DateTime.UtcNow));
        Assert.True(HealthTransitions.Observe(restored, "healthy", true, DateTime.UtcNow));
        Assert.False(HealthTransitions.Observe(restored, "healthy", true, DateTime.UtcNow));
    }
    [Fact]
    public void Transient_failure_has_no_recovery_notification()
    {
        var row = new HealthCheckRecord();
        Assert.False(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow));
        Assert.False(HealthTransitions.Observe(row, "healthy", true, DateTime.UtcNow));
        Assert.False(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow));
    }
    [Fact]
    public void A_pending_check_never_announces_and_is_not_an_issue()
    {
        var row = new HealthCheckRecord { Status = "healthy", NotifiedStatus = "healthy" };
        Assert.False(HealthTransitions.Observe(row, "pending", false, DateTime.UtcNow));
        Assert.False(HealthTransitions.Observe(row, "healthy", false, DateTime.UtcNow));
        Assert.False(HealthTransitions.IsIssue("pending"));
    }
    [Fact]
    public void Acknowledging_takes_a_check_off_the_header_badge()
    {
        var wants = HealthTransitions.Unattended.Compile();
        Assert.True(wants(new HealthCheckRecord { Status = "warning" }));
        Assert.False(wants(new HealthCheckRecord { Status = "warning", Acknowledged = true }));
        Assert.False(wants(new HealthCheckRecord { Status = "healthy" }));
    }
    [Fact]
    public void Escalation_reopens_acknowledgement_without_repeating_standing_issue()
    {
        var row = new HealthCheckRecord();
        Assert.True(HealthTransitions.Observe(row, "warning", false, DateTime.UtcNow));
        row.Acknowledged = true;
        Assert.False(HealthTransitions.Observe(row, "warning", false, DateTime.UtcNow));
        Assert.True(row.Acknowledged);
        Assert.True(HealthTransitions.Observe(row, "error", false, DateTime.UtcNow));
        Assert.False(row.Acknowledged);
    }

    private static readonly DateTime Hidden = new(2026, 12, 26, 9, 0, 0, DateTimeKind.Utc);

    private static HealthCheckRecord HiddenRow(string how, string status)
    {
        var row = new HealthCheckRecord { Id = "disk:c", Status = status, NotifiedStatus = status, ChangedAt = Hidden.AddDays(-3) };
        HealthTransitions.Hide(row, how, Hidden);
        return row;
    }

    /// <summary>What each way of hiding does with the next look, a minute later unless days are given.</summary>
    [Theory]
    // The same or a milder problem.
    [InlineData("worse", "error", "error", 0, true)]
    [InlineData("worse", "error", "warning", 0, true)]
    [InlineData("worse", "error", "error", 400, true)]
    [InlineData("week", "error", "error", 6, true)]
    [InlineData("week", "error", "warning", 0, true)]
    [InlineData("good", "error", "error", 400, true)]
    [InlineData("good", "error", "warning", 0, true)]
    // Out of reach is as bad as an error, in both directions.
    [InlineData("worse", "error", "unavailable", 0, true)]
    [InlineData("worse", "unavailable", "error", 0, true)]
    [InlineData("week", "unavailable", "error", 0, true)]
    // Solved.
    [InlineData("worse", "error", "healthy", 0, false)]
    [InlineData("worse", "warning", "pending", 0, false)]
    [InlineData("week", "error", "healthy", 0, false)]
    [InlineData("good", "error", "healthy", 0, true)]
    // Worse.
    [InlineData("worse", "warning", "error", 0, false)]
    [InlineData("worse", "warning", "unavailable", 0, false)]
    [InlineData("week", "warning", "error", 0, false)]
    [InlineData("good", "warning", "error", 0, true)]
    // The week is over.
    [InlineData("week", "error", "error", 7, false)]
    [InlineData("week", "error", "warning", 7, false)]
    [InlineData("good", "error", "error", 7, true)]
    public void A_hidden_check_stays_hidden_only_as_long_as_was_asked(string how, string was, string next, int days, bool hidden)
    {
        var row = HiddenRow(how, was);

        HealthTransitions.Observe(row, next, false, Hidden.AddDays(days).AddMinutes(1));

        Assert.Equal(hidden, row.Acknowledged);
        Assert.Equal(next, row.Status);
        Assert.Equal(was != next, row.ChangedAt == Hidden.AddDays(days).AddMinutes(1));
        if (hidden) return;
        Assert.Null(row.HiddenFor);
        Assert.Null(row.HiddenStatus);
        Assert.Null(row.HiddenUntil);
    }

    [Theory]
    [InlineData("worse", false)]
    [InlineData("week", false)]
    [InlineData("good", true)]
    public void A_problem_that_was_solved_is_a_new_one_when_it_returns(string how, bool hidden)
    {
        var row = HiddenRow(how, "error");
        HealthTransitions.Observe(row, "healthy", false, Hidden.AddHours(1));
        HealthTransitions.Observe(row, "error", false, Hidden.AddHours(2));
        Assert.Equal(hidden, row.Acknowledged);
    }

    [Fact]
    public void Worse_is_measured_from_the_day_it_was_hidden()
    {
        // Eased off and came back to what was hidden: still not worse.
        var row = HiddenRow("worse", "error");
        HealthTransitions.Observe(row, "warning", false, Hidden.AddHours(1));
        HealthTransitions.Observe(row, "error", false, Hidden.AddHours(2));
        Assert.True(row.Acknowledged);

        // Hidden as a warning while a check run that had already found an error was still going.
        var raced = HiddenRow("worse", "warning");
        raced.Status = "error";
        HealthTransitions.Observe(raced, "error", false, Hidden.AddHours(1));
        Assert.False(raced.Acknowledged);
    }

    [Fact]
    public void A_check_hidden_before_there_was_a_choice_counts_as_until_it_gets_worse()
    {
        HealthCheckRecord Old(string status) => new() { Status = status, NotifiedStatus = status, Acknowledged = true };

        var same = Old("warning");
        HealthTransitions.Observe(same, "warning", false, Hidden.AddDays(90));
        Assert.True(same.Acknowledged);
        HealthTransitions.Observe(same, "error", false, Hidden.AddDays(91));
        Assert.False(same.Acknowledged);

        var milder = Old("error");
        HealthTransitions.Observe(milder, "warning", false, Hidden);
        Assert.True(milder.Acknowledged);
        HealthTransitions.Observe(milder, "error", false, Hidden);
        Assert.True(milder.Acknowledged);
        HealthTransitions.Observe(milder, "healthy", false, Hidden);
        Assert.False(milder.Acknowledged);
    }

    [Fact]
    public void Bringing_back_a_week_never_makes_it_longer()
    {
        var row = new HealthCheckRecord { Status = "error" };
        HealthTransitions.Hide(row, "week", Hidden, Hidden.AddDays(2));
        Assert.Equal(Hidden.AddDays(2), row.HiddenUntil);
        HealthTransitions.Hide(row, "week", Hidden, Hidden.AddDays(30));
        Assert.Equal(Hidden.AddDays(7), row.HiddenUntil);
        HealthTransitions.Hide(row, "worse", Hidden, Hidden.AddDays(2));
        Assert.Null(row.HiddenUntil);
    }
}
