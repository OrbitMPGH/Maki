using System.Runtime.InteropServices;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// A non-JXL upscaled page (JPEG q90 past <see cref="ImageCodec.MaxWebpEdge"/>, WebP q88/q85 below it)
/// streamed directly into libvips while its tiles are still running, so the whole upscaled RGB frame never
/// sits in one buffer. Tiles stitch into native chunks of <see cref="StripRows"/> rows; libvips pulls
/// horizontal strips from top to bottom, triggering the incremental colour pass (when needed) and freeing
/// each chunk the moment every pixel in it has been copied into the encoder.
/// </summary>
internal sealed unsafe class StreamedVipsPage : OnnxPageUpscaler.IStitchTarget, IVipsRows, IDisposable
{
    internal const int StripRows = 1024;
    internal const int Ahead = 2;

    /// <summary>
    /// Output frame size above which WebP's buffered frame + VP8 working buffers are heavy enough to
    /// serialize against CPU tile workers. Standard manga pages (2000x2800 grey/colour, ~18-45 MB)
    /// stay below this threshold and keep full tile/encode overlap.
    /// </summary>
    internal const long HeavyWebpBytes = 24L << 20;
    internal const long HeavyWebpPixels = 10_000_000;

    private readonly object _lock = new();
    private readonly object _prepareLock = new();
    private readonly int _width;
    private readonly int _height;
    private readonly int _scale;
    private readonly int _stitchBands;
    private readonly int _outputBands;
    private readonly int _stitchRowBytes;
    private readonly bool _foldToGrey;
    private readonly IntPtr[] _chunks;
    private readonly bool[] _freed;
    private readonly int[] _reading;
    private readonly long[] _remainingPixels;
    private readonly UpscaleColourRows? _colour;
    private readonly SemaphoreSlim _encoderSlot;
    private readonly SemaphoreSlim? _heavyEncodeGate;
    private readonly HeavyEncodeTracker? _heavyTracker;
    private readonly Func<int> _threads;
    private readonly Func<int, CancellationToken, Task<IDisposable>> _holdGate;
    private readonly int _gateWeight;
    private readonly CancellationTokenSource _stop = new();
    private readonly UpscaleColourRows.OutputRow _ownRow;
    private int[] _tileRowTops = [];
    private int[] _remaining = [];
    private int _nextTileRow;
    private int _stitched;
    private int _readyRows;
    private int _requested;
    private bool _queued;
    private bool _blockedOnExternal;
    private bool _useHeavyGate;
    private bool _tilesDone;
    private Exception? _failure;
    private IDisposable? _gate;
    private IDisposable? _heavyLease;
    private IDisposable? _trackerLease;
    private bool _holdsSlot;
    private bool _encodeEnded;
    private Task<UpscaledImage>? _encoded;
    private bool _disposed;

    public StreamedVipsPage(
        UpscaleSource source,
        int scale,
        bool grey,
        bool luma,
        SemaphoreSlim encoderSlot,
        Func<int> threads,
        Func<int, CancellationToken, Task<IDisposable>> holdGate,
        SemaphoreSlim? heavyEncodeGate = null,
        HeavyEncodeTracker? heavyTracker = null)
    {
        _scale = scale;
        _width = source.Width * scale;
        _height = source.Height * scale;
        _stitchBands = luma ? 1 : 3;
        _outputBands = grey ? 1 : 3;
        _stitchRowBytes = _width * _stitchBands;
        _foldToGrey = grey && !luma;

        var chunks = (_height + StripRows - 1) / StripRows;
        _chunks = new IntPtr[chunks];
        _freed = new bool[chunks];
        _reading = new int[chunks];
        _remainingPixels = new long[chunks];
        for (var c = 0; c < chunks; c++)
        {
            _remainingPixels[c] = (long)_width * (ChunkEnd(c) - ChunkTop(c));
        }

        _colour = luma ? null : source.CreateColourRows(scale);
        _encoderSlot = encoderSlot;
        _heavyEncodeGate = heavyEncodeGate;
        _heavyTracker = heavyTracker;
        _threads = threads;
        _holdGate = holdGate;
        _gateWeight = ImageWorkGate.Weigh(_width, _height);
        _ownRow = Row;
    }

    public int Width => _width;
    public int Height => _height;

    /// <summary>True when a WebP page of this size buffers enough in libvips/libwebp to serialize against CPU tiles.</summary>
    internal static bool IsHeavyWebp(int width, int height, int outputBands) =>
        Math.Max(width, height) <= ImageCodec.MaxWebpEdge &&
        ((long)width * height * outputBands >= HeavyWebpBytes || (long)width * height >= HeavyWebpPixels);

    /// <summary>True when this page's WebP encode is large enough to hold the heavy-encode gate.</summary>
    internal bool RequiresHeavyGate => IsHeavyWebp(_width, _height, _outputBands);

    /// <summary>Enables or disables heavy-encode gate coordination once the tile engine is known.</summary>
    internal void ConfigureHeavyGate(bool useHeavyGate)
    {
        lock (_lock)
        {
            _useHeavyGate = useHeavyGate && _heavyEncodeGate is not null;
        }
    }

    /// <summary>
    /// Marks tiles finished and transfers any heavy-encode gate lease held by CPU tiles once tiles finish,
    /// keeping the next page's heavy CPU workers from overlapping <c>libwebp</c>'s encode peak (and capping
    /// light overlap workers). Disposes the lease immediately if the encoder is blocked or has already ended.
    /// </summary>
    internal void TransferHeavyGate(IDisposable? lease)
    {
        var disposeUnused = false;
        lock (_lock)
        {
            _tilesDone = true;
            if (!_useHeavyGate || _blockedOnExternal || _encodeEnded || _disposed || _heavyLease is not null)
            {
                disposeUnused = lease is not null;
            }
            else
            {
                _heavyLease = lease;
                _trackerLease ??= _heavyTracker?.Enter();
            }
        }

        if (disposeUnused)
        {
            lease?.Dispose();
        }
    }

    /// <summary>Most chunks allocated at once. Tests only.</summary>
    internal int MostChunksHeld { get; private set; }

    /// <summary>Called once each chunk is ready to be read by libvips. Tests only.</summary>
    internal Action<int>? StripReady { get; set; }

    public Task<UpscaledImage> Encoded => _encoded ?? throw new InvalidOperationException("The encode has not started.");

    public void StartEncode(Func<Func<UpscaledImage>, Task<UpscaledImage>>? start = null)
    {
        UpscaledImage Encode()
        {
            try
            {
                return ImageCodec.EncodeUpscaledStream(this, _width, _height, _outputBands);
            }
            catch (Exception ex)
            {
                Fail(ex);
                throw;
            }
            finally
            {
                ReleaseGate();
                ReleaseHeavyLease(markEnded: true);
                if (_holdsSlot)
                {
                    _encoderSlot.Release();
                    _holdsSlot = false;
                }

                NativeHeap.PurgeAllocator();
            }
        }

        _encoded = start is not null
            ? start(Encode)
            : Task.Factory.StartNew(Encode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Fail(Exception ex)
    {
        lock (_lock)
        {
            _failure ??= ex;
            Monitor.PulseAll(_lock);
        }

        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Planned(IReadOnlyList<UpscaleTile> tiles)
    {
        var tops = tiles.Select(tile => tile.Y).Distinct().Order().ToArray();
        lock (_lock)
        {
            _tileRowTops = [.. tops, tiles.Max(tile => tile.Y + tile.Height)];
            _remaining = tops.Select(top => tiles.Count(tile => tile.Y == top)).ToArray();
        }
    }

    public void Stitched(UpscaleTile tile)
    {
        lock (_lock)
        {
            _remaining[Array.BinarySearch(_tileRowTops, 0, _remaining.Length, tile.Y)]--;
            var advanced = false;
            while (_nextTileRow < _remaining.Length && _remaining[_nextTileRow] == 0)
            {
                _nextTileRow++;
                advanced = true;
            }

            if (advanced)
            {
                _stitched = _tileRowTops[_nextTileRow] * _scale;
                Monitor.PulseAll(_lock);
            }
        }
    }

    public void Stopped() => Fail(new OperationCanceledException("The page's tiles stopped."));

    public Span<byte> Row(int y)
    {
        var chunk = y / StripRows;
        return new Span<byte>((byte*)Chunk(chunk) + (long)(y - ChunkTop(chunk)) * _stitchRowBytes, _stitchRowBytes);
    }

    public void CopyRows(int left, int top, int width, int height, IntPtr dest, int destStride)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var end = top + height;
        if (left < 0 || top < 0 || left + width > _width || end > _height)
        {
            throw new ArgumentOutOfRangeException(nameof(top), $"Region ({left},{top},{width}x{height}) outside {_width}x{_height}.");
        }

        if (end > Volatile.Read(ref _readyRows))
        {
            EnsureReady(end);
        }

        var firstChunk = top / StripRows;
        var lastChunk = (end - 1) / StripRows;
        var pinned = firstChunk - 1;
        lock (_lock)
        {
            ThrowIfFailed();
            try
            {
                for (var c = firstChunk; c <= lastChunk; c++)
                {
                    if (_freed[c] || _chunks[c] == IntPtr.Zero)
                    {
                        throw new InvalidOperationException($"Rows of strip {c} were asked for after it was encoded.");
                    }

                    _reading[c]++;
                    pinned = c;
                }
            }
            catch
            {
                for (var c = firstChunk; c <= pinned; c++)
                {
                    _reading[c]--;
                }

                throw;
            }
        }

        var copied = false;
        try
        {
            var copyBytes = width * _outputBands;
            for (var y = top; y < end; y++)
            {
                var c = y / StripRows;
                var src = (byte*)_chunks[c] + (long)(y - ChunkTop(c)) * _stitchRowBytes + left * _stitchBands;
                var dst = (byte*)dest + (long)(y - top) * destStride;
                if (!_foldToGrey)
                {
                    Buffer.MemoryCopy(src, dst, copyBytes, copyBytes);
                }
                else
                {
                    for (var x = 0; x < width; x++)
                    {
                        var o = x * 3;
                        dst[x] = (byte)((src[o] + src[o + 1] + src[o + 2] + 1) / 3);
                    }
                }
            }

            copied = true;
        }
        finally
        {
            lock (_lock)
            {
                var ready = Volatile.Read(ref _readyRows);
                for (var c = firstChunk; c <= lastChunk; c++)
                {
                    _reading[c]--;
                    if (copied)
                    {
                        var overlapTop = Math.Max(top, ChunkTop(c));
                        var overlapEnd = Math.Min(end, ChunkEnd(c));
                        _remainingPixels[c] -= (long)width * (overlapEnd - overlapTop);
                        if (_remainingPixels[c] <= 0 && _reading[c] == 0 && ready >= ChunkEnd(c))
                        {
                            FreeChunk(c);
                        }
                    }
                }
            }
        }
    }

    private void EnsureReady(int end)
    {
        lock (_prepareLock)
        {
            if (end <= _readyRows)
            {
                lock (_lock)
                {
                    ThrowIfFailed();
                }

                return;
            }

            var targetChunk = Math.Min(_chunks.Length - 1, (end - 1) / StripRows);
            var target = ChunkEnd(targetChunk);
            lock (_lock)
            {
                ThrowIfFailed();
                if (targetChunk > _requested)
                {
                    _requested = targetChunk;
                    Monitor.PulseAll(_lock);
                }
            }

            // Release the gate while waiting for tiles so other image work is not blocked behind inference.
            ReleaseGate();

            var needed = _colour is not null ? _colour.RowsNeededFor(target) : target;
            lock (_lock)
            {
                while (_stitched < needed && _failure is null)
                {
                    Monitor.Wait(_lock);
                }

                ThrowIfFailed();
            }

            if (_colour is not null)
            {
                var threads = _threads();
                _colour.AddGuide(needed, _ownRow, threads);
                _colour.Colour(_readyRows, target, _ownRow, threads);
                if (target >= _height)
                {
                    _colour.Dispose();
                }
            }

            StripReady?.Invoke(targetChunk);

            try
            {
                AcquireSlotGateAndHeavy();
            }
            finally
            {
                EndExternalWait();
            }

            Volatile.Write(ref _readyRows, target);
        }
    }

    private void AcquireSlotGateAndHeavy()
    {
        if (!_holdsSlot)
        {
            if (!_encoderSlot.Wait(0))
            {
                BeginExternalWait();
                ReleaseHeavyLease(markEnded: false);
                _encoderSlot.Wait(_stop.Token);
            }

            _holdsSlot = true;
        }

        EndExternalWait();
        while (true)
        {
            if (NeedsHeavyLease())
            {
                if (!_heavyEncodeGate!.Wait(0))
                {
                    BeginExternalWait();
                    _heavyEncodeGate.Wait(_stop.Token);
                    EndExternalWait();
                }

                SetHeavyLease(new SemaphoreLease(_heavyEncodeGate));
            }

            var gate = _holdGate(_gateWeight, _stop.Token);
            if (gate.IsCompleted)
            {
                _gate = gate.GetAwaiter().GetResult();
                if (!NeedsHeavyLease())
                {
                    return;
                }

                if (_heavyEncodeGate!.Wait(0))
                {
                    SetHeavyLease(new SemaphoreLease(_heavyEncodeGate));
                    return;
                }

                ReleaseGate();
                continue;
            }

            BeginExternalWait();
            ReleaseHeavyLease(markEnded: false);
            _gate = gate.GetAwaiter().GetResult();
            EndExternalWait();

            if (!NeedsHeavyLease())
            {
                return;
            }

            if (_heavyEncodeGate!.Wait(0))
            {
                SetHeavyLease(new SemaphoreLease(_heavyEncodeGate));
                return;
            }

            ReleaseGate();
        }
    }

    private void BeginExternalWait()
    {
        lock (_lock)
        {
            _queued = true;
            _blockedOnExternal = true;
            Monitor.PulseAll(_lock);
        }
    }

    private void EndExternalWait()
    {
        lock (_lock)
        {
            _queued = false;
            _blockedOnExternal = false;
        }
    }

    private bool NeedsHeavyLease()
    {
        lock (_lock)
        {
            return _useHeavyGate && _tilesDone && _heavyLease is null;
        }
    }

    private void SetHeavyLease(IDisposable lease)
    {
        var disposeUnused = false;
        lock (_lock)
        {
            if (_encodeEnded || _disposed || _heavyLease is not null)
            {
                disposeUnused = true;
            }
            else
            {
                _heavyLease = lease;
                _trackerLease ??= _heavyTracker?.Enter();
            }
        }

        if (disposeUnused)
        {
            lease.Dispose();
        }
    }

    private IntPtr Chunk(int chunk)
    {
        var memory = Volatile.Read(ref _chunks[chunk]);
        if (memory != IntPtr.Zero)
        {
            return memory;
        }

        lock (_lock)
        {
            while (chunk > _requested + Ahead && !_queued && _failure is null && _chunks[chunk] == IntPtr.Zero)
            {
                Monitor.Wait(_lock);
            }

            ThrowIfFailed();
            if (_freed[chunk] || _disposed)
            {
                throw new InvalidOperationException($"Rows of strip {chunk} were asked for after it was encoded.");
            }

            if (_chunks[chunk] == IntPtr.Zero)
            {
                Volatile.Write(ref _chunks[chunk], Marshal.AllocHGlobal((nint)ChunkBytes(chunk)));
                MostChunksHeld = Math.Max(MostChunksHeld, _chunks.Count(held => held != IntPtr.Zero));
            }

            return _chunks[chunk];
        }
    }

    private void FreeChunk(int chunk)
    {
        if (_chunks[chunk] != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_chunks[chunk]);
            Volatile.Write(ref _chunks[chunk], IntPtr.Zero);
        }

        _freed[chunk] = true;
    }

    private int ChunkTop(int chunk) => chunk * StripRows;

    private int ChunkEnd(int chunk) => Math.Min(_height, (chunk + 1) * StripRows);

    private long ChunkBytes(int chunk) => (long)(ChunkEnd(chunk) - ChunkTop(chunk)) * _stitchRowBytes;

    private void ReleaseGate()
    {
        _gate?.Dispose();
        _gate = null;
    }

    private bool ReleaseHeavyLease(bool markEnded)
    {
        IDisposable? heavy;
        IDisposable? tracker;
        lock (_lock)
        {
            if (markEnded)
            {
                _encodeEnded = true;
            }

            heavy = _heavyLease;
            _heavyLease = null;
            tracker = _trackerLease;
            _trackerLease = null;
        }

        tracker?.Dispose();
        if (heavy is not null)
        {
            heavy.Dispose();
            return true;
        }

        return false;
    }

    private sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }

    private void ThrowIfFailed()
    {
        if (_failure is not null)
        {
            throw _failure as OperationCanceledException ?? new OperationCanceledException("The page's tiles did not finish.", _failure);
        }
    }

    /// <summary>Frees every chunk and colour guide. Only once the tiles have stopped and the encode has ended.</summary>
    public void Dispose()
    {
        IDisposable? heavy;
        IDisposable? tracker;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            heavy = _heavyLease;
            _heavyLease = null;
            tracker = _trackerLease;
            _trackerLease = null;
            for (var chunk = 0; chunk < _chunks.Length; chunk++)
            {
                FreeChunk(chunk);
            }
        }

        heavy?.Dispose();
        tracker?.Dispose();
        _colour?.Dispose();
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    ~StreamedVipsPage()
    {
        for (var chunk = 0; chunk < _chunks.Length; chunk++)
        {
            var ptr = Interlocked.Exchange(ref _chunks[chunk], IntPtr.Zero);
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
    }
}
