using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Quartz;
namespace Maki.Api.Tests;
[Collection(OneRunPerProcessCollection.Name)]
public class UpgradesControllerTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    public UpgradesControllerTests() => _world.Seed();
    public void Dispose() => _world.Dispose();
    private sealed class RecordingSchedulerFactory : ISchedulerFactory {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<IScheduler>> GetAllSchedulers(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IScheduler> GetScheduler(CancellationToken cancellationToken = default) { Calls++; throw new NotSupportedException(); }
        public Task<IScheduler?> GetScheduler(string schedName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private readonly RecordingSchedulerFactory _scheduler = new();
    private readonly UpgradeScanTracker _tracker = new();
    private async Task<IActionResult> ScanAsync(UpgradeScanRequest? request, MakiPermission permissions) {
        using var db = _world.Db.NewContext();
        using var batches = _world.Batches();
        var controller = new UpgradesController(new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), db, Loc, NullLogger<UpgradesController>.Instance);
        return await controller.Scan(request, _world.Scanner(db, batches), _scheduler, new TestCurrentUser(1, permissions: permissions), _tracker, default);
    }
    private static string Code(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value).GetProperty("code").GetString()!;
    [Fact] public void The_scan_action_is_open_to_anyone_who_may_download() { var attribute = typeof(UpgradesController).GetMethod(nameof(UpgradesController.Scan))!.GetCustomAttribute<AuthorizeAttribute>()!; Equal(Policies.DownloadChapters, attribute.Policy); }
    [Fact] public async Task A_chapter_scan_needs_only_download_permission_and_reports_its_candidates() {
        var (chapterId, _) = _world.Chapter(1);
        var result = await ScanAsync(new UpgradeScanRequest(null, chapterId), MakiPermission.DownloadChapters);
        var dto = Ok<UpgradeScanResultDto>(result);
        Equal(_world.OfficialMappingId, dto.QueuedFromMappingId);
        var candidate = Single(dto.Candidates);
        Equal(UpgradeReasons.Enqueued, candidate.Reason);
        Equal(1600, candidate.MedianWidth);
        Equal(0, _scheduler.Calls);
    }
    [Fact] public async Task A_series_scan_needs_only_download_permission_and_runs_as_a_job() {
        _world.Chapter(1);
        IsType<AcceptedResult>(await ScanAsync(new UpgradeScanRequest(_world.SeriesId), MakiPermission.DownloadChapters));
        Equal(1, _scheduler.Calls);
        Empty(_world.Http.Requested);
        Equal("failed", _tracker.Status(_world.SeriesId)!.State);
    }
    [Theory] [InlineData(MakiPermission.DownloadChapters, false)]
    [InlineData(MakiPermission.DownloadChapters | MakiPermission.ManageDownloadQueue, false)]
    [InlineData(MakiPermission.Admin, true)]
    public async Task The_library_wide_scan_is_admin_only(MakiPermission permissions, bool allowed) {
        var result = await ScanAsync(new UpgradeScanRequest(null), permissions);
        if (allowed) { IsType<AcceptedResult>(result); Equal(1, _scheduler.Calls); }
        else { IsType<ForbidResult>(result); Equal(0, _scheduler.Calls); }
    }
    [Fact] public async Task A_missing_body_is_the_library_wide_scan() { IsType<ForbidResult>(await ScanAsync(null, MakiPermission.DownloadChapters)); IsType<AcceptedResult>(await ScanAsync(null, MakiPermission.Admin)); }
    [Fact] public async Task Naming_both_a_series_and_a_chapter_is_a_400() {
        var (chapterId, _) = _world.Chapter(1);
        var result = await ScanAsync(new UpgradeScanRequest(_world.SeriesId, chapterId), MakiPermission.Admin);
        BadReq(result);
        Equal("error.upgrades.scanTargetAmbiguous", Code(result));
        Empty(_world.Http.Requested);
    }
    private readonly FakeReleases _releases = new();
    private UpgradesController Controller(MakiDbContext db) => new(new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), db, Loc, NullLogger<UpgradesController>.Instance);
    private TorrentUpgradeService Torrents(MakiDbContext db) => new(db, new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), _releases, _world.Inbox, _world.Settings, TimeProvider.System, new FakeRelatedTitles().Provider(), NullLogger<TorrentUpgradeService>.Instance);
    private int Proposal(int seriesId, string guid, TorrentProposalStatus status = TorrentProposalStatus.Pending) {
        using var db = _world.Db.NewContext();
        var release = FakeReleases.Release("Series v01 (Digital) (1r0n)", guid: guid);
        var row = new TorrentProposal {
            SeriesId = seriesId, ReleaseGuid = guid, Title = release.Title, Indexer = release.Indexer,
            ReleaseInfoJson = JsonSerializer.Serialize(release, QualitySnapshot.Json), Status = status,
            SpanJson = JsonSerializer.Serialize(new Maki.Core.Parsing.ReleaseSpan(new Maki.Core.Parsing.NumberRange(1, 1), []), QualitySnapshot.Json),
            ReasonsJson = "[\"over_budget\"]", UpgradeCount = 3, CreatedAtUtc = DateTime.UtcNow
        };
        db.TorrentProposals.Add(row);
        db.SaveChanges();
        return row.Id;
    }
    [Fact] public async Task Proposals_are_listed_only_for_series_the_caller_can_see() {
        var hidden = _world.Db.SeedSeries("Hidden");
        Proposal(_world.SeriesId, "mine");
        Proposal(hidden, "theirs");
        Proposal(_world.SeriesId, "gone", TorrentProposalStatus.Dismissed);
        var userId = _world.Db.SeedUser("reader", MakiPermission.DownloadChapters, allRootFolders: false);
        _world.Db.Do(db =>
{
db.UserRootFolders.Add(new UserRootFolder { UserId = userId, RootFolderId = db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId });
});
        using var scoped = _world.Db.NewContext(userId, allRootFolders: false);
        var result = await Controller(scoped).Proposals(null, "pending", default);
        var dto = Single(Ok<List<TorrentProposalDto>>(result));
        Equal(_world.SeriesId, dto.SeriesId);
        Equal("pending", dto.Status);
        Equal("volume", dto.Tier);
        Equal(1, dto.Span.VolumeStart);
        Equal(["over_budget"], dto.Reasons);
        using var all = _world.Db.NewContext();
        var summary = IsType<UpgradeSummaryDto>(IsType<OkObjectResult>(await Controller(scoped).Summary(new UpgradeTrashService(all, _world.Settings, NullLogger<UpgradeTrashService>.Instance), _world.Settings, default)).Value);
        Equal(1, summary.PendingProposals);
    }
    [Fact] public async Task Proposals_never_send_the_stored_release_link_or_its_key() {
        var release = new ReleaseDto("g", "Series v01 (Digital) (1r0n)", 1, "Nyaa", 5, 0, "torrent", "http://prowlarr.test/1/download?apikey=SECRETKEY&link=x", null, "http://nyaa.test/1?apikey=SECRETKEY");
        _world.Db.Do(db =>
{
db.TorrentProposals.Add(new TorrentProposal { SeriesId = _world.SeriesId, ReleaseGuid = "g", Title = release.Title, Indexer = release.Indexer, ReleaseInfoJson = JsonSerializer.Serialize(release, QualitySnapshot.Json), CreatedAtUtc = DateTime.UtcNow });
});
        using var scoped = _world.Db.NewContext();
        var result = await Controller(scoped).Proposals(null, "pending", default);
        var body = JsonSerializer.Serialize(IsType<OkObjectResult>(result).Value, QualitySnapshot.Json);
        Contains("Series v01", body);
        DoesNotContain("SECRETKEY", body);
        DoesNotContain("apikey", body, OrdinalIgnoreCase);
        DoesNotContain("downloadUrl", body, OrdinalIgnoreCase);
        DoesNotContain("releaseInfo", body, OrdinalIgnoreCase);
        _world.Chapter(1);
        var id = scoped.TorrentProposals.Single().Id;
        await Controller(scoped).GrabProposal(id, Torrents(scoped), new TestCurrentUser(5, permissions: MakiPermission.DownloadChapters), default);
        Equal(release.DownloadUrl, Single(_releases.Grabs).Release.DownloadUrl);
    }
    [Fact] public async Task Grabbing_a_proposal_queues_it_as_the_users_upgrade_and_accepts_it() {
        _world.Chapter(1);
        var id = Proposal(_world.SeriesId, "g");
        using var db = _world.Db.NewContext();
        var user = new TestCurrentUser(5, permissions: MakiPermission.DownloadChapters);
        IsType<OkObjectResult>(await Controller(db).GrabProposal(id, Torrents(db), user, default));
        var grab = Single(_releases.Grabs);
        Equal(DownloadOrigin.Upgrade, grab.Origin);
        Equal(5, grab.UserId);
        Equal(id, TorrentUpgradeInfo.Parse(grab.Info)!.ProposalId);
        using var check = _world.Db.NewContext();
        var row = check.TorrentProposals.Single(p => p.Id == id);
        Equal(TorrentProposalStatus.Accepted, row.Status);
        Equal(1001, row.QueueItemId);
        Equal(5, row.ResolvedByUserId);
        Equal("error.upgrades.proposalResolved", Code(await Controller(db).GrabProposal(id, Torrents(db), user, default)));
        var missing = await Controller(db).GrabProposal(id + 99, Torrents(db), user, default);
        IsType<NotFoundObjectResult>(missing);
        Equal("error.upgrades.proposalNotFound", Code(missing));
    }
    [Fact] public async Task Dismissing_a_proposal_resolves_it_once() {
        var id = Proposal(_world.SeriesId, "g");
        using var db = _world.Db.NewContext();
        var user = new TestCurrentUser(5, permissions: MakiPermission.DownloadChapters);
        NoContentRes(await Controller(db).DismissProposal(id, Torrents(db), user, default));
        IsType<ConflictObjectResult>(await Controller(db).DismissProposal(id, Torrents(db), user, default));
        IsType<NotFoundObjectResult>(await Controller(db).DismissProposal(id + 99, Torrents(db), user, default));
        using var check = _world.Db.NewContext();
        Equal(TorrentProposalStatus.Dismissed, check.TorrentProposals.Single().Status);
        Empty(_releases.Grabs);
    }
    [Theory] [InlineData(MakiPermission.DownloadChapters, true, false)]
    [InlineData(MakiPermission.DownloadChapters, false, false)]
    [InlineData(MakiPermission.Admin, false, true)]
    public async Task The_volume_search_permission_matrix(MakiPermission permissions, bool withSeries, bool allowed) {
        using var db = _world.Db.NewContext();
        var request = new VolumeSearchRequest(withSeries ? _world.SeriesId : null);
        var result = await Controller(db).VolumeSearch(request, Torrents(db), _scheduler, new TestCurrentUser(1, permissions: permissions), default);
        if (withSeries) { var dto = Ok<SeriesVolumeSearchResultDto>(result); Equal(VolumeSearchReasons.NoIndexer, dto.Reason); }
        else if (allowed) { IsType<AcceptedResult>(result); Equal(1, _scheduler.Calls); }
        else { IsType<ForbidResult>(result); Equal(0, _scheduler.Calls); }
    }
    [Fact] public async Task A_volume_search_for_a_missing_series_is_a_404() {
        using var db = _world.Db.NewContext();
        NotFoundRes(await Controller(db).VolumeSearch(new VolumeSearchRequest(_world.SeriesId + 50), Torrents(db), _scheduler, new TestCurrentUser(1, permissions: MakiPermission.DownloadChapters), default));
    }
    [Fact] public async Task A_chapter_without_a_file_or_that_does_not_exist_is_a_404() {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var noFile = await ScanAsync(new UpgradeScanRequest(null, chapterId), MakiPermission.DownloadChapters);
        var missing = await ScanAsync(new UpgradeScanRequest(null, chapterId + 100), MakiPermission.DownloadChapters);
        IsType<NotFoundObjectResult>(noFile);
        Equal("error.upgrades.chapterHasNoFile", Code(noFile));
        Equal("error.upgrades.chapterHasNoFile", Code(missing));
    }
    [Fact] public async Task Unblocking_a_declined_release_expires_it_so_it_blocks_nothing() {
        var declined = Proposal(_world.SeriesId, "stalled", TorrentProposalStatus.Dismissed);
        var pending = Proposal(_world.SeriesId, "open");
        using (var db = _world.Db.NewContext()) {
            NoContentRes(await Controller(db).UnblockProposal(declined, default));
            IsType<ConflictObjectResult>(await Controller(db).UnblockProposal(pending, default));
            IsType<NotFoundObjectResult>(await Controller(db).UnblockProposal(9999, default));
        }
        using var check = _world.Db.NewContext();
        var row = check.TorrentProposals.Single(p => p.Id == declined);
        Equal(TorrentProposalStatus.Expired, row.Status);
        NotNull(row.ResolvedAtUtc);
        var attribute = typeof(UpgradesController).GetMethod(nameof(UpgradesController.UnblockProposal))!.GetCustomAttribute<AuthorizeAttribute>()!;
        Equal(Policies.DownloadChapters, attribute.Policy);
    }
}
