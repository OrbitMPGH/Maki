using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Metadata;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A series with no provider ids is keyed by its title in the stats log. Renaming it by hand must
/// carry its history to the new key, touch nobody else's rows, and leave adoption of a later re-add
/// working.
/// </summary>
public class SeriesMetadataIdentityTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task An_id_less_series_keeps_its_history_through_an_edit_and_a_reset()
    {
        var id = _db.SeedSeries("Old Name");
        var other = _db.SeedSeries("Old Name");
        SeedEvent(id, SeriesIdentity.ForTitle("Old Name"));
        SeedEvent(other, SeriesIdentity.ForTitle("Old Name"));

        await Edit(id, "New Name");

        Assert.Equal([SeriesIdentity.ForTitle("New Name")], Keys(id));
        Assert.Equal([SeriesIdentity.ForTitle("Old Name")], Keys(other));

        await using (var db = _db.NewContext())
        {
            await Controller(db).Reset(id, new SeriesMetadataController.ResetMetadataRequest(["title"]), CancellationToken.None);
        }

        // No provider to restore from, so the title and with it the key stay where the edit put them.
        await using var read = _db.NewContext();
        var series = await read.Series.SingleAsync(s => s.Id == id);
        Assert.Equal(SeriesIdentity.For(series), Assert.Single(Keys(id)));
        Assert.Equal([SeriesIdentity.ForTitle("Old Name")], Keys(other));
    }

    // The refresh job saves once per chunk: two old ids the dump merged into one, refreshed in the same chunk, both
    // passed a check of the database alone and gave two series the same MangaBaka id.
    [Fact]
    public async Task Two_series_refreshed_together_do_not_both_adopt_one_merged_id()
    {
        var first = _db.SeedSeries("First", configure: s => s.MangaBakaId = 1);
        var second = _db.SeedSeries("Second", configure: s => s.MangaBakaId = 2);

        await using (var db = _db.NewContext())
        {
            foreach (var row in await db.Series.Where(s => s.Id == first || s.Id == second).OrderBy(s => s.Id).ToListAsync())
            {
                var (before, key) = (row.MangaBakaId, SeriesIdentity.For(row));
                row.MangaBakaId = 3;
                await SeriesIdentityService.SettleRefreshAsync(db, row, before, key, CancellationToken.None);
            }

            await db.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var ids = await read.Series.Where(s => s.Id == first || s.Id == second)
            .OrderBy(s => s.Id).Select(s => s.MangaBakaId).ToListAsync();
        Assert.Equal([3, 2], ids);
    }

    [Fact]
    public async Task A_series_with_provider_ids_keeps_its_key()
    {
        var id = _db.SeedSeries("Old Name", configure: s => s.MangaBakaId = 42);
        SeedEvent(id, "mb:42");

        await Edit(id, "New Name");

        Assert.Equal(["mb:42"], Keys(id));
    }

    [Fact]
    public async Task A_re_added_copy_under_the_new_title_still_adopts_the_history()
    {
        var id = _db.SeedSeries("Old Name");
        SeedEvent(id, SeriesIdentity.ForTitle("Old Name"));
        await Edit(id, "New Name");

        await using var db = _db.NewContext();
        await db.StatsEvents.ExecuteUpdateAsync(u => u.SetProperty(e => e.SeriesId, (int?)null));
        var readded = _db.SeedSeries("New Name");
        var series = await db.Series.SingleAsync(s => s.Id == readded);

        var (events, _) = await new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance)
            .AdoptOrphansAsync(series, CancellationToken.None);

        Assert.Equal(1, events);
        Assert.Equal([SeriesIdentity.ForTitle("New Name")], Keys(readded));
    }

    private async Task Edit(int id, string title)
    {
        await using var db = _db.NewContext();
        await Controller(db).Edit(
            id, new SeriesMetadataController.EditMetadataRequest(["title"], Title: title), CancellationToken.None);
    }

    private void SeedEvent(int seriesId, string key)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = StatsEventType.ChaptersRead,
            Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            UserId = 1,
            SeriesId = seriesId,
            SeriesKey = key,
            SeriesTitle = "Old Name",
        });
        db.SaveChanges();
    }

    private List<string?> Keys(int seriesId)
    {
        using var db = _db.NewContext();
        return db.StatsEvents.Where(e => e.SeriesId == seriesId).Select(e => e.SeriesKey).ToList();
    }

    private SeriesMetadataController Controller(MakiDbContext db) =>
        new(new TestLocalizer(), db, new SeriesMetadataRefreshService([new NoProvider()], null!),
            new SeriesMetadataChangeLog(db, new RecordingInbox(), new RecordingNotifications(),
                new TestUserLocaleResolver(), new TestLocalizer(), TimeProvider.System,
                NullLogger<SeriesMetadataChangeLog>.Instance),
            new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance),
            new TestCurrentUser(1),
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(),
                _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance));

    private sealed class NoProvider : IMetadataProvider
    {
        public string Name => "stub";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) =>
            Task.FromResult<SeriesMetadata?>(null);
    }

    // The Kavita pass takes a saved match before the series' own id, so a guess made for the old identity
    // kept sending progress to the wrong entry.
    [Fact]
    public async Task A_new_identity_drops_automatic_tracker_matches_that_name_another_entry()
    {
        var id = _db.SeedSeries("Harbour");
        var other = _db.SeedSeries("Other");
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        await using (var db = _db.NewContext())
        {
            db.ReadingStates.AddRange(
                new ReadingState { UserId = alice, SeriesId = id, KavitaSeriesId = 7, Title = "Harbour" },
                new ReadingState { UserId = bob, SeriesId = id, KavitaSeriesId = 7, Title = "Harbour" },
                new ReadingState { UserId = alice, SeriesId = other, KavitaSeriesId = 8, Title = "Other" });
            db.ScrobbleMappings.AddRange(
                Match(alice, 7, "anilist", "100", "search"), Match(alice, 7, "mal", "5", "derived"),
                Match(alice, 7, "kitsu", "300", "weblink"), Match(alice, 8, "anilist", "100", "search"),
                Match(bob, 7, "anilist", "100", "manual"), Match(bob, 7, "mal", "", "ignored"),
                Match(bob, 7, "mangaupdates", "abc", "search"));
            db.ScrobbleSyncStates.AddRange(
                new ScrobbleSyncState { UserId = alice, KavitaSeriesId = 7, Service = "anilist", Chapter = 9 },
                new ScrobbleSyncState { UserId = bob, KavitaSeriesId = 7, Service = "anilist", Chapter = 9 });
            await db.SaveChangesAsync();
        }

        await using (var db = _db.NewContext())
        {
            var series = await db.Series.SingleAsync(s => s.Id == id);
            var key = SeriesIdentity.For(series);
            (series.MangaBakaId, series.AniListId, series.MalId, series.MangaUpdatesId) = (1, 200, 5, "ABC");
            await SeriesIdentityService.SettleRefreshAsync(db, series, null, key, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        // MyAnimeList and MangaUpdates name the same entry as before; the series has no Kitsu id to judge by.
        Assert.Equal(
            [(alice, 7, "kitsu"), (alice, 7, "mal"), (alice, 8, "anilist"),
             (bob, 7, "anilist"), (bob, 7, "mal"), (bob, 7, "mangaupdates")],
            (await read.ScrobbleMappings.IgnoreQueryFilters().ToListAsync())
                .Select(m => (m.UserId, m.KavitaSeriesId, m.Service)).Order());
        Assert.Equal(bob, (await read.ScrobbleSyncStates.IgnoreQueryFilters().SingleAsync()).UserId);
    }

    // With a MangaBaka id the identity stays the same when AniList's id arrives later.
    [Fact]
    public async Task A_tracker_id_that_arrives_later_replaces_the_match_searched_for_it()
    {
        var id = _db.SeedSeries("Harbour", configure: s => s.MangaBakaId = 1);
        var alice = _db.SeedUser("alice");
        await using (var db = _db.NewContext())
        {
            db.ReadingStates.Add(new ReadingState { UserId = alice, SeriesId = id, KavitaSeriesId = 7, Title = "Harbour" });
            db.ScrobbleMappings.AddRange(Match(alice, 7, "anilist", "100", "search"), Match(alice, 7, "mal", "5", "search"));
            await db.SaveChangesAsync();
        }

        async Task<List<string>> RefreshAsync(Action<Series> apply)
        {
            await using var db = _db.NewContext();
            var series = await db.Series.SingleAsync(s => s.Id == id);
            var key = SeriesIdentity.For(series);
            apply(series);
            await SeriesIdentityService.SettleRefreshAsync(db, series, 1, key, CancellationToken.None);
            await db.SaveChangesAsync();
            return await db.ScrobbleMappings.IgnoreQueryFilters().OrderBy(m => m.Service).Select(m => m.Service).ToListAsync();
        }

        Assert.Equal(["anilist", "mal"], await RefreshAsync(s => s.Title = "Harbour Town"));
        Assert.Equal(["mal"], await RefreshAsync(s => s.AniListId = 200));
    }

    // The new entry often has no id for a tracker, and the old match was then kept and used.
    [Fact]
    public async Task A_series_matched_to_another_work_drops_automatic_matches_it_has_no_id_for()
    {
        var id = _db.SeedSeries("Harbour", configure: s => (s.MangaBakaId, s.AniListId) = (1, 100));
        var alice = _db.SeedUser("alice");
        await using (var db = _db.NewContext())
        {
            db.ReadingStates.Add(new ReadingState { UserId = alice, SeriesId = id, KavitaSeriesId = 7, Title = "Harbour" });
            db.ScrobbleMappings.AddRange(
                Match(alice, 7, "anilist", "100", "library"), Match(alice, 7, "kitsu", "300", "manual"),
                Match(alice, 7, "mal", "", "ignored"));
            db.ScrobbleSyncStates.Add(
                new ScrobbleSyncState { UserId = alice, KavitaSeriesId = 7, Service = "anilist", Chapter = 9 });
            await db.SaveChangesAsync();
        }

        await using (var db = _db.NewContext())
        {
            var series = await db.Series.SingleAsync(s => s.Id == id);
            var key = SeriesIdentity.For(series);
            (series.MangaBakaId, series.AniListId) = (2, null);
            await SeriesIdentityService.SettleRefreshAsync(db, series, 1, key, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        Assert.Equal(["kitsu", "mal"],
            (await read.ScrobbleMappings.IgnoreQueryFilters().ToListAsync()).Select(m => m.Service).Order());
        Assert.Empty(await read.ScrobbleSyncStates.IgnoreQueryFilters().ToListAsync());
    }

    private static ScrobbleMapping Match(int userId, int kavitaSeriesId, string service, string remoteId, string method) => new()
    {
        UserId = userId, KavitaSeriesId = kavitaSeriesId, Service = service, RemoteId = remoteId, Method = method,
        Title = "Harbour",
    };
}
