using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Maki.Metadata;

internal static class SnapshotFile
{
    private const ulong Trailer = 0x2E444E4549584449; // "IDXIEND."
    private const int Alignment = 16;
    private const int StreamBufferSize = 64 * 1024;

    public static readonly string BuildIdentity =
        typeof(SnapshotFile).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    public static bool IsMappingEnabled => BitConverter.IsLittleEndian && MappingEnabled;

    public static void Save(string path, ulong magic, string key, Action<BinaryWriter> body)
    {
        using var temp = BeginSave(path, magic, key);
        body(temp.Writer);
        temp.Finish();
        temp.Commit(path);
    }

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
            finally { TryDelete(temp); }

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
            if (_finished) return;
            try
            {
                writer.Write(Trailer);
                writer.Flush();
                stream.Flush();
                _finished = true;
            }
            finally { CloseStreams(); }
        }

        public void Commit(string targetPath)
        {
            Finish();
            try
            {
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                       && ex is not FileNotFoundException && File.Exists(tempPath) && File.Exists(targetPath))
            {
                // Windows refuses to move over a file that is mapped, but lets it be deleted because
                // every mapping opens it with FileShare.Delete; the old mapping keeps reading.
                File.Delete(targetPath);
                File.Move(tempPath, targetPath);
            }

            _committed = true;
        }

        public void Detach() => _detached = true;

        private void CloseStreams()
        {
            if (_closed) return;
            _closed = true;
            try
            {
                writer.Dispose();
            }
            finally { stream.Dispose(); }
        }

        public void Dispose()
        {
            try
            {
                CloseStreams();
            }
            finally
            {
                if (!_committed && !_detached) TryDelete(tempPath);
            }
        }
    }

    internal enum PublishDecision
    {
        Publish,
        ReadTemp,
        Abandon,
    }

    public static T? PublishAndLoad<T>(
        TempSnapshotWriter temp, string path, object gate, Func<bool> isCurrent, Func<string, T?> load,
        ILogger logger, string name) where T : class =>
        PublishAndLoad(
            temp, path, gate, () => isCurrent() ? PublishDecision.Publish : PublishDecision.ReadTemp,
            load, logger, name, out _);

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

                    if (loaded is null) TryDelete(path);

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
            finally { TryDelete(temp.TempPath); }
        }

        return loaded;
    }

    private static readonly bool MappingEnabled = Environment.GetEnvironmentVariable("MAKI_SNAPSHOT_MMAP") != "0";

    public static T? Load<T>(string path, ulong magic, string key, Func<BinaryReader, T?> body) where T : class
    {
        if (!BitConverter.IsLittleEndian || !File.Exists(path)) return null;
        SnapshotMapping? mapping = null;
        if (MappingEnabled)
        {
            try
            {
                mapping = SnapshotMapping.Open(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }

        return mapping is null ? LoadCopy(path, magic, key, body) : LoadMapped(mapping, magic, key, body);
    }

    private static T? LoadCopy<T>(string path, ulong magic, string key, Func<BinaryReader, T?> body) where T : class
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (stream.Length < 16 || reader.ReadUInt64() != magic || reader.ReadString() != key) return null;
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
            if (stream.Length < 16 || reader.ReadUInt64() != magic || reader.ReadString() != key) return null;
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
            if (!keep) mapping.Dispose();
        }
    }

    private static void DeleteStaleTemps(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var stale in Directory.EnumerateFiles(folder, Path.GetFileName(path) + ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(stale) < cutoff) TryDelete(stale);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void WriteArrayHeader(BinaryWriter writer, int length)
    {
        writer.Write(length);
        writer.Flush();
        var stream = writer.BaseStream;
        var padding = Padding(stream.Position);
        for (var i = 0; i < padding; i++) stream.WriteByte(0);
    }

    public static void WriteArray<T>(BinaryWriter writer, ReadOnlySpan<T> values) where T : unmanaged
    {
        WriteArrayHeader(writer, values.Length);
        writer.BaseStream.Write(MemoryMarshal.AsBytes(values));
    }

    public static Column<T> ReadArray<T>(BinaryReader reader) where T : unmanaged
    {
        var length = ReadCount(reader);
        var stream = reader.BaseStream;
        var start = stream.Position + Padding(stream.Position);
        var bytes = (long)length * Unsafe.SizeOf<T>();
        if (start + bytes > stream.Length) throw new EndOfStreamException("The snapshot is shorter than its header says");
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
