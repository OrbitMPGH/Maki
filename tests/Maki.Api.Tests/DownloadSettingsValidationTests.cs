namespace Maki.Api.Tests;
public class DownloadSettingsValidationTests : IDisposable {
    private readonly TestDb _db = new();
    private SettingsService Store() => new(_db.ScopeFactory());
    public void Dispose() => _db.Dispose();
    private SettingsController Controller() => new(localizer: Loc, userLocales: LocaleRes, settings: Store(), naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!,
        embeddingStore: null!, embeddingStatus: null!, embeddingIndexer: null!,
        prebuiltIndex: null!, recoGraph: null!, recoGraphCache: null!, coReadInstaller: null!,
        coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!, readerCohortCache: null!,
        tasteVectorInstaller: null!, vectorIndexCache: null!, modelSwitcher: null!,
        db: _db.NewContext(), updateCheck: null!, currentUser: null!, userSettings: null!,
        kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
        logger: NullLogger<SettingsController>.Instance);
    private DownloadQueueService Queue() => new(_db.ScopeFactory(), TimeProvider.System, Sources.SingleChapterResolver(null, "x"), NullLogger<DownloadQueueService>.Instance);
    private static SettingsController.DownloadSettings Payload(int chaptersLeft = 5, int chapters = 10) => new(ConcurrentChapters: 2, RetryEnabled: true, RetryMaxAttempts: 5, SmartDownloadChaptersLeft: chaptersLeft, SmartDownloadChapters: chapters, ItemTimeoutMinutes: 120);
    [Theory] [InlineData(0, 10)]
    [InlineData(11, 10)]
    [InlineData(5, 0)]
    [InlineData(5, 21)]
    public async Task Smart_download_values_outside_their_range_are_refused(int chaptersLeft, int chapters) { var result = await Controller().SetDownload(Payload(chaptersLeft, chapters), Queue(), default); IsNotType<OkObjectResult>(result); }
    [Fact] public async Task Smart_download_values_inside_their_range_are_saved() { var queue = Queue(); var changed = queue.PollWake; var result = await Controller().SetDownload(Payload(1, 20), queue, default); IsType<OkObjectResult>(result); True(changed.IsCompleted); }
    [Fact] public async Task A_stored_zero_reads_back_clamped_so_the_next_save_validates() {
        var store = Store();
        await store.SetAsync(SettingKeys.SmartDownloadChaptersLeft, "0");
        await store.SetAsync(SettingKeys.SmartDownloadChaptersCount, "0");
        var result = await Controller().GetDownload(default);
        var body = IsType<SettingsController.DownloadSettings>(IsType<OkObjectResult>(result).Value);
        Equal(1, body.SmartDownloadChaptersLeft);
        Equal(1, body.SmartDownloadChapters);
    }
    [Fact] public async Task Torrent_removal_is_off_with_file_deletion_ready_until_someone_turns_it_on() { var body = IsType<SettingsController.DownloadSettings>(IsType<OkObjectResult>(await Controller().GetDownload(default)).Value); Equal("never", body.RemoveCompleted); True(body.RemoveData); }
    [Fact] public async Task Torrent_removal_saves_and_reads_back() {
        await Controller().SetDownload(Payload() with { RemoveCompleted = "afterimport", RemoveData = false }, Queue(), default);
        var body = IsType<SettingsController.DownloadSettings>(IsType<OkObjectResult>(await Controller().GetDownload(default)).Value);
        Equal("afterimport", body.RemoveCompleted);
        False(body.RemoveData);
    }
    [Fact] public async Task A_save_that_leaves_torrent_removal_out_keeps_it() {
        await Controller().SetDownload(Payload() with { RemoveCompleted = "afterimport" }, Queue(), default);
        await Controller().SetDownload(Payload(), Queue(), default);
        Equal("afterimport", await Store().GetAsync(SettingKeys.DownloadClientRemoveCompleted));
    }
    [Fact] public async Task An_unknown_torrent_removal_mode_is_refused() {
        var result = await Controller().SetDownload(Payload() with { RemoveCompleted = "afterwatching" }, Queue(), default);
        IsNotType<OkObjectResult>(result);
        Null(await Store().GetAsync(SettingKeys.DownloadClientRemoveCompleted));
    }
    [Fact] public async Task Removal_after_seeding_is_saved() {
        var result = await Controller().SetDownload(Payload() with { RemoveCompleted = "afterseeding" }, Queue(), default);
        IsType<OkObjectResult>(result);
        Equal("afterseeding", await Store().GetAsync(SettingKeys.DownloadClientRemoveCompleted));
    }
}
