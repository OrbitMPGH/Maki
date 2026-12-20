using Maki.Core.Notifications;
namespace Maki.Api.Tests;
public class SeriesMetadataChangeTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly RecordingInbox _inbox = new();
    private readonly RecordingNotifications _notifications = new();
    public void Dispose() => _db.Dispose();
    private static SeriesMetadata Provider(SeriesStatus status = SeriesStatus.Completed, int? chapters = 120) => new() { ProviderId = "42", Title = "Berserk", Status = status, TotalChapters = chapters, TotalVolumes = 41, };
    private int SeedOngoing(SeriesMetadataField locked = SeriesMetadataField.None) => _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.Status = SeriesStatus.Ongoing; s.TotalChapters = 120; s.TotalVolumes = 41; s.LockedFields = locked; });
    private async Task<bool> RefreshAndSave(int id, SeriesMetadata metadata) {
        await using var db = _db.NewContext();
        var log = ChangeLog(db);
        var series = await db.Series.SingleAsync(s => s.Id == id);
        var refreshed = await new SeriesMetadataRefreshService([new StubProvider(metadata)], null!, log).RefreshAsync(series, includeCover: false);
        await db.SaveChangesAsync();
        await log.PublishAsync();
        return refreshed;
    }
    [Fact] public async Task A_refresh_records_only_the_fields_that_changed() {
        var id = SeedOngoing();
        await RefreshAndSave(id, Provider());
        var change = Single(Changes(id));
        Equal(SeriesMetadataField.Status, change.Field);
        Equal("Ongoing", change.OldValue);
        Equal("Completed", change.NewValue);
        Equal(MetadataChangeSource.Refresh, change.Source);
        Null(change.UserId);
    }
    [Fact] public async Task A_second_identical_refresh_records_nothing() { var id = SeedOngoing(); await RefreshAndSave(id, Provider()); await RefreshAndSave(id, Provider()); Single(Changes(id)); Single(_inbox.Raised); }
    [Fact] public async Task A_refresh_records_a_new_synopsis_without_its_text_and_changed_genres_as_text() {
        var id = _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.Status = SeriesStatus.Ongoing; s.TotalChapters = 120; s.TotalVolumes = 41; s.Overview = "Old synopsis"; s.Genres = ["Action"]; });
        await RefreshAndSave(id, Provider(SeriesStatus.Ongoing) with { Description = "New synopsis", Genres = ["Action", "Drama"] });
        var changes = Changes(id).ToDictionary(c => c.Field);
        Equal(2, changes.Count);
        var overview = changes[SeriesMetadataField.Overview];
        Equal((null, null, MetadataChangeSource.Refresh), (overview.OldValue, overview.NewValue, overview.Source));
        var genres = changes[SeriesMetadataField.Genres];
        Equal(("Action", "Action, Drama", MetadataChangeSource.Refresh), (genres.OldValue, genres.NewValue, genres.Source));
    }
    [Fact] public async Task A_refresh_that_leaves_synopsis_and_genres_alone_records_neither() {
        var id = _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.Status = SeriesStatus.Ongoing; s.TotalChapters = 120; s.TotalVolumes = 41; s.Overview = "Same"; s.Genres = ["Action"]; });
        await RefreshAndSave(id, Provider(SeriesStatus.Ongoing) with { Description = "Same", Genres = ["Action"] });
        Empty(Changes(id));
    }
    [Fact] public async Task Counts_are_recorded_as_invariant_text() { var id = SeedOngoing(); await RefreshAndSave(id, Provider(SeriesStatus.Ongoing, chapters: 1250)); var change = Single(Changes(id)); Equal(SeriesMetadataField.TotalChapters, change.Field); Equal(("120", "1250"), (change.OldValue, change.NewValue)); }
    [Fact] public async Task A_locked_status_changes_nothing_and_tells_nobody() { var id = SeedOngoing(SeriesMetadataField.Status); await RefreshAndSave(id, Provider()); Empty(Changes(id)); Empty(_inbox.Raised); Empty(_notifications.Sent); }
    [Fact] public async Task A_status_change_notifies_the_series_trackers_and_the_outbound_connections() {
        var id = SeedOngoing();
        await RefreshAndSave(id, Provider());
        var (type, message, audience) = Single(_inbox.Raised);
        Equal(InboxEventType.SeriesStatusChanged, type);
        Equal(InboxAudience.SeriesTrackers(id, RootFolderOf(id)), audience);
        Equal(id, message.SeriesId);
        Equal("ongoing", message.Params!["from"]);
        Equal("completed", message.Params!["to"]);
        False(message.Params.ContainsKey("series"));
        var (eventType, outbound) = Single(_notifications.Sent);
        Equal(NotificationEventType.SeriesStatusChanged, eventType);
        Equal(id, outbound.SeriesId);
    }
    [Fact] public async Task Nothing_is_announced_until_the_change_is_published() {
        var id = SeedOngoing();
        await using var db = _db.NewContext();
        var log = ChangeLog(db);
        var series = await db.Series.SingleAsync(s => s.Id == id);
        await new SeriesMetadataRefreshService([new StubProvider(Provider())], null!, log).RefreshAsync(series, false);
        Empty(_inbox.Raised);
        Empty(Changes(id));
        await db.SaveChangesAsync();
        await log.PublishAsync();
        Single(_inbox.Raised);
    }
    [Fact] public async Task A_status_found_for_the_first_time_is_recorded_but_not_announced() {
        var id = _db.SeedSeries("Berserk", configure: s => s.MangaBakaId = 42);
        await RefreshAndSave(id, Provider(SeriesStatus.Ongoing, chapters: null) with { TotalVolumes = null });
        Equal(SeriesMetadataField.Status, Single(Changes(id)).Field);
        Empty(_inbox.Raised);
    }
    [Fact] public async Task The_audience_skips_trackers_without_folder_access_and_people_not_tracking() {
        var id = SeedOngoing();
        var reader = _db.SeedUser("reader", MakiPermission.None);
        var revoked = _db.SeedUser("revoked", MakiPermission.None, allRootFolders: false);
        var stranger = _db.SeedUser("stranger", MakiPermission.None);
        SeedProgress(reader, id);
        SeedProgress(revoked, id);
        await RefreshAndSave(id, Provider());
        var audience = Single(_inbox.Raised).Audience;
        var recipients = await new InboxAudienceResolver(_db.ScopeFactory()).ResolveAsync(audience);
        Equal([reader], recipients);
        DoesNotContain(stranger, recipients);
    }
    [Fact] public async Task A_user_edit_is_recorded_with_who_made_it_and_announced() {
        var id = SeedOngoing();
        var editor = _db.SeedUser("editor", MakiPermission.EditMetadata, configure: u => u.DisplayName = "Ed");
        await using (var db = _db.NewContext()) { await Controller(db, editor).Edit(id, new SeriesMetadataController.EditMetadataRequest(["status", "overview", "title"], Title: "Berserk", Status: "Hiatus", Overview: "Mine"), default); }
        var changes = Changes(id);
        Equal([SeriesMetadataField.Overview, SeriesMetadataField.Status], changes.Select(c => c.Field).Order().ToArray());
        All(changes, c => Equal((MetadataChangeSource.User, editor), (c.Source, c.UserId)));
        Null(changes.Single(c => c.Field == SeriesMetadataField.Overview).NewValue);
        Equal(InboxEventType.SeriesStatusChanged, Single(_inbox.Raised).Type);
        await using var read = _db.NewContext();
        var ok = IsType<OkObjectResult>(await Controller(read, editor).History(id, default));
        var history = IsAssignableFrom<IEnumerable<SeriesMetadataController.MetadataChangeDto>>(ok.Value).ToList();
        Equal(2, history.Count);
        All(history, h => Equal(("user", "Ed"), (h.Source, h.UserName)));
        Contains(history, h => h is { Field: "status", OldValue: "Ongoing", NewValue: "Hiatus" });
    }
    [Theory] [InlineData(false, false, null)]
    [InlineData(true, false, "editor-login")]
    [InlineData(false, true, "editor-login")]
    public async Task History_shows_a_login_name_only_to_an_admin_or_the_editor(bool viewerIsAdmin, bool viewerIsEditor, string? expected) {
        var id = SeedOngoing();
        var editor = _db.SeedUser("editor-login", MakiPermission.EditMetadata);
        var viewer = viewerIsEditor ? editor : _db.SeedUser("viewer", MakiPermission.None);
        await using (var db = _db.NewContext()) { await Controller(db, editor).Edit(id, new SeriesMetadataController.EditMetadataRequest(["status"], Status: "Hiatus"), default); }
        await using var read = _db.NewContext();
        var permissions = viewerIsAdmin ? MakiPermission.Admin : MakiPermission.None;
        var ok = IsType<OkObjectResult>(await Controller(read, viewer, permissions).History(id, default));
        Equal(expected, Single(IsAssignableFrom<IEnumerable<SeriesMetadataController.MetadataChangeDto>>(ok.Value)).UserName);
    }
    [Fact] public async Task History_shows_a_display_name_to_any_reader() {
        var id = SeedOngoing();
        var editor = _db.SeedUser("editor-login", MakiPermission.EditMetadata, configure: u => u.DisplayName = "Ed");
        var viewer = _db.SeedUser("viewer", MakiPermission.None);
        await using (var db = _db.NewContext()) { await Controller(db, editor).Edit(id, new SeriesMetadataController.EditMetadataRequest(["status"], Status: "Hiatus"), default); }
        await using var read = _db.NewContext();
        var ok = IsType<OkObjectResult>(await Controller(read, viewer, MakiPermission.None).History(id, default));
        Equal("Ed", Single(IsAssignableFrom<IEnumerable<SeriesMetadataController.MetadataChangeDto>>(ok.Value)).UserName);
    }
    [Fact] public async Task History_is_newest_first() {
        var id = SeedOngoing();
        await using (var db = _db.NewContext()) {
            db.SeriesMetadataChanges.AddRange(new SeriesMetadataChange { SeriesId = id, Field = SeriesMetadataField.Title, ChangedAtUtc = new DateTime(2026, 1, 1) }, new SeriesMetadataChange { SeriesId = id, Field = SeriesMetadataField.Status, ChangedAtUtc = new DateTime(2026, 3, 1) },
                new SeriesMetadataChange { SeriesId = id, Field = SeriesMetadataField.Genres, ChangedAtUtc = new DateTime(2026, 2, 1) });
            await db.SaveChangesAsync();
        }
        await using var read = _db.NewContext();
        var ok = IsType<OkObjectResult>(await Controller(read, 1).History(id, default));
        var history = IsAssignableFrom<IEnumerable<SeriesMetadataController.MetadataChangeDto>>(ok.Value);
        Equal(["status", "genres", "title"], history.Select(h => h.Field));
    }
    [Fact] public async Task History_of_a_series_out_of_reach_is_not_found() { var id = SeedOngoing(); var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false); await using var db = _db.NewContext(reader, allRootFolders: false); NotFoundRes(await Controller(db, reader).History(id, default)); }
    private SeriesMetadataChangeLog ChangeLog(MakiDbContext db) => new(db, _inbox, _notifications, LocaleRes, Loc, TimeProvider.System, NullLogger<SeriesMetadataChangeLog>.Instance);
    private SeriesMetadataController Controller(MakiDbContext db, int userId, MakiPermission permissions = MakiPermission.Admin) =>
        new(Loc, db, new SeriesMetadataRefreshService([new StubProvider(Provider())], null!), ChangeLog(db), new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance), new TestCurrentUser(userId, permissions: permissions), new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(),
                _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance));
    private List<SeriesMetadataChange> Changes(int seriesId) { return _db.Query(db => db.SeriesMetadataChanges.AsNoTracking().Where(c => c.SeriesId == seriesId).ToList());}
    private int RootFolderOf(int seriesId) { return _db.Query(db => db.Series.First(s => s.Id == seriesId).RootFolderId);}
    private void SeedProgress(int userId, int seriesId) {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = db.Chapters.Count() + 1, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 3, PageCount = 20, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
        db.SaveChanges();
    }
    private sealed class StubProvider(SeriesMetadata metadata) : IMetadataProvider {
        public string Name => "stub";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) => Task.FromResult<SeriesMetadata?>(metadata);
    }
}
