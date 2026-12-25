using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata;

/// <summary>
/// A built in-memory index written to disk so a reload after an idle unload maps one file instead
/// of rebuilding from SQLite. Shared by the vector index, the catalogue indexes and the co-read graph.
///
/// <para>
/// A file is only ever read back under the exact key it was written with, and a key always carries
/// <see cref="BuildIdentity"/> or a number from <see cref="SnapshotFormats"/>, so a new release never
/// reads an older layout. Anything that does
/// not check out (wrong magic, wrong key, short, a missing trailer) reads as no snapshot, and the
/// caller rebuilds over it. Written to a temporary name and moved into place, so a reader never
/// sees half a file.
/// </para>
///
/// <para>
/// <see cref="Load"/> maps the file and every array comes back as a <see cref="Column{T}"/> over the
/// mapping, so the values are never copied onto the heap. Each array starts on a
/// <see cref="Alignment"/>-byte boundary of the file so those columns are aligned in memory too.
/// The file must never be written in place while mapped (on Linux that is a SIGBUS); it is only
/// ever replaced or deleted.
/// </para>
/// </summary>
internal static class SnapshotFile
{
    internal const ulong Trailer = 0x2E444E4549584449; // "IDXIEND."
    private const int Alignment = 16;
    private const int StreamBufferSize = 64 * 1024;

    /// <summary>Changes whenever this assembly is rebuilt.</summary>
    public static readonly string BuildIdentity =
        typeof(SnapshotFile).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    /// <summary>True when snapshots can be memory-mapped on this platform and configuration.</summary>
    public static bool IsMappingEnabled => BitConverter.IsLittleEndian && MappingEnabled;

    public static void Save(string path, ulong magic, string key, Action<BinaryWriter> body)
    {
        using var temp = BeginSave(path, magic, key);
        body(temp.Writer);
        temp.Finish();
        temp.Commit(path);
    }

    /// <summary>
    /// Opens a unique temporary snapshot file with header written, for a streamed cold build that
    /// writes sections incrementally and commits or deletes the file once complete.
    /// </summary>
    public static TempSnapshotWriter BeginSave(string path, ulong magic, string key)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        DeleteStaleTemps(path);
        FileStream? stream = null;
        BinaryWriter? writer = null;
        try
        {
            stream = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, StreamBufferSize);
            writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(magic);
            writer.Write(key);
            return new TempSnapshotWriter(temp, stream, writer);
        }
        catch
        {
            try
            {
                try
                {
                    writer?.Dispose();
                }
                finally
                {
                    stream?.Dispose();
                }
            }
            finally
            {
                TryDelete(temp);
            }

            throw;
        }
    }

    internal sealed class TempSnapshotWriter(string tempPath, FileStream stream, BinaryWriter writer) : IDisposable
    {
        private bool _closed;
        private bool _finished;
        private bool _committed;
        private bool _detached;

        public string TempPath => tempPath;

        public BinaryWriter Writer => writer;

        public void Finish()
        {
            if (_finished)
            {
                return;
            }

            try
            {
                writer.Write(Trailer);
                writer.Flush();
                stream.Flush();
                _finished = true;
            }
            finally
            {
                CloseStreams();
            }
        }

        public void Commit(string targetPath)
        {
            Finish();
            ReplaceFile(tempPath, targetPath);
            _committed = true;
        }

        /// <summary>Leaves temp-file deletion to the caller (e.g. after mapping an invalidated build).</summary>
        public void Detach() => _detached = true;

        private void CloseStreams()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            try
            {
                writer.Dispose();
            }
            finally
            {
                stream.Dispose();
            }
        }

        public void Dispose()
        {
            try
            {
                CloseStreams();
            }
            finally
            {
                if (!_committed && !_detached)
                {
                    TryDelete(tempPath);
                }
            }
        }
    }

    /// <summary>What a finished streamed build does with its file, decided under the caller's publish lock.</summary>
    internal enum PublishDecision
    {
        /// <summary>Commit the file over the snapshot and read it from there.</summary>
        Publish,

        /// <summary>The build was outdated while it ran: read the temp copy, then delete it.</summary>
        ReadTemp,

        /// <summary>Throw the build away without reading it.</summary>
        Abandon,
    }

    /// <summary>The same publish for a build that is either current or outdated, never abandoned.</summary>
    public static T? PublishAndLoad<T>(
        TempSnapshotWriter temp, string path, object gate, Func<bool> isCurrent, Func<string, T?> load,
        ILogger logger, string name) where T : class =>
        PublishAndLoad(
            temp, path, gate, () => isCurrent() ? PublishDecision.Publish : PublishDecision.ReadTemp,
            load, logger, name, out _);

    /// <summary>
    /// Publishes a finished streamed build and returns what <paramref name="load"/> read back, or null.
    /// Under <paramref name="gate"/> it commits <paramref name="temp"/> over <paramref name="path"/> and
    /// reads it from there, so a concurrent invalidation cannot delete the file first. A commit that fails
    /// (Windows refusing a move, a locked folder) reads the temp copy instead and deletes it, as does a
    /// build <paramref name="decide"/> calls outdated. A committed file that reads back as null or fails to read is deleted,
    /// so later loads do not reread and reject it.
    /// </summary>
    public static T? PublishAndLoad<T>(
        TempSnapshotWriter temp, string path, object gate, Func<PublishDecision> decide, Func<string, T?> load,
        ILogger logger, string name, out bool abandoned) where T : class
    {
        temp.Finish();
        abandoned = false;
        T? loaded = null;
        bool readFromTemp;
        lock (gate)
        {
            switch (decide())
            {
                case PublishDecision.Abandon:
                    abandoned = true;
                    return null;
                case PublishDecision.ReadTemp:
                    readFromTemp = true;
                    break;
                default:
                    try
                    {
                        temp.Commit(path);
                        readFromTemp = false;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogInformation(
                            ex, "Could not commit the {Snapshot} snapshot; reading the completed temp copy", name);
                        readFromTemp = true;
                        break;
                    }

                    try
                    {
                        loaded = load(path);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "The committed {Snapshot} snapshot could not be read back", name);
                    }

                    if (loaded is null)
                    {
                        TryDelete(path);
                    }

                    break;
            }
        }

        if (readFromTemp)
        {
            temp.Detach();
            try
            {
                loaded = load(temp.TempPath);
            }
            finally
            {
                TryDelete(temp.TempPath);
            }
        }

        return loaded;
    }

    /// <summary>
    /// <c>MAKI_SNAPSHOT_MMAP=0</c> reads snapshots onto the heap instead of mapping them, for a
    /// filesystem where a mapping misbehaves. A mapping that fails to open falls back the same way.
    /// </summary>
    private static readonly bool MappingEnabled = Environment.GetEnvironmentVariable("MAKI_SNAPSHOT_MMAP") != "0";

    /// <summary>What <paramref name="body"/> read, or null when there is no usable snapshot under <paramref name="key"/>.</summary>
    public static T? Load<T>(string path, ulong magic, string key, Func<BinaryReader, T?> body) where T : class
    {
        if (!BitConverter.IsLittleEndian || !File.Exists(path))
        {
            return null;
        }

        SnapshotMapping? mapping = null;
        if (MappingEnabled)
        {
            try
            {
                mapping = SnapshotMapping.Open(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
            }
        }

        return mapping is null ? LoadCopy(path, magic, key, body) : LoadMapped(mapping, magic, key, body);
    }

    /// <summary>
    /// A downloaded artifact through <paramref name="load"/>, or null when it cannot be used. Only bad
    /// content is deleted, so the next install repairs it. A file that could not be read just now may be
    /// fine, and one whose layout this build does not know (<paramref name="layoutIsKnown"/>) is still of
    /// use to the build that wrote it until an install replaces it.
    /// </summary>
    public static T? LoadDurable<T>(string path, string name, ILogger logger, Func<T?> load, Func<bool> layoutIsKnown) where T : class
    {
        try
        {
            if (load() is { } loaded)
            {
                return loaded;
            }

            if (!layoutIsKnown())
            {
                logger.LogWarning("Durable {Name} at {Path} has a layout this build does not know; waiting for the next install to replace it", name, path);
                return null;
            }

            logger.LogWarning("Durable {Name} at {Path} is damaged; deleting so next install repairs it", name, path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or OutOfMemoryException or (IOException and not EndOfStreamException))
        {
            logger.LogWarning(ex, "Could not read durable {Name} at {Path} for now; keeping it", name, path);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read durable {Name} at {Path}; deleting so next install repairs it", name, path);
        }

        TryDelete(path);
        return null;
    }

    /// <summary>
    /// Whether <paramref name="path"/> starts as a file written under <paramref name="magic"/> and
    /// <paramref name="key"/>, and with <paramref name="whole"/> also ends as one. Reads a few bytes, so
    /// damage in the middle only shows in <see cref="Load"/>. A file that cannot be opened right now gets
    /// the answer that changes nothing: whole to an installer that would fetch it again, and not known
    /// (<paramref name="whole"/> false) to <see cref="LoadDurable"/>, which would delete it.
    /// </summary>
    public static bool HasHeader(string path, ulong magic, string key, bool whole)
    {
        if (!BitConverter.IsLittleEndian || !File.Exists(path))
        {
            return false;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return whole;
        }

        using var _ = stream;
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (stream.Length < 16 || reader.ReadUInt64() != magic || reader.ReadString() != key)
            {
                return false;
            }

            if (!whole)
            {
                return true;
            }

            if (stream.Length - stream.Position < sizeof(ulong))
            {
                return false;
            }

            stream.Seek(-sizeof(ulong), SeekOrigin.End);
            return reader.ReadUInt64() == Trailer;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return false;
        }
    }

    private static T? LoadCopy<T>(string path, ulong magic, string key, Func<BinaryReader, T?> body) where T : class
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (stream.Length < 16 || reader.ReadUInt64() != magic || reader.ReadString() != key)
        {
            return null;
        }

        var value = body(reader);
        return value is not null && reader.ReadUInt64() == Trailer && stream.Position == stream.Length ? value : null;
    }

    private static T? LoadMapped<T>(SnapshotMapping mapping, ulong magic, string key, Func<BinaryReader, T?> body) where T : class
    {
        var keep = false;
        try
        {
            using var stream = mapping.CreateStream();
            using var reader = new SnapshotReader(stream, mapping);
            if (stream.Length < 16 || reader.ReadUInt64() != magic || reader.ReadString() != key)
            {
                return null;
            }

            var value = body(reader);
            if (value is not null && reader.ReadUInt64() == Trailer && stream.Position == stream.Length)
            {
                keep = reader.Mapped;
                return value;
            }

            return null;
        }
        finally
        {
            if (!keep)
            {
                mapping.Dispose();
            }
        }
    }

    /// <summary>Temp files a crashed save left behind. An hour old is well past any live save.</summary>
    private static void DeleteStaleTemps(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var stale in Directory.EnumerateFiles(folder, Path.GetFileName(path) + ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(stale) < cutoff)
                {
                    TryDelete(stale);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// True when <paramref name="durablePath"/> should be preferred over <paramref name="legacyDbPath"/>.
    /// If a user downgraded to an older release that installed a newer legacy <c>.db</c> while leaving
    /// an older durable file behind, the newer legacy file wins instead of being shadowed.
    /// </summary>
    public static bool PreferDurable(string durablePath, string legacyDbPath)
    {
        if (!File.Exists(durablePath))
        {
            return false;
        }

        if (!File.Exists(legacyDbPath))
        {
            return true;
        }

        return File.GetLastWriteTimeUtc(durablePath) >= File.GetLastWriteTimeUtc(legacyDbPath);
    }

    /// <summary>
    /// Atomically replaces <paramref name="targetPath"/> with <paramref name="sourcePath"/>,
    /// handling Windows' refusal to move over a currently memory-mapped file (opened with
    /// <see cref="FileShare.Delete"/> so rename-aside then move succeeds while old mappings keep
    /// reading, and restores the previous target if the move fails).
    /// </summary>
    public static void ReplaceFile(string sourcePath, string targetPath)
    {
        try
        {
            File.Move(sourcePath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                   && ex is not FileNotFoundException && File.Exists(sourcePath) && File.Exists(targetPath))
        {
            var backup = $"{targetPath}.{Guid.NewGuid():N}.old";
            try
            {
                File.Move(targetPath, backup);
            }
            catch (Exception moveEx) when (moveEx is UnauthorizedAccessException or IOException)
            {
                // Some filesystems disallow renaming an open mapped file but allow delete-on-close.
                File.Delete(targetPath);
                File.Move(sourcePath, targetPath);
                return;
            }

            try
            {
                File.Move(sourcePath, targetPath);
            }
            catch
            {
                try
                {
                    if (!File.Exists(targetPath) && File.Exists(backup))
                    {
                        File.Move(backup, targetPath);
                    }
                }
                catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException)
                {
                }

                throw;
            }

            TryDelete(backup);
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void WriteArrayHeader(BinaryWriter writer, int length)
    {
        writer.Write(length);
        writer.Flush();
        var stream = writer.BaseStream;
        var padding = Padding(stream.Position);
        for (var i = 0; i < padding; i++)
        {
            stream.WriteByte(0);
        }
    }

    public static void WriteArray<T>(BinaryWriter writer, ReadOnlySpan<T> values) where T : unmanaged
    {
        WriteArrayHeader(writer, values.Length);
        writer.BaseStream.Write(MemoryMarshal.AsBytes(values));
    }

    /// <summary>
    /// The next array: a slice of the mapping when <paramref name="reader"/> came from
    /// <see cref="Load"/>, a heap copy for any other stream.
    /// </summary>
    public static Column<T> ReadArray<T>(BinaryReader reader) where T : unmanaged
    {
        var length = ReadCount(reader);
        var stream = reader.BaseStream;
        var start = stream.Position + Padding(stream.Position);
        var bytes = (long)length * Unsafe.SizeOf<T>();
        if (start + bytes > stream.Length)
        {
            throw new EndOfStreamException("The snapshot is shorter than its header says");
        }

        stream.Position = start;
        if (length > 0 && reader is SnapshotReader mapped)
        {
            stream.Position = start + bytes;
            return mapped.Column<T>(start, length);
        }

        var values = new T[length];
        stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    public static int ReadCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        return count >= 0 ? count : throw new InvalidDataException("Negative length in a snapshot");
    }

    private static int Padding(long position) => (int)((Alignment - position % Alignment) % Alignment);

    private sealed unsafe class SnapshotReader(UnmanagedMemoryStream stream, SnapshotMapping mapping)
        : BinaryReader(stream, Encoding.UTF8, leaveOpen: true)
    {
        public bool Mapped { get; private set; }

        public Column<T> Column<T>(long offset, int length) where T : unmanaged
        {
            Mapped = true;
            return new Column<T>(mapping, (T*)(mapping.Pointer + offset), length);
        }
    }
}
