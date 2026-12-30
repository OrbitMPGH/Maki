using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Kavita;
using Maki.Core.Security;
using Maki.Core.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

public sealed class KavitaAccountHealthTests : IDisposable
{
    private readonly UpgradeWorld _world = new();

    public void Dispose() => _world.Dispose();

    private async Task<(string Status, string? Key)> KavitaRowAsync()
    {
        using var db = _world.Db.NewContext();
        var settings = new SettingsService(_world.Db.ScopeFactory());
        var services = new ServiceCollection()
            .AddSingleton(_world.Queue)
            .AddSingleton(new KavitaClient(new StubHttpClientFactory("""{"token":"x"}""")))
            .AddSingleton(new KavitaUserResolver(_world.Db.ScopeFactory(), settings))
            .BuildServiceProvider();
        var registry = new SourceRegistry([], []);
        await new HealthMonitor(db, null!, _world.Settings, _world.Paths, registry,
            new SourceAvailability(_world.Settings, registry), services, new RecordingNotifications(), _world.Inbox,
            new TestLocalizer(), new TestUserLocaleResolver(), null!, new HealthRefreshGate()).RefreshAsync(CancellationToken.None);
        using var check = _world.Db.NewContext();
        var row = check.HealthChecks.Single(c => c.Id == "Kavita");
        return (row.Status, row.MessageKey);
    }

    [Fact]
    public async Task Health_warns_when_the_account_chosen_for_Kavita_is_disabled()
    {
        _world.Seed();
        var reader = _world.Db.SeedUser("kavita-reader", MakiPermission.None);
        _world.Db.SetConfig((SettingKeys.KavitaUserId, reader.ToString()));
        _world.Settings.Set(SettingKeys.KavitaUrl, "http://kavita.test").Set(SettingKeys.KavitaApiKey, "key");
        Assert.Equal(("healthy", "health.check.connected"), await KavitaRowAsync());

        using (var db = _world.Db.NewContext())
        {
            db.Users.Single(u => u.Id == reader).Disabled = true;
            db.SaveChanges();
        }

        Assert.Equal(("warning", "health.check.kavitaAccountGone"), await KavitaRowAsync());
    }
}
