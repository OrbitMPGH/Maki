using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using ZstdSharp;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Reads a Debian package without <c>dpkg</c>: an <c>ar</c> archive whose <c>data.tar.*</c> member is streamed through
/// the decompressor into <see cref="TarReader"/>. Nothing is held in memory beyond the copy buffer.
/// </summary>
internal static class DebArchive
{
    private const int HeaderSize = 60;

    /// <summary>
    /// Calls <paramref name="target"/> with each regular file's name (a leading <c>./</c> removed) and writes the file
    /// to the path it returns, flushed to disk. Null skips the entry. Links, folders and every other entry type are
    /// never offered.
    /// </summary>
    public static void Extract(string package, Func<string, string?> target, CancellationToken ct = default)
    {
        using var file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        Span<byte> magic = stackalloc byte[8];
        file.ReadExactly(magic);
        if (!magic.SequenceEqual("!<arch>\n"u8))
        {
            throw new InvalidDataException($"{Path.GetFileName(package)} is not an ar archive.");
        }

        var header = new byte[HeaderSize];
        while (true)
        {
            var read = file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false);
            if (read == 0)
            {
                break;
            }

            if (read < HeaderSize || header[58] != (byte)'`' || header[59] != (byte)'\n')
            {
                throw new InvalidDataException($"{Path.GetFileName(package)} has a damaged member header.");
            }

            var name = Encoding.ASCII.GetString(header, 0, 16).TrimEnd(' ').TrimEnd('/');
            if (!long.TryParse(Encoding.ASCII.GetString(header, 48, 10).Trim(), out var size) || size < 0)
            {
                throw new InvalidDataException($"{Path.GetFileName(package)} has a damaged member size.");
            }

            if (name.StartsWith("data.tar", StringComparison.Ordinal))
            {
                using var member = new BoundedStream(file, size);
                using Stream tar = name switch
                {
                    "data.tar.zst" => new DecompressionStream(member),
                    "data.tar.gz" => new GZipStream(member, CompressionMode.Decompress),
                    "data.tar" => member,
                    _ => throw new InvalidDataException($"{Path.GetFileName(package)} holds {name}, which Maki cannot unpack."),
                };
                ReadTar(tar, target, ct);
                return;
            }

            file.Seek(size + (size & 1), SeekOrigin.Current);
        }

        throw new InvalidDataException($"{Path.GetFileName(package)} has no data member.");
    }

    private static void ReadTar(Stream tar, Func<string, string?> target, CancellationToken ct)
    {
        using var reader = new TarReader(tar, leaveOpen: true);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
            {
                continue;
            }

            var name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            if (target(name) is not { } path)
            {
                continue;
            }

            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            entry.DataStream.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
    }

    /// <summary>The next <c>length</c> bytes of a stream, read forward only.</summary>
    private sealed class BoundedStream(Stream inner, long length) : Stream
    {
        private long _left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_left <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            var n = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            if (n == 0)
            {
                throw new EndOfStreamException("The package ends inside a member.");
            }

            _left -= n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
