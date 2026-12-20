using Maki.Core.Scrobbling;
namespace Maki.Api.Tests;
public class AnimeSignalSyncTests : IDisposable {
    private readonly TestDb _fixture = new();
    public void Dispose() => _fixture.Dispose();
    private void OptIn(int userId) {
        using var db = _fixture.NewContext();
        db.UserSettings.Add(new UserSetting { UserId = userId, Key = SettingKeys.RecommendationsAnimeSignalsEnabled, Value = "true", });
        db.SaveChanges();
    }
    private AnimeSignalSyncService Service(FakeAnimeListSource source) => new(_fixture.ScopeFactory(), new FakeAnimeSignalSources(source), new MangaBakaLocalStore(new MangaBakaDumpOptions("", Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance), new FakeAppSettings(), new FakeUserSettingsStore(_fixture), NullLogger<AnimeSignalSyncService>.Instance);
    [Fact] public async Task A_timed_out_relation_lookup_does_not_fail_the_pass() {
        var userId = _fixture.SeedUser(); OptIn(userId);
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Times out", 8, AnimeWatchStatus.Completed), new AnimeListEntry(2, "Resolves fine", 9, AnimeWatchStatus.Completed), new AnimeListEntry(3, "Also fine", 7, AnimeWatchStatus.Completed),], failing: 1);
        var summary = await Service(source).SyncUserAsync(userId, CancellationToken.None); Assert.Equal(3, summary.Fetched); Assert.Equal(1, summary.LookupFailures); Assert.Equal(2, summary.Looked);
        using var db = _fixture.NewContext();
        var rows = await db.AnimeSignals.Where(x => x.UserId == userId).ToDictionaryAsync(x => x.AnimeId); Assert.Null(rows[1].MatchAttemptedAtUtc); Assert.NotNull(rows[2].MatchAttemptedAtUtc); Assert.NotNull(rows[3].MatchAttemptedAtUtc);
    }
    [Fact] public async Task Only_unscored_completed_and_watching_entries_are_stored() {
        var userId = _fixture.SeedUser(); OptIn(userId);
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Unscored completed", null, AnimeWatchStatus.Completed), new AnimeListEntry(2, "Unscored watching", null, AnimeWatchStatus.Watching), new AnimeListEntry(3, "Unscored planning", null, AnimeWatchStatus.Planning), new AnimeListEntry(4, "Unscored dropped", null, AnimeWatchStatus.Dropped),
                new AnimeListEntry(5, "Unscored on hold", null, AnimeWatchStatus.OnHold),
                new AnimeListEntry(6, "Scored planning", 8, AnimeWatchStatus.Planning),
            ],
            failing: 0);
        var summary = await Service(source).SyncUserAsync(userId, CancellationToken.None); Assert.Equal(6, summary.Fetched); Assert.Equal(3, summary.Looked);
        using var db = _fixture.NewContext();
        var ids = await db.AnimeSignals.Where(x => x.UserId == userId).Select(x => x.AnimeId).OrderBy(x => x).ToListAsync(); Assert.Equal([1L, 2L, 6L], ids);
    }
    [Fact] public async Task A_stored_row_that_comes_back_unscored_and_dropped_is_removed() {
        var userId = _fixture.SeedUser(); OptIn(userId); SeedRow(userId, 1, null, AnimeWatchStatus.Completed); SeedRow(userId, 2, null, AnimeWatchStatus.Completed);
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Anime 1", null, AnimeWatchStatus.Dropped), new AnimeListEntry(2, "Anime 2", null, AnimeWatchStatus.Completed),], failing: 0);
        var summary = await Service(source).SyncUserAsync(userId, CancellationToken.None); Assert.Equal(1, summary.Removed);
        using var db = _fixture.NewContext();
        var row = Assert.Single(await db.AnimeSignals.Where(x => x.UserId == userId).ToListAsync()); Assert.Equal(2, row.AnimeId);
    }
    [Fact] public async Task An_existing_row_gains_format_and_progress_on_refresh() {
        var userId = _fixture.SeedUser(); OptIn(userId); SeedRow(userId, 1, 8, AnimeWatchStatus.Watching);
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Anime 1", 8, AnimeWatchStatus.Completed, Format: "ONA", Episodes: 12, Progress: 12)], failing: 0);
        var summary = await Service(source).SyncUserAsync(userId, CancellationToken.None); Assert.Equal(0, summary.Looked);
        using var db = _fixture.NewContext();
        var row = Assert.Single(await db.AnimeSignals.Where(x => x.UserId == userId).ToListAsync()); Assert.Equal("ONA", row.Format); Assert.Equal(12, row.Progress); Assert.Equal(12, row.Episodes);
        Assert.Equal(AnimeWatchStatus.Completed, row.Status);
    }
    [Fact] public async Task An_unavailable_dump_does_not_wipe_stored_catalogue_ids() {
        var userId = _fixture.SeedUser(); OptIn(userId); SeedRow(userId, 1, 8, AnimeWatchStatus.Completed);
        using (var seed = _fixture.NewContext()) { var row = seed.AnimeSignals.Single(x => x.UserId == userId); row.AniListMangaId = 5; row.MangaBakaId = 99L; seed.SaveChanges(); }
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Anime 1", 8, AnimeWatchStatus.Completed)], failing: 0); var summary = await Service(source).SyncUserAsync(userId, CancellationToken.None);
        Assert.Equal(1, summary.Matched);
        using var db = _fixture.NewContext();
        Assert.Equal(99L, Assert.Single(await db.AnimeSignals.Where(x => x.UserId == userId).ToListAsync()).MangaBakaId);
    }
    private void SeedRow(int userId, long animeId, int? score, AnimeWatchStatus status) {
        using var seed = _fixture.NewContext();
        seed.AnimeSignals.Add(new AnimeSignal { UserId = userId, Service = "mal", AnimeId = animeId, Title = $"Anime {animeId}", Score = score, Status = status, UpdatedAtUtc = DateTime.UtcNow, MatchAttemptedAtUtc = DateTime.UtcNow, });
        seed.SaveChanges();
    }
    [Fact] public async Task A_source_disabled_mid_run_ends_with_no_rows_for_it() {
        var userId = _fixture.SeedUser(); OptIn(userId); SeedRow(userId, 1, 8, AnimeWatchStatus.Completed); FakeAnimeSignalSources? sources = null;
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Anime 1", 8, AnimeWatchStatus.Completed)], failing: 0, onListed: () => sources!.Enabled = false); sources = new FakeAnimeSignalSources(source);
        var service = new AnimeSignalSyncService(_fixture.ScopeFactory(), sources, new MangaBakaLocalStore(new MangaBakaDumpOptions("", Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance), new FakeAppSettings(), new FakeUserSettingsStore(_fixture), NullLogger<AnimeSignalSyncService>.Instance);
        var summary = await service.SyncUserAsync(userId, CancellationToken.None); Assert.Equal(1, summary.Removed);
        using var db = _fixture.NewContext();
        Assert.Empty(await db.AnimeSignals.Where(x => x.UserId == userId).ToListAsync());
    }
    [Fact] public async Task A_failing_source_does_not_advance_the_global_sync_gate() {
        var userId = _fixture.SeedUser(); OptIn(userId); var source = new FakeAnimeListSource([], failing: 0, throwOnList: true); var appSettings = new FakeAppSettings();
        var service = new AnimeSignalSyncService(_fixture.ScopeFactory(), new FakeAnimeSignalSources(source), new MangaBakaLocalStore(new MangaBakaDumpOptions("", Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance), appSettings, new FakeUserSettingsStore(_fixture), NullLogger<AnimeSignalSyncService>.Instance);
        await service.TickAsync(force: true, CancellationToken.None); Assert.Null(await appSettings.GetAsync(SettingKeys.RecommendationsAnimeSignalsLastSyncAt));
    }
    [Fact] public async Task A_truncated_source_keeps_rows_that_were_not_in_the_fetched_page() {
        var userId = _fixture.SeedUser(); OptIn(userId); SeedRow(userId, 1, 8, AnimeWatchStatus.Completed);
        var source = new FakeAnimeListSource([new AnimeListEntry(2, "Anime 2", 7, AnimeWatchStatus.Completed)], failing: 0, truncated: true); var summary = await Service(source).SyncUserAsync(userId, CancellationToken.None);
        Assert.Equal(0, summary.Removed);
        using var db = _fixture.NewContext();
        var ids = await db.AnimeSignals.Where(x => x.UserId == userId).Select(x => x.AnimeId).OrderBy(x => x).ToListAsync(); Assert.Equal([1L, 2L], ids);
    }
    [Fact] public async Task A_sync_that_reads_a_list_moves_the_signal_revision() {
        var userId = _fixture.SeedUser(); OptIn(userId); var source = new FakeAnimeListSource([new AnimeListEntry(1, "Anime 1", 8, AnimeWatchStatus.Completed)], failing: 0);
        await Service(source).SyncUserAsync(userId, CancellationToken.None);
        using var db = _fixture.NewContext();
        var versions = await RecommendationFeedbackService.VersionsAsync(db, userId); Assert.Equal(1, versions.SignalRevision); Assert.Equal(0, versions.FeedbackRevision);
    }
    [Fact] public async Task A_real_cancellation_still_propagates() {
        var userId = _fixture.SeedUser(); OptIn(userId);
        using var cts = new CancellationTokenSource();
        var source = new FakeAnimeListSource([new AnimeListEntry(1, "Cancelled mid-lookup", 8, AnimeWatchStatus.Completed)], failing: 1, cancelWith: cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(source).SyncUserAsync(userId, cts.Token));
    }
    private sealed class FakeAnimeSignalSources(FakeAnimeListSource source) : AnimeSignalSources(null!, null!) {
        public bool Enabled = true;
        public override Task<IReadOnlyList<IAnimeListSource>> EnabledAsync(int userId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IAnimeListSource>>([source]);
        public override Task<bool> EnabledForAsync(int userId, string service, CancellationToken ct = default) => Task.FromResult(Enabled);
    }
    private sealed class FakeAnimeListSource(IReadOnlyList<AnimeListEntry> entries, long failing, CancellationTokenSource? cancelWith = null, Action? onListed = null, bool truncated = false, bool throwOnList = false) : IAnimeListSource, IScrobbleTracker {
        public string Name => "mal";
        public string Label => "MyAnimeList";
        public bool UsesOAuth => true;
        public Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default) {
            onListed?.Invoke();
            if (throwOnList) { throw new TrackerException("simulated list failure"); }
            return Task.FromResult(new AnimeListResult(entries, truncated));
        }
        public Task<AnimeRelatedManga?> RelatedMangaAsync(int userId, long animeId, CancellationToken ct = default) {
            if (animeId == failing) {
                if (cancelWith is { } cts) { cts.Cancel(); ct.ThrowIfCancellationRequested(); }
                throw new TaskCanceledException("simulated MAL timeout");
            }
            return Task.FromResult<AnimeRelatedManga?>(new AnimeRelatedManga(null, 999));
        }
        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) => Task.FromResult<string?>("reader");
        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) => throw new NotSupportedException();
        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) => throw new NotSupportedException();
        public string EntryUrl(string remoteId) => throw new NotSupportedException();
    }
    private sealed class FakeUserSettingsStore(TestDb db) : IUserSettingsStore {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) { using var context = db.NewContext(); return Task.FromResult(context.UserSettings.Where(s => s.UserId == userId && s.Key == key).Select(s => s.Value).FirstOrDefault()); }
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) {
            using var context = db.NewContext();
            var row = context.UserSettings.FirstOrDefault(s => s.UserId == userId && s.Key == key);
            if (row is null) {
                if (!string.IsNullOrWhiteSpace(value)) {
                    context.UserSettings.Add(new UserSetting { UserId = userId, Key = key, Value = value });
                }
            } else if (string.IsNullOrWhiteSpace(value)) { context.UserSettings.Remove(row); }
            else { row.Value = value; }
            context.SaveChanges(); return Task.CompletedTask;
        }
    }
}
