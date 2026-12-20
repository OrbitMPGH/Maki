namespace Maki.Api.Tests;
public class InboxAudienceResolverTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly InboxAudienceResolver _resolver;
    public InboxAudienceResolverTests() => _resolver = new InboxAudienceResolver(_db.ScopeFactory());
    public void Dispose() => _db.Dispose();
    [Fact] public async Task A_named_user_resolves_to_themselves() { var reader = _db.SeedUser("reader", MakiPermission.None); var ids = await _resolver.ResolveAsync(InboxAudience.User(reader)); Equal([reader], ids); }
    [Fact] public async Task A_disabled_account_receives_nothing() { var reader = _db.SeedUser("gone", MakiPermission.None, configure: u => u.Disabled = true); Empty(await _resolver.ResolveAsync(InboxAudience.User(reader))); }
    [Fact] public async Task An_unclaimed_placeholder_account_receives_nothing() { var pending = _db.SeedUser("placeholder", MakiPermission.Admin, configure: u => u.PendingSetup = true); Empty(await _resolver.ResolveAsync(InboxAudience.User(pending))); DoesNotContain(pending, await _resolver.ResolveAsync(InboxAudience.Admins)); }
    [Fact] public async Task Admins_resolves_to_the_admins_and_nobody_else() { var admin = _db.SeedUser("admin", MakiPermission.Admin); var reader = _db.SeedUser("reader", MakiPermission.DownloadChapters); var ids = await _resolver.ResolveAsync(InboxAudience.Admins); Contains(admin, ids); DoesNotContain(reader, ids); }
    [Fact] public async Task Series_trackers_are_the_people_with_progress_a_reading_state_or_a_request() {
        var seriesId = _db.SeedSeries();
        var rootFolderId = RootFolderOf(seriesId);
        var byProgress = _db.SeedUser("progress", MakiPermission.None);
        var byState = _db.SeedUser("state", MakiPermission.None);
        var byRequest = _db.SeedUser("requester", MakiPermission.None);
        var stranger = _db.SeedUser("stranger", MakiPermission.None);
        SeedProgress(byProgress, seriesId);
        SeedReadingState(byState, seriesId);
        SeedRequest(byRequest, seriesId);
        var ids = await _resolver.ResolveAsync(InboxAudience.SeriesTrackers(seriesId, rootFolderId));
        Contains(byProgress, ids);
        Contains(byState, ids);
        Contains(byRequest, ids);
        DoesNotContain(stranger, ids);
    }
    [Fact] public async Task A_tracker_who_cannot_see_the_root_folder_is_dropped() {
        var seriesId = _db.SeedSeries();
        var rootFolderId = RootFolderOf(seriesId);
        var revoked = _db.SeedUser("revoked", MakiPermission.None, allRootFolders: false);
        SeedProgress(revoked, seriesId);
        var granted = _db.SeedUser("granted", MakiPermission.None, allRootFolders: false);
        SeedProgress(granted, seriesId);
        SeedGrant(granted, rootFolderId);
        var ids = await _resolver.ResolveAsync(InboxAudience.SeriesTrackers(seriesId, rootFolderId));
        Contains(granted, ids);
        DoesNotContain(revoked, ids);
    }
    [Fact] public async Task Nobody_tracking_it_falls_back_to_the_admins_who_can_see_it() {
        var seriesId = _db.SeedSeries();
        var rootFolderId = RootFolderOf(seriesId);
        var admin = _db.SeedUser("admin", MakiPermission.Admin);
        var blindAdmin = _db.SeedUser("blind-admin", MakiPermission.Admin, allRootFolders: false);
        var reader = _db.SeedUser("reader", MakiPermission.DownloadChapters);
        var ids = await _resolver.ResolveAsync(InboxAudience.SeriesTrackers(seriesId, rootFolderId));
        Contains(admin, ids);
        DoesNotContain(blindAdmin, ids);
        DoesNotContain(reader, ids);
    }
    [Fact] public async Task A_tracked_series_does_not_also_notify_every_admin() {
        var seriesId = _db.SeedSeries();
        var rootFolderId = RootFolderOf(seriesId);
        var admin = _db.SeedUser("admin", MakiPermission.Admin);
        var reader = _db.SeedUser("reader", MakiPermission.None);
        SeedProgress(reader, seriesId);
        var ids = await _resolver.ResolveAsync(InboxAudience.SeriesTrackers(seriesId, rootFolderId));
        Equal([reader], ids);
        DoesNotContain(admin, ids);
    }
    [Fact] public async Task A_user_who_tracks_a_series_three_ways_is_named_once() {
        var seriesId = _db.SeedSeries();
        var rootFolderId = RootFolderOf(seriesId);
        var reader = _db.SeedUser("reader", MakiPermission.None);
        SeedProgress(reader, seriesId);
        SeedReadingState(reader, seriesId);
        SeedRequest(reader, seriesId);
        Equal([reader], await _resolver.ResolveAsync(InboxAudience.SeriesTrackers(seriesId, rootFolderId)));
    }
    private int RootFolderOf(int seriesId) { return _db.Query(db => db.Series.First(s => s.Id == seriesId).RootFolderId);}
    private void SeedProgress(int userId, int seriesId) {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 3, PageCount = 20, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
        db.SaveChanges();
    }
    private void SeedReadingState(int userId, int seriesId) {
        using var db = _db.NewContext();
        db.ReadingStates.Add(new ReadingState { UserId = userId, SeriesId = seriesId, Title = "Test Series", MaxChapter = 4, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
        db.SaveChanges();
    }
    private void SeedRequest(int userId, int seriesId) {
        using var db = _db.NewContext();
        db.SeriesRequests.Add(new SeriesRequest { UserId = userId, SeriesId = seriesId, Kind = SeriesRequestKind.Chapters, Status = SeriesRequestStatus.Approved, Title = "Test Series", Created = DateTime.UtcNow, });
        db.SaveChanges();
    }
    private void SeedGrant(int userId, int rootFolderId) {
        using var db = _db.NewContext();
        db.UserRootFolders.Add(new UserRootFolder { UserId = userId, RootFolderId = rootFolderId });
        db.SaveChanges();
    }
}
