namespace Maki.Core.Scrobbling;

public static class VolumeChapterProgress
{
    public record ChapterFileBoundaries(
        int TotalPages, IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries);
}
