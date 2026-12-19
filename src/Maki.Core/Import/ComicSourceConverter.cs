using Maki.Core.Reading;
using Maki.Core.Storage;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace Maki.Core.Import;

/// <summary>Turns a <see cref="ComicSource"/> into a CBZ in the library without removing the source.</summary>
public static class ComicSourceConverter
{
    // Cap concurrent managed repacks: each LZMA/RAR decoder holds a dictionary window on the ArrayPool.
    internal const int MaxConcurrentRepacks = 2;

    private static readonly BlockingCollection<(Action Work, TaskCompletionSource Done)> RepackQueue = new();
    private static int _repackLanesStarted;

    // Runs on fixed threads so ArrayPool reuses the same two dictionary slots instead of retaining one per pool thread.
    internal static void RunOnRepackLane(Action work)
    {
        if (Interlocked.Exchange(ref _repackLanesStarted, 1) == 0)
        {
            for (var i = 0; i < MaxConcurrentRepacks; i++)
                new Thread(RepackLane) { IsBackground = true, Name = "Maki archive repack" }.Start();
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RepackQueue.Add((work, done));
        done.Task.GetAwaiter().GetResult();
    }

    private static void RepackLane()
    {
        foreach (var (work, done) in RepackQueue.GetConsumingEnumerable())
        {
            try
            {
                work();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }
    }

    public static FilePlacement Materialize(
        ComicSource source, string targetPath, bool useHardlinks = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        if (source.IsReadyToPlace)
            return FileLinker.Place(source.Path, targetPath, useHardlinks);

        if (source.Entry is null && IsSameFile(source.Path, targetPath))
        {
            RepackOverOwnName(source, targetPath, ct);
            return FilePlacement.Copied;
        }

        Pack(source, targetPath, ct);
        return FilePlacement.Copied;
    }

    public static bool RepackMislabelled(string cbzPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ComicExtensionOf(cbzPath) is null) return false;

        var source = new ComicSource(Path.GetFileName(cbzPath), ComicSourceKind.Repack, cbzPath, new FileInfo(cbzPath).Length, []);
        RepackOverOwnName(source, cbzPath, ct);
        return true;
    }

    // Moves the mislabelled original aside under its true extension and restores it if repacking fails.
    private static void RepackOverOwnName(ComicSource source, string targetPath, CancellationToken ct)
    {
        var aside = AsideFor(source.Path)
            ?? throw new InvalidDataException($"{Path.GetFileName(source.Path)} is not an archive that can be repacked");
        if (File.Exists(aside)) throw new IOException($"{Path.GetFileName(aside)} already exists");

        File.Move(source.Path, aside);
        try { Pack(source with { Path = aside }, targetPath, ct); }
        catch
        {
            if (!File.Exists(source.Path)) File.Move(aside, source.Path);
            throw;
        }
    }

    public static string? AsideFor(string path) =>
        ComicExtensionOf(path) is { } extension ? Path.ChangeExtension(path, extension) : null;

    private static string? ComicExtensionOf(string path)
    {
        var format = ArchiveSignature.Detect(path);
        if (format != ArchiveSignature.Format.Unknown)
            return ArchiveSignature.ComicExtension(format);

        try
        {
            using var archive = ArchiveFactory.OpenArchive(path);
            return archive.Type switch
            {
                ArchiveType.SevenZip => ".cb7",
                ArchiveType.Rar => ".cbr",
                ArchiveType.Tar => ".cbt",
                _ => null
            };
        }
        catch { return null; }
    }

    public static bool IsSameFile(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // Preserves page names (compilation chapter markers live in them) and stores images uncompressed.
    private static void Pack(ComicSource source, string targetPath, CancellationToken ct)
    {
        var partialPath = targetPath + ".partial";
        string? scratch = null;
        ExtractedEntryWorkspace? scratchWorkspace = null;

        try
        {
            if (source.Kind == ComicSourceKind.LooseImages)
            {
                using var archive = ZipFile.Open(partialPath, ZipArchiveMode.Create);
                foreach (var file in Directory.GetFiles(source.Path)
                             .Where(CbzReader.IsImage)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.NoCompression);
                }
            }
            else
            {
                var readFrom = source.Path;
                if (source.Entry is not null)
                {
                    if (SevenZipExtractor.TryExtractSingleEntry(source.Path, source.Entry, targetPath, ct, out var extracted))
                    {
                        scratchWorkspace = extracted;
                        readFrom = extracted.ExtractedFilePath;
                    }
                    else
                    {
                        RunOnRepackLane(() => scratch = ExtractToTemp(source.Path, source.Entry));
                        readFrom = scratch!;
                    }
                }

                if (!SevenZipExtractor.TryRepackImages(readFrom, partialPath, source.Slice, targetPath, ct))
                {
                    using var archive = ZipFile.Open(partialPath, ZipArchiveMode.Create);
                    RunOnRepackLane(() => CopyImages(readFrom, archive, source.Slice, ct));
                }
            }

            File.Move(partialPath, targetPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(partialPath)) File.Delete(partialPath);
            throw;
        }
        finally
        {
            if (scratch is not null && File.Exists(scratch)) File.Delete(scratch);
            scratchWorkspace?.Dispose();
        }
    }

    private static void CopyImages(string archivePath, ZipArchive target, string? slice = null, CancellationToken ct = default)
    {
        using var source = ArchiveFactory.OpenArchive(archivePath);
        long expanded = 0;

        // Solid archives share one compression window, so walk once via forward-only reader instead of random access.
        if (source.IsSolid)
        {
            using var reader = source.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.Entry.IsDirectory || reader.Entry.Key is not { Length: > 0 } key ||
                    !CbzReader.IsImage(key) || !InSlice(key, slice))
                    continue;

                using var reading = reader.OpenEntryStream();
                WriteEntry(target, key, slice, reading, ref expanded);
            }

            return;
        }

        foreach (var entry in source.Entries
                     .Where(e => !e.IsDirectory && e.Key is { Length: > 0 } key && CbzReader.IsImage(key) && InSlice(key, slice))
                     .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            using var reading = entry.OpenEntryStream();
            WriteEntry(target, entry.Key!, slice, reading, ref expanded);
        }
    }

    private static void WriteEntry(ZipArchive target, string key, string? slice, Stream reading, ref long expanded)
    {
        var normalized = key.Replace('\\', '/');
        var name = slice is null ? normalized : normalized[slice.Length..];
        using var writing = target.CreateEntry(name, CompressionLevel.NoCompression).Open();
        CopyCapped(reading, writing, ArchiveHealthAnalyzer.MaxEntryBytes, ref expanded);
    }

    internal static void CopyCapped(Stream from, Stream to, long entryCap, ref long expanded)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long copied = 0;
            int read;
            while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
            {
                copied += read;
                expanded += read;
                if (copied > entryCap || expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
                    throw new InvalidDataException("The archive expands past the import's size limit.");
                to.Write(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool InSlice(string key, string? slice) =>
        slice is null || key.Replace('\\', '/').StartsWith(slice, StringComparison.Ordinal);

    private static string ExtractToTemp(string archivePath, string entryName)
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"maki-import-{Guid.NewGuid():N}{Path.GetExtension(entryName)}");
        using var source = ArchiveFactory.OpenArchive(archivePath);
        var entry = source.Entries.FirstOrDefault(e => string.Equals(e.Key, entryName, StringComparison.Ordinal))
            ?? throw new FileNotFoundException($"'{entryName}' is no longer in {Path.GetFileName(archivePath)}");

        try
        {
            long expanded = 0;
            using var writing = File.Create(scratch);
            using var reading = entry.OpenEntryStream();
            CopyCapped(reading, writing, ArchiveHealthAnalyzer.MaxExpandedBytes, ref expanded);
        }
        catch
        {
            File.Delete(scratch);
            throw;
        }

        return scratch;
    }
}
