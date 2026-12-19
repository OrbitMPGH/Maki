namespace Maki.Sources.Suwayomi;

public sealed record SuwayomiTestResult(SuwayomiAbout About, int SourceCount);

public sealed class SuwayomiVersionException(string version, string minimum)
    : Exception($"Suwayomi {version} is older than {minimum}")
{
    public string Version { get; } = version;
    public string Minimum { get; } = minimum;
}

public static partial class SuwayomiVersion
{
    public static string? Unmet(string version, SuwayomiAuthMode mode)
    {
        var (major, minor, label) = mode == SuwayomiAuthMode.UiLogin ? (2, 2, "v2.2") : (2, 1, "v2.1");
        var match = Pattern().Match(version);
        if (!match.Success) return null;
        var actual = (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        return actual.CompareTo((major, minor)) < 0 ? label : null;
    }

    [GeneratedRegex(@"^\s*v?(\d+)\.(\d+)")]
    private static partial Regex Pattern();
}

public class SuwayomiConnectionTester(Func<HttpMessageHandler>? primary = null)
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    public async Task<SuwayomiTestResult> TestAsync(SuwayomiConnection connection, CancellationToken ct = default)
    {
        using var handler = primary?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
        var settings = new SuwayomiSettings(new FixedSettings(connection));
        var factory = new ChainFactory(settings, handler);
        var tokens = new SuwayomiTokenStore(settings, factory);
        factory.Tokens = tokens;
        var client = new SuwayomiClient(factory, settings, TimeProvider.System);

        // Check version before login: pre-v2.2 lacks the login mutation.
        var about = await client.AboutAsync(ct, anonymous: connection.AuthMode == SuwayomiAuthMode.UiLogin);
        if (SuwayomiVersion.Unmet(about.Version, connection.AuthMode) is { } minimum)
            throw new SuwayomiVersionException(about.Version, minimum);
        if (connection.AuthMode == SuwayomiAuthMode.UiLogin) await tokens.RenewAsync(null, ct);

        return new SuwayomiTestResult(about, (await client.ListSourcesAsync(ct)).Count);
    }

    private sealed class FixedSettings(SuwayomiConnection connection) : IAppSettings
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(key switch
        {
            SettingKeys.SuwayomiUrl => connection.BaseUri.ToString(),
            SettingKeys.SuwayomiAuthMode => connection.AuthMode switch
            {
                SuwayomiAuthMode.Basic => "basic",
                SuwayomiAuthMode.UiLogin => "uilogin",
                _ => "none"
            },
            SettingKeys.SuwayomiUsername => connection.Username,
            SettingKeys.SuwayomiPassword => connection.Password,
            _ => null
        });

        public Task SetAsync(string key, string? value, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ChainFactory(SuwayomiSettings settings, HttpMessageHandler primary) : IHttpClientFactory
    {
        public SuwayomiTokenStore? Tokens { get; set; }

        public HttpClient CreateClient(string name) =>
            new(new SuwayomiOriginHandler(settings) { InnerHandler = new SuwayomiAuthHandler(Tokens!) { InnerHandler = primary } },
                disposeHandler: false) { Timeout = RequestTimeout };
    }
}
