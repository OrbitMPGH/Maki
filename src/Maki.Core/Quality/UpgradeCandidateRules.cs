namespace Maki.Core.Quality;

public static class UpgradeCandidateRules {
    public static bool SharedFile(int chaptersOnFile) => chaptersOnFile > 1;
    public static bool SameCopy(ChapterFile file, string sourceName, string? sourceChapterId) =>
        string.Equals(sourceName, file.SourceName, StringComparison.OrdinalIgnoreCase) &&
        (file.SourceChapterId is null || file.SourceChapterId == sourceChapterId);
    public const int FailedAttemptLimit = 3;
    public static bool GivenUp(int failedAttempts) => failedAttempts >= FailedAttemptLimit;
}
