using System.Runtime.InteropServices;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

// Streams colour pages into libjxl in 2048-row DC strips (+Border overlap) using native chunks.
internal sealed class StreamedJpegXlPage : OnnxPageUpscaler.IStitchTarget, IJpegXlRows, IDisposable
{
    internal const int StripRows = 2048;
    internal const int Border = 8;
    internal const int Ahead = 2;

    private readonly object _lock = new();
    private readonly int _width, _height, _scale, _rowBytes;
    private readonly IntPtr[] _chunks;
    private readonly bool[] _freed;
    private readonly int[] _lent;
    private readonly UpscaleColourRows _colour;
    private readonly HeavyEncodeCoordinator _encode;
    private readonly Func<int> _threads;
    private readonly CancellationTokenSource _stop = new();
    private readonly UpscaleColourRows.OutputRow _ownRow;
    private readonly Dictionary<IntPtr, IntPtr> _copies = [];
    private int[] _tileRowTops = [], _remaining = [];
    private int _nextTileRow, _stitched, _coloured, _requested, _chunksHeld, _encodeThreads;
    private bool _deferred, _disposed;
    private Exception? _failure;
    private Task<UpscaledImage>? _encoded;

    public StreamedJpegXlPage(UpscaleSource source, int scale, SemaphoreSlim encoderSlot, Func<int> threads,
        Func<int, CancellationToken, Task<IDisposable>> holdGate, SemaphoreSlim? heavyEncodeGate = null,
        HeavyEncodeTracker? heavyTracker = null)
    {
        _scale = scale;
        _width = source.Width * scale;
        _height = source.Height * scale;
        _rowBytes = _width * 3;
        var chunks = (_height + StripRows - 1) / StripRows;
        _chunks = new IntPtr[chunks];
        _freed = new bool[chunks];
        _lent = new int[chunks];
        _colour = source.CreateColourRows(scale);
        _encode = new HeavyEncodeCoordinator(_lock, encoderSlot, heavyEncodeGate, heavyTracker, holdGate,
            ImageWorkGate.Weigh(_width, _height), _stop);
        _threads = threads;
        _ownRow = Row;
    }

    public int Width => _width;
    public int Height => _height;
    internal bool CanDeferOnCpu => _chunks.Length <= 2;

    internal void DeferEncode()
    {
        lock (_lock) { _deferred = true; Monitor.PulseAll(_lock); }
    }

    internal int MostChunksHeld { get; private set; }
    internal Action<int>? StripReady { get; set; }
    public Task<UpscaledImage> Encoded => _encoded ?? throw new InvalidOperationException("The encode has not started.");

    public void EngineChosen(int encodeThreads, bool useHeavyGate = false, IDisposable? heavyLease = null, bool markTilesDone = false)
    {
        var disposeUnused = false;
        lock (_lock)
        {
            if (_encodeThreads == 0 && !_encode.EndedLocked)
            {
                _encodeThreads = Math.Max(1, encodeThreads);
                _encode.UseHeavyGateLocked(useHeavyGate);
                if ((heavyLease is not null || markTilesDone) && !_encode.TilesDoneLocked(heavyLease))
                    disposeUnused = heavyLease is not null;
                Monitor.PulseAll(_lock);
            }
            else
            {
                disposeUnused = heavyLease is not null;
            }
        }
        if (disposeUnused) heavyLease?.Dispose();
    }

    internal void TransferHeavyGate(IDisposable? lease) => _encode.TransferHeavyGate(lease);
    internal int EncodeThreads { get { lock (_lock) return _encodeThreads; } }

    private int WaitForEngine()
    {
        bool preColour;
        lock (_lock)
        {
            while (_encodeThreads == 0 && !_deferred) { ThrowIfFailed(); Monitor.Wait(_lock); }
            ThrowIfFailed();
            preColour = _deferred && _encodeThreads == 0;
        }

        if (preColour) ColourTo(Math.Min(StripRows + Border, _height), preColour: true);

        lock (_lock)
        {
            while (_encodeThreads == 0) { ThrowIfFailed(); Monitor.Wait(_lock); }
            return _encodeThreads;
        }
    }

    public void StartEncode(Func<Func<UpscaledImage>, Task<UpscaledImage>>? start = null)
    {
        UpscaledImage Encode()
        {
            try { return ImageCodec.EncodeUpscaledJpegXl(this, _width, _height, WaitForEngine()); }
            catch (Exception ex) { Fail(ex); throw; }
            finally { _encode.End(); NativeHeap.PurgeAllocator(); }
        }

        _encoded = start is not null
            ? start(Encode)
            : Task.Factory.StartNew(Encode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Fail(Exception ex)
    {
        lock (_lock) { _failure ??= ex; Monitor.PulseAll(_lock); }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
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
            if (advanced) { _stitched = _tileRowTops[_nextTileRow] * _scale; Monitor.PulseAll(_lock); }
        }
    }

    public void Stopped() => Fail(new OperationCanceledException("The page's tiles stopped."));
    public Span<byte> Row(int y) => RowIn(y / StripRows, y);

    public IntPtr Acquire(int top, int count, out int stride)
    {
        var chunk = Math.Min(_chunks.Length - 1, (top + Border) / StripRows);
        lock (_lock)
        {
            ThrowIfFailed();
            _requested = Math.Max(_requested, chunk);
            Monitor.PulseAll(_lock);
        }

        _encode.ReleaseGate();
        stride = _rowBytes;
        var end = top + count;
        if (end > _coloured) ColourTo(end);

        StripReady?.Invoke(chunk);
        IntPtr rows;
        lock (_lock)
        {
            ThrowIfFailed();
            if (top >= ChunkTop(chunk) && end <= ChunkEnd(chunk) && !_freed[chunk])
            {
                for (var done = 0; done < chunk; done++)
                    if (_lent[done] == 0) FreeChunk(done);
                _lent[chunk]++;
                rows = Chunk(chunk) + (top - ChunkTop(chunk)) * _rowBytes;
            }
            else
            {
                rows = Copy(top, count);
            }
        }

        _encode.Acquire();
        return rows;
    }

    public void Release(IntPtr rows)
    {
        lock (_lock)
        {
            if (_copies.Remove(rows, out var copy)) { Marshal.FreeHGlobal(copy); return; }
            for (var chunk = 0; chunk < _chunks.Length; chunk++)
            {
                if (_chunks[chunk] != IntPtr.Zero && rows >= _chunks[chunk] && rows < _chunks[chunk] + ChunkBytes(chunk))
                {
                    _lent[chunk]--;
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        var closed = _encode.Close(() =>
        {
            _disposed = true;
            for (var chunk = 0; chunk < _chunks.Length; chunk++) FreeChunk(chunk);
            foreach (var copy in _copies.Values) Marshal.FreeHGlobal(copy);
            _copies.Clear();
        });
        if (!closed) return;

        _colour.Dispose();
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    ~StreamedJpegXlPage()
    {
        for (var chunk = 0; chunk < _chunks.Length; chunk++)
        {
            var ptr = Interlocked.Exchange(ref _chunks[chunk], IntPtr.Zero);
            if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
        }
    }

    private void ColourTo(int end, bool preColour = false)
    {
        var needed = _colour.RowsNeededFor(end);
        lock (_lock)
        {
            while (_stitched < needed && _failure is null) Monitor.Wait(_lock);
            ThrowIfFailed();
        }

        var threads = _threads();
        if (preColour) threads = Math.Clamp(threads / 2, 1, 8);
        _colour.AddGuide(needed, _ownRow, threads);
        _colour.Colour(_coloured, end, _ownRow, threads);
        for (var y = _coloured; y < end; y++)
        {
            var owner = y / StripRows;
            if (owner + 1 < _chunks.Length && y >= ChunkTop(owner + 1)) Row(y).CopyTo(RowIn(owner + 1, y));
            else if (owner > 0 && y < ChunkEnd(owner - 1) && !_freed[owner - 1]) Row(y).CopyTo(RowIn(owner - 1, y));
        }

        _coloured = end;
        if (_coloured >= _height) _colour.Dispose();
    }

    private unsafe Span<byte> RowIn(int chunk, int y) =>
        new((void*)(Chunk(chunk) + (y - ChunkTop(chunk)) * _rowBytes), _rowBytes);

    private IntPtr Chunk(int chunk)
    {
        var memory = Volatile.Read(ref _chunks[chunk]);
        if (memory != IntPtr.Zero) return memory;

        lock (_lock)
        {
            while (chunk > _requested + Ahead && !_encode.QueuedLocked && !_deferred && _failure is null && _chunks[chunk] == IntPtr.Zero)
                Monitor.Wait(_lock);

            ThrowIfFailed();
            if (_freed[chunk] || _disposed)
                throw new InvalidOperationException($"Rows of strip {chunk} were asked for after it was encoded.");

            if (_chunks[chunk] == IntPtr.Zero)
            {
                Volatile.Write(ref _chunks[chunk], Marshal.AllocHGlobal(ChunkBytes(chunk)));
                MostChunksHeld = Math.Max(MostChunksHeld, ++_chunksHeld);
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
            _chunksHeld--;
        }
        _freed[chunk] = true;
    }

    private unsafe IntPtr Copy(int top, int count)
    {
        var copy = Marshal.AllocHGlobal(count * _rowBytes);
        try
        {
            for (var y = top; y < top + count; y++)
                Row(y).CopyTo(new Span<byte>((void*)(copy + (y - top) * _rowBytes), _rowBytes));
        }
        catch { Marshal.FreeHGlobal(copy); throw; }

        _copies.Add(copy, copy);
        return copy;
    }

    private int ChunkTop(int chunk) => Math.Max(0, chunk * StripRows - Border);
    private int ChunkEnd(int chunk) => Math.Min(_height, (chunk + 1) * StripRows + Border);
    private int ChunkBytes(int chunk) => (ChunkEnd(chunk) - ChunkTop(chunk)) * _rowBytes;

    private void ThrowIfFailed()
    {
        if (_failure is not null)
            throw _failure as OperationCanceledException ?? new OperationCanceledException("The page's tiles did not finish.", _failure);
    }
}
