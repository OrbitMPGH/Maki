using System.Globalization;
using System.IO.Compression;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using SharpCompress.Archives;

namespace Maki.Core.Import;

/// <summary>
/// Finds the comics in a completed download or an import folder. A release is not always a tidy
/// set of CBZs: plain zip and RAR are both common, an older set is often just the page images in a
/// folder per volume, and a .cbr holding one .rar per chapter happens too. Nothing here extracts
/// anything — it lists entry names, so scanning a whole root folder stays cheap and the import
/// plan can be shown before a single byte is written.
/// </summary>
public static class ComicSourceScanner
{
    /// <summary>Zip entries are separated with "/" by spec; a RAR written on Windows is not.</summary>
    private const char Backslash = (char)92;

    /// <summary>Already a zip container, whatever the extension says.</summary>
    private static readonly HashSet<string> ZipExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".zip" };

    /// <summary>Readable, but has to be written back out as a zip.</summary>
    private static readonly HashSet<string> RepackExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".cbr", ".rar", ".cb7", ".7z", ".cbt", ".tar" };

    public static bool IsArchive(string path)
    {
        var extension = System.IO.Path.GetExtension(path);
        return (ZipExtensions.Contains(extension) || RepackExtensions.Contains(extension)) && !ComicFile.IsMacStub(path);
    }

    /// <summary>An archive, or a PDF, anything the scanner can turn into (or place as) a comic.</summary>
    private static bool IsArchiveOrPdf(string path) => IsArchive(path) || ComicFile.IsPdf(path);

    /// <summary>
    /// Whether the file is a zip container, judged by its leading bytes and never by its
    /// extension. Scene releases carry ".cbz" on 7z and RAR data often enough that the name cannot
    /// be trusted: opened as a zip such a file reads as empty and the import drops it, and placed
    /// as it is it would be a CBZ no reader can open. Anything without a zip header goes to
    /// SharpCompress, whose autodetect also covers the containers with no magic of their own (an
    /// old-style tar), so the extension has nothing left to decide.
    /// </summary>
    internal static bool IsZipContainer(string path) =>
        ArchiveSignature.Sniff(path) == ArchiveSignature.Container.Zip;

    /// <summary>
    /// Every comic under <paramref name="contentPath"/>, one per produced file name.
    /// <para>
    /// The walk is recursive but the import is flat: everything lands in the series folder under
    /// its own name, so two sources that would produce the same name can never both be imported —
    /// the second would find the first already there and link the same bytes twice. Dropping it
    /// here is what keeps the plan honest about that. The exception is a pack with a folder per volume
    /// whose files start at 001 in each: those take their folder's name in front (<see cref="ByVolumeFolder"/>).
    /// </para>
    /// <para>
    /// <paramref name="rootName"/> names loose pages lying directly in <paramref name="contentPath"/>
    /// as if the folder had that name, for a preview of a folder that is renamed before it is built.
    /// </para>
    /// </summary>
    /// <param name="unreadable">Told of each subfolder that cannot be listed, instead of the scan throwing.</param>
    /// <param name="only">
    /// The files to look at, relative to <paramref name="contentPath"/>, when it is a folder holding other downloads too.
    /// </param>
    public static IReadOnlyList<ComicSource> Scan(
        string contentPath, string? rootName = null, Action<string, Exception>? unreadable = null,
        IReadOnlyCollection<string>? only = null)
    {
        List<ComicSource> found = [];
        if (File.Exists(contentPath))
        {
            found.AddRange(FromArchive(contentPath));
        }
        else if (Directory.Exists(contentPath) && only is not null)
        {
            var listed = FilesAmong(contentPath, only).ToList();
            foreach (var file in listed.Where(IsArchiveOrPdf).OrderBy(f => f, StringComparer.Ordinal))
            {
                found.AddRange(FromArchive(file));
            }

            found.AddRange(LooseImages(
                listed.GroupBy(f => System.IO.Path.GetDirectoryName(f)!, StringComparer.Ordinal).Select(g => (g.Key, g.AsEnumerable())),
                System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(contentPath)), rootName, listed: true));
        }
        else if (Directory.Exists(contentPath))
        {
            foreach (var file in LibraryPaths.EnumerateFilesNoLinks(contentPath, IsUserFolder, unreadable)
                         .Where(IsArchiveOrPdf)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                found.AddRange(FromArchive(file));
            }

            found.AddRange(LooseImageFolders(contentPath, rootName, unreadable is null ? null : (_, _) => { }));
        }

        return found
            // Without the extension so "X.pdf" and the "X.cbz" a previous import made of it
            // collide too, not only two archive kinds that would both produce "X.cbz".
            .GroupBy(s => System.IO.Path.GetFileNameWithoutExtension(s.Name), StringComparer.OrdinalIgnoreCase)
            .SelectMany(ByVolumeFolder)
            // A folder holding both "X.cbr" and the "X.cbz" a previous import made of it wants the
            // finished one, whichever way round the two sort. Ready-to-place kinds (Cbz/Zip/Pdf)
            // outrank one that still needs repacking, and Cbz outranks the other ready kinds.
            .Select(g => g.OrderBy(Preference).First())
            .ToList();
    }

    /// <summary>
    /// Comics sharing one name, told apart by the volume folders they lie in ("Vol 1/001.cbz" and
    /// "Vol 2/001.cbz" become "Vol 1 Ch.001.cbz" and "Vol 2 Ch.001.cbz"); one group when their folders name no
    /// two volumes.
    /// </summary>
    private static IEnumerable<IGrouping<string, ComicSource>> ByVolumeFolder(IGrouping<string, ComicSource> same)
    {
        var folders = same
            .Select(s => (Source: s, Folder: FolderOf(s)))
            .Select(x => (x.Source, x.Folder, ReleaseNameParser.ParseFileName(x.Folder).Volume))
            .ToList();
        // A bare number after a volume is not read as a chapter ("Vol 1 001a"), so one gets the marker.
        static string Named(string folder, string name) => FileNameSanitizer.Fit(
            ReleaseNameParser.ParseFileName(name).IsChapter && !ReleaseNameParser.ParseFileName($"{folder} {name}").IsChapter
                ? $"{folder} Ch.{name}"
                : $"{folder} {name}", FileNameSanitizer.LongestName);
        static string FolderOf(ComicSource s) =>
            System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(s.Entry?.Replace(Backslash, '/')) is { Length: > 0 } inside
                ? inside
                : System.IO.Path.GetDirectoryName(s.Path)) ?? "";
        return folders.Select(f => f.Volume).OfType<int>().Distinct().Count() < 2
            ? [same]
            : folders
                .Select(f => f.Volume is null ? f.Source : f.Source with { Name = Named(f.Folder, f.Source.Name) })
                .GroupBy(s => System.IO.Path.GetFileNameWithoutExtension(s.Name), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The uncompressed sizes of a comic's pages, smallest first; empty when it cannot be read.</summary>
    public static IReadOnlyList<long> PageSizes(ComicSource source) =>
        source.Kind == ComicSourceKind.LooseImages
            ? [.. source.Pages.Select(p => new FileInfo(System.IO.Path.Combine(source.Path, p)).Length).Order()]
            : PageSizes(source.Path);

    /// <inheritdoc cref="PageSizes(ComicSource)"/>
    public static IReadOnlyList<long> PageSizes(string archive) =>
        [.. Entries(archive, IsZipContainer(archive)).Where(e => CbzReader.IsImage(e.Name)).Select(e => e.Size).Order()];

    /// <summary>
    /// Which of two comics producing one name is used, lowest first: a CBZ, then another kind that
    /// is placed as it is (zip, PDF), then one that has to be repacked. Shared with the import
    /// preview, which has to pick the way a scan of the merged folder will.
    /// </summary>
    public static int Preference(ComicSource source) =>
        !source.IsReadyToPlace ? 2 : source.Kind == ComicSourceKind.Cbz ? 0 : 1;

    /// <summary>
    /// What the path actually held, for an error message when none of it was a comic: the three most
    /// common file extensions with their counts, empty when there was nothing. "No comics found" on
    /// its own reads exactly like a download that arrived empty.
    /// </summary>
    public static IReadOnlyList<(string Extension, int Count)> Census(
        string contentPath, IReadOnlyCollection<string>? only = null)
    {
        string[] files = File.Exists(contentPath) ? [contentPath]
            : only is not null ? [.. FilesAmong(contentPath, only)]
            : Directory.Exists(contentPath) ? LibraryPaths.EnumerateFilesNoLinks(contentPath).ToArray()
            : [];

        return files
            .Select(f => System.IO.Path.GetExtension(f).ToLowerInvariant())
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
            // 0 pages means unreadable (encrypted, corrupt, not really a PDF), same treatment as
            // an archive that yields no images: silently dropped rather than imported empty.
            var pageCount = PdfReader.PageCount(path);
            return pageCount > 0
                ? [new ComicSource(PdfName(path), ComicSourceKind.Pdf, path, new FileInfo(path).Length, [])]
                : [];
        }

        if (!IsArchive(path))
        {
            return [];
        }

        var isZip = IsZipContainer(path);
        var entries = Entries(path, isZip, out var locked);
        var pages = entries
            .Where(e => CbzReader.IsImage(e.Name))
            .Select(e => e.Name)
            .OrderBy(n => n, NaturalFileNameComparer.Instance)
            .ToList();

        if (pages.Count > 0)
        {
            // Kind follows the bytes, not the name: a 7z called ".cbz" is a repack, and a zip
            // called ".rar" is placed as it is. Only a real zip under the ".cbz" name is a CBZ.
            var kind = !isZip
                ? ComicSourceKind.Repack
                : System.IO.Path.GetExtension(path).Equals(".cbz", StringComparison.OrdinalIgnoreCase)
                    ? ComicSourceKind.Cbz
                    : ComicSourceKind.Zip;

            return [new ComicSource(CbzName(path), kind, path, new FileInfo(path).Length, pages) { Locked = locked }];
        }

        // No pages of its own: an archive of archives, one per chapter. Each inner one is its own
        // comic, and its entries stay unlisted because reaching them means extracting it.
        return entries
            .Where(e => IsArchive(e.Name) && !CbzReader.IsMacMetadata(e.Name))
            .Select(e => new ComicSource(
                CbzName(e.Name), ComicSourceKind.Repack, path, e.Size, [], e.Name))
            .ToList();
    }

    /// <summary>A picture kept beside comics rather than a page of one: cover, folder or poster, or the folder's own name.</summary>
    public static bool IsCover(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return LocalSeriesMetadata.CoverNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
               string.Equals(name, System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEbook(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() is ".epub" or ".mobi" or ".azw" or ".azw3";

    /// <summary>
    /// Not a system folder and not a hidden one, as in the health scan: a torrent client keeps the files nobody
    /// asked for in ".unwanted", and a trash folder holds what was deleted.
    /// </summary>
    public static bool IsUserFolder(string directory) =>
        !LibraryPaths.IsSystemFolder(directory) && !System.IO.Path.GetFileName(directory).StartsWith('.');

    private static string[] FilesIn(string directory, bool skipUnreadable)
    {
        try
        {
            return Directory.GetFiles(directory);
        }
        catch (Exception ex) when (skipUnreadable && ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The named files that are on disk under <paramref name="root"/>, not linked and in no folder a scan passes over.</summary>
    private static IEnumerable<string> FilesAmong(string root, IEnumerable<string> names) => names
        .Where(n => n.Split('/', Backslash).SkipLast(1).All(IsUserFolder))
        .Select(n => LibraryPaths.ResolveNoLinks(root, n))
        .OfType<string>()
        .Where(File.Exists)
        .Distinct(StringComparer.Ordinal);

    private static IEnumerable<ComicSource> LooseImageFolders(
        string root, string? rootName, Action<string, Exception>? unreadable) =>
        LooseImages(
            LibraryPaths.EnumerateDirectoriesNoLinks(root, IsUserFolder, unreadable)
                .Append(root)
                .Select(directory => (directory,
                    FilesIn(directory, unreadable is not null && directory != root).Where(f => !LibraryPaths.IsLink(f)))),
            root, rootName);

    private static IEnumerable<ComicSource> LooseImages(
        IEnumerable<(string Directory, IEnumerable<string> Files)> folders, string root, string? rootName, bool listed = false) =>
        folders
            .OrderBy(f => f.Directory, StringComparer.Ordinal)
            .Select(f => new { f.Directory, Files = f.Files.OrderBy(p => p, NaturalFileNameComparer.Instance).ToList() })
            // A folder holding an archive or a PDF is that comic's, not a loose set: the images
            // beside it are as likely to be a cover or a sample as they are to be a chapter nobody
            // packed. The same goes for an e-book, and for a folder whose only pictures are its cover.
            .Where(x => x.Files.Any(f => CbzReader.IsImage(f) && !IsCover(f)) && !x.Files.Any(f => IsArchiveOrPdf(f) || IsEbook(f)))
            .Select(x => new ComicSource(
                (rootName is not null && string.Equals(x.Directory, root, StringComparison.Ordinal) ? rootName : new DirectoryInfo(x.Directory).Name) +
                ".cbz",
                ComicSourceKind.LooseImages,
                x.Directory,
                x.Files.Where(CbzReader.IsImage).Sum(f => new FileInfo(f).Length),
                x.Files.Where(CbzReader.IsImage).Select(System.IO.Path.GetFileName).ToList()!)
            {
                OwnFiles = listed ? x.Files : null
            });

    /// <summary>Entry name and uncompressed size for every file in an archive; empty if unreadable.</summary>
    internal static IReadOnlyList<(string Name, long Size)> Entries(string path, bool isZip) => Entries(path, isZip, out _);

    /// <param name="locked">Whether it is a zip whose pages need a password.</param>
    private static IReadOnlyList<(string Name, long Size)> Entries(string path, bool isZip, out bool locked)
    {
        locked = false;
        try
        {
            if (isZip)
            {
                using var zip = LegacyText.OpenZip(path);
                locked = EncryptedArchive.HasEncryptedPage(zip);
                return zip.Entries
                    .Where(e => e.Name.Length > 0)
                    .Select(e => (e.FullName, e.Length))
                    .ToList();
            }

            using var archive = ArchiveFactory.OpenArchive(path);
            return archive.Entries
                .Where(e => !e.IsDirectory && e.Key is { Length: > 0 })
                .Select(e => (e.Key!, e.Size))
                .ToList();
        }
        catch
        {
            return isZip ? [] : SevenZipExtractor.TryList(path) ?? [];
        }
    }

    private static string CbzName(string path) =>
        System.IO.Path.ChangeExtension(System.IO.Path.GetFileName(path.Replace(Backslash, '/')), ".cbz");

    /// <summary>
    /// Keeps the <c>.pdf</c> extension rather than swapping it for <c>.cbz</c>, a PDF is placed as
    /// it is and read in place, never converted.
    /// </summary>
    private static string PdfName(string path) =>
        System.IO.Path.GetFileName(path.Replace(Backslash, '/'));
}
