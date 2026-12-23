using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class DownloadSettingsValidationTests : IDisposable
{
    private readonly TestDb _db = new();
    private SettingsService Store() => new(_db.ScopeFactory());

    public void Dispose() => _db.Dispose();

    private SettingsController Controller() => new(
        localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
        settings: Store(),
        naming: null!,
        flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!,
        sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!,
        embeddingStore: null!, embeddingStatus: null!, embeddingIndexer: null!,
        prebuiltIndex: null!, recoGraph: null!, recoGraphCache: null!, coReadInstaller: null!,
        coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!, readerCohortCache: null!,
        tasteVectorInstaller: null!, vectorIndexCache: null!, modelSwitcher: null!,
        db: _db.NewContext(), updateCheck: null!, currentUser: null!, userSettings: null!,
        kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
        logger: NullLogger<SettingsController>.Instance);

    private DownloadQueueService Queue() => new(
        _db.ScopeFactory(), TimeProvider.System, Sources.SingleChapterResolver(null, "x"),
        NullLogger<DownloadQueueService>.Instance);

    private static SettingsController.DownloadSettings Payload(int chaptersLeft = 5, int chapters = 10) =>
        new(ConcurrentChapters: 2, RetryEnabled: true, RetryMaxAttempts: 5,
            SmartDownloadChaptersLeft: chaptersLeft, SmartDownloadChapters: chapters, ItemTimeoutMinutes: 120);

    [Theory]
    [InlineData(0, 10)]
    [InlineData(11, 10)]
    [InlineData(5, 0)]
    [InlineData(5, 21)]
    public async Task Smart_download_values_outside_their_range_are_refused(int chaptersLeft, int chapters)
    {
        var result = await Controller().SetDownload(Payload(chaptersLeft, chapters), Queue(), CancellationToken.None);

        Assert.IsNotType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Smart_download_values_inside_their_range_are_saved()
    {
        var queue = Queue();
        var changed = queue.PollWake;

        var result = await Controller().SetDownload(Payload(1, 20), queue, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.True(changed.IsCompleted);
    }

    [Fact]
    public async Task The_stray_chapter_limit_starts_at_20_saves_and_refuses_a_negative()
    {
        async Task<int?> StoredAsync() => Assert.IsType<SettingsController.DownloadSettings>(
            Assert.IsType<OkObjectResult>(await Controller().GetDownload(CancellationToken.None)).Value).StrayChapterLimit;

        Assert.Equal(20, await StoredAsync());
        Assert.IsType<OkObjectResult>(
            await Controller().SetDownload(Payload() with { StrayChapterLimit = 0 }, Queue(), CancellationToken.None));
        Assert.Equal(0, await StoredAsync());
        Assert.IsNotType<OkObjectResult>(
            await Controller().SetDownload(Payload() with { StrayChapterLimit = -1 }, Queue(), CancellationToken.None));
        Assert.Equal(0, await StoredAsync());
    }

    [Fact]
    public async Task A_stored_zero_reads_back_clamped_so_the_next_save_validates()
    {
        var store = Store();
        await store.SetAsync(SettingKeys.SmartDownloadChaptersLeft, "0");
        await store.SetAsync(SettingKeys.SmartDownloadChaptersCount, "0");

        var result = await Controller().GetDownload(CancellationToken.None);

        var body = Assert.IsType<SettingsController.DownloadSettings>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(1, body.SmartDownloadChaptersLeft);
        Assert.Equal(1, body.SmartDownloadChapters);
    }

    [Fact]
    public async Task Torrent_removal_is_off_with_file_deletion_ready_until_someone_turns_it_on()
    {
        var body = Assert.IsType<SettingsController.DownloadSettings>(
            Assert.IsType<OkObjectResult>(await Controller().GetDownload(CancellationToken.None)).Value);

        Assert.Equal("never", body.RemoveCompleted);
        Assert.True(body.RemoveData);
    }

    [Fact]
    public async Task Torrent_removal_saves_and_reads_back()
    {
        await Controller().SetDownload(
            Payload() with { RemoveCompleted = "afterimport", RemoveData = false }, Queue(), CancellationToken.None);

        var body = Assert.IsType<SettingsController.DownloadSettings>(
            Assert.IsType<OkObjectResult>(await Controller().GetDownload(CancellationToken.None)).Value);
        Assert.Equal("afterimport", body.RemoveCompleted);
        Assert.False(body.RemoveData);
    }

    [Fact]
    public async Task A_save_that_leaves_torrent_removal_out_keeps_it()
    {
        await Controller().SetDownload(Payload() with { RemoveCompleted = "afterimport" }, Queue(), CancellationToken.None);

        await Controller().SetDownload(Payload(), Queue(), CancellationToken.None);

        Assert.Equal("afterimport", await Store().GetAsync(SettingKeys.DownloadClientRemoveCompleted));
    }

    [Fact]
    public async Task An_unknown_torrent_removal_mode_is_refused()
    {
        var result = await Controller().SetDownload(Payload() with { RemoveCompleted = "afterwatching" }, Queue(), CancellationToken.None);

        Assert.IsNotType<OkObjectResult>(result);
        Assert.Null(await Store().GetAsync(SettingKeys.DownloadClientRemoveCompleted));
    }

    [Fact]
    public async Task Removal_after_seeding_is_saved()
    {
        var result = await Controller().SetDownload(Payload() with { RemoveCompleted = "afterseeding" }, Queue(), CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("afterseeding", await Store().GetAsync(SettingKeys.DownloadClientRemoveCompleted));
    }
}
