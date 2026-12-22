using Maki.Core.Scrobbling;

namespace Maki.Core.Tests;

/// <summary>
/// AniList, MAL and MangaBaka had no back-off: during an outage every pending series paid its full retries and
/// timeouts while the sync held its lock (bug hunt L02-04).
/// </summary>
public class TrackerCircuitTests
{
    [Fact]
    public async Task Calls_that_cannot_reach_the_tracker_take_it_out_after_the_threshold()
    {
        var circuit = new TrackerCircuit("AniList");
        var calls = 0;
        Task<int> Down()
        {
            calls++;
            throw new TrackerUnreachableException("connection refused");
        }

        for (var i = 1; i < TrackerCircuit.Threshold; i++)
        {
            await Assert.ThrowsAsync<TrackerUnreachableException>(() => circuit.RunAsync(Down));
        }

        await Assert.ThrowsAsync<TrackerBackOffException>(() => circuit.RunAsync(Down));
        await Assert.ThrowsAsync<TrackerBackOffException>(() => circuit.RunAsync(Down));
        Assert.Equal(TrackerCircuit.Threshold, calls);
    }

    [Fact]
    public async Task An_answer_from_the_tracker_starts_the_count_again()
    {
        var circuit = new TrackerCircuit("MAL");
        static Task<int> Down() => throw new TrackerUnreachableException("timed out");
        static Task<int> Refused() => throw new TrackerException("400 bad request");

        for (var round = 0; round < 3; round++)
        {
            for (var i = 1; i < TrackerCircuit.Threshold; i++)
            {
                await Assert.ThrowsAsync<TrackerUnreachableException>(() => circuit.RunAsync(Down));
            }

            await Assert.ThrowsAsync<TrackerException>(() => circuit.RunAsync(Refused));
        }

        Assert.Equal(1, await circuit.RunAsync(() => Task.FromResult(1)));
    }
}
