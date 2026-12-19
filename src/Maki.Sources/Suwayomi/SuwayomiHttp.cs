namespace Maki.Sources.Suwayomi;

public sealed class SuwayomiOriginHandler(SuwayomiSettings settings) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var connection = await settings.GetAsync(ct) ?? throw new InvalidOperationException("Suwayomi is not configured");
        if (request.RequestUri is not { } target || !connection.IsSameOrigin(target))
            throw new BlockedDestinationException($"Refusing to fetch '{request.RequestUri}': not the configured Suwayomi server");

        var response = await base.SendAsync(request, ct);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            var (location, status) = (response.Headers.Location, response.StatusCode);
            response.Dispose();
            throw new HttpRequestException(
                $"Suwayomi redirected to '{location}'; check that the configured URL includes any subpath", null, status);
        }
        return response;
    }
}

public sealed class SuwayomiAuthHandler(SuwayomiTokenStore tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Options.TryGetValue(SuwayomiGraphQl.SkipAuth, out var skip) && skip)
            return await base.SendAsync(request, ct);

        var sent = await tokens.CurrentAsync(ct);
        request.Headers.Authorization = sent;
        var response = await base.SendAsync(request, ct);
        if (!tokens.CanRenew(sent) || !await IsRejectedAsync(request, response, ct)) return response;

        response.Dispose();
        request.Headers.Authorization = await tokens.RenewAsync(sent, ct);
        return await base.SendAsync(request, ct);
    }

    private static async Task<bool> IsRejectedAsync(HttpRequestMessage request, HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) return true;
        if (request.Method != HttpMethod.Post || !response.IsSuccessStatusCode ||
            !request.RequestUri!.AbsolutePath.EndsWith("/api/graphql", StringComparison.Ordinal))
            return false;

        await SuwayomiGraphQl.BufferBodyAsync(response.Content, ct);
        return SuwayomiGraphQl.IsUnauthorizedBody(await response.Content.ReadAsStringAsync(ct));
    }
}

public sealed class SuwayomiTokenStore(
    SuwayomiSettings settings, IHttpClientFactory httpClientFactory, TimeProvider? time = null)
{
    private sealed record Tokens(SuwayomiConnection For, string Access, string? Refresh);
    private sealed record Refusal(SuwayomiConnection For, DateTimeOffset Until);

    private static readonly TimeSpan RefusalHold = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Tokens? _tokens;
    private volatile Refusal? _refused;

    private const string LoginQuery =
        "mutation Login($username: String!, $password: String!) { login(input: {username: $username, password: $password}) { accessToken refreshToken } }";
    private const string RefreshQuery =
        "mutation RefreshToken($refreshToken: String!) { refreshToken(input: {refreshToken: $refreshToken}) { accessToken } }";

    public async Task<AuthenticationHeaderValue?> CurrentAsync(CancellationToken ct = default)
    {
        var connection = await settings.GetAsync(ct) ?? throw new InvalidOperationException("Suwayomi is not configured");
        return connection.AuthMode switch
        {
            SuwayomiAuthMode.Basic => new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection.Username}:{connection.Password}"))),
            SuwayomiAuthMode.UiLogin => _tokens is { } t && t.For == connection ? Bearer(t.Access) : await RenewAsync(null, ct),
            _ => null
        };
    }

    public bool CanRenew(AuthenticationHeaderValue? sent) => sent?.Scheme == "Bearer";

    public async Task<AuthenticationHeaderValue?> RenewAsync(AuthenticationHeaderValue? rejected, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var connection = await settings.GetAsync(ct) ?? throw new InvalidOperationException("Suwayomi is not configured");
            if (connection.AuthMode != SuwayomiAuthMode.UiLogin) return await CurrentAsync(ct);

            var current = _tokens;
            if (current is not null && current.For == connection && current.Access != rejected?.Parameter)
                return Bearer(current.Access);

            if (current is not null && current.For == connection && current.Refresh is { } refresh)
            {
                try
                {
                    var data = await PostAsync(connection, "RefreshToken", RefreshQuery, new { refreshToken = refresh }, ct);
                    if (JsonRead.Str(data.GetProperty("refreshToken"), "accessToken") is { Length: > 0 } access)
                    {
                        _tokens = current with { Access = access };
                        return Bearer(access);
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { }
                catch (SuwayomiGraphQlException) { }
            }

            var minted = await LoginAsync(connection, ct);
            _tokens = minted;
            return Bearer(minted.Access);
        }
        finally { _gate.Release(); }
    }

    public void Clear() { _tokens = null; _refused = null; }

    private async Task<Tokens> LoginAsync(SuwayomiConnection connection, CancellationToken ct)
    {
        if (_refused is { } refused && refused.For == connection && _time.GetUtcNow() < refused.Until) throw Refused();

        JsonElement data;
        try
        {
            data = await PostAsync(connection, "Login", LoginQuery,
                new { username = connection.Username ?? "", password = connection.Password ?? "" }, ct);
        }
        catch (SuwayomiGraphQlException ex) when (!ex.IsUndefinedField("login")) { throw Refuse(connection); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw Refuse(connection); }

        var login = JsonRead.Obj(data, "login");
        var access = login is { } l ? JsonRead.Str(l, "accessToken") : null;
        if (string.IsNullOrEmpty(access)) throw Refuse(connection);

        _refused = null;
        return new Tokens(connection, access, JsonRead.Str(login!.Value, "refreshToken"));
    }

    private HttpRequestException Refuse(SuwayomiConnection connection)
    {
        _refused = new Refusal(connection, _time.GetUtcNow() + RefusalHold);
        return Refused();
    }

    private static HttpRequestException Refused() =>
        new("Suwayomi refused the username or password", null, HttpStatusCode.Unauthorized);

    private Task<JsonElement> PostAsync(SuwayomiConnection connection, string operation, string query, object variables, CancellationToken ct) =>
        SuwayomiGraphQl.PostAsync(httpClientFactory.CreateClient(SuwayomiClient.HttpClientName),
            connection.GraphQlUri, operation, query, variables, ct, skipAuth: true);

    private static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);
}
