namespace Maki.Api.Dtos;

public record ChapterFileQualityDto(
    string Tier, string? Group, int? PageCount, int? MedianWidth, int? MedianHeight, string? ImageFormat, bool Measured,
    int? Score = null, bool? CutoffMet = null, int FileId = 0, bool Trusted = false) {
    public static ChapterFileQualityDto From(ChapterFile file, int? score = null, bool? cutoffMet = null) => new(
        file.Tier.ToString().ToLowerInvariant(), file.Group, file.PageCount, file.MedianWidth, file.MedianHeight,
        file.ImageFormat, file.MeasuredAtUtc is not null, score, cutoffMet, file.Id, file.Trusted);
}
