namespace Maki.Api.Services;

internal static class CoverVersionCache {
    private static readonly ConcurrentDictionary<string, long> Ticks = new();
    public static long? Get(string coverPath) {
        if (Ticks.TryGetValue(coverPath, out var cached)) return cached;
        try {
            var info = new FileInfo(coverPath);
            if (!info.Exists) return null;
            var ticks = info.LastWriteTimeUtc.Ticks;
            Ticks[coverPath] = ticks;
            return ticks;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
            return null;
        }
    }

    public static void Set(string coverPath, long ticks) => Ticks[coverPath] = ticks;
    public static void Remove(string coverPath) => Ticks.TryRemove(coverPath, out _);
}
