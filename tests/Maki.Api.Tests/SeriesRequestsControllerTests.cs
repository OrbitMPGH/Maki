using Maki.Api.Hubs; using Maki.Core.Metadata;
namespace Maki.Api.Tests;
public class SeriesRequestsControllerTests : IDisposable {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly TestDb _db = new();
    private readonly DownloadQueueService _queue;
    private readonly DownloadBatchNotifier _batches;
    private readonly RecordingBroadcaster _events = new();
    private readonly FakeMetadataProvider _metadata = new();
    private readonly int _reader;
    private readonly int _admin;
    private readonly List<decimal> _fakeChapterNumbers = [];
    public SeriesRequestsControllerTests() {
        var fakeSource = new FakeSource { Name = "fake", OnListChapters = _ => [.. _fakeChapterNumbers.Select(n => new SourceChapter("fake", "s", n.ToString(), n.ToString(), n, null, null, "en", null)), new SourceChapter("fake", "s", "oneshot", null, null, null, null, "en", null)] };
        var resolver = Sources.Resolver(new SourceRegistry([fakeSource])); _queue = new DownloadQueueService(_db.ScopeFactory(), new StoppedClock(T0), resolver, NullLogger<DownloadQueueService>.Instance);
        _batches = new DownloadBatchNotifier(new RecordingNotifications(), _inbox, new TestLocalizer(), new TestUserLocaleResolver(), new StoppedClock(T0), NullLogger<DownloadBatchNotifier>.Instance);
        _reader = _db.SeedUser("reader", MakiPermission.None); _admin = _db.SeedUser("admin", MakiPermission.Admin);
    }
    private readonly RecordingInbox _inbox = new();
    private readonly RecordingNotifications _notifications = new();
    public void Dispose() { _batches.Dispose(); _db.Dispose(); }
    private SeriesRequestsController Controller(int userId, string userName, MakiPermission permissions, IReadOnlySet<int>? rootFolderIds = null, bool loginNamesVisible = false) {
        var db = _db.NewContext(userId, allRootFolders: rootFolderIds is null);
        var creation = new SeriesCreationService(db, [_metadata], coverService: null!, sourceMatchService: null!, chapterSyncService: null!, sourceMatchQueue: new SourceMatchQueue(), stats: null!, identity: null!, appSettings: new FakeAppSettings(), naming: new NamingService(new FakeAppSettings()),
            notifications: _notifications, locales: new TestUserLocaleResolver(), catalog: new TestLocalizer(), localizer: new TestLocalizer(),
            logger: NullLogger<SeriesCreationService>.Instance);
        return new SeriesRequestsController(new TestLocalizer(), new TestUserLocaleResolver(), db, creation, _queue, _batches, _inbox, _notifications, new SeriesRequestSubmitter(db, [_metadata], _events, _inbox, _notifications, new TestUserLocaleResolver(), new TestLocalizer(), NullLogger<SeriesRequestSubmitter>.Instance), new TestCurrentUser(userId, userName, permissions,
                allRootFolders: rootFolderIds is null, rootFolderIds: rootFolderIds),
            NullLogger<SeriesRequestsController>.Instance,
            new FakeAppSettings().Set(SettingKeys.LoginNamesVisible, loginNamesVisible ? "true" : "false"));
    }
    private SeriesRequestsController AsReader() => Controller(_reader, "reader", MakiPermission.None);
    private SeriesRequestsController AsAdmin() => Controller(_admin, "admin", MakiPermission.Admin);
    private static T Body<T>(IActionResult result) => (T)((ObjectResult)result).Value!;
    private int SeedSeriesWithChapters(params decimal[] numbers) {
        var seriesId = _db.SeedSeries(mappings: new SourceMapping { SourceName = "fake", SourceSeriesId = "s", Url = "https://fake.test", Priority = 1, Enabled = true });
        using var db = _db.NewContext();
        foreach (var number in numbers) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, Language = "en" });
        }
        db.SaveChanges(); _fakeChapterNumbers.AddRange(numbers); return seriesId;
    }
    [Fact] public async Task A_note_longer_than_the_limit_is_refused() {
        var result = await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1", Note: new string('a', SeriesRequest.NoteMaxLength + 1)), default);
        var body = Assert.IsType<BadRequestObjectResult>(result).Value; Assert.Equal("error.requests.noteTooLong", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        Assert.Empty(check.SeriesRequests.IgnoreQueryFilters());
    }
    [Fact] public async Task A_requester_sees_only_their_own_requests() {
        await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);
        using (var db = _db.NewContext()) {
            db.SeriesRequests.Add(new SeriesRequest { UserId = _admin, Kind = SeriesRequestKind.NewSeries, MetadataProviderId = "2", Title = "Somebody else's", Created = T0.UtcDateTime });
            await db.SaveChangesAsync();
        }
        var mine = Body<List<SeriesRequestDto>>(await AsReader().List("all", default)); Assert.Single(mine); Assert.Equal(_reader, mine[0].UserId);
    }
    [Fact] public async Task An_admin_sees_everybody_s_requests() { await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default); var all = Body<List<SeriesRequestDto>>(await AsAdmin().List("all", default)); Assert.Single(all); Assert.Equal("reader", all[0].RequestedBy); }
    [Fact] public async Task Creating_a_request_pings_the_admins() { await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default); Assert.Single(_events.Requested); Assert.Equal("reader", _events.Requested[0].RequestedBy); }
    [Fact] public async Task Creating_a_request_sends_an_outbound_notification() {
        var seriesId = SeedSeriesWithChapters(1, 2, 3); await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2), default); var (type, message) = Assert.Single(_notifications.Sent);
        Assert.Equal(Maki.Core.Notifications.NotificationEventType.RequestSubmitted, type); Assert.Equal(seriesId, message.SeriesId); Assert.Contains("user=reader", message.Body); Assert.Contains("range=from", message.Body);
        Assert.Contains("start=2", message.Body);
    }
    [Fact] public async Task Rejecting_sends_a_warning_outbound_naming_the_requester() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default)); _notifications.Sent.Clear();
        await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(null), default); var (type, message) = Assert.Single(_notifications.Sent); Assert.Equal(Maki.Core.Notifications.NotificationEventType.RequestResolved, type);
        Assert.Equal(Maki.Core.Notifications.NotificationLevel.Warning, message.Level); Assert.Contains("outcome=rejected", message.Body); Assert.Contains("user=reader", message.Body);
    }
    [Fact] public async Task Approving_a_new_series_request_announces_the_add_and_the_resolution() {
        var existing = _db.SeedSeries(); int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == existing)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "987"), default)); _notifications.Sent.Clear();
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));
        var added = Assert.Single(_notifications.Sent, n => n.Type == Maki.Core.Notifications.NotificationEventType.SeriesAdded).Message; Assert.Equal(approved.SeriesId, added.SeriesId);
        Assert.Equal($"/series/{approved.SeriesId}", added.Url);
        Assert.Contains("hasRequester=yes", added.Body); Assert.Contains("user=reader", added.Body); var resolved = Assert.Single(_notifications.Sent, n => n.Type == Maki.Core.Notifications.NotificationEventType.RequestResolved).Message;
        Assert.Equal(Maki.Core.Notifications.NotificationLevel.Info, resolved.Level); Assert.Contains("outcome=approved", resolved.Body);
    }
    [Fact] public async Task A_second_identical_pending_request_is_refused() { var body = new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"); await AsReader().Create(body, default); var second = await AsReader().Create(body, default); Assert.IsType<ConflictObjectResult>(second); }
    [Fact] public async Task A_second_identical_request_while_the_first_is_claimed_is_refused() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        using (var db = _db.NewContext()) { var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id); request.Status = SeriesRequestStatus.Processing; request.ApprovalClaimedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(); }
        var second = await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default); Assert.IsType<ConflictObjectResult>(second);
    }
    [Fact] public async Task An_inverted_range_is_refused() { var result = await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1", ChapterStart: 40, ChapterEnd: 10), default); Assert.IsType<BadRequestObjectResult>(result); }
    [Fact] public async Task An_undefined_numeric_kind_is_refused() { var result = await AsReader().Create(new CreateSeriesRequestBody("999"), default); Assert.IsType<BadRequestObjectResult>(result); }
    [Fact] public async Task Requesting_a_series_the_library_already_holds_is_refused() { _db.SeedSeries(configure: s => s.MangaBakaId = 1); var result = await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default); Assert.IsType<ConflictObjectResult>(result); }
    [Fact] public async Task A_new_series_above_the_requesters_rating_ceiling_is_refused() {
        _metadata.ContentRating = "pornographic"; var result = await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default); Assert.Equal(403, ((ObjectResult)result).StatusCode);
        using var db = _db.NewContext();
        Assert.Empty(db.SeriesRequests.IgnoreQueryFilters().ToList());
    }
    [Fact] public async Task The_resolved_and_pending_filters_split_on_requests_still_being_approved() {
        await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);
        using (var db = _db.NewContext()) {
            foreach (var (providerId, status) in new[] { ("2", SeriesRequestStatus.Processing), ("3", SeriesRequestStatus.Approved) }) {
                db.SeriesRequests.Add(new SeriesRequest { UserId = _reader, Kind = SeriesRequestKind.NewSeries, MetadataProviderId = providerId, Title = providerId, Status = status, Created = T0.UtcDateTime });
            }
            await db.SaveChangesAsync();
        }
        var resolved = Body<List<SeriesRequestDto>>(await AsAdmin().List("resolved", default)); Assert.Equal(["3"], resolved.Select(r => r.Title)); var pending = Body<List<SeriesRequestDto>>(await AsAdmin().List("pending", default));
        Assert.Equal(["2", "Series 1"], pending.Select(r => r.Title).Order(StringComparer.Ordinal));
    }
    [Fact] public async Task A_chapters_request_whose_series_was_deleted_is_not_approved() {
        var seriesId = SeedSeriesWithChapters(1m, 2m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        using (var db = _db.NewContext()) { db.Series.Remove(db.Series.Single(s => s.Id == seriesId)); await db.SaveChangesAsync(); }
        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default); var body = Assert.IsType<ConflictObjectResult>(result).Value;
        Assert.Equal("error.requests.seriesGone", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Pending, check.SeriesRequests.IgnoreQueryFilters().Single().Status);
    }
    [Fact] public async Task Approving_a_bounded_chapter_request_queues_only_that_range() {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2, ChapterEnd: 4), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default)); Assert.Equal("Approved", approved.Status); Assert.Equal(3, approved.QueuedCount);
        using var db = _db.NewContext();
        var queuedNumbers = db.DownloadQueue.Join(db.Chapters, q => q.ChapterId, c => c.Id, (_, c) => c.Number).OrderBy(n => n).ToList(); Assert.Equal([2m, 3m, 4m], queuedNumbers);
    }
    [Fact] public async Task An_unbounded_chapter_request_queues_everything_including_one_shots() {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        using (var db = _db.NewContext()) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, Language = "en" });
            await db.SaveChangesAsync();
        }
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default)); Assert.Equal(3, approved.QueuedCount);
    }
    [Fact] public async Task A_bounded_request_skips_unnumbered_chapters() {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        using (var db = _db.NewContext()) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, Language = "en" });
            await db.SaveChangesAsync();
        }
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 2), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default)); Assert.Equal(2, approved.QueuedCount);
    }
    [Fact]
    public async Task A_new_series_request_needs_a_root_folder_to_approve() { var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default)); var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default); Assert.IsType<BadRequestObjectResult>(result); }
    [Fact] public async Task Approving_an_already_approved_chapters_request_again_returns_already_resolved() {
        var seriesId = SeedSeriesWithChapters(1m, 2m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default); var second = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default); var body = Assert.IsType<ConflictObjectResult>(second).Value;
        Assert.Equal("error.requests.alreadyResolved", body!.GetType().GetProperty("code")!.GetValue(body));
    }
    [Fact] public async Task A_provider_failure_during_approval_releases_the_claim_and_leaves_the_request_pending() {
        var rootSeriesId = _db.SeedSeries(); int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "111"), default)); _metadata.ThrowForProviderId = "111";
        await Assert.ThrowsAsync<InvalidOperationException>(() => AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));
        using var db2 = _db.NewContext();
        var request = await db2.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id); Assert.Equal(SeriesRequestStatus.Pending, request.Status); Assert.Null(request.ApprovalClaimedAtUtc);
    }
    [Fact] public async Task Approving_a_request_for_an_already_imported_series_still_links_it() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "555"), default)); var existingSeriesId = _db.SeedSeries(configure: s => s.MangaBakaId = 555);
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == existingSeriesId)).RootFolderId;
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default)); Assert.Equal("Approved", approved.Status);
        Assert.Equal(existingSeriesId, approved.SeriesId);
    }
    [Fact] public async Task Approving_a_request_for_an_archived_series_answers_archivedExists_and_keeps_it_pending() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "556"), default));
        var archivedId = _db.SeedSeries(configure: s => { s.MangaBakaId = 556; s.ArchivedAt = DateTime.UtcNow; });
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == archivedId)).RootFolderId;
        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default); var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value); Assert.Equal("error.series.archivedExists", body.GetProperty("code").GetString()); Assert.Equal(archivedId, body.GetProperty("seriesId").GetInt32());
        using var verify = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Pending, (await verify.SeriesRequests.SingleAsync(r => r.Id == created.Id)).Status);
    }
    [Fact] public async Task Approving_for_an_archived_series_the_admin_cannot_see_resolves_like_any_copy_already_there() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "557"), default));
        var archivedId = _db.SeedSeries(configure: s => { s.MangaBakaId = 557; s.ArchivedAt = DateTime.UtcNow; });
        var otherSeriesId = _db.SeedSeries("Elsewhere"); int granted; var scopedAdmin = _db.SeedUser("scopedadmin", MakiPermission.Admin, allRootFolders: false);
        using (var db = _db.NewContext()) {
            granted = (await db.Series.SingleAsync(s => s.Id == otherSeriesId)).RootFolderId;
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = scopedAdmin, RootFolderId = granted });
            await db.SaveChangesAsync();
        }
        var result = await Controller(scopedAdmin, "scopedadmin", MakiPermission.Admin, new HashSet<int> { granted }).Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: granted), default);
        var approved = Body<SeriesRequestDto>(result); Assert.Equal("Approved", approved.Status); Assert.Equal(archivedId, approved.SeriesId); Assert.Equal(0, approved.QueuedCount);
    }
    [Fact] public async Task Approving_a_chapter_request_on_an_archived_series_the_admin_cannot_see_is_the_plain_already_exists() {
        var seriesId = SeedSeriesWithChapters(1, 2, 3); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2), default));
        var otherSeriesId = _db.SeedSeries("Elsewhere"); int granted; var scopedAdmin = _db.SeedUser("scopedadmin", MakiPermission.Admin, allRootFolders: false);
        using (var db = _db.NewContext()) {
            (await db.Series.SingleAsync(s => s.Id == seriesId)).ArchivedAt = DateTime.UtcNow; granted = (await db.Series.SingleAsync(s => s.Id == otherSeriesId)).RootFolderId;
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = scopedAdmin, RootFolderId = granted });
            await db.SaveChangesAsync();
        }
        var result = await Controller(scopedAdmin, "scopedadmin", MakiPermission.Admin, new HashSet<int> { granted }).Approve(created.Id, new ApproveSeriesRequestBody(), default);
        var conflict = Assert.IsType<ConflictObjectResult>(result); var body = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value); Assert.Equal("error.series.alreadyExists", body.GetProperty("code").GetString());
        Assert.False(body.TryGetProperty("seriesId", out _));
        using var verify = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Pending, (await verify.SeriesRequests.SingleAsync(r => r.Id == created.Id)).Status); Assert.Empty(verify.DownloadQueue.Where(q => q.SeriesId == seriesId));
    }
    [Fact] public async Task Approving_a_chapter_request_on_a_series_archived_since_answers_archivedExists_and_queues_nothing() {
        var seriesId = SeedSeriesWithChapters(1, 2, 3); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2), default));
        using (var db = _db.NewContext()) { (await db.Series.SingleAsync(s => s.Id == seriesId)).ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync(); }
        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default); var conflict = Assert.IsType<ConflictObjectResult>(result); var body = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value);
        Assert.Equal("error.series.archivedExists", body.GetProperty("code").GetString()); Assert.Equal(seriesId, body.GetProperty("seriesId").GetInt32());
        using var verify = _db.NewContext();
        var request = await verify.SeriesRequests.SingleAsync(r => r.Id == created.Id); Assert.Equal(SeriesRequestStatus.Pending, request.Status); Assert.Null(request.ApprovalClaimedAtUtc);
        Assert.Empty(verify.DownloadQueue.Where(q => q.SeriesId == seriesId));
    }
    [Fact] public async Task New_series_approval_credits_the_requester_once_and_resumes_without_recreating() {
        var rootSeriesId = _db.SeedSeries(); int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "987"), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default)); Assert.Equal("Approved", approved.Status); Assert.NotNull(approved.SeriesId);
        using (var db = _db.NewContext()) {
            var attributed = await db.UserSeriesStates.SingleAsync(s => s.SeriesId == approved.SeriesId); Assert.Equal(_reader, attributed.UserId); Assert.Equal("request", attributed.AddedFrom);
            Assert.NotNull(attributed.AddedToLibraryAtUtc); var request = await db.SeriesRequests.SingleAsync(r => r.Id == created.Id); request.Status = SeriesRequestStatus.Processing;
            request.ApprovalClaimedAtUtc = DateTime.UtcNow.AddHours(-1); request.ResolvedAt = null; await db.SaveChangesAsync();
        }
        var resumed = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default)); Assert.Equal(approved.SeriesId, resumed.SeriesId);
        using var check = _db.NewContext();
        Assert.Single(await check.Series.Where(s => s.MangaBakaId == 987).ToListAsync()); Assert.Single(await check.UserSeriesStates.Where(s => s.SeriesId == approved.SeriesId).ToListAsync());
    }
    [Fact] public async Task Approval_keeps_a_receipt_and_refuses_to_recreate_a_series_that_was_deleted() {
        var rootSeriesId = _db.SeedSeries(); int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "654"), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));
        using (var db = _db.NewContext()) {
            var receipt = await db.RecommendationMutationReceipts.IgnoreQueryFilters().SingleAsync(); Assert.Equal(_reader, receipt.UserId); Assert.Equal("add", receipt.Operation);
            db.Series.Remove(await db.Series.SingleAsync(s => s.Id == approved.SeriesId)); await db.SaveChangesAsync(); var request = await db.SeriesRequests.SingleAsync(r => r.Id == created.Id);
            request.Status = SeriesRequestStatus.Pending; request.ResolvedAt = null; await db.SaveChangesAsync();
        }
        var retry = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default); Assert.IsType<ConflictObjectResult>(retry);
        using var check = _db.NewContext();
        Assert.Empty(await check.Series.Where(s => s.MangaBakaId == 654).ToListAsync()); Assert.Equal(SeriesRequestStatus.Pending, (await check.SeriesRequests.SingleAsync(r => r.Id == created.Id)).Status);
    }
    [Fact] public async Task Replaying_an_approval_whose_series_was_archived_since_answers_archived_in_library() {
        var rootSeriesId = _db.SeedSeries(); int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "655"), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));
        await using var scoped = _db.NewContext(_admin);
        (await scoped.Series.SingleAsync(s => s.Id == approved.SeriesId)).ArchivedAt = DateTime.UtcNow; await scoped.SaveChangesAsync(); var request = await scoped.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
        var creation = new SeriesCreationService(scoped, [_metadata], coverService: null!, sourceMatchService: null!, chapterSyncService: null!, sourceMatchQueue: new SourceMatchQueue(), stats: null!, identity: null!, appSettings: new FakeAppSettings(), naming: new NamingService(new FakeAppSettings()),
            notifications: _notifications, locales: new TestUserLocaleResolver(), catalog: new TestLocalizer(),
            localizer: new TestLocalizer(), logger: NullLogger<SeriesCreationService>.Instance);
        var replay = await creation.CreateAsync("655", rootFolderId, monitored: true, null, default, attributedUserId: request.UserId, addedFrom: "request", originatingRequest: request, clientMutationId: SeriesCreationResult.MutationIdFor(request));
        Assert.Null(replay.Series); Assert.Equal(SeriesCreationError.ArchivedInLibrary, replay.Error); Assert.Equal(approved.SeriesId, replay.ExistingSeriesId);
    }
    [Fact] public async Task An_admin_can_narrow_a_pending_range_and_the_original_is_kept() {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default)); Assert.Null(created.ChapterEnd);
        var edited = Body<SeriesRequestDto>(await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 2), default)); Assert.Equal(1m, edited.ChapterStart); Assert.Equal(2m, edited.ChapterEnd); Assert.Equal("admin", edited.EditedBy);
        Assert.NotNull(edited.EditedAt); Assert.Null(edited.OriginalChapterStart); Assert.Null(edited.OriginalChapterEnd); var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default));
        Assert.Equal(2, approved.QueuedCount);
    }
    [Fact] public async Task A_second_edit_keeps_the_requester_s_original_bounds() {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 100), default));
        await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 10), default); var twice = Body<SeriesRequestDto>(await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 3), default)); Assert.Equal(3m, twice.ChapterEnd);
        Assert.Equal(1m, twice.OriginalChapterStart); Assert.Equal(100m, twice.OriginalChapterEnd);
    }
    [Fact] public async Task An_edit_that_changes_nothing_records_no_edit() {
        var seriesId = SeedSeriesWithChapters(1m, 2m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 2), default));
        var edited = Body<SeriesRequestDto>(await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 2), default)); Assert.Null(edited.EditedAt); Assert.Null(edited.EditedBy);
    }
    [Fact] public async Task An_inverted_range_is_refused_on_edit() {
        var seriesId = SeedSeriesWithChapters(1m, 2m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        Assert.IsType<BadRequestObjectResult>(await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(40, 10), default));
    }
    [Fact] public async Task Editing_a_claimed_request_conflicts() {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m); var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        using (var db = _db.NewContext()) { var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id); request.Status = SeriesRequestStatus.Processing; request.ApprovalClaimedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(); }
        var result = await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 2), default); var body = Assert.IsType<ConflictObjectResult>(result).Value;
        Assert.Equal("error.requests.approvalInProgress", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        var unchanged = await check.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id); Assert.Null(unchanged.ChapterStart); Assert.Null(unchanged.ChapterEnd);
    }
    [Fact] public async Task Editing_a_range_onto_one_already_pending_for_the_same_series_conflicts() {
        using (var db = _db.NewContext()) {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX IX_SeriesRequests_Pending_Identity
                ON SeriesRequests (
                    UserId,
                    Kind,
                    COALESCE(MetadataProviderId, ''),
                    COALESCE(SeriesId, -1),
                    COALESCE(ChapterStart, -1),
                    COALESCE(ChapterEnd, -1)
                )
                WHERE Status = 0;
                """);
        }
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m); await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 2), default);
        var second = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 3, ChapterEnd: 4), default));
        var result = await AsAdmin().Edit(second.Id, new EditSeriesRequestBody(1, 2), default); var body = Assert.IsType<ConflictObjectResult>(result).Value;
        Assert.Equal("error.requests.alreadyPending", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        var unchanged = await check.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == second.Id); Assert.Equal(3m, unchanged.ChapterStart); Assert.Equal(4m, unchanged.ChapterEnd); Assert.Null(unchanged.EditedAt);
    }
    [Fact] public async Task A_resolved_request_cannot_be_edited() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default)); await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(), default);
        Assert.IsType<ConflictObjectResult>(await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 10), default));
    }
    [Fact] public async Task Rejecting_an_already_approved_request_is_refused() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        using (var db = _db.NewContext()) { var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id); request.Status = SeriesRequestStatus.Approved; request.ResolvedAt = DateTime.UtcNow; await db.SaveChangesAsync(); }
        var rejected = await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("Too late."), default); var body = Assert.IsType<ConflictObjectResult>(rejected).Value;
        Assert.Equal("error.requests.alreadyResolved", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Approved, (await check.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id)).Status);
    }
    [Fact] public async Task Rejecting_records_who_and_why() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        var rejected = Body<SeriesRequestDto>(await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("Licensed here."), default)); Assert.Equal("Rejected", rejected.Status); Assert.Equal("admin", rejected.ResolvedBy);
        Assert.Equal("Licensed here.", rejected.ResolutionNote);
    }
    [Fact] public async Task A_requester_does_not_see_the_login_name_of_an_admin_without_a_display_name() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default)); await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("Licensed here."), default);
        var mine = Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default))); Assert.Equal("reader", mine.RequestedBy); Assert.Null(mine.ResolvedBy);
        var shown = Assert.Single(Body<List<SeriesRequestDto>>(await Controller(_reader, "reader", MakiPermission.None, loginNamesVisible: true).List(ct: default))); Assert.Equal("admin", shown.ResolvedBy);
    }
    [Fact] public async Task A_requester_can_withdraw_their_own_pending_request() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default)); Assert.IsType<NoContentResult>(await AsReader().Delete(created.Id, default));
        Assert.Empty(Body<List<SeriesRequestDto>>(await AsAdmin().List("all", default)));
    }
    [Fact] public async Task A_requester_cannot_delete_a_resolved_request() {
        var created = Body<SeriesRequestDto>(await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default)); await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(), default);
        Assert.IsType<ConflictObjectResult>(await AsReader().Delete(created.Id, default));
    }
    [Fact] public async Task A_requester_cannot_delete_somebody_else_s_request() {
        using (var db = _db.NewContext()) {
            db.SeriesRequests.Add(new SeriesRequest { UserId = _admin, Kind = SeriesRequestKind.NewSeries, MetadataProviderId = "2", Title = "Not theirs", Created = T0.UtcDateTime });
            await db.SaveChangesAsync();
        }
        var id = _db.NewContext().SeriesRequests.IgnoreQueryFilters().Single().Id; Assert.IsType<NotFoundResult>(await AsReader().Delete(id, default));
    }
    private sealed class RecordingBroadcaster() : EventBroadcaster(null!, null!) {
        public List<(int Id, string Title, string RequestedBy)> Requested { get; } = [];
        public override Task SeriesRequested(int requestId, string title, string requestedBy) { Requested.Add((requestId, title, requestedBy)); return Task.CompletedTask; }
    }
    private sealed class FakeMetadataProvider : IMetadataProvider {
        public string Name => "fake";
        public string? ThrowForProviderId { get; set; }
        public string ContentRating { get; set; } = "safe";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) {
            if (providerId == ThrowForProviderId) { throw new InvalidOperationException("Provider unavailable."); }
            return Task.FromResult<SeriesMetadata?>(new SeriesMetadata { ProviderId = providerId, Title = $"Series {providerId}", MangaBakaId = int.Parse(providerId), Year = 2020, ContentRating = ContentRating, });
        }
    }
}
