using System.Threading.Channels;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// What source discovery leans on in <see cref="SourceMatchService"/>: unlinked entries never come
/// back by any path, a scoped run contacts nothing outside its allow-list, every run records what each
/// source said, and a main-title-only re-check never erases a suggestion an alt title found.
/// </summary>
public class SourceMatchRejectionTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeRelatedTitles _store = new();
    private readonly SourceMatchSearchCache _cache = new(TimeProvider.System);

    private const string DexUuid = "a1c7c817-4e59-43b7-9365-09675a149a6f";

    public void Dispose() => _db.Dispose();

    private readonly DownloadQueueService _queue =
        new(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);

    private SourceMatchService Service(Maki.Data.MakiDbContext context, params ISource[] sources) =>
        new(context, new SourceRegistry(sources),
            new FakeAppSettings().Set(SettingKeys.SourcePriorityOrder, string.Join(",", sources.Select(s => s.Name))),
            Sources.AllEnabled, new SourceExternalIdCache(TimeProvider.System), _cache,
            _store.Provider(), NullLogger<SourceMatchService>.Instance, _queue);

    private async Task<SourceMatchService.MatchRun> Run(
        int seriesId, SourceMatchService.MatchScope scope, params ISource[] sources)
    {
        var context = _db.NewContext();
        var series = await context.Series.Include(s => s.SourceMappings).FirstAsync(s => s.Id == seriesId);
        return await Service(context, sources).MatchAsync(series, scope, null, default);
    }

    private Task<SourceMatchService.MatchRun> Run(int seriesId, params ISource[] sources) =>
        Run(seriesId, SourceMatchService.MatchScope.Everything, sources);

    private void Reject(int seriesId, string source, string sourceSeriesId)
    {
        using var db = _db.NewContext();
        db.SourceMappingRejections.Add(new SourceMappingRejection
        {
            SeriesId = seriesId, SourceName = source, SourceSeriesId = sourceSeriesId
        });
        db.SaveChanges();
    }

    private List<SourceMapping> MappingsOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.SourceMappings.Where(m => m.SeriesId == seriesId).ToList();
    }

    private List<SourceSearchState> StatesOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.SourceSearchStates.Where(s => s.SeriesId == seriesId).ToList();
    }

    private static SourceSeriesResult Hit(string id, string title) => new(id, title, $"https://x.test/{id}");

    private static FakeSource CrossRefTarget(string name = "mangadex") => new()
    {
        Name = name,
        OnSearch = _ => [],
        OnGetSeries = id => new SourceSeriesDetail(id, "Whatever", $"https://{name}.test/{id}")
    };

    [Fact]
    public async Task An_unlinked_entry_is_not_matched_again_by_title()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        Reject(seriesId, "pill", "wrong");
        var source = new FakeSource { Name = "pill", OnSearch = _ => [Hit("wrong", "Hajime no Ippo")] };

        var run = await Run(seriesId, source);

        Assert.Empty(run.Mapped);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task Another_entry_on_the_same_source_still_matches()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        Reject(seriesId, "pill", "wrong");
        var source = new FakeSource
        {
            Name = "pill",
            OnSearch = _ => [Hit("wrong", "Hajime no Ippo"), Hit("right", "Hajime no Ippo!")]
        };

        await Run(seriesId, source);

        Assert.Equal("right", Assert.Single(MappingsOf(seriesId)).SourceSeriesId);
    }

    [Fact]
    public async Task An_unlinked_entry_is_not_matched_again_by_cross_id()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MalId = 13);
        Reject(seriesId, "pill", "wrong");
        var source = new FakeSource
        {
            Name = "pill",
            OnSearch = _ => [new SourceSeriesResult("wrong", "Completely Different", "https://x.test/wrong",
                ExternalIds: SourceExternalIds.From((ExternalIdService.Mal, "13")))]
        };

        await Run(seriesId, source);

        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task An_unlinked_entry_is_not_seeded_from_a_cross_reference_in_another_spelling()
    {
        // WeebCentral's search gives "{ULID}/{slug}", a cross-reference the bare ULID: one entry.
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MalId = 13);
        Reject(seriesId, "weebcentral", "01BAREULID/Hajime-no-Ippo");
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From(
                (ExternalIdService.Mal, "13"), (ExternalIdService.WeebCentral, "01BAREULID"))
        };
        var target = new FakeSource
        {
            Name = "weebcentral",
            OnSearch = _ => [],
            OnCanonical = id => id.Split('/', 2)[0],
            OnGetSeries = id => new SourceSeriesDetail(id, "Whatever", $"https://weebcentral.test/{id}")
        };

        var run = await Run(seriesId, confirming, target);

        Assert.Equal(["fake"], run.Mapped);
        Assert.Equal(0, target.GetSeriesCalls);
    }

    [Fact]
    public async Task A_cached_preview_match_that_was_unlinked_is_searched_again()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MangaBakaId = 42);
        var source = new FakeSource { Name = "pill", OnSearch = _ => [Hit("wrong", "Hajime no Ippo")] };
        using (var context = _db.NewContext())
        {
            var series = await context.Series.FirstAsync(s => s.Id == seriesId);
            var found = Channel.CreateUnbounded<SourceCandidate>();
            await Service(context, source).FindCandidatesAsync(series, found.Writer);
        }

        Reject(seriesId, "pill", "wrong");
        await Run(seriesId, source);

        Assert.Equal(2, source.SearchCalls);
        Assert.Empty(MappingsOf(seriesId));
    }

    [Fact]
    public async Task A_scoped_run_contacts_no_source_outside_it_not_even_to_seed()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MalId = 13);
        var confirming = new FakeSource
        {
            Name = "fake",
            OnSearch = _ => [Hit("a", "Hajime no Ippo")],
            OnExternalIds = _ => SourceExternalIds.From((ExternalIdService.Mal, "13"), (ExternalIdService.MangaDex, DexUuid))
        };
        var outside = CrossRefTarget();

        var run = await Run(seriesId,
            new SourceMatchService.MatchScope { Only = new HashSet<string> { "fake" }, Discovery = true },
            confirming, outside);

        Assert.Equal(["fake"], run.Mapped);
        Assert.Equal(0, outside.SearchCalls);
        Assert.Equal(0, outside.GetSeriesCalls);
    }

    [Fact]
    public async Task A_discovered_mapping_goes_after_the_series_own_order()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", mappings:
        [
            new SourceMapping { SourceName = "later", SourceSeriesId = "x", Priority = 1 },
            new SourceMapping { SourceName = "laterstill", SourceSeriesId = "y", Priority = 2 },
        ]);
        var first = new FakeSource { Name = "first", OnSearch = _ => [Hit("a", "Hajime no Ippo")] };

        var run = await Run(seriesId, new SourceMatchService.MatchScope { Discovery = true },
            first, new FakeSource { Name = "later" }, new FakeSource { Name = "laterstill" });

        var mapping = Assert.Single(run.Added);
        Assert.Equal(3, mapping.Priority);
        Assert.NotNull(mapping.DiscoveredAt);
        Assert.True(mapping.Id > 0);
    }

    [Fact]
    public async Task Each_asked_source_records_what_it_said_and_a_match_records_nothing()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var matched = new FakeSource { Name = "matched", OnSearch = _ => [Hit("a", "Hajime no Ippo")] };
        var empty = new FakeSource { Name = "empty", OnSearch = _ => [] };
        var broken = new FakeSource { Name = "broken", OnSearch = _ => throw new HttpRequestException("down") };
        var before = DateTime.UtcNow;

        await Run(seriesId, matched, empty, broken);

        var states = StatesOf(seriesId).ToDictionary(s => s.SourceName);
        Assert.DoesNotContain("matched", states.Keys);
        Assert.Equal(SourceSearchOutcome.NoMatch, states["empty"].LastOutcome);
        Assert.Equal(1, states["empty"].NoMatchStreak);
        Assert.InRange(states["empty"].NextSearchAt, before.AddDays(14 * 0.8), DateTime.UtcNow.AddDays(14 * 1.2));
        Assert.Equal(SourceSearchOutcome.Failed, states["broken"].LastOutcome);
        Assert.Equal(1, states["broken"].FailureStreak);
        Assert.Equal(0, states["broken"].NoMatchStreak);
        Assert.InRange(states["broken"].NextSearchAt, before.AddDays(0.8), DateTime.UtcNow.AddDays(1.2));
    }

    [Fact]
    public async Task A_later_match_drops_the_state_row()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var hits = new List<SourceSeriesResult>();
        var source = new FakeSource { Name = "pill", OnSearch = _ => hits };

        await Run(seriesId, source);
        Assert.Single(StatesOf(seriesId));

        hits.Add(Hit("a", "Hajime no Ippo"));
        await Run(seriesId, source);

        Assert.Empty(StatesOf(seriesId));
    }

    [Fact]
    public async Task A_main_title_only_search_skips_the_fallbacks_and_keeps_the_standing_suggestion()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s =>
            s.AltTitles = [new LocalizedTitle("Fighting Spirit", "en")]);
        using (var db = _db.NewContext())
        {
            db.SourceNearMisses.Add(new SourceNearMiss
            {
                SeriesId = seriesId, SourceName = "pill", SourceSeriesId = "alt", Title = "Fighting Spirits", Url = "u", Score = 0.5
            });
            db.SaveChanges();
        }

        var source = new FakeSource { Name = "pill", OnSearch = _ => [] };

        await Run(seriesId, new SourceMatchService.MatchScope
        {
            MainTitleOnly = new HashSet<string> { "pill" }, Discovery = true
        }, source);

        Assert.Equal(1, source.SearchCalls);
        using (var db = _db.NewContext())
        {
            Assert.Single(db.SourceNearMisses.Where(n => n.SeriesId == seriesId));
        }

        await Run(seriesId, source);

        Assert.Equal(3, source.SearchCalls);
        using (var db = _db.NewContext())
        {
            Assert.Empty(db.SourceNearMisses.Where(n => n.SeriesId == seriesId));
        }
    }

    [Fact]
    public async Task Removing_a_mapping_records_it_once_and_linking_it_again_forgets_it()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var registry = new SourceRegistry([new FakeSource { Name = "wc", OnCanonical = id => id.Split('/', 2)[0] }]);
        using (var db = _db.NewContext())
        {
            var mapping = new SourceMapping { SeriesId = seriesId, SourceName = "wc", SourceSeriesId = "ULID/slug" };
            await SourceMappingRejections.RejectAsync(db, registry, mapping, default);
            await db.SaveChangesAsync();
            await SourceMappingRejections.RejectAsync(db, registry,
                new SourceMapping { SeriesId = seriesId, SourceName = "wc", SourceSeriesId = "ULID/slug" }, default);
            await SourceMappingRejections.RejectAsync(db, registry,
                new SourceMapping { SeriesId = seriesId, SourceName = "wc", SourceSeriesId = "ULID" }, default);
            await db.SaveChangesAsync();
            Assert.Single(db.SourceMappingRejections);

            db.SourceSearchStates.Add(new SourceSearchState { SeriesId = seriesId, SourceName = "wc" });
            await db.SaveChangesAsync();
            await SourceMappingRejections.ForgetForLinkAsync(db, registry, seriesId, "wc", "ULID", default);
            await db.SaveChangesAsync();

            Assert.Empty(db.SourceMappingRejections);
            Assert.Empty(db.SourceSearchStates);
        }
    }

    [Fact]
    public async Task A_source_cooling_down_is_not_asked_and_records_nothing()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource { Name = "pill", OnSearch = _ => [] };
        _queue.EnterRateLimitCooldown("pill", TimeSpan.FromMinutes(5));

        var run = await Run(seriesId, source);

        Assert.Equal(0, source.SearchCalls);
        Assert.Empty(run.Failed);
        Assert.Empty(StatesOf(seriesId));
    }

    [Fact]
    public async Task A_429_on_a_cross_id_lookup_puts_the_source_in_its_cooldown()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MalId = 13);
        var source = new FakeSource
        {
            Name = "pill",
            OnSearch = _ => [Hit("a", "Something Else"), Hit("b", "Another Thing")],
            OnExternalIds = _ => throw new Maki.Core.Http.RateLimitException("slow down", TimeSpan.FromMinutes(2))
        };

        var run = await Run(seriesId, source);

        Assert.Equal(1, source.ExternalIdCalls);
        Assert.True(_queue.CooldownRemaining("pill") > TimeSpan.Zero);
        Assert.Equal(["pill"], run.Failed);
        Assert.Equal(SourceSearchOutcome.Failed, Assert.Single(StatesOf(seriesId)).LastOutcome);
    }

    [Fact]
    public async Task A_match_whose_entry_was_unlinked_mid_run_is_recorded_as_a_miss()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource
        {
            Name = "pill",
            OnSearch = _ =>
            {
                Reject(seriesId, "pill", "a");
                return [Hit("a", "Hajime no Ippo")];
            }
        };

        await Run(seriesId, source);

        Assert.Empty(MappingsOf(seriesId));
        Assert.Equal(SourceSearchOutcome.NoMatch, Assert.Single(StatesOf(seriesId)).LastOutcome);
    }

    [Fact]
    public async Task A_series_archived_during_a_discovery_run_gets_no_mapping()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource
        {
            Name = "pill",
            OnSearch = _ =>
            {
                using var db = _db.NewContext();
                db.Series.Single(s => s.Id == seriesId).ArchivedAt = DateTime.UtcNow;
                db.SaveChanges();
                return [Hit("a", "Hajime no Ippo")];
            }
        };

        var run = await Run(seriesId, new SourceMatchService.MatchScope { Discovery = true }, source);

        Assert.Empty(run.Added);
        Assert.Empty(MappingsOf(seriesId));
    }
}
