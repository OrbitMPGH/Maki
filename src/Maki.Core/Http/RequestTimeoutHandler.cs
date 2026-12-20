namespace Maki.Core.Http;

public sealed class RequestTimeoutHandler(TimeSpan timeout, TimeProvider? time = null, bool bufferBody = false) : DelegatingHandler {
    public bool BuffersBody => bufferBody;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        using var timer = new CancellationTokenSource(timeout, time ?? TimeProvider.System);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        HttpResponseMessage? response = null;
        try {
            response = await base.SendAsync(request, cts.Token);
            if (bufferBody && (int)response.StatusCode is < 300 or >= 400) await response.Content.LoadIntoBufferAsync(cts.Token);
            return response;
        } catch (Exception e) when ((e is OperationCanceledException or HttpRequestException or IOException) && timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
            response?.Dispose();
            throw new TaskCanceledException(
                $"The request was canceled due to the configured timeout of {timeout.TotalSeconds:0} seconds elapsing.",
                new TimeoutException());
        } catch {
            response?.Dispose();
            throw;
        }
    }
}
