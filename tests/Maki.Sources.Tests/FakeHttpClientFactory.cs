namespace Maki.Sources.Tests;
public class FakeHttpClientFactory(Dictionary<string, string> responsesByUrlSubstring, Dictionary<string, byte[]>? binaryResponsesByUrlSubstring = null) : IHttpClientFactory {
    public List<string> Requests { get; } = [];
    public HttpClient CreateClient(string name) {
        return new HttpClient(new FakeHandler(responsesByUrlSubstring, binaryResponsesByUrlSubstring, Requests)) { BaseAddress = new Uri("https://fixture.test/") };
    }
    public static string Fixture(string fileName) => File.ReadAllText(FixturePath(fileName));
    public static byte[] BinaryFixture(string fileName) => File.ReadAllBytes(FixturePath(fileName));
    private static string FixturePath(string fileName) => Combine(AppContext.BaseDirectory, "Fixtures", fileName);
    private class FakeHandler(Dictionary<string, string> responses, Dictionary<string, byte[]>? binaryResponses, List<string> requests) : HttpMessageHandler {
        private static StringContent TextContent(string body) => body.TrimStart().StartsWith('{') || body.TrimStart().StartsWith('[') ? new StringContent(body, UTF8, "application/json") : new StringContent(body);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var url = request.RequestUri!.ToString();
            requests.Add(url);
            foreach (var (substring, body) in responses) {
                if (url.Contains(substring, OrdinalIgnoreCase)) {
                    return FromResult(new HttpResponseMessage(OK) { Content = TextContent(body) });
                }
            }
            foreach (var (substring, bytes) in binaryResponses ?? []) {
                if (url.Contains(substring, OrdinalIgnoreCase)) {
                    return FromResult(new HttpResponseMessage(OK) { Content = new ByteArrayContent(bytes) });
                }
            }
            return FromResult(new HttpResponseMessage(NotFound) { Content = new StringContent($"No fixture for {url}") });
        }
    }
}
