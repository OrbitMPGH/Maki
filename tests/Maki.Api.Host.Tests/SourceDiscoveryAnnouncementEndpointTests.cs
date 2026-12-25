using System.Net;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Host.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class SourceDiscoveryAnnouncementEndpointTests
{
    private readonly ConfigDirCollection.SharedHostFixture _shared;

    public SourceDiscoveryAnnouncementEndpointTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
    }

    [Fact]
    public async Task Marking_the_notice_seen_ends_it_for_the_caller_only()
    {
        using var first = await AdminWithNoticeAsync("notice-first");
        using var second = await AdminWithNoticeAsync("notice-second");
        Assert.True(await PendingAsync(first));

        var seen = await first.PostAsync("/api/v1/settings/announcements/sourceDiscovery/seen", null);

        Assert.Equal(HttpStatusCode.NoContent, seen.StatusCode);
        Assert.False(await PendingAsync(first));
        Assert.True(await PendingAsync(second));
    }

    private static async Task<bool> PendingAsync(HttpClient client)
    {
        using var body = JsonDocument.Parse(await client.GetStringAsync("/api/v1/settings/announcements"));
        return body.RootElement.GetProperty("sourceDiscovery").GetBoolean();
    }

    private async Task<HttpClient> AdminWithNoticeAsync(string name)
    {
        var key = name + "-test-key";
        using (var scope = _shared.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var user = new MakiUser
            {
                UserName = name,
                NormalizedUserName = name.ToUpperInvariant(),
                Permissions = MakiPermission.Admin,
                AllRootFolders = true,
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = user.Id,
                Name = name,
                KeyHash = ApiKeyCrypto.Hash(key),
                Prefix = "ntc",
                Scope = UserApiKeyScope.Full,
                CreatedAt = DateTime.UtcNow,
            });
            db.UserSettings.Add(new UserSetting
            {
                UserId = user.Id,
                Key = SettingKeys.UiSourceDiscoveryAnnouncement,
                Value = "pending",
            });
            await db.SaveChangesAsync();
        }

        var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }
}
