using System.Text.Json;
using Maki.Api.Logging;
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

    /// <summary>Runs <paramref name="work"/> on the pool, so what it does before its first wait counts too.</summary>
    public static Task<IActionResult> RunAsync(Func<Task<IActionResult>> work, CancellationToken ct) =>
        RunAsync(work, Quiet, Every, ct);

    internal static async Task<IActionResult> RunAsync(
        Func<Task<IActionResult>> work, TimeSpan quiet, TimeSpan every, CancellationToken ct)
    {
        var running = Task.Run(work, CancellationToken.None);
        var waited = Task.Delay(quiet, ct);
        // Given up on by the client: the work still has the request's services, so it ends before they do.
        return await Task.WhenAny(running, waited) == running || waited.IsCanceled
            ? await running
            : new Result(running, every);
    }

    private sealed class Result(Task<IActionResult> work, TimeSpan every) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            try
            {
                await AnswerAsync(context.HttpContext);
            }
            finally
            {
                await Task.WhenAny(work);
            }
        }

        private async Task AnswerAsync(HttpContext http)
        {
            var response = http.Response;
            response.ContentType = "application/json; charset=utf-8";
            // nginx would otherwise hold the spaces back from whatever waits in front of it.
            response.Headers["X-Accel-Buffering"] = "no";
            do
            {
                http.RequestAborted.ThrowIfCancellationRequested();
                await response.Body.WriteAsync(Space, http.RequestAborted);
                await response.Body.FlushAsync(http.RequestAborted);
            }
            while (await Task.WhenAny(work, Task.Delay(every, http.RequestAborted)) != work);

            var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
            await JsonSerializer.SerializeAsync(response.Body, await BodyAsync(http, json), json, http.RequestAborted);
        }

        private async Task<object?> BodyAsync(HttpContext http, JsonSerializerOptions json)
        {
            object? body;
            int? status;
            try
            {
                var result = await work as ObjectResult ?? throw new InvalidOperationException("A slow answer has to carry a JSON body");
                (body, status) = (result.Value, result.StatusCode);
            }
            catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
            {
                // Too late for UnhandledExceptionHandler, which needs an answer that has not started.
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SlowJson).FullName!)
                    .LogError(ex, "Unhandled exception in {Method} {Path}", http.Request.Method, http.Request.Path.Value);
                (body, status) = (new { code = UnhandledExceptionHandler.Key, error = UnhandledExceptionHandler.Message(http) }, 500);
            }

            if (status is not >= 400)
            {
                return body;
            }

            var failure = JsonSerializer.SerializeToNode(body, json)!.AsObject();
            failure["status"] = status;
            return failure;
        }
    }
}
