using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Maki.Api.Tests;

/// <summary>One context used by two callers at once has to fail loudly, not mix up their rows.</summary>
public class ConcurrentContextUseTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_second_query_on_another_thread_is_refused_while_a_row_is_being_read()
    {
        _db.SeedSeries("One");
        _db.SeedSeries("Two");
        await using var db = _db.NewContext();
        Assert.Equal("ThreadConcurrencyDetector", db.GetService<IConcurrencyDetector>().GetType().Name);
        using var reading = new ManualResetEventSlim();
        using var tried = new ManualResetEventSlim();

        // The projection runs inside EF's critical section, so it holds the context while the other caller tries.
        var first = Task.Run(() => db.Series.OrderBy(s => s.Id).Select(s => Hold(s.Title, reading, tried)).ToListAsync());
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        var second = await Record.ExceptionAsync(() => Task.Run(() => db.Series.CountAsync()));
        tried.Set();

        Assert.IsType<InvalidOperationException>(second);
        Assert.Equal(["One", "Two"], await first);
        Assert.Equal(2, await db.Series.CountAsync());
    }

    [Fact]
    public async Task A_context_can_be_used_again_after_a_query_that_failed()
    {
        _db.SeedSeries("One");
        await using var db = _db.NewContext();

        await Assert.ThrowsAsync<FormatException>(() => db.Series.Select(s => int.Parse(s.Title + "x")).ToListAsync());

        Assert.Equal(1, await Task.Run(() => db.Series.CountAsync()));
    }

    private static string Hold(string title, ManualResetEventSlim reading, ManualResetEventSlim tried)
    {
        reading.Set();
        tried.Wait(TimeSpan.FromSeconds(10));
        return title;
    }
}
