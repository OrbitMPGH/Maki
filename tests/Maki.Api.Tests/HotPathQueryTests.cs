namespace Maki.Api.Tests;
public sealed class HotPathQueryTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private static QueueController Queue(MakiDbContext db) => new(localizer: Loc, db: db, queue: null!, batches: null!, pauses: null!, sourceRegistry: null!, importer: null!, events: null!, schedulerFactory: null!, logger: NullLogger<QueueController>.Instance);
    private int SeedQueue(int seriesId, QueueStatus status, DateTime? completedAt = null, string? sourceName = null) {
        using var db = _db.NewContext();
        SourceMapping? mapping = null;
        if (sourceName is not null) {
            mapping = db.SourceMappings.FirstOrDefault(m => m.SeriesId == seriesId && m.SourceName == sourceName) ?? new SourceMapping { SeriesId = seriesId, SourceName = sourceName, SourceSeriesId = "x" };
        }
        var chapter = new Chapter { SeriesId = seriesId, Number = 12.5m, Volume = 3 };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapter.Id, SourceMapping = mapping, Status = status, QueuedAt = Utc(2026, 1, 1), CompletedAt = completedAt, };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }
    [Fact] public async Task Queue_summary_counts_the_whole_queue_by_what_the_badge_shows() {
        var seriesId = _db.SeedSeries();
        foreach (var status in new[] { QueueStatus.Queued, QueueStatus.Downloading, QueueStatus.RateLimited, QueueStatus.Resolving, QueueStatus.AwaitingImport, QueueStatus.Failed, QueueStatus.Failed, QueueStatus.Waiting, QueueStatus.Completed, QueueStatus.Cancelled, }) { SeedQueue(seriesId, status); }
        using var db = _db.NewContext(userId: 1);
        Equal(new QueueSummaryDto(Active: 4, AwaitingImport: 1, Failed: 2, Waiting: 1, Queued: 1), Ok<QueueSummaryDto>(await Queue(db).Summary(default)));
    }
    [Fact] public async Task A_series_queued_chapters_come_back_whole_and_unpaged() {
        var seriesId = _db.SeedSeries();
        var other = _db.SeedSeries("Other");
        foreach (var _ in Enumerable.Range(0, 205)) { SeedQueue(seriesId, QueueStatus.Queued); }
        SeedQueue(seriesId, QueueStatus.Completed);
        SeedQueue(other, QueueStatus.Queued);
        using var db = _db.NewContext(userId: 1);
        var rows = Ok<List<QueueChapterStateDto>>(await Queue(db).SeriesChapters(seriesId, default));
        Equal(205, rows.Count);
    }
    [Fact] public async Task Queue_pages_project_what_the_rows_show() {
        var seriesId = _db.SeedSeries("Berserk");
        SeedQueue(seriesId, QueueStatus.Downloading, sourceName: "mangadex");
        var at = Utc(2026, 2, 1);
        var older = SeedQueue(seriesId, QueueStatus.Completed, completedAt: at);
        var newer = SeedQueue(seriesId, QueueStatus.Completed, completedAt: at);
        using var db = _db.NewContext(userId: 1);
        var active = Ok<QueueHistoryDto>(await Queue(db).List(ct: CancellationToken.None));
        var item = Single(active.Items);
        Equal("Berserk", item.SeriesTitle);
        Equal("mangadex", item.SourceName);
        Equal("12.5", item.ChapterNumber);
        Equal(3, item.ChapterVolume);
        var history = Ok<QueueHistoryDto>(await Queue(db).History(ct: CancellationToken.None));
        Equal([newer, older], history.Items.Select(i => i.Id));
        All(history.Items, i => Equal("?", i.SourceName));
    }
    [Fact] public void The_home_rail_seeks_the_user_index() {
        using var db = _db.NewContext(userId: 1);
        var query = db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db).Where(p => !p.Watched).OrderByDescending(p => p.UpdatedAt).Take(2000).Select(p => new { p.SeriesId, p.Completed, p.UnreadAt, p.PageIndex, p.UpdatedAt });
        var plan = Plan(db, query.ToQueryString());
        Contains(plan, p => p.Contains("IX_ChapterProgress_UserId_UpdatedAt (UserId=?)", Ordinal));
    }
    [Fact]
    public void The_inbox_badge_seeks_the_user_index() { using var db = _db.NewContext(userId: 1); var query = db.UserNotifications.OwnedByScopeUser(db).Where(n => n.ReadAt == null); var plan = Plan(db, query.ToQueryString()); Contains(plan, p => p.Contains("IX_UserNotifications_UserId_ReadAt (UserId=? AND ReadAt=?)", Ordinal)); }
    [Fact] public void An_unrestricted_scope_adds_no_user_term() { using var db = _db.NewContext(); Equal(db.ChapterProgress.ToQueryString(), db.ChapterProgress.OwnedByScopeUser(db).ToQueryString()); }
    private static List<string> Plan(MakiDbContext db, string queryString) {
        using var command = db.Database.GetDbConnection().CreateCommand();
        var sql = new List<string>();
        foreach (var line in queryString.Split('\n')) {
            if (line.StartsWith(".param set ", Ordinal)) { var parts = line.TrimEnd('\r').Split(' ', 4); command.Parameters.Add(new SqliteParameter(parts[2], parts[3].Trim('\''))); }
            else { sql.Add(line); }
        }
        command.CommandText = "EXPLAIN QUERY PLAN " + string.Join('\n', sql);
        var plan = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) { plan.Add(reader.GetString(3)); }
        return plan;
    }
}
