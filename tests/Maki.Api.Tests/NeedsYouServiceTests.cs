using System.Text.Json;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Api.Services.NeedsYou;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What gets on the list of stuck things, who gets to see it, and that it goes once it is fixed.</summary>
public sealed class NeedsYouServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private const MakiPermission EveryOther = (MakiPermission)~(int)MakiPermission.Admin;

    private readonly TestDb _db = new();
    private readonly StoppedClock _clock = new(Now);
    private readonly FakeAppSettings _settings = new();
    private readonly DropFolderState _dropFolder = new();
    private readonly Dictionary<string, long> _free = [];
    private readonly List<FakeTracker> _trackers = [new("anilist"), new("kitsu") { UsesOAuth = false }];
    private readonly DownloadPauseService _pause;
    private readonly DownloadDiskHold _disk;
    private readonly int _admin;
    private int _chapter;

    public NeedsYouServiceTests()
    {
        _pause = new(_settings, _clock);
        _disk = new(_db.ScopeFactory(), _clock, NullLogger<DownloadDiskHold>.Instance, path => _free.GetValueOrDefault(path, long.MaxValue));
        _admin = _db.SeedUser("admin");
    }

    public void Dispose() => _db.Dispose();

    private NeedsYouService Service(ICurrentUser? user = null, params INeedsYouCollector[] extra)
    {
        user ??= new TestCurrentUser(_admin);
        var db = _db.NewContext(user.UserId, user.AllRootFolders);
        var sources = new SourceAvailability(_settings, new SourceRegistry([]));
        INeedsYouCollector[] collectors =
        [
            .. extra,
            new FailedDownloadsCollector(_settings), new ImportWaitingCollector(), new DownloadsPausedCollector(_pause),
            new DiskFullCollector(_disk), new TorrentErrorCollector(),
            new DropFolderPendingCollector(_dropFolder, _settings), new DropFolderOfflineCollector(_dropFolder, _settings),
            new SeriesRequestCollector(),
            new FolderOfflineCollector(), new DiskLowCollector(_disk), new ConnectionDownCollector(), new CheckFailedCollector(),
            new SeriesWithoutSourceCollector(sources), new SourceFailingCollector(sources), new FileProblemCollector(),
            new RepairReviewCollector(), new RepairFailedCollector(),
            new TrackerSignedOutCollector(), new TrackerWritesFailingCollector(), new TrackerEntryGoneCollector(),
            new TrackerNoMatchCollector(_settings), new KavitaDownCollector(),
        ];
        Assert.Equal(NeedsYouRegistration.Collectors, collectors.Skip(extra.Length).Select(c => c.GetType()));
        return new NeedsYouService(
            collectors, db, user, new UserSettingsService(db, user), _trackers, _clock, NullLogger<NeedsYouService>.Instance);
    }

    private async Task<List<NeedsYouEntry>> ListAsync(ICurrentUser? user = null) => [.. await Service(user).ListAsync()];

    private async Task<string[]> IdsAsync(ICurrentUser? user = null) => (await ListAsync(user)).Select(e => e.Id).ToArray();

    private void Seed(params object[] rows)
    {
        using var db = _db.NewContext();
        db.AddRange(rows);
        db.SaveChanges();
    }

    private void Change(Action<MakiDbContext> change)
    {
        using var db = _db.NewContext();
        change(db);
        db.SaveChanges();
    }

    private int RootOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.Series.Where(s => s.Id == seriesId).Select(s => s.RootFolderId).Single();
    }

    private int SeedSeries(string title, string? rating = "safe", string? path = null, params string[] sources)
    {
        var id = _db.SeedSeries(title, configure: s => s.ContentRating = rating, mappings:
            sources.Select((name, i) => new SourceMapping { SourceName = name, SourceSeriesId = "x", Priority = i + 1 }).ToArray());
        if (path is not null)
        {
            var root = RootOf(id);
            Change(db => db.RootFolders.Single(r => r.Id == root).Path = path);
        }

        return id;
    }

    /// <summary>A failed download of a new chapter that used up its automatic retries.</summary>
    private int SeedDownload(int seriesId, string? errorKey = DownloadFailureReason.SourceError, Action<DownloadQueueItem>? configure = null)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = ++_chapter, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var item = new DownloadQueueItem
        {
            SeriesId = seriesId, ChapterId = chapter.Id, Status = QueueStatus.Failed, ErrorKey = errorKey, RetryCount = 5,
            SourceMappingId = db.SourceMappings.Where(m => m.SeriesId == seriesId).Select(m => (int?)m.Id).FirstOrDefault(),
            QueuedAt = Now.AddDays(-1),
        };
        configure?.Invoke(item);
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private static HealthCheckRecord Check(string id, string category = "system", string status = "warning", object? args = null,
        string key = "health.check.any", DateTime? changedAt = null, string? url = null) => new()
    {
        Id = id, Category = category, Status = status, NotifiedStatus = status, MessageKey = key,
        ParamsJson = args is null ? null : JsonSerializer.Serialize(args), ChangedAt = changedAt ?? Now.AddDays(-2), CheckedAt = Now, Url = url,
    };

    private int SeedFile(int seriesId, Action<HealthFile>? configure = null, params string[] findings)
    {
        using var db = _db.NewContext();
        var file = new HealthFile { RootFolderId = RootOf(seriesId), SeriesId = seriesId, RelativePath = Guid.NewGuid().ToString(), Version = "v1", Size = 1 };
        configure?.Invoke(file);
        db.HealthFiles.Add(file);
        db.SaveChanges();
        db.HealthFindings.AddRange(findings.Select(kind =>
            new HealthFinding { FileId = file.Id, Version = "v1", Kind = kind, CreatedAt = Now.AddDays(-3) }));
        db.SaveChanges();
        return file.Id;
    }

    // ---- downloads ----

    [Fact]
    public async Task FailedDownloadsAreOneEntryPerReasonAndSource()
    {
        var berserk = SeedSeries("Berserk", sources: "alpha");
        var other = SeedSeries("Other", sources: "beta");
        for (var i = 0; i < 4; i++) SeedDownload(berserk);
        var single = SeedDownload(other, configure: q => q.ErrorMessage = "502 from the site");

        var entries = await ListAsync();

        var group = entries.Single(e => e.Id == "download-failed:error.download.sourceError:alpha");
        Assert.Equal(("download-failed", "activity", 4), (group.Kind, group.Area, group.Count));
        Assert.Null(group.Since);
        Assert.Equal(new NeedsYouExample(berserk, "Berserk", null), Assert.Single(group.Examples));
        Assert.Equal("queue.retryFailed", group.Actions[0].Code);
        Assert.Equal(DownloadFailureReason.SourceError, group.Actions[0].Args["reason"]);
        Assert.Equal("ManageDownloadQueue", group.Actions[0].Permission);
        var one = entries.Single(e => e.Id.EndsWith(":beta"));
        Assert.Equal(("queue.retry", (object?)single), (one.Actions[0].Code, one.Actions[0].Args["queueItemId"]));
        Assert.Equal("502 from the site", one.Detail);

        Change(db => db.DownloadQueue.Where(q => q.SeriesId == berserk).OrderBy(q => q.Id).First().Status = QueueStatus.Completed);
        Assert.Equal(3, (await ListAsync()).Single(e => e.Id == group.Id).Count);
    }

    [Fact]
    public async Task AFailureThatRetriesByItselfOrIsSettledIsLeftOut()
    {
        var series = SeedSeries("Berserk", sources: "alpha");
        SeedDownload(series, configure: q => { q.RetryCount = 1; q.NextAttempt = Now.AddHours(1); });
        SeedDownload(series, configure: q => q.HealthOperationId = 7);
        var again = SeedDownload(series);
        var gotFile = SeedDownload(series);
        Change(db =>
        {
            var chapterId = db.DownloadQueue.Single(q => q.Id == again).ChapterId;
            db.DownloadQueue.Add(new() { SeriesId = series, ChapterId = chapterId, Status = QueueStatus.Completed, QueuedAt = Now });
            var file = new ChapterFile { SeriesId = series, RelativePath = "a.cbz", DateAdded = Now };
            db.ChapterFiles.Add(file);
            db.DownloadQueue.Include(q => q.Chapter).Single(q => q.Id == gotFile).Chapter!.ChapterFile = file;
        });
        var archived = SeedSeries("Archived");
        Change(db => db.Series.Single(s => s.Id == archived).ArchivedAt = Now);
        SeedDownload(archived);

        Assert.Empty(await IdsAsync());

        // With the automatic retry off, nothing is on its way for the first one either.
        _settings.Set(SettingKeys.DownloadRetryEnabled, "false");
        Assert.Equal(["download-failed:error.download.sourceError:alpha"], await IdsAsync());
    }

    /// <summary>The code, or for a place its path with the series left out.</summary>
    private static string[] Offers(NeedsYouEntry entry) => entry.Actions
        .Select(a => a.Code != "open" ? a.Code : a.Args["path"] is string path && path.StartsWith("/series/") ? "/series" : (string)a.Args["path"]!)
        .ToArray();

    private const string Folders = "/settings?tab=library&s=root-folders";
    private const string Flare = "/settings?tab=downloads&s=flaresolverr";
    private const string Proxy = "/settings?tab=downloads&s=source-proxy";
    private const string Client = "/settings?tab=downloads&s=downloadclient";
    private const string Queue = "/activity#queue";
    private const string Repair = "/health?tab=repairs";
    private const string Retry = "queue.retryFailed";
    private const string Remove = "queue.removeFailed";

    /// <summary>Per reason: what an admin gets for one series and for several, then what someone gets who only runs the queue.</summary>
    [Theory]
    [InlineData("error.download.proxy", $"{Proxy} {Retry}", $"{Proxy} {Retry}", Retry)]
    [InlineData("error.download.disk", $"{Folders} {Retry}", $"{Folders} {Retry}", Retry)]
    [InlineData("error.download.rootFolderUnavailable", $"{Folders} {Retry}", $"{Folders} {Retry}", Retry)]
    [InlineData("error.download.sourceNeedsPurchase", $"/series {Retry}", $"{Remove} {Retry}", $"{Remove} {Retry}")]
    [InlineData("error.download.earlyAccess", $"{Retry} {Remove}", $"{Retry} {Remove}", $"{Retry} {Remove}")]
    [InlineData("error.download.network", $"{Retry} /series", Retry, Retry)]
    [InlineData("error.download.noMoreSources", $"/series {Remove}", $"{Retry} {Remove}", $"{Retry} {Remove}")]
    [InlineData("error.download.noEnabledMapping", $"/series {Remove}", $"{Retry} {Remove}", $"{Retry} {Remove}")]
    [InlineData("error.download.directContentsDiffer", $"/series {Remove}", $"{Queue} {Remove}", $"{Queue} {Remove}")]
    [InlineData("error.download.volumeContentsDiffer", $"/series {Remove}", $"{Queue} {Remove}", $"{Queue} {Remove}")]
    [InlineData("error.release.directGone", $"/series {Remove}", $"{Queue} {Remove}", $"{Queue} {Remove}")]
    [InlineData("error.download.chapterGone", Remove, Remove, Remove)]
    [InlineData("error.download.upgradeTargetGone", Remove, Remove, Remove)]
    [InlineData("error.download.repairNeedsReview", Repair, Repair, "")]
    [InlineData("error.download.upgradeMoveFailed", $"{Folders} {Retry}", $"{Folders} {Retry}", Retry)]
    [InlineData("error.download.fromANewerMaki", Queue, Queue, Queue)]
    [InlineData(null, Queue, Queue, Queue)]
    public async Task EachReasonOffersItsOwnSteps(string? reason, string oneSeries, string several, string severalToAMember)
    {
        var series = SeedSeries("Berserk", sources: "alpha");
        SeedDownload(series, reason);
        SeedDownload(series, reason);
        Assert.Equal(oneSeries.Split(' '), Offers(Assert.Single(await ListAsync())));

        SeedDownload(SeedSeries("Other", sources: "alpha"), reason);
        Assert.Equal(several.Split(' '), Offers(Assert.Single(await ListAsync())));

        var member = await ListAsync(QueueMember);
        Assert.Equal(severalToAMember, string.Join(' ', member.SelectMany(Offers)));
        Assert.Equal(severalToAMember.Length > 0 ? 1 : 0, (await Service(QueueMember).SummaryAsync()).Count);
    }

    private TestCurrentUser QueueMember => new(_admin, permissions: MakiPermission.ManageDownloadQueue);

    /// <summary>A bulk retry never takes a torrent, so none of its groups may offer one, whatever stopped it.</summary>
    [Theory]
    [InlineData("error.download.disk", $"{Folders} {Queue}", Queue)]
    [InlineData("error.download.torrentStalled", $"{Queue} {Remove}", $"{Queue} {Remove}")]
    [InlineData("error.download.torrentHeldElsewhere", Client, "")]
    [InlineData("error.download.network", Queue, Queue)]
    [InlineData("error.download.noMoreSources", $"{Queue} {Remove}", $"{Queue} {Remove}")]
    public async Task ATorrentIsNeverRetriedInBulk(string reason, string admin, string member)
    {
        SeedDownload(SeedSeries("Berserk"), reason, q => q.Protocol = AcquisitionProtocol.Torrent);
        Assert.DoesNotContain(Assert.Single(await ListAsync()).Actions, a => a.Code.StartsWith("queue.retry"));

        SeedDownload(SeedSeries("Other"), reason, q => q.Protocol = AcquisitionProtocol.Torrent);
        Assert.Equal(admin.Split(' '), Offers(Assert.Single(await ListAsync())));
        Assert.Equal(member, string.Join(' ', (await ListAsync(QueueMember)).SelectMany(Offers)));
    }

    [Fact]
    public async Task AFullDiskIsOneCauseForEverySourceButNotForTorrents()
    {
        var series = SeedSeries("Berserk", path: "/data/manga", sources: ["alpha", "beta"]);
        SeedDownload(series, DownloadFailureReason.Disk);
        SeedDownload(series, DownloadFailureReason.Disk, q => q.SourceMappingId++);
        SeedDownload(series, DownloadFailureReason.Disk, q => { q.Protocol = AcquisitionProtocol.Torrent; q.SourceMappingId = null; });

        var entries = await ListAsync();

        Assert.Equal(
            [("download-failed:error.download.disk:any", 2), ("download-failed:error.download.disk:torrent", 1)],
            entries.Select(e => (e.Id, e.Count)));
        Assert.Equal("/data/manga", entries[0].Facts["path"]);
        Assert.Null(entries[0].Actions[1].Args["source"]);
        Assert.Equal([Folders, Queue], Offers(entries[1]));
    }

    [Fact]
    public void EveryFailureKeyHasALineAndNoneOffersARetryThatIsSkipped()
    {
        var po = Path.Combine(LocalizationCatalogTests.LocalesDir, "en", "server.po");
        var keys = File.ReadLines(po)
            .Where(line => line.StartsWith("msgid \"error.download."))
            .Select(line => line["msgid \"".Length..^1])
            .ToList();
        Assert.True(keys.Count > 30, $"Only {keys.Count} failure keys were read from {po}");
        Assert.All(keys, k => Assert.True(DownloadFixes.ByReason.ContainsKey(k), k));

        foreach (var key in keys.Concat(DownloadQueueService.PermanentErrorKeys).Distinct())
        foreach (var flare in Enum.GetValues<FlareSolverrState>())
        {
            var fix = DownloadFixes.For(key, flare);
            Assert.InRange(fix.OneSeries.Length, 1, 2);
            Assert.InRange(fix.Several.Length, 1, 2);
            Assert.DoesNotContain(DownloadStep.OpenSeries, fix.Several);
            foreach (var steps in new[] { fix.OneSeries, fix.Several })
            {
                Assert.False(steps.Contains(DownloadStep.Retry) && DownloadQueueService.PermanentErrorKeys.Contains(key), key);
                Assert.False(steps.Contains(DownloadStep.Remove) && DownloadFixes.OneCauseForAllSources(key), key);
            }
        }
    }

    [Fact]
    public async Task ARemoveAlwaysNamesItsReasonAndItsSource()
    {
        foreach (var reason in DownloadFixes.ByReason.Keys)
        {
            var bare = SeedSeries(reason);
            SeedDownload(bare, reason);
            SeedDownload(bare, reason, q => q.Protocol = AcquisitionProtocol.Torrent);
        }

        var removes = (await ListAsync()).SelectMany(e => e.Actions).Where(a => a.Code == Remove).ToList();

        Assert.NotEmpty(removes);
        Assert.All(removes, a =>
        {
            Assert.False(string.IsNullOrEmpty(a.Args["reason"] as string));
            Assert.Contains(a.Args["source"], new object?[] { DownloadQueueService.TorrentSourceName, DownloadQueueService.UnknownSourceName });
        });
    }

    [Fact]
    public async Task AChallengeOffersFlareSolverrUntilItWorksAndThenARetry()
    {
        var series = SeedSeries("Berserk", sources: "alpha");
        for (var i = 0; i < 2; i++) SeedDownload(series, DownloadFailureReason.ChallengeNotSolved, q => q.ErrorMessage = "alpha.test");

        var entry = Assert.Single(await ListAsync());
        Assert.Equal([Flare, Remove], Offers(entry));
        Assert.Equal(("challengeWanted", "alpha.test"), (entry.Facts["cause"], entry.Detail));
        Assert.Equal([Remove], Offers(Assert.Single(await ListAsync(QueueMember))));

        _settings.Set(SettingKeys.FlareSolverrUrl, "http://flaresolverr:8191");
        Seed(Check("FlareSolverr", "connections", "error"));
        entry = (await ListAsync()).Single(e => e.Kind == "download-failed");
        Assert.Equal([Flare], Offers(entry));
        Assert.Equal("challengeDown", entry.Facts["cause"]);
        Assert.Empty(await ListAsync(QueueMember));

        Change(db => db.HealthChecks.Single().Status = "healthy");
        entry = (await ListAsync()).Single(e => e.Kind == "download-failed");
        Assert.Equal([Retry, Remove], Offers(entry));
        Assert.Equal("challengeRefused", entry.Facts["cause"]);
    }

    /// <summary>Someone who only runs the queue retries, and reads nothing about the settings behind it.</summary>
    [Fact]
    public async Task AMemberWithoutAdminGetsARetryAndNoLinkToSettings()
    {
        _settings.Set(SettingKeys.FlareSolverrUrl, "http://flaresolverr:8191");
        var series = SeedSeries("Berserk", sources: "alpha");
        SeedDownload(series, DownloadFailureReason.ChallengeNotSolved);
        SeedDownload(series, DownloadFailureReason.Proxy, q => q.ErrorMessage = "socks5://proxy.internal:1080 refused");
        SeedDownload(series, DownloadFailureReason.Disk, q => q.ErrorMessage = "Access to /data/manga/.maki is denied");

        var entries = await ListAsync(QueueMember);

        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal("queue.retry", e.Actions[0].Code));
        var json = JsonSerializer.Serialize(entries);
        Assert.DoesNotContain("/settings", json);
        Assert.DoesNotContain("proxy.internal", json);
        Assert.DoesNotContain("denied", json);
        Assert.Contains("proxy.internal", JsonSerializer.Serialize(await ListAsync()));
    }

    [Fact]
    public async Task WithoutTheQueuePermissionNothingAboutFailuresIsSaid()
    {
        SeedDownload(SeedSeries("Berserk", sources: "alpha"));
        SeedDownload(SeedSeries("Other", sources: "alpha"), DownloadFailureReason.Disk);
        var member = new TestCurrentUser(_admin, permissions: EveryOther & ~MakiPermission.ManageDownloadQueue);

        Assert.Empty(await ListAsync(member));
        Assert.Empty(await Service(member).ListAsync("activity"));
        Assert.Equal(new NeedsYouSummary(0, null), await Service(member).SummaryAsync());
    }

    [Theory]
    [InlineData("error.download.sourceNeedsPurchase")]
    [InlineData("error.download.network")]
    [InlineData("error.download.chapterGone")]
    [InlineData("error.download.torrentStalled")]
    [InlineData("error.download.disk")]
    public async Task ASeriesTheCallerCannotSeeIsInNoExampleAndNoCountForAnyAction(string reason)
    {
        var torrent = reason.Contains("torrent");
        var hidden = SeedSeries("Secret", sources: "alpha");
        var visible = SeedSeries("Visible", sources: "alpha");
        var member = _db.SeedUser("member", MakiPermission.ManageDownloadQueue, allRootFolders: false);
        Seed(new UserRootFolder { UserId = member, RootFolderId = RootOf(visible) });
        foreach (var series in new[] { hidden, hidden, visible })
        {
            SeedDownload(series, reason, q => q.Protocol = torrent ? AcquisitionProtocol.Torrent : AcquisitionProtocol.Scraper);
            SeedDownload(series, configure: q => { q.RetryCount = 1; q.NextAttempt = Now.AddHours(1); });
        }

        var entries = await Service(new TestCurrentUser(member, permissions: MakiPermission.ManageDownloadQueue,
            allRootFolders: false, rootFolderIds: new HashSet<int> { RootOf(visible) })).ListAsync("activity");

        Assert.Equal([1, 1], entries.Select(e => e.Count));
        Assert.All(entries, e => Assert.Equal(1, e.Facts["series"]));
        Assert.DoesNotContain("Secret", JsonSerializer.Serialize(entries));
        // One series is left, so what it offers is about that one alone.
        Assert.DoesNotContain(entries.SelectMany(e => e.Actions), a => a.Args.Values.Contains($"/series/{hidden}"));
    }

    [Fact]
    public async Task WhatMakiTriesAgainIsOnlyInTheActivityList()
    {
        var series = SeedSeries("Berserk", sources: "alpha");
        SeedDownload(series, configure: q => { q.RetryCount = 1; q.NextAttempt = Now.AddHours(2); });
        SeedDownload(series, DownloadFixes.RateLimitedKey, q => { q.Status = QueueStatus.RateLimited; q.NextAttempt = Now.AddMinutes(20); });
        SeedDownload(series, configure: q => { q.RetryCount = 1; q.NextAttempt = Now; q.HealthOperationId = 7; });
        var stuck = SeedDownload(series, DownloadFailureReason.NeedsPurchase, q => { q.RetryCount = 1; q.NextAttempt = Now.AddHours(1); });

        var entries = await Service().ListAsync("activity");

        Assert.Equal(["download-failed:error.download.sourceNeedsPurchase:alpha", "download-failed:waiting:alpha"], entries.Select(e => e.Id));
        Assert.Equal(("waiting", 2, (DateTime?)Now.AddMinutes(20)), (entries[1].Severity, entries[1].Count, entries[1].RetryAt));
        Assert.Empty(entries[1].Actions);
        Assert.Null(entries[0].RetryAt);

        Assert.Single(await ListAsync());
        var summary = await Service().SummaryAsync();
        Assert.Equal((1, entries[0].Id), (summary.Count, summary.Worst?.Id));

        Change(db => db.DownloadQueue.Remove(db.DownloadQueue.Single(q => q.Id == stuck)));
        Assert.Equal(new NeedsYouSummary(0, null), await Service().SummaryAsync());
    }

    [Fact]
    public async Task WhatWasJustFixedIsGoneOnTheNextCall()
    {
        var item = SeedDownload(SeedSeries("Berserk", sources: "alpha"));
        var service = Service();
        Assert.Equal(1, (await service.SummaryAsync()).Count);

        Change(db => db.DownloadQueue.Single(q => q.Id == item).Status = QueueStatus.Queued);

        Assert.Equal(0, (await service.SummaryAsync()).Count);
        Assert.Empty(await service.ListAsync());
    }

    [Fact]
    public async Task OnlyAPauseWithoutAnEndThatHoldsSomethingIsListed()
    {
        var series = SeedSeries("Berserk", sources: "alpha");
        await _pause.PauseAsync("alpha", null);
        Assert.Empty(await IdsAsync());

        SeedDownload(series, null, q => q.Status = QueueStatus.Queued);
        var entry = Assert.Single(await ListAsync());
        Assert.Equal(("downloads-paused:source:alpha", "queue.resume", 1), (entry.Id, entry.Actions[0].Code, entry.Count));

        await _pause.PauseAsync("alpha", Now.AddHours(1));
        Assert.Empty(await IdsAsync());

        await _pause.PauseSeriesAsync(series, null);
        await _pause.PauseAsync(null, null);
        Assert.Equal(["downloads-paused:all"], await IdsAsync());
        await _pause.ResumeAsync(null);
        Assert.Equal([$"downloads-paused:series:{series}"], await IdsAsync());
    }

    [Fact]
    public async Task AFullDiskIsOneEntryAndGoesWhenTheLimitIsLowered()
    {
        var series = SeedSeries("Berserk", path: "/data/manga");
        SeedDownload(series, null, q => q.Status = QueueStatus.Queued);
        SeedDownload(series, null, q => q.Status = QueueStatus.Queued);
        Seed(Check("disk:/data", "storage", "error", new { drive = "/data" }, "health.check.diskFree"),
            Check("disk:/", "storage", "warning", new { drive = "/" }, "health.check.diskFree"));
        _free["/data/manga"] = 3_000_000_000;
        await _disk.RefreshAsync();

        var entries = await ListAsync();
        Assert.Equal([$"disk-full:{RootOf(series)}", "disk-low:disk:/"], entries.Select(e => e.Id));
        Assert.Equal((2, "blocked"), (entries[0].Count, entries[0].Severity));
        Assert.Equal(3_000_000_000L, entries[0].Facts["freeBytes"]);

        Change(db => db.RootFolders.Single(r => r.Path == "/data/manga").MinFreeBytes = 1);
        Assert.DoesNotContain(await IdsAsync(), id => id.StartsWith("disk-full"));
    }

    [Fact]
    public async Task ParkedImportsAndBrokenTorrentsAreListed()
    {
        var series = SeedSeries("Berserk");
        var parked = SeedDownload(series, null, q => { q.Status = QueueStatus.AwaitingImport; q.Title = "Berserk v01"; });
        SeedDownload(series, CompletedDownloadJob.ClientErrorKey, q =>
        {
            q.Status = QueueStatus.Downloading; q.Protocol = AcquisitionProtocol.Torrent; q.ErrorMessage = "tracker said no";
        });

        var entries = await ListAsync();

        var import = entries.Single(e => e.Kind == "import-waiting");
        Assert.Equal(("queue.reviewImport", (object?)parked), (import.Actions[0].Code, import.Actions[0].Args["queueItemId"]));
        Assert.Equal(["import-waiting"], (await Service().ListAsync("import")).Select(e => e.Kind));
        Assert.Equal("tracker said no", entries.Single(e => e.Kind == "torrent-error").Detail);
    }

    // ---- health ----

    [Fact]
    public async Task AnOfflineFolderIsOneEntryWithWhatWaitsForIt()
    {
        var series = SeedSeries("Berserk", path: "/data/manga");
        var root = RootOf(series);
        for (var i = 0; i < 3; i++) SeedDownload(series, ChapterDownloadProcessor.RootFolderUnavailableKey, q => q.Status = QueueStatus.RateLimited);
        SeedFile(series, null, "missing");
        Seed(Check($"root:{root}", "storage", "error", new { path = "/data/manga" }, changedAt: Now.AddDays(-1)),
            Check($"legacy:root:{root}", "library", "error", new { path = "/data/manga" }, changedAt: Now.AddDays(-2)),
            Check($"staging:{root}", "storage", "unavailable"));

        var entry = Assert.Single(await ListAsync());
        Assert.Equal(($"folder-offline:{root}", "blocked", 3, (DateTime?)Now.AddDays(-2)), (entry.Id, entry.Severity, entry.Count, entry.Since));
        Assert.Equal("missing", entry.Facts["reason"]);
        Assert.Equal(["checks.refresh", "/settings?tab=library&s=root-folders"], Offers(entry));
        Assert.Equal([$"legacy:root:{root}", $"root:{root}"], ((IEnumerable<string>)entry.Facts["checkIds"]!).Order());
        Assert.Equal("Berserk", Assert.Single(entry.Examples).Title);

        // Hidden on the Health page is hidden here, and its files stay out of it.
        Change(db => { foreach (var check in db.HealthChecks) check.Acknowledged = true; });
        Assert.Empty(await IdsAsync());
    }

    [Fact]
    public async Task ChecksThatClearThemselvesOrBelongElsewhereAreLeftOut()
    {
        var firstMiss = Check("FlareSolverr", "connections", "error");
        firstMiss.NotifiedStatus = "healthy";
        Seed(firstMiss, Check("downloadclient", "connections", "error", url: "/settings?tab=downloads&s=downloadclient"),
            Check("Kavita", "connections", "error"), Check("SomeJob", "job", "error"), Check("downloads", "downloads"),
            Check("recycle-bin", "storage"), Check("cooldown:alpha", "downloads", "pending"), Check("backup", "system"),
            Check("legacy:mangaBakaDump:", "library"));

        var entries = await ListAsync();

        Assert.Equal(
            ["kavita-down", "check-failed:backup", "check-failed:legacy:mangaBakaDump:", "connection-down:downloadclient"],
            entries.Select(e => e.Id));
        // A check with no place of its own can only be looked at again.
        Assert.Equal("checks.refresh", entries[1].Actions[0].Code);
        Assert.Equal("catalogue.refresh", entries[2].Actions[0].Code);
        Assert.All(entries, e => Assert.Single((IEnumerable<string>)e.Facts["checkIds"]!));

        // Kavita is a health check too, and stays an entry of its own page.
        var kavita = (await Service().ListAsync("health")).Single(e => e.Kind == "kavita-down");
        Assert.Equal(["Kavita"], (IEnumerable<string>)kavita.Facts["checkIds"]!);
        Assert.Equal(["kavita-down"], (await Service().ListAsync("scrobble")).Select(e => e.Kind));
        Assert.Equal("scrobble", kavita.Area);
        Assert.Equal("/settings?tab=downloads&s=downloadclient", entries[3].Actions[0].Args["path"]);
    }

    [Fact]
    public async Task SeriesWithoutASourceAreCheckedAgainBeforeTheyAreCounted()
    {
        var stuck = SeedSeries("Stuck");
        var linked = SeedSeries("Linked since", sources: "alpha");
        Seed(Check($"legacy:series:{stuck}", "library"), Check($"legacy:series:{linked}", "library"));

        var entry = Assert.Single(await ListAsync());

        Assert.Equal(("series-no-source", 1, "sources.autoMatch"), (entry.Id, entry.Count, entry.Actions[0].Code));
        Assert.Equal([stuck], (IEnumerable<int>)entry.Actions[0].Args["seriesIds"]!);
        Assert.Equal([$"legacy:series:{stuck}"], (IEnumerable<string>)entry.Facts["checkIds"]!);
    }

    [Fact]
    public async Task ASourceCountsAsStuckAfterADay()
    {
        var series = SeedSeries("Berserk", sources: ["alpha", "beta"]);
        List<int> mappings = [];
        Change(db =>
        {
            foreach (var mapping in db.SourceMappings) { mapping.LastError = "403"; mappings.Add(mapping.Id); }
        });
        Seed(Check($"legacy:mapping:{mappings[0]}", "library", changedAt: Now.AddDays(-2)),
            Check($"legacy:mapping:{mappings[1]}", "library", changedAt: Now.AddHours(-2)));

        var entry = Assert.Single(await ListAsync());
        Assert.Equal(("source-failing:alpha", "403", "checks.refreshSource"), (entry.Id, entry.Detail, entry.Actions[0].Code));
        Assert.Equal([$"legacy:mapping:{mappings[0]}"], (IEnumerable<string>)entry.Facts["checkIds"]!);

        Change(db => { foreach (var mapping in db.SourceMappings) mapping.LastError = null; });
        Assert.Empty(await IdsAsync());
        Assert.NotEqual(0, series);
    }

    [Fact]
    public async Task FileProblemsAreOneEntryPerKindOfFilesStillTheSame()
    {
        var series = SeedSeries("Berserk");
        SeedFile(series, null, "corrupt");
        SeedFile(series, null, "corrupt", "duplicate");
        SeedFile(series, f => f.Version = "changed since", "noPages");
        SeedFile(series, f => f.Removed = true, "noPages");
        SeedFile(series, f => f.Size = -1, "missing", "sizeMismatch");

        var entries = await ListAsync();

        Assert.Equal([("file-problem:corrupt", 2), ("file-problem:missing", 1)], entries.Select(e => (e.Id, e.Count)));
        Assert.All(entries, e => Assert.Equal("Berserk", Assert.Single(e.Examples).Title));
        // The list opens on the files the row counted.
        Assert.Equal(["/health?tab=files&kind=corrupt", "/health?tab=files&kind=missing"], entries.Select(e => e.Actions[0].Args["path"]));
    }

    [Fact]
    public async Task RepairsWaitForAReviewOrAnotherTry()
    {
        var file = SeedFile(SeedSeries("Berserk"));
        HealthOperation Op(string kind, string status, string? error = null, string version = "v1", DateTime? dismissed = null) => new()
        {
            Kind = kind, Status = status, FileId = file, Version = version, ErrorKey = error, DismissedAt = dismissed, CreatedAt = Now.AddDays(-1),
        };
        var failed = Op("repair", "failed", "health.operation.error.downloadFailed");
        Seed(Op("repair", "review"), Op("delete", "review"), failed, Op("repair", "failed", "x", version: "older"),
            Op("repair", "failed", "x", dismissed: Now), Op("repair", "downloading"));

        var entries = await ListAsync();

        Assert.Equal(["repair-failed:repair:health.operation.error.downloadFailed", "repair-review"], entries.Select(e => e.Id));
        Assert.Equal((object?)failed.Id, entries[0].Actions[0].Args["operationId"]);
        Assert.Equal(1, entries[1].Count);
    }

    // ---- requests and imports ----

    [Fact]
    public async Task RequestsAreOneEntryWithTheOldestFirst()
    {
        var reader = _db.SeedUser("reader", MakiPermission.None);
        SeriesRequest Request(string title, SeriesRequestStatus status, int daysAgo, DateTime? claimed = null) => new()
        {
            UserId = reader, Title = title, Status = status, Created = Now.AddDays(-daysAgo), ApprovalClaimedAtUtc = claimed,
        };
        Seed(Request("Newer", SeriesRequestStatus.Pending, 1), Request("Oldest", SeriesRequestStatus.Pending, 9),
            Request("Cut short", SeriesRequestStatus.Processing, 5, Now.AddHours(-2)),
            Request("Being approved", SeriesRequestStatus.Processing, 5, Now), Request("Done", SeriesRequestStatus.Approved, 20));
        var later = Request("Kept for later", SeriesRequestStatus.Pending, 30);
        later.ReturnsAt = Now.AddDays(1);
        Seed(later);

        var entry = Assert.Single(await ListAsync());

        Assert.Equal(("series-request", 3, (DateTime?)Now.AddDays(-9)), (entry.Id, entry.Count, entry.Since));
        Assert.Equal(["Oldest", "Cut short", "Newer"], entry.Examples.Select(e => e.Title));
        Assert.Empty(await IdsAsync(new TestCurrentUser(reader, permissions: EveryOther)));
    }

    [Fact]
    public async Task TheDropFolderListsWhatItCouldNotPlace()
    {
        _settings.Set(SettingKeys.ImportDropFolderEnabled, "true").Set(SettingKeys.ImportDropFolderPath, "/drop");
        _dropFolder.LastPath = "/drop";
        DropFolderPending Pending(string name, string reason) => new(name, $"/drop/{name}", reason, [], null, Now.AddHours(-1));
        _dropFolder.Pending =
        [
            Pending("a.cbz", DropFolderPendingReason.Unmatched), Pending("b.cbz", DropFolderPendingReason.Unmatched),
            Pending("c.cbz", DropFolderPendingReason.Ambiguous), Pending("d.cbz", DropFolderPendingReason.NothingNew),
        ];

        var entries = await ListAsync();
        Assert.Equal([("drop-folder-pending:ambiguous", 1), ("drop-folder-pending:unmatched", 2)], entries.Select(e => (e.Id, e.Count)));

        // A poll that was already running puts its list back, and the import still counts.
        var before = _dropFolder.Pending;
        _dropFolder.ImportedByHand["/drop/c.cbz"] = Now;
        _dropFolder.Pending = before.ToList();
        Assert.Equal(["drop-folder-pending:unmatched"], await IdsAsync());

        _dropFolder.LastError = "Access denied";
        Assert.Equal("Access denied", (await ListAsync())[0].Detail);
        _settings.Set(SettingKeys.ImportDropFolderEnabled, "false");
        Assert.Empty(await IdsAsync());
    }

    // ---- trackers ----

    [Fact]
    public async Task ASignedOutTrackerIsOneEntryForItsOwnerOnly()
    {
        var alice = _db.SeedUser("alice", MakiPermission.UseTrackers);
        var bob = _db.SeedUser("bob", MakiPermission.UseTrackers);
        var series = SeedSeries("Berserk");
        Seed(new ScrobbleToken { UserId = alice, Service = "anilist", AccessToken = "a", RefreshToken = "r", ExpiresAt = Now.AddDays(-1) },
            new ScrobbleToken { UserId = bob, Service = "anilist", AccessToken = "b", ExpiresAt = Now.AddDays(1) },
            new SeriesScrobbleState { UserId = alice, SeriesId = series, Service = "anilist", Error = "401" });
        var asAlice = new TestCurrentUser(alice, permissions: MakiPermission.UseTrackers);

        var entry = Assert.Single(await ListAsync(asAlice));
        Assert.Equal(("tracker-signed-out:anilist", "tracker.connect"), (entry.Id, entry.Actions[0].Code));
        Assert.Empty(await IdsAsync(new TestCurrentUser(bob, permissions: MakiPermission.UseTrackers)));
        Assert.Empty(await IdsAsync());

        _db.SetUserConfig(alice, (SettingKeys.ScrobbleReadingKey("anilist"), "false"), (SettingKeys.ScrobbleRatingsKey("anilist"), "false"));
        Assert.Empty(await IdsAsync(asAlice));

        // What a refused refresh leaves: the row without its tokens. Disconnecting takes the row, and the entry with it.
        var asBob = new TestCurrentUser(bob, permissions: MakiPermission.UseTrackers);
        Change(db => db.ScrobbleTokens.Single(t => t.UserId == bob).AccessToken = "");
        Assert.Equal(["tracker-signed-out:anilist"], await IdsAsync(asBob));
        Change(db => db.ScrobbleTokens.Remove(db.ScrobbleTokens.Single(t => t.UserId == bob)));
        Assert.Empty(await IdsAsync(asBob));

        _trackers[1].Refused.Add(bob);
        Assert.Equal(["tracker-signed-out:kitsu"], await IdsAsync(new TestCurrentUser(bob, permissions: MakiPermission.UseTrackers)));
    }

    [Fact]
    public async Task TrackerProblemsNameWhatFailedAndSkipWhatRunsAgain()
    {
        _settings.Set(SettingKeys.KavitaUrl, "http://kavita");
        var berserk = SeedSeries("Berserk");
        var gone = SeedSeries("Gone");
        var waiting = SeedSeries("Waiting");
        Seed(new SeriesScrobbleState { UserId = _admin, SeriesId = berserk, Service = "anilist", Error = "500 from AniList", SyncedAt = Now },
            new SeriesScrobbleState { UserId = _admin, SeriesId = gone, Service = "anilist", Error = "remote-gone:42", SyncedAt = Now },
            new SeriesScrobbleState { UserId = _admin, SeriesId = waiting, Service = "anilist", Error = ScrobbleService.BackedOffErrorKey },
            new ScrobbleSyncState { UserId = _admin, KavitaSeriesId = 3, Service = "anilist", Title = "In Kavita", Error = "500", SyncedAt = Now.AddDays(-1) },
            new ScrobbleUnmatched { UserId = _admin, KavitaSeriesId = 4, Service = "kitsu", Title = "Unknown one", Reason = "no confident match" },
            new ScrobbleUnmatched { UserId = _admin, KavitaSeriesId = 5, Service = "kitsu", Title = "Tried again", Reason = "search failed: 503" });

        var entries = (await ListAsync()).ToDictionary(e => e.Id);

        Assert.Equal(3, entries.Count);
        var writes = entries["tracker-writes-failing:anilist"];
        Assert.Equal((2, "500 from AniList"), (writes.Count, writes.Detail));
        Assert.Equal([new(berserk, "Berserk", null), new(null, "In Kavita", null)], writes.Examples);
        Assert.Equal($"/series/{gone}", entries["tracker-entry-gone:anilist"].Actions[0].Args["path"]);
        Assert.Equal("Unknown one", Assert.Single(entries["tracker-no-match:kitsu"].Examples).Title);

        // Set to incognito since: nothing is sent for them any more, so nothing would ever clear these.
        Change(db =>
        {
            db.Series.Single(s => s.Id == berserk).Incognito = IncognitoMode.ScrobbleOnly;
            db.Series.Single(s => s.Id == gone).Incognito = IncognitoMode.Full;
        });
        entries = (await ListAsync()).ToDictionary(e => e.Id);
        Assert.Equal(1, entries["tracker-writes-failing:anilist"].Count);
        Assert.DoesNotContain("tracker-entry-gone:anilist", entries.Keys);

        Seed(new ReadingState { UserId = _admin, KavitaSeriesId = 3, SeriesId = berserk, Title = "In Kavita" });
        Assert.DoesNotContain("tracker-writes-failing:anilist", await IdsAsync());
        Change(db => db.Series.Single(s => s.Id == berserk).Incognito = IncognitoMode.Off);
        Assert.Contains("tracker-writes-failing:anilist", await IdsAsync());

        _trackers[0].BackOffUntil = Now.AddHours(1);
        Assert.DoesNotContain("tracker-writes-failing:anilist", await IdsAsync());
    }

    // ---- who sees what ----

    /// <summary>One stuck thing of every kind, all about <paramref name="title"/>.</summary>
    private async Task<int> SeedEveryKindAsync(string title, int owner)
    {
        var series = SeedSeries(title, path: "/data/manga", sources: "alpha");
        var bare = SeedSeries($"{title} bare");
        var offline = SeedSeries($"{title} offline", path: "/gone");
        SeedDownload(series);
        SeedDownload(series, null, q => q.Status = QueueStatus.AwaitingImport);
        SeedDownload(series, null, q => q.Status = QueueStatus.Queued);
        SeedDownload(series, CompletedDownloadJob.ClientErrorKey, q => { q.Status = QueueStatus.Downloading; q.Protocol = AcquisitionProtocol.Torrent; });
        await _pause.PauseAsync(null, null);
        _free["/data/manga"] = 1;
        await _disk.RefreshAsync();
        _settings.Set(SettingKeys.ImportDropFolderEnabled, "true").Set(SettingKeys.ImportDropFolderPath, "/drop").Set(SettingKeys.KavitaUrl, "http://kavita");
        _dropFolder.LastPath = "/drop";
        _dropFolder.LastError = "Access denied";
        _dropFolder.Pending = [new($"{title}.cbz", "/drop/x.cbz", DropFolderPendingReason.Unmatched, [], null, Now)];
        var file = SeedFile(series, null, "corrupt");
        Change(db => db.SourceMappings.Single(m => m.SeriesId == series).LastError = "403");
        Seed(new SeriesRequest { UserId = owner, Title = title, Created = Now },
            Check("legacy:source:alpha", "library"), Check($"legacy:series:{bare}", "library"),
            Check($"root:{RootOf(offline)}", "storage", "error", new { path = "/gone" }),
            Check("disk:/other", "storage", key: "health.check.diskFree"), Check("indexer", "connections", "error"),
            Check("Kavita", "connections", "error"), Check("backup"),
            new HealthOperation { Status = "review", FileId = file, Version = "v1" },
            new HealthOperation { Status = "failed", FileId = file, Version = "v1" },
            new SeriesScrobbleState { UserId = owner, SeriesId = series, Service = "anilist", Error = "500" },
            new SeriesScrobbleState { UserId = owner, SeriesId = bare, Service = "anilist", Error = "remote-gone:1" },
            new ScrobbleUnmatched { UserId = owner, KavitaSeriesId = 1, Service = "anilist", Title = "Own Kavita title", Reason = "none" });
        _trackers[1].Refused.Add(owner);
        return series;
    }

    [Fact]
    public async Task EveryEntryTakesAPermissionTheCallerHolds()
    {
        await SeedEveryKindAsync("Berserk", _admin);
        var all = await ListAsync();
        Assert.Equal(
            Service().Kinds.Order(StringComparer.Ordinal), all.Select(e => e.Kind).Distinct().Order(StringComparer.Ordinal));

        foreach (var permission in Enum.GetValues<MakiPermission>().Where(p => p is not (MakiPermission.None or MakiPermission.Admin)))
        {
            var user = new TestCurrentUser(_admin, permissions: permission);
            var entries = await ListAsync(user);
            Assert.Equal(all.Where(e => e.Actions.Any(a => a.Permission == permission.ToString())).Select(e => e.Id), entries.Select(e => e.Id));
            Assert.Equal(entries.Count, (await Service(user).SummaryAsync()).Count);
        }

        var nobody = new TestCurrentUser(_admin, permissions: MakiPermission.None);
        Assert.Empty(await IdsAsync(nobody));
        Assert.Equal(new NeedsYouSummary(0, null), await Service(nobody).SummaryAsync());
    }

    [Fact]
    public async Task AHiddenSeriesIsNeitherNamedNorCounted()
    {
        var member = _db.SeedUser("member", EveryOther, allRootFolders: false);
        var hidden = await SeedEveryKindAsync("Secret", member);
        var visible = SeedSeries("Visible", sources: "alpha");
        SeedDownload(visible);
        SeedDownload(visible, null, q => q.Status = QueueStatus.Queued);
        await _pause.PauseAsync(null, Now.AddHours(1));
        await _pause.PauseSeriesAsync(hidden, null);
        await _pause.PauseAsync("alpha", null);
        Seed(Check($"legacy:series:{visible}", "library"));
        Seed(new UserRootFolder { UserId = member, RootFolderId = RootOf(visible) });
        var user = new TestCurrentUser(member, permissions: EveryOther, allRootFolders: false,
            rootFolderIds: new HashSet<int> { RootOf(visible) });

        // The admin sees both, so there is something to hide.
        Assert.Equal(2, (await ListAsync()).Single(e => e.Kind == "download-failed").Count);

        var entries = await ListAsync(user);

        var json = JsonSerializer.Serialize(entries);
        Assert.DoesNotContain("Secret", json);
        Assert.Equal(
            [("download-failed:error.download.sourceError:alpha", 1), ("downloads-paused:source:alpha", 1), ("tracker-no-match:anilist", 1), ("tracker-signed-out:kitsu", 1)],
            entries.Select(e => (e.Id, e.Count)).OrderBy(e => e.Id, StringComparer.Ordinal));
        Assert.Equal(4, (await Service(user).SummaryAsync()).Count);
    }

    /// <summary>The library and the queue list every series whatever the limit is, and the buttons act on all of them.</summary>
    [Fact]
    public async Task AContentRatingLimitChangesNoCount()
    {
        SeedDownload(SeedSeries("Unrated", rating: null));
        SeedDownload(SeedSeries("Rated", rating: "pornographic"));

        var entry = Assert.Single(await ListAsync(
            new TestCurrentUser(_admin, permissions: MakiPermission.ManageDownloadQueue, maxContentRating: "safe")));

        Assert.Equal(2, entry.Count);
    }

    // ---- the list itself ----

    [Fact]
    public async Task BlockedComesFirstThenTheOldest()
    {
        Seed(Check("new-error", status: "error", changedAt: Now), Check("old-warning", changedAt: Now.AddDays(-9)),
            Check("older-error", status: "error", changedAt: Now.AddDays(-1)), Check("new-warning", changedAt: Now));
        SeedDownload(SeedSeries("Berserk"));

        var entries = await ListAsync();

        Assert.Equal(
            ["check-failed:older-error", "check-failed:new-error", "check-failed:old-warning", "check-failed:new-warning", "download-failed:error.download.sourceError:?"],
            entries.Select(e => e.Id));
        var summary = await Service().SummaryAsync();
        Assert.Equal((5, entries[0].Id), (summary.Count, summary.Worst?.Id));
        Assert.Equal((4, true), (summary.Health, summary.HealthBlocked));
        Assert.Equal(["download-failed"], (await Service().ListAsync("activity")).Select(e => e.Kind));
        Assert.Empty(await Service().ListAsync("nowhere"));
    }

    [Fact]
    public async Task ACollectorThatThrowsIsLeftOut()
    {
        Seed(Check("backup"));

        var entries = await Service(null, new BrokenCollector()).ListAsync();

        Assert.Equal(["check-failed:backup"], entries.Select(e => e.Id));
    }

    [Fact]
    public async Task ExamplesStopAtThree()
    {
        for (var i = 0; i < 5; i++) SeedDownload(SeedSeries($"Series {i}", sources: "alpha"));

        var entry = Assert.Single(await ListAsync());

        Assert.Equal((5, 3), (entry.Count, entry.Examples.Count));
    }

    private sealed class BrokenCollector : INeedsYouCollector
    {
        public string Kind => "broken";
        public string Area => NeedsYouArea.Health;
        public MakiPermission Permission => MakiPermission.Admin;

        public Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct) =>
            throw new InvalidOperationException("broken");
    }

    private sealed class FakeTracker(string name) : IScrobbleTracker
    {
        public HashSet<int> Refused { get; } = [];
        public string Name => name;
        public string Label => name;
        public bool UsesOAuth { get; init; } = true;
        public bool RenewsSignIn => false;
        public DateTimeOffset? BackOffUntil { get; set; }
        public bool SignInRefused(int userId) => Refused.Contains(userId);
        public string EntryUrl(string remoteId) => remoteId;
        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);

        // Anything that could reach the site must not be asked from here.
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) =>
            throw new NotSupportedException();
        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
