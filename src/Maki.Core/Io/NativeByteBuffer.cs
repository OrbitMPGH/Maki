using System.Buffers;
using System.Runtime.InteropServices;

namespace Maki.Core.Io;

/// <summary>
/// Contiguous unmanaged byte buffer for reading compressed files or streams without placing large
/// arrays on the managed Large Object Heap. Dispose promptly to release native memory.
/// </summary>
public sealed class NativeByteBuffer : IDisposable
{
    private IntPtr _ptr;
    private readonly int _length;

    private NativeByteBuffer(IntPtr ptr, int length)
    {
        _ptr = ptr;
        _length = length;
        if (ptr == IntPtr.Zero)
        {
            GC.SuppressFinalize(this);
        }
    }

    public int Length => _length;

    /// <summary>Caller must keep this buffer alive and undisposed for the lifetime of the returned span.</summary>
    public unsafe ReadOnlySpan<byte> Span
    {
        get
        {
            if (_length == 0)
            {
                return ReadOnlySpan<byte>.Empty;
            }

            var ptr = Volatile.Read(ref _ptr);
            ObjectDisposedException.ThrowIf(ptr == IntPtr.Zero, this);
            return new ReadOnlySpan<byte>((void*)ptr, _length);
        }
    }

    /// <summary>Caller must keep this buffer alive and undisposed for the lifetime of the returned span.</summary>
    internal unsafe Span<byte> WritableSpan
    {
        get
        {
            if (_length == 0)
            {
                return Span<byte>.Empty;
            }

            var ptr = Volatile.Read(ref _ptr);
            ObjectDisposedException.ThrowIf(ptr == IntPtr.Zero, this);
            return new Span<byte>((void*)ptr, _length);
        }
    }

    /// <summary>The start of the block, for a native call that writes into it. Null for an empty buffer.</summary>
    internal unsafe byte* Pointer
    {
        get
        {
            if (_length == 0)
            {
                return null;
            }

            var ptr = Volatile.Read(ref _ptr);
            ObjectDisposedException.ThrowIf(ptr == IntPtr.Zero, this);
            return (byte*)ptr;
        }
    }

    /// <summary>A read-only stream over the buffer, valid while the buffer is alive.</summary>
    public unsafe Stream OpenRead() =>
        _length == 0
            ? Stream.Null
            : new UnmanagedMemoryStream(Pointer, _length, _length, FileAccess.Read);

    /// <summary>A read-only stream that takes over the buffer: disposing the stream frees it.</summary>
    public Stream OpenReadOwned()
    {
        if (_length == 0)
        {
            Dispose();
            return Stream.Null;
        }

        return new OwningStream(this);
    }

    public static NativeByteBuffer Allocate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return length == 0
            ? new NativeByteBuffer(IntPtr.Zero, 0)
            : new NativeByteBuffer(Marshal.AllocHGlobal(length), length);
    }

    /// <summary>Takes ownership of a block allocated with <see cref="Marshal.AllocHGlobal(int)"/>.</summary>
    internal static NativeByteBuffer Adopt(IntPtr ptr, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new NativeByteBuffer(ptr, ptr == IntPtr.Zero ? 0 : length);
    }

    public static NativeByteBuffer ReadStream(Stream stream)
    {
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining <= 0)
            {
                return new NativeByteBuffer(IntPtr.Zero, 0);
            }

            if (remaining > Array.MaxLength)
            {
                throw new InvalidDataException("Stream exceeds maximum buffer size.");
            }

            var buffer = Allocate((int)remaining);
            try
            {
                stream.ReadExactly(buffer.WritableSpan);
                return buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        using var copy = PooledStreams.EnsureSeekable(stream, "native-buffer", leaveOpen: true);
        return ReadStream(copy);
    }

    public static async Task<NativeByteBuffer> ReadStreamAsync(Stream stream, CancellationToken ct)
    {
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining <= 0)
            {
                return new NativeByteBuffer(IntPtr.Zero, 0);
            }

            if (remaining > Array.MaxLength)
            {
                throw new InvalidDataException("Stream exceeds maximum buffer size.");
            }

            var buffer = Allocate((int)remaining);
            try
            {
                using var manager = new BufferMemoryManager(buffer);
                await stream.ReadExactlyAsync(manager.Memory, ct);
                return buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        using var copy = await PooledStreams.EnsureSeekableAsync(stream, "native-buffer", ct, leaveOpen: true);
        return ReadStream(copy);
    }

    public static async Task<NativeByteBuffer> ReadFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadStreamAsync(stream, ct);
    }

    public static NativeByteBuffer ReadFile(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.SequentialScan);
        return ReadStream(stream);
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~NativeByteBuffer() => Release();

    private void Release()
    {
        var ptr = Interlocked.Exchange(ref _ptr, IntPtr.Zero);
        if (ptr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private sealed unsafe class OwningStream(NativeByteBuffer owner)
        : UnmanagedMemoryStream(owner.Pointer, owner._length, owner._length, FileAccess.Read)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                owner.Dispose();
            }
        }
    }

    private sealed class BufferMemoryManager(NativeByteBuffer owner) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => owner.WritableSpan;

        public override unsafe MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)owner._length)
            {
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            }

            if (owner._length == 0)
            {
                return default;
            }

            var ptr = Volatile.Read(ref owner._ptr);
            ObjectDisposedException.ThrowIf(ptr == IntPtr.Zero, owner);
            return new MemoryHandle((byte*)ptr + elementIndex);
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
