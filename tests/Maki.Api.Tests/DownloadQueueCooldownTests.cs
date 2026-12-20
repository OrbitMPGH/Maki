namespace Maki.Api.Tests;
public class DownloadQueueCooldownTests {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Source = "fake";
    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static (DownloadQueueService Queue, StoppedClock Clock) Build() { var clock = new StoppedClock(T0); return (new DownloadQueueService(null!, clock, null!, NullLogger<DownloadQueueService>.Instance), clock); }
    private static TimeSpan Incident(DownloadQueueService queue, StoppedClock clock) { var now = clock.Now.UtcDateTime; var until = queue.EnterRateLimitCooldown(Source, null); clock.Now = new DateTimeOffset(until, TimeSpan.Zero).AddSeconds(1); return until - now; }
    [Fact] public void First_Hit_Starts_A_Cooldown_Below_The_Ceiling() { var (queue, _) = Build(); var until = queue.EnterRateLimitCooldown(Source, null); var wait = until - T0.UtcDateTime; True(wait > TimeSpan.Zero); True(wait < DownloadQueueService.MaxCooldown); Equal(wait, queue.CooldownRemaining(Source)); }
    [Fact] public void Hit_During_Cooldown_Does_Not_Extend_Or_Escalate() {
        var (control, controlClock) = Build();
        Incident(control, controlClock);
        var secondIncident = Incident(control, controlClock);
        var (queue, clock) = Build();
        var first = queue.EnterRateLimitCooldown(Source, null);
        clock.Now = T0.AddSeconds(5);
        Equal(first, queue.EnterRateLimitCooldown(Source, null));
        clock.Now = new DateTimeOffset(first, TimeSpan.Zero).AddSeconds(1);
        Equal(clock.Now.UtcDateTime + secondIncident, queue.EnterRateLimitCooldown(Source, null));
    }
    [Fact] public void RetryAfter_Is_Honored_Even_During_A_Cooldown() { var (queue, clock) = Build(); queue.EnterRateLimitCooldown(Source, null); clock.Now = T0.AddSeconds(5); var until = queue.EnterRateLimitCooldown(Source, Mins(3)); Equal(clock.Now.UtcDateTime.AddMinutes(3), until); }
    [Fact] public void RetryAfter_Is_Capped_At_The_Ceiling() { var (queue, _) = Build(); var until = queue.EnterRateLimitCooldown(Source, DownloadQueueService.MaxCooldown + Hours(1)); Equal(T0.UtcDateTime + DownloadQueueService.MaxCooldown, until); }
    [Fact] public void Shorter_RetryAfter_Never_Shortens_An_Active_Cooldown() { var (queue, _) = Build(); var long_ = queue.EnterRateLimitCooldown(Source, Mins(10)); var short_ = queue.EnterRateLimitCooldown(Source, Mins(1)); Equal(long_, short_); }
    [Fact] public void Backoff_Escalation_Resets_After_A_Success() { var (queue, clock) = Build(); var first = Incident(queue, clock); Incident(queue, clock); True(Incident(queue, clock) > first); queue.ClearRateLimitBackoff(Source); Equal(first, Incident(queue, clock)); }
    [Fact] public void Escalation_Grows_Then_Holds_At_The_Ceiling() {
        var (queue, clock) = Build();
        var waits = Enumerable.Range(0, 12).Select(_ => Incident(queue, clock)).ToList();
        All(waits, w => True(w > TimeSpan.Zero && w <= DownloadQueueService.MaxCooldown));
        for (var i = 1; i < waits.Count; i++) {
            True(waits[i] >= waits[i - 1], $"wait {i} shrank");
            if (waits[i - 1] < DownloadQueueService.MaxCooldown) {
                True(waits[i] > waits[i - 1], $"wait {i} did not grow below the ceiling");
            }
        }
        Equal(DownloadQueueService.MaxCooldown, waits[^1]);
        True(waits[0] < DownloadQueueService.MaxCooldown);
    }
    [Fact] public void CooldownRemaining_Is_Zero_Once_The_Window_Passes() { var (queue, clock) = Build(); var until = queue.EnterRateLimitCooldown(Source, null); clock.Now = new DateTimeOffset(until, TimeSpan.Zero); Equal(TimeSpan.Zero, queue.CooldownRemaining(Source)); }
    [Fact] public void Cooldowns_Are_Independent_Per_Source() { var (queue, _) = Build(); queue.EnterRateLimitCooldown("a", null); True(queue.CooldownRemaining("a") > TimeSpan.Zero); Equal(TimeSpan.Zero, queue.CooldownRemaining("b")); }
}
