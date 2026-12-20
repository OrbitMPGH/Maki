namespace Maki.Sources.Custom;

public sealed class SameSiteRedirectHandler : DelegatingHandler {
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        var response = await base.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
            && response.Headers.Location is { } location
            && request.RequestUri is { } from) {
            var to = location.IsAbsoluteUri ? location : new Uri(from, location);
            if (!SameSite(from.Host, to.Host)) {
                response.Dispose();
                throw new HttpRequestException($"{from.Host} redirected to another site ({to.Host})", null, HttpStatusCode.Redirect);
            }
        }
        return response;
    }

    public static bool SameSite(string a, string b) {
        var x = CustomHost.Strip(a);
        var y = CustomHost.Strip(b);
        return string.Equals(x, y, StringComparison.OrdinalIgnoreCase)
            || x.EndsWith("." + y, StringComparison.OrdinalIgnoreCase)
            || y.EndsWith("." + x, StringComparison.OrdinalIgnoreCase);
    }
}
