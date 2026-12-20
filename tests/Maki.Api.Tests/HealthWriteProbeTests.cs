namespace Maki.Api.Tests;
public class HealthWriteProbeTests {
    private static readonly DateTime Now = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
    [Fact] public void A_directory_that_passed_is_not_probed_again_until_the_interval_ends() {
        var probe = new HealthWriteProbe();
        True(probe.WriteDue("/library", Now));
        probe.RecordWrite("/library", true, Now);
        False(probe.WriteDue("/library", Now.AddMinutes(15)));
        False(probe.WriteDue("/library", Now + HealthWriteProbe.WriteInterval - Secs(1)));
        True(probe.WriteDue("/library", Now + HealthWriteProbe.WriteInterval));
        True(probe.WriteDue("/other", Now.AddMinutes(15)));
    }
    [Fact] public void A_failed_directory_is_probed_on_every_tick() { var probe = new HealthWriteProbe(); probe.RecordWrite("/library", true, Now); probe.RecordWrite("/library", false, Now.AddMinutes(15)); True(probe.WriteDue("/library", Now.AddMinutes(30))); }
    [Fact] public void Expire_forces_the_next_probe() { var probe = new HealthWriteProbe(); probe.RecordWrite("/library", true, Now); probe.RecordStaging(1, "0:0:/library", 0, Now); probe.Expire(); True(probe.WriteDue("/library", Now.AddMinutes(15))); Null(probe.CachedStaging(1, "0:0:/library", false, Now.AddMinutes(15))); }
    [Fact] public void A_clock_moved_back_probes_again() { var probe = new HealthWriteProbe(); probe.RecordWrite("/library", true, Now); True(probe.WriteDue("/library", Now.AddHours(-1))); }
    [Fact] public void Staging_is_measured_again_while_an_operation_runs_or_after_the_operations_change() {
        var probe = new HealthWriteProbe();
        Null(probe.CachedStaging(1, "2:0:/library", false, Now));
        probe.RecordStaging(1, "2:0:/library", 4096, Now);
        Equal(4096, probe.CachedStaging(1, "2:0:/library", false, Now.AddMinutes(15)));
        Null(probe.CachedStaging(1, "2:0:/library", true, Now.AddMinutes(15)));
        Null(probe.CachedStaging(1, "3:1:/library", false, Now.AddMinutes(15)));
        Null(probe.CachedStaging(1, "2:0:/library", false, Now + HealthWriteProbe.StagingInterval));
        Null(probe.CachedStaging(2, "2:0:/library", false, Now.AddMinutes(15)));
    }
    [Fact] public void An_unreadable_staging_folder_is_not_remembered() { var probe = new HealthWriteProbe(); probe.RecordStaging(1, "0:0:/library", 10, Now); probe.RecordStaging(1, "0:0:/library", null, Now.AddMinutes(15)); Null(probe.CachedStaging(1, "0:0:/library", false, Now.AddMinutes(30))); }
}
