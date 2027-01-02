using System.IO.Compression;
using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Kavita;
using Maki.Core.Sources;
using Maki.Core.Tests;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The poll that ties torrent queue rows to the download client: hash claiming, the missing-torrent failure and the park gate.</summary>
public class CompletedDownloadJobTests : IDisposable
{
    private readonly TestDb _db = new TestDb().WithDistinctQueueIds();
    private readonly FakeTorrentClient _client = new();
    private readonly RecordingNotifications _notifications = new();
    private readonly RecordingInbox _inbox = new();
    private int _seriesId;

    public CompletedDownloadJobTests()
    {
        _db.SetConfig((SettingKeys.DownloadClientUrl, "http://qbt.test"));
        _seriesId = _db.SeedSeries("Berserk");
        CompletedDownloadJob.ErrorLogged.Clear();
        CompletedDownloadJob.ProgressSeen.Clear();
    }

    public void Dispose() => _db.Dispose();

    private static ClientTorrent Torrent(
        string hash, double progress, DateTime addedAt, string name = "Berserk v01 (Digital)", int? peers = null) => new(
        hash, name, progress, progress >= 1.0, "/dl/" + name, new DateTimeOffset(addedAt), false, null, Peers: peers);

    private sealed class RecordingResearch : IStalledDownloadResearch
    {
        public List<int> Requested { get; } = [];

        public void Request(int seriesId) => Requested.Add(seriesId);
    }

    private sealed class RecordingEvents(IServiceScopeFactory scopes) : EventBroadcaster(new NoopHubContext(), scopes)
    {
        public List<(int SeriesId, int ChapterId, int RootFolderId)> Imported { get; } = [];

        public override Task ChapterImported(int seriesId, int chapterId, int rootFolderId)
        {
            Imported.Add((seriesId, chapterId, rootFolderId));
            return base.ChapterImported(seriesId, chapterId, rootFolderId);
        }
    }

    private readonly RecordingResearch _research = new();

    /// <summary>Sets a row's stall clocks and percentage, as an earlier poll would have left them.</summary>
    private void SetClocks(int id, DateTime? progressAt, DateTime? peersAt = null, int pagesDone = 30)
    {
        using var db = _db.NewContext();
        var row = db.DownloadQueue.Single(q => q.Id == id);
        row.LastProgressAt = progressAt;
        row.LastPeerSeenAt = peersAt;
        row.PagesDone = pagesDone;
        row.PagesTotal = 100;
        db.SaveChanges();
    }

    private int SeedItem(
        QueueStatus status, string? hash, DateTime queuedAt, string title = "Berserk v01", string? contentPath = null)
    {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = _seriesId,
            Protocol = AcquisitionProtocol.Torrent,
            Status = status,
            Title = title,
            ReleaseInfoJson = JsonSerializer.Serialize(
                new ReleaseInfo("guid-" + Guid.NewGuid().ToString("N"), title, "Nyaa", hash, contentPath)),
            QueuedAt = queuedAt,
            SortOrder = 1,
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    /// <summary>
    /// The scopes the job imports in: a context of their own over the same database (with the test's interceptor,
    /// which sees the import's statements as before) and the importer with a real linker and rename.
    /// </summary>
    private IServiceScopeFactory ImportScopes(SettingsService settings, IInterceptor? interceptor)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => interceptor is null
            ? _db.NewContext()
            : new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(interceptor).Options));
        services.AddScoped(sp => Importer(sp.GetRequiredService<MakiDbContext>(), settings));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    /// <summary>The importer with a real linker and rename on <paramref name="db"/>.</summary>
    private TorrentImportService Importer(MakiDbContext db, SettingsService settings, ReleaseService? releases = null)
    {
        var scans = new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), settings, _db.ScopeFactory(),
            NullLogger<KavitaScanService>.Instance);
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var registry = new SourceRegistry([]);
        var linker = new CbzLinkService(db, registry, scans, new StatsEventService(db), archives,
            new SourceAvailability(settings, registry), TestQuality.Create(registry), settings, NullLogger<CbzLinkService>.Instance);
        var rename = new SeriesRenameService(db, new NamingService(settings), scans, new TestLocalizer(),
            NullLogger<SeriesRenameService>.Instance);
        return new TorrentImportService(db, releases!, releases is null ? null! : _client.Registry(), linker, rename, archives,
            settings, new UpgradeEvaluationService(db, TestQuality.Create(registry)), new RecordingInbox(),
            NullLogger<TorrentImportService>.Instance);
    }

    private async Task RunAsync(
        bool withSettings = false, IInterceptor? interceptor = null, EventBroadcaster? events = null, CancellationToken ct = default)
    {
        using var db = interceptor is null
            ? _db.NewContext()
            : new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(interceptor).Options);
        var settings = new SettingsService(_db.ScopeFactory());
        var releases = new ReleaseService(
            db, TestIndexers.Registry(new StubHttpClientFactory("[]")), _client.Registry(), settings, NullLogger<ReleaseService>.Instance);
        var job = new CompletedDownloadJob(
            db, releases, _client.Registry(), ImportScopes(settings, interceptor),
            events ?? new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()),
            null!, _notifications, _inbox, new TestLocalizer(), new TestUserLocaleResolver(),
            NullLogger<CompletedDownloadJob>.Instance, settings: withSettings ? settings : null, research: _research);
        await job.Execute(new TestJobContext(ct: ct));
    }

    private string ReleaseGuidOf(int id)
    {
        using var db = _db.NewContext();
        return JsonSerializer.Deserialize<ReleaseInfo>(db.DownloadQueue.Single(q => q.Id == id).ReleaseInfoJson!)!.Guid;
    }

    private DownloadQueueItem Reload(int id)
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.Single(q => q.Id == id);
    }

    private string? ContentPathOf(int id) => JsonSerializer.Deserialize<ReleaseInfo>(Reload(id).ReleaseInfoJson!)!.ContentPath;

    /// <summary>An empty folder standing in for a finished download, deleted with the test.</summary>
    private static string EmptyDownload()
    {
        var path = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task A_hashless_grab_that_never_appears_fails_after_two_hours()
    {
        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3));

        await RunAsync();

        var item = Reload(id);
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Equal("error.download.torrentMissing", item.ErrorKey);

        var sent = Assert.Single(_notifications.Sent);
        Assert.Equal(NotificationEventType.DownloadFailed, sent.Type);
        Assert.Contains("error.download.torrentMissing", sent.Message.Body);
        Assert.Empty(_inbox.RaisedForSeries);
    }

    [Fact]
    public async Task A_torrent_that_never_appears_blocks_its_release_for_the_volume_search()
    {
        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3));
        var guid = ReleaseGuidOf(id);

        await RunAsync();

        using var db = _db.NewContext();
        var proposal = Assert.Single(db.TorrentProposals);
        Assert.Equal(guid, proposal.ReleaseGuid);
        Assert.Equal(TorrentProposalStatus.Dismissed, proposal.Status);
        Assert.Equal(_seriesId, proposal.SeriesId);
    }

    private static ClientTorrent ErroredTorrent(string hash) => new(
        hash, "Berserk v01 (Digital)", 1.0, false, "/dl/Berserk v01", DateTimeOffset.UtcNow, true, "Missing files");

    [Fact]
    public async Task A_torrent_in_the_clients_error_state_keeps_its_row_and_shows_the_clients_message()
    {
        var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
        _client.Torrents.Add(ErroredTorrent("abc123"));

        await RunAsync();
        await RunAsync();

        var item = Reload(id);
        Assert.Equal(QueueStatus.Downloading, item.Status);
        Assert.Equal(CompletedDownloadJob.ClientErrorKey, item.ErrorKey);
        Assert.Equal("Missing files", item.ErrorMessage);
        Assert.Empty(_notifications.Sent);

        using var db = _db.NewContext();
        Assert.Empty(db.TorrentProposals);
    }

    [Fact]
    public async Task A_torrent_that_recovers_from_an_error_clears_the_reason_and_still_imports()
    {
        var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
        _client.Torrents.Add(ErroredTorrent("abc123"));
        await RunAsync();

        _client.Torrents.Clear();
        _client.Torrents.Add(Torrent("abc123", 0.4, DateTime.UtcNow.AddHours(-1)));
        await RunAsync();

        var item = Reload(id);
        Assert.Equal(QueueStatus.Downloading, item.Status);
        Assert.Null(item.ErrorKey);
        Assert.Null(item.ErrorMessage);
        Assert.Equal(40, item.PagesDone);
        Assert.False(CompletedDownloadJob.ErrorLogged.ContainsKey(id));
    }

    [Theory]
    [InlineData("error.download.torrentClientError", false)]
    [InlineData("error.download.torrentMissing", true)]
    [InlineData("error.download.torrentRemoved", true)]
    [InlineData("error.torrentImport.noComicsEmpty", true)]
    [InlineData("error.torrentImport.noComicsOfType", true)]
    [InlineData(null, false)]
    [InlineData("error.download.unexpected", false)]
    [InlineData("error.torrentImport.notInClient", false)]
    [InlineData("error.torrentImport.pathNotAccessible", false)]
    [InlineData("error.torrentImport.copyFailed", false)]
    public void Only_failures_that_are_the_releases_own_block_it(string? key, bool blocks) =>
        Assert.Equal(blocks, CompletedDownloadJob.BlamesRelease(key));

    [Fact]
    public async Task An_automatic_torrent_failure_also_reaches_the_inbox()
    {
        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3));
        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Single(q => q.Id == id).Origin = DownloadOrigin.MonitorRefresh;
            db.SaveChanges();
        }

        await RunAsync();

        var raised = Assert.Single(_inbox.RaisedForSeries);
        Assert.Equal(InboxEventType.DownloadFailed, raised.Type);
        Assert.Equal("inbox.download.failed", raised.Message.Key);
        Assert.Equal("error.download.torrentMissing", raised.Message.Params!["error"]);
    }

    [Fact]
    public async Task A_failure_already_announced_is_not_announced_again_on_the_next_poll()
    {
        SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3));

        await RunAsync();
        await RunAsync();

        Assert.Single(_notifications.Sent);
    }

    [Fact]
    public async Task A_recent_hashless_grab_is_left_waiting()
    {
        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddMinutes(-5));

        await RunAsync();

        Assert.Equal(QueueStatus.Downloading, Reload(id).Status);
    }

    [Fact]
    public async Task A_hashless_grab_claims_the_torrent_added_after_it_and_follows_its_progress()
    {
        var queuedAt = DateTime.UtcNow.AddMinutes(-10);
        var id = SeedItem(QueueStatus.Downloading, hash: null, queuedAt);
        _client.Torrents.Add(Torrent("abc123", 0.5, queuedAt.AddMinutes(1)));

        await RunAsync();

        var item = Reload(id);
        Assert.Equal("abc123", JsonSerializer.Deserialize<ReleaseInfo>(item.ReleaseInfoJson!)!.TorrentHash);
        Assert.Equal(50, item.PagesDone);
        Assert.Equal(QueueStatus.Downloading, item.Status);
    }

    [Fact]
    public async Task A_torrent_a_finished_row_already_owns_is_not_claimed_by_a_new_grab()
    {
        var queuedAt = DateTime.UtcNow.AddMinutes(-10);
        SeedItem(QueueStatus.Completed, hash: "ABC123", queuedAt.AddDays(-1));
        var id = SeedItem(QueueStatus.Downloading, hash: null, queuedAt);
        _client.Torrents.Add(Torrent("abc123", 1.0, queuedAt.AddMinutes(1)));

        await RunAsync();

        var item = Reload(id);
        Assert.Null(JsonSerializer.Deserialize<ReleaseInfo>(item.ReleaseInfoJson!)!.TorrentHash);
        Assert.Equal(QueueStatus.Downloading, item.Status);
    }

    private const string PackName = "Berserk v01-05 (2024-2026) (Digital) (1r0n)";

    private string? HashOf(int id) =>
        JsonSerializer.Deserialize<ReleaseInfo>(Reload(id).ReleaseInfoJson!)!.TorrentHash;

    [Fact]
    public async Task A_hashless_grab_claims_a_torrent_named_like_its_release_that_the_client_already_had()
    {
        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3), PackName);
        _client.Torrents.Add(Torrent("abc123", 0.5, DateTime.UtcNow.AddDays(-2), PackName));

        await RunAsync();

        Assert.Equal("abc123", HashOf(id));
        Assert.Equal(QueueStatus.Downloading, Reload(id).Status);
    }

    // The older row's window claim took the newer row's torrent and imported its release into the wrong series.
    [Fact]
    public async Task A_window_claim_leaves_a_torrent_named_like_another_waiting_rows_release()
    {
        var queuedAt = DateTime.UtcNow.AddMinutes(-10);
        var older = SeedItem(QueueStatus.Downloading, hash: null, queuedAt, "Vagabond v01");
        var newer = SeedItem(QueueStatus.Downloading, hash: null, queuedAt.AddMinutes(1), PackName);
        _client.Torrents.Add(Torrent("abc123", 0.5, queuedAt.AddMinutes(2), PackName));

        await RunAsync();

        Assert.Null(HashOf(older));
        Assert.Equal("abc123", HashOf(newer));
    }

    [Fact]
    public async Task A_torrent_left_behind_by_a_failed_row_of_the_same_series_is_claimed_by_name()
    {
        SeedItem(QueueStatus.Failed, hash: "abc123", DateTime.UtcNow.AddDays(-1), PackName);
        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3), PackName);
        _client.Torrents.Add(Torrent("abc123", 0.5, DateTime.UtcNow.AddDays(-1), PackName));

        await RunAsync();

        Assert.Equal("abc123", HashOf(id));
    }

    [Theory]
    [InlineData(QueueStatus.Completed)]
    [InlineData(QueueStatus.Cancelled)]
    public async Task A_torrent_a_finished_row_of_the_same_series_holds_is_claimed_by_name(QueueStatus ownerStatus)
    {
        SeedItem(ownerStatus, hash: "abc123", DateTime.UtcNow.AddDays(-1), PackName);
        var id = SeedItem(QueueStatus.Queued, hash: null, DateTime.UtcNow.AddHours(-3), PackName);
        _client.Torrents.Add(Torrent("abc123", 0.5, DateTime.UtcNow.AddDays(-1), PackName));

        await RunAsync();

        Assert.Equal("abc123", HashOf(id));
        Assert.Equal(QueueStatus.Queued, Reload(id).Status);
    }

    [Theory]
    [InlineData(QueueStatus.Failed, true, "Vagabond")]
    [InlineData(QueueStatus.Completed, true, "Vagabond")]
    [InlineData(QueueStatus.Downloading, false, "Berserk")]
    public async Task A_torrent_another_series_or_a_live_row_holds_is_not_claimed_and_the_failure_names_it(
        QueueStatus ownerStatus, bool otherSeries, string ownerSeries)
    {
        var owner = SeedItem(ownerStatus, hash: "abc123", DateTime.UtcNow.AddDays(-1), PackName);
        if (otherSeries)
        {
            using var db = _db.NewContext();
            db.DownloadQueue.Single(q => q.Id == owner).SeriesId = _db.SeedSeries("Vagabond");
            db.SaveChanges();
        }

        var id = SeedItem(QueueStatus.Queued, hash: null, DateTime.UtcNow.AddHours(-3), PackName);
        _client.Torrents.Add(Torrent("abc123", 0.5, DateTime.UtcNow.AddDays(-1), PackName));

        await RunAsync();

        var item = Reload(id);
        Assert.Null(HashOf(id));
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Equal(CompletedDownloadJob.HeldElsewhereKey, item.ErrorKey);
        Assert.Contains(ownerSeries, item.ErrorParamsJson);
        Assert.False(CompletedDownloadJob.BlamesRelease(item.ErrorKey));
    }

    [Fact]
    public async Task A_held_torrent_is_not_swapped_for_another_one_added_in_the_window()
    {
        var other = _db.SeedSeries("Vagabond");
        var owner = SeedItem(QueueStatus.Downloading, hash: "abc123", DateTime.UtcNow.AddDays(-1), PackName);
        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Single(q => q.Id == owner).SeriesId = other;
            db.SaveChanges();
        }

        var id = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddMinutes(-10), PackName);
        _client.Torrents.Add(Torrent("abc123", 0.5, DateTime.UtcNow.AddDays(-1), PackName));
        _client.Torrents.Add(Torrent("def456", 0.5, DateTime.UtcNow.AddMinutes(-9), "Berserk v02 (Digital)"));

        await RunAsync();

        Assert.Null(HashOf(id));
        Assert.Equal(QueueStatus.Downloading, Reload(id).Status);
    }

    [Theory]
    [InlineData("Berserk v01-05 (2024-2026) (Digital) (1r0n)", "berserk v01 05 2024 2026 digital 1r0n")]
    [InlineData("Berserk_v01.cbz", "berserk v01")]
    [InlineData("Berserk v01.5", "berserk v01 5")]
    [InlineData("  ", "")]
    public void Names_compare_without_case_punctuation_or_a_file_extension(string name, string expected) =>
        Assert.Equal(expected, CompletedDownloadJob.ComparableName(name));

    /// <summary>
    /// The archive cancels the row, then the import gets the lock it was waiting on and sees the archive.
    /// That row stays Cancelled: it is not a failed download, so nothing is announced and no release is declined.
    /// </summary>
    [Fact]
    public async Task A_series_archived_while_its_import_waited_for_the_lock_leaves_the_row_cancelled_and_silent()
    {
        var content = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(content);
        try
        {
            using (var archive = ZipFile.Open(Path.Combine(content, "Berserk v01 (Digital).cbz"), ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("Berserk - c001 - p001 [Oak].png").Open());
                writer.Write("page");
            }

            using (var db = _db.NewContext())
            {
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 1, Volume = 1, Language = "en" });
                // One that exists: an import waits for a root folder that is away.
                db.RootFolders.Single().Path = Path.GetTempPath();
                db.SaveChanges();
            }

            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));

            Task run;
            using (await SeriesLocks.SeriesAsync(_seriesId, CancellationToken.None))
            {
                run = RunAsync();
                await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_seriesId) >= 2,
                    "the import never asked for the series lock");
                Assert.False(run.IsCompleted);

                using var db = _db.NewContext();
                db.Series.Single(s => s.Id == _seriesId).ArchivedAt = DateTime.UtcNow;
                db.DownloadQueue.Single(q => q.Id == id).Status = QueueStatus.Cancelled;
                db.SaveChanges();
            }

            await run;

            var item = Reload(id);
            Assert.Equal(QueueStatus.Cancelled, item.Status);
            Assert.Empty(_notifications.Sent);
            Assert.Empty(_inbox.RaisedForSeries);
            using var check = _db.NewContext();
            Assert.Empty(check.TorrentProposals);
        }
        finally
        {
            Directory.Delete(content, recursive: true);
        }
    }

    [Fact]
    public async Task A_row_the_user_cancelled_while_its_import_was_planned_is_not_imported()
    {
        var library = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        var content = Path.Combine(library, "downloads");
        Directory.CreateDirectory(content);
        try
        {
            using (var archive = ZipFile.Open(Path.Combine(content, "Berserk v01 (Digital).cbz"), ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("Berserk - c001 - p001 [Oak].png").Open());
                writer.Write("page");
            }

            using (var db = _db.NewContext())
            {
                db.RootFolders.Single(r => r.Id == db.Series.Single(x => x.Id == _seriesId).RootFolderId).Path = library;
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 1, Volume = 1, Language = "en" });
                db.SaveChanges();
            }

            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));

            // The user's remove of a downloading torrent row, landing while the import plans.
            var cancel = new BeforeQueueCommand(
                text => text.Contains("FROM \"Chapters\"", StringComparison.Ordinal),
                $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Cancelled} WHERE \"Id\" = {id}");

            await RunAsync(interceptor: cancel);

            Assert.True(cancel.Fired);
            Assert.Equal(QueueStatus.Cancelled, Reload(id).Status);
            Assert.DoesNotContain(Directory.EnumerateFiles(library, "*", SearchOption.AllDirectories),
                f => !f.StartsWith(content, StringComparison.Ordinal));
            Assert.Empty(_notifications.Sent);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task A_row_cancelled_while_another_row_imports_keeps_the_users_cancel()
    {
        var library = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        var content = Path.Combine(library, "downloads");
        Directory.CreateDirectory(content);
        try
        {
            using (var archive = ZipFile.Open(Path.Combine(content, "Berserk v01 (Digital).cbz"), ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("Berserk - c001 - p001 [Oak].png").Open());
                writer.Write("page");
            }

            using (var db = _db.NewContext())
            {
                db.RootFolders.Single(r => r.Id == db.Series.Single(x => x.Id == _seriesId).RootFolderId).Path = library;
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 1, Volume = 1, Language = "en" });
                db.SaveChanges();
            }

            // Fails as missing in this poll, which would decline its release and announce it.
            var missing = SeedItem(QueueStatus.Downloading, hash: null, DateTime.UtcNow.AddHours(-3), title: "Berserk v02");
            var finished = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));

            // The user cancels the first row while the second one's import runs.
            var cancel = new BeforeQueueCommand(
                text => text.Contains("FROM \"Chapters\"", StringComparison.Ordinal),
                $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Cancelled} WHERE \"Id\" = {missing}");

            await RunAsync(interceptor: cancel);

            Assert.True(cancel.Fired);
            Assert.Equal(QueueStatus.Cancelled, Reload(missing).Status);
            Assert.Equal(QueueStatus.Completed, Reload(finished).Status);
            Assert.Empty(_notifications.Sent);
            using var check = _db.NewContext();
            Assert.Empty(check.TorrentProposals);
            Assert.NotNull(check.Chapters.Single(c => c.SeriesId == _seriesId).ChapterFileId);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task An_imported_row_removed_while_the_poll_imports_another_stays_completed()
    {
        var library = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        var first = Path.Combine(library, "dl-a");
        var second = Path.Combine(library, "dl-b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            foreach (var (folder, volume) in new[] { (first, 1), (second, 2) })
            {
                using var archive = ZipFile.Open(Path.Combine(folder, $"Berserk v0{volume} (Digital).cbz"), ZipArchiveMode.Create);
                using var writer = new StreamWriter(archive.CreateEntry($"Berserk - c00{volume} - p001 [Oak].png").Open());
                writer.Write("page");
            }

            using (var db = _db.NewContext())
            {
                db.RootFolders.Single(r => r.Id == db.Series.Single(x => x.Id == _seriesId).RootFolderId).Path = library;
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 1, Volume = 1, Language = "en" });
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 2, Volume = 2, Language = "en" });
                db.SaveChanges();
            }

            var a = SeedItem(QueueStatus.Downloading, "aaa111", DateTime.UtcNow.AddHours(-1));
            var b = SeedItem(QueueStatus.Downloading, "bbb222", DateTime.UtcNow.AddHours(-1), title: "Berserk v02");
            _client.Torrents.Add(new ClientTorrent(
                "aaa111", "Berserk v01 (Digital)", 1.0, true, first, DateTimeOffset.UtcNow.AddHours(-1), false, null));
            _client.Torrents.Add(new ClientTorrent(
                "bbb222", "Berserk v02 (Digital)", 1.0, true, second, DateTimeOffset.UtcNow.AddHours(-1), false, null));

            // The user removes A once its import has ended, while B's is still planning.
            var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
            RowCancellation? removed = null;
            var remove = new DuringImport(
                () => !TorrentImportService.IsImportRunning(a) && TorrentImportService.IsImportRunning(b),
                async ct =>
                {
                    using var other = _db.NewContext();
                    removed = await QueueItemCancellation.RemoveOrCancelAsync(other, queue, a, ct, spareImporting: true);
                });

            await RunAsync(interceptor: remove);

            Assert.Equal(RowCancellation.Settled, removed);
            Assert.Equal(QueueStatus.Completed, Reload(a).Status);
            Assert.Equal(QueueStatus.Completed, Reload(b).Status);
            using var check = _db.NewContext();
            Assert.Empty(check.TorrentProposals);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    /// <summary>Runs <paramref name="action"/> once, before the first read outside a transaction while <paramref name="when"/> holds.</summary>
    private sealed class DuringImport(Func<bool> when, Func<CancellationToken, Task> action) : DbCommandInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired && command.Transaction is null && when())
            {
                _fired = true;
                await action(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task A_row_cleared_while_its_import_was_planned_is_not_parked_or_announced()
    {
        var library = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        var content = Path.Combine(library, "downloads");
        Directory.CreateDirectory(content);
        try
        {
            using (var archive = ZipFile.Open(Path.Combine(content, "Berserk v01 (Digital).cbz"), ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("Berserk - c001 - p001 [Oak].png").Open());
                writer.Write("page");
            }

            var existing = Path.Combine(library, "Berserk", "Berserk ch1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
            File.WriteAllBytes(existing, [1, 2, 3]);
            using (var db = _db.NewContext())
            {
                db.RootFolders.Single(r => r.Id == db.Series.Single(x => x.Id == _seriesId).RootFolderId).Path = library;
                var file = new ChapterFile { SeriesId = _seriesId, RelativePath = "Berserk/Berserk ch1.cbz", Size = 3 };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 1, Volume = 1, Language = "en", ChapterFileId = file.Id });
                db.SaveChanges();
            }

            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));

            // Clear's statement for a downloading torrent row, landing while the import plans.
            var clear = new BeforeQueueCommand(
                text => text.Contains("FROM \"Chapters\"", StringComparison.Ordinal),
                $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Cancelled} WHERE \"Id\" = {id}");

            await RunAsync(interceptor: clear);

            Assert.True(clear.Fired);
            Assert.Equal(QueueStatus.Cancelled, Reload(id).Status);
            Assert.Empty(_notifications.Sent);
            Assert.Empty(_inbox.RaisedForSeries);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task A_stalled_row_cancelled_while_the_poll_ran_keeps_its_release_and_its_torrent()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-2);
        var id = SeedItem(QueueStatus.Downloading, "dead09", queuedAt);
        _client.Torrents.Add(Torrent("dead09", 0.3, queuedAt));
        SetClocks(id, DateTime.UtcNow.AddHours(-2));
        CompletedDownloadJob.ProgressSeen[id] = 0.3;
        _client.OnList = () =>
        {
            using var other = _db.NewContext();
            other.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.Downloading)
                .ExecuteUpdate(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled));
        };

        await RunAsync();

        Assert.Equal(QueueStatus.Cancelled, Reload(id).Status);
        Assert.Empty(_client.Removed);
        Assert.Empty(_research.Requested);
        Assert.Empty(_notifications.Sent);
        using var db = _db.NewContext();
        Assert.Empty(db.TorrentProposals);
    }

    [Fact]
    public async Task A_row_deleted_while_the_poll_ran_does_not_lose_the_other_rows_progress()
    {
        var kept = SeedItem(QueueStatus.Downloading, "aaa111", DateTime.UtcNow.AddHours(-1));
        var deleted = SeedItem(QueueStatus.Downloading, "bbb222", DateTime.UtcNow.AddHours(-1));
        _client.Torrents.Add(Torrent("aaa111", 0.4, DateTime.UtcNow.AddHours(-1)));
        _client.Torrents.Add(Torrent("bbb222", 0.6, DateTime.UtcNow.AddHours(-1)));
        _client.OnList = () =>
        {
            using var other = _db.NewContext();
            other.DownloadQueue.Where(q => q.Id == deleted).ExecuteDelete();
        };

        await RunAsync();

        Assert.Equal(40, Reload(kept).PagesDone);
        using var db = _db.NewContext();
        Assert.False(db.DownloadQueue.Any(q => q.Id == deleted));
    }

    [Fact]
    public async Task An_importing_row_goes_back_to_the_user_only_when_no_import_holds_it()
    {
        var running = SeedItem(QueueStatus.Importing, "ccc333", DateTime.UtcNow.AddHours(-1));
        var orphaned = SeedItem(QueueStatus.Importing, "ddd444", DateTime.UtcNow.AddHours(-1));
        _client.Torrents.Add(Torrent("ccc333", 1.0, DateTime.UtcNow.AddHours(-1)));
        _client.Torrents.Add(Torrent("ddd444", 1.0, DateTime.UtcNow.AddHours(-1)));
        TorrentImportService.BeginAutomaticImport(running);
        try
        {
            await RunAsync();
        }
        finally
        {
            TorrentImportService.EndAutomaticImport(running);
        }

        Assert.Equal(QueueStatus.Importing, Reload(running).Status);
        Assert.Equal(QueueStatus.AwaitingImport, Reload(orphaned).Status);
    }

    [Fact]
    public async Task An_orphaned_importing_row_goes_back_to_the_user_while_the_client_is_down()
    {
        var orphaned = SeedItem(QueueStatus.Importing, "ddd444", DateTime.UtcNow.AddHours(-1));
        _client.ListFailure = new HttpRequestException("down");

        await RunAsync();

        Assert.Equal(QueueStatus.AwaitingImport, Reload(orphaned).Status);
    }

    [Fact]
    public async Task An_orphaned_importing_row_goes_back_to_the_user_with_no_client_configured()
    {
        var orphaned = SeedItem(QueueStatus.Importing, "ddd444", DateTime.UtcNow.AddHours(-1));
        _db.SetConfig();

        await RunAsync();

        Assert.Equal(QueueStatus.AwaitingImport, Reload(orphaned).Status);
        Assert.Equal(0, _client.ListCalls);
    }

    [Fact]
    public async Task A_finished_torrent_waiting_for_an_import_decision_is_not_advanced()
    {
        var id = SeedItem(QueueStatus.AwaitingImport, hash: "def456", DateTime.UtcNow.AddHours(-1));
        _client.Torrents.Add(Torrent("def456", 1.0, DateTime.UtcNow.AddHours(-1)));

        await RunAsync();

        var item = Reload(id);
        Assert.Equal(QueueStatus.AwaitingImport, item.Status);
        Assert.Null(item.ErrorKey);
    }

    [Fact]
    public async Task A_finished_torrent_records_where_the_client_put_it_and_a_downloading_one_does_not()
    {
        var done = SeedItem(QueueStatus.AwaitingImport, "def456", DateTime.UtcNow.AddHours(-1));
        var half = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
        _client.Torrents.Add(Torrent("def456", 1.0, DateTime.UtcNow.AddHours(-1)));
        _client.Torrents.Add(Torrent("abc123", 0.6, DateTime.UtcNow.AddHours(-1), name: "Berserk v02 (Digital)"));

        await RunAsync();

        Assert.Equal("/dl/Berserk v01 (Digital)", ContentPathOf(done));
        Assert.Null(ContentPathOf(half));
    }

    [Fact]
    public async Task A_recorded_path_follows_the_torrent_when_the_client_moves_it()
    {
        var id = SeedItem(QueueStatus.AwaitingImport, "def456", DateTime.UtcNow.AddHours(-1), contentPath: "/incomplete/Berserk v01");
        _client.Torrents.Add(Torrent("def456", 1.0, DateTime.UtcNow.AddHours(-1)));

        await RunAsync();

        Assert.Equal("/dl/Berserk v01 (Digital)", ContentPathOf(id));
    }

    [Fact]
    public async Task A_retried_row_whose_torrent_the_client_dropped_imports_from_where_it_finished()
    {
        var download = EmptyDownload();
        try
        {
            using (var db = _db.NewContext())
            {
                db.RootFolders.Single().Path = Path.GetTempPath();
                db.SaveChanges();
            }

            var id = SeedItem(QueueStatus.Queued, "abc123", DateTime.UtcNow.AddHours(-1), contentPath: download);

            await RunAsync();

            // The empty folder was read and found to hold nothing, rather than the row waiting six
            // hours for a torrent that is never coming back.
            var item = Reload(id);
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.Equal("error.torrentImport.noComicsEmpty", item.ErrorKey);
        }
        finally
        {
            Directory.Delete(download, recursive: true);
        }
    }

    [Fact]
    public async Task A_parked_row_whose_torrent_the_client_dropped_waits_for_the_user()
    {
        var download = EmptyDownload();
        try
        {
            var id = SeedItem(QueueStatus.AwaitingImport, "abc123", DateTime.UtcNow.AddHours(-1), contentPath: download);

            await RunAsync();

            var item = Reload(id);
            Assert.Equal(QueueStatus.AwaitingImport, item.Status);
            Assert.Null(item.ErrorKey);
        }
        finally
        {
            Directory.Delete(download, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/dl/gone since")]
    public async Task A_missing_torrent_with_no_files_to_fall_back_on_waits_out_the_grace(string? contentPath)
    {
        var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1), contentPath: contentPath);

        await RunAsync();

        var item = Reload(id);
        Assert.Equal(QueueStatus.Downloading, item.Status);
        Assert.Null(item.ErrorKey);
    }

    [Fact]
    public async Task A_torrent_the_client_already_had_before_the_grab_is_recorded_as_the_users()
    {
        var grabbed = DateTime.UtcNow.AddHours(-1);
        var old = SeedItem(QueueStatus.AwaitingImport, "def456", grabbed);
        var own = SeedItem(QueueStatus.AwaitingImport, "abc123", grabbed);
        _client.Torrents.Add(Torrent("def456", 1.0, grabbed.AddDays(-30)));
        _client.Torrents.Add(Torrent("abc123", 1.0, grabbed.AddSeconds(-2), name: "Berserk v02 (Digital)"));

        await RunAsync();

        Assert.True(JsonSerializer.Deserialize<ReleaseInfo>(Reload(old).ReleaseInfoJson!)!.AddedBeforeGrab);
        Assert.False(JsonSerializer.Deserialize<ReleaseInfo>(Reload(own).ReleaseInfoJson!)!.AddedBeforeGrab);
    }

    [Fact]
    public async Task A_torrent_with_no_progress_for_an_hour_fails_leaves_the_client_blocks_its_release_and_searches_again()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-2);
        var id = SeedItem(QueueStatus.Downloading, "dead01", queuedAt);
        var guid = ReleaseGuidOf(id);
        _client.Torrents.Add(Torrent("dead01", 0.3, queuedAt, peers: 2));
        SetClocks(id, DateTime.UtcNow.AddHours(-1).AddMinutes(-1), DateTime.UtcNow);
        CompletedDownloadJob.ProgressSeen[id] = 0.3;

        await RunAsync();

        var row = Reload(id);
        Assert.Equal(QueueStatus.Failed, row.Status);
        Assert.Equal(CompletedDownloadJob.StalledKey, row.ErrorKey);
        Assert.Equal([("dead01", false)], _client.Removed);
        using var db = _db.NewContext();
        var proposal = Assert.Single(db.TorrentProposals);
        Assert.Equal(guid, proposal.ReleaseGuid);
        Assert.Equal(TorrentProposalStatus.Dismissed, proposal.Status);
        Assert.Equal([_seriesId], _research.Requested);
    }

    [Fact]
    public async Task A_torrent_with_no_seed_or_peer_for_the_limit_fails_as_no_peers_and_blocks_its_release()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-3);
        var id = SeedItem(QueueStatus.Downloading, "lone01", queuedAt);
        _client.Torrents.Add(Torrent("lone01", 0.3, queuedAt, peers: 0));
        SetClocks(id, DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddHours(-2));
        CompletedDownloadJob.ProgressSeen[id] = 0.3;

        await RunAsync();

        var row = Reload(id);
        Assert.Equal(QueueStatus.Failed, row.Status);
        Assert.Equal(CompletedDownloadJob.NoPeersKey, row.ErrorKey);
        Assert.True(CompletedDownloadJob.BlamesRelease(row.ErrorKey));
        using var db = _db.NewContext();
        Assert.Equal(TorrentProposalStatus.Dismissed, Assert.Single(db.TorrentProposals).Status);
        Assert.Equal([_seriesId], _research.Requested);
    }

    [Fact]
    public async Task A_magnet_still_fetching_metadata_with_nobody_to_ask_counts_as_stalled()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-3);
        var id = SeedItem(QueueStatus.Downloading, "meta01", queuedAt);
        _client.Torrents.Add(Torrent("meta01", 0.0, queuedAt, peers: 0));
        SetClocks(id, DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-2), pagesDone: 0);
        CompletedDownloadJob.ProgressSeen[id] = 0.0;

        await RunAsync();

        Assert.Equal(CompletedDownloadJob.NoPeersKey, Reload(id).ErrorKey);
    }

    [Fact]
    public async Task The_stall_clock_survives_a_restart_inside_the_limit_unless_the_torrent_moved_meanwhile()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-3);
        var stuck = SeedItem(QueueStatus.Downloading, "stuck1", queuedAt);
        var moved = SeedItem(QueueStatus.Downloading, "moved1", queuedAt);
        _client.Torrents.Add(Torrent("stuck1", 0.3, queuedAt));
        _client.Torrents.Add(Torrent("moved1", 0.45, queuedAt));
        var started = DateTime.UtcNow.AddMinutes(-40);
        SetClocks(stuck, started, pagesDone: 30);
        SetClocks(moved, started, pagesDone: 30);

        await RunAsync();

        var row = Reload(stuck);
        Assert.Equal(QueueStatus.Downloading, row.Status);
        Assert.Equal(started, row.LastProgressAt!.Value, TimeSpan.FromSeconds(1));
        row = Reload(moved);
        Assert.Equal(QueueStatus.Downloading, row.Status);
        Assert.True(row.LastProgressAt > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task A_first_look_after_downtime_longer_than_the_limit_starts_both_clocks_again()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-5);
        var slow = SeedItem(QueueStatus.Downloading, "slow02", queuedAt);
        var reconnecting = SeedItem(QueueStatus.Downloading, "recon1", queuedAt);
        // A large pack that moved under a percent, and a client with nobody connected yet.
        _client.Torrents.Add(Torrent("slow02", 0.305, queuedAt, peers: 4));
        _client.Torrents.Add(Torrent("recon1", 0.3, queuedAt, peers: 0));
        var beforeDowntime = DateTime.UtcNow.AddHours(-4);
        SetClocks(slow, beforeDowntime, beforeDowntime, pagesDone: 30);
        SetClocks(reconnecting, beforeDowntime, beforeDowntime, pagesDone: 30);

        await RunAsync();

        Assert.All(new[] { slow, reconnecting }, id =>
        {
            var row = Reload(id);
            Assert.Equal(QueueStatus.Downloading, row.Status);
            Assert.True(row.LastProgressAt > DateTime.UtcNow.AddMinutes(-1));
            Assert.True(row.LastPeerSeenAt > DateTime.UtcNow.AddMinutes(-1));
        });
        Assert.Empty(_client.Removed);
        Assert.Empty(_research.Requested);
    }

    [Fact]
    public async Task A_torrent_that_moved_while_Maki_was_down_is_not_failed_for_no_peers_on_the_first_look()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-3);
        var id = SeedItem(QueueStatus.Downloading, "moved2", queuedAt);
        _client.Torrents.Add(Torrent("moved2", 0.45, queuedAt, peers: 0));
        SetClocks(id, DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-2), pagesDone: 30);

        await RunAsync();

        var row = Reload(id);
        Assert.Equal(QueueStatus.Downloading, row.Status);
        Assert.True(row.LastPeerSeenAt > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task The_stall_limit_follows_the_setting_and_zero_turns_it_off()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-3);
        var id = SeedItem(QueueStatus.Downloading, "slow01", queuedAt);
        _client.Torrents.Add(Torrent("slow01", 0.3, queuedAt, peers: 0));
        SetClocks(id, DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-2));
        CompletedDownloadJob.ProgressSeen[id] = 0.3;

        _db.SetConfig((SettingKeys.DownloadClientUrl, "http://qbt.test"), (SettingKeys.DownloadClientStallHours, "3"));
        await RunAsync(withSettings: true);
        Assert.Equal(QueueStatus.Downloading, Reload(id).Status);

        _db.SetConfig((SettingKeys.DownloadClientUrl, "http://qbt.test"), (SettingKeys.DownloadClientStallHours, "0"));
        await RunAsync(withSettings: true);
        var row = Reload(id);
        Assert.Equal(QueueStatus.Downloading, row.Status);
        Assert.Null(row.LastProgressAt);
        Assert.Null(row.LastPeerSeenAt);
        Assert.Empty(_research.Requested);
    }

    [Fact]
    public async Task A_stalled_torrent_the_client_already_had_is_failed_but_left_in_the_client()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-2);
        var id = SeedItem(QueueStatus.Downloading, "dead02", queuedAt);
        _client.Torrents.Add(Torrent("dead02", 0.3, queuedAt.AddDays(-1)));
        SetClocks(id, DateTime.UtcNow.AddHours(-2));
        CompletedDownloadJob.ProgressSeen[id] = 0.3;

        await RunAsync();

        Assert.Equal(QueueStatus.Failed, Reload(id).Status);
        Assert.Empty(_client.Removed);
    }

    [Fact]
    public async Task A_torrent_that_moved_has_peers_or_that_the_client_holds_is_not_stalled()
    {
        var queuedAt = DateTime.UtcNow.AddHours(-2);
        var moving = SeedItem(QueueStatus.Downloading, "move01", queuedAt);
        var held = SeedItem(QueueStatus.Downloading, "held01", queuedAt);
        var fresh = SeedItem(QueueStatus.Downloading, "new01", queuedAt);
        _client.Torrents.Add(Torrent("move01", 0.4, queuedAt, peers: 3));
        _client.Torrents.Add(Torrent("held01", 0.3, queuedAt) with { IsHeld = true });
        _client.Torrents.Add(Torrent("new01", 0.0, queuedAt, peers: 0));
        var longAgo = DateTime.UtcNow.AddHours(-3);
        SetClocks(moving, longAgo, longAgo);
        SetClocks(held, longAgo, longAgo);
        CompletedDownloadJob.ProgressSeen[moving] = 0.3;
        CompletedDownloadJob.ProgressSeen[held] = 0.3;

        await RunAsync();

        Assert.All(new[] { moving, held, fresh }, id => Assert.Equal(QueueStatus.Downloading, Reload(id).Status));
        Assert.Empty(_client.Removed);
        var moved = Reload(moving);
        Assert.True(moved.LastProgressAt > longAgo);
        Assert.True(moved.LastPeerSeenAt > longAgo);
        Assert.Null(Reload(held).LastProgressAt);
        Assert.False(CompletedDownloadJob.ProgressSeen.ContainsKey(held));
        Assert.NotNull(Reload(fresh).LastPeerSeenAt);
    }

    /// <summary>
    /// A library folder holding a finished download of volume 1 in <c>downloads</c>, with the series rooted there
    /// and chapter 1 waiting for a file. Deleted by the caller.
    /// </summary>
    private (string Library, string Content) FinishedDownload()
    {
        var library = Path.Combine(Path.GetTempPath(), "maki-job-" + Guid.NewGuid().ToString("N")[..8]);
        var content = Path.Combine(library, "downloads");
        Directory.CreateDirectory(content);
        using (var archive = ZipFile.Open(Path.Combine(content, "Berserk v01 (Digital).cbz"), ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("Berserk - c001 - p001 [Oak].png").Open());
            writer.Write("page");
        }

        using var db = _db.NewContext();
        db.RootFolders.Single(r => r.Id == db.Series.Single(x => x.Id == _seriesId).RootFolderId).Path = library;
        db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 1, Volume = 1, Language = "en" });
        db.SaveChanges();
        return (library, content);
    }

    private static bool WritesOutcome(string text) =>
        text.TrimStart().StartsWith("UPDATE \"DownloadQueue\"", StringComparison.Ordinal) &&
        text.Contains("\"CompletedAt\"", StringComparison.Ordinal);

    /// <summary>Cancels <paramref name="cts"/> once, just before the first command whose text <paramref name="matches"/>.</summary>
    private sealed class CancelBefore(Func<string, bool> matches, CancellationTokenSource cts) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Cancel(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Cancel(command);
            return ValueTask.FromResult(result);
        }

        private void Cancel(System.Data.Common.DbCommand command)
        {
            if (!Fired && matches(command.CommandText))
            {
                Fired = true;
                cts.Cancel();
            }
        }
    }

    /// <summary>Fails the first transaction the poll begins: its save, when nothing else in the tick uses one.</summary>
    private sealed class FailFirstTransaction : DbTransactionInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                throw new InvalidOperationException("database is locked");
            }

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task A_shutdown_once_the_files_are_placed_still_leaves_the_row_completed()
    {
        var (library, content) = FinishedDownload();
        try
        {
            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));
            using var cts = new CancellationTokenSource();
            var shutdown = new CancelBefore(WritesOutcome, cts);

            try
            {
                await RunAsync(interceptor: shutdown, ct: cts.Token);
            }
            catch (OperationCanceledException)
            {
                // The naming step after it honours the shutdown.
            }

            Assert.True(shutdown.Fired);
            Assert.Equal(QueueStatus.Completed, Reload(id).Status);

            // The next poll must not hand it back to the user as a release still to import.
            await RunAsync();
            Assert.Equal(QueueStatus.Completed, Reload(id).Status);
            using var check = _db.NewContext();
            Assert.NotNull(check.Chapters.Single(c => c.SeriesId == _seriesId).ChapterFileId);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task A_failed_import_stays_failed_when_the_poll_fails_before_its_save()
    {
        var (library, content) = FinishedDownload();
        try
        {
            // A folder where the file has to go, so the copy fails once the row is claimed.
            Directory.CreateDirectory(Path.Combine(library, "Berserk", "Berserk v01 (Digital).cbz"));
            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));
            var locked = new FailFirstTransaction();

            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(interceptor: locked));
            Assert.True(locked.Fired);

            await RunAsync();
            var item = Reload(id);
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.Equal("error.torrentImport.copyFailed", item.ErrorKey);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task A_reviewed_import_whose_request_drops_once_the_files_are_placed_still_completes()
    {
        var (library, content) = FinishedDownload();
        try
        {
            var id = SeedItem(QueueStatus.AwaitingImport, "abc123", DateTime.UtcNow.AddHours(-1), contentPath: content);
            using var cts = new CancellationTokenSource();
            var dropped = new CancelBefore(WritesOutcome, cts);
            var settings = new SettingsService(_db.ScopeFactory());
            using (var db = new MakiDbContext(
                       new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(dropped).Options))
            {
                var releases = new ReleaseService(
                    db, TestIndexers.Registry(new StubHttpClientFactory("[]")), _client.Registry(), settings,
                    NullLogger<ReleaseService>.Instance);
                using var batches = new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
                    new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
                var controller = new Maki.Api.Controllers.QueueController(
                    new TestLocalizer(), db, null!, batches, null!, null!, Importer(db, settings, releases),
                    new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()), null!,
                    NullLogger<Maki.Api.Controllers.QueueController>.Instance);

                try
                {
                    await controller.Import(id, new Maki.Api.Dtos.ImportDecisionDto(Maki.Api.Dtos.ImportDecision.Replace), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // The naming step after it honours the dropped request.
                }
            }

            Assert.True(dropped.Fired);
            Assert.Equal(QueueStatus.Completed, Reload(id).Status);

            await RunAsync();
            Assert.Equal(QueueStatus.Completed, Reload(id).Status);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task An_automatic_torrent_import_broadcasts_chapter_imported()
    {
        var (library, content) = FinishedDownload();
        try
        {
            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null));
            var events = new RecordingEvents(_db.ScopeFactory());

            await RunAsync(events: events);

            Assert.Equal(QueueStatus.Completed, Reload(id).Status);
            using var check = _db.NewContext();
            var rootFolderId = check.Series.Single(s => s.Id == _seriesId).RootFolderId;
            var sent = Assert.Single(events.Imported);
            Assert.Equal((_seriesId, 0, rootFolderId), sent);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    [Fact]
    public async Task A_reviewed_torrent_import_broadcasts_chapter_imported()
    {
        var (library, content) = FinishedDownload();
        try
        {
            var id = SeedItem(QueueStatus.AwaitingImport, "abc123", DateTime.UtcNow.AddHours(-1), contentPath: content);
            var settings = new SettingsService(_db.ScopeFactory());
            var events = new RecordingEvents(_db.ScopeFactory());
            using (var db = _db.NewContext())
            {
                var releases = new ReleaseService(
                    db, TestIndexers.Registry(new StubHttpClientFactory("[]")), _client.Registry(), settings,
                    NullLogger<ReleaseService>.Instance);
                using var batches = new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
                    new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
                var controller = new Maki.Api.Controllers.QueueController(
                    new TestLocalizer(), db, null!, batches, null!, null!, Importer(db, settings, releases),
                    events, null!, NullLogger<Maki.Api.Controllers.QueueController>.Instance);

                await controller.Import(id, new Maki.Api.Dtos.ImportDecisionDto(Maki.Api.Dtos.ImportDecision.Replace), CancellationToken.None);
            }

            Assert.Equal(QueueStatus.Completed, Reload(id).Status);
            using var check = _db.NewContext();
            var rootFolderId = check.Series.Single(s => s.Id == _seriesId).RootFolderId;
            var sent = Assert.Single(events.Imported);
            Assert.Equal((_seriesId, 0, rootFolderId), sent);
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }

    /// <summary>
    /// qBittorrent without a subfolder reports its whole downloads folder as the torrent's content. Another
    /// download lying there must not come in, and nothing is imported while the client has not said which files count.
    /// </summary>
    [Fact]
    public async Task A_torrent_sharing_its_folder_imports_only_its_own_files()
    {
        var (library, content) = FinishedDownload();
        try
        {
            using (var archive = ZipFile.Open(Path.Combine(content, "Berserk v02 (Digital).cbz"), ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("Berserk - c002 - p001 [Oak].png").Open());
                writer.Write("page");
            }

            using (var db = _db.NewContext())
            {
                db.Chapters.Add(new Chapter { SeriesId = _seriesId, Number = 2, Volume = 2, Language = "en" });
                db.SaveChanges();
            }

            var id = SeedItem(QueueStatus.Downloading, "abc123", DateTime.UtcNow.AddHours(-1));
            _client.Torrents.Add(new ClientTorrent(
                "abc123", "Berserk v01 (Digital)", 1.0, true, content, DateTimeOffset.UtcNow.AddHours(-1), false, null,
                SharesFolder: true));

            await RunAsync();
            Assert.Equal(QueueStatus.Downloading, Reload(id).Status);
            Assert.Null(ContentPathOf(id));

            _client.Files["abc123"] = ["Berserk v01 (Digital).cbz"];
            await RunAsync();

            Assert.Equal(QueueStatus.Completed, Reload(id).Status);
            using var check = _db.NewContext();
            Assert.Equal([1m], check.Chapters.Where(c => c.ChapterFileId != null).Select(c => c.Number!.Value).ToList());
        }
        finally
        {
            Directory.Delete(library, recursive: true);
        }
    }
}
