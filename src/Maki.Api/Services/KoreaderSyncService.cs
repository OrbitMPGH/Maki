namespace Maki.Api.Services;

public record KoreaderProgress(string Progress, double Percentage, string Device, string DeviceId, long Timestamp);

public class KoreaderSyncService(MakiDbContext db, ReaderService reader, IMemoryCache cache) {
    public const string MakiDevice = "Maki";
    public const string MakiDeviceId = "maki";
    static readonly TimeSpan EchoFor = Days(7);
    record Echo(KoreaderProgress Body, int? ChapterId, DateTime? UpdatedAt);
    record Document(int FileId, List<ReaderService.ChapterSlice> Slices, int PageCount) {
        public bool SharedWhole(ReaderService.ChapterSlice slice) =>
            Slices.Count > 1 && slice.StartPage == 0 && slice.PageCount == PageCount;
    }

    public async Task<long?> PushAsync(int userId, string digest, string? progress, double? percentage, string? device, string? deviceId, CancellationToken ct) {
        if (await ResolveAsync(digest, ct) is not { } doc) return null;
        var page = ArchivePageFor(progress, percentage, doc.PageCount);
        if (page < 0) return null;
        var rows = await RowsAsync(doc, ct);
        foreach (var slice in doc.Slices) {

            var completed = rows.FirstOrDefault(r => r.ChapterId == slice.Chapter.Id) is { Completed: true, Watched: false };
            if (WriteFor(slice.StartPage, slice.PageCount, doc.SharedWhole(slice), page, doc.PageCount, completed) is { } write)
                await reader.SaveProgressAsync(slice, write.PageIndex, write.Completed, ReaderService.TimeReport.None, ct);
        }
        var latest = Latest(await RowsAsync(doc, ct));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = new KoreaderProgress(progress ?? "", percentage ?? 0, device ?? "", deviceId ?? "", now);
        cache.Set(EchoKey(userId, doc.FileId), new Echo(body, latest?.ChapterId, latest?.UpdatedAt), EchoFor);
        return now;
    }

    public async Task<KoreaderProgress?> PullAsync(int userId, string digest, CancellationToken ct) {
        if (await ResolveAsync(digest, ct) is not { } doc) return null;
        var latest = Latest(await RowsAsync(doc, ct));
        if (cache.TryGetValue(EchoKey(userId, doc.FileId), out Echo? echo) && echo!.ChapterId == latest?.ChapterId && echo.UpdatedAt == latest?.UpdatedAt)
            return echo.Body;
        if (latest is null || doc.Slices.FirstOrDefault(s => s.Chapter.Id == latest.ChapterId) is not { } slice) return null;
        var page = PageFor(slice.StartPage, slice.PageCount, doc.PageCount, latest.PageIndex, latest.Completed);
        return new KoreaderProgress(
            (page + 1).ToString(Inv), Round((page + 1) / (double)doc.PageCount, 4), MakiDevice,
            MakiDeviceId, new DateTimeOffset(DateTime.SpecifyKind(latest.UpdatedAt, DateTimeKind.Utc)).ToUnixTimeSeconds());
    }

    static (Type, int, int) EchoKey(int userId, int fileId) => (typeof(Echo), userId, fileId);
    async Task<Document?> ResolveAsync(string digest, CancellationToken ct) {
        var normalized = digest.Trim().ToLowerInvariant();
        var fileIds = await db.KoreaderDocuments.AsNoTracking().Where(d => d.Digest == normalized).Select(d => d.ChapterFileId).Distinct()
            .Take(2)
            .ToListAsync(ct);
        if (fileIds.Count != 1) return null;
        var chapterIds = await db.Chapters.AsNoTracking().Where(c => c.ChapterFileId == fileIds[0]).Select(c => c.Id).ToListAsync(ct);
        var slices = await reader.SlicesAsync(chapterIds, ct);
        if (slices.Count == 0) return null;
        var ordered = slices.Values.OrderBy(s => s.StartPage).ThenBy(s => s.Chapter.Id).ToList();
        return new Document(fileIds[0], ordered, ordered[0].Pages.Count);
    }

    async Task<List<ChapterProgress>> RowsAsync(Document doc, CancellationToken ct) {
        var ids = doc.Slices.Select(s => s.Chapter.Id).ToList();
        return await db.ChapterProgress.AsNoTracking().Where(p => ids.Contains(p.ChapterId)).ToListAsync(ct);
    }

    static ChapterProgress? Latest(List<ChapterProgress> rows) =>
        rows.Where(r => r.Completed || r.UnreadAt == null).OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.ChapterId)
            .FirstOrDefault();
    internal static int ArchivePageFor(string? progress, double? percentage, int total) {
        if (total <= 0) return -1;
        var pct = percentage is { } p && double.IsFinite(p) && p > 0 ? Min(p, 1) : (double?)null;
        if (int.TryParse(progress, Integer, Inv, out var page) && page >= 1 &&
            (pct is null || Abs(page / pct.Value - total) <= Max(1, total * 0.02)))
            return Min(page, total) - 1;
        return pct is { } known ? Clamp((int)Round(known * total), 1, total) - 1 : -1;
    }

    internal readonly record struct Write(int PageIndex, bool? Completed);
    internal static Write? WriteFor(int start, int count, bool sharedWhole, int page, int total, bool completed) {
        if (sharedWhole) return page >= total - 1 && !completed ? new Write(count - 1, true) : null;
        if (page >= start + count) return completed ? null : new Write(count - 1, true);
        return page < start ? null : new Write(page - start, null);
    }

    internal static int PageFor(int start, int count, int total, int pageIndex, bool completed) =>
        completed
            ? Min(start + count, total - 1)
            : Clamp(start + Clamp(pageIndex, 0, Max(0, count - 1)), 0, total - 1);
}
