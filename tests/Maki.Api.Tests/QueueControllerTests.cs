namespace Maki.Api.Tests;
public class QueueControllerTests : IDisposable {
    private readonly TestDb _db = new TestDb().WithDistinctQueueIds();
    private readonly DownloadQueueService _queue;
    private readonly DownloadBatchNotifier _batches;
    private readonly int _seriesId;
    public QueueControllerTests() {
        _queue = new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        _batches = new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), Loc, LocaleRes, TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
        _seriesId = _db.SeedSeries();
    }
    public void Dispose() { _batches.Dispose(); _db.Dispose(); }
    private QueueController Controller(MakiDbContext? db = null) => new(Loc, db ?? _db.NewContext(), _queue, _batches, null!, null!, null!, null!, null!, NullLogger<QueueController>.Instance);
    private int SeedItem(QueueStatus status, int? seriesId = null, bool distinctId = false) {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem { Id = distinctId ? Random.Shared.Next(1_000_000, int.MaxValue) : 0, SeriesId = seriesId ?? _seriesId, Status = status, Protocol = AcquisitionProtocol.Torrent, Title = "release", QueuedAt = Utc(2026, 1, 1) };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }
    private QueueStatus StatusOf(int id) { return _db.Query(db => db.DownloadQueue.Single(q => q.Id == id).Status);}
    [Fact] public async Task List_excludes_completed_and_cancelled() { SeedItem(QueueStatus.Queued); SeedItem(QueueStatus.Completed); SeedItem(QueueStatus.Cancelled); var result = await Controller().List(ct: CancellationToken.None); var dto = Ok<QueueHistoryDto>(result); Equal(1, dto.Total); }
    [Fact] public async Task List_puts_a_parked_import_on_the_first_page() {
        for (var i = 0; i < 3; i++) SeedItem(QueueStatus.Failed); var parked = SeedItem(QueueStatus.AwaitingImport);
        var dto = Ok<QueueHistoryDto>(await Controller().List(pageSize: 2, ct: CancellationToken.None));
        Equal(4, dto.Total);
        Equal(parked, dto.Items[0].Id);
    }
    [Fact] public async Task List_narrows_to_one_series() {
        SeedItem(QueueStatus.Queued);
        SeedItem(QueueStatus.Downloading);
        var other = _db.SeedSeries();
        var all = Ok<QueueHistoryDto>(await Controller().List(seriesId: _seriesId, ct: CancellationToken.None));
        var none = Ok<QueueHistoryDto>(await Controller().List(seriesId: other, ct: CancellationToken.None));
        Equal(2, all.Total);
        Equal(0, none.Total);
    }
    [Fact] public async Task List_by_series_hides_a_series_in_an_ungranted_root_folder() {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var hiddenSeries = _db.SeedSeries("Hidden");
        _db.Do(db =>
{
var grantedRoot = db.Series.Single(s => s.Id == _seriesId).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedRoot });
});
        SeedItem(QueueStatus.Queued, hiddenSeries);
        var visibleItem = SeedItem(QueueStatus.Queued, _seriesId);
        using var scoped = _db.NewContext(reader, allRootFolders: false);
        var hidden = Ok<QueueHistoryDto>(await Controller(scoped).List(seriesId: hiddenSeries, ct: CancellationToken.None));
        var visible = Ok<QueueHistoryDto>(await Controller(scoped).List(seriesId: _seriesId, ct: CancellationToken.None));
        Equal(0, hidden.Total);
        Empty(hidden.Items);
        Equal(visibleItem, Single(visible.Items).Id);
    }
    [Fact] public async Task History_includes_only_completed_and_cancelled() { SeedItem(QueueStatus.Queued); SeedItem(QueueStatus.Completed); SeedItem(QueueStatus.Cancelled); var result = await Controller().History(ct: CancellationToken.None); var dto = Ok<QueueHistoryDto>(result); Equal(2, dto.Total); }
    [Fact] public async Task Retry_rejects_a_non_failed_item() { var id = SeedItem(QueueStatus.Downloading); IsType<ConflictObjectResult>(await Controller().Retry(id, default)); }
    [Fact] public async Task Retry_requeues_a_failed_item_and_signals() { var id = SeedItem(QueueStatus.Failed); var result = await Controller().Retry(id, default); NoContentRes(result); Equal(QueueStatus.Queued, StatusOf(id)); True(_queue.Reader.TryRead(out var signalled)); Equal(id, signalled); }
    [Fact] public async Task Retrying_a_torrent_row_ends_the_torrent_poll_idle_state() { var id = SeedItem(QueueStatus.Failed); var poll = new TorrentPollState(TimeProvider.System); poll.MarkIdle(poll.Generation); True(poll.CanSkip); await Controller().Retry(id, default, poll); False(poll.CanSkip); }
    [Fact] public async Task Remove_deletes_a_queued_item() { var id = SeedItem(QueueStatus.Queued); var result = await Controller().Remove(id, default); NoContentRes(result); using var db = _db.NewContext(); False(db.DownloadQueue.Any(q => q.Id == id)); }
    [Fact] public async Task Remove_cancels_an_in_flight_item() { var id = SeedItem(QueueStatus.Downloading); var result = await Controller().Remove(id, default); NoContentRes(result); Equal(QueueStatus.Cancelled, StatusOf(id)); }
    [Fact] public async Task Remove_leaves_a_row_a_worker_already_completed() { var id = SeedItem(QueueStatus.Completed); var result = await Controller().Remove(id, default); NoContentRes(result); Equal(QueueStatus.Completed, StatusOf(id)); }
    [Fact] public async Task Clear_removes_pending_items_and_cancels_in_flight_items() {
        var queuedId = SeedItem(QueueStatus.Queued);
        var failedId = SeedItem(QueueStatus.Failed);
        var downloadingId = SeedItem(QueueStatus.Downloading);
        var downloadingCancellation = _queue.WorkCancellationToken(downloadingId);
        Equal(3, Ok<QueueClearDto>(await Controller().Clear(default)).Cleared);
        True(downloadingCancellation.IsCancellationRequested);
        using var db = _db.NewContext();
        DoesNotContain(db.DownloadQueue, q => q.Id == queuedId || q.Id == failedId);
        Equal(QueueStatus.Cancelled, StatusOf(downloadingId));
    }
    [Fact] public async Task Remove_refuses_a_torrent_row_being_imported() {
        var id = SeedItem(QueueStatus.Importing, distinctId: true);
        True(TorrentImportService.TryBeginManualImport(id));
        try { var result = await Controller().Remove(id, default); Contains("error.queue.importInProgress", JsonSerializer.Serialize(IsType<ConflictObjectResult>(result).Value)); Equal(QueueStatus.Importing, StatusOf(id)); }
        finally { TorrentImportService.EndManualImport(id); }
    }
    [Fact] public async Task Remove_takes_a_torrent_row_left_reading_Importing_with_no_import_behind_it() { var id = SeedItem(QueueStatus.Importing, distinctId: true); NoContentRes(await Controller().Remove(id, default, blockRelease: false)); Equal(QueueStatus.Cancelled, StatusOf(id)); }
    [Fact] public async Task Remove_of_an_orphaned_Importing_row_waits_for_an_import_claiming_it_again() {
        var id = SeedItem(QueueStatus.Importing, distinctId: true);
        var holding = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var claim = TorrentImportService.UnderImportGateAsync(async () => { holding.SetResult(); await release.Task; TorrentImportService.BeginAutomaticImport(id); return 0; }, default);
        await holding.Task;
        try { var remove = Controller().Remove(id, default); await Task.Delay(200); False(remove.IsCompleted); release.SetResult(); await claim; IsType<ConflictObjectResult>(await remove); Equal(QueueStatus.Importing, StatusOf(id)); }
        finally { release.TrySetResult(); await claim; TorrentImportService.EndAutomaticImport(id); }
    }
    [Fact] public async Task Remove_refuses_a_torrent_row_the_poll_is_importing_before_it_reads_Importing() {
        var id = SeedItem(QueueStatus.Downloading);
        TorrentImportService.BeginAutomaticImport(id);
        try { var result = await Controller().Remove(id, default); IsType<ConflictObjectResult>(result); Equal(QueueStatus.Downloading, StatusOf(id)); }
        finally { TorrentImportService.EndAutomaticImport(id); }
    }
    [Fact] public async Task Remove_refuses_a_parked_row_an_import_claimed_after_it_was_read() {
        var id = SeedItem(QueueStatus.AwaitingImport, distinctId: true);
        var claim = new BeforeQueueCommand(text => text.TrimStart().StartsWith("UPDATE \"DownloadQueue\"", Ordinal), $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Importing} WHERE \"Id\" = {id}", () => TorrentImportService.TryBeginManualImport(id));
        using var db = new MakiDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(claim).Options);
        try { var result = await Controller(db).Remove(id, default); True(claim.Fired); IsType<ConflictObjectResult>(result); Equal(QueueStatus.Importing, StatusOf(id)); }
        finally { TorrentImportService.EndManualImport(id); }
    }
    [Fact] public async Task Remove_still_cancels_a_scraper_row_placing_its_file() {
        int id;
        using (var db = _db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = _seriesId, Status = QueueStatus.Importing, Protocol = AcquisitionProtocol.Scraper, QueuedAt = Utc(2026, 1, 1) };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            id = item.Id;
        }
        NoContentRes(await Controller().Remove(id, default));
        Equal(QueueStatus.Cancelled, StatusOf(id));
    }
    [Fact] public async Task Clear_leaves_a_torrent_row_being_imported_to_finish() {
        var importing = SeedItem(QueueStatus.Importing, distinctId: true);
        var orphaned = SeedItem(QueueStatus.Importing, distinctId: true);
        var downloading = SeedItem(QueueStatus.Downloading);
        True(TorrentImportService.TryBeginManualImport(importing));
        try { var result = await Controller().Clear(default); Equal(2, Ok<QueueClearDto>(result).Cleared); Equal(QueueStatus.Importing, StatusOf(importing)); Equal(QueueStatus.Cancelled, StatusOf(orphaned)); Equal(QueueStatus.Cancelled, StatusOf(downloading)); }
        finally { TorrentImportService.EndManualImport(importing); }
    }
    [Fact] public async Task An_import_reviewed_under_other_parsing_settings_is_refused_and_stays_parked() {
        var id = SeedItem(QueueStatus.AwaitingImport);
        Equal(409, IsAssignableFrom<ObjectResult>(await Controller().Import(id, new ImportDecisionDto(ImportDecision.Replace, ParsingFingerprint: "fr"), default)).StatusCode);
        Equal(QueueStatus.AwaitingImport, StatusOf(id));
    }
    [Fact] public async Task List_clamps_extreme_page_without_overflowing_skip() {
        SeedItem(QueueStatus.Queued);
        var result = await Controller().List(page: int.MaxValue, pageSize: 100, ct: CancellationToken.None);
        var dto = Ok<QueueHistoryDto>(result);
        Empty(dto.Items);
        Equal(1, dto.Total);
        Equal(int.MaxValue / 100, dto.Page);
    }
}
