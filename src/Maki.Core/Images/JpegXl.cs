using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Maki.Core.Images;

// Direct libjxl P/Invoke wrapper (bundled beside the app; libvips has no JPEG XL).
public static unsafe class JpegXl
{
    private const string Library = "jxl";

    // Every field of JxlBasicInfo is 4 bytes, passed as int[] at these indices.
    private const int BasicInfoInts = 51;
    private const int InfoXSize = 1;
    private const int InfoYSize = 2;
    private const int InfoBitsPerSample = 3;
    private const int InfoUsesOriginalProfile = 9;
    private const int InfoColorChannels = 13;
    private const int InfoExtraChannels = 14;

    private const int StatusSuccess = 0;
    private const int FrameSettingEffort = 0;
    private const int FrameSettingOutputMode = 40;
    private const long OutputModeSeekable = 1;
    private const uint OutputModeMinVersion = 12_000;
    private const int DecNeedImageOutBuffer = 5;
    private const int DecBasicInfo = 0x40;
    private const int DecFullImage = 0x1000;
    private const int TypeUint8 = 2;
    private const int ColorEncodingBytes = 256; // Larger than JxlColorEncoding (~104 bytes).
    private const uint MinVersion = 11_000;

    private static readonly Lazy<uint> LoadedVersion = new(Probe);

    static JpegXl() => NativeLibrary.SetDllImportResolver(typeof(JpegXl).Assembly, Resolve);

    public static bool IsAvailable => LoadedVersion.Value >= MinVersion;

    public static string? Version => IsAvailable
        ? $"{LoadedVersion.Value / 1_000_000}.{LoadedVersion.Value / 1000 % 1000}.{LoadedVersion.Value % 1000}"
        : null;

    public static byte[] Encode(byte[] pixels, int width, int height, int bands, float distance, int effort, int threads = 1)
    {
        if (bands is not (1 or 3)) throw new ArgumentOutOfRangeException(nameof(bands), bands, "1 or 3");
        if ((long)width * height * bands > pixels.Length) throw new ArgumentException("Fewer pixels than the size says.", nameof(pixels));
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { return EncodeRows(new BufferRows(pinned.AddrOfPinnedObject(), width * bands), width, height, bands, distance, effort, threads); }
        finally { pinned.Free(); }
    }

    public static byte[] Encode(IntPtr pixels, long byteLength, int width, int height, int bands, float distance, int effort, int threads = 1)
    {
        if (bands is not (1 or 3)) throw new ArgumentOutOfRangeException(nameof(bands), bands, "1 or 3");
        if ((long)width * height * bands > byteLength) throw new ArgumentException("Fewer pixels than the size says.", nameof(pixels));
        return EncodeRows(new BufferRows(pixels, width * bands), width, height, bands, distance, effort, threads);
    }

    private sealed class BufferRows(IntPtr pixels, int stride) : IJpegXlRows
    {
        public IntPtr Acquire(int top, int count, out int rowStride)
        {
            rowStride = stride;
            return pixels + (nint)((long)top * stride);
        }

        public void Release(IntPtr rows) { }
    }

    public static byte[] EncodeRows(IJpegXlRows rows, int width, int height, int bands, float distance, int effort, int threads = 1)
    {
        if (bands is not (1 or 3)) throw new ArgumentOutOfRangeException(nameof(bands), bands, "1 or 3");
        EnsureAvailable();

        var encoder = CreateEncoder(width, height, bands, distance, effort, out var settings);
        RowStream? stream = null;
        var handle = default(GCHandle);
        var runner = IntPtr.Zero;
        var failed = true;
        try
        {
            runner = AttachRunner(encoder, threads, isDecode: false);
            if (LoadedVersion.Value >= OutputModeMinVersion)
                _ = JxlEncoderFrameSettingsSetOption(settings, FrameSettingOutputMode, OutputModeSeekable);

            var initialOutput = (int)Math.Min(int.MaxValue, Math.Max(64 * 1024L, (long)width * height / 4));
            stream = new RowStream(rows, width, bands, initialOutput);
            handle = GCHandle.Alloc(stream);
            var opaque = GCHandle.ToIntPtr(handle);
            // libjxl only streams input when it can also stream output.
            Check(JxlEncoderSetOutputProcessor(encoder, new OutputProcessor(opaque)), "JxlEncoderSetOutputProcessor");
            var status = JxlEncoderAddChunkedFrame(settings, 1, new ChunkedSource(opaque));
            stream.ThrowIfFailed();
            Check(status, "JxlEncoderAddChunkedFrame");
            status = JxlEncoderFlushInput(encoder);
            stream.ThrowIfFailed();
            Check(status, "JxlEncoderFlushInput");
            var encoded = stream.Encoded();
            failed = false;
            return encoded;
        }
        finally
        {
            JxlEncoderDestroy(encoder);
            ReleaseRunner(runner, threads, destroy: failed);
            if (handle.IsAllocated) handle.Free();
            stream?.Dispose();
        }
    }

    public static bool ThreadsAvailable => IsAvailable && Threads.Value is not null;

    private sealed class ThreadsLibrary(IntPtr create, IntPtr destroy, IntPtr runner)
    {
        public delegate* unmanaged<IntPtr, nuint, IntPtr> Create { get; } = (delegate* unmanaged<IntPtr, nuint, IntPtr>)create;
        public delegate* unmanaged<IntPtr, void> Destroy { get; } = (delegate* unmanaged<IntPtr, void>)destroy;
        public IntPtr Runner { get; } = runner;
    }

    private static readonly Lazy<ThreadsLibrary?> Threads = new(LoadThreads);

    private static readonly string[] ThreadsFileNames =
        ["jxl_threads.dll", "libjxl_threads.so.0.12", "libjxl_threads.so.0.11", "libjxl_threads.0.12.dylib", "libjxl_threads.0.11.dylib"];

    private static ThreadsLibrary? LoadThreads()
    {
        foreach (var path in ThreadsFileNames.Select(file => Path.Combine(AppContext.BaseDirectory, file)).Where(File.Exists))
        {
            if (!NativeLibrary.TryLoad(path, out var library)) continue;
            if (NativeLibrary.TryGetExport(library, "JxlThreadParallelRunnerCreate", out var create)
                && NativeLibrary.TryGetExport(library, "JxlThreadParallelRunnerDestroy", out var destroy)
                && NativeLibrary.TryGetExport(library, "JxlThreadParallelRunner", out var runner))
                return new ThreadsLibrary(create, destroy, runner);

            NativeLibrary.Free(library);
        }

        return null;
    }

    private const int MaxPooledRunners = 2;
    private const long ParallelDecodeMinPixels = 2_000_000;
    private static readonly TimeSpan RunnerIdleTimeout = TimeSpan.FromSeconds(15);
    private static readonly Lock RunnerPoolGate = new();
    private static readonly List<(int Threads, IntPtr Runner)> RunnerPool = [];
    private static Timer? s_runnerIdleTimer;
    private static int s_trimHookRegistered;

    [ThreadStatic] private static int t_runnersAttached;
    [ThreadStatic] private static int t_decodeRunnersAttached;
    [ThreadStatic] private static bool t_withoutThreadsLibrary;

    internal static int RunnersAttachedOnThisThread => t_runnersAttached;
    internal static int DecodeRunnersAttachedOnThisThread => t_decodeRunnersAttached;

    internal static int PooledRunnerCount
    {
        get { lock (RunnerPoolGate) return RunnerPool.Count; }
    }

    internal static int DecodeThreads => Math.Clamp(Environment.ProcessorCount, 1, 4);

    internal static IDisposable WithoutThreadsLibraryOnThisThread()
    {
        t_withoutThreadsLibrary = true;
        return new ThreadsLibraryRestore();
    }

    private sealed class ThreadsLibraryRestore : IDisposable
    {
        public void Dispose() => t_withoutThreadsLibrary = false;
    }

    public static void ReleaseRunners()
    {
        IntPtr[]? toDestroy;
        lock (RunnerPoolGate)
        {
            if (RunnerPool.Count == 0) return;
            toDestroy = new IntPtr[RunnerPool.Count];
            for (var i = 0; i < RunnerPool.Count; i++) toDestroy[i] = RunnerPool[i].Runner;
            RunnerPool.Clear();
            s_runnerIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        if (Threads.Value is not { } library) return;
        foreach (var runner in toDestroy) library.Destroy(runner);
    }

    private static IntPtr RentRunner(ThreadsLibrary library, int threads)
    {
        lock (RunnerPoolGate)
        {
            for (var i = RunnerPool.Count - 1; i >= 0; i--)
            {
                if (RunnerPool[i].Threads == threads)
                {
                    var reused = RunnerPool[i].Runner;
                    RunnerPool.RemoveAt(i);
                    return reused;
                }
            }
        }

        return library.Create(IntPtr.Zero, (nuint)threads);
    }

    // Call only after the encoder or decoder using runner has been destroyed.
    private static void ReleaseRunner(IntPtr runner, int threads, bool destroy)
    {
        if (runner == IntPtr.Zero || Threads.Value is not { } library) return;
        if (destroy || threads <= 1)
        {
            library.Destroy(runner);
            return;
        }

        if (Interlocked.Exchange(ref s_trimHookRegistered, 1) == 0)
            NativeHeap.RegisterTrimHook(ReleaseRunners);

        var evicted = IntPtr.Zero;
        lock (RunnerPoolGate)
        {
            if (RunnerPool.Count >= MaxPooledRunners)
            {
                evicted = RunnerPool[0].Runner;
                RunnerPool.RemoveAt(0);
            }

            RunnerPool.Add((threads, runner));
            s_runnerIdleTimer ??= new Timer(static _ => ReleaseRunners(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            s_runnerIdleTimer.Change(RunnerIdleTimeout, Timeout.InfiniteTimeSpan);
        }

        if (evicted != IntPtr.Zero) library.Destroy(evicted);
    }

    private static IntPtr AttachRunner(IntPtr handle, int threads, bool isDecode)
    {
        if (threads <= 1 || t_withoutThreadsLibrary || Threads.Value is not { } library) return IntPtr.Zero;
        var runner = RentRunner(library, threads);
        if (runner == IntPtr.Zero) return IntPtr.Zero;

        var status = isDecode
            ? JxlDecoderSetParallelRunner(handle, library.Runner, runner)
            : JxlEncoderSetParallelRunner(handle, library.Runner, runner);
        if (status != StatusSuccess)
        {
            library.Destroy(runner);
            return IntPtr.Zero;
        }

        if (isDecode) t_decodeRunnersAttached++;
        else t_runnersAttached++;
        return runner;
    }

    private static IntPtr CreateEncoder(int width, int height, int bands, float distance, int effort, out IntPtr settings)
    {
        var encoder = JxlEncoderCreate(IntPtr.Zero);
        if (encoder == IntPtr.Zero) throw new JpegXlException("JxlEncoderCreate");
        try
        {
            var info = new int[BasicInfoInts];
            JxlEncoderInitBasicInfo(info);
            info[InfoXSize] = width;
            info[InfoYSize] = height;
            info[InfoBitsPerSample] = 8;
            info[InfoColorChannels] = bands;
            info[InfoExtraChannels] = 0;
            info[InfoUsesOriginalProfile] = 0;
            Check(JxlEncoderSetBasicInfo(encoder, info), "JxlEncoderSetBasicInfo");

            var colour = new byte[ColorEncodingBytes];
            JxlColorEncodingSetToSRGB(colour, bands == 1 ? 1 : 0);
            Check(JxlEncoderSetColorEncoding(encoder, colour), "JxlEncoderSetColorEncoding");

            settings = JxlEncoderFrameSettingsCreate(encoder, IntPtr.Zero);
            if (settings == IntPtr.Zero) throw new JpegXlException("JxlEncoderFrameSettingsCreate");
            Check(JxlEncoderSetFrameDistance(settings, distance), "JxlEncoderSetFrameDistance");
            Check(JxlEncoderFrameSettingsSetOption(settings, FrameSettingEffort, effort), "effort");
            return encoder;
        }
        catch
        {
            JxlEncoderDestroy(encoder);
            throw;
        }
    }

    // Holds rows, lent buffers, growing output buffer, and first callback failure (callbacks must never throw into libjxl).
    private sealed class RowStream : IDisposable
    {
        private readonly IJpegXlRows _rows;
        private readonly int _bands;
        private readonly List<(IntPtr At, IntPtr Rows)> _lent = new(8);
        private readonly byte[] _blank;
        private Exception? _failure;
        private IntPtr _output;
        private long _capacity;
        private long _position;
        private long _length;

        public RowStream(IJpegXlRows rows, int width, int bands, int initialOutput)
        {
            _rows = rows;
            _bands = bands;
            _blank = GC.AllocateArray<byte>(width * bands, pinned: true);
            _output = Marshal.AllocHGlobal(initialOutput);
            _capacity = initialOutput;
        }

        public int Bands => _bands;

        public IntPtr Lend(int x, int y, int count, out nuint rowBytes)
        {
            if (_failure is null)
            {
                var start = IntPtr.Zero;
                try
                {
                    start = _rows.Acquire(y, count, out var stride);
                    var at = start + x * _bands;
                    _lent.Add((at, start));
                    rowBytes = (nuint)stride;
                    return at;
                }
                catch (Exception ex)
                {
                    _failure = ex;
                    if (start != IntPtr.Zero) ReleaseRows(start);
                }
            }

            return Blank(out rowBytes);
        }

        // Zeroed row lent with stride 0 after a failure until libjxl next requests output and is stopped.
        public IntPtr Blank(out nuint rowBytes)
        {
            rowBytes = 0;
            return Marshal.UnsafeAddrOfPinnedArrayElement(_blank, 0);
        }

        public void Return(IntPtr buffer)
        {
            var i = _lent.FindIndex(lent => lent.At == buffer);
            if (i < 0) return;
            var start = _lent[i].Rows;
            _lent.RemoveAt(i);
            ReleaseRows(start);
        }

        private void ReleaseRows(IntPtr start)
        {
            try { _rows.Release(start); }
            catch (Exception ex) { _failure ??= ex; }
        }

        // libjxl holds at most one output buffer at a time, so ReAllocHGlobal never moves a live buffer.
        public IntPtr OutputBuffer(ref nuint size)
        {
            if (_failure is not null)
            {
                size = 0;
                return IntPtr.Zero;
            }

            var wanted = _position + (long)Math.Max(size, 4096);
            if (wanted > _capacity)
            {
                var capacity = Math.Max(wanted, _capacity * 2);
                if (capacity > Array.MaxLength) throw new JpegXlException("The codestream does not fit in one buffer.");
                _output = Marshal.ReAllocHGlobal(_output, (IntPtr)capacity);
                _capacity = capacity;
            }

            size = (nuint)(_capacity - _position);
            return _output + (nint)_position;
        }

        public void Written(nuint bytes)
        {
            _position += (long)bytes;
            _length = Math.Max(_length, _position);
        }

        public void Seek(ulong position) => _position = (long)position;
        public void Fail(Exception ex) => _failure ??= ex;
        public void ThrowIfFailed() { if (_failure is not null) ExceptionDispatchInfo.Throw(_failure); }

        public byte[] Encoded()
        {
            var bytes = new byte[_length];
            Marshal.Copy(_output, bytes, 0, bytes.Length);
            return bytes;
        }

        public void Dispose()
        {
            while (_lent.Count > 0) Return(_lent[^1].At);
            Marshal.FreeHGlobal(_output);
            _output = IntPtr.Zero;
        }
    }

    private static RowStream StreamOf(IntPtr opaque) => (RowStream)GCHandle.FromIntPtr(opaque).Target!;

    private static readonly byte[] NoStreamBlank = GC.AllocateArray<byte>(64 * 1024, pinned: true);

    private static void Fail(IntPtr opaque, Exception ex)
    {
        try { StreamOf(opaque).Fail(ex); }
        catch { /* Nothing to record it in; the encode still ends on the refused output. */ }
    }

    private delegate void FormatCallback(IntPtr opaque, ref PixelFormat format);
    private delegate void ExtraFormatCallback(IntPtr opaque, nuint index, ref PixelFormat format);
    private delegate IntPtr DataCallback(IntPtr opaque, nuint x, nuint y, nuint columns, nuint count, out nuint rowBytes);
    private delegate IntPtr ExtraDataCallback(IntPtr opaque, nuint index, nuint x, nuint y, nuint columns, nuint count, out nuint rowBytes);
    private delegate void ReleaseBufferCallback(IntPtr opaque, IntPtr buffer);
    private delegate IntPtr GetBufferCallback(IntPtr opaque, ref nuint size);
    private delegate void WrittenCallback(IntPtr opaque, nuint bytes);
    private delegate void SeekCallback(IntPtr opaque, ulong position);

    // Static delegates outlive every encode holding their function pointers; none may throw.
    private static readonly FormatCallback ColourFormat = (IntPtr opaque, ref PixelFormat format) =>
    {
        try { format = new PixelFormat((uint)StreamOf(opaque).Bands, TypeUint8, 0, 0); }
        catch (Exception ex) { Fail(opaque, ex); }
    };

    private static readonly DataCallback ColourData = (IntPtr opaque, nuint x, nuint y, nuint _, nuint count, out nuint rowBytes) =>
    {
        try { return StreamOf(opaque).Lend((int)x, (int)y, (int)count, out rowBytes); }
        catch (Exception ex) { return BlankAfter(opaque, ex, out rowBytes); }
    };

    private static readonly ExtraFormatCallback ExtraFormat = (IntPtr _, nuint _, ref PixelFormat format) =>
        format = new PixelFormat(1, TypeUint8, 0, 0);

    private static readonly ExtraDataCallback ExtraData = (IntPtr opaque, nuint _, nuint _, nuint _, nuint _, nuint _, out nuint rowBytes) =>
    {
        try { return StreamOf(opaque).Blank(out rowBytes); }
        catch (Exception ex) { return BlankAfter(opaque, ex, out rowBytes); }
    };

    private static IntPtr BlankAfter(IntPtr opaque, Exception ex, out nuint rowBytes)
    {
        Fail(opaque, ex);
        rowBytes = 0;
        return Marshal.UnsafeAddrOfPinnedArrayElement(NoStreamBlank, 0);
    }

    private static readonly ReleaseBufferCallback ReleaseBuffer = (opaque, buffer) =>
    {
        try { StreamOf(opaque).Return(buffer); }
        catch (Exception ex) { Fail(opaque, ex); }
    };

    // Returning null + size 0 tells libjxl to stop.
    private static readonly GetBufferCallback GetBuffer = (IntPtr opaque, ref nuint size) =>
    {
        try { return StreamOf(opaque).OutputBuffer(ref size); }
        catch (Exception ex)
        {
            Fail(opaque, ex);
            size = 0;
            return IntPtr.Zero;
        }
    };

    private static readonly WrittenCallback Written = (opaque, bytes) =>
    {
        try { StreamOf(opaque).Written(bytes); }
        catch (Exception ex) { Fail(opaque, ex); }
    };

    private static readonly SeekCallback Seek = (opaque, position) =>
    {
        try { StreamOf(opaque).Seek(position); }
        catch (Exception ex) { Fail(opaque, ex); }
    };

    private static readonly SeekCallback Finalized = (_, _) => { };

    private static readonly IntPtr[] InputCallbacks =
    [
        Marshal.GetFunctionPointerForDelegate(ColourFormat),
        Marshal.GetFunctionPointerForDelegate(ColourData),
        Marshal.GetFunctionPointerForDelegate(ExtraFormat),
        Marshal.GetFunctionPointerForDelegate(ExtraData),
        Marshal.GetFunctionPointerForDelegate(ReleaseBuffer)
    ];

    private static readonly IntPtr[] OutputCallbacks =
    [
        Marshal.GetFunctionPointerForDelegate(GetBuffer),
        Marshal.GetFunctionPointerForDelegate(Written),
        Marshal.GetFunctionPointerForDelegate(Seek),
        Marshal.GetFunctionPointerForDelegate(Finalized)
    ];

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ChunkedSource(IntPtr opaque)
    {
        private readonly IntPtr _opaque = opaque;
        private readonly IntPtr _colourFormat = InputCallbacks[0];
        private readonly IntPtr _colourData = InputCallbacks[1];
        private readonly IntPtr _extraFormat = InputCallbacks[2];
        private readonly IntPtr _extraData = InputCallbacks[3];
        private readonly IntPtr _release = InputCallbacks[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct OutputProcessor(IntPtr opaque)
    {
        private readonly IntPtr _opaque = opaque;
        private readonly IntPtr _getBuffer = OutputCallbacks[0];
        private readonly IntPtr _releaseBuffer = OutputCallbacks[1];
        private readonly IntPtr _seek = OutputCallbacks[2];
        private readonly IntPtr _finalized = OutputCallbacks[3];
    }

    public static (byte[] Pixels, int Width, int Height, int Bands) Decode(byte[] data, long maxPixels, int maxThreads = 0) =>
        Decode(data.AsSpan(), maxPixels, maxThreads);

    public static (byte[] Pixels, int Width, int Height, int Bands) Decode(ReadOnlySpan<byte> data, long maxPixels, int maxThreads = 0)
    {
        var (native, length, width, height, bands) = DecodeNative(data, maxPixels, maxThreads);
        try
        {
            var pixels = GC.AllocateUninitializedArray<byte>((int)length);
            new ReadOnlySpan<byte>((void*)native, pixels.Length).CopyTo(pixels);
            return (pixels, width, height, bands);
        }
        finally { Marshal.FreeHGlobal(native); }
    }

    internal static (IntPtr Pixels, long ByteLength, int Width, int Height, int Bands) DecodeNative(byte[] data, long maxPixels, int maxThreads = 0) =>
        DecodeNative(data.AsSpan(), maxPixels, maxThreads);

    internal static (IntPtr Pixels, long ByteLength, int Width, int Height, int Bands) DecodeNative(ReadOnlySpan<byte> data, long maxPixels, int maxThreads = 0)
    {
        EnsureAvailable();
        var decoder = JxlDecoderCreate(IntPtr.Zero);
        if (decoder == IntPtr.Zero) throw new JpegXlException("JxlDecoderCreate");
        var pixels = IntPtr.Zero;
        var runner = IntPtr.Zero;
        var runnerThreads = 0;
        var failed = true;
        var desiredThreads = maxThreads > 0 ? Math.Clamp(maxThreads, 1, 4) : DecodeThreads;
        fixed (byte* inputPtr = data)
        {
            try
            {
                Check(JxlDecoderSubscribeEvents(decoder, DecBasicInfo | DecFullImage), "JxlDecoderSubscribeEvents");
                Check(JxlDecoderSetInput(decoder, (IntPtr)inputPtr, (nuint)data.Length), "JxlDecoderSetInput");
                JxlDecoderCloseInput(decoder);

                long byteLength = 0;
                int width = 0, height = 0, bands = 0;
                var format = default(PixelFormat);
                var parallelTried = false;
                while (true)
                {
                    var status = JxlDecoderProcessInput(decoder);
                    switch (status)
                    {
                        case DecBasicInfo:
                            var info = new int[BasicInfoInts];
                            Check(JxlDecoderGetBasicInfo(decoder, info), "JxlDecoderGetBasicInfo");
                            width = info[InfoXSize];
                            height = info[InfoYSize];
                            bands = info[InfoColorChannels] == 1 ? 1 : 3;
                            if (width <= 0 || height <= 0 || (long)width * height > maxPixels)
                                throw new JpegXlException($"{width}x{height} is over the size limit");

                            if (!parallelTried && (long)width * height > ParallelDecodeMinPixels && desiredThreads > 1
                                && !t_withoutThreadsLibrary && Threads.Value is not null)
                            {
                                parallelTried = true;
                                JxlDecoderReset(decoder);
                                runner = AttachRunner(decoder, desiredThreads, isDecode: true);
                                if (runner != IntPtr.Zero) runnerThreads = desiredThreads;
                                Check(JxlDecoderSubscribeEvents(decoder, DecBasicInfo | DecFullImage), "JxlDecoderSubscribeEvents");
                                Check(JxlDecoderSetInput(decoder, (IntPtr)inputPtr, (nuint)data.Length), "JxlDecoderSetInput");
                                JxlDecoderCloseInput(decoder);
                                continue;
                            }

                            format = new PixelFormat((uint)bands, TypeUint8, 0, 0);
                            break;
                        case DecNeedImageOutBuffer:
                            if (pixels != IntPtr.Zero) throw new JpegXlException("more than one frame");
                            Check(JxlDecoderImageOutBufferSize(decoder, ref format, out var size), "JxlDecoderImageOutBufferSize");
                            if ((long)size != (long)width * height * bands) throw new JpegXlException("unexpected output size");
                            byteLength = (long)size;
                            pixels = Marshal.AllocHGlobal((nint)byteLength);
                            Check(JxlDecoderSetImageOutBuffer(decoder, ref format, pixels, size), "JxlDecoderSetImageOutBuffer");
                            break;
                        case DecFullImage:
                            break;
                        case StatusSuccess:
                            if (pixels == IntPtr.Zero) throw new JpegXlException("no image");
                            var result = pixels;
                            pixels = IntPtr.Zero;
                            failed = false;
                            return (result, byteLength, width, height, bands);
                        default:
                            throw new JpegXlException($"JxlDecoderProcessInput returned {status}");
                    }
                }
            }
            finally
            {
                if (pixels != IntPtr.Zero) Marshal.FreeHGlobal(pixels);
                JxlDecoderDestroy(decoder);
                ReleaseRunner(runner, runnerThreads, destroy: failed);
            }
        }
    }

    public static bool HasSignature(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(CodestreamSignature) || bytes.StartsWith(ContainerSignature);

    private static ReadOnlySpan<byte> CodestreamSignature => [0xFF, 0x0A];
    private static ReadOnlySpan<byte> ContainerSignature => [0, 0, 0, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A];

    public static (int Width, int Height) ReadSize(byte[] data) => ReadSize(data.AsSpan());

    public static (int Width, int Height) ReadSize(ReadOnlySpan<byte> data)
    {
        var (width, height, _) = ReadHeader(data);
        return (width, height);
    }

    public static (int Width, int Height, int Bands) ReadHeader(byte[] data) => ReadHeader(data.AsSpan());

    public static (int Width, int Height, int Bands) ReadHeader(ReadOnlySpan<byte> data)
    {
        EnsureAvailable();
        var decoder = JxlDecoderCreate(IntPtr.Zero);
        if (decoder == IntPtr.Zero) throw new JpegXlException("JxlDecoderCreate");
        fixed (byte* inputPtr = data)
        {
            try
            {
                Check(JxlDecoderSubscribeEvents(decoder, DecBasicInfo), "JxlDecoderSubscribeEvents");
                Check(JxlDecoderSetInput(decoder, (IntPtr)inputPtr, (nuint)data.Length), "JxlDecoderSetInput");
                JxlDecoderCloseInput(decoder);
                var status = JxlDecoderProcessInput(decoder);
                if (status != DecBasicInfo) throw new JpegXlException($"JxlDecoderProcessInput returned {status}");
                var info = new int[BasicInfoInts];
                Check(JxlDecoderGetBasicInfo(decoder, info), "JxlDecoderGetBasicInfo");
                return (info[InfoXSize], info[InfoYSize], info[InfoColorChannels] == 1 ? 1 : 3);
            }
            finally { JxlDecoderDestroy(decoder); }
        }
    }

    private static void Check(int status, string call)
    {
        if (status != StatusSuccess) throw new JpegXlException($"{call} returned {status}");
    }

    private static void EnsureAvailable()
    {
        if (!IsAvailable) throw new JpegXlException("libjxl 0.11 or newer is not installed beside Maki");
    }

    private static uint Probe()
    {
        try { return JxlEncoderVersion() == JxlDecoderVersion() ? JxlEncoderVersion() : 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return 0; }
    }

    private static readonly string[] FileNames = ["jxl.dll", "libjxl.so.0.12", "libjxl.so.0.11", "libjxl.0.12.dylib", "libjxl.0.11.dylib"];

    public static string? LibraryFile =>
        FileNames.Select(file => Path.Combine(AppContext.BaseDirectory, file)).FirstOrDefault(File.Exists);

    // Throws instead of returning zero so the runtime never probes system paths for an untested distro libjxl.
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return IntPtr.Zero;
        if (LibraryFile is { } path && NativeLibrary.TryLoad(path, out var handle)) return handle;
        throw new DllNotFoundException($"libjxl is not beside Maki in {AppContext.BaseDirectory}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelFormat(uint NumChannels, int DataType, int Endianness, nuint Align);

    [DllImport(Library)] private static extern uint JxlEncoderVersion();
    [DllImport(Library)] private static extern uint JxlDecoderVersion();
    [DllImport(Library)] private static extern IntPtr JxlEncoderCreate(IntPtr memoryManager);
    [DllImport(Library)] private static extern void JxlEncoderDestroy(IntPtr encoder);
    [DllImport(Library)] private static extern void JxlEncoderInitBasicInfo([Out] int[] info);
    [DllImport(Library)] private static extern int JxlEncoderSetBasicInfo(IntPtr encoder, [In] int[] info);
    [DllImport(Library)] private static extern void JxlColorEncodingSetToSRGB([Out] byte[] colour, int isGrey);
    [DllImport(Library)] private static extern int JxlEncoderSetColorEncoding(IntPtr encoder, [In] byte[] colour);
    [DllImport(Library)] private static extern IntPtr JxlEncoderFrameSettingsCreate(IntPtr encoder, IntPtr source);
    [DllImport(Library)] private static extern int JxlEncoderSetFrameDistance(IntPtr settings, float distance);
    [DllImport(Library)] private static extern int JxlEncoderFrameSettingsSetOption(IntPtr settings, int option, long value);
    [DllImport(Library)] private static extern int JxlEncoderAddChunkedFrame(IntPtr settings, int isLastFrame, ChunkedSource source);
    [DllImport(Library)] private static extern int JxlEncoderSetOutputProcessor(IntPtr encoder, OutputProcessor processor);
    [DllImport(Library)] private static extern int JxlEncoderFlushInput(IntPtr encoder);
    [DllImport(Library)] private static extern int JxlEncoderSetParallelRunner(IntPtr encoder, IntPtr runner, IntPtr runnerOpaque);
    [DllImport(Library)] private static extern IntPtr JxlDecoderCreate(IntPtr memoryManager);
    [DllImport(Library)] private static extern void JxlDecoderDestroy(IntPtr decoder);
    [DllImport(Library)] private static extern void JxlDecoderReset(IntPtr decoder);
    [DllImport(Library)] private static extern int JxlDecoderSetParallelRunner(IntPtr decoder, IntPtr runner, IntPtr runnerOpaque);
    [DllImport(Library)] private static extern int JxlDecoderSubscribeEvents(IntPtr decoder, int events);
    [DllImport(Library)] private static extern int JxlDecoderSetInput(IntPtr decoder, IntPtr data, nuint size);
    [DllImport(Library)] private static extern void JxlDecoderCloseInput(IntPtr decoder);
    [DllImport(Library)] private static extern int JxlDecoderProcessInput(IntPtr decoder);
    [DllImport(Library)] private static extern int JxlDecoderGetBasicInfo(IntPtr decoder, [Out] int[] info);
    [DllImport(Library)] private static extern int JxlDecoderImageOutBufferSize(IntPtr decoder, ref PixelFormat format, out nuint size);
    [DllImport(Library)] private static extern int JxlDecoderSetImageOutBuffer(IntPtr decoder, ref PixelFormat format, IntPtr buffer, nuint size);
}

public sealed class JpegXlException(string message) : Exception(message);

public interface IJpegXlRows
{
    IntPtr Acquire(int top, int count, out int stride);
    void Release(IntPtr rows);
}
