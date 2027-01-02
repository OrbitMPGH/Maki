using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Undo of a bulk "Mark read" for a reader who sends progress to Kavita. What Kavita was told comes back with
/// the next sync, so nothing may reach it that Undo has taken back.
/// </summary>
public sealed class KavitaPushAfterUndoTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeKavita _kavita = new();

    public void Dispose() => _db.Dispose();

    /// <summary>A series with chapters 1 to 4, numbered 101 to 104 there, that keeps what it is told.</summary>
    private sealed class FakeKavita : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentDictionary<int, bool> Read { get; } = [];

        public List<KavitaProgress.KavitaVolumeDto> Volumes() =>
        [
            new(-100000, -100000, 40, Read.Count * 10,
                [.. Enumerable.Range(1, 4).Select(n =>
                    new KavitaProgress.KavitaChapterDto(n, n, 10, Read.ContainsKey(100 + n) ? 10 : 0, false, 100 + n))], 1),
        ];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("Series/volumes"))
            {
                return Json(JsonSerializer.Serialize(Volumes()));
            }

            if (path.EndsWith("Reader/mark-multiple-read") || path.EndsWith("Reader/progress"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var ids = body.RootElement.TryGetProperty("chapterIds", out var many)
                    ? many.EnumerateArray().Select(e => e.GetInt32())
                    : [body.RootElement.GetProperty("chapterId").GetInt32()];
                foreach (var id in ids)
                {
                    Read[id] = true;
                }

                return Json("{}");
            }

            return Json("""{"token":"jwt","libraryId":1}""");
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Pusher(IServiceScopeFactory scopes, SettingsService settings, IHttpClientFactory http)
        : KavitaProgressPusher(scopes, settings, new UserSettingsStoreService(scopes), new KavitaUserResolver(scopes, settings),
            new KavitaClient(http), new VolumeBoundaryService(scopes), NullLogger<KavitaProgressPusher>.Instance)
    {
        private int _pushes;
        public TaskCompletionSource UndoGone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set once the reader is done with the database: the fixture's one connection takes no two at a time.</summary>
        public TaskCompletionSource ReaderDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SemaphoreSlim Pushed { get; } = new(0);
        public int Pushes => Volatile.Read(ref _pushes);

        internal override Task UndoWindowAsync() => UndoGone.Task;

        internal override async Task PushAsync(int userId, int seriesId, IReadOnlyCollection<int> chapterIds, CancellationToken ct)
        {
            Interlocked.Increment(ref _pushes);
            await ReaderDone.Task;
            try
            {
                await base.PushAsync(userId, seriesId, chapterIds, ct);
            }
            finally
            {
                Pushed.Release();
            }
        }
    }

    private (int User, int Series, int[] Chapters) Seed()
    {
        var user = _db.SeedUser();
        _db.SetConfig((SettingKeys.KavitaUrl, "http://kavita.test"), (SettingKeys.KavitaApiKey, "key"));
        _db.SetUserConfig(user, (SettingKeys.ReaderPushToKavita, "true"));
        using var db = _db.NewContext();
        var root = new RootFolder { Path = "/manga" };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Harbour Lights", RootFolderId = root.Id, FolderName = "Harbour Lights" };
        db.Series.Add(series);
        db.SaveChanges();
        db.ReadingStates.Add(new ReadingState { UserId = user, SeriesId = series.Id, KavitaSeriesId = 10, Title = series.Title });
        var chapters = Enumerable.Range(1, 4).Select(n => new Chapter
        {
            SeriesId = series.Id,
            Number = n,
            Language = "en",
            ChapterFile = new ChapterFile
            {
                SeriesId = series.Id, RelativePath = $"Harbour Lights Ch.{n}.cbz", Size = 1, PageCount = 10,
                SourceName = "Test", DateAdded = DateTime.UtcNow,
            },
        }).ToList();
        db.Chapters.AddRange(chapters);
        db.SaveChanges();
        return (user, series.Id, [.. chapters.Select(c => c.Id)]);
    }

    private ReaderService Reader(int user, KavitaProgressPusher pusher)
    {
        var context = _db.NewContext(user);
        return new ReaderService(context, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new ReadingProgressService(context, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
            pusher, new ReadingSessionService(context), NullLogger<ReaderService>.Instance);
    }

    private int[] ReadHere(int user)
    {
        using var db = _db.NewContext(user);
        return [.. db.ChapterProgress.Where(p => p.Completed).Select(p => p.ChapterId).Order()];
    }

    [Fact]
    public async Task What_undo_took_back_never_reaches_kavita_and_so_stays_unread()
    {
        var (user, series, chapters) = Seed();
        using (var db = _db.NewContext(user))
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                SeriesId = series, ChapterId = chapters[3], PageIndex = 5, PageCount = 10,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var scopes = _db.ScopeFactory();
        var pusher = new Pusher(scopes, new SettingsService(scopes), _kavita);
        var before = new List<ReadMark>();
        await Reader(user, pusher).MarkReadAsync(chapters, default, before);
        Assert.Equal(4, before.Count);
        await Reader(user, pusher).RestoreMarksAsync([.. before.Where(m => m.ChapterId != chapters[0] && m.ChapterId != chapters[1])], default);
        Assert.Equal(0, pusher.Pushes);

        pusher.ReaderDone.SetResult();
        pusher.UndoGone.SetResult();
        Assert.True(await pusher.Pushed.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal([101, 102], _kavita.Read.Keys.Order());
        await new ExternalReadSyncService(scopes).MarkAsync(user, series, KavitaProgress.Compute(_kavita.Volumes()), default);
        Assert.Equal(chapters[..2], ReadHere(user));
        using var after = _db.NewContext(user);
        var halfRead = after.ChapterProgress.Single(p => p.ChapterId == chapters[3]);
        Assert.Equal((5, (DateTime?)null), (halfRead.PageIndex, halfRead.UnreadAt));
    }

    [Fact]
    public async Task A_mark_without_an_undo_goes_out_at_once()
    {
        var (user, _, chapters) = Seed();
        var scopes = _db.ScopeFactory();
        var pusher = new Pusher(scopes, new SettingsService(scopes), _kavita);

        await Reader(user, pusher).MarkReadAsync(chapters, default);
        pusher.ReaderDone.SetResult();

        Assert.True(await pusher.Pushed.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal([101, 102, 103, 104], _kavita.Read.Keys.Order());
    }
}
