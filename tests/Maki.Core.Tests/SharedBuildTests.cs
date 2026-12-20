using Maki.Core;
namespace Maki.Core.Tests;
public class SharedBuildTests {
    private static readonly TimeSpan Timeout = Secs(10);
    [Fact] public async Task A_cancelled_waiter_leaves_the_build_running_for_the_next_one() {
        var builds = new SharedBuild<string>();
        var started = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var runs = 0;
        string Build() { Interlocked.Increment(ref runs); started.Set(); release.Wait(Timeout); return "built"; }
        using var cts = new CancellationTokenSource();
        var first = builds.Join(Build).WaitAsync(cts.Token);
        True(started.Wait(Timeout));
        cts.Cancel();
        await ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = builds.Join(Build);
        release.Set();
        Equal("built", await second.WaitAsync(Timeout));
        Equal(1, runs);
        False(builds.IsRunning);
    }
    [Fact] public async Task A_failed_build_reaches_its_waiters_and_the_next_join_starts_again() {
        var builds = new SharedBuild<string>();
        await ThrowsAsync<InvalidOperationException>(() => builds.Join(() => throw new InvalidOperationException()).WaitAsync(Timeout));
        False(builds.IsRunning);
        Equal("again", await builds.Join(() => "again").WaitAsync(Timeout));
    }
    [Fact] public async Task Drain_waits_for_the_running_build_and_swallows_its_failure() {
        var builds = new SharedBuild<string>();
        var release = new ManualResetEventSlim();
        _ = builds.Join(() => { release.Wait(Timeout); throw new InvalidOperationException(); });
        var drain = builds.DrainAsync();
        False(drain.IsCompleted);
        release.Set();
        await drain.WaitAsync(Timeout);
        False(builds.IsRunning);
    }
}
