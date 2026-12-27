using System.Buffers;
using System.IO.Compression;
using Maki.Core.ComicInfo;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Reading;
using Maki.Core.Storage;

namespace Maki.Core.Download;

public static class CbzPackager
{
    private const int CopyBufferSize = 65536;

    /// <summary>
    /// The archive name of page <paramref name="index"/> of <paramref name="count"/>. Padded past three digits
    /// only when the chapter needs it, so entry names still sort in page order in a reader that compares
    /// them as plain text.
    /// </summary>
    public static string EntryName(int index, int count, string sourcePath) =>
        EntryName(index, FormatForCount(count), sourcePath);

    private static string EntryName(int index, string format, string sourcePath) =>
        $"{(index + 1).ToString(format)}{Path.GetExtension(sourcePath)}";

    private static string FormatForCount(int count) => count switch
    {
        < 1000 => "D3",
        < 10000 => "D4",
        < 100000 => "D5",
        _ => $"D{count.ToString().Length}"
    };

    /// <summary>
    /// Writes the pages of several archives, one after another, as one CBZ at <paramref name="targetPath"/>.
    /// The page bytes are copied as they are. An archive without pages, or a page that comes out shorter
    /// than its archive says, throws <see cref="InvalidDataException"/> and leaves nothing behind.
    /// </summary>
    /// <param name="comicInfo">The new ComicInfo.xml, given the page count and which pages are wide.</param>
    /// <returns>How many pages each archive gave.</returns>
    public static IReadOnlyList<int> Join(
        IReadOnlyList<string> archivePaths, Func<int, IReadOnlyList<bool>, string> comicInfo, string targetPath)
    {
        var partialPath = FileNameSanitizer.PartialPath(targetPath, $".{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var archives = new List<ZipArchive>();
        try
        {
            var pagesOf = new List<List<ZipArchiveEntry>>();
            var wide = new List<bool>();
            foreach (var path in archivePaths)
            {
                var archive = LegacyText.OpenZip(path);
                archives.Add(archive);
                // The entries themselves, in PageNames' order: two can share a name, which a lookup by name mixes up.
                var pages = archive.Entries.Where(e => CbzReader.IsImage(e.FullName))
                    .OrderBy(e => e.FullName, NaturalFileNameComparer.Instance).ToList();
                if (pages.Count == 0)
                {
                    throw new InvalidDataException($"{Path.GetFileName(path)} has no pages");
                }

                pagesOf.Add(pages);
                wide.AddRange(ComicInfoPages.WideFromArchive(archive, [.. pages.Select(e => e.FullName)]));
            }

            var total = pagesOf.Sum(p => p.Count);
            FaultPoints.Step("fs:join-write:before");
            using (var zipStream = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize))
            using (var joined = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(joined.CreateEntry("ComicInfo.xml", CompressionLevel.Optimal).Open()))
                {
                    writer.Write(comicInfo(total, wide));
                }

                var entryFormat = FormatForCount(total);
                var at = 0;
                for (var i = 0; i < archives.Count; i++)
                {
                    foreach (var page in pagesOf[i])
                    {
                        var entry = joined.CreateEntry(EntryName(at++, entryFormat, page.FullName), CompressionLevel.NoCompression);
                        entry.LastWriteTime = page.LastWriteTime;
                        entry.ExternalAttributes = page.ExternalAttributes;
                        using var input = page.Open();
                        using var output = entry.Open();
                        if (CopyCounted(input, output) != page.Length)
                        {
                            throw new InvalidDataException($"{page.FullName} in {Path.GetFileName(archivePaths[i])} is cut short");
                        }
                    }
                }
            }

            FaultPoints.Step("fs:join-commit:before");
            File.Move(partialPath, targetPath, overwrite: true);
            FaultPoints.Step("fs:join-commit:after");
            return [.. pagesOf.Select(p => p.Count)];
        }
        catch
        {
            if (File.Exists(partialPath))
            {
                File.Delete(partialPath);
            }

            throw;
        }
        finally
        {
            foreach (var archive in archives)
            {
                archive.Dispose();
            }
        }
    }

    private static long CopyCounted(Stream input, Stream output)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            long copied = 0;
            int read;
            while ((read = input.Read(buffer, 0, CopyBufferSize)) > 0)
            {
                output.Write(buffer, 0, read);
                copied += read;
            }

            return copied;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Packages ordered page files plus ComicInfo.xml into a CBZ at <paramref name="targetPath"/>.
    /// Images are stored uncompressed — they are already compressed formats.
    /// Writes to a .partial file and moves into place so a crash never leaves a torn archive.
    /// </summary>
    public static void Package(IReadOnlyList<string> pageFiles, string comicInfoXml, string targetPath)
    {
        var partialPath = FileNameSanitizer.PartialPath(targetPath, $".{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        var copyBuffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using (var zipStream = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                var comicInfo = archive.CreateEntry("ComicInfo.xml", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(comicInfo.Open()))
                {
                    writer.Write(comicInfoXml);
                }

                var entryFormat = FormatForCount(pageFiles.Count);
                for (var i = 0; i < pageFiles.Count; i++)
                {
                    var sourcePath = pageFiles[i];
                    using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 0, FileOptions.SequentialScan);
                    var entry = archive.CreateEntry(EntryName(i, entryFormat, sourcePath), CompressionLevel.NoCompression);
                    var lastWrite = File.GetLastWriteTime(input.SafeFileHandle);
                    entry.LastWriteTime = lastWrite.Year is < 1980 or > 2107
                        ? new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero)
                        : lastWrite;
                    if (!OperatingSystem.IsWindows())
                    {
                        entry.ExternalAttributes = (int)File.GetUnixFileMode(input.SafeFileHandle) << 16;
                    }

                    using var output = entry.Open();
                    int read;
                    while ((read = input.Read(copyBuffer, 0, CopyBufferSize)) > 0)
                    {
                        output.Write(copyBuffer, 0, read);
                    }
                }
            }

            File.Move(partialPath, targetPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(partialPath))
            {
                File.Delete(partialPath);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
        }
    }
}
