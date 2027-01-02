using System.Text.Json;
using Maki.Api.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

public sealed class SlowJsonTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(20);

    private static async Task<(int Status, string Body)> ExecuteAsync(IActionResult result, CancellationToken aborted = default)
    {
        using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services, RequestAborted = aborted };
        var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new()));
        return (http.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>Work that ends only once its answer counts as slow, so a busy machine cannot make it a quick one.</summary>
    private static async Task<IActionResult> SlowAsync(Action<TaskCompletionSource<IActionResult>> end)
    {
        var work = new TaskCompletionSource<IActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await SlowJson.RunAsync(() => work.Task, Soon, Soon, default);
        end(work);
        return result;
    }

    [Fact]
    public async Task A_quick_answer_goes_out_as_it_is()
    {
        var bad = new BadRequestObjectResult(new { code = "x" });
        Assert.Same(bad, await SlowJson.RunAsync(() => Task.FromResult<IActionResult>(bad), TimeSpan.FromMinutes(1), Soon, default));
    }

    [Fact]
    public async Task A_slow_answer_sends_spaces_first_and_is_still_json()
    {
        var result = await SlowAsync(work => work.SetResult(new OkObjectResult(new[] { new { FolderName = "Berserk" } })));

        var (status, body) = await ExecuteAsync(result);

        Assert.Equal(200, status);
        Assert.StartsWith(" ", body);
        Assert.Equal("Berserk", JsonDocument.Parse(body).RootElement[0].GetProperty("folderName").GetString());
    }

    [Fact]
    public async Task Work_that_blocks_before_its_first_wait_is_slow_too()
    {
        using var release = new ManualResetEventSlim();
        var result = await SlowJson.RunAsync(() =>
        {
            release.Wait();
            return Task.FromResult<IActionResult>(new OkObjectResult(1));
        }, Soon, Soon, default);
        release.Set();

        Assert.StartsWith(" ", (await ExecuteAsync(result)).Body);
    }

    [Fact]
    public async Task A_late_exception_is_the_usual_error_body()
    {
        var result = await SlowAsync(work => work.SetException(new InvalidDataException("secret detail")));

        var (_, body) = await ExecuteAsync(result);

        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal((500, "error.server.unexpected"), (root.GetProperty("status").GetInt32(), root.GetProperty("code").GetString()));
        Assert.DoesNotContain("secret", body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_leaves_does_not_leave_the_work_behind(bool started)
    {
        using var gone = new CancellationTokenSource();
        var ended = false;
        async Task<IActionResult> Work()
        {
            await Task.Delay(300);
            ended = true;
            return new OkObjectResult(1);
        }

        var answer = SlowJson.RunAsync(Work, started ? Soon : TimeSpan.FromMinutes(1), Soon, gone.Token);
        if (started)
        {
            var result = await answer;
            gone.CancelAfter(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(result, gone.Token));
        }
        else
        {
            gone.CancelAfter(50);
            await answer;
        }

        Assert.True(ended);
    }

    [Fact]
    public async Task A_slow_failure_carries_its_status_in_the_body()
    {
        var result = await SlowAsync(work => work.SetResult(new BadRequestObjectResult(new { code = "error.x", error = "No" })));

        var root = JsonDocument.Parse((await ExecuteAsync(result)).Body).RootElement;

        Assert.Equal((400, "error.x", "No"),
            (root.GetProperty("status").GetInt32(), root.GetProperty("code").GetString(), root.GetProperty("error").GetString()));
    }
}
