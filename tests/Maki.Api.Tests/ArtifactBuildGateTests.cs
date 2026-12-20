namespace Maki.Api.Tests;
public class ArtifactBuildGateTests {
    private static ArtifactBuildGate Gate() => new(NullLogger<ArtifactBuildGate>.Instance);
    [Fact] public async Task SecondCallerWaitsForTheFirstToFinish() {
        var gate = Gate();
        var first = await gate.EnterAsync("first", default);
        var second = gate.EnterAsync("second", default);
        False(second.IsCompleted);
        first.Dispose();
        var lease = await second.WaitAsync(Secs(5));
        lease.Dispose();
    }
    [Fact] public async Task DisposingTwiceDoesNotWidenTheGate() {
        var gate = Gate();
        var lease = await gate.EnterAsync("first", default);
        lease.Dispose();
        lease.Dispose();
        var held = await gate.EnterAsync("second", default);
        var third = gate.EnterAsync("third", default);
        False(third.IsCompleted);
        held.Dispose();
        (await third.WaitAsync(Secs(5))).Dispose();
    }
    [Fact] public async Task CancellingAWaitLeavesTheGateUsable() {
        var gate = Gate();
        var held = await gate.EnterAsync("holder", default);
        using var cts = new CancellationTokenSource();
        var waiting = gate.EnterAsync("cancelled", cts.Token);
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        held.Dispose();
        var next = await gate.EnterAsync("next", default);
        next.Dispose();
    }
    [Fact] public async Task ABuildCollectsOnceItIsTheLastInTheQueue() { var gate = Gate(); var lease = await gate.EnterAsync("build", default); lease.MarkBuilt(); lease.Dispose(); Equal(1, gate.Collections); (await gate.EnterAsync("check", default)).Dispose(); Equal(1, gate.Collections); }
    [Fact] public async Task ABuildFollowedByAWaitingCheckStillCollectsAtTheEnd() {
        var gate = Gate();
        var build = await gate.EnterAsync("build", default);
        var check = gate.EnterAsync("check", default);
        build.MarkBuilt();
        build.Dispose();
        Equal(0, gate.Collections);
        (await check.WaitAsync(Secs(5))).Dispose();
        Equal(1, gate.Collections);
    }
    [Fact] public async Task IdleWaitCompletesAtOnceWhenNothingHoldsTheGate() { await Gate().WaitUntilIdleAsync(default).WaitAsync(Secs(5)); }
    [Fact] public async Task IdleWaitHoldsUntilTheLastQueuedBuildIsDone() {
        var gate = Gate();
        var first = await gate.EnterAsync("first", default);
        var second = gate.EnterAsync("second", default);
        var idle = gate.WaitUntilIdleAsync(default);
        False(idle.IsCompleted);
        first.Dispose();
        var lease = await second.WaitAsync(Secs(5));
        await Task.Delay(50);
        False(idle.IsCompleted);
        lease.Dispose();
        await idle.WaitAsync(Secs(5));
    }
    [Fact] public async Task PageConversionWorker_waits_while_foreground_upscaling_is_active() {
        var queue = new UpscaleQueue();
        var slice = new ReaderService.PageSlice(1, 1, "a.cbz", 1, ["001.png"], 0, 1, 1);
        var key = new UpscaleWorkKey(1, slice.ArchiveVersion, 0, "span-s");
        queue.Replace(1, 1, "span-s", [new(key, new(1, 0), slice)]);
        var worker = new PageConversionWorker(null!, null!, NullLogger<PageConversionWorker>.Instance, upscaleQueue: queue) { QuietPoll = Ms(20), };
        var wait = worker.WaitForQuietAsync(default);
        await Task.Delay(80);
        False(wait.IsCompleted);
        queue.Cancel(1);
        await wait.WaitAsync(Secs(5));
    }
}
