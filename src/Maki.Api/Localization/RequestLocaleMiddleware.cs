namespace Maki.Api.Localization;

public class RequestLocaleMiddleware(RequestDelegate next) {
    public async Task InvokeAsync(HttpContext context, RequestLocaleContext locale) {
        locale.SetRequested(Chosen(context.Request), Negotiated(context.Request));
        await next(context);
    }

    static string? Chosen(HttpRequest request) =>
        SupportedLanguages.Match(request.Query["lang"].FirstOrDefault())
        ?? SupportedLanguages.Match(request.Headers["X-Maki-Language"].FirstOrDefault());
    static string? Negotiated(HttpRequest request) =>
        Accepted(request.Headers.AcceptLanguage.ToString()).Select(SupportedLanguages.Match)
            .FirstOrDefault(m => m is not null);

    static IEnumerable<string> Accepted(string header) =>
        Blank(header)
            ? []
            : header.Split(',', RemoveEmptyEntries | TrimEntries)
                .Select(part => {
                    var bits = part.Split(';', TrimEntries);
                    var quality = 1.0;
                    foreach (var bit in bits.AsSpan(1))
                        if (bit.StartsWith("q=", OrdinalIgnoreCase)
                            && double.TryParse(bit[2..], Float, Inv, out var q))
                            quality = q;
                    return (Tag: bits[0], Quality: quality);
                })
                .Where(x => x.Quality > 0 && x.Tag != "*")
                .OrderByDescending(x => x.Quality)
                .Select(x => x.Tag);
}
