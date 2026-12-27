using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Maki.Api.Http;

/// <summary>
/// An answer that can take minutes, kept open for a reverse proxy that gives up on a silent request (nginx
/// after 60 seconds, Cloudflare after 100). Work that finishes soon answers as always. After that the 200
/// goes out with a space every few seconds, which JSON allows in front of a value, and the answer follows.
/// A failure past that point cannot change the status any more: its usual body is sent under the 200 with the
/// real status in <c>status</c>, which the frontend's <c>apiSlow</c> turns back into an error.
/// </summary>
public static class SlowJson
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private static readonly byte[] Space = " "u8.ToArray();

    public static Task<IActionResult> RunAsync(Task<IActionResult> work, CancellationToken ct) => RunAsync(work, Quiet, Every, ct);

    internal static async Task<IActionResult> RunAsync(Task<IActionResult> work, TimeSpan quiet, TimeSpan every, CancellationToken ct) =>
        await Task.WhenAny(work, Task.Delay(quiet, ct)) == work ? await work : new Result(work, every);

    private sealed class Result(Task<IActionResult> work, TimeSpan every) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var http = context.HttpContext;
            var response = http.Response;
            response.ContentType = "application/json; charset=utf-8";
            // nginx would otherwise hold the spaces back from whatever waits in front of it.
            response.Headers["X-Accel-Buffering"] = "no";
            while (await Task.WhenAny(work, Task.Delay(every, http.RequestAborted)) != work)
            {
                http.RequestAborted.ThrowIfCancellationRequested();
                await response.Body.WriteAsync(Space, http.RequestAborted);
                await response.Body.FlushAsync(http.RequestAborted);
            }

            var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
            var result = await work as ObjectResult ?? throw new InvalidOperationException("A slow answer has to carry a JSON body");
            var body = result.Value;
            if (result.StatusCode is { } status and >= 400)
            {
                var failure = JsonSerializer.SerializeToNode(body, json)!.AsObject();
                failure["status"] = status;
                body = failure;
            }

            await JsonSerializer.SerializeAsync(response.Body, body, json, http.RequestAborted);
        }
    }
}
