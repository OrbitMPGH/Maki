using System.Buffers;
using System.IO.Compression;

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
        $"{(index + 1).ToString(new string('0', Math.Max(3, count.ToString().Length)))}{Path.GetExtension(sourcePath)}";

    /// <summary>
    /// Packages ordered page files plus ComicInfo.xml into a CBZ at <paramref name="targetPath"/>.
    /// Images are stored uncompressed — they are already compressed formats.
    /// Writes to a .partial file and moves into place so a crash never leaves a torn archive.
    /// </summary>
    public static void Package(IReadOnlyList<string> pageFiles, string comicInfoXml, string targetPath)
    {
        var partialPath = $"{targetPath}.{Guid.NewGuid():N}.partial";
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

                for (var i = 0; i < pageFiles.Count; i++)
                {
                    var sourcePath = pageFiles[i];
                    using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 0, FileOptions.SequentialScan);
                    var entry = archive.CreateEntry(EntryName(i, pageFiles.Count, sourcePath), CompressionLevel.NoCompression);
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
