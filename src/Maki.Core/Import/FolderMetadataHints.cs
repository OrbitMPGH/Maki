namespace Maki.Core.Import;

public static class FolderHintOrigin
{
    public const string ComicInfo = "comicInfo";
    public const string SeriesJson = "seriesJson";
}

public sealed record FolderHints(string? SeriesName, string? NameOrigin, IReadOnlyList<string> WebLinks)
{
    public static readonly FolderHints None = new(null, null, []);
}

/// <summary>Reads series name and web links from the first ready CBZ's ComicInfo.xml or Mylar series.json.</summary>
public static class FolderMetadataHints
{
    private const long MaxEntryBytes = 1024 * 1024;

    public static FolderHints Read(string? dir, IReadOnlyList<ComicSource> comics)
    {
        var info = FirstComicInfo(comics);
        var links = SplitLinks(info?.Web);
        if (Clean(info?.Series) is { } comicInfoName)
            return new FolderHints(comicInfoName, FolderHintOrigin.ComicInfo, links);

        return dir is not null && ReadSeriesJson(dir) is { } jsonName
            ? new FolderHints(jsonName, FolderHintOrigin.SeriesJson, links)
            : new FolderHints(null, null, links);
    }

    public static ComicInfo.ComicInfo? FirstComicInfo(IReadOnlyList<ComicSource> comics)
    {
        var first = comics
            .Where(c => c.Kind is ComicSourceKind.Cbz or ComicSourceKind.Zip && c.Entry is null && c.Slice is null)
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (first is null) return null;

        try
        {
            using var zip = ZipFile.OpenRead(first.Path);
            var entry = zip.Entries
                .Where(e => string.Equals(e.Name, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Length)
                .FirstOrDefault();
            if (entry is null) return null;

            using var entryStream = entry.Open();
            var bytes = PooledStreams.ReadAllBytesCapped(entryStream, MaxEntryBytes, "folder-hints", entry.Length);
            if (bytes is null) return null;

            using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
            return ComicInfo.ComicInfoBuilder.Deserialize(new StringReader(reader.ReadToEnd()));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<string> SplitLinks(string? web) =>
        string.IsNullOrWhiteSpace(web)
            ? []
            : web.Split([',', ' ', '\t', '\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? ReadSeriesJson(string dir)
    {
        var path = Path.Combine(dir, "series.json");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxEntryBytes) return null;

            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var metadata = root.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : root;
            return metadata.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                ? Clean(name.GetString())
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Clean(string? value) =>
        value?.Trim() is { Length: > 0 and <= 300 } trimmed ? trimmed : null;
}
