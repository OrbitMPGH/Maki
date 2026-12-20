namespace Maki.Api.Dtos;

public record LibraryCompositionTotalsDto(
    int SeriesCount, int MonitoredCount, int CompletedCount, int ChapterCount, int DownloadedChapterCount, int FileCount,
    long TotalBytes);

public record NamedCountDto(string Name, int Count);
public record SourceUsageDto(string Name, int Files, long Bytes);
public record LibraryGrowthDto(string Bucket, int SeriesAdded, int Cumulative, long BytesAdded, long CumulativeBytes);
public record SeriesSizeDto(int SeriesId, string Title, string? CoverUrl, int Files, long Bytes);
public record SourceReliabilityDto(string Name, int Completed, int Failed, int? MedianSecondsToComplete);
public record RequestSummaryDto(bool AllUsers, int Open, int Resolved90d, double? MedianResolveHours);

public record LibraryCompositionDto(
    LibraryCompositionTotalsDto Totals, IReadOnlyList<NamedCountDto> ByType, IReadOnlyList<NamedCountDto> ByStatus,
    IReadOnlyList<SourceUsageDto> BySource, IReadOnlyList<NamedCountDto> TopGenres, IReadOnlyList<SeriesSizeDto> Largest,
    IReadOnlyList<NamedCountDto> ByContentRating, IReadOnlyList<SourceReliabilityDto> SourceReliability,
    RequestSummaryDto Requests, int MonitorCatches);
