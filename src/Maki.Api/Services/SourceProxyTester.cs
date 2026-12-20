namespace Maki.Api.Services;

public record SourceProxyTestResult(
    int? Status, SourceProxyFailure? Failure, bool? AllowsPrivate, FlareSolverrProxyResult? FlareSolverr,
    bool TimedOut = false, bool RefusedHere = false);

public record FlareSolverrProxyResult(bool Ok, string? Detail);

public sealed class SourceProxyTester(FlareSolverrClient flareSolverr, IAppSettings settings, ILogger<SourceProxyTester> logger) {
    private static readonly TimeSpan SiteTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    public async Task<SourceProxyTestResult> TestAsync(Uri proxy, ISource source, CancellationToken ct) {
        var route = ProxyRoute.Via(proxy);
        var (status, failure, outcome) = await ReachSiteAsync(route, source, ct);
        var timedOut = outcome == SiteOutcome.TimedOut;
        var refusedHere = outcome == SiteOutcome.RefusedHere;
        var allowsPrivate = failure is SourceProxyFailure.Unreachable ? null : await AllowsPrivateAsync(proxy, ct);
        FlareSolverrProxyResult? flare = null;
        var flareUrl = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
        if (failure is null && outcome == SiteOutcome.Reached && source.Capabilities.HasFlag(SourceCapabilities.NeedsFlareSolverr) && !string.IsNullOrWhiteSpace(flareUrl))
            flare = await TryFlareSolverrAsync(flareUrl, source, route, ct);
        return new SourceProxyTestResult(status, failure, allowsPrivate, flare, timedOut, refusedHere);
    }

    private enum SiteOutcome { Reached, Failed, TimedOut, RefusedHere }
    private async Task<(int? Status, SourceProxyFailure? Failure, SiteOutcome Outcome)> ReachSiteAsync(ProxyRoute route, ISource source, CancellationToken ct) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SiteTimeout);
        using var client = new HttpClient(new ProxyRoutingHandler(PublicAddressGuard.CreateManualRedirectHandler)) { Timeout = Timeout.InfiniteTimeSpan, };
        using var request = new HttpRequestMessage(HttpMethod.Get, source.BaseUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent.Value);
        route.ApplyTo(request);
        try {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return ((int)response.StatusCode, null, SiteOutcome.Reached);
        } catch (SourceProxyException ex) {
            logger.LogInformation("Source proxy test for {Source}: {Message}", source.Name, ex.Message);
            return (null, ex.Failure, SiteOutcome.Failed);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            // A proxy that is not there fails fast with a connection error; a timeout means something
            // accepted the connection and then the site, or the proxy, went quiet.
            return (null, null, SiteOutcome.TimedOut);
        } catch (HttpRequestException ex) when (IsRefusedHere(ex)) {
            logger.LogInformation("Source proxy test for {Source} was refused before the proxy: {Message}", source.Name, ex.Message);
            return (null, null, SiteOutcome.RefusedHere);
        } catch (HttpRequestException ex) {
            // Through the proxy but not to the site (a TLS failure inside the tunnel): the proxy answered.
            logger.LogInformation("Source proxy test for {Source} reached the proxy but not the site: {Message}", source.Name, ex.Message);
            return (null, SourceProxyFailure.Rejected, SiteOutcome.Failed);
        }
    }

    private static bool IsRefusedHere(Exception? ex) {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is BlockedDestinationException) return true;
        return false;
    }

    private static async Task<bool?> AllowsPrivateAsync(Uri proxy, CancellationToken ct) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(proxy.IdnHost, proxy.Port, timeout.Token);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT 127.0.0.1:443 HTTP/1.1\r\nHost: 127.0.0.1:443\r\n\r\n"), timeout.Token);
            var buffer = new byte[256];
            var read = await stream.ReadAsync(buffer, timeout.Token);
            var parts = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0].Split(' ', 3);
            if (parts.Length < 2 || !int.TryParse(parts[1], out var status)) return null;
            return status is not ((int)HttpStatusCode.Forbidden or (int)HttpStatusCode.MethodNotAllowed
                or (int)HttpStatusCode.ProxyAuthenticationRequired);
        } catch (Exception ex) when (ex is SocketException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) {
            return null;
        }
    }

    private async Task<FlareSolverrProxyResult> TryFlareSolverrAsync(string flareUrl, ISource source, ProxyRoute route, CancellationToken ct) {
        try {
            await flareSolverr.GetAsync(flareUrl, source.BaseUrl, route, ct);
            return new FlareSolverrProxyResult(true, null);
        } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            logger.LogInformation("Source proxy test: FlareSolverr could not go through the proxy for {Source}: {Message}", source.Name, ex.Message);
            return new FlareSolverrProxyResult(false, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
        }
    }
}
