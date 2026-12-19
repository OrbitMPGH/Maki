namespace Maki.Core.Io;

/// <summary>Contiguous unmanaged byte buffer that keeps large reads off the managed LOH.</summary>
public sealed class NativeByteBuffer : IDisposable
{
    private IntPtr _ptr;
    private readonly int _length;

    private NativeByteBuffer(IntPtr ptr, int length)
    {
        _ptr = ptr;
        _length = length;
        if (ptr == IntPtr.Zero) GC.SuppressFinalize(this);
    }

    public int Length => _length;

    // Caller must keep this buffer alive and undisposed for the lifetime of the returned span/pointer.
    public unsafe ReadOnlySpan<byte> Span => _length == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(RequirePointer(), _length);
    internal unsafe Span<byte> WritableSpan => _length == 0 ? Span<byte>.Empty : new Span<byte>(RequirePointer(), _length);
    internal unsafe byte* Pointer => _length == 0 ? null : RequirePointer();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private unsafe byte* RequirePointer()
    {
        var ptr = Volatile.Read(ref _ptr);
        ObjectDisposedException.ThrowIf(ptr == IntPtr.Zero, this);
        return (byte*)ptr;
    }

    public unsafe Stream OpenRead() =>
        _length == 0 ? Stream.Null : new UnmanagedMemoryStream(Pointer, _length, _length, FileAccess.Read);

    public Stream OpenReadOwned()
    {
        if (_length != 0) return new OwningStream(this);
        Dispose();
        return Stream.Null;
    }

    public static NativeByteBuffer Allocate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return length == 0 ? new(IntPtr.Zero, 0) : new(Marshal.AllocHGlobal(length), length);
    }

    /// <summary>Takes ownership of a block allocated with <see cref="Marshal.AllocHGlobal(int)"/>.</summary>
    internal static NativeByteBuffer Adopt(IntPtr ptr, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new(ptr, ptr == IntPtr.Zero ? 0 : length);
    }

    private static NativeByteBuffer AllocateForSeekable(Stream stream)
    {
        var remaining = stream.Length - stream.Position;
        if (remaining <= 0) return new(IntPtr.Zero, 0);
        if (remaining > Array.MaxLength) throw new InvalidDataException("Stream exceeds maximum buffer size.");
        return Allocate((int)remaining);
    }

    public static NativeByteBuffer ReadStream(Stream stream)
    {
        if (stream.CanSeek)
        {
            var buffer = AllocateForSeekable(stream);
            if (buffer.Length == 0) return buffer;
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
            var buffer = AllocateForSeekable(stream);
            if (buffer.Length == 0) return buffer;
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
        if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
    }

    private sealed unsafe class OwningStream(NativeByteBuffer owner)
        : UnmanagedMemoryStream(owner.Pointer, owner._length, owner._length, FileAccess.Read)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) owner.Dispose();
        }
    }

    private sealed class BufferMemoryManager(NativeByteBuffer owner) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => owner.WritableSpan;

        public override unsafe MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)owner._length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return owner._length == 0 ? default : new MemoryHandle(owner.RequirePointer() + elementIndex);
        }

        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }
}
