using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

/// <summary>
/// Admin user management, the token-minting and security settings, and backup download and restore refuse an API key, even an admin's Full one,
/// through the real pipeline: a leaked key must not be able to create accounts, reset passwords or
/// repoint single sign-on, each of which outlives revoking it.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public sealed class CookieSessionOnlyTests
{
    private readonly ConfigDirCollection.SharedHostFixture _shared;

    public CookieSessionOnlyTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
    }

    [Fact]
    public async Task An_admin_api_key_is_refused_on_session_only_endpoints()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var admin = new MakiUser
            {
                UserName = "key-admin", NormalizedUserName = "KEY-ADMIN",
                Permissions = MakiPermission.Admin, AllRootFolders = true
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            const string secret = "cookie-only-admin-key";
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = admin.Id, Name = "admin script", KeyHash = ApiKeyCrypto.Hash(secret), Prefix = "cookie",
                Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, secret);
        }

        // The key itself works: an ordinary admin read answers.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/settings/security")).StatusCode);

        var refused = new[]
        {
            await client.GetAsync("/api/v1/users"),
            await client.PostAsJsonAsync("/api/v1/users", new { username = "minted", password = "a long password" }),
            await client.PutAsJsonAsync("/api/v1/settings/oidc", new { enabled = false }),
            await client.PostAsync("/api/v1/settings/opds/token", null),
            await client.PutAsJsonAsync("/api/v1/settings/security", new
            {
                requireHttps = false, trustedProxies = "0.0.0.0/0", lockoutMaxAttempts = 0, lockoutMinutes = 1,
                sessionDays = 30
            }),
            await client.GetAsync("/api/v1/system/backups/maki-backup-missing.zip"),
            await client.PostAsync("/api/v1/system/backups/maki-backup-missing.zip/restore", null),
            await client.PostAsync("/api/v1/system/backups/restore-upload", new MultipartFormDataContent()),
        };

        foreach (var response in refused)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("error.account.sessionRequired", body.RootElement.GetProperty("code").GetString());
        }
    }
}
