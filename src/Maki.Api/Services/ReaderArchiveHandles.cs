using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Maki.Api.Services;

public sealed class ReaderArchiveHandles(TimeProvider? time = null) {
    public const int Capacity = 32;
    public const int StoredReadsAtOnce = 4;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Handle> _handles = new(StringComparer.Ordinal);
    private int _parses;
    internal int Parses => Volatile.Read(ref _parses);
    internal int Count => _handles.Count;
    private int _storedReads;
    internal int StoredReads => Volatile.Read(ref _storedReads);
    public async Task<MemoryStream?> ReadPageAsync(string path, string entryName, CancellationToken ct) {
        if (_handles.TryGetValue(path, out var handle) && handle.Stored is { } index &&
            index.Entries.TryGetValue(entryName, out var stored)) {
            handle.LastUsed = _time.GetTimestamp();
            Sweep();
            MemoryStream? page;
            await handle.StoredGate.WaitAsync(ct);
            try { page = ReadStored(path, index, stored, ct); } catch (IOException) {
                // A share dropping mid-read: the archive path below answers it as it always has.
                page = null;
            } finally { handle.StoredGate.Release(); }
            if (page is not null) {
                Interlocked.Increment(ref _storedReads);
                return page;
            }
        }
        return await WithArchiveAsync(path, archive => CbzReader.ReadEntry(archive, entryName), ct);
    }

    private static MemoryStream? ReadStored(string path, StoredIndex index, StoredEntry entry, CancellationToken ct) {
        if (entry.Length > CbzReader.MaxEntryBytes) return null;
        SafeFileHandle file;
        try {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.SequentialScan);
        } catch (IOException) { return null; }
        using (file) {
            if (RandomAccess.GetLength(file) != index.Length || File.GetLastWriteTimeUtc(file) != index.Written) return null;
            var offset = Volatile.Read(ref entry.DataOffset);
            if (offset < 0) {
                offset = DataOffset(file, entry, index.Length);
                if (offset < 0) return null;
                Volatile.Write(ref entry.DataOffset, offset);
            }
            var copy = PooledStreams.Get("page", entry.Length is > 0 and < int.MaxValue ? entry.Length : 0);
            var chunk = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max(entry.Length, 1), 64 * 1024));
            try {
                var done = 0L;
                while (done < entry.Length) {
                    ct.ThrowIfCancellationRequested();
                    var want = (int)Math.Min(chunk.Length, entry.Length - done);
                    var read = RandomAccess.Read(file, chunk.AsSpan(0, want), offset + done);
                    if (read <= 0) {
                        copy.Dispose();
                        return null;
                    }
                    copy.Write(chunk, 0, read);
                    done += read;
                }
            } catch {
                copy.Dispose();
                throw;
            } finally { ArrayPool<byte>.Shared.Return(chunk); }
            copy.Position = 0;
            return copy;
        }
    }

    private static long DataOffset(SafeFileHandle file, StoredEntry entry, long length) {
        Span<byte> header = stackalloc byte[30];
        if (entry.HeaderOffset + header.Length > length ||
            RandomAccess.Read(file, header, entry.HeaderOffset) != header.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034b50 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(8, 2)) != 0 ||
            (BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2)) & 1) != 0)
            return -1;
        var data = entry.HeaderOffset + 30 + BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(26, 2)) +
                   BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(28, 2));
        return data + entry.Length <= length ? data : -1;
    }

    public Task<List<PageEntry>?> PageEntriesAsync(string path, CancellationToken ct) =>
        WithArchiveAsync(path, CbzReader.PageEntries, ct);
    public Task<T?> ReadArchiveAsync<T>(string path, Func<ZipArchive, T?> read, CancellationToken ct)
        where T : class => WithArchiveAsync(path, read, ct);
    public void Invalidate(string path) => _handles.TryRemove(path, out _);
    private async Task<T?> WithArchiveAsync<T>(string path, Func<ZipArchive, T?> read, CancellationToken ct)
        where T : class {
        var handle = _handles.GetOrAdd(path, _ => new Handle());
        handle.LastUsed = _time.GetTimestamp();
        Sweep();
        await handle.Gate.WaitAsync(ct);
        try {
            var archive = handle.Attach(path, this);
            return archive is null ? null : read(archive);
        } catch (IOException) {
            // Replaced or held by a writer between resolving the slice and opening it: the same
            // "not readable" outcome as a bad entry, so the caller answers 404 rather than 500.
            return null;
        } finally {
            handle.Park();
            handle.Gate.Release();
        }
    }

    private void Sweep() {
        foreach (var (path, handle) in _handles)
            if (_time.GetElapsedTime(handle.LastUsed) > IdleTimeout)
                _handles.TryRemove(new KeyValuePair<string, Handle>(path, handle));
        var excess = _handles.Count - Capacity;
        if (excess <= 0) return;
        // ToArray copies under the dictionary's locks. Sorting the live dictionary sized its buffer
        // from one Count and filled it later, so a concurrent add or remove threw out of a page read.
        foreach (var entry in _handles.ToArray().OrderBy(kv => kv.Value.LastUsed).Take(excess)) _handles.TryRemove(entry);
    }

    private sealed class Handle {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long LastUsed;
        public volatile StoredIndex? Stored;
        public readonly SemaphoreSlim StoredGate = new(StoredReadsAtOnce, StoredReadsAtOnce);
        private ZipArchive? _archive;
        private ParkedFileStream? _stream;
        private long _length;
        private DateTime _written;
        public ZipArchive? Attach(string path, ReaderArchiveHandles owner) {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            try {
                var length = RandomAccess.GetLength(file.SafeFileHandle);
                var written = File.GetLastWriteTimeUtc(file.SafeFileHandle);
                if (_archive is not null && _stream is not null && length == _length && written == _written) {
                    _stream.Attach(file);
                    return _archive;
                }
                _archive = null;
                _stream = null;
                Stored = null;
                var stream = new ParkedFileStream(file, length);
                Interlocked.Increment(ref owner._parses);
                ZipArchive archive;
                try { archive = new ZipArchive(stream, ZipArchiveMode.Read); } catch (InvalidDataException) {
                    // A corrupt central directory, same "not readable" outcome as a bad entry.
                    stream.Park();
                    return null;
                }
                (_archive, _stream, _length, _written) = (archive, stream, length, written);
                Stored = StoredIndex.Read(file.SafeFileHandle, archive, length, written);
                return archive;
            } catch {
                file.Dispose();
                throw;
            }
        }
        public void Park() => _stream?.Park();
    }

    private sealed class StoredEntry(long headerOffset, long length) {
        public readonly long HeaderOffset = headerOffset;
        public readonly long Length = length;
        public long DataOffset = -1;
    }

    private sealed class StoredIndex(long length, DateTime written, Dictionary<string, StoredEntry> entries) {
        private const int MaxDirectoryBytes = 4 * 1024 * 1024;
        public readonly long Length = length;
        public readonly DateTime Written = written;
        public readonly Dictionary<string, StoredEntry> Entries = entries;
        public static StoredIndex? Read(SafeFileHandle file, ZipArchive archive, long length, DateTime written) {
            try {
                var records = CentralDirectory(file, length);
                var entries = archive.Entries;
                if (records is null || records.Count != entries.Count) return null;
                var stored = new Dictionary<string, StoredEntry>(StringComparer.Ordinal);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < records.Count; i++) {
                    var (method, flags, compressed, size, header, disk) = records[i];
                    var entry = entries[i];
                    if (entry.CompressedLength != compressed || entry.Length != size) return null;
                    // Method 0, not encrypted, starting on the first disk: the bytes there are the page.
                    // A name seen twice is left to the archive, which decides which one GetEntry answers.
                    if (!seen.Add(entry.FullName)) stored.Remove(entry.FullName);
                    else if (method == 0 && (flags & 1) == 0 && compressed == size && disk == 0) stored[entry.FullName] = new StoredEntry(header, size);
                }
                return stored.Count == 0 ? null : new StoredIndex(length, written, stored);
            } catch (Exception e) when (e is IOException or ArgumentException or InvalidDataException) { return null; }
        }
        private static List<(int Method, int Flags, long Compressed, long Size, long Header, long Disk)>? CentralDirectory(SafeFileHandle file, long length) {
            const int eocdSize = 22;
            if (length < eocdSize) return null;
            var tailLength = (int)Math.Min(length, eocdSize + ushort.MaxValue + 20);
            var tail = ArrayPool<byte>.Shared.Rent(tailLength);
            try { return CentralDirectory(file, length, tail.AsSpan(0, tailLength)); } finally { ArrayPool<byte>.Shared.Return(tail); }
        }
        private static List<(int Method, int Flags, long Compressed, long Size, long Header, long Disk)>? CentralDirectory(SafeFileHandle file, long length, Span<byte> tail) {
            const int eocdSize = 22;
            var tailLength = tail.Length;
            if (RandomAccess.Read(file, tail, length - tailLength) != tailLength) return null;
            var eocd = -1;
            for (var i = tailLength - eocdSize; i >= 0; i--)
                if (BinaryPrimitives.ReadUInt32LittleEndian(tail[i..]) == 0x06054b50) {
                    eocd = i;
                    break;
                }
            if (eocd < 0) return null;
            long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(eocd + 10));
            long size = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(eocd + 12));
            long start = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(eocd + 16));
            if (count == ushort.MaxValue || size == uint.MaxValue || start == uint.MaxValue) {
                // Zip64: the locator sits just before the record above and names the real one.
                var locator = eocd - 20;
                if (locator < 0 || BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(locator)) != 0x07064b50) return null;
                var at = BinaryPrimitives.ReadInt64LittleEndian(tail.Slice(locator + 8));
                var record = new byte[56];
                if (at < 0 || at + record.Length > length || RandomAccess.Read(file, record, at) != record.Length ||
                    BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06064b50)
                    return null;
                count = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(32));
                size = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(40));
                start = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(48));
            }
            // A CBZ's directory is a few tens of KB; past this the archive keeps every read to itself.
            if (count < 0 || size < 0 || start < 0 || start + size > length || size > MaxDirectoryBytes || count > size / 46)
                return null;
            var directory = ArrayPool<byte>.Shared.Rent((int)size);
            try {
                return size == 0 || RandomAccess.Read(file, directory.AsSpan(0, (int)size), start) == size
                    ? Records(directory.AsSpan(0, (int)size), count)
                    : null;
            } finally { ArrayPool<byte>.Shared.Return(directory); }
        }
        private static List<(int Method, int Flags, long Compressed, long Size, long Header, long Disk)>? Records(ReadOnlySpan<byte> directory, long count) {
            var records = new List<(int, int, long, long, long, long)>((int)count);
            var position = 0;
            while (records.Count < count) {
                var span = directory[position..];
                if (span.Length < 46 || BinaryPrimitives.ReadUInt32LittleEndian(span) != 0x02014b50) return null;
                int flags = BinaryPrimitives.ReadUInt16LittleEndian(span[8..]);
                int method = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);
                long compressed = BinaryPrimitives.ReadUInt32LittleEndian(span[20..]);
                long uncompressed = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
                int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[28..]);
                int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(span[30..]);
                int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(span[32..]);
                long header = BinaryPrimitives.ReadUInt32LittleEndian(span[42..]);
                long disk = BinaryPrimitives.ReadUInt16LittleEndian(span[34..]);
                var recordLength = 46 + nameLength + extraLength + commentLength;
                if (span.Length < recordLength) return null;
                if (uncompressed == uint.MaxValue || compressed == uint.MaxValue || header == uint.MaxValue || disk == ushort.MaxValue) {
                    // Zip64 extra field: the 64-bit values follow, in this order, for each field that overflowed.
                    var extra = span.Slice(46 + nameLength, extraLength);
                    var found = false;
                    while (extra.Length >= 4) {
                        int id = BinaryPrimitives.ReadUInt16LittleEndian(extra);
                        int dataLength = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
                        if (extra.Length < 4 + dataLength) return null;
                        if (id == 1) {
                            var data = extra.Slice(4, dataLength);
                            if (uncompressed == uint.MaxValue) {
                                if (data.Length < 8) return null;
                                uncompressed = BinaryPrimitives.ReadInt64LittleEndian(data);
                                data = data[8..];
                            }
                            if (compressed == uint.MaxValue) {
                                if (data.Length < 8) return null;
                                compressed = BinaryPrimitives.ReadInt64LittleEndian(data);
                                data = data[8..];
                            }
                            if (header == uint.MaxValue) {
                                if (data.Length < 8) return null;
                                header = BinaryPrimitives.ReadInt64LittleEndian(data);
                                data = data[8..];
                            }
                            if (disk == ushort.MaxValue) {
                                if (data.Length < 4) return null;
                                disk = BinaryPrimitives.ReadUInt32LittleEndian(data);
                            }
                            found = true;
                            break;
                        }
                        extra = extra[(4 + dataLength)..];
                    }
                    if (!found) return null;
                }
                records.Add((method, flags, compressed, uncompressed, header, disk));
                position += recordLength;
            }
            return records;
        }
    }

    private sealed class ParkedFileStream(FileStream file, long length) : Stream {
        private FileStream? _file = file;
        private long _position;
        public void Attach(FileStream file) => _file = file;
        public void Park() {
            _file?.Dispose();
            _file = null;
        }
        private FileStream Open => _file ?? throw new InvalidOperationException("Archive read while parked");
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) {
            var open = Open;
            open.Position = _position;
            var read = open.Read(buffer);
            _position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) {
            var target = origin switch {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            // Same as FileStream, which ZipArchive relies on to reject a file too short to be a zip.
            if (target < 0) throw new IOException("An attempt was made to move the position before the beginning of the stream.");
            return _position = target;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) {
            if (disposing) Park();
            base.Dispose(disposing);
        }
    }
}
