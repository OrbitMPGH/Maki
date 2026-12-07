using Maki.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Api.Tests;

public sealed class ScopedBundleRunnerTests
{
    private static HttpContext Context()
    {
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        return new DefaultHttpContext { RequestServices = services };
    }

    [Fact]
    public async Task A_faulted_lane_reads_as_null()
    {
        var lane = Task.FromException<object?>(new InvalidOperationException("boom"));

        Assert.Null(await ScopedBundleRunner.OrNullAsync(lane, Context(), "lane", CancellationToken.None));
    }

    [Fact]
    public async Task A_lane_cancelled_on_its_own_reads_as_null()
    {
        var lane = Task.FromCanceled<object?>(new CancellationToken(canceled: true));

        Assert.Null(await ScopedBundleRunner.OrNullAsync(lane, Context(), "lane", CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_request_still_throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var lane = Task.FromCanceled<object?>(cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ScopedBundleRunner.OrNullAsync(lane, Context(), "lane", cts.Token));
    }
}
