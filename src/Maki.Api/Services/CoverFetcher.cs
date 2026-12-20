using Maki.Api.Controllers;

namespace Maki.Api.Services;

public class CoverFetcher(IHttpClientFactory httpClientFactory, ILogger<CoverFetcher> logger) {
    internal const int MaxRedirects = 3;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    public enum Outcome { Fetched, Refused, Failed, TooLarge }
    public readonly record struct Result(Outcome Outcome, byte[]? Bytes = null, string? Reason = null, int? Status = null);
    public static bool IsWebAddress(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    public async Task<Result> FetchAsync(Uri target, Func<Uri, bool> allowHop, int maxBytes, Uri? referer, CancellationToken ct, ProxyRoute? route = null) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var client = httpClientFactory.CreateClient("covers");
        var current = target;
        for (var hop = 0; hop <= MaxRedirects; hop++) {
            if (!IsWebAddress(current) || !allowHop(current)) {
                logger.LogWarning("Refused a cover fetch from {Host}", current.Host);
                return new Result(Outcome.Refused, Reason: "refused");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            route?.ApplyTo(request);
            if (referer is not null) request.Headers.Referrer = referer;
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent.Value);
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); } catch (Exception ex) when (IsBlocked(ex)) {
                logger.LogWarning("Refused a cover fetch from {Host}: not a public address", current.Host);
                return new Result(Outcome.Refused, Reason: "refused");
            } catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) {
                logger.LogInformation(ex, "Cover fetch from {Host} failed", current.Host);
                return new Result(Outcome.Failed, Reason: ex is OperationCanceledException ? "timeout" : "unreachable");
            }
            using var _ = response;
            if (response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest &&
                response.Headers.Location is { } location) {
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }
            if (!response.IsSuccessStatusCode)
                return new Result(Outcome.Failed, Reason: "status", Status: (int)response.StatusCode);
            try {
                var bytes = await SearchController.ReadCappedAsync(response.Content, maxBytes, timeout.Token);
                return bytes is null ? new Result(Outcome.TooLarge) : new Result(Outcome.Fetched, bytes);
            } catch (Exception ex) when (ex is HttpRequestException or IOException ||
                                       (ex is OperationCanceledException && !ct.IsCancellationRequested)) {
                logger.LogInformation(ex, "Reading the cover from {Host} failed", current.Host);
                return new Result(Outcome.Failed, Reason: ex is OperationCanceledException ? "timeout" : "unreachable");
            }
        }
        return new Result(Outcome.Failed, Reason: "redirects");
    }

    private static bool IsBlocked(Exception? ex) {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is BlockedDestinationException) return true;
        return false;
    }
}
