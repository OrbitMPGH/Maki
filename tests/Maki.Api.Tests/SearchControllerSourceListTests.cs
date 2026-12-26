using System.Data.Common;
using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Metadata;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Sources.Custom;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What the source list tells an admin for Settings: how many series use a source and whether it answers.</summary>
public class SearchControllerSourceListTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task An_admin_gets_the_number_of_series_per_source_and_zero_for_one_nobody_uses()
    {
        _db.SeedSeries("Berserk", mappings: [Mapping("alpha"), Mapping("beta")]);
        _db.SeedSeries("Vinland Saga", mappings: [Mapping("alpha")]);
        _db.SeedSeries("Vagabond", mappings: [Mapping("alpha", enabled: false)]);

        var sources = await ListAsync();

        Assert.Equal((2, 1, 0), (Count(sources["alpha"]), Count(sources["beta"]), Count(sources["gamma"])));
        Assert.False(sources["alpha"].GetProperty("NotAnswering").GetBoolean());
    }

    [Fact]
    public async Task An_archived_series_does_not_count()
    {
        _db.SeedSeries("Berserk", mappings: [Mapping("alpha")]);
        _db.SeedSeries("Vinland Saga", mappings: [Mapping("alpha")]);
        using (var db = _db.NewContext())
        {
            db.Series.First().ArchivedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        Assert.Equal(1, Count((await ListAsync())["alpha"]));
    }

    [Fact]
    public async Task Everyone_else_gets_neither_and_costs_no_extra_query()
    {
        _db.SeedSeries("Berserk", mappings: [Mapping("alpha")]);
        var admin = new CommandCounter();
        var member = new CommandCounter();

        await ListAsync(MakiPermission.Admin, admin);
        var sources = await ListAsync(MakiPermission.ManageSources, member);

        Assert.Equal(JsonValueKind.Null, sources["alpha"].GetProperty("SeriesCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, sources["alpha"].GetProperty("NotAnswering").ValueKind);
        // One for the counts, one for the health checks.
        Assert.Equal(member.Count + 2, admin.Count);
    }

    [Fact]
    public async Task The_number_of_queries_does_not_grow_with_the_sources_or_series()
    {
        _db.SeedSeries("Berserk", mappings: [Mapping("alpha")]);
        var few = new CommandCounter();
        await ListAsync(counter: few);

        for (var i = 0; i < 5; i++)
        {
            _db.SeedSeries($"Series {i}", mappings: [Mapping("alpha"), Mapping("beta"), Mapping("gamma")]);
        }

        var many = new CommandCounter();
        await ListAsync(counter: many);

        Assert.Equal(few.Count, many.Count);
    }

    [Theory]
    [InlineData(2, false, true)]
    // Hidden on the Health page, which doesn't make the source answer again.
    [InlineData(2, true, true)]
    [InlineData(0, false, false)]
    public async Task A_source_is_not_answering_once_its_series_have_failed_for_a_day(int days, bool hidden, bool expected)
    {
        SeedFailing("alpha", days, hidden);

        var sources = await ListAsync();

        Assert.Equal(expected, sources["alpha"].GetProperty("NotAnswering").GetBoolean());
        Assert.False(sources["beta"].GetProperty("NotAnswering").GetBoolean());
    }

    [Fact]
    public async Task A_switched_off_source_is_not_called_failing()
    {
        SeedFailing("alpha", days: 2, hidden: false);
        _settings.Set(SettingKeys.SourcesDisabled, "alpha");

        Assert.False((await ListAsync())["alpha"].GetProperty("NotAnswering").GetBoolean());
    }

    private void SeedFailing(string source, int days, bool hidden)
    {
        var mapping = Mapping(source);
        mapping.LastError = "403";
        _db.SeedSeries("Berserk", mappings: [mapping]);
        using var db = _db.NewContext();
        db.HealthChecks.Add(new HealthCheckRecord
        {
            Id = $"legacy:mapping:{db.SourceMappings.Single().Id}", Category = "library", Status = "warning", NotifiedStatus = "warning",
            MessageKey = "health.check.any", Acknowledged = hidden,
            ChangedAt = DateTime.UtcNow.AddDays(-days), CheckedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private static SourceMapping Mapping(string source, bool enabled = true) =>
        new() { SourceName = source, SourceSeriesId = "x", Enabled = enabled };

    private static int Count(JsonElement source) => source.GetProperty("SeriesCount").GetInt32();

    private async Task<Dictionary<string, JsonElement>> ListAsync(
        MakiPermission permission = MakiPermission.Admin, CommandCounter? counter = null)
    {
        var registry = new SourceRegistry(
            [new FakeSource { Name = "alpha" }, new FakeSource { Name = "beta" }, new FakeSource { Name = "gamma" }]);
        var controller = new SearchController(
            new TestLocalizer(), Array.Empty<IMetadataProvider>(), registry, new SourceAvailability(_settings, registry),
            new TestCurrentUser(1, permissions: permission), null!, _settings, NullLogger<SearchController>.Instance);
        await using var db = new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(counter ?? new CommandCounter()).Options);

        var result = Assert.IsType<OkObjectResult>(
            await controller.ListSources(db, new CustomRepositoryStore(_settings), CancellationToken.None));
        return JsonSerializer.SerializeToElement(result.Value).EnumerateArray()
            .ToDictionary(s => s.GetProperty("Name").GetString()!, s => s.Clone());
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
