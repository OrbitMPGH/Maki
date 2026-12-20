namespace Maki.Api.Tests;
public class HealthTransitionTests {
    [Fact] public void Connectivity_requires_two_failures_and_persisted_state_survives_restart() {
        var row = new HealthCheckRecord();
        False(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow));
        True(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow));
        var restored = JsonSerializer.Deserialize<HealthCheckRecord>(JsonSerializer.Serialize(row))!;
        False(HealthTransitions.Observe(restored, "error", true, DateTime.UtcNow));
        True(HealthTransitions.Observe(restored, "healthy", true, DateTime.UtcNow));
        False(HealthTransitions.Observe(restored, "healthy", true, DateTime.UtcNow));
    }
    [Fact] public void Transient_failure_has_no_recovery_notification() { var row = new HealthCheckRecord(); False(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow)); False(HealthTransitions.Observe(row, "healthy", true, DateTime.UtcNow)); False(HealthTransitions.Observe(row, "error", true, DateTime.UtcNow)); }
    [Fact] public void A_pending_check_never_announces_and_is_not_an_issue() {
        var row = new HealthCheckRecord { Status = "healthy", NotifiedStatus = "healthy" };
        False(HealthTransitions.Observe(row, "pending", false, DateTime.UtcNow));
        False(HealthTransitions.Observe(row, "healthy", false, DateTime.UtcNow));
        False(HealthTransitions.IsIssue("pending"));
    }
    [Fact] public void Acknowledging_takes_a_check_off_the_header_badge() {
        var wants = HealthTransitions.Unattended.Compile();
        True(wants(new HealthCheckRecord { Status = "warning" }));
        False(wants(new HealthCheckRecord { Status = "warning", Acknowledged = true }));
        False(wants(new HealthCheckRecord { Status = "healthy" }));
    }
    [Fact] public void Escalation_reopens_acknowledgement_without_repeating_standing_issue() {
        var row = new HealthCheckRecord();
        True(HealthTransitions.Observe(row, "warning", false, DateTime.UtcNow));
        row.Acknowledged = true;
        False(HealthTransitions.Observe(row, "warning", false, DateTime.UtcNow));
        True(row.Acknowledged);
        True(HealthTransitions.Observe(row, "error", false, DateTime.UtcNow));
        False(row.Acknowledged);
    }
}
