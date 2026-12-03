namespace Maki.Core.Http;

/// <summary>
/// Bounds one trip down the rest of the handler chain until the response headers arrive, or with
/// <paramref name="bufferBody"/> until the whole body is buffered. Placed after a
/// <see cref="RateLimitingHandler"/> it times only the request itself, not the wait for a permit,
/// which <see cref="HttpClient.Timeout"/> cannot tell apart. A timeout surfaces the way the client's
/// own does: a <see cref="TaskCanceledException"/> wrapping a <see cref="TimeoutException"/>.
/// </summary>
/// <param name="bufferBody">
/// For a client whose <see cref="HttpClient.Timeout"/> is infinite and whose callers read the whole
/// body: the client buffers it only after this handler returns, so without this the body has no
/// deadline. Redirects are not buffered. Never set it on a client whose callers stream the body.
/// </param>
public sealed class RequestTimeoutHandler(TimeSpan timeout, TimeProvider? time = null, bool bufferBody = false) : DelegatingHandler
{
    public bool BuffersBody => bufferBody;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(timeout, time ?? TimeProvider.System);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, cts.Token);
            if (bufferBody && (int)response.StatusCode is < 300 or >= 400)
            {
                await response.Content.LoadIntoBufferAsync(cts.Token);
            }

            return response;
        }
        catch (Exception e) when ((e is OperationCanceledException or HttpRequestException or IOException)
                                  && timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            response?.Dispose();
            throw new TaskCanceledException(
                $"The request was canceled due to the configured timeout of {timeout.TotalSeconds:0} seconds elapsing.",
                new TimeoutException());
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }
}
