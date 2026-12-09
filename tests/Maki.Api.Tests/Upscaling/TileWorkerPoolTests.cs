using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class TileWorkerPoolTests
{
    [Fact]
    public async Task Tile_worker_pool_reuses_threads_and_releases_them_on_trim()
    {
        using var pool = new TileWorkerPool(TimeSpan.FromSeconds(30));
        var firstTid = await pool.Run(() => Environment.CurrentManagedThreadId);
        // Spin briefly until the worker parks back in idle.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (pool.IdleCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.Equal(1, pool.IdleCount);
        var secondTid = await pool.Run(() => Environment.CurrentManagedThreadId);
        Assert.Equal(firstTid, secondTid);

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (pool.IdleCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        pool.Trim();
        Assert.Equal(0, pool.IdleCount);
    }

    [Fact]
    public async Task Tile_worker_pool_flows_execution_context_without_leaking_async_locals_between_items()
    {
        var ambient = new AsyncLocal<string?>();
        using var pool = new TileWorkerPool(TimeSpan.FromSeconds(30));

        ambient.Value = "caller-a";
        var seenFirst = await pool.Run(() =>
        {
            var inherited = ambient.Value;
            ambient.Value = "mutated-inside-item-1";
            return inherited;
        });
        Assert.Equal("caller-a", seenFirst);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (pool.IdleCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        ambient.Value = null;
        var seenSecond = await pool.Run(() => ambient.Value);
        Assert.Null(seenSecond);
    }
}
