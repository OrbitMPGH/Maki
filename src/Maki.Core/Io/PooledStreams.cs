using Microsoft.IO;

namespace Maki.Core.Io;

/// <summary>Pooled 64 KB-block memory streams to keep page buffers off the LOH.</summary>
public static class PooledStreams
{
    private const int BlockBytes = 64 * 1024;

    private static readonly RecyclableMemoryStreamManager Manager = new(new RecyclableMemoryStreamManager.Options
    {
        BlockSize = BlockBytes,
        LargeBufferMultiple = 1024 * 1024,
        MaximumBufferSize = 64 * 1024 * 1024,
        MaximumSmallPoolFreeBytes = 4 * 1024 * 1024,
        MaximumLargePoolFreeBytes = 4 * 1024 * 1024,
        AggressiveBufferReturn = true,
    });

    public static MemoryStream Get(string tag, long capacity = 0) =>
        capacity > 0 ? Manager.GetStream(tag, capacity) : Manager.GetStream(tag);

    public static async Task<Stream> EnsureSeekableAsync(Stream stream, string tag, CancellationToken ct, bool leaveOpen = false)
    {
        if (stream.CanSeek) return stream;
        var copy = Get(tag);
        try
        {
            // Close source inside try so a throwing dispose also releases the pooled copy.
            try { await stream.CopyToAsync(copy, ct); }
            finally { if (!leaveOpen) await stream.DisposeAsync(); }
            copy.Position = 0;
            return copy;
        }
        catch { await copy.DisposeAsync(); throw; }
    }

    public static Stream EnsureSeekable(Stream stream, string tag, bool leaveOpen = false)
    {
        if (stream.CanSeek) return stream;
        var copy = Get(tag);
        try
        {
            try { stream.CopyTo(copy); }
            finally { if (!leaveOpen) stream.Dispose(); }
            copy.Position = 0;
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    public static async Task<byte[]> ReadAllBytesAsync(Stream stream, string tag, CancellationToken ct)
    {
        if (stream.CanSeek && stream.Length - stream.Position is var left && left >= 0 && left <= Array.MaxLength)
        {
            var exact = new byte[left];
            await stream.ReadExactlyAsync(exact, ct);
            return exact;
        }

        using var copy = Get(tag);
        await stream.CopyToAsync(copy, ct);
        return copy.ToArray();
    }

    private static MemoryStream? CreateCappedStream(long maxBytes, string tag, long? expectedLength) =>
        expectedLength is > 0 and var declared && declared > maxBytes
            ? null
            : Get(tag, expectedLength is > 0 ? Math.Min(expectedLength.Value, maxBytes) : 0);

    public static async Task<MemoryStream?> CopyCappedAsync(
        Stream stream, long maxBytes, string tag, CancellationToken ct, long? expectedLength = null)
    {
        if (CreateCappedStream(maxBytes, tag, expectedLength) is not { } copy) return null;
        var chunk = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (copy.Length + read > maxBytes)
                {
                    copy.Dispose();
                    return null;
                }

                copy.Write(chunk, 0, read);
            }

            copy.Position = 0;
            return copy;
        }
        catch { copy.Dispose(); throw; }
        finally { ArrayPool<byte>.Shared.Return(chunk); }
    }

    public static async Task<byte[]?> ReadAllBytesCappedAsync(
        Stream stream, long maxBytes, string tag, CancellationToken ct, long? expectedLength = null)
    {
        using var copy = await CopyCappedAsync(stream, maxBytes, tag, ct, expectedLength);
        return copy?.ToArray();
    }

    public static byte[]? ReadAllBytesCapped(
        Stream stream, long maxBytes, string tag, long? expectedLength = null)
    {
        using var copy = CreateCappedStream(maxBytes, tag, expectedLength);
        if (copy is null) return null;
        var chunk = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (copy.Length + read > maxBytes) return null;
                copy.Write(chunk, 0, read);
            }

            return copy.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(chunk); }
    }
}
