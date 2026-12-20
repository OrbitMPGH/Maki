namespace Maki.Api.Dtos;

public record QueueItemDto(
    int Id, int ChapterId, int SeriesId, string SeriesTitle, string? ReleaseTitle, string? ChapterTitle, int? ChapterVolume,
    string? ChapterNumber, string SourceName, string Status, int PagesTotal, int PagesDone, int RetryCount, DateTime? NextAttempt,
    string? ErrorKey, IReadOnlyDictionary<string, JsonElement>? ErrorParams, string? ErrorMessage, DateTime QueuedAt,
    DateTime? CompletedAt, string Origin, UpgradeQueueInfoDto? Upgrade, string? SeriesCoverUrl, string Priority = "normal",
    int RootFolderId = 0) {
    public static QueueItemDto FromEntity(DownloadQueueItem item, Chapter? chapter, Series series, string sourceName, UpgradeHistoryState? upgradeHistory = null) {
        // Invariant, as everywhere this app formats a chapter number: it is an identifier being put
        // on the wire, not a number being shown to anyone. A culture that writes "12,5" here would
        // not survive the round trip.
        var number = chapter?.Number is { } n && !chapter.IsOneShot ? n.ToString("0.###", CultureInfo.InvariantCulture) : null;
        return new QueueItemDto(
            item.Id, item.ChapterId ?? 0, series.Id, series.Title, chapter is null ? item.Title : null,
            number is null ? chapter?.Title : null, number is null ? null : chapter?.Volume, number, sourceName,
            item.Status.ToString(), item.PagesTotal, item.PagesDone, item.RetryCount, item.NextAttempt, item.ErrorKey,
            ParseParams(item.ErrorParamsJson), item.ErrorMessage, item.QueuedAt, item.CompletedAt,
            item.Origin.ToString().ToLowerInvariant(), UpgradeQueueInfoDto.From(item.UpgradeInfoJson, upgradeHistory),
            SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
            item.Priority.ToString().ToLowerInvariant(), series.RootFolderId);
    }

    private static IReadOnlyDictionary<string, JsonElement>? ParseParams(string? json) {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json); } catch (JsonException) { return null; }
    }
}

public record QueueHistoryDto(IReadOnlyList<QueueItemDto> Items, int Total, int Page, int PageSize);
public record QueueHistoryEntryDto(IReadOnlyList<QueueItemDto> Items);
public record QueueHistoryGroupsDto(IReadOnlyList<QueueHistoryEntryDto> Entries, int Total, int ItemTotal, int Page, int PageSize);
public record QueueSummaryDto(int Active, int AwaitingImport, int Failed, int Waiting, int Queued = 0);
public record QueueChapterStateDto(int Id, int ChapterId, string Status);

public enum ImportDecision { Replace, SkipExisting, Reject }
public record ImportDecisionDto(ImportDecision Mode, IReadOnlyList<string>? SkipFiles = null, string? ParsingFingerprint = null);
public record ImportDecisionResultDto(int Imported, int Linked, int Skipped, int Deleted);
public record QueueClearDto(int Cleared);
public record QueueFailureGroupDto(string? ReasonKey, string SourceName, int Count);
public record QueueFailedActionDto(string? Reason = null, string? Source = null, bool BlockReleases = true);
public record QueueBulkResultDto(int Affected);
public record ReorderQueueDto(IReadOnlyList<int> OrderedIds, int? MovedId = null);
public record QueueSeriesPauseRequestDto(int SeriesId, DateTime? ResumeAt = null);
public record QueuePauseEntryDto(DateTime? Until);
public record QueueSourcePauseDto(string SourceName, DateTime? Until);
public record QueueSeriesPauseDto(int SeriesId, string Title, DateTime? Until);
public record QueueDiskHoldDto(int RootFolderId, string Path, long FreeBytes, long MinFreeBytes);

public record QueuePauseDto(
    QueuePauseEntryDto? All, IReadOnlyList<QueueSourcePauseDto> Sources, IReadOnlyList<QueueSeriesPauseDto> Series,
    IReadOnlyList<QueueDiskHoldDto> DiskHolds) {
    public static QueuePauseDto From(
        Services.DownloadPauseState state, IReadOnlyDictionary<int, string>? seriesTitles = null,
        IReadOnlyList<Services.DiskHold>? diskHolds = null) => new(
        state.All is { } all ? new QueuePauseEntryDto(all.Until) : null,
        state.Sources.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new QueueSourcePauseDto(pair.Key, pair.Value.Until)).ToList(),
        state.PausedSeries.Where(pair => seriesTitles?.ContainsKey(pair.Key) == true).Select(pair => new QueueSeriesPauseDto(pair.Key, seriesTitles![pair.Key], pair.Value.Until)).OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
        (diskHolds ?? []).Select(h => new QueueDiskHoldDto(h.RootFolderId, h.Path, h.FreeBytes, h.MinFreeBytes)).ToList());
    public static async Task<QueuePauseDto> CreateAsync(Services.DownloadPauseState state, IReadOnlyList<Services.DiskHold>? diskHolds, MakiDbContext db, CancellationToken ct) {
        var ids = state.PausedSeries.Keys.ToList();
        var titles = ids.Count == 0
            ? new Dictionary<int, string>()
            : await db.Series.Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Title, ct);
        return From(state, titles, diskHolds);
    }
}

public record QueuePauseRequestDto(string? Source = null, DateTime? ResumeAt = null);
