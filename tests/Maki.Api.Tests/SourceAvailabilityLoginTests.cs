using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Sources;
using Maki.Sources.Madokami;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class SourceAvailabilityLoginTests
{
    private readonly FakeAppSettings _settings = new();

    private Task<List<string>> DisabledAsync()
    {
        var madokami = new MadokamiSource(new NoHttp(), _settings, NullLogger<MadokamiSource>.Instance);
        return new SourceAvailability(_settings, new SourceRegistry([madokami])).DisabledAsync();
    }

    [Fact]
    public async Task A_login_source_stays_off_without_its_login()
    {
        Assert.Equal(["madokami"], await DisabledAsync());
    }

    [Fact]
    public async Task Saving_the_login_switches_it_on()
    {
        _settings.Set(SettingKeys.MadokamiUsername, "reader").Set(SettingKeys.MadokamiPassword, "secret");

        Assert.Empty(await DisabledAsync());
    }

    [Fact]
    public async Task A_source_turned_off_by_hand_stays_off_with_a_login()
    {
        _settings.Set(SettingKeys.MadokamiUsername, "reader").Set(SettingKeys.MadokamiPassword, "secret")
            .Set(SettingKeys.SourcePriorityOrder, "madokami").Set(SettingKeys.SourcesDisabled, "madokami");

        Assert.Equal(["madokami"], await DisabledAsync());
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no request expected");
    }
}
