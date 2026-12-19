using Maki.Core.Paths;
using Maki.Core.Reading;
using SharpCompress.Archives;

namespace Maki.Core.Import;

/// <summary>Lists comics in a download or import folder without extracting anything.</summary>
public static class ComicSourceScanner
{
    private static readonly HashSet<string> ZipExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".zip" };
    private static readonly HashSet<string> RepackExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cbr", ".rar", ".cb7", ".7z", ".cbt", ".tar" };

    public static bool IsArchive(string path)
    {
        var extension = Path.GetExtension(path);
        return ZipExtensions.Contains(extension) || RepackExtensions.Contains(extension);
    }

    private static bool IsArchiveOrPdf(string path) => IsArchive(path) || ComicFile.IsPdf(path);

    // Judges zip containers by magic bytes rather than extension because scene releases mislabel 7z/RAR as .cbz.
    internal static bool IsZipContainer(string path) =>
        ArchiveSignature.Sniff(path) == ArchiveSignature.Container.Zip;

    public static IReadOnlyList<ComicSource> Scan(string contentPath, string? rootName = null)
    {
        List<ComicSource> found = [];
        if (File.Exists(contentPath))
        {
            found.AddRange(FromArchive(contentPath));
        }
        else if (Directory.Exists(contentPath))
        {
            foreach (var file in LibraryPaths.EnumerateFilesNoLinks(contentPath)
                         .Where(IsArchiveOrPdf)
                         .OrderBy(f => f, StringComparer.Ordinal))
                found.AddRange(FromArchive(file));

            found.AddRange(LooseImageFolders(contentPath, rootName));
        }

        // Deduplicate by stem so "X.pdf" and "X.cbz" or "X.cbr" and "X.cbz" pick the most ready source.
        return found
            .GroupBy(s => Path.GetFileNameWithoutExtension(s.Name), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(Preference).First())
            .ToList();
    }

    public static int Preference(ComicSource source) =>
        !source.IsReadyToPlace ? 2 : source.Kind == ComicSourceKind.Cbz ? 0 : 1;

    public static IReadOnlyList<(string Extension, int Count)> Census(string contentPath)
    {
        string[] files = File.Exists(contentPath) ? [contentPath]
            : Directory.Exists(contentPath) ? LibraryPaths.EnumerateFilesNoLinks(contentPath).ToArray()
            : [];

        return files
            .Select(f => Path.GetExtension(f).ToLowerInvariant())
            .Where(e => e.Length > 0)
            .GroupBy(e => e, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(3)
            .Select(g => (g.Key, g.Count()))
            .ToList();
    }

    private static IEnumerable<ComicSource> FromArchive(string path)
    {
        if (ComicFile.IsPdf(path))
        {
            return PdfReader.PageCount(path) > 0
                ? [new ComicSource(PdfName(path), ComicSourceKind.Pdf, path, new FileInfo(path).Length, [])]
                : [];
        }

        if (!IsArchive(path)) return [];

        var isZip = IsZipContainer(path);
        var entries = Entries(path, isZip);
        var pages = entries
            .Where(e => CbzReader.IsImage(e.Name))
            .Select(e => e.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pages.Count > 0)
        {
            var kind = !isZip
                ? ComicSourceKind.Repack
                : Path.GetExtension(path).Equals(".cbz", StringComparison.OrdinalIgnoreCase)
                    ? ComicSourceKind.Cbz : ComicSourceKind.Zip;
            return [new ComicSource(CbzName(path), kind, path, new FileInfo(path).Length, pages)];
        }

        // Archive of nested archives (one per chapter).
        return entries
            .Where(e => IsArchive(e.Name) && !CbzReader.IsMacMetadata(e.Name))
            .Select(e => new ComicSource(CbzName(e.Name), ComicSourceKind.Repack, path, e.Size, [], e.Name))
            .ToList();
    }

    private static IEnumerable<ComicSource> LooseImageFolders(string root, string? rootName)
    {
        foreach (var directory in LibraryPaths.EnumerateDirectoriesNoLinks(root)
                     .Append(root)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            var files = Directory.GetFiles(directory)
                .Where(f => !LibraryPaths.IsLink(f))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            // Skip folders holding an archive/PDF; loose images beside one are usually covers or samples.
            if (files.Any(IsArchiveOrPdf)) continue;

            var images = files.Where(CbzReader.IsImage).ToList();
            if (images.Count == 0) continue;

            var name = (rootName is not null && string.Equals(directory, root, StringComparison.Ordinal)
                ? rootName : new DirectoryInfo(directory).Name) + ".cbz";
            yield return new ComicSource(
                name,
                ComicSourceKind.LooseImages,
                directory,
                images.Sum(f => new FileInfo(f).Length),
                images.Select(Path.GetFileName).ToList()!);
        }
    }

    internal static IReadOnlyList<(string Name, long Size)> Entries(string path, bool isZip)
    {
        try
        {
            if (isZip)
            {
                using var zip = ZipFile.OpenRead(path);
                return zip.Entries.Where(e => e.Name.Length > 0).Select(e => (e.FullName, e.Length)).ToList();
            }

            using var archive = ArchiveFactory.OpenArchive(path);
            return archive.Entries
                .Where(e => !e.IsDirectory && e.Key is { Length: > 0 })
                .Select(e => (e.Key!, e.Size))
                .ToList();
        }
        catch { return []; }
    }

    private static string CbzName(string path) =>
        Path.ChangeExtension(Path.GetFileName(path.Replace('\\', '/')), ".cbz");

    private static string PdfName(string path) =>
        Path.GetFileName(path.Replace('\\', '/'));
}
