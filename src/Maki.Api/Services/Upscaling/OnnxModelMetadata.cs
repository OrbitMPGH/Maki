using System.Text;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Reads an ONNX file's <c>metadata_props</c> without loading it into a runtime. OpenVINO's C API
/// does not expose them, and opening an ONNX Runtime session just to read one key would load the
/// weights twice.
/// </summary>
internal static class OnnxModelMetadata
{
    private const int MetadataPropsField = 14;

    /// <summary>
    /// The largest metadata entry read. Ours are a few bytes; a bigger one is skipped rather than allocated whole,
    /// since its declared length is bounded only by the file's size.
    /// </summary>
    internal const int MaxEntryBytes = 64 * 1024;

    public static IReadOnlyDictionary<string, string> Read(string path)
    {
        using var stream = File.OpenRead(path);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (stream.Position < stream.Length)
        {
            var tag = ReadVarint(stream);
            var field = (int)(tag >> 3);
            switch ((int)(tag & 7))
            {
                case 0:
                    ReadVarint(stream);
                    break;
                case 1:
                    Skip(stream, 8);
                    break;
                case 5:
                    Skip(stream, 4);
                    break;
                case 2:
                    var length = Length(stream, ReadVarint(stream));
                    if (field == MetadataPropsField && length <= MaxEntryBytes)
                    {
                        var entry = new byte[length];
                        stream.ReadExactly(entry);
                        var (key, value) = ReadEntry(entry);
                        map[key] = value;
                    }
                    else
                    {
                        Skip(stream, length);
                    }

                    break;
                default:
                    throw new InvalidDataException($"Unsupported protobuf wire type in {Path.GetFileName(path)}.");
            }
        }

        return map;
    }

    private static (string Key, string Value) ReadEntry(byte[] entry)
    {
        using var stream = new MemoryStream(entry, writable: false);
        string key = string.Empty, value = string.Empty;
        while (stream.Position < stream.Length)
        {
            var tag = ReadVarint(stream);
            if ((tag & 7) != 2)
            {
                throw new InvalidDataException("A metadata entry holds something other than strings.");
            }

            var bytes = new byte[Length(stream, ReadVarint(stream))];
            stream.ReadExactly(bytes);
            switch (tag >> 3)
            {
                case 1:
                    key = Encoding.UTF8.GetString(bytes);
                    break;
                case 2:
                    value = Encoding.UTF8.GetString(bytes);
                    break;
            }
        }

        return (key, value);
    }

    private static long Length(Stream stream, ulong length) =>
        length <= (ulong)(stream.Length - stream.Position)
            ? (long)length
            : throw new InvalidDataException("A protobuf field runs past the end of the file.");

    private static void Skip(Stream stream, long count)
    {
        if (stream.Position + count > stream.Length)
        {
            throw new InvalidDataException("A protobuf field runs past the end of the file.");
        }

        stream.Seek(count, SeekOrigin.Current);
    }

    private static ulong ReadVarint(Stream stream)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                throw new EndOfStreamException("The model file ends inside a protobuf varint.");
            }

            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw new InvalidDataException("A protobuf varint is longer than 64 bits.");
    }
}
