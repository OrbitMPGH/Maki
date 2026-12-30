using Maki.Api.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Api.Tests;

/// <summary>
/// The gate exists to stop the startup schedule running several index builds at once, so the only
/// property that matters is that the second caller genuinely waits. Asserted directly rather than
/// through the jobs: the jobs download and scan gigabytes, and what is being pinned here is the
/// gate's own behaviour.
/// </summary>
public class ArtifactBuildGateTests
{
    private static ArtifactBuildGate Gate() => new(NullLogger<ArtifactBuildGate>.Instance);

    [Fact]
    public async Task SecondCallerWaitsForTheFirstToFinish()
    {
        var gate = Gate();
        var first = await gate.EnterAsync("first", CancellationToken.None);

        var second = gate.EnterAsync("second", CancellationToken.None);
        Assert.False(second.IsCompleted);

        first.Dispose();
        var lease = await second.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        lease.Dispose();
    }

    /// <summary>
    /// A job that disposes its lease and then unwinds through a catch could release twice, which
    /// would raise the semaphore's count and let two builds in at once from then on - the exact
    /// thing the gate exists to prevent, and silent when it happens.
    /// </summary>
    [Fact]
    public async Task DisposingTwiceDoesNotWidenTheGate()
    {
        var gate = Gate();
        var lease = await gate.EnterAsync("first", CancellationToken.None);
        lease.Dispose();
        lease.Dispose();

        var held = await gate.EnterAsync("second", CancellationToken.None);
        var third = gate.EnterAsync("third", CancellationToken.None);
        Assert.False(third.IsCompleted);

        held.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).Dispose();
    }

    [Fact]
    public async Task CancellingAWaitLeavesTheGateUsable()
    {
        var gate = Gate();
        var held = await gate.EnterAsync("holder", CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var waiting = gate.EnterAsync("cancelled", cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        held.Dispose();
        var next = await gate.EnterAsync("next", CancellationToken.None);
        next.Dispose();
    }

    [Fact]
    public async Task ABuildCollectsOnceItIsTheLastInTheQueue()
    {
        var gate = Gate();
        var lease = await gate.EnterAsync("build", CancellationToken.None);
        lease.MarkBuilt();
        lease.Dispose();
        Assert.Equal(1, gate.Collections);

        (await gate.EnterAsync("check", CancellationToken.None)).Dispose();
        Assert.Equal(1, gate.Collections);
    }

    [Fact]
    public async Task ABuildFollowedByAWaitingCheckStillCollectsAtTheEnd()
    {
        var gate = Gate();
        var build = await gate.EnterAsync("build", CancellationToken.None);
        var check = gate.EnterAsync("check", CancellationToken.None);
        build.MarkBuilt();
        build.Dispose();
        Assert.Equal(0, gate.Collections);

        (await check.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).Dispose();
        Assert.Equal(1, gate.Collections);
    }

    [Fact]
    public async Task IdleWaitCompletesAtOnceWhenNothingHoldsTheGate()
    {
        await Gate().WaitUntilIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task IdleWaitHoldsUntilTheLastQueuedBuildIsDone()
    {
        var gate = Gate();
        var first = await gate.EnterAsync("first", CancellationToken.None);
        var second = gate.EnterAsync("second", CancellationToken.None);

        var idle = gate.WaitUntilIdleAsync(CancellationToken.None);
        Assert.False(idle.IsCompleted);

        first.Dispose();
        var lease = await second.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await Task.Delay(50);
        Assert.False(idle.IsCompleted);

        lease.Dispose();
        await idle.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_search_gets_its_turn_at_once_or_not_at_all()
    {
        var gate = new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance);
        var job = await gate.EnterAsync("job", CancellationToken.None);
        Assert.Null(gate.TryEnter());
        job.Dispose();

        var turn = gate.TryEnter();
        Assert.NotNull(turn);
        Assert.False(gate.IsIdle);
        var next = gate.EnterAsync("next", CancellationToken.None);
        Assert.False(next.IsCompleted);

        turn.Dispose();
        (await next.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.True(gate.IsIdle);
    }

    [Fact]
    public async Task PageConversionWorker_waits_while_foreground_upscaling_is_active()
    {
        var queue = new Maki.Api.Services.Upscaling.UpscaleQueue();
        var slice = new Maki.Api.Services.ReaderService.PageSlice(1, 1, "a.cbz", 1, ["001.png"], 0, 1, 1);
        var key = new Maki.Api.Services.Upscaling.UpscaleWorkKey(1, slice.ArchiveVersion, 0, "span-s");
        queue.Replace(1, 1, "span-s", [new(key, new(1, 0), slice)]);

        var worker = new Maki.Api.Services.PageConversionWorker(
            null!, null!, NullLogger<Maki.Api.Services.PageConversionWorker>.Instance,
            upscaleQueue: queue)
        {
            QuietPoll = TimeSpan.FromMilliseconds(20),
        };

        var wait = worker.WaitForQuietAsync(CancellationToken.None);
        await Task.Delay(80);
        Assert.False(wait.IsCompleted);

        queue.Cancel(1);
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
