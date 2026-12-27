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

    private static async Task<(int Status, string Body)> ExecuteAsync(IActionResult result)
    {
        using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new()));
        return (http.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private static async Task<IActionResult> After(int milliseconds, IActionResult result)
    {
        await Task.Delay(milliseconds);
        return result;
    }

    [Fact]
    public async Task A_quick_answer_goes_out_as_it_is()
    {
        var bad = new BadRequestObjectResult(new { code = "x" });
        Assert.Same(bad, await SlowJson.RunAsync(Task.FromResult<IActionResult>(bad), TimeSpan.FromMinutes(1), Soon, default));
    }

    [Fact]
    public async Task A_slow_answer_sends_spaces_first_and_is_still_json()
    {
        var result = await SlowJson.RunAsync(After(250, new OkObjectResult(new[] { new { FolderName = "Berserk" } })), Soon, Soon, default);

        var (status, body) = await ExecuteAsync(result);

        Assert.Equal(200, status);
        Assert.StartsWith("  ", body);
        Assert.Equal("Berserk", JsonDocument.Parse(body).RootElement[0].GetProperty("folderName").GetString());
    }

    [Fact]
    public async Task A_slow_failure_carries_its_status_in_the_body()
    {
        var result = await SlowJson.RunAsync(
            After(150, new BadRequestObjectResult(new { code = "error.x", error = "No" })), Soon, Soon, default);

        var root = JsonDocument.Parse((await ExecuteAsync(result)).Body).RootElement;

        Assert.Equal((400, "error.x", "No"),
            (root.GetProperty("status").GetInt32(), root.GetProperty("code").GetString(), root.GetProperty("error").GetString()));
    }
}
