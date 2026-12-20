namespace Maki.Core.Sources;

public class ChapterLockedException(string message, DateTimeOffset? unlockAt = null) : Exception(message) {
    public DateTimeOffset? UnlockAt { get; } = unlockAt;
}
