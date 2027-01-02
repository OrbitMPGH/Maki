using System.Collections.Concurrent;
using System.IO.Compression;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Reading;
using Maki.Core.Storage;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Maki.Core.Import;

/// <summary>
/// Turns a <see cref="ComicSource"/> into a CBZ in the library. Nothing is ever removed from where
/// it came: a torrent keeps seeding, and an import folder is the user's own copy.
/// </summary>
public static class ComicSourceConverter
{
    /// <summary>Zip entries are separated with "/" by spec; a RAR written on Windows is not.</summary>
    private const char Backslash = (char)92;

    /// <summary>
    /// How many archives are decompressed at once, whatever the import's own concurrency. Each open
    /// LZMA or RAR decoder holds a window the size of the archive's dictionary: eight solid 7z files
    /// with a 256 MB dictionary measured 2,061 MB of heap repacked together.
    /// </summary>
    internal const int MaxConcurrentRepacks = 2;

    private static readonly BlockingCollection<(Action Work, TaskCompletionSource Done)> RepackQueue = new();

    private static int _repackLanesStarted;

    /// <summary>
    /// Runs <paramref name="work"/> on one of <see cref="MaxConcurrentRepacks"/> long-lived threads and
    /// waits for it. A semaphore alone is not enough: SharpCompress rents the window from the shared
    /// array pool, which parks a returned array in the returning thread's own slot, so eight pool
    /// threads taking turns two at a time still kept eight windows (2 GB) for up to a minute. On
    /// fixed threads the pool hands the same two back.
    /// </summary>
    internal static void RunOnRepackLane(Action work)
    {
        if (Interlocked.Exchange(ref _repackLanesStarted, 1) == 0)
        {
            for (var i = 0; i < MaxConcurrentRepacks; i++)
            {
                new Thread(RepackLane) { IsBackground = true, Name = "Maki archive repack" }.Start();
            }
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
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }
    }

    /// <summary>
    /// Writes <paramref name="source"/> to <paramref name="targetPath"/>, hardlinking instead of
    /// copying where the bytes can be shared. Returns how the file got there.
    /// </summary>
    public static FilePlacement Materialize(
        ComicSource source, string targetPath, bool useHardlinks = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        // A zip already is a CBZ container, so the file itself is what goes in the library and the
        // only thing that changes is the name it goes in under.
        if (source.IsReadyToPlace)
        {
            RefuseLocked(source);
            return FileLinker.Place(source.Path, targetPath, useHardlinks);
        }

        if (source.Entry is null && IsSameFile(source.Path, targetPath))
        {
            RepackOverOwnName(source, targetPath, ct);
            return FilePlacement.Copied;
        }

        Pack(source, targetPath, ct);
        return FilePlacement.Copied;
    }

    /// <summary>Throws for a zip whose pages need a password, which would sit in the library as a comic nobody can open.</summary>
    public static void RefuseLocked(ComicSource source)
    {
        if (source.Kind is ComicSourceKind.Cbz or ComicSourceKind.Zip && EncryptedArchive.IsEncryptedZip(source.Path))
        {
            throw EncryptedArchive.Exception(source.Path);
        }
    }

    /// <summary>
    /// Rebuilds a 7z, RAR or tar shipped under a ".cbz" name into a real CBZ under that name.
    /// Returns false when the file already is a zip, or is nothing this can name. Every reader in
    /// Maki opens a CBZ as a zip, so such a file links and then reads as having no pages.
    /// </summary>
    public static bool RepackMislabelled(string cbzPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ComicExtensionOf(cbzPath) is null)
        {
            return false;
        }

        var source = new ComicSource(
            Path.GetFileName(cbzPath), ComicSourceKind.Repack, cbzPath, new FileInfo(cbzPath).Length, []);
        RepackOverOwnName(source, cbzPath, ct);
        return true;
    }

    /// <summary>
    /// The original keeps its bytes under the extension that says what it is (".cb7", ".cbr",
    /// ".cbt"), and its name goes to the CBZ built from it. Put back if the build fails.
    /// </summary>
    private static void RepackOverOwnName(ComicSource source, string targetPath, CancellationToken ct)
    {
        var aside = AsideFor(source.Path)
            ?? throw new InvalidDataException($"{Path.GetFileName(source.Path)} is not an archive that can be repacked");
        if (File.Exists(aside))
        {
            throw new IOException($"{Path.GetFileName(aside)} already exists");
        }

        try
        {
            // The original keeps its name until the CBZ is built, so a cut-off costs at most two renames.
            Pack(source, targetPath, ct, beforePlace: () => File.Move(source.Path, aside));
        }
        catch
        {
            if (!File.Exists(source.Path) && File.Exists(aside))
            {
                File.Move(aside, source.Path);
            }

            throw;
        }
    }

    /// <summary>
    /// Where <see cref="Materialize"/> moves a mislabelled original before building the CBZ under its
    /// name, or null when it is nothing that can be repacked. Read without touching the file, so an
    /// import plan can name it in advance.
    /// </summary>
    public static string? AsideFor(string path) =>
        ComicExtensionOf(path) is { } extension ? Path.ChangeExtension(path, extension) : null;

    /// <summary>
    /// Off the leading bytes where there are any; an old-style tar has none, so SharpCompress's
    /// own autodetect, the one the scanner read it with, decides the rest.
    /// </summary>
    private static string? ComicExtensionOf(string path)
    {
        var format = ArchiveSignature.Detect(path);
        if (format != ArchiveSignature.Format.Unknown)
        {
            return ArchiveSignature.ComicExtension(format);
        }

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
        catch
        {
            return null;
        }
    }

    public static bool IsSameFile(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    /// <summary>
    /// Page names are carried over exactly, never renumbered: a compilation's chapter markers live
    /// in them ("... - c049 (v05) - p113 ...jpg") and renaming the pages would throw away the only
    /// record of which chapters the file holds. Images are stored uncompressed, as Maki's own
    /// downloads are — they are already compressed formats.
    /// </summary>
    private static void Pack(ComicSource source, string targetPath, CancellationToken ct, Action? beforePlace = null)
    {
        var partialPath = FileNameSanitizer.PartialPath(targetPath);
        IDisposable? scratchWorkspace = null;

        try
        {
            // One a killed run left: creating the archive refuses a name that is taken.
            File.Delete(partialPath);
            if (source.Kind == ComicSourceKind.LooseImages)
            {
                using var archive = ZipFile.Open(partialPath, ZipArchiveMode.Create);
                foreach (var file in (source.OwnFiles ?? Directory.GetFiles(source.Path))
                             .Where(IsKept)
                             .OrderBy(f => f, NaturalFileNameComparer.Instance))
                {
                    ct.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(
                        file, Path.GetFileName(file), CompressionLevel.NoCompression);
                }
            }
            else
            {
                // A nested archive has to come out to its own file first: SharpCompress reads
                // from a stream, and the RAR reader needs one it can seek. Prefer native 7-Zip
                // for 7z/RAR outer archives so their dictionary stays out of Maki's managed heap.
                var readFrom = source.Path;
                if (source.Entry is not null)
                {
                    if (SevenZipExtractor.TryExtractSingleEntry(
                            source.Path, source.Entry, targetPath, ct, out var extracted))
                    {
                        scratchWorkspace = extracted;
                        readFrom = extracted.ExtractedFilePath;
                    }
                    else
                    {
                        ExtractedEntryWorkspace? staged = null;
                        try
                        {
                            RunOnRepackLane(() => staged = ExtractEntry(source.Path, source.Entry, targetPath));
                        }
                        catch (Exception ex) when (SevenZipMayStillReadIt(ex, source.Path) &&
                            SevenZipExtractor.TryExtractSingleEntry(source.Path, source.Entry, targetPath, ct, out staged, anySize: true))
                        {
                        }

                        scratchWorkspace = staged;
                        readFrom = staged!.ExtractedFilePath;
                    }
                }

                // Prefer native 7-Zip for large compressed 7z and RAR archives; small archives,
                // stored RARs, plain zip slices and tars stay in-process, and any archive native
                // 7-Zip cannot handle falls back to SharpCompress. One SharpCompress cannot read goes
                // to 7-Zip whatever its size.
                if (!SevenZipExtractor.TryRepackImages(readFrom, partialPath, source.Slice, targetPath, ct))
                {
                    try
                    {
                        using var archive = ZipFile.Open(partialPath, ZipArchiveMode.Create);
                        RunOnRepackLane(() => CopyImages(readFrom, archive, source.Slice, ct));
                    }
                    catch (Exception ex) when (SevenZipMayStillReadIt(ex, readFrom))
                    {
                        File.Delete(partialPath);
                        if (!SevenZipExtractor.TryRepackImages(readFrom, partialPath, source.Slice, targetPath, ct, anySize: true))
                        {
                            throw;
                        }
                    }
                }
            }

            RefuseWithoutPages(partialPath, source);
            beforePlace?.Invoke();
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
            scratchWorkspace?.Dispose();
        }
    }

    /// <summary>Throws for a repack that copied no page: placed, it would replace a volume with an empty one.</summary>
    private static void RefuseWithoutPages(string packed, ComicSource source)
    {
        using var archive = ZipFile.OpenRead(packed);
        if (!archive.Entries.Any(e => CbzReader.IsImage(e.FullName)))
        {
            throw new InvalidDataException($"No pages of '{source.Name}' were found in {Path.GetFileName(source.Path)}");
        }
    }

    /// <summary>
    /// Opens an archive with the names <see cref="ComicSourceScanner"/> listed it by: a zip that does not say
    /// its names are UTF-8 is read as <see cref="LegacyText.OpenZip"/> reads it.
    /// </summary>
    private static IArchive OpenArchive(string path) =>
        ComicSourceScanner.IsZipContainer(path)
            ? ArchiveFactory.OpenArchive(path, ReaderOptions.ForFilePath with
            {
                ArchiveEncoding = new ArchiveEncoding { Forced = LegacyText.ZipNames }
            })
            : ArchiveFactory.OpenArchive(path);

    /// <summary>
    /// Whether an archive SharpCompress failed on is worth handing to 7-Zip: not one that is locked or expands
    /// too far, and not one 7-Zip had first and gave up on.
    /// </summary>
    private static bool SevenZipMayStillReadIt(Exception ex, string archivePath) =>
        ex is not (OperationCanceledException or FileNotFoundException) && !EncryptedArchive.Is(ex) && ex.Data[SizeLimitKey] is not true &&
        !SevenZipExtractor.ShouldUseNative(archivePath, ArchiveSignature.Detect(archivePath), out _, out _);

    private const string SizeLimitKey = "Maki.ArchiveSizeLimit";

    private static void CopyImages(string archivePath, ZipArchive target, string? slice = null, CancellationToken ct = default)
    {
        using var source = OpenArchive(archivePath);
        // Bounded as page conversion bounds the same untrusted input: a few MB of crafted archive
        // otherwise expanded into the series folder until the library volume was full.
        long expanded = 0;

        // A solid archive shares one compression window across its entries, so reaching the tenth
        // means decompressing the nine before it. Picking entries out of one by hand is quadratic
        // at best and unsupported at worst; the forward-only reader walks it once instead. Entries
        // then arrive in stored order rather than sorted, which the reader sorts by name anyway.
        if (source.IsSolid)
        {
            using var reader = source.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.Entry.IsDirectory || reader.Entry.Key is not { Length: > 0 } solidKey ||
                    !IsKept(solidKey) || !InSlice(solidKey, slice))
                {
                    continue;
                }

                using var writingSolid = Entry(target, WithoutSlice(solidKey, slice));
                using var readingSolid = reader.OpenEntryStream();
                CopyCapped(readingSolid, writingSolid, ArchiveHealthAnalyzer.MaxEntryBytes, ref expanded);
            }

            return;
        }

        foreach (var entry in source.Entries
                     .Where(e => !e.IsDirectory && e.Key is { Length: > 0 } key && IsKept(key)
                                 && InSlice(key, slice))
                     .OrderBy(e => e.Key, NaturalFileNameComparer.Instance))
        {
            ct.ThrowIfCancellationRequested();
            using var writing = Entry(target, WithoutSlice(entry.Key!, slice));
            using var reading = entry.OpenEntryStream();
            CopyCapped(reading, writing, ArchiveHealthAnalyzer.MaxEntryBytes, ref expanded);
        }
    }

    /// <summary>
    /// Copies one entry, throwing <see cref="InvalidDataException"/> (the comic then reads as unreadable)
    /// once it passes <paramref name="entryCap"/> or the archive's running total passes
    /// <see cref="ArchiveHealthAnalyzer.MaxExpandedBytes"/>.
    /// </summary>
    internal static void CopyCapped(Stream from, Stream to, long entryCap, ref long expanded)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long copied = 0;
            int read;
            while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
            {
                copied += read;
                expanded += read;
                if (copied > entryCap || expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
                {
                    throw new InvalidDataException("The archive expands past the import's size limit.") { Data = { [SizeLimitKey] = true } };
                }

                to.Write(buffer, 0, read);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>What a repack carries over: the pages, and the ComicInfo.xml someone wrote for them.</summary>
    internal static bool IsKept(string key) =>
        CbzReader.IsImage(key) ||
        string.Equals(Path.GetFileName(key.Replace(Backslash, '/')), "ComicInfo.xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a page belongs to the volume folder <paramref name="slice"/> names; any page when null.</summary>
    private static bool InSlice(string key, string? slice) =>
        slice is null || key.Replace(Backslash, '/').StartsWith(slice, StringComparison.Ordinal);

    /// <summary>The page's name inside its volume: the volume folder is the file now, so it is not repeated.</summary>
    private static string WithoutSlice(string key, string? slice) =>
        slice is null ? key : key.Replace(Backslash, '/')[slice.Length..];

    private static Stream Entry(ZipArchive target, string key) =>
        target.CreateEntry(key.Replace(Backslash, '/'), CompressionLevel.NoCompression).Open();

    /// <summary>
    /// The nested archive on its own, in the temp folder or, when that is memory or too small, beside the
    /// library: one volume pack can hold several gigabytes.
    /// </summary>
    internal static ExtractedEntryWorkspace ExtractEntry(string archivePath, string entryName, string targetPath)
    {
        using var source = OpenArchive(archivePath);
        var entry = source.Entries.FirstOrDefault(
            e => string.Equals(e.Key, entryName, StringComparison.Ordinal))
            ?? throw new FileNotFoundException($"'{entryName}' is no longer in {Path.GetFileName(archivePath)}");

        var workspace = StagingWorkspace.TryCreate(targetPath, Math.Max(0, entry.Size))
            ?? throw new IOException($"Not enough free disk space to unpack '{entryName}'");
        var scratch = Path.Combine(workspace.Directory, "nested.tmp");
        try
        {
            long expanded = 0;
            using var writing = File.Create(scratch);
            using var reading = entry.OpenEntryStream();
            CopyCapped(reading, writing, ArchiveHealthAnalyzer.MaxExpandedBytes, ref expanded);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }

        return new ExtractedEntryWorkspace(workspace, scratch);
    }
}
