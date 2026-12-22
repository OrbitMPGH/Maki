using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public sealed class OnnxModelMetadataTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"maki-onnx-meta-{Guid.NewGuid():N}.onnx");

    public void Dispose() => File.Delete(_path);

    // A metadata entry was allocated at whatever length the file declared, bounded only by the file's size
    // (bug hunt L17B-04).
    [Fact]
    public void An_oversized_metadata_entry_is_skipped_and_the_next_one_still_read()
    {
        using (var file = File.Create(_path))
        {
            WriteEntry(file, "huge", new string('x', OnnxModelMetadata.MaxEntryBytes + 1));
            WriteEntry(file, "context_crop", "12");
        }

        var read = OnnxModelMetadata.Read(_path);

        Assert.Equal("12", read["context_crop"]);
        Assert.False(read.ContainsKey("huge"));
    }

    private static void WriteEntry(Stream file, string key, string value)
    {
        using var entry = new MemoryStream();
        WriteField(entry, 1, System.Text.Encoding.UTF8.GetBytes(key));
        WriteField(entry, 2, System.Text.Encoding.UTF8.GetBytes(value));
        WriteField(file, 14, entry.ToArray());
    }

    private static void WriteField(Stream stream, int field, byte[] bytes)
    {
        WriteVarint(stream, (ulong)(field << 3 | 2));
        WriteVarint(stream, (ulong)bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }
}
