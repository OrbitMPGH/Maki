namespace Maki.Core.Sources;

// Raised for early-access/premium chapters so the download pipeline retries quietly instead of failing permanently.
public class ChapterLockedException(string message, DateTimeOffset? unlockAt = null) : Exception(message) {
    public DateTimeOffset? UnlockAt { get; } = unlockAt;
}
