using Maki.Core.Localization;

namespace Maki.Api.Localization;

// Runs before CurrentUserMiddleware so 401 responses are localized; stored user preference is resolved lazily.
public class RequestLocaleMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, RequestLocaleContext locale)
    {
        locale.SetRequested(Chosen(context.Request), Negotiated(context.Request));
        await next(context);
    }

    private static string? Chosen(HttpRequest request) =>
        SupportedLanguages.Match(request.Query["lang"].FirstOrDefault())
        ?? SupportedLanguages.Match(request.Headers["X-Maki-Language"].FirstOrDefault());

    private static string? Negotiated(HttpRequest request) =>
        Accepted(request.Headers.AcceptLanguage.ToString())
            .Select(SupportedLanguages.Match)
            .FirstOrDefault(m => m is not null);

    // Hand-parsed to avoid UseRequestLocalization mutating ambient CurrentCulture.
    private static IEnumerable<string> Accepted(string header) =>
        string.IsNullOrWhiteSpace(header)
            ? []
            : header
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part =>
                {
                    var bits = part.Split(';', StringSplitOptions.TrimEntries);
                    var quality = 1.0;
                    foreach (var bit in bits.AsSpan(1))
                        if (bit.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                            && double.TryParse(bit[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var q))
                            quality = q;
                    return (Tag: bits[0], Quality: quality);
                })
                .Where(x => x.Quality > 0 && x.Tag != "*")
                .OrderByDescending(x => x.Quality)
                .Select(x => x.Tag);
}
