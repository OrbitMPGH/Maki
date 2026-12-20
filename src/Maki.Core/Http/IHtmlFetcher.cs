namespace Maki.Core.Http;

public interface IHtmlFetcher {
    Task<string> GetHtmlAsync(string url, CancellationToken ct = default);
    Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default);
    IHtmlFetcher For(string sourceName) => this;
}

public record HtmlFetchRequest(
    string Url, IReadOnlyDictionary<string, string>? Cookies = null, string? FormBody = null,
    IReadOnlyDictionary<string, string>? Headers = null, ProxyRoute? Route = null);

public record HtmlFetchResult(string Html, bool ViaFlareSolverr);
