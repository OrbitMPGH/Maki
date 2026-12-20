namespace Maki.Api.Dtos;

public record SeriesFileDto(
    string RelativePath, string FileName, long Size, string? SourceName, bool OnDisk, string Status, string? ParsedLabel,
    bool IsVolume, List<string> MappedChapters, decimal? SortKey, ChapterFileQualityDto? Quality);
