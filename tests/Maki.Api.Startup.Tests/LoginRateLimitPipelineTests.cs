using System.Net;
using System.Net.Http.Json;
using Maki.Api.Auth;
using Maki.Api.Tests;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Maki.Api.Startup.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class LoginRateLimitPipelineTests : IDisposable
{
    private readonly string _configDir;
    private readonly string? _previousConfigDir;

    public LoginRateLimitPipelineTests()
    {
        CookieSession.EnsureWebRoot();
        _configDir = Path.Combine(Path.GetTempPath(), "maki-loginlimit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_configDir);
        TestMigrations.WriteHeadDatabaseFile(Path.Combine(_configDir, "maki.db"));
        _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _configDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Sign_in_answers_429_after_ten_attempts_from_one_address()
    {
        using var factory = ConfigDirCollection.CreateQuietFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        for (var i = 0; i < LoginRateLimiter.PermitLimit; i++)
        {
            using var attempt = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "nobody", password = "wrong" });
            Assert.NotEqual(HttpStatusCode.TooManyRequests, attempt.StatusCode);
        }

        using var refused = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "nobody", password = "wrong" });

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
    }

    [Fact]
    public async Task A_limited_route_the_auth_pipeline_refuses_still_counts_attempts()
    {
        using var factory = ConfigDirCollection.CreateQuietFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        for (var i = 0; i < LoginRateLimiter.PermitLimit; i++)
        {
            using var attempt = await client.PostAsJsonAsync("/api/v1/account/password", new { currentPassword = "x", newPassword = "y" });
            Assert.Equal(HttpStatusCode.Unauthorized, attempt.StatusCode);
        }

        using var refused = await client.PostAsJsonAsync("/api/v1/account/password", new { currentPassword = "x", newPassword = "y" });

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
    }
}
