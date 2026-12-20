namespace Maki.Core.Download;

public static class PageCacheManifest {
    public const string FileName = ".maki-pages";
    public static string Key(int mappingId, string sourceChapterId, int pageCount) =>
        $"{mappingId}|{sourceChapterId}|{pageCount}";
    public static bool Prepare(string workingDir, string key) {
        var manifest = Path.Combine(workingDir, FileName);
        var wiped = false;
        if (Directory.Exists(workingDir)) {
            var existing = File.Exists(manifest) ? File.ReadAllText(manifest) : null;
            if (existing == key) return false;
            if (existing is not null || Directory.EnumerateFileSystemEntries(workingDir).Any()) {
                Directory.Delete(workingDir, recursive: true);
                wiped = true;
            }
        }
        Directory.CreateDirectory(workingDir);
        File.WriteAllText(manifest, key);
        return wiped;
    }
}
