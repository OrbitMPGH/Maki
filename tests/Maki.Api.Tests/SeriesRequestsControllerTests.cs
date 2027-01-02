using System.Data.Common;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Metadata;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The request queue a user without <see cref="MakiPermission.AddSeries"/> files into: who can see
/// whose rows, and what approving one actually queues.
/// </summary>
public class SeriesRequestsControllerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new();
    private readonly DownloadQueueService _queue;
    private readonly DownloadBatchNotifier _batches;
    private readonly RecordingBroadcaster _events = new();
    private readonly FakeMetadataProvider _metadata = new();

    private readonly int _reader;
    private readonly int _admin;

    // Fed by SeedSeriesWithChapters so the "fake" source below reports exactly the chapters a test
    // seeded, letting EnqueueChapterAsync's resolve-at-enqueue-time lookup actually match them.
    private readonly List<decimal> _fakeChapterNumbers = [];

    /// <summary>Runs in the middle of an approval, while it asks the source for the chapters it queues.</summary>
    private Action? _whileListing;

    public SeriesRequestsControllerTests()
    {
        var fakeSource = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
            {
                _whileListing?.Invoke();
                return [
                .. _fakeChapterNumbers.Select(n =>
                    new SourceChapter("fake", "s", n.ToString(), n.ToString(), n, null, null, "en", null)),
                // Covers the unbounded-request tests, which also queue a numberless one-shot.
                new SourceChapter("fake", "s", "oneshot", null, null, null, null, "en", null)
                ];
            }
        };
        var resolver = Sources.Resolver(new SourceRegistry([fakeSource]));
        _queue = new DownloadQueueService(_db.ScopeFactory(), new StoppedClock(T0), resolver, NullLogger<DownloadQueueService>.Instance);
        _batches = new DownloadBatchNotifier(
            new RecordingNotifications(), _inbox, new TestLocalizer(), new TestUserLocaleResolver(),
            new StoppedClock(T0),
            NullLogger<DownloadBatchNotifier>.Instance);

        _reader = _db.SeedUser("reader", MakiPermission.None);
        _admin = _db.SeedUser("admin", MakiPermission.Admin);
    }

    private readonly RecordingInbox _inbox = new();
    private readonly RecordingNotifications _notifications = new();

    public void Dispose()
    {
        _batches.Dispose();
        _db.Dispose();
    }

    private SeriesRequestsController Controller(
        int userId, string userName, MakiPermission permissions, IReadOnlySet<int>? rootFolderIds = null,
        bool loginNamesVisible = false, MakiDbContext? context = null, MangaBakaLocalStore? catalogue = null)
    {
        var db = context ?? _db.NewContext(userId, allRootFolders: rootFolderIds is null);
        var creation = new SeriesCreationService(
            db, [_metadata],
            coverService: null!, sourceMatchService: null!, chapterSyncService: null!,
            sourceMatchQueue: new SourceMatchQueue(),
            stats: null!, identity: null!, appSettings: new FakeAppSettings(),
            naming: new NamingService(new FakeAppSettings()),
            notifications: _notifications, locales: new TestUserLocaleResolver(), catalog: new TestLocalizer(), localizer: new TestLocalizer(),
            logger: NullLogger<SeriesCreationService>.Instance);

        return new SeriesRequestsController(
            new TestLocalizer(),
            new TestUserLocaleResolver(),
            db, creation, _queue, _batches, _inbox, _notifications,
            new SeriesRequestSubmitter(
                db, [_metadata], _events, _inbox, _notifications, new TestUserLocaleResolver(), new TestLocalizer(),
                NullLogger<SeriesRequestSubmitter>.Instance),
            new TestCurrentUser(userId, userName, permissions,
                allRootFolders: rootFolderIds is null, rootFolderIds: rootFolderIds),
            NullLogger<SeriesRequestsController>.Instance,
            new FakeAppSettings().Set(SettingKeys.LoginNamesVisible, loginNamesVisible ? "true" : "false"),
            catalogue,
            _events);
    }

    private SeriesRequestsController AsReader() => Controller(_reader, "reader", MakiPermission.None);

    private SeriesRequestsController AsAdmin() => Controller(_admin, "admin", MakiPermission.Admin);

    private static T Body<T>(IActionResult result) => (T)((ObjectResult)result).Value!;

    /// <summary>Seeds a series with chapters at the given numbers, none of which have a file.</summary>
    private int SeedSeriesWithChapters(params decimal[] numbers)
    {
        var seriesId = _db.SeedSeries(mappings: new SourceMapping
        {
            SourceName = "fake",
            SourceSeriesId = "s",
            Url = "https://fake.test",
            Priority = 1,
            Enabled = true
        });

        using var db = _db.NewContext();
        foreach (var number in numbers)
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, Language = "en" });
        }

        db.SaveChanges();
        _fakeChapterNumbers.AddRange(numbers);
        return seriesId;
    }

    // ---- visibility ----

    // Any account can file requests, and an admin's list returned every note in full (bug hunt L11-03).
    [Fact]
    public async Task A_note_longer_than_the_limit_is_refused()
    {
        var result = await AsReader().Create(new CreateSeriesRequestBody(
            "NewSeries", MetadataProviderId: "1", Note: new string('a', SeriesRequest.NoteMaxLength + 1)), default);

        var body = Assert.IsType<BadRequestObjectResult>(result).Value;
        Assert.Equal("error.requests.noteTooLong", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        Assert.Empty(check.SeriesRequests.IgnoreQueryFilters());
    }

    [Fact]
    public async Task A_requester_sees_only_their_own_requests()
    {
        await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);

        using (var db = _db.NewContext())
        {
            db.SeriesRequests.Add(new SeriesRequest
            {
                UserId = _admin,
                Kind = SeriesRequestKind.NewSeries,
                MetadataProviderId = "2",
                Title = "Somebody else's",
                Created = T0.UtcDateTime
            });
            await db.SaveChangesAsync();
        }

        var mine = Body<List<SeriesRequestDto>>(await AsReader().List("all", default));

        Assert.Single(mine);
        Assert.Equal(_reader, mine[0].UserId);
    }

    [Fact]
    public async Task An_admin_sees_everybody_s_requests()
    {
        await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);

        var all = Body<List<SeriesRequestDto>>(await AsAdmin().List("all", default));

        Assert.Single(all);
        Assert.Equal("reader", all[0].RequestedBy);
    }

    [Fact]
    public async Task Creating_a_request_pings_the_admins()
    {
        await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);

        Assert.Single(_events.Requested);
        Assert.Equal("reader", _events.Requested[0].RequestedBy);
    }

    [Fact]
    public async Task Creating_a_request_sends_an_outbound_notification()
    {
        var seriesId = SeedSeriesWithChapters(1, 2, 3);

        await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2), default);

        var (type, message) = Assert.Single(_notifications.Sent);
        Assert.Equal(Maki.Core.Notifications.NotificationEventType.RequestSubmitted, type);
        Assert.Equal(seriesId, message.SeriesId);
        Assert.Contains("user=reader", message.Body);
        Assert.Contains("range=from", message.Body);
        Assert.Contains("start=2", message.Body);
    }

    [Fact]
    public async Task Rejecting_sends_a_warning_outbound_naming_the_requester()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        _notifications.Sent.Clear();

        await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(null), default);

        var (type, message) = Assert.Single(_notifications.Sent);
        Assert.Equal(Maki.Core.Notifications.NotificationEventType.RequestResolved, type);
        Assert.Equal(Maki.Core.Notifications.NotificationLevel.Warning, message.Level);
        Assert.Contains("outcome=rejected", message.Body);
        Assert.Contains("user=reader", message.Body);
    }

    [Fact]
    public async Task Approving_a_new_series_request_announces_the_add_and_the_resolution()
    {
        var existing = _db.SeedSeries();
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == existing)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "987"), default));
        _notifications.Sent.Clear();

        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));

        var added = Assert.Single(_notifications.Sent,
            n => n.Type == Maki.Core.Notifications.NotificationEventType.SeriesAdded).Message;
        Assert.Equal(approved.SeriesId, added.SeriesId);
        Assert.Equal($"/series/{approved.SeriesId}", added.Url);
        Assert.Contains("hasRequester=yes", added.Body);
        Assert.Contains("user=reader", added.Body);
        var resolved = Assert.Single(_notifications.Sent,
            n => n.Type == Maki.Core.Notifications.NotificationEventType.RequestResolved).Message;
        Assert.Equal(Maki.Core.Notifications.NotificationLevel.Info, resolved.Level);
        Assert.Contains("outcome=approved", resolved.Body);
    }

    // ---- validation ----

    [Fact]
    public async Task A_second_identical_pending_request_is_refused()
    {
        var body = new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1");

        await AsReader().Create(body, default);
        var second = await AsReader().Create(body, default);

        Assert.IsType<ConflictObjectResult>(second);
    }

    /// <summary>
    /// The partial unique index only covers Pending rows, so the pre-check has to answer for
    /// Processing too: nothing about the index stops a second identical submit while the first is
    /// claimed, and the request being worked on right now is exactly as much "already asked for" as
    /// a plain pending one.
    /// </summary>
    [Fact]
    public async Task A_second_identical_request_while_the_first_is_claimed_is_refused()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));

        using (var db = _db.NewContext())
        {
            var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
            request.Status = SeriesRequestStatus.Processing;
            request.ApprovalClaimedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var second = await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);

        Assert.IsType<ConflictObjectResult>(second);
    }

    [Fact]
    public async Task An_inverted_range_is_refused()
    {
        var result = await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1", ChapterStart: 40, ChapterEnd: 10),
            default);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    /// <summary>
    /// <c>Enum.TryParse</c> alone accepts any numeric string as long as it parses, defined member or
    /// not. "999" is not a real <see cref="SeriesRequestKind"/>, and letting it through would create
    /// a row no switch in the controller knows how to resolve.
    /// </summary>
    [Fact]
    public async Task An_undefined_numeric_kind_is_refused()
    {
        var result = await AsReader().Create(new CreateSeriesRequestBody("999"), default);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Requesting_a_series_the_library_already_holds_is_refused()
    {
        _db.SeedSeries(configure: s => s.MangaBakaId = 1);

        var result = await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task A_new_series_above_the_requesters_rating_ceiling_is_refused()
    {
        _metadata.ContentRating = "pornographic";

        var result = await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);

        Assert.Equal(403, ((ObjectResult)result).StatusCode);
        using var db = _db.NewContext();
        Assert.Empty(db.SeriesRequests.IgnoreQueryFilters().ToList());
    }

    [Fact]
    public async Task The_resolved_and_pending_filters_split_on_requests_still_being_approved()
    {
        await AsReader().Create(new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default);
        using (var db = _db.NewContext())
        {
            foreach (var (providerId, status) in new[]
                     {
                         ("2", SeriesRequestStatus.Processing), ("3", SeriesRequestStatus.Approved)
                     })
            {
                db.SeriesRequests.Add(new SeriesRequest
                {
                    UserId = _reader,
                    Kind = SeriesRequestKind.NewSeries,
                    MetadataProviderId = providerId,
                    Title = providerId,
                    Status = status,
                    Created = T0.UtcDateTime
                });
            }

            await db.SaveChangesAsync();
        }

        var resolved = Body<List<SeriesRequestDto>>(await AsAdmin().List("resolved", default));

        Assert.Equal(["3"], resolved.Select(r => r.Title));

        var pending = Body<List<SeriesRequestDto>>(await AsAdmin().List("pending", default));
        Assert.Equal(["2", "Series 1"], pending.Select(r => r.Title).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_chapters_request_whose_series_was_deleted_is_not_approved()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        using (var db = _db.NewContext())
        {
            db.Series.Remove(db.Series.Single(s => s.Id == seriesId));
            await db.SaveChangesAsync();
        }

        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default);

        var body = Assert.IsType<ConflictObjectResult>(result).Value;
        Assert.Equal("error.requests.seriesGone", body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Pending, check.SeriesRequests.IgnoreQueryFilters().Single().Status);
    }

    // ---- approving ----

    [Fact]
    public async Task Approving_a_bounded_chapter_request_queues_only_that_range()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m);

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2, ChapterEnd: 4), default));

        var approved = Body<SeriesRequestDto>(
            await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default));

        Assert.Equal("Approved", approved.Status);
        Assert.Equal(3, approved.QueuedCount);

        using var db = _db.NewContext();
        var queuedNumbers = db.DownloadQueue
            .Join(db.Chapters, q => q.ChapterId, c => c.Id, (_, c) => c.Number)
            .OrderBy(n => n)
            .ToList();

        Assert.Equal([2m, 3m, 4m], queuedNumbers);
    }

    [Fact]
    public async Task An_unbounded_chapter_request_queues_everything_including_one_shots()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, Language = "en" });
            await db.SaveChangesAsync();
        }

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));

        var approved = Body<SeriesRequestDto>(
            await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default));

        Assert.Equal(3, approved.QueuedCount);
    }

    /// <summary>
    /// A one-shot has no number to compare, so a bounded request cannot be asking for it — queueing
    /// it anyway would hand somebody who asked for chapters 2–4 an unrelated special.
    /// </summary>
    [Fact]
    public async Task A_bounded_request_skips_unnumbered_chapters()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, Language = "en" });
            await db.SaveChangesAsync();
        }

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 2), default));

        var approved = Body<SeriesRequestDto>(
            await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default));

        Assert.Equal(2, approved.QueuedCount);
    }

    [Fact]
    public async Task A_new_series_request_needs_a_root_folder_to_approve()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));

        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    /// <summary>
    /// The Chapters branch shares the same claim as NewSeries, but used to answer every lost claim
    /// with "in progress" regardless of whether the request had actually been resolved already.
    /// </summary>
    [Fact]
    public async Task Approving_an_already_approved_chapters_request_again_returns_already_resolved()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));

        await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default);
        var second = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default);

        var body = Assert.IsType<ConflictObjectResult>(second).Value;
        Assert.Equal("error.requests.alreadyResolved",
            body!.GetType().GetProperty("code")!.GetValue(body));
    }

    /// <summary>
    /// An exception out of <c>SeriesCreationService.CreateAsync</c> (a provider outage, here) used to
    /// leave the request reading Processing for the whole 30-minute stale window, with the claim
    /// never released.
    /// </summary>
    [Fact]
    public async Task A_provider_failure_during_approval_releases_the_claim_and_leaves_the_request_pending()
    {
        var rootSeriesId = _db.SeedSeries();
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "111"), default));

        _metadata.ThrowForProviderId = "111";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));

        using var db2 = _db.NewContext();
        var request = await db2.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
        Assert.Equal(SeriesRequestStatus.Pending, request.Status);
        Assert.Null(request.ApprovalClaimedAtUtc);
    }

    /// <summary>
    /// Somebody else added the exact same series between the request and the approval. The request is
    /// genuinely satisfied and gets resolved as such, but it still has to point at the series that
    /// landed, not leave <see cref="SeriesRequestDto.SeriesId"/> null.
    /// </summary>
    [Fact]
    public async Task Approving_a_request_for_an_already_imported_series_still_links_it()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "555"), default));

        var existingSeriesId = _db.SeedSeries(configure: s => s.MangaBakaId = 555);
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == existingSeriesId)).RootFolderId;

        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));

        Assert.Equal("Approved", approved.Status);
        Assert.Equal(existingSeriesId, approved.SeriesId);
    }

    [Fact]
    public async Task Approving_a_request_for_an_archived_series_answers_archivedExists_and_keeps_it_pending()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "556"), default));
        var archivedId = _db.SeedSeries(configure: s =>
        {
            s.MangaBakaId = 556;
            s.ArchivedAt = DateTime.UtcNow;
        });
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == archivedId)).RootFolderId;

        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value);
        Assert.Equal("error.series.archivedExists", body.GetProperty("code").GetString());
        Assert.Equal(archivedId, body.GetProperty("seriesId").GetInt32());
        using var verify = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Pending, (await verify.SeriesRequests.SingleAsync(r => r.Id == created.Id)).Status);
    }

    [Fact]
    public async Task Approving_for_an_archived_series_the_admin_cannot_see_resolves_like_any_copy_already_there()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "557"), default));
        var archivedId = _db.SeedSeries(configure: s =>
        {
            s.MangaBakaId = 557;
            s.ArchivedAt = DateTime.UtcNow;
        });
        var otherSeriesId = _db.SeedSeries("Elsewhere");
        int granted;
        var scopedAdmin = _db.SeedUser("scopedadmin", MakiPermission.Admin, allRootFolders: false);
        using (var db = _db.NewContext())
        {
            granted = (await db.Series.SingleAsync(s => s.Id == otherSeriesId)).RootFolderId;
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = scopedAdmin, RootFolderId = granted });
            await db.SaveChangesAsync();
        }

        var result = await Controller(scopedAdmin, "scopedadmin", MakiPermission.Admin, new HashSet<int> { granted })
            .Approve(created.Id, new ApproveSeriesRequestBody(RootFolderId: granted), default);

        var approved = Body<SeriesRequestDto>(result);
        Assert.Equal("Approved", approved.Status);
        Assert.Equal(archivedId, approved.SeriesId);
        Assert.Equal(0, approved.QueuedCount);
    }

    [Fact]
    public async Task Approving_a_chapter_request_on_an_archived_series_the_admin_cannot_see_is_the_plain_already_exists()
    {
        var seriesId = SeedSeriesWithChapters(1, 2, 3);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2), default));
        var otherSeriesId = _db.SeedSeries("Elsewhere");
        int granted;
        var scopedAdmin = _db.SeedUser("scopedadmin", MakiPermission.Admin, allRootFolders: false);
        using (var db = _db.NewContext())
        {
            (await db.Series.SingleAsync(s => s.Id == seriesId)).ArchivedAt = DateTime.UtcNow;
            granted = (await db.Series.SingleAsync(s => s.Id == otherSeriesId)).RootFolderId;
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = scopedAdmin, RootFolderId = granted });
            await db.SaveChangesAsync();
        }

        var result = await Controller(scopedAdmin, "scopedadmin", MakiPermission.Admin, new HashSet<int> { granted })
            .Approve(created.Id, new ApproveSeriesRequestBody(), default);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value);
        Assert.Equal("error.series.alreadyExists", body.GetProperty("code").GetString());
        Assert.False(body.TryGetProperty("seriesId", out _));
        using var verify = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Pending, (await verify.SeriesRequests.SingleAsync(r => r.Id == created.Id)).Status);
        Assert.Empty(verify.DownloadQueue.Where(q => q.SeriesId == seriesId));
    }

    [Fact]
    public async Task Approving_a_chapter_request_on_a_series_archived_since_answers_archivedExists_and_queues_nothing()
    {
        var seriesId = SeedSeriesWithChapters(1, 2, 3);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2), default));
        using (var db = _db.NewContext())
        {
            (await db.Series.SingleAsync(s => s.Id == seriesId)).ArchivedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var result = await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value);
        Assert.Equal("error.series.archivedExists", body.GetProperty("code").GetString());
        Assert.Equal(seriesId, body.GetProperty("seriesId").GetInt32());
        using var verify = _db.NewContext();
        var request = await verify.SeriesRequests.SingleAsync(r => r.Id == created.Id);
        Assert.Equal(SeriesRequestStatus.Pending, request.Status);
        Assert.Null(request.ApprovalClaimedAtUtc);
        Assert.Empty(verify.DownloadQueue.Where(q => q.SeriesId == seriesId));
    }

    [Fact]
    public async Task New_series_approval_credits_the_requester_once_and_resumes_without_recreating()
    {
        var rootSeriesId = _db.SeedSeries();
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "987"), default));

        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));
        Assert.Equal("Approved", approved.Status);
        Assert.NotNull(approved.SeriesId);
        using (var db = _db.NewContext())
        {
            var attributed = await db.UserSeriesStates.SingleAsync(s => s.SeriesId == approved.SeriesId);
            Assert.Equal(_reader, attributed.UserId);
            Assert.Equal("request", attributed.AddedFrom);
            Assert.NotNull(attributed.AddedToLibraryAtUtc);
            var request = await db.SeriesRequests.SingleAsync(r => r.Id == created.Id);
            request.Status = SeriesRequestStatus.Processing;
            request.ApprovalClaimedAtUtc = DateTime.UtcNow.AddHours(-1);
            request.ResolvedAt = null;
            await db.SaveChangesAsync();
        }

        var resumed = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));
        Assert.Equal(approved.SeriesId, resumed.SeriesId);
        using var check = _db.NewContext();
        Assert.Single(await check.Series.Where(s => s.MangaBakaId == 987).ToListAsync());
        Assert.Single(await check.UserSeriesStates.Where(s => s.SeriesId == approved.SeriesId).ToListAsync());
    }

    [Theory]
    [InlineData(-31, "Pending")]
    [InlineData(-5, "Processing")]
    public async Task An_approval_that_never_ended_waits_for_an_answer_again(int minutes, string status)
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "987"), default));
        using (var db = _db.NewContext())
        {
            var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
            (request.Status, request.ApprovalClaimedAtUtc) = (SeriesRequestStatus.Processing, DateTime.UtcNow.AddMinutes(minutes));
            await db.SaveChangesAsync();
        }

        Assert.Equal(status, Assert.Single(Body<List<SeriesRequestDto>>(await AsAdmin().List("pending"))).Status);
        Assert.Equal(status == "Pending", await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(null), default) is OkObjectResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approval_that_lost_its_request_to_another_answer_changes_nothing(bool fails)
    {
        var seriesId = SeedSeriesWithChapters(1);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 1), default));
        using var cancel = new CancellationTokenSource();
        _whileListing = () =>
        {
            _whileListing = null;
            using var db = _db.NewContext();
            db.SeriesRequests.IgnoreQueryFilters().Where(r => r.Id == created.Id)
                .ExecuteUpdate(s => s.SetProperty(r => r.ApprovalClaimedAtUtc, DateTime.UtcNow.AddMinutes(-31)));
            Assert.Single(Body<List<SeriesRequestDto>>(AsAdmin().List("pending").GetAwaiter().GetResult()), r => r.Status == "Pending");
            if (fails)
            {
                // Another approval has it now, which the failure of this one must leave alone.
                db.SeriesRequests.IgnoreQueryFilters().Where(r => r.Id == created.Id).ExecuteUpdate(s => s
                    .SetProperty(r => r.Status, SeriesRequestStatus.Processing).SetProperty(r => r.ApprovalClaimedAtUtc, DateTime.UtcNow));
                cancel.Cancel();
                return;
            }

            Assert.IsType<OkObjectResult>(AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("No"), default).GetAwaiter().GetResult());
        };

        var approval = AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), cancel.Token);

        using var check = _db.NewContext();
        if (fails)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => approval);
            Assert.Equal(SeriesRequestStatus.Processing, check.SeriesRequests.IgnoreQueryFilters().Single(r => r.Id == created.Id).Status);
            return;
        }

        Assert.IsType<ConflictObjectResult>(await approval);
        var row = check.SeriesRequests.IgnoreQueryFilters().Single(r => r.Id == created.Id);
        Assert.Equal((SeriesRequestStatus.Rejected, "No"), (row.Status, row.ResolutionNote));
        Assert.DoesNotContain(_inbox.Raised, r => r.Type == InboxEventType.RequestApproved);
    }

    [Fact]
    public async Task Approval_keeps_a_receipt_and_refuses_to_recreate_a_series_that_was_deleted()
    {
        var rootSeriesId = _db.SeedSeries();
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "654"), default));

        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));

        using (var db = _db.NewContext())
        {
            // Approval is one admin press and its retry is another, so the mutation id comes from
            // the request rather than from a client. Without the receipt the add runs outside the
            // creation transaction too.
            var receipt = await db.RecommendationMutationReceipts.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(_reader, receipt.UserId);
            Assert.Equal("add", receipt.Operation);

            // Deletion nulls the request's SeriesId, so a retry takes the create branch again.
            db.Series.Remove(await db.Series.SingleAsync(s => s.Id == approved.SeriesId));
            await db.SaveChangesAsync();
            var request = await db.SeriesRequests.SingleAsync(r => r.Id == created.Id);
            request.Status = SeriesRequestStatus.Pending;
            request.ResolvedAt = null;
            await db.SaveChangesAsync();
        }

        var retry = await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default);

        Assert.IsType<ConflictObjectResult>(retry);
        using var check = _db.NewContext();
        Assert.Empty(await check.Series.Where(s => s.MangaBakaId == 654).ToListAsync());
        // Released rather than left in Processing, so the admin can reject it.
        Assert.Equal(SeriesRequestStatus.Pending,
            (await check.SeriesRequests.SingleAsync(r => r.Id == created.Id)).Status);
    }

    [Fact]
    public async Task Replaying_an_approval_whose_series_was_archived_since_answers_archived_in_library()
    {
        var rootSeriesId = _db.SeedSeries();
        int rootFolderId;
        using (var db = _db.NewContext())
            rootFolderId = (await db.Series.SingleAsync(s => s.Id == rootSeriesId)).RootFolderId;
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "655"), default));
        var approved = Body<SeriesRequestDto>(await AsAdmin().Approve(created.Id,
            new ApproveSeriesRequestBody(RootFolderId: rootFolderId), default));

        await using var scoped = _db.NewContext(_admin);
        (await scoped.Series.SingleAsync(s => s.Id == approved.SeriesId)).ArchivedAt = DateTime.UtcNow;
        await scoped.SaveChangesAsync();
        var request = await scoped.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
        var creation = new SeriesCreationService(
            scoped, [_metadata],
            coverService: null!, sourceMatchService: null!, chapterSyncService: null!,
            sourceMatchQueue: new SourceMatchQueue(),
            stats: null!, identity: null!, appSettings: new FakeAppSettings(),
            naming: new NamingService(new FakeAppSettings()),
            notifications: _notifications, locales: new TestUserLocaleResolver(), catalog: new TestLocalizer(),
            localizer: new TestLocalizer(), logger: NullLogger<SeriesCreationService>.Instance);

        var replay = await creation.CreateAsync(
            "655", rootFolderId, monitored: true, null, default,
            attributedUserId: request.UserId, addedFrom: "request", originatingRequest: request,
            clientMutationId: SeriesCreationResult.MutationIdFor(request));

        Assert.Null(replay.Series);
        Assert.Equal(SeriesCreationError.ArchivedInLibrary, replay.Error);
        Assert.Equal(approved.SeriesId, replay.ExistingSeriesId);
    }

    // ---- editing ----

    [Fact]
    public async Task An_admin_can_narrow_a_pending_range_and_the_original_is_kept()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m);

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        Assert.Null(created.ChapterEnd);

        var edited = Body<SeriesRequestDto>(
            await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 2), default));

        Assert.Equal(1m, edited.ChapterStart);
        Assert.Equal(2m, edited.ChapterEnd);
        Assert.Equal("admin", edited.EditedBy);
        // The requester asked for everything; both original bounds were null and stay null, and
        // EditedAt is what says the row was touched at all.
        Assert.NotNull(edited.EditedAt);
        Assert.Null(edited.OriginalChapterStart);
        Assert.Null(edited.OriginalChapterEnd);

        var approved = Body<SeriesRequestDto>(
            await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default));

        Assert.Equal(2, approved.QueuedCount);
    }

    /// <summary>A second edit must not overwrite the snapshot with the first edit's range.</summary>
    [Fact]
    public async Task A_second_edit_keeps_the_requester_s_original_bounds()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m);

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 100), default));

        await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 10), default);
        var twice = Body<SeriesRequestDto>(
            await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 3), default));

        Assert.Equal(3m, twice.ChapterEnd);
        Assert.Equal(1m, twice.OriginalChapterStart);
        Assert.Equal(100m, twice.OriginalChapterEnd);
    }

    /// <summary>Saving a dialog without touching anything must not brand the row as adjusted.</summary>
    [Fact]
    public async Task An_edit_that_changes_nothing_records_no_edit()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 2), default));

        var edited = Body<SeriesRequestDto>(
            await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 2), default));

        Assert.Null(edited.EditedAt);
        Assert.Null(edited.EditedBy);
    }

    [Fact]
    public async Task An_inverted_range_is_refused_on_edit()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));

        Assert.IsType<BadRequestObjectResult>(
            await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(40, 10), default));
    }

    /// <summary>
    /// A request another admin is mid-approval on is not editable: writing a new range onto it would
    /// either be silently lost by the approval that is about to overwrite it, or overwrite an
    /// approval that already ran, depending on which admin's write lands last.
    /// </summary>
    [Fact]
    public async Task Editing_a_claimed_request_conflicts()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));

        using (var db = _db.NewContext())
        {
            var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
            request.Status = SeriesRequestStatus.Processing;
            request.ApprovalClaimedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var result = await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 2), default);

        // Claimed, not resolved: the old pre-check answered this with alreadyResolved before the
        // conditional update ever ran, which is indistinguishable from a request somebody actually
        // finished acting on. Another admin still mid-approval is a different situation for the
        // caller (retry shortly vs. give up), so it needs its own code.
        var body = Assert.IsType<ConflictObjectResult>(result).Value;
        Assert.Equal("error.requests.approvalInProgress",
            body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        var unchanged = await check.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
        Assert.Null(unchanged.ChapterStart);
        Assert.Null(unchanged.ChapterEnd);
    }

    /// <summary>
    /// Editing a range onto one another Pending request already holds collides with the partial
    /// unique index the same way a fresh, identical submit would. The old code let the
    /// <c>DbUpdateException</c> out of <c>ExecuteUpdateAsync</c> escape as an unhandled 500 instead
    /// of answering with the same alreadyPending conflict a duplicate Create gets.
    /// </summary>
    [Fact]
    public async Task Editing_a_range_onto_one_already_pending_for_the_same_series_conflicts()
    {
        // TestDb builds its schema with EnsureCreated, which never runs a migration and so never
        // creates IX_SeriesRequests_Pending_Identity (raw SQL in the migration, not part of the EF
        // model). Recreated here so this test exercises the same index production hits rather than a
        // schema that can't reject anything.
        using (var db = _db.NewContext())
        {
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

        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m);

        await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 1, ChapterEnd: 2), default);
        var second = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 3, ChapterEnd: 4), default));

        var result = await AsAdmin().Edit(second.Id, new EditSeriesRequestBody(1, 2), default);

        var body = Assert.IsType<ConflictObjectResult>(result).Value;
        Assert.Equal("error.requests.alreadyPending",
            body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        var unchanged = await check.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == second.Id);
        Assert.Equal(3m, unchanged.ChapterStart);
        Assert.Equal(4m, unchanged.ChapterEnd);
        Assert.Null(unchanged.EditedAt);
    }

    /// <summary>The range on a resolved request records what was actually queued.</summary>
    [Fact]
    public async Task A_resolved_request_cannot_be_edited()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(), default);

        Assert.IsType<ConflictObjectResult>(
            await AsAdmin().Edit(created.Id, new EditSeriesRequestBody(1, 10), default));
    }

    /// <summary>
    /// The old Reject read Pending then saved on the tracked entity, so a Chapters approval that
    /// completed in the meantime was silently overwritten and the requester was told it was declined
    /// after it had actually been granted. Approved is written through a second context, landing
    /// between Reject's existence check and its conditional write, rather than by running a whole
    /// approval end to end: what's under test is the guard, not <c>Approve</c> itself.
    /// </summary>
    [Fact]
    public async Task Rejecting_an_already_approved_request_is_refused()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));

        using (var db = _db.NewContext())
        {
            var request = await db.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id);
            request.Status = SeriesRequestStatus.Approved;
            request.ResolvedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var rejected = await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("Too late."), default);

        var body = Assert.IsType<ConflictObjectResult>(rejected).Value;
        Assert.Equal("error.requests.alreadyResolved",
            body!.GetType().GetProperty("code")!.GetValue(body));
        using var check = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Approved,
            (await check.SeriesRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == created.Id)).Status);
    }

    [Fact]
    public async Task Rejecting_records_who_and_why()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));

        var rejected = Body<SeriesRequestDto>(
            await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("Licensed here."), default));

        Assert.Equal("Rejected", rejected.Status);
        Assert.Equal("admin", rejected.ResolvedBy);
        Assert.Equal("Licensed here.", rejected.ResolutionNote);
    }

    [Fact]
    public async Task A_requester_does_not_see_the_login_name_of_an_admin_without_a_display_name()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody("Licensed here."), default);

        var mine = Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default)));

        Assert.Equal("reader", mine.RequestedBy);
        Assert.Null(mine.ResolvedBy);

        var shown = Assert.Single(Body<List<SeriesRequestDto>>(
            await Controller(_reader, "reader", MakiPermission.None, loginNamesVisible: true).List(ct: default)));
        Assert.Equal("admin", shown.ResolvedBy);
    }

    // ---- withdrawing ----

    [Fact]
    public async Task A_requester_can_withdraw_their_own_pending_request()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));

        Assert.IsType<NoContentResult>(await AsReader().Delete(created.Id, default));
        Assert.Empty(Body<List<SeriesRequestDto>>(await AsAdmin().List("all", default)));
    }

    /// <summary>The resolution note is the answer they were given; deleting it would erase it.</summary>
    [Fact]
    public async Task A_requester_cannot_delete_a_resolved_request()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1"), default));
        await AsAdmin().Reject(created.Id, new RejectSeriesRequestBody(), default);

        Assert.IsType<ConflictObjectResult>(await AsReader().Delete(created.Id, default));
    }

    [Fact]
    public async Task A_requester_cannot_delete_somebody_else_s_request()
    {
        using (var db = _db.NewContext())
        {
            db.SeriesRequests.Add(new SeriesRequest
            {
                UserId = _admin,
                Kind = SeriesRequestKind.NewSeries,
                MetadataProviderId = "2",
                Title = "Not theirs",
                Created = T0.UtcDateTime
            });
            await db.SaveChangesAsync();
        }

        var id = _db.NewContext().SeriesRequests.IgnoreQueryFilters().Single().Id;

        Assert.IsType<NotFoundResult>(await AsReader().Delete(id, default));
    }

    // ---- people ----

    private static readonly DateTime Asked = T0.UtcDateTime;

    /// <summary>A request with these people on it, in this order, a day apart. The first one asked first.</summary>
    private int SeedShared(string providerId, params (int UserId, string? Note)[] people)
    {
        using var db = _db.NewContext();
        var request = new SeriesRequest
        {
            UserId = people[0].UserId, Note = people[0].Note, Kind = SeriesRequestKind.NewSeries,
            MetadataProviderId = providerId, Title = $"Series {providerId}", Created = Asked,
            People = [.. people.Select((p, i) => new SeriesRequestPerson { UserId = p.UserId, Note = p.Note, Created = Asked.AddDays(i) })],
        };
        db.SeriesRequests.Add(request);
        db.SaveChanges();
        return request.Id;
    }

    [Fact]
    public async Task Whoever_asks_is_on_their_request_with_their_note()
    {
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("NewSeries", MetadataProviderId: "1", Note: "Please"), default));

        using var db = _db.NewContext();
        var person = Assert.Single(db.SeriesRequestPeople.ToList());
        Assert.Equal((created.Id, _reader, "Please"), (person.RequestId, person.UserId, person.Note));
        Assert.True(created.Mine);
        Assert.Equal(0, created.Others);
    }

    [Fact]
    public async Task A_member_sees_the_requests_they_are_on_and_no_others()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var joined = SeedShared("1", (second, null), (_reader, null));
        SeedShared("2", (second, null));
        SeedShared("3", (_admin, null), (second, null));

        var mine = Body<List<SeriesRequestDto>>(await AsReader().List(ct: default));

        Assert.Equal([joined], mine.Select(r => r.Id));
        Assert.Equal(3, Body<List<SeriesRequestDto>>(
            await Controller(second, "second", MakiPermission.None).List(ct: default)).Count);
        Assert.Equal(3, Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)).Count);
    }

    [Fact]
    public async Task A_member_never_reads_a_name_or_a_note_of_somebody_else()
    {
        var second = _db.SeedUser("second", MakiPermission.None, configure: u => u.DisplayName = "Sekander");
        SeedShared("1", (second, "Do not tell reader"), (_reader, "Mine"));

        // Also where the instance shows login names, and in the raw answer.
        foreach (var loginNames in new[] { false, true })
        {
            var controller = Controller(_reader, "reader", MakiPermission.None, loginNamesVisible: loginNames);
            var list = Body<List<SeriesRequestDto>>(await controller.List(ct: default));
            var json = System.Text.Json.JsonSerializer.Serialize(list);
            var request = Assert.Single(list);

            Assert.DoesNotContain("Sekander", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("second", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Do not tell", json, StringComparison.Ordinal);
            Assert.Equal((_reader, "reader", "Mine"), (request.UserId, request.RequestedBy, request.Note));
            Assert.Equal(Asked.AddDays(1), request.Created);
            Assert.Equal((1, true), (request.Others, request.Mine));
            Assert.Equal([_reader], request.People.Select(p => p.Id));
        }
    }

    [Fact]
    public async Task An_admin_reads_everybody_in_the_order_they_asked()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        SeedShared("1", (second, "First"), (_reader, null));

        var request = Assert.Single(Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)));

        Assert.Equal([("second", "First"), ("reader", null)], request.People.Select(p => (p.Name, p.Note)));
        Assert.Equal((second, "second", "First"), (request.UserId, request.RequestedBy, request.Note));
        Assert.Equal((2, false), (request.Others, request.Mine));
    }

    [Fact]
    public async Task The_next_person_takes_the_place_of_the_first_who_leaves()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var id = SeedShared("1", (_reader, "Mine"), (second, "Theirs"), (_admin, null));

        Assert.IsType<NoContentResult>(await AsReader().Delete(id, default));

        Assert.Empty(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default)));
        using (var db = _db.NewContext())
        {
            var request = db.SeriesRequests.Include(r => r.People).Single();
            Assert.Equal((second, "Theirs"), (request.UserId, request.Note));
            Assert.Equal([_admin, second], request.People.Select(p => p.UserId).Order());
        }

        // Somebody who joined later leaves without changing whose it is.
        using (var db = _db.NewContext())
        {
            var request = db.SeriesRequests.Include(r => r.People).Single();
            Assert.True(request.Leave(_admin));
            Assert.Equal(second, request.UserId);
            Assert.False(request.Leave(second));
        }
    }

    [Fact]
    public async Task A_next_person_already_waiting_on_the_same_series_is_not_asked_twice()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var shared = SeedShared("1", (_reader, null), (second, null), (_admin, null));
        var own = SeedShared("1", (second, null));

        Assert.IsType<NoContentResult>(await AsReader().Delete(shared, default));

        using var db = _db.NewContext();
        Assert.Equal(_admin, db.SeriesRequests.Single(r => r.Id == shared).UserId);
        Assert.Equal([_admin], db.SeriesRequestPeople.Where(p => p.RequestId == shared).Select(p => p.UserId));
        Assert.Equal(second, db.SeriesRequests.Single(r => r.Id == own).UserId);
    }

    [Fact]
    public async Task Deleting_an_account_leaves_what_others_asked_for_too()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var shared = SeedShared("1", (_reader, "Mine"), (second, "Theirs"));
        var joined = SeedShared("2", (second, null), (_reader, null));
        SeedShared("3", (_reader, null));

        using (var db = _db.NewContext())
        {
            var user = db.Users.Single(u => u.Id == _reader);
            await SeriesRequestPeople.ForgetAsync(db, _reader, default);
            db.Users.Remove(user);
            await db.SaveChangesAsync();
        }

        using var check = _db.NewContext();
        Assert.Equal([shared, joined], check.SeriesRequests.OrderBy(r => r.Id).Select(r => r.Id));
        Assert.All(check.SeriesRequests.ToList(), r => Assert.Equal(second, r.UserId));
        Assert.All(check.SeriesRequestPeople.ToList(), p => Assert.Equal(second, p.UserId));
    }

    // ---- me too ----

    private static CreateSeriesRequestBody Ask(string providerId, string? note = null, decimal? start = null, decimal? end = null) =>
        new("NewSeries", MetadataProviderId: providerId, ChapterStart: start, ChapterEnd: end, Note: note);

    [Fact]
    public async Task Asking_for_what_somebody_asked_for_joins_their_request()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var first = Body<SeriesRequestDto>(await AsReader().Create(Ask("1", "Please"), default));

        var joined = Body<SeriesRequestDto>(
            await Controller(second, "second", MakiPermission.None).Create(Ask("1", "Me as well"), default));

        Assert.Equal(first.Id, joined.Id);
        Assert.Equal((second, "second", "Me as well"), (joined.UserId, joined.RequestedBy, joined.Note));
        Assert.Equal((1, true), (joined.Others, joined.Mine));
        Assert.Equal([second], joined.People.Select(p => p.Id));

        var seen = Assert.Single(Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)));
        Assert.Equal([("reader", "Please"), ("second", "Me as well")], seen.People.Select(p => (p.Name, p.Note)));
        // The admins have a message about this request already; only their open page is told.
        Assert.Single(_events.Requested);
        Assert.Contains(_events.Changed, c => c.Id == first.Id && c.People.SequenceEqual([_reader, second]));

        Assert.IsType<ConflictObjectResult>(
            await Controller(second, "second", MakiPermission.None).Create(Ask("1"), default));
    }

    [Fact]
    public async Task Another_range_of_chapters_is_a_request_of_its_own()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        await AsReader().Create(Ask("1"), default);

        var own = Body<SeriesRequestDto>(
            await Controller(second, "second", MakiPermission.None).Create(Ask("1", start: 1m, end: 20m), default));

        Assert.Equal(0, own.Others);
        Assert.Equal(2, Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)).Count);
    }

    [Fact]
    public async Task Asking_for_the_same_chapters_of_a_library_series_joins_too()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m);
        var body = new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2m);

        var first = Body<SeriesRequestDto>(await AsReader().Create(body, default));
        var joined = Body<SeriesRequestDto>(await Controller(second, "second", MakiPermission.None).Create(body, default));

        Assert.Equal(first.Id, joined.Id);
    }

    [Fact]
    public async Task A_request_being_approved_can_still_be_joined_and_an_answered_one_cannot()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var id = SeedShared("1", (_reader, null));
        void Set(SeriesRequestStatus status)
        {
            using var db = _db.NewContext();
            db.SeriesRequests.Single(r => r.Id == id).Status = status;
            db.SaveChanges();
        }

        Set(SeriesRequestStatus.Processing);
        var joined = Body<SeriesRequestDto>(
            await Controller(second, "second", MakiPermission.None).Create(Ask("1"), default));
        Assert.Equal(id, joined.Id);

        Set(SeriesRequestStatus.Rejected);
        var third = _db.SeedUser("third", MakiPermission.None);
        var own = Body<SeriesRequestDto>(
            await Controller(third, "third", MakiPermission.None).Create(Ask("1"), default));
        Assert.NotEqual(id, own.Id);
        Assert.Null(own.ResolutionNote);
    }

    /// <summary>The approval lands after the caller was told the series is not here yet.</summary>
    [Fact]
    public async Task Joining_in_the_moment_of_the_approval_does_not_ask_again_for_a_series_that_is_here()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var id = SeedShared("1", (_reader, null));
        using (var db = _db.NewContext())
        {
            var seriesId = _db.SeedSeries();
            db.Series.Single(s => s.Id == seriesId).MangaBakaId = 1;
            var request = db.SeriesRequests.Single(r => r.Id == id);
            (request.Status, request.SeriesId) = (SeriesRequestStatus.Approved, seriesId);
            db.SaveChanges();
        }

        var submitter = new SeriesRequestSubmitter(
            _db.NewContext(second), [_metadata], _events, _inbox, _notifications, new TestUserLocaleResolver(),
            new TestLocalizer(), NullLogger<SeriesRequestSubmitter>.Instance);
        var result = await submitter.SubmitOrJoinAsync(
            new SeriesRequest
            {
                UserId = second, Kind = SeriesRequestKind.NewSeries, MetadataProviderId = "1", Title = "One", Created = Asked,
            },
            "second", default);

        Assert.Equal(SeriesRequestSubmitError.SeriesAlreadyExists, result.Error);
        using var check = _db.NewContext();
        Assert.Equal([_reader], check.SeriesRequestPeople.Select(p => p.UserId));
    }

    [Fact]
    public async Task Doubles_from_before_stay_and_a_third_person_joins_the_oldest()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var third = _db.SeedUser("third", MakiPermission.None);
        var oldest = SeedShared("1", (_reader, null));
        SeedShared("1", (second, null));

        var joined = Body<SeriesRequestDto>(await Controller(third, "third", MakiPermission.None).Create(Ask("1"), default));

        Assert.Equal(oldest, joined.Id);
        Assert.Equal(2, Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)).Count);
    }

    [Fact]
    public async Task One_answer_goes_to_everybody_on_the_request()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var id = SeedShared("1", (_reader, null), (second, null));

        await AsAdmin().Reject(id, new RejectSeriesRequestBody("Only raws"), default);

        var raised = Assert.Single(_inbox.Raised, r => r.Type == Maki.Core.Inbox.InboxEventType.RequestRejected);
        Assert.Equal(Maki.Core.Inbox.InboxAudience.Request(id), raised.Audience);
        Assert.Contains(_events.Changed, c => c.Id == id && c.People.SequenceEqual([_reader, second]));
        foreach (var (user, name) in new[] { (_reader, "reader"), (second, "second") })
        {
            var mine = Assert.Single(Body<List<SeriesRequestDto>>(
                await Controller(user, name, MakiPermission.None).List(ct: default)));
            Assert.Equal(("Rejected", "Only raws"), (mine.Status, mine.ResolutionNote));
        }
    }

    [Fact]
    public async Task Taking_back_removes_only_you_and_tells_the_others()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var id = SeedShared("1", (_reader, null), (second, null));

        Assert.IsType<NoContentResult>(await Controller(second, "second", MakiPermission.None).Delete(id, default));

        Assert.Equal(0, Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default))).Others);
        Assert.Contains(_events.Changed, c => c.Id == id && c.People.Contains(_reader));
    }

    /// <summary>What the first person had asked for before an admin cut it is theirs, not the joiner's.</summary>
    [Fact]
    public async Task Somebody_who_joins_a_cut_range_does_not_read_the_first_one()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var first = Body<SeriesRequestDto>(await AsReader().Create(Ask("1", start: 1m, end: 50m), default));
        await AsAdmin().Edit(first.Id, new EditSeriesRequestBody(1m, 10m), default);

        await Controller(second, "second", MakiPermission.None).Create(Ask("1", start: 1m, end: 10m), default);

        var theirs = Assert.Single(Body<List<SeriesRequestDto>>(
            await Controller(second, "second", MakiPermission.None).List(ct: default)));
        Assert.Equal(first.Id, theirs.Id);
        Assert.Null(theirs.EditedAt);
        Assert.Null(theirs.OriginalChapterEnd);
        Assert.Equal(50m, Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default))).OriginalChapterEnd);
    }

    [Fact]
    public async Task A_member_learns_only_that_a_title_was_asked_for_and_nothing_above_their_rating()
    {
        var second = _db.SeedUser("second", MakiPermission.None, configure: u => u.DisplayName = "Sekander");
        SeedShared("1", (second, "Do not tell reader"), (_admin, null));
        SeedShared("2", (second, null));
        SeedShared("3", (second, null), (_reader, null));
        SeedShared("4", (second, null));
        using (var db = _db.NewContext())
        {
            db.SeriesRequests.Single(r => r.MetadataProviderId == "4").ChapterEnd = 20m;
            db.SaveChanges();
        }

        using var dump = new DumpDbBuilder();
        dump.AddSeries(1, "One", contentRating: "safe");
        dump.AddSeries(2, "Two", contentRating: "pornographic");
        dump.AddSeries(3, "Three", contentRating: "safe");
        dump.AddSeries(4, "Four", contentRating: "safe");
        var controller = Controller(_reader, "reader", MakiPermission.None, catalogue: Catalogue(dump));

        // 2 is above the limit, 3 is the reader's own too, 4 is only some chapters, 5 nobody asked for.
        var asked = Body<List<AskedForDto>>(await controller.Asked("1,2,3,4,5,x,-1", default));

        Assert.Equal([new AskedForDto("1", Asked)], asked);
        Assert.Equal(
            ["Asked", "ProviderId"], typeof(AskedForDto).GetProperties().Select(p => p.Name).Order());
        // Without the catalogue the rating is unknown, so nothing is said.
        Assert.Empty(Body<List<AskedForDto>>(await AsReader().Asked("1", default)));
    }

    [Fact]
    public async Task Nobody_joins_a_request_above_their_rating()
    {
        var second = _db.SeedUser("second", MakiPermission.None);
        var id = SeedShared("1", (second, null));
        _metadata.ContentRating = "pornographic";

        Assert.Equal(403, Assert.IsType<ObjectResult>(await AsReader().Create(Ask("1"), default)).StatusCode);

        using var db = _db.NewContext();
        Assert.Equal([second], db.SeriesRequestPeople.Where(p => p.RequestId == id).Select(p => p.UserId));
    }

    /// <summary>On a database of its own file, since the shared one has a single connection.</summary>
    [Fact]
    public async Task Two_people_asking_at_once_end_up_on_one_request()
    {
        var file = Path.Combine(Path.GetTempPath(), $"maki-requests-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite($"DataSource={file};Pooling=False").Options;
        try
        {
            int[] users;
            await using (var db = new MakiDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                var added = Enumerable.Range(0, 6).Select(i => new Maki.Data.Identity.MakiUser
                {
                    UserName = $"u{i}", NormalizedUserName = $"U{i}", SecurityStamp = $"{i}", MaxContentRating = "erotica",
                }).ToList();
                db.Users.AddRange(added);
                await db.SaveChangesAsync();
                users = [.. added.Select(u => u.Id)];
            }

            await Task.WhenAll(users.Select(user => Task.Run(async () =>
            {
                await using var db = new MakiDbContext(options);
                var submitter = new SeriesRequestSubmitter(
                    db, [_metadata], new QuietBroadcaster(), new RecordingInbox(), new RecordingNotifications(),
                    new TestUserLocaleResolver(), new TestLocalizer(), NullLogger<SeriesRequestSubmitter>.Instance);
                var result = await submitter.SubmitOrJoinAsync(
                    new SeriesRequest
                    {
                        UserId = user, Kind = SeriesRequestKind.NewSeries, MetadataProviderId = "1", Title = "One", Created = Asked,
                    },
                    $"u{user}", default);
                Assert.Null(result.Error);
            })));

            await using var check = new MakiDbContext(options);
            Assert.Single(check.SeriesRequests.IgnoreQueryFilters());
            Assert.Equal(users.Order(), check.SeriesRequestPeople.IgnoreQueryFilters().Select(p => p.UserId).ToList().Order());
        }
        finally
        {
            File.Delete(file);
        }
    }

    private sealed class QuietBroadcaster() : EventBroadcaster(null!, null!)
    {
        public override Task SeriesRequested(int requestId, string title, string requestedBy) => Task.CompletedTask;

        public override Task RequestChanged(int requestId, IEnumerable<int> userIds) => Task.CompletedTask;
    }

    /// <summary>Somebody on it may not have the folder, and the series would be a dead end for them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_yes_leads_to_the_series_only_for_those_who_can_open_it(bool allFolders)
    {
        var second = _db.SeedUser("second", MakiPermission.None, allFolders);
        var seriesId = _db.SeedSeries(configure: s => s.MangaBakaId = 555);
        var id = SeedShared("555", (_reader, null), (second, null));

        await AsAdmin().Approve(id, new ApproveSeriesRequestBody(), default);

        var raised = _inbox.Raised.Where(r => r.Type == InboxEventType.RequestApproved).ToList();
        if (allFolders)
        {
            Assert.Equal($"/series/{seriesId}", Assert.Single(raised).Message.Url);
            Assert.Equal(InboxAudience.Request(id), raised[0].Audience);
            return;
        }

        Assert.Equal(2, raised.Count);
        var open = raised.Single(r => r.Audience == InboxAudience.User(_reader)).Message;
        Assert.Equal(((int?)seriesId, $"/series/{seriesId}"), (open.SeriesId, open.Url));
        var closed = raised.Single(r => r.Audience == InboxAudience.User(second)).Message;
        Assert.Equal((null, $"/requests?request={id}", "inbox.request.approvedInLibrary"), (closed.SeriesId, closed.Url, closed.Key));
        Assert.Null(closed.Params!["queued"]);
    }

    [Fact]
    public async Task A_yes_to_another_range_than_the_one_on_screen_is_refused()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m);
        var id = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default)).Id;
        await AsAdmin().Edit(id, new EditSeriesRequestBody(1, 2), default);

        var refused = Assert.IsType<ConflictObjectResult>(
            await AsAdmin().Approve(id, new ApproveSeriesRequestBody(Seen: new SeenRange()), default));

        Assert.Contains("error.requests.changedMeanwhile", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        using (var db = _db.NewContext())
        {
            Assert.Equal(SeriesRequestStatus.Pending, db.SeriesRequests.Single(r => r.Id == id).Status);
            Assert.Empty(db.DownloadQueue);
        }

        var yes = Body<SeriesRequestDto>(
            await AsAdmin().Approve(id, new ApproveSeriesRequestBody(Seen: new SeenRange(1, 2)), default));
        Assert.Equal(("Approved", 2), (yes.Status, yes.QueuedCount));
    }

    [Fact]
    public async Task A_request_for_chapters_shows_the_cover_of_its_series()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).CoverPath = "cover.jpg";
            db.SaveChanges();
        }

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));

        Assert.NotNull(created.CoverUrl);
    }

    // ---- keeping for later ----

    private void SetReturn(int id, DateTime at)
    {
        using var db = _db.NewContext();
        db.SeriesRequests.Single(r => r.Id == id).ReturnsAt = at;
        db.SaveChanges();
    }

    private async Task<int> CountAsync() =>
        (int)Body<object>(await AsAdmin().PendingCount(default)).GetType().GetProperty("count")!
            .GetValue(Body<object>(await AsAdmin().PendingCount(default)))!;

    [Fact]
    public async Task A_request_kept_for_later_comes_back_once_and_tells_the_admins_once()
    {
        var id = SeedShared("1", (_reader, null));
        SeedShared("2", (_reader, null));

        var kept = Body<SeriesRequestDto>(await AsAdmin().KeepForLater(id, default));

        Assert.Equal(("Pending", "admin"), (kept.Status, kept.ResolvedBy));
        Assert.Contains(_events.Changed, c => c.Id == id && c.People.SequenceEqual([_reader]));
        Assert.True(kept.ReturnsAt > DateTime.UtcNow.AddDays(27));
        Assert.Equal(1, await CountAsync());
        Assert.Empty(_inbox.Raised);

        SetReturn(id, DateTime.UtcNow.AddMinutes(-1));
        // The badge finds it, and neither the badge nor the list tells of it again.
        Assert.Equal(2, await CountAsync());
        var back = Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)).Single(r => r.Id == id);

        Assert.NotNull(back.ReturnsAt);
        var raised = Assert.Single(_inbox.Raised);
        Assert.Equal((InboxEventType.RequestSubmitted, "inbox.request.returned", $"/requests?request={id}"),
            (raised.Type, raised.Message.Key, raised.Message.Url));
        Assert.Equal(InboxAudienceKind.Admins, raised.Audience.Kind);
    }

    [Fact]
    public async Task A_return_is_told_when_whoever_kept_it_is_gone_and_the_list_no_longer_names_them()
    {
        var id = SeedShared("1", (_reader, null));
        var other = SeedShared("2", (_reader, null));
        await AsAdmin().KeepForLater(id, default);
        await AsAdmin().KeepForLater(other, default);
        SetReturn(id, DateTime.UtcNow.AddMinutes(-1));
        SetReturn(other, DateTime.UtcNow.AddMinutes(-1));
        using (var db = _db.NewContext())
        {
            // What deleting the account leaves behind.
            db.SeriesRequests.Single(r => r.Id == id).ResolvedByUserId = null;
            db.SaveChanges();
        }

        var rows = Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default));

        Assert.All(rows, r => Assert.Null(r.ResolvedBy));
        Assert.Equal(2, _inbox.Raised.Count(r => r.Message.Key == "inbox.request.returned"));
    }

    [Fact]
    public async Task Who_kept_a_request_for_later_stays_with_the_admins()
    {
        var id = SeedShared("1", (_reader, null));
        await AsAdmin().KeepForLater(id, default);

        var mine = Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default)));

        Assert.NotNull(mine.ReturnsAt);
        Assert.Equal((null, null), (mine.ResolvedBy, mine.ResolvedAt));
    }

    [Fact]
    public async Task An_answer_ends_keeping_for_later_and_an_answered_request_is_not_kept()
    {
        var decided = SeedShared("1", (_reader, null));
        var refused = SeedShared("2", (_reader, null));
        await AsAdmin().KeepForLater(decided, default);
        await AsAdmin().KeepForLater(refused, default);

        Assert.Null(Body<SeriesRequestDto>(await AsAdmin().DecideNow(decided, default)).ReturnsAt);
        Assert.Null(Body<SeriesRequestDto>(await AsAdmin().Reject(refused, new RejectSeriesRequestBody(), default)).ReturnsAt);
        // The other admin was first.
        Assert.IsType<ConflictObjectResult>(await AsAdmin().KeepForLater(refused, default));
        Assert.IsType<NotFoundResult>(await AsAdmin().KeepForLater(9999, default));

        using var db = _db.NewContext();
        Assert.Equal(SeriesRequestStatus.Rejected, db.SeriesRequests.Single(r => r.Id == refused).Status);
        Assert.Null(db.SeriesRequests.Single(r => r.Id == refused).ReturnsAt);
    }

    [Fact]
    public async Task What_a_yes_would_queue_is_what_it_queues()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m, 4m, 5m, 6m);
        Stock(seriesId, onDisk: [2m], queued: [3m]);
        using (var db = _db.NewContext())
        {
            // Nobody wanted it yet, which is why somebody asks.
            db.Chapters.Single(c => c.Number == 4m).Wanted = false;
            db.SaveChanges();
        }

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId, ChapterStart: 2, ChapterEnd: 5), default));

        Assert.Equal(2, Body<Dictionary<int, int>>(await AsAdmin().Missing(default))[created.Id]);
        Assert.Equal(2, Body<SeriesRequestDto>(
            await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default)).QueuedCount);
    }

    [Fact]
    public async Task With_every_chapter_here_or_on_its_way_nothing_is_missing()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m);
        Stock(seriesId, onDisk: [1m], queued: [2m]);
        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));

        Assert.Equal(0, Body<Dictionary<int, int>>(await AsAdmin().Missing(default))[created.Id]);
    }

    [Fact]
    public async Task Chapters_nobody_wanted_before_are_awaited_once_a_yes_has_queued_them()
    {
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m);
        Stock(seriesId, onDisk: [1m], queued: []);
        using (var db = _db.NewContext())
        {
            db.Chapters.Where(c => c.SeriesId == seriesId).ToList().ForEach(c => c.Wanted = false);
            db.SaveChanges();
        }

        var created = Body<SeriesRequestDto>(await AsReader().Create(
            new CreateSeriesRequestBody("Chapters", SeriesId: seriesId), default));
        await AsAdmin().Approve(created.Id, new ApproveSeriesRequestBody(), default);

        var request = Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default)));
        Assert.Equal((1, 3, 2, 0), (request.Have, request.Wanted, request.Waiting, request.Newer));
    }

    // ---- what the list knows ----

    [Fact]
    public async Task The_track_knows_the_first_chapter_s_number_and_what_came_out_after_the_answer()
    {
        var seriesId = SeedSeriesWithChapters(37m, 38m, 39m, 40m);
        Stock(seriesId, onDisk: [38m], queued: []);
        var id = SeedChaptersRequest(seriesId, 37m, 39m);
        using (var db = _db.NewContext())
        {
            db.SeriesRequests.Single(r => r.Id == id).ResolvedAt = Asked;
            db.Chapters.Single(c => c.Number == 37m).ReleaseDate = Asked.AddDays(-1);
            db.Chapters.Single(c => c.Number == 39m).ReleaseDate = Asked.AddDays(1);
            // Out of the range asked for.
            db.Chapters.Single(c => c.Number == 40m).ReleaseDate = Asked.AddDays(1);
            db.SaveChanges();
        }

        var request = Assert.Single(Body<List<SeriesRequestDto>>(await AsReader().List(ct: default)));

        Assert.Equal((1, 3, 1), (request.Have, request.Wanted, request.Newer));
        Assert.Equal(38m, request.FirstChapterNumber);

        // Nothing about a series the reader cannot open.
        var outside = Assert.Single(Body<List<SeriesRequestDto>>(
            await Controller(_reader, "reader", MakiPermission.None, rootFolderIds: new HashSet<int>()).List(ct: default)));
        Assert.Equal((null, null, 0, null), (outside.Have, outside.Wanted, outside.Newer, outside.FirstChapterNumber));
    }

    /// <summary>Links a file to the given chapters of a series and queues the ones asked for.</summary>
    private void Stock(int seriesId, decimal[] onDisk, decimal[] queued)
    {
        using var db = _db.NewContext();
        foreach (var chapter in db.Chapters.Where(c => c.SeriesId == seriesId).ToList())
        {
            if (chapter.Number is { } n && onDisk.Contains(n))
            {
                chapter.ChapterFile = new ChapterFile { SeriesId = seriesId, RelativePath = $"{n}.cbz" };
            }
            else if (chapter.Number is { } q && queued.Contains(q))
            {
                db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapter.Id, Status = QueueStatus.Queued });
            }
        }

        db.SaveChanges();
    }

    private int SeedChaptersRequest(int seriesId, decimal? start, decimal? end)
    {
        using var db = _db.NewContext();
        var request = new SeriesRequest
        {
            UserId = _reader, Kind = SeriesRequestKind.Chapters, SeriesId = seriesId, Title = "S",
            ChapterStart = start, ChapterEnd = end, Status = SeriesRequestStatus.Approved, Created = Asked,
        };
        db.SeriesRequests.Add(request);
        db.SaveChanges();
        return request.Id;
    }

    [Fact]
    public async Task A_request_counts_the_chapters_of_its_range()
    {
        var seriesId = SeedSeriesWithChapters(10m, 2m, 1m, 3m, 4m, 5m);
        Stock(seriesId, onDisk: [10m, 3m, 1m], queued: [4m]);
        int first, third;
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true });
            // Unwanted, and removed on purpose: neither is coming.
            db.Chapters.Single(c => c.Number == 2m).Wanted = false;
            db.Chapters.Single(c => c.Number == 5m).FileRemovedAt = Asked;
            db.SaveChanges();
            first = db.Chapters.Single(c => c.Number == 1m).Id;
            third = db.Chapters.Single(c => c.Number == 3m).Id;
        }

        var all = SeedChaptersRequest(seriesId, null, null);
        var some = SeedChaptersRequest(seriesId, 2m, 9m);
        var none = SeedChaptersRequest(seriesId, 50m, null);

        var byId = Body<List<SeriesRequestDto>>(await AsAdmin().List(ct: default)).ToDictionary(r => r.Id);

        Assert.Equal((3, 5, 1, first), (byId[all].Have, byId[all].Wanted, byId[all].Waiting, byId[all].FirstChapterId));
        Assert.Equal((1, 2, 1, third), (byId[some].Have, byId[some].Wanted, byId[some].Waiting, byId[some].FirstChapterId));
        Assert.Equal((0, 0, 0, null), (byId[none].Have, byId[none].Wanted, byId[none].Waiting, byId[none].FirstChapterId));
    }

    [Fact]
    public async Task A_series_out_of_reach_is_not_counted_for_its_requester()
    {
        var seriesId = SeedSeriesWithChapters(1m);
        Stock(seriesId, onDisk: [1m], queued: []);
        SeedChaptersRequest(seriesId, null, null);

        var limited = Controller(_reader, "reader", MakiPermission.None, rootFolderIds: new HashSet<int> { 9999 });
        var request = Assert.Single(Body<List<SeriesRequestDto>>(await limited.List(ct: default)));

        Assert.Equal((true, null, null), (request.Hidden, request.SeriesId, request.QueuedCount));
        Assert.Equal((null, null, null, null), (request.Have, request.Wanted, request.Waiting, request.FirstChapterId));
    }

    private static MangaBakaLocalStore Catalogue(DumpDbBuilder dump) =>
        new(new MangaBakaDumpOptions(dump.Path, ""), NullLogger<MangaBakaLocalStore>.Instance);

    [Fact]
    public async Task A_request_carries_what_the_catalogue_says()
    {
        using var dump = new DumpDbBuilder();
        dump.AddSeries(1, "One", description: "**Loud** " + new string('a', 500), status: "completed", type: "manhwa",
            totalChapters: "120", contentRating: "safe");
        dump.AddSeries(2, "Two", description: "Hush", contentRating: "pornographic");
        dump.AddSeries(7, "Seven", description: "In the library", status: "releasing");
        SeedShared("1", (_reader, null));
        SeedShared("2", (_reader, null));
        SeedShared("3", (_reader, null));
        SeedChaptersRequest(_db.SeedSeries("Seven", configure: s => s.MangaBakaId = 7), null, null);

        async Task<Dictionary<string, SeriesRequestDto>> ListAsync(int userId, MakiPermission permissions) =>
            Body<List<SeriesRequestDto>>(await Controller(userId, "x", permissions, catalogue: Catalogue(dump)).List(ct: default))
                .ToDictionary(r => r.Title);
        var admin = await ListAsync(_admin, MakiPermission.Admin);
        var member = await ListAsync(_reader, MakiPermission.None);

        var one = admin["Series 1"];
        Assert.Equal(("manhwa", "Completed", 120, "safe"), (one.Type, one.PublicationStatus, one.ChapterCount, one.ContentRating));
        Assert.StartsWith("Loud aaa", one.Synopsis, StringComparison.Ordinal);
        Assert.Equal(400, one.Synopsis!.Length);
        Assert.Equal("In the library", admin["S"].Synopsis);
        Assert.Equal((null, null, null), (admin["Series 3"].Type, admin["Series 3"].Synopsis, admin["Series 3"].PublicationStatus));
        // An admin decides on it, so they read it. A member's own limit holds for them.
        Assert.Equal("Hush", admin["Series 2"].Synopsis);
        Assert.Null(member["Series 2"].Synopsis);
        Assert.Equal(one.Synopsis, member["Series 1"].Synopsis);
    }

    [Fact]
    public async Task Five_hundred_requests_take_as_many_queries_as_three()
    {
        using var dump = new DumpDbBuilder();
        dump.AddSeries(1, "One");
        var second = _db.SeedUser("second", MakiPermission.None);
        var seriesId = SeedSeriesWithChapters(1m, 2m, 3m);
        Stock(seriesId, onDisk: [1m], queued: [2m]);

        void Seed(int from, int count)
        {
            using var db = _db.NewContext();
            for (var i = from; i < from + count; i++)
            {
                var request = new SeriesRequest
                {
                    UserId = _reader, Title = $"{i}", Created = Asked, Status = SeriesRequestStatus.Approved,
                    Kind = i % 2 == 0 ? SeriesRequestKind.NewSeries : SeriesRequestKind.Chapters,
                    MetadataProviderId = i % 2 == 0 ? $"{i}" : null, SeriesId = i % 2 == 0 ? null : seriesId,
                };
                request.People.Add(new SeriesRequestPerson { UserId = _reader, Created = Asked });
                request.People.Add(new SeriesRequestPerson { UserId = second, Created = Asked });
                db.SeriesRequests.Add(request);
            }

            db.SaveChanges();
        }

        async Task<(int Rows, int Queries)> CountAsync(int userId, MakiPermission permissions)
        {
            var counter = new QueryCounter();
            var scope = new DataScope();
            scope.SetUser(userId, true);
            using var context = new MakiDbContext(
                new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(counter).Options, scope);
            var list = Body<List<SeriesRequestDto>>(
                await Controller(userId, "x", permissions, context: context, catalogue: Catalogue(dump)).List(ct: default));
            return (list.Count, counter.Count);
        }

        Seed(1, 3);
        var few = await CountAsync(_admin, MakiPermission.Admin);
        var fewMine = await CountAsync(_reader, MakiPermission.None);
        Seed(4, 497);
        var many = await CountAsync(_admin, MakiPermission.Admin);
        var manyMine = await CountAsync(_reader, MakiPermission.None);

        Assert.Equal((3, 500), (few.Rows, many.Rows));
        Assert.Equal((3, 500), (fewMine.Rows, manyMine.Rows));
        Assert.Equal(few.Queries, many.Queries);
        Assert.Equal(fewMine.Queries, manyMine.Queries);
        Assert.InRange(many.Queries, 1, 9);
    }

    // ---- doubles ----

    private sealed class QueryCounter : DbCommandInterceptor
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

    private sealed class RecordingBroadcaster() : EventBroadcaster(null!, null!)
    {
        public List<(int Id, string Title, string RequestedBy)> Requested { get; } = [];

        public override Task SeriesRequested(int requestId, string title, string requestedBy)
        {
            Requested.Add((requestId, title, requestedBy));
            return Task.CompletedTask;
        }

        public List<(int Id, int[] People)> Changed { get; } = [];

        public override Task RequestChanged(int requestId, IEnumerable<int> userIds)
        {
            Changed.Add((requestId, [.. userIds.Order()]));
            return Task.CompletedTask;
        }
    }

    /// <summary>Answers any provider id as a series whose MangaBaka id is that number.</summary>
    private sealed class FakeMetadataProvider : IMetadataProvider
    {
        public string Name => "fake";

        /// <summary>
        /// Set right before an approval to simulate a provider outage on the second lookup
        /// (<see cref="SeriesCreationService.CreateAsync"/>'s own <c>GetAsync</c>) without also
        /// breaking the first one <c>FillNewSeriesAsync</c> makes at request-creation time.
        /// </summary>
        public string? ThrowForProviderId { get; set; }

        public string ContentRating { get; set; } = "safe";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default)
        {
            if (providerId == ThrowForProviderId)
            {
                throw new InvalidOperationException("Provider unavailable.");
            }

            return Task.FromResult<SeriesMetadata?>(new SeriesMetadata
            {
                ProviderId = providerId,
                Title = $"Series {providerId}",
                MangaBakaId = int.Parse(providerId),
                Year = 2020,
                ContentRating = ContentRating,
            });
        }
    }
}
