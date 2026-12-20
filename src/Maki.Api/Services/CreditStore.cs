namespace Maki.Api.Services;

public sealed record JudgedCandidate(bool Tail, int Page, double Share, bool Colour, string? Text, bool Accepted, bool FromBank = false, int? NoticeId = null);

public sealed class CreditStore(IServiceScopeFactory scopes, IPageTextReader text, ILogger<CreditStore> logger) {
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string ReferencesKey(IEnumerable<ReaderService.ChapterSlice> references) {
        var keys = string.Join(',', references.Select(r => r.EdgeKey ?? "-"));
        return keys.Length == 0
            ? ""
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keys)).AsSpan(0, 10));
    }

    public bool Current(ChapterCredits row, string? edgeKey) =>
        edgeKey is not null && row.EdgeKey == edgeKey && CurrentVersions(row, text.Available);
    public static bool CurrentVersions(ChapterCredits row, bool ocrAvailable) =>
        !row.Failed && row.DetectorVersion == CreditDetector.Version && row.TextVersion == CreditText.Version &&
        row.OcrVersion == PageTextReader.Version && (row.Judge == CreditJudge.Ocr || !ocrAvailable);
    public bool OcrAvailable => text.Available;
    public static CreditPages Answer(ChapterCredits row) => new(row.HeadPages, row.HeadOffset, row.TailPages, row.TailOffset);
    public async Task<CreditPages?> GetAsync(ReaderService.ChapterSlice slice, CancellationToken ct) {
        if (slice.EdgeKey is null) return null;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var row = await db.ChapterCredits.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.ChapterId == slice.Chapter.Id, ct);
        return row is not null && Current(row, slice.EdgeKey) ? Answer(row) : null;
    }

    public async Task<ChapterCredits?> RowAsync(int chapterId, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.ChapterCredits.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(c => c.ChapterId == chapterId, ct);
    }

    public static IReadOnlyList<JudgedCandidate> Candidates(ChapterCredits row) {
        if (Empty(row.CandidatesJson)) return [];
        try { return JsonSerializer.Deserialize<List<JudgedCandidate>>(row.CandidatesJson, Json) ?? []; } catch (JsonException) { return []; }
    }

    public Task SaveAsync(ReaderService.ChapterSlice slice, string referencesKey, CreditPages found, CreditJudge judge,
        IReadOnlyList<JudgedCandidate> judged, CancellationToken ct, bool? probeHit = null, int? bankSeen = null) =>
        UpsertAsync(slice, row => {
            row.ProbeHit = probeHit;
            if (bankSeen is { } seen) row.BankSeen = seen;
            row.ReferencesKey = referencesKey;
            row.HeadPages = found.HeadPages;
            row.HeadOffset = found.HeadOffset;
            row.TailPages = found.TailPages;
            row.TailOffset = found.TailOffset;
            row.Judge = judge;
            row.CandidatesJson = judged.Count == 0 ? null : JsonSerializer.Serialize(judged, Json);
            row.Skipped = false;
            row.Failed = false;
        }, ct);
    public Task SaveSkippedAsync(ReaderService.ChapterSlice slice, bool probeHit, CancellationToken ct) =>
        UpsertAsync(slice, row => {
            row.ReferencesKey = "";
            row.HeadPages = 0;
            row.HeadOffset = 0;
            row.TailPages = 0;
            row.TailOffset = 0;
            row.Judge = text.Available ? CreditJudge.Ocr : CreditJudge.Colour;
            row.CandidatesJson = null;
            row.Skipped = true;
            row.ProbeHit = probeHit;
            row.Failed = false;
        }, ct);
    public Task SaveFailedAsync(ReaderService.ChapterSlice slice, CancellationToken ct) =>
        UpsertAsync(slice, row => {
            row.HeadPages = 0;
            row.HeadOffset = 0;
            row.TailPages = 0;
            row.TailOffset = 0;
            row.Failed = true;
        }, ct);
    public async Task MarkBankSeenAsync(int chapterId, int bankSeen, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.ChapterCredits.IgnoreQueryFilters().Where(c => c.ChapterId == chapterId && c.BankSeen < bankSeen)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.BankSeen, bankSeen), ct);
    }

    public async Task RequeueAsync(int chapterId, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.ChapterCredits.IgnoreQueryFilters().Where(c => c.ChapterId == chapterId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DetectorVersion, 0), ct);
    }

    public async Task SetProbeAsync(int chapterId, bool probeHit, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.ChapterCredits.IgnoreQueryFilters().Where(c => c.ChapterId == chapterId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ProbeHit, probeHit), ct);
    }

    public static bool Settled(ChapterCredits row, ReaderService.ChapterSlice slice) =>
        !row.Failed && row.ChapterFileId == slice.ChapterFileId && row.FileSize == slice.ArchiveSize &&
        row.DetectorVersion == CreditDetector.Version && row.TextVersion == CreditText.Version &&
        row.OcrVersion == PageTextReader.Version;
    public async Task RestampAsync(int chapterId, int chapterFileId, long fileSize, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await db.ChapterCredits.IgnoreQueryFilters().Where(c => c.ChapterId == chapterId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ChapterFileId, chapterFileId).SetProperty(c => c.FileSize, fileSize), ct);
    }

    public async Task SaveUnreadableAsync(int chapterId, int seriesId, int chapterFileId, long fileSize, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var row = await db.ChapterCredits.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.ChapterId == chapterId, ct);
        if (row is null) {
            row = new ChapterCredits { ChapterId = chapterId };
            db.ChapterCredits.Add(row);
        }
        row.SeriesId = seriesId;
        row.ChapterFileId = chapterFileId;
        row.FileSize = fileSize;
        row.EdgeKey = "";
        row.DetectorVersion = CreditDetector.Version;
        row.TextVersion = CreditText.Version;
        row.OcrVersion = PageTextReader.Version;
        row.HeadPages = 0;
        row.HeadOffset = 0;
        row.TailPages = 0;
        row.TailOffset = 0;
        row.Judge = text.Available ? CreditJudge.Ocr : CreditJudge.Colour;
        row.Failed = true;
        row.ScannedAtUtc = UtcNow;
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException e) {
            logger.LogDebug(e, "Could not mark chapter {ChapterId} unreadable for the credit scan", chapterId);
        }
    }

    async Task UpsertAsync(ReaderService.ChapterSlice slice, Action<ChapterCredits> fill, CancellationToken ct) {
        for (var attempt = 0; ; attempt++) {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var row = await db.ChapterCredits.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.ChapterId == slice.Chapter.Id, ct);
            if (row is null) {
                row = new ChapterCredits { ChapterId = slice.Chapter.Id };
                db.ChapterCredits.Add(row);
            }
            row.SeriesId = slice.Series.Id;
            row.ChapterFileId = slice.ChapterFileId;
            row.FileSize = slice.ArchiveSize;

            row.EdgeKey = slice.EdgeKey ?? "";
            row.PageCount = slice.PageCount;
            row.DetectorVersion = CreditDetector.Version;
            row.TextVersion = CreditText.Version;
            row.OcrVersion = PageTextReader.Version;
            row.ScannedAtUtc = UtcNow;
            fill(row);
            try {
                await db.SaveChangesAsync(ct);
                return;
            } catch (DbUpdateException e) when (attempt == 0) {

                logger.LogDebug(e, "Credit answer for chapter {ChapterId} raced another write", slice.Chapter.Id);
            } catch (DbUpdateException e) {

                logger.LogDebug(e, "Could not store the credit answer for chapter {ChapterId}", slice.Chapter.Id);
                return;
            }
        }
    }
}
