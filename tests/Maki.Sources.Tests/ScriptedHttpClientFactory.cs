namespace Maki.Sources.Tests;

/// <summary>
/// IHttpClientFactory whose clients answer each request through a callback, for a test that needs a
/// status code or response headers a <see cref="FakeHttpClientFactory"/> fixture cannot carry.
/// </summary>
public class ScriptedHttpClientFactory(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : IHttpClientFactory
{
    /// <summary>Every URL requested, in order.</summary>
    public List<string> Requests { get; } = [];

    public HttpClient CreateClient(string name) =>
        new(new Handler(this)) { BaseAddress = new Uri("https://fixture.test/") };

    private sealed class Handler(ScriptedHttpClientFactory owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int index;
            lock (owner.Requests)
            {
                owner.Requests.Add(request.RequestUri!.ToString());
                index = owner.Requests.Count - 1;
            }

            return Task.FromResult(owner._respond(request, index));
        }
    }

    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond = respond;
}
