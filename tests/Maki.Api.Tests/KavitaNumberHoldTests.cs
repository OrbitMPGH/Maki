using System.IO.Compression;
using System.Net;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.ComicInfo;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Parsing;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Sources.Tapas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A renumbered series whose files still carry the old numbers exchanges no reads with Kavita, which takes its
/// numbers from those files, until they are rewritten and Kavita was asked to scan them.
/// </summary>
public sealed class KavitaNumberHoldTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-hold-" + Guid.NewGuid().ToString("N")[..8]);

    public KavitaNumberHoldTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class KavitaHttp : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Calls { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private readonly KavitaHttp _http = new();

    private KavitaScanService Scans() => new(
        new KavitaClient(_http),
        new FakeAppSettings().Set(SettingKeys.KavitaUrl, "http://kavita.test").Set(SettingKeys.KavitaApiKey, "key"),
        _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);

    /// <summary>Chapter 2 and an extra, both in files Tapas downloads wrote as chapters 3 and 2.</summary>
    private int Seed()
    {
        var id = _db.SeedSeries("Test");
        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == id);
        (series.RootFolder!.Path, series.FolderName) = (_root, "Test");
        foreach (var (number, name) in new (decimal?, string)[] { (2, "Test Ch.3.cbz"), (null, "Test Ch.2.cbz") })
        {
            using (var archive = ZipFile.Open(Path.Combine(_root, name), ZipArchiveMode.Create))
            {
                using var page = archive.CreateEntry("001.jpg").Open();
                page.WriteByte(1);
            }

            Write(name, series, new Chapter { Number = ReleaseNameParser.ParseFileName(name).Number });
            db.Chapters.Add(new Chapter
            {
                SeriesId = id, Number = number, IsOneShot = number is null, Title = "Notice", Language = "en",
                ChapterFile = new ChapterFile { SeriesId = id, RelativePath = name, SourceName = "tapas" }
            });
        }

        db.AppConfig.Add(KavitaNumberHold.For(id));
        db.SaveChanges();
        return id;
    }

    private void Write(string name, Series series, Chapter chapter) => ComicInfoUpdater.UpdateFile(
        Path.Combine(_root, name), series, ReleaseNameParser.ParseFileName(name), chapter,
        provenance: new ComicInfoProvenance("Tapas", null, 0));

    private async Task<bool> Holds(int id)
    {
        using var db = _db.NewContext();
        var holds = await KavitaNumberHold.HoldsAsync(db, id, default);
        Assert.Equal(holds, (await KavitaNumberHold.HeldAsync(db, default)).Contains(id));
        return holds;
    }

    private async Task Updated(int id, KavitaScanService scans)
    {
        using var db = _db.NewContext();
        await KavitaNumberHold.ComicInfoUpdatedAsync(db, scans, db.Series.Include(s => s.RootFolder).Single(s => s.Id == id), default);
    }

    [Fact]
    public async Task The_hold_ends_when_every_file_is_rewritten_and_kavita_has_had_time_to_scan()
    {
        var id = Seed();
        var scans = Scans();
        using var db = _db.NewContext();
        var series = db.Series.Single(s => s.Id == id);

        // One of two files, as when the other is hardlinked. A scan for another reason does not end it either.
        Write("Test Ch.3.cbz", series, db.Chapters.Single(c => c.Number == 2));
        await Updated(id, scans);
        Assert.Empty(scans.PendingScans);
        scans.QueueScan(_root, id);
        await scans.FlushAsync(default, DateTime.UtcNow.AddHours(-1));
        Assert.True(await Holds(id));

        Write("Test Ch.2.cbz", series, db.Chapters.Single(c => c.IsOneShot));
        await Updated(id, scans);
        Assert.Single(scans.PendingScans);
        Assert.True(await Holds(id));

        await scans.FlushAsync(default, DateTime.UtcNow);
        Assert.True(await Holds(id));

        // The same scan, asked for six minutes ago.
        db.AppConfig.RemoveRange(db.AppConfig);
        db.AppConfig.Add(KavitaNumberHold.For(id));
        db.SaveChanges();
        await Updated(id, scans);
        await scans.FlushAsync(default, DateTime.UtcNow - KavitaNumberHold.ScanTime - TimeSpan.FromMinutes(1));
        Assert.False(await Holds(id));
    }

    [Fact]
    public async Task A_scan_a_restart_forgot_is_asked_for_again()
    {
        var id = Seed();
        using var db = _db.NewContext();
        var series = db.Series.Single(s => s.Id == id);
        Write("Test Ch.3.cbz", series, db.Chapters.Single(c => c.Number == 2));
        Write("Test Ch.2.cbz", series, db.Chapters.Single(c => c.IsOneShot));
        var restarted = Scans();
        await restarted.QueueHeldAsync(default);
        Assert.Empty(restarted.PendingScans);

        var before = Scans();
        await Updated(id, before);
        await restarted.QueueHeldAsync(default);

        Assert.Equal(before.PendingScans, restarted.PendingScans);
    }

    /// <summary>Kavita still calls chapter 2 read, as the one that had the number before was.</summary>
    [Theory]
    [InlineData(2, false, 0, 0)]
    [InlineData(3, false, 1, 3)]
    [InlineData(2, true, 0, 0)]
    [InlineData(3, true, 1, 3)]
    public async Task A_chapter_unread_or_half_read_after_the_renumbering_counts_once_kavita_is_past_the_old_marks(
        int readTo, bool halfRead, int marked, int highest)
    {
        var user = _db.SeedUser();
        var id = Seed();
        Release();
        using (var db = _db.NewContext())
        {
            var now = DateTime.UtcNow;
            db.AppConfig.Add(KavitaNumberHold.OldReads(id, 2));
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = user, SeriesId = id, ChapterId = db.Chapters.Single(c => c.Number == 2).Id,
                UnreadAt = halfRead ? null : now, PageIndex = halfRead ? 9 : 0, PageCount = 20, StartedAt = now, UpdatedAt = now
            });
            db.SaveChanges();
        }

        var read = KavitaProgress.Compute([new(1, 1, 20, 20, [.. Enumerable.Range(1, readTo).Select(n => new KavitaProgress.KavitaChapterDto(n, n, 20, 20, false))])]);

        Assert.Equal(marked, await new ExternalReadSyncService(_db.ScopeFactory()).MarkAsync(user, id, read, default));
        using var after = _db.NewContext();
        Assert.Equal(highest, await KavitaNumberHold.HighestReadAsync(after, user, id, readTo, default));
    }

    /// <summary>Only the renumbering itself writes rows, so a chapter listed after it has none to hold.</summary>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public async Task A_chapter_without_any_progress_is_not_read_by_an_old_mark_either(int readTo, int marked)
    {
        var user = _db.SeedUser();
        var id = Seed();
        Release();
        using (var db = _db.NewContext())
        {
            db.AppConfig.Add(KavitaNumberHold.OldReads(id, 2));
            db.SaveChanges();
        }

        var read = KavitaProgress.Compute([new(1, 1, 20, 20, [.. Enumerable.Range(1, readTo).Select(n => new KavitaProgress.KavitaChapterDto(n, n, 20, 20, false))])]);

        Assert.Equal(marked, await new ExternalReadSyncService(_db.ScopeFactory()).MarkAsync(user, id, read, default));
        using var after = _db.NewContext();
        Assert.Equal(marked, after.ChapterProgress.IgnoreQueryFilters().Count(p => p.UserId == user && p.Completed));
    }

    [Fact]
    public async Task A_file_out_of_reach_keeps_the_hold()
    {
        var id = Seed();
        File.Delete(Path.Combine(_root, "Test Ch.2.cbz"));
        File.Delete(Path.Combine(_root, "Test Ch.3.cbz"));
        var scans = Scans();

        await Updated(id, scans);

        Assert.Empty(scans.PendingScans);
        Assert.True(await Holds(id));
    }

    [Fact]
    public async Task Update_ComicInfo_on_the_series_page_rewrites_the_files_and_asks_for_the_scan()
    {
        var id = Seed();
        var scans = Scans();
        var settings = new FakeAppSettings();
        var registry = new SourceRegistry([new TapasSource(_http)]);
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        using var db = _db.NewContext();
        var linker = new CbzLinkService(db, registry, Scans(), new StatsEventService(db), archives,
            new SourceAvailability(settings, registry), TestQuality.Create(registry), settings,
            NullLogger<CbzLinkService>.Instance);
        var controller = new SeriesController(new TestLocalizer(), db, null!, null!, linker, null!, null!, null!,
            null!, null!, settings, scans, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!);

        await controller.UpdateComicInfo(id, null, default);

        Assert.Single(scans.PendingScans);
        await scans.FlushAsync(default, DateTime.UtcNow - KavitaNumberHold.ScanTime - TimeSpan.FromMinutes(1));
        Assert.False(await Holds(id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_in_kavita_marks_nothing_while_the_series_is_held(bool held)
    {
        var id = Seed();
        if (!held) Release();
        var read = KavitaProgress.Compute([new(1, 1, 20, 20, [new(2, 2, 20, 20, false)])]);

        Assert.Equal(held ? 0 : 1, await new ExternalReadSyncService(_db.ScopeFactory()).MarkAsync(1, id, read, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_in_maki_is_not_sent_while_the_series_is_held(bool held)
    {
        var user = _db.SeedUser("admin", MakiPermission.Admin);
        var id = Seed();
        if (!held) Release();
        int chapter;
        using (var db = _db.NewContext())
        {
            db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.KavitaUrl, Value = "http://kavita.test" });
            db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.KavitaApiKey, Value = "key" });
            db.ReadingStates.Add(new ReadingState { UserId = user, SeriesId = id, KavitaSeriesId = 7, Title = "Test", UpdatedAt = DateTime.UtcNow });
            chapter = db.Chapters.Single(c => c.Number == 2).Id;
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = user, SeriesId = id, ChapterId = chapter, Completed = true,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        var scopes = _db.ScopeFactory();
        var settings = new SettingsService(scopes);
        var userSettings = new UserSettingsStoreService(scopes);
        await userSettings.SetAsync(user, SettingKeys.ReaderPushToKavita, "true");
        var pusher = new KavitaProgressPusher(scopes, settings, userSettings, new KavitaUserResolver(scopes, settings),
            new KavitaClient(_http), new VolumeBoundaryService(scopes), NullLogger<KavitaProgressPusher>.Instance);

        // The stub answers "{}" where Kavita sends a list, so an attempt that gets that far may fail.
        await Record.ExceptionAsync(() => pusher.PushAsync(user, id, [chapter], default));

        Assert.Equal(held, _http.Calls.Count == 0);
    }

    private void Release()
    {
        using var db = _db.NewContext();
        db.AppConfig.RemoveRange(db.AppConfig);
        db.SaveChanges();
    }
}
