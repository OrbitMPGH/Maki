using Maki.Core.Paths;

namespace Maki.Core.Tests;

public class RootAvailabilityTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task A_folder_that_never_answers_counts_as_offline_and_holds_one_thread()
    {
        using var mount = new ManualResetEventSlim();
        var asked = 0;
        bool Hangs(string _)
        {
            Interlocked.Increment(ref asked);
            mount.Wait();
            return true;
        }

        var root = $"/hung-{Guid.NewGuid():N}";
        Assert.False(await RootAvailability.IsOnlineAsync(root, "folder", Hangs, Soon, default));
        Assert.False(await RootAvailability.IsOnlineAsync(root, "folder", Hangs, Soon, default));
        Assert.Equal(1, asked);

        mount.Set();
        var back = false;
        for (var i = 0; i < 100 && !back; i++)
        {
            await Task.Delay(20);
            back = await RootAvailability.IsOnlineAsync(root, "folder", Hangs, Soon, default);
        }

        Assert.True(back);
    }

    [Fact]
    public async Task A_folder_that_answers_is_asked_again_every_time()
    {
        var there = true;
        var root = $"/root-{Guid.NewGuid():N}";
        Assert.True(await RootAvailability.IsOnlineAsync(root, "folder", _ => there, TimeSpan.FromSeconds(10), default));
        there = false;
        Assert.False(await RootAvailability.IsOnlineAsync(root, "folder", _ => there, TimeSpan.FromSeconds(10), default));
        Assert.False(RootAvailability.IsStalled(root));
    }
}
