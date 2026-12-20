namespace Maki.Sources.Tests;
public class FakeHtmlFetcher(Dictionary<string, string> responsesByUrlSubstring) : IHtmlFetcher {
    public List<string> Requested { get; } = [];
    public List<HtmlFetchRequest> Requests { get; } = [];
    public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) => FetchAsync(new HtmlFetchRequest(url), ct);
    public Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) {
        Requested.Add(request.Url); Requests.Add(request);
        foreach (var (substring, body) in responsesByUrlSubstring) {
            if (request.Url.Contains(substring, StringComparison.OrdinalIgnoreCase)) { return Task.FromResult(body); }
        }
        throw new HttpRequestException($"No fixture for {request.Url}");
    }
    public virtual IHtmlFetcher For(string sourceName) => this;
}
