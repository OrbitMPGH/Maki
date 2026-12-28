using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Parsing;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Core.Tests;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Volume archives a linked source hosts, from the search that offers them to the file in the library: no
/// indexer and no download client anywhere, except where a test sets one up.
/// </summary>
public sealed partial class DirectReleaseTests : IDisposable
{
    private const string Provenance = "direct:archives";
    private static readonly DateTime Uploaded = new(2025, 4, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly FakeArchiveSource _source = new();
    private readonly UpgradeWorld _world;
    private readonly FakeTorrentClient _client = new();
    private readonly DownloadBatchNotifier _batches;
    private readonly int _mappingId;
    private TimeSpan _readFor = TimeSpan.FromSeconds(30);
    private IHttpClientFactory _indexer = new StubHttpClientFactory("[]");

    public DirectReleaseTests() : this(new TestDb())
    {
    }

    private DirectReleaseTests(TestDb database)
    {
        _world = new UpgradeWorld(extra: _source, db: database).Seed(p => p.Cutoff = QualityTier.Volume, s =>
        {
            s.Title = "Kaguya";
            s.FolderName = "Kaguya";
        });
        _batches = _world.Batches();
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        Directory.CreateDirectory(_world.Library);
        using var db = _world.Db.NewContext();
        var mapping = new SourceMapping
        {
            SeriesId = _world.SeriesId, SourceName = FakeArchiveSource.SourceName, SourceSeriesId = "series", Priority = 3
        };
        db.SourceMappings.Add(mapping);
        db.SaveChanges();
        _mappingId = mapping.Id;
        _source.OnDownload = (path, target, _) =>
        {
            Cbz(target, _archives[path]);
            return Task.CompletedTask;
        };

        // Running imports are tracked by row id for the whole process, so a test elsewhere that uses row 1 must not see these.
        Edit(db => db.Database.ExecuteSqlRaw("INSERT INTO sqlite_sequence (name, seq) VALUES ('DownloadQueue', 700000)"));
    }

    public void Dispose()
    {
        _batches.Dispose();
        _world.Dispose();
    }

    /// <summary>The page names of each archive the source hosts.</summary>
    private readonly Dictionary<string, string[]> _archives = [];

    private static string[] PagesOf(int volume, params int[] chapters) =>
        [.. chapters.SelectMany(c => Enumerable.Range(1, 2).Select(p => $"Kaguya - c{c:000} (v{volume:00}) - p{p:000}.png"))];

    private static void Cbz(string path, IEnumerable<string> pages)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var page in pages)
        {
            using var stream = zip.CreateEntry(page).Open();
            stream.Write(TestQuality.Png(40, 60));
        }
    }

    /// <summary>A volume in the catalogue whose pages were read, and the same archive on the source.</summary>
    private string Volume(int volume, int[] chapters, string group = "1r0n", string language = "en", long size = 1000, int[]? inside = null, string? name = null)
    {
        var path = $"Manga/Kaguya/{name ?? $"Kaguya v{volume:00} (Digital) ({group})"}.cbz";
        _archives[path] = inside is { Length: 0 } ? ["p1.png", "p2.png"] : PagesOf(volume, inside ?? chapters);
        using var db = _world.Db.NewContext();
        db.SourceReleases.Add(new SourceRelease
        {
            SourceMappingId = _mappingId, Path = path, Language = language, SizeBytes = size, UploadedAt = Uploaded,
            VolumeStart = volume, VolumeEnd = volume, FirstSeenAt = Uploaded, ContentsReadAt = Uploaded,
            Contents = name is not null ? ReleaseContentState.FromName
                : chapters.Length > 0 ? ReleaseContentState.FromPages : ReleaseContentState.NoMarkers,
            MarkersJson = SourceRelease.FormatMarkers([.. chapters.Select(c => (decimal)c)])
        });
        db.SaveChanges();
        return DirectRelease.GuidOf(FakeArchiveSource.SourceName, path);
    }

    /// <summary>Chapters 1 to <paramref name="count"/>, three to a volume.</summary>
    private void Chapters(int count, bool withFiles, bool onDisk = false)
    {
        for (var n = 1; n <= count; n++)
        {
            var (id, _) = _world.Chapter(n, withFile: withFiles, onDisk: onDisk, pages: 2, width: 40);
            using var db = _world.Db.NewContext();
            db.Chapters.Single(c => c.Id == id).Volume = (n + 2) / 3;
            db.SaveChanges();
        }
    }

    private DirectReleaseService Direct(MakiDbContext db) => new(db, _world.Registry, _world.Availability);

    private ReleaseService Releases(MakiDbContext db) => new(
        db, TestIndexers.Registry(_indexer), _client.Registry(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<ReleaseService>.Instance,
        directReleases: Direct(db), queue: _world.Queue);

    private TorrentUpgradeService Torrents(MakiDbContext db) => new(
        db, new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), Releases(db), _world.Inbox, _world.Settings,
        SettableClock.LocalNoon(), new FakeRelatedTitles().Provider(), NullLogger<TorrentUpgradeService>.Instance,
        _world.Registry, _world.Availability, Direct(db));

    private TorrentImportService Importer(MakiDbContext db)
    {
        var scans = new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _world.Settings,
            _world.Db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);
        var linker = new CbzLinkService(db, _world.Registry, scans, new StatsEventService(db), _world.Archives,
            _world.Availability, TestQuality.Create(_world.Registry), _world.Settings, NullLogger<CbzLinkService>.Instance,
            fromFiles: new ChapterFromFilesService(db, new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance), _world.Settings, NullLogger<ChapterFromFilesService>.Instance));
        var rename = new SeriesRenameService(db, new NamingService(_world.Settings), scans, new TestLocalizer(),
            NullLogger<SeriesRenameService>.Instance);
        return new TorrentImportService(db, Releases(db), _client.Registry(), linker, rename, _world.Archives, _world.Settings,
            new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), _world.Inbox,
            NullLogger<TorrentImportService>.Instance, paths: _world.Paths);
    }

    private readonly NoopHubContext _hub = new();

    private async Task ProcessAsync(int itemId, CancellationToken ct = default)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _world.Db.NewContext());
        services.AddScoped(sp => Importer(sp.GetRequiredService<MakiDbContext>()));
        await using var provider = services.BuildServiceProvider();
        using var db = _world.Db.NewContext();
        var processor = new DirectReleaseProcessor(db, _world.Registry, Direct(db), _world.Queue, _batches, Substitution(db), _world.Paths,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new EventBroadcaster(_hub, _world.Db.ScopeFactory()), null!, _world.Notifications, _world.Inbox,
            new TestLocalizer(), new TestUserLocaleResolver(), NullLogger<DirectReleaseProcessor>.Instance)
        {
            ProgressEvery = TimeSpan.FromMilliseconds(20)
        };
        await processor.ProcessAsync(itemId, ct);
    }

    private VolumeSubstitution Substitution(MakiDbContext db) => new(
        db, _world.Settings, _world.Queue, _batches, Direct(db), Releases(db), Sources.Resolver(_world.Registry, _world.Availability),
        new SourceOrderService(_world.Registry, TestQuality.Create(_world.Registry)), _world.Registry,
        new ReleaseContentsReader(db, _world.Registry, _world.Availability, _world.Queue, TimeProvider.System, NullLogger<ReleaseContentsReader>.Instance),
        new EventBroadcaster(_hub, _world.Db.ScopeFactory()), NullLogger<VolumeSubstitution>.Instance)
    {
        ReadFor = _readFor
    };

    private async Task<DownloadQueueItem> GrabAsync(string guid, string? info = null)
    {
        using var db = _world.Db.NewContext();
        var release = await Direct(db).FindAsync(_world.SeriesId, guid, CancellationToken.None);
        return await Releases(db).GrabAsync(_world.SeriesId, release!, DownloadOrigin.Manual, null, info);
    }

    private async Task<string> RefusedAsync(ReleaseDto release)
    {
        using var db = _world.Db.NewContext();
        return (await Assert.ThrowsAsync<ReleaseRefusedException>(
            () => Releases(db).GrabAsync(_world.SeriesId, release, DownloadOrigin.Manual, null, null))).Key;
    }

    private async Task<ReleaseDto> FindAsync(string guid)
    {
        using var db = _world.Db.NewContext();
        return (await Direct(db).FindAsync(_world.SeriesId, guid, CancellationToken.None))!;
    }

    private List<DownloadQueueItem> Rows()
    {
        using var db = _world.Db.NewContext();
        return [.. db.DownloadQueue.AsNoTracking().OrderBy(q => q.Id)];
    }

    private DownloadQueueItem Row(int id) => Rows().Single(q => q.Id == id);

    private void Edit(Action<MakiDbContext> edit)
    {
        using var db = _world.Db.NewContext();
        edit(db);
        db.SaveChanges();
    }

    private string Staged(DownloadQueueItem item) => DirectStaging.FileOf(_world.Paths, item.Id, item.SourceChapterId!);

    private Task<SeriesVolumeSearchResult> VolumeSearchAsync(bool volumeFirst = false)
    {
        var db = _world.Db.NewContext();
        return Torrents(db).SearchSeriesAsync(_world.SeriesId, CancellationToken.None, volumeFirst: volumeFirst);
    }

    private async Task<ReleaseSearchResult> SearchAsync()
    {
        using var db = _world.Db.NewContext();
        return await Releases(db).SearchAsync(_world.SeriesId);
    }

    private async Task<bool> IsBlockedAsync(string guid)
    {
        using var db = _world.Db.NewContext();
        return (await Direct(db).OverviewAsync(_world.SeriesId, CancellationToken.None)).Single(r => r.Guid == guid).Blocked;
    }

    private async Task BlockAsync(string guid, bool blocked)
    {
        using var db = _world.Db.NewContext();
        Assert.True(await Direct(db).SetBlockedAsync(_world.SeriesId, guid, blocked, null, CancellationToken.None));
    }

    private QueueController QueueController(MakiDbContext db) => new(
        new TestLocalizer(), db, _world.Queue, _world.Batches(), null!, _world.Registry, Importer(db),
        new EventBroadcaster(new NoopHubContext(), _world.Db.ScopeFactory()), null!, NullLogger<QueueController>.Instance, paths: _world.Paths);

    private static string Code(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value).GetProperty("code").GetString()!;

    private string[] InSeriesFolder() =>
        [.. Directory.GetFiles(Path.Combine(_world.Library, "Kaguya")).Select(f => Path.GetFileName(f)).Order()];

    private void IndexerSetUp()
    {
        _world.Settings.Set(SettingKeys.ProwlarrUrl, "http://prowlarr.test");
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "key");
        _world.Db.SetConfig((SettingKeys.ProwlarrUrl, "http://prowlarr.test"), (SettingKeys.ProwlarrApiKey, "key"));
    }

    // ---- Search

    [Fact]
    public async Task Without_an_indexer_a_search_lists_what_the_linked_source_has()
    {
        var second = Volume(2, [4, 5, 6]);
        var first = Volume(1, [1, 2, 3]);

        var found = await SearchAsync();

        Assert.False(found.IndexerFailed);
        Assert.Equal([first, second], found.Releases.Select(r => r.Guid));
        Assert.All(found.Releases, r => Assert.Equal(("direct", "Archives", null), (r.Protocol, r.Indexer, r.Seeders)));
    }

    [Fact]
    public async Task A_failing_indexer_does_not_hide_the_linked_sources_releases()
    {
        IndexerSetUp();
        _indexer = new StubHttpClientFactory("down", HttpStatusCode.InternalServerError);
        await Assert.ThrowsAnyAsync<Exception>(SearchAsync);

        Volume(1, [1, 2, 3]);
        var found = await SearchAsync();

        Assert.True(found.IndexerFailed);
        Assert.Single(found.Releases);
    }

    [Fact]
    public async Task A_search_with_no_indexer_and_no_archive_source_says_what_to_set_up()
    {
        Edit(db => db.SourceMappings.Remove(db.SourceMappings.Single(m => m.Id == _mappingId)));

        var refused = await Assert.ThrowsAsync<ReleaseRefusedException>(SearchAsync);

        Assert.Equal(ReleaseRefusedException.IndexerNotConfigured, refused.Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_source_that_is_switched_off_offers_nothing_and_downloads_nothing(bool everywhere)
    {
        var release = await FindAsync(Volume(1, [1, 2, 3]));
        if (everywhere)
        {
            _world.Settings.Set(SettingKeys.SourcesDisabled, FakeArchiveSource.SourceName);
        }
        else
        {
            Edit(db => db.SourceMappings.Single(m => m.Id == _mappingId).Enabled = false);
        }

        using var db = _world.Db.NewContext();
        Assert.Empty(await Direct(db).ListAsync(_world.SeriesId, CancellationToken.None));
        Assert.Equal(ReleaseRefusedException.DirectUnavailable, await RefusedAsync(release));
    }

    // ---- Grab

    [Fact]
    public async Task A_grab_queues_the_archive_once()
    {
        var guid = Volume(1, [1, 2, 3]);

        var item = await GrabAsync(guid);

        Assert.Equal((AcquisitionProtocol.Direct, QueueStatus.Queued, (int?)_mappingId), (item.Protocol, item.Status, item.SourceMappingId));
        Assert.Equal(ReleaseRefusedException.AlreadyQueued, await RefusedAsync(await FindAsync(guid)));
        Assert.Equal(item.Id, await _world.Queue.ClaimNextAsync());
    }

    [Fact]
    public async Task An_archive_that_left_or_changed_since_it_was_chosen_is_refused()
    {
        var release = await FindAsync(Volume(1, [1, 2, 3]));
        Edit(db => db.SourceReleases.Single().SizeBytes = 2000);
        Assert.Equal(ReleaseRefusedException.DirectChanged, await RefusedAsync(release));

        Edit(db => db.SourceReleases.RemoveRange(db.SourceReleases));
        Assert.Equal(ReleaseRefusedException.DirectGone, await RefusedAsync(release));
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task An_archived_series_grabs_nothing()
    {
        var release = await FindAsync(Volume(1, [1, 2, 3]));
        Edit(db => db.Series.Single().ArchivedAt = DateTime.UtcNow);

        Assert.Equal(ReleaseRefusedException.SeriesArchived, await RefusedAsync(release));
    }

    [Fact]
    public async Task Of_two_rows_for_one_archive_only_the_newer_is_ever_tried_again()
    {
        var guid = Volume(1, [1, 2, 3]);
        var older = await GrabAsync(guid);
        Edit(db => db.DownloadQueue.Single().Status = QueueStatus.Failed);
        var newer = await GrabAsync(guid);

        Assert.Equal(0, await _world.Queue.RequeueEligibleFailuresAsync(5));
        using (var db = _world.Db.NewContext())
        {
            Assert.Equal(ReleaseRefusedException.AlreadyQueued, Code(await QueueController(db).Retry(older.Id, CancellationToken.None)));
        }

        Edit(db => db.DownloadQueue.Single(q => q.Id == newer.Id).Status = QueueStatus.Failed);
        Assert.Equal(1, await _world.Queue.RequeueEligibleFailuresAsync(5));
        Assert.Equal((QueueStatus.Failed, QueueStatus.Queued), (Row(older.Id).Status, Row(newer.Id).Status));
    }

    [Fact]
    public async Task Two_grabs_at_once_queue_the_archive_once()
    {
        var file = Path.Combine(Path.GetTempPath(), $"maki-grabs-{Guid.NewGuid():N}.db");
        using var separate = new DirectReleaseTests(new TestDb(file, connectionPerContext: true));
        var guid = separate.Volume(1, [1, 2, 3]);

        // Every one gets as far as the gate before any may pass it.
        await DirectReleaseService.QueueGate.WaitAsync();
        List<Task<string>> grabs;
        try
        {
            grabs = [.. Enumerable.Range(0, 6).Select(_ => KeyOfAsync())];
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }

        var tries = await Task.WhenAll(grabs);

        async Task<string> KeyOfAsync()
        {
            try
            {
                await separate.GrabAsync(guid);
                return "";
            }
            catch (ReleaseRefusedException ex)
            {
                return ex.Key;
            }
        }

        Assert.Single(separate.Rows());
        Assert.Equal(5, tries.Count(k => k == ReleaseRefusedException.AlreadyQueued));
    }

    [Fact]
    public async Task Grabbing_a_proposal_whose_file_was_replaced_says_so()
    {
        Chapters(3, withFiles: true);
        var release = await FindAsync(Volume(1, [1, 2, 3]));
        Edit(db =>
        {
            db.TorrentProposals.Add(new TorrentProposal
            {
                SeriesId = _world.SeriesId, ReleaseGuid = release.Guid, Title = release.Title,
                ReleaseInfoJson = JsonSerializer.Serialize(release, QualitySnapshot.Json)
            });
            db.SourceReleases.Single().SizeBytes = 2000;
        });

        using var db = _world.Db.NewContext();
        var controller = new UpgradesController(new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), db,
            new TestLocalizer(), NullLogger<UpgradesController>.Instance, _world.ScanGate, new VolumeSearchGate());
        var result = await controller.GrabProposal(db.TorrentProposals.Single().Id, Torrents(db), new TestCurrentUser(5), CancellationToken.None);

        Assert.Equal(ReleaseRefusedException.DirectChanged, Code(result));
    }

    // ---- Volume search

    private static TorrentCandidateView View(string title, bool direct, int useful, int score = 100, int seeders = 5, long size = 100,
        SpanOutcome outcome = SpanOutcome.AutoGrab)
    {
        var release = new ReleaseDto(title, title, size, "x", direct ? null : seeders, null, direct ? "direct" : "torrent", null, "magnet:?", null)
        {
            Direct = direct ? new DirectRelease(1, "archives", title, "en", size, null) : null
        };
        return new TorrentCandidateView(release, ReleaseTitleParser.Parse(title), true, QualityTier.Volume, score,
            new SpanVerdict(outcome, [], useful, 0, 0, 0, 0, []));
    }

    [Fact]
    public void At_the_same_score_the_sources_own_volumes_go_before_a_torrent_that_brings_no_more()
    {
        var v2 = View("Kaguya v02", direct: true, useful: 3);
        var v1 = View("Kaguya v01", direct: true, useful: 3);
        var same = View("Kaguya v01-02", direct: false, useful: 6);
        var better = View("Kaguya v09", direct: false, useful: 1, score: 200);
        var pack = View("Kaguya v01-20", direct: false, useful: 60);

        Assert.Equal([better, v1, v2, same], TorrentUpgradeRules.Rank([same, v2, better, v1]));
        Assert.Equal([pack, v1, v2, same], TorrentUpgradeRules.Rank([same, v2, pack, v1]));
    }

    [Fact]
    public void One_search_takes_several_volumes_within_the_size_limit_and_never_one_twice()
    {
        var views = new[]
        {
            View("Kaguya v01 (A)", direct: true, useful: 3), View("Kaguya v01 (B)", direct: true, useful: 3),
            View("Kaguya v02", direct: true, useful: 3), View("Kaguya v03", direct: true, useful: 3, size: 500),
            View("Kaguya v04", direct: true, useful: 3), View("Kaguya v05", direct: true, useful: 3)
        };

        var picks = TorrentUpgradeRules.AutoGrabPicks(views, [ReleaseTitleParser.Parse("Kaguya v04").Span], minSeeders: 1, maxBytes: 300);

        Assert.Equal(["Kaguya v01 (A)", "Kaguya v02", "Kaguya v05"], picks.Select(p => p.Release.Title));
        var torrent = View("Kaguya v06", direct: false, useful: 3);
        Assert.Equal([torrent], TorrentUpgradeRules.AutoGrabPicks([torrent, .. views], [], minSeeders: 1, maxBytes: 300));
    }

    [Fact]
    public async Task The_volume_search_grabs_better_volumes_with_no_indexer_and_no_client()
    {
        Chapters(6, withFiles: true);
        Volume(1, [1, 2, 3]);
        Volume(2, [4, 5, 6]);

        var result = await VolumeSearchAsync();

        Assert.True(result.Searched);
        Assert.Equal(["Kaguya v01 (Digital) (1r0n)", "Kaguya v02 (Digital) (1r0n)"], Rows().Select(r => r.Title));
        Assert.All(Rows(), r => Assert.Equal((AcquisitionProtocol.Direct, DownloadOrigin.Upgrade), (r.Protocol, r.Origin)));
        Assert.Empty(_client.AddedLinks);
    }

    [Fact]
    public async Task A_volume_already_on_the_queue_is_not_grabbed_again()
    {
        Chapters(3, withFiles: true);
        await GrabAsync(Volume(1, [1, 2, 3]));

        await VolumeSearchAsync();

        Assert.Single(Rows());
    }

    [Fact]
    public async Task A_volume_whose_numbers_contradict_the_series_is_only_proposed()
    {
        Chapters(6, withFiles: true);
        Volume(2, [1, 2, 3]);

        await VolumeSearchAsync();

        Assert.Empty(Rows());
        using var db = _world.Db.NewContext();
        var view = Assert.Single(await Torrents(db).EvaluateAsync(_world.SeriesId, (await SearchAsync()).Releases, CancellationToken.None));
        Assert.Contains(SpanVerdictReasons.ContentsAmbiguous, view.Verdict.Reasons);
        Assert.NotEqual(SpanOutcome.AutoGrab, view.Verdict.Outcome);
    }

    [Fact]
    public async Task A_volume_in_a_language_the_library_does_not_have_is_left_alone()
    {
        Chapters(3, withFiles: true);
        Volume(1, [1, 2, 3], language: "fr");

        await VolumeSearchAsync();

        Assert.Empty(Rows());
        using var db = _world.Db.NewContext();
        Assert.Empty(db.TorrentProposals);
    }

    [Fact]
    public async Task A_blocked_volume_is_passed_over_until_it_is_unblocked()
    {
        Chapters(3, withFiles: true);
        var guid = Volume(1, [1, 2, 3]);
        using (var db = _world.Db.NewContext())
        {
            Assert.True(await Direct(db).SetBlockedAsync(_world.SeriesId, guid, true, null, CancellationToken.None));
            Assert.False(await Direct(db).SetBlockedAsync(_world.SeriesId, guid + "x", true, null, CancellationToken.None));
            Assert.True(Assert.Single(await Direct(db).OverviewAsync(_world.SeriesId, CancellationToken.None)).Blocked);
        }

        await VolumeSearchAsync();
        Assert.Empty(Rows());

        using (var db = _world.Db.NewContext())
        {
            await Direct(db).SetBlockedAsync(_world.SeriesId, guid, false, null, CancellationToken.None);
        }

        await VolumeSearchAsync();
        Assert.Single(Rows());
    }

    [Fact]
    public async Task A_volume_turned_down_at_import_is_blocked_at_once_and_stays_unblocked()
    {
        Chapters(3, withFiles: true, onDisk: true);
        var guid = Volume(1, [1, 2, 3]);
        var item = await GrabAsync(guid);
        await ProcessAsync(item.Id);
        using (var db = _world.Db.NewContext())
        {
            Assert.IsType<NoContentResult>(await QueueController(db)
                .Import(item.Id, new ImportDecisionDto(ImportDecision.Reject), CancellationToken.None));
        }

        Assert.True(await IsBlockedAsync(guid));
        await VolumeSearchAsync();
        Assert.Single(Rows());

        await BlockAsync(guid, false);
        await VolumeSearchAsync();

        Assert.False(await IsBlockedAsync(guid));
        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public async Task A_block_is_for_the_file_the_site_had_then()
    {
        Chapters(3, withFiles: true);
        var guid = Volume(1, [1, 2, 3]);
        await BlockAsync(guid, true);

        Edit(db => db.SourceReleases.Single().UploadedAt = Uploaded.AddDays(1));
        Assert.False(await IsBlockedAsync(guid));
        await BlockAsync(guid, true);
        Assert.True(await IsBlockedAsync(guid));
        await VolumeSearchAsync();
        Assert.Empty(Rows());

        Edit(db => db.SourceReleases.Single().UploadedAt = Uploaded.AddDays(2));
        await VolumeSearchAsync();
        Assert.Single(Rows());
    }

    [Theory]
    [InlineData("en", 1)]
    [InlineData("fr", 0)]
    public async Task The_approval_sweep_checks_the_language_of_the_files_the_library_has_now(string language, int approved)
    {
        Chapters(3, withFiles: true);
        Edit(db => db.Chapters.ToList().ForEach(c => c.Language = language));
        _world.Settings.Set(SettingKeys.UpgradesAutoApprove, "true");
        var release = await FindAsync(Volume(1, [1, 2, 3]));
        Edit(db => db.TorrentProposals.Add(new TorrentProposal
        {
            SeriesId = _world.SeriesId, ReleaseGuid = release.Guid, Title = release.Title, SizeBytes = 1000,
            ReasonsJson = "[\"whole_series_pack\"]",
            ReleaseInfoJson = JsonSerializer.Serialize(release, QualitySnapshot.Json)
        }));

        using var db = _world.Db.NewContext();
        Assert.Equal(approved, await Torrents(db).AutoApprovePendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Volume_first_holds_only_the_chapters_the_queued_volumes_hold()
    {
        Chapters(9, withFiles: false);
        await GrabAsync(Volume(2, [4, 5, 6]), new TorrentUpgradeInfo { VolumeFirst = true }.Serialize());
        await GrabAsync(Volume(1, [1, 2, 3]), new TorrentUpgradeInfo { VolumeFirst = true }.Serialize());
        _world.Settings.Set(SettingKeys.DownloadsVolumeFirst, "true");

        using var db = _world.Db.NewContext();
        var hold = await new VolumeFirstGate(db, _world.Settings, new VolumeFirstSearches(TimeProvider.System), Torrents(db), TimeProvider.System)
            .CheckAsync(_world.SeriesId, CancellationToken.None);

        Assert.Equal(6m, hold.Through);
    }

    // ---- Download and import

    [Fact]
    public async Task A_volume_is_downloaded_and_backs_the_missing_chapters_it_holds()
    {
        Chapters(6, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.Completed, null), (Row(item.Id).Status, Row(item.Id).ErrorKey));
        Assert.False(File.Exists(Staged(item)));
        using var db = _world.Db.NewContext();
        var file = Assert.Single(db.ChapterFiles);
        Assert.Equal((Provenance, "Kaguya v01 (Digital) (1r0n)"), (file.SourceName, file.ReleaseName));
        Assert.True(File.Exists(Path.Combine(_world.Library, file.RelativePath)));
        Assert.Equal([1m, 2m, 3m], db.Chapters.Where(c => c.ChapterFileId == file.Id).Select(c => c.Number!.Value).ToList().Order());
        Assert.True(Assert.Single(await Direct(db).OverviewAsync(_world.SeriesId, CancellationToken.None)).Imported);
    }

    [Theory]
    [InlineData("Kaguya - c001-003x1 (v01) (cmp) (web) [Viz]", true, true)]
    [InlineData("Kaguya - c001-003x1 (v01) (cmp) (web) [Viz]", false, true)]
    [InlineData("Kaguya - c001-003 [Viz]", true, true)]
    [InlineData("Kaguya - c001-003 [Viz]", false, true)]
    [InlineData("Kaguya - c001-003 [Viz]", false, false)]
    [InlineData("Kaguya - c001-003 (v01) [Viz]", false, false)]
    public async Task An_archive_named_by_its_chapters_backs_all_of_them(string name, bool markers, bool listed)
    {
        // As a source without volume data lists them.
        for (var n = 1; listed && n <= 5; n++)
        {
            _world.Chapter(n, withFile: false, onDisk: false, pages: 2, width: 40);
        }

        var item = await GrabAsync(Volume(1, [1, 2, 3], inside: markers ? null : [], name: name));

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.Completed, null), (Row(item.Id).Status, Row(item.Id).ErrorKey));
        using var db = _world.Db.NewContext();
        var file = Assert.Single(db.ChapterFiles);
        Assert.Equal([1m, 2m, 3m], db.Chapters.Where(c => c.ChapterFileId == file.Id).Select(c => c.Number!.Value).ToList().Order());
        Assert.Equal(name.Contains("(v01)") ? "Kaguya Vol.1.cbz" : "Kaguya Ch.1-3.cbz", Path.GetFileName(file.RelativePath));
    }

    [Fact]
    public async Task A_series_with_no_chapters_gets_them_from_the_volume_in_its_language()
    {
        var item = await GrabAsync(Volume(1, [1, 2, 3], language: "fr"));

        await ProcessAsync(item.Id);

        using var db = _world.Db.NewContext();
        Assert.Equal([(1m, "fr"), (2m, "fr"), (3m, "fr")],
            db.Chapters.ToList().OrderBy(c => c.Number).Select(c => (c.Number!.Value, c.Language)));
        Assert.All(db.Chapters, c => Assert.NotNull(c.ChapterFileId));
    }

    [Fact]
    public async Task A_volume_in_another_language_leaves_the_files_of_the_first_alone()
    {
        Chapters(3, withFiles: true, onDisk: true);
        var item = await GrabAsync(Volume(1, [1, 2, 3], language: "fr"));

        await ProcessAsync(item.Id);

        Assert.Equal(QueueStatus.Completed, Row(item.Id).Status);
        using var db = _world.Db.NewContext();
        Assert.Equal(3, db.Chapters.Count(c => c.Language == "en" && c.ChapterFile!.SourceName == UpgradeWorld.Agg));
        Assert.Equal(3, db.Chapters.Count(c => c.Language == "fr" && c.ChapterFile!.SourceName == Provenance));
    }

    [Fact]
    public async Task A_share_that_goes_away_during_the_download_gets_the_release_once_it_is_back()
    {
        Chapters(3, withFiles: false);
        Edit(db => db.ChapterFiles.Add(new ChapterFile
        {
            SeriesId = _world.SeriesId, RelativePath = "Kaguya/extra.cbz", SourceName = "import", DateAdded = DateTime.UtcNow
        }));
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        var works = _source.OnDownload;
        var downloads = 0;
        var away = _world.Library + "-away";
        Directory.CreateDirectory(Path.Combine(_world.Library, "Kaguya"));
        _source.OnDownload = async (path, target, ct) =>
        {
            downloads++;
            await works(path, target, ct);
            Directory.Move(_world.Library, away);
            Directory.CreateDirectory(_world.Library);
        };

        await ProcessAsync(item.Id);

        var parked = Row(item.Id);
        Assert.Equal((QueueStatus.RateLimited, ChapterDownloadProcessor.RootFolderUnavailableKey, 0), (parked.Status, parked.ErrorKey, parked.RetryCount));
        Assert.NotNull(parked.NextAttempt);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_world.Library));

        Directory.Delete(_world.Library);
        Directory.Move(away, _world.Library);
        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.Completed, null), (Row(item.Id).Status, Row(item.Id).ErrorKey));
        Assert.Equal(1, downloads);
        Assert.Single(InSeriesFolder());
    }

    [Fact]
    public async Task A_volume_over_files_the_library_has_waits_for_a_decision_and_keeps_its_download()
    {
        Chapters(3, withFiles: true, onDisk: true);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.AwaitingImport, null), (Row(item.Id).Status, Row(item.Id).ErrorKey));
        Assert.True(File.Exists(Staged(item)));

        using var db = _world.Db.NewContext();
        var row = db.DownloadQueue.Single(q => q.Id == item.Id);
        var series = db.Series.Include(s => s.RootFolder).Single();
        var importer = Importer(db);
        var path = await importer.ResolveContentPathAsync(row, CancellationToken.None);
        Assert.Equal(Staged(item), path);
        var plan = await importer.PlanAsync(row, series, path, CancellationToken.None);
        Assert.Equal(3, plan.ReplacedFileCount);
    }

    [Fact]
    public async Task A_volume_holding_other_chapters_than_the_source_showed_waits_for_a_decision()
    {
        Chapters(6, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3], inside: [1, 2, 3, 4]));

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.AwaitingImport, "error.download.directContentsDiffer"), (Row(item.Id).Status, Row(item.Id).ErrorKey));
        Assert.True(File.Exists(Staged(item)));
        using var db = _world.Db.NewContext();
        Assert.Empty(db.ChapterFiles);
    }

    [Fact]
    public async Task A_file_replaced_on_the_site_while_it_downloads_waits_for_a_decision()
    {
        Chapters(3, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        var works = _source.OnDownload;
        _source.OnDownload = (path, target, ct) =>
        {
            Edit(db => db.SourceReleases.Single().UploadedAt = Uploaded.AddDays(1));
            return works(path, target, ct);
        };

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.AwaitingImport, "error.download.directContentsDiffer"), (Row(item.Id).Status, Row(item.Id).ErrorKey));
    }

    /// <summary>Volumes in one archive are built one after another, which a dropped request can interrupt.</summary>
    [Fact]
    public async Task A_pack_whose_import_is_cut_off_leaves_nothing_behind()
    {
        Chapters(6, withFiles: false);
        var pack = Path.Combine(_world.Root, "Kaguya v01-02.zip");
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            void Add(string name, int entries)
            {
                using var inner = new MemoryStream();
                using (var volume = new ZipArchive(inner, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (var i = 0; i < entries; i++)
                    {
                        using var page = volume.CreateEntry($"p{i:0000}.png").Open();
                        page.Write(TestQuality.Png(40, 60));
                    }
                }

                using var stream = zip.CreateEntry(name).Open();
                stream.Write(inner.ToArray());
            }

            Add("Kaguya v01.cbz", 2);
            // Long enough to build that the token is cancelled during it.
            Add("Kaguya v02.cbz", 4000);
        }

        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        async Task<TorrentImportOutcome> ImportAsync(CancellationToken ct)
        {
            using var db = _world.Db.NewContext();
            var row = db.DownloadQueue.Include(q => q.Series!).ThenInclude(s => s.RootFolder).Single(q => q.Id == item.Id);
            return await Importer(db).ImportAsync(row, row.Series!, pack, TorrentImportMode.SkipExisting, ct);
        }

        using var cut = new CancellationTokenSource();
        var first = Path.Combine(_world.Library, "Kaguya", "Kaguya v01.cbz");
        var watching = Task.Factory.StartNew(() =>
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(first), TimeSpan.FromSeconds(30)));
            cut.Cancel();
        }, TaskCreationOptions.LongRunning);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => ImportAsync(cut.Token)));
        await watching;
        Assert.Empty(InSeriesFolder());

        var outcome = await ImportAsync(CancellationToken.None);

        Assert.True(outcome.Applied, outcome.ErrorKey);
        Assert.Equal(2, InSeriesFolder().Length);
        Assert.DoesNotContain(InSeriesFolder(), f => f.Contains("(2)"));
    }

    [Fact]
    public async Task A_volume_gets_its_library_name_while_a_chapter_of_the_series_downloads()
    {
        Chapters(6, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        Edit(db => db.DownloadQueue.Add(new DownloadQueueItem
        {
            SeriesId = _world.SeriesId, ChapterId = db.Chapters.Single(c => c.Number == 5).Id, SourceMappingId = _world.AggMappingId,
            SourceChapterId = "a5", Status = QueueStatus.Downloading
        }));

        await ProcessAsync(item.Id);

        Assert.Equal(QueueStatus.Completed, Row(item.Id).Status);
        Assert.Equal(["Kaguya Vol.1.cbz"], InSeriesFolder());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_import_tried_again_leaves_one_copy(bool recorded)
    {
        Chapters(3, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        // Before the file's row is written, or right after it.
        Edit(db => db.Database.ExecuteSqlRaw(recorded
            ? "CREATE TRIGGER broken BEFORE UPDATE OF ChapterFileId ON Chapters BEGIN SELECT RAISE(ABORT, 'broken'); END"
            : "CREATE TRIGGER broken BEFORE INSERT ON ChapterFiles BEGIN SELECT RAISE(ABORT, 'broken'); END"));
        await ProcessAsync(item.Id);
        Assert.Equal(QueueStatus.Failed, Row(item.Id).Status);
        Assert.Equal(recorded ? 1 : 0, InSeriesFolder().Length);
        if (recorded)
        {
            // What a ComicInfo rewrite does to the size.
            await File.AppendAllTextAsync(Path.Combine(_world.Library, "Kaguya", InSeriesFolder()[0]), "rewritten");
        }

        Edit(db =>
        {
            db.Database.ExecuteSqlRaw("DROP TRIGGER broken");
            db.DownloadQueue.Single().Status = QueueStatus.Queued;
        });
        await ProcessAsync(item.Id);

        Assert.Equal(QueueStatus.Completed, Row(item.Id).Status);
        Assert.Equal(["Kaguya Vol.1.cbz"], InSeriesFolder());
        using var db = _world.Db.NewContext();
        Assert.Single(db.ChapterFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_file_of_the_same_name_in_the_series_folder_is_never_taken_for_the_download(bool sameSize)
    {
        Chapters(3, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        var folder = Directory.CreateDirectory(Path.Combine(_world.Library, "Kaguya")).FullName;
        var other = Path.Combine(folder, "Kaguya v01 (Digital) (1r0n).cbz");
        var theirs = "somebody else's";
        if (sameSize)
        {
            var probe = Path.Combine(_world.Root, "probe.cbz");
            Cbz(probe, _archives[item.SourceChapterId!]);
            theirs = theirs.PadRight((int)new FileInfo(probe).Length);
        }

        await File.WriteAllTextAsync(other, theirs);

        await ProcessAsync(item.Id);

        Assert.Equal(QueueStatus.Completed, Row(item.Id).Status);
        Assert.Equal(theirs, await File.ReadAllTextAsync(other));
        using var db = _world.Db.NewContext();
        Assert.Equal(3, db.Chapters.Count(c => c.ChapterFileId != null));
    }

    [Fact]
    public async Task Removing_the_row_stops_its_download()
    {
        Chapters(3, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        var stopped = false;
        _source.OnDownload = async (_, _, ct) =>
        {
            Edit(db => db.DownloadQueue.RemoveRange(db.DownloadQueue));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
            finally
            {
                stopped = ct.IsCancellationRequested;
            }
        };

        await ProcessAsync(item.Id);

        Assert.True(stopped);
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task A_failed_download_is_tried_again_and_a_finished_one_is_not_fetched_twice()
    {
        Chapters(3, withFiles: false);
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        var works = _source.OnDownload;
        _source.OnDownload = (_, _, _) => throw new IOException("reset");
        await ProcessAsync(item.Id);
        var failed = Row(item.Id);
        Assert.Equal((QueueStatus.Failed, 1), (failed.Status, failed.RetryCount));
        Assert.NotNull(failed.NextAttempt);

        Edit(db => db.DownloadQueue.Single().NextAttempt = DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(1, await _world.Queue.RequeueEligibleFailuresAsync(5));
        _source.OnDownload = works;
        Directory.CreateDirectory(Path.GetDirectoryName(Staged(item))!);
        Cbz(Staged(item), _archives[item.SourceChapterId!]);
        await ProcessAsync(item.Id);

        Assert.Equal(QueueStatus.Completed, Row(item.Id).Status);
        Assert.Single(_source.Downloaded);
    }

    [Fact]
    public async Task An_archive_that_left_the_source_fails_for_good()
    {
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        Edit(db => db.SourceReleases.RemoveRange(db.SourceReleases));

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.Failed, ReleaseRefusedException.DirectGone), (Row(item.Id).Status, Row(item.Id).ErrorKey));
        Assert.Equal(0, await _world.Queue.RequeueEligibleFailuresAsync(5));
        Assert.Empty(_source.Downloaded);
    }

    [Fact]
    public async Task A_source_that_throttles_waits_with_its_cooldown_and_costs_no_attempt()
    {
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        _source.OnDownload = (_, _, _) => throw new HttpRequestException("slow down", null, HttpStatusCode.TooManyRequests);

        await ProcessAsync(item.Id);

        Assert.Equal((QueueStatus.RateLimited, 0), (Row(item.Id).Status, Row(item.Id).RetryCount));
        Assert.True(_world.Queue.CooldownRemaining(FakeArchiveSource.SourceName) > TimeSpan.Zero);
    }

    [Fact]
    public async Task An_archive_with_no_comics_is_not_offered_again()
    {
        var guid = Volume(1, []);
        var item = await GrabAsync(guid);
        _source.OnDownload = (_, target, _) =>
        {
            Cbz(target, []);
            return Task.CompletedTask;
        };

        await ProcessAsync(item.Id);

        Assert.Equal(QueueStatus.Failed, Row(item.Id).Status);
        using var db = _world.Db.NewContext();
        Assert.True(Assert.Single(await Direct(db).OverviewAsync(_world.SeriesId, CancellationToken.None)).Blocked);
        Assert.False(File.Exists(Staged(item)));
    }

    // ---- Queue

    [Theory]
    [InlineData(QueueStatus.Downloading, QueueStatus.Queued)]
    [InlineData(QueueStatus.Importing, QueueStatus.AwaitingImport)]
    [InlineData(QueueStatus.AwaitingImport, QueueStatus.AwaitingImport)]
    public async Task A_restart_picks_a_volume_up_where_it_is_safe_to(QueueStatus before, QueueStatus after)
    {
        var item = await GrabAsync(Volume(1, [1, 2, 3]));
        Edit(db => db.DownloadQueue.Single().Status = before);

        var worker = new DownloadWorkerHostedService(_world.Queue, _world.Batches(), _world.Db.ScopeFactory(), NullLogger<DownloadWorkerHostedService>.Instance);
        await worker.RecoverAsync(CancellationToken.None);

        Assert.Equal(after, Row(item.Id).Status);
    }
}
