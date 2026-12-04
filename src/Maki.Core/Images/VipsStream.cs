using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using NetVips;

namespace Maki.Core.Images;

/// <summary>
/// Supplies pixels to <see cref="VipsStream"/> as libvips pulls strips for encoding, so the whole upscaled
/// frame does not have to sit in one buffer first. Called from libvips worker threads (up to
/// <see cref="ImageCodec.EncoderThreads"/>). Throwing aborts the encode and propagates to the caller.
/// </summary>
public interface IVipsRows
{
    void CopyRows(int left, int top, int width, int height, IntPtr dest, int destStride);
}

/// <summary>
/// Streams rows directly into libvips's JPEG and WebP savers through <c>vips_image_generate</c>, using the
/// same bundled <c>libvips</c> binary NetVips loads and non-variadic GObject/VipsOperation calls so the ABI
/// stays portable across x64 and ARM64. Output bytes match <c>JpegsaveBuffer</c> and <c>WebpsaveBuffer</c>.
/// </summary>
public static unsafe class VipsStream
{
    private const int FormatUchar = 0;
    private const int CodingNone = 0;
    private const int InterpretationBw = 1;
    private const int InterpretationSrgb = 22;
    private const int DemandFatStrip = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct VipsRect
    {
        public int Left;
        public int Top;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GTypeQuery
    {
        public nuint Type;
        public IntPtr TypeName;
        public uint ClassSize;
        public uint InstanceSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GValueRaw
    {
        public nuint Type;
        public ulong Data0;
        public ulong Data1;
        public ulong Pad;
    }

    private sealed class Api
    {
        public int ValidOffset { get; init; }
        public int DataOffset { get; init; }
        public int BplOffset { get; init; }

        public delegate* unmanaged[Cdecl]<IntPtr> VipsImageNew { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, int, int, double, double, void> VipsImageInitFields { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, int> VipsImagePipelineArray { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int> VipsImageGenerate { get; init; }
        public delegate* unmanaged[Cdecl]<nuint> VipsImageGetType { get; init; }
        public delegate* unmanaged[Cdecl]<nuint> VipsBlobGetType { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, nuint*, IntPtr> VipsBlobGet { get; init; }
        public delegate* unmanaged[Cdecl]<byte*, IntPtr> VipsOperationNew { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, int> VipsObjectSetFromString { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, IntPtr> VipsCacheOperationBuild { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, void> VipsObjectUnrefOutputs { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr> VipsErrorBuffer { get; init; }
        public delegate* unmanaged[Cdecl]<void> VipsErrorClear { get; init; }
        public delegate* unmanaged[Cdecl]<GValueRaw*, nuint, GValueRaw*> GValueInit { get; init; }
        public delegate* unmanaged[Cdecl]<GValueRaw*, IntPtr, void> GValueSetObject { get; init; }
        public delegate* unmanaged[Cdecl]<GValueRaw*, IntPtr> GValueGetBoxed { get; init; }
        public delegate* unmanaged[Cdecl]<GValueRaw*, void> GValueUnset { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, GValueRaw*, void> GObjectSetProperty { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, GValueRaw*, void> GObjectGetProperty { get; init; }
        public delegate* unmanaged[Cdecl]<IntPtr, void> GObjectUnref { get; init; }
    }

    private static readonly Lazy<Api?> Loaded = new(Probe);

    /// <summary>True when libvips's generate API loaded and passed the self-check on this platform.</summary>
    public static bool IsAvailable => Loaded.Value is not null;

    /// <summary>Encodes interleaved 8-bit pixels as JPEG with chroma subsampling on and metadata stripped.</summary>
    public static byte[] EncodeJpeg(IVipsRows rows, int width, int height, int bands, int quality) =>
        Encode(rows, width, height, bands, "jpegsave_buffer\0"u8,
            string.Create(CultureInfo.InvariantCulture, $"Q={quality},subsample_mode=on,keep=none\0"));

    /// <summary>Encodes interleaved 8-bit pixels as WebP with sharp YUV off and metadata stripped.</summary>
    public static byte[] EncodeWebp(IVipsRows rows, int width, int height, int bands, int quality, int effort) =>
        Encode(rows, width, height, bands, "webpsave_buffer\0"u8,
            string.Create(CultureInfo.InvariantCulture, $"Q={quality},effort={effort},smart_subsample=false,keep=none\0"));

    private static byte[] Encode(IVipsRows rows, int width, int height, int bands, ReadOnlySpan<byte> operationName, string options)
    {
        if (bands is not (1 or 3))
        {
            throw new ArgumentOutOfRangeException(nameof(bands), bands, "1 or 3");
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Width and height must be positive.");
        }

        var api = Loaded.Value ?? throw new VipsException("libvips streaming API is not available.");
        var state = new StreamState(rows, api);
        var handle = GCHandle.Alloc(state);
        var image = IntPtr.Zero;
        var op = IntPtr.Zero;
        var built = IntPtr.Zero;
        try
        {
            image = api.VipsImageNew();
            if (image == IntPtr.Zero)
            {
                throw TakeVipsError(api, "vips_image_new failed");
            }

            api.VipsImageInitFields(image, width, height, bands, FormatUchar, CodingNone,
                bands == 1 ? InterpretationBw : InterpretationSrgb, 1.0, 1.0);

            // Empty null-terminated input array (this image is a source with no upstream VipsImages).
            IntPtr noInputs = IntPtr.Zero;
            if (api.VipsImagePipelineArray(image, DemandFatStrip, (IntPtr)(&noInputs)) != 0)
            {
                throw TakeVipsError(api, "vips_image_pipeline_array failed");
            }

            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, int*, int> gen = &GenerateCallback;
            if (api.VipsImageGenerate(image, IntPtr.Zero, (IntPtr)gen, IntPtr.Zero, GCHandle.ToIntPtr(handle), IntPtr.Zero) != 0)
            {
                throw TakeVipsError(api, "vips_image_generate failed");
            }

            fixed (byte* opName = operationName)
            {
                op = api.VipsOperationNew(opName);
            }

            if (op == IntPtr.Zero)
            {
                throw TakeVipsError(api, "vips_operation_new failed");
            }

            var inVal = default(GValueRaw);
            api.GValueInit(&inVal, api.VipsImageGetType());
            try
            {
                api.GValueSetObject(&inVal, image);
                fixed (byte* inProp = "in\0"u8)
                {
                    api.GObjectSetProperty(op, inProp, &inVal);
                }
            }
            finally
            {
                api.GValueUnset(&inVal);
            }

            var optUtf8 = System.Text.Encoding.UTF8.GetBytes(options);
            fixed (byte* optPtr = optUtf8)
            {
                if (api.VipsObjectSetFromString(op, optPtr) != 0)
                {
                    throw TakeVipsError(api, "vips_object_set_from_string failed");
                }
            }

            built = api.VipsCacheOperationBuild(op);
            if (built == IntPtr.Zero)
            {
                var vipsErr = TakeVipsError(api, "vips_cache_operation_build failed");
                state.ThrowIfFailed();
                throw vipsErr;
            }

            // vips_cache_operation_build adds its own ref before returning built, so both built and op must be unreffed.
            state.ThrowIfFailed();

            var outVal = default(GValueRaw);
            api.GValueInit(&outVal, api.VipsBlobGetType());
            try
            {
                fixed (byte* bufProp = "buffer\0"u8)
                {
                    api.GObjectGetProperty(built, bufProp, &outVal);
                }

                var blob = api.GValueGetBoxed(&outVal);
                if (blob == IntPtr.Zero)
                {
                    throw new VipsException("libvips returned an empty output buffer.");
                }

                nuint length = 0;
                var data = api.VipsBlobGet(blob, &length);
                if (data == IntPtr.Zero || length > (nuint)Array.MaxLength)
                {
                    throw new VipsException("libvips returned an invalid output buffer.");
                }

                var result = GC.AllocateUninitializedArray<byte>((int)length);
                if (length > 0)
                {
                    Marshal.Copy(data, result, 0, (int)length);
                }

                return result;
            }
            finally
            {
                api.GValueUnset(&outVal);
            }
        }
        finally
        {
            if (built != IntPtr.Zero)
            {
                api.VipsObjectUnrefOutputs(built);
                api.GObjectUnref(built);
            }

            if (op != IntPtr.Zero)
            {
                api.GObjectUnref(op);
            }

            if (image != IntPtr.Zero)
            {
                api.GObjectUnref(image);
            }

            if (handle.IsAllocated)
            {
                handle.Free();
            }
        }
    }

    private sealed class StreamState(IVipsRows rows, Api api)
    {
        private Exception? _failure;

        public IVipsRows Rows => rows;
        public Api Api => api;
        public bool HasFailed => Volatile.Read(ref _failure) is not null;

        public void RecordFailure(Exception ex) => Interlocked.CompareExchange(ref _failure, ex, null);

        public void ThrowIfFailed()
        {
            if (Volatile.Read(ref _failure) is { } ex)
            {
                ExceptionDispatchInfo.Throw(ex);
            }
        }
    }

    // No managed exception may cross back into libvips; record it and stop the sink cleanly.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GenerateCallback(IntPtr outRegion, IntPtr seq, IntPtr a, IntPtr b, int* stop)
    {
        StreamState? state = null;
        try
        {
            state = (StreamState)GCHandle.FromIntPtr(a).Target!;
            if (state.HasFailed)
            {
                if (stop is not null) *stop = 1;
                return -1;
            }

            var api = state.Api;
            var valid = *(VipsRect*)((byte*)outRegion + api.ValidOffset);
            var data = *(IntPtr*)((byte*)outRegion + api.DataOffset);
            var bpl = *(int*)((byte*)outRegion + api.BplOffset);
            state.Rows.CopyRows(valid.Left, valid.Top, valid.Width, valid.Height, data, bpl);
            return 0;
        }
        catch (Exception ex)
        {
            state?.RecordFailure(ex);
            if (stop is not null) *stop = 1;
            return -1;
        }
    }

    private static VipsException TakeVipsError(Api api, string fallback)
    {
        var ptr = api.VipsErrorBuffer();
        var message = ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
        api.VipsErrorClear();
        return new VipsException(string.IsNullOrWhiteSpace(message) ? fallback : message.Trim());
    }

    private static Api? Probe()
    {
        try
        {
            // Ensure ImageCodec's static constructor has initialized libvips and loaded the bundled library.
            _ = ImageCodec.TrackedMemoryBytes;

            var name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "libvips-42.dll"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libvips.42.dylib"
                : "libvips.so.42";
            if (!NativeLibrary.TryLoad(name, typeof(global::NetVips.NetVips).Assembly, null, out var lib))
            {
                return null;
            }

            if (!TryExport(lib, "vips_image_new", out var pImageNew)
                || !TryExport(lib, "vips_image_init_fields", out var pInitFields)
                || !TryExport(lib, "vips_image_pipeline_array", out var pPipelineArray)
                || !TryExport(lib, "vips_image_generate", out var pGenerate)
                || !TryExport(lib, "vips_image_get_type", out var pImageType)
                || !TryExport(lib, "vips_blob_get_type", out var pBlobType)
                || !TryExport(lib, "vips_blob_get", out var pBlobGet)
                || !TryExport(lib, "vips_operation_new", out var pOpNew)
                || !TryExport(lib, "vips_object_set_from_string", out var pSetFromString)
                || !TryExport(lib, "vips_cache_operation_build", out var pCacheBuild)
                || !TryExport(lib, "vips_object_unref_outputs", out var pUnrefOutputs)
                || !TryExport(lib, "vips_error_buffer", out var pErrBuf)
                || !TryExport(lib, "vips_error_clear", out var pErrClear)
                || !TryExport(lib, "g_value_init", out var pGValInit)
                || !TryExport(lib, "g_value_set_object", out var pGValSetObj)
                || !TryExport(lib, "g_value_get_boxed", out var pGValGetBoxed)
                || !TryExport(lib, "g_value_unset", out var pGValUnset)
                || !TryExport(lib, "g_object_set_property", out var pGObjSetProp)
                || !TryExport(lib, "g_object_get_property", out var pGObjGetProp)
                || !TryExport(lib, "g_object_unref", out var pGObjUnref)
                || !TryExport(lib, "vips_object_get_type", out var pObjType)
                || !TryExport(lib, "g_type_query", out var pTypeQuery)
                || !TryExport(lib, "vips_region_new", out var pRegNew)
                || !TryExport(lib, "vips_region_buffer", out var pRegBuf)
                || !TryExport(lib, "vips_region_paint", out var pRegPaint)
                || !TryExport(lib, "vips_region_width", out var pRegWidth)
                || !TryExport(lib, "vips_region_height", out var pRegHeight))
            {
                return null;
            }

            var vipsObjType = (delegate* unmanaged[Cdecl]<nuint>)pObjType;
            var gTypeQuery = (delegate* unmanaged[Cdecl]<nuint, GTypeQuery*, void>)pTypeQuery;
            GTypeQuery query = default;
            gTypeQuery(vipsObjType(), &query);
            if (query.InstanceSize == 0)
            {
                return null;
            }

            var ptrSize = IntPtr.Size;
            var imOffset = ((int)query.InstanceSize + ptrSize - 1) & ~(ptrSize - 1);
            var validOffset = imOffset + ptrSize;
            var typeOffset = validOffset + sizeof(VipsRect);
            var dataOffset = (typeOffset + sizeof(int) + ptrSize - 1) & ~(ptrSize - 1);
            var bplOffset = dataOffset + ptrSize;

            var imageNew = (delegate* unmanaged[Cdecl]<IntPtr>)pImageNew;
            var initFields = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, int, int, double, double, void>)pInitFields;
            var regNew = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)pRegNew;
            var regBuf = (delegate* unmanaged[Cdecl]<IntPtr, VipsRect*, int>)pRegBuf;
            var regPaint = (delegate* unmanaged[Cdecl]<IntPtr, VipsRect*, int, void>)pRegPaint;
            var regWidth = (delegate* unmanaged[Cdecl]<IntPtr, int>)pRegWidth;
            var regHeight = (delegate* unmanaged[Cdecl]<IntPtr, int>)pRegHeight;
            var unref = (delegate* unmanaged[Cdecl]<IntPtr, void>)pGObjUnref;

            // Self-verify the VipsRegion field offsets on a small synthetic region before trusting them.
            var im = imageNew();
            if (im == IntPtr.Zero) return null;
            try
            {
                initFields(im, 8, 8, 3, FormatUchar, CodingNone, InterpretationSrgb, 1.0, 1.0);
                var reg = regNew(im);
                if (reg == IntPtr.Zero) return null;
                try
                {
                    var rect = new VipsRect { Left = 1, Top = 2, Width = 3, Height = 4 };
                    if (regBuf(reg, &rect) != 0) return null;
                    regPaint(reg, &rect, 0xA5);

                    var imRead = *(IntPtr*)((byte*)reg + imOffset);
                    var validRead = *(VipsRect*)((byte*)reg + validOffset);
                    var dataRead = *(IntPtr*)((byte*)reg + dataOffset);
                    var bplRead = *(int*)((byte*)reg + bplOffset);

                    if (imRead != im
                        || validRead.Left != 1
                        || validRead.Top != 2
                        || validRead.Width != regWidth(reg)
                        || validRead.Height != regHeight(reg)
                        || bplRead != 9
                        || dataRead == IntPtr.Zero
                        || *(byte*)dataRead != 0xA5)
                    {
                        return null;
                    }
                }
                finally
                {
                    unref(reg);
                }
            }
            finally
            {
                unref(im);
            }

            return new Api
            {
                ValidOffset = validOffset,
                DataOffset = dataOffset,
                BplOffset = bplOffset,
                VipsImageNew = imageNew,
                VipsImageInitFields = initFields,
                VipsImagePipelineArray = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, int>)pPipelineArray,
                VipsImageGenerate = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int>)pGenerate,
                VipsImageGetType = (delegate* unmanaged[Cdecl]<nuint>)pImageType,
                VipsBlobGetType = (delegate* unmanaged[Cdecl]<nuint>)pBlobType,
                VipsBlobGet = (delegate* unmanaged[Cdecl]<IntPtr, nuint*, IntPtr>)pBlobGet,
                VipsOperationNew = (delegate* unmanaged[Cdecl]<byte*, IntPtr>)pOpNew,
                VipsObjectSetFromString = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int>)pSetFromString,
                VipsCacheOperationBuild = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)pCacheBuild,
                VipsObjectUnrefOutputs = (delegate* unmanaged[Cdecl]<IntPtr, void>)pUnrefOutputs,
                VipsErrorBuffer = (delegate* unmanaged[Cdecl]<IntPtr>)pErrBuf,
                VipsErrorClear = (delegate* unmanaged[Cdecl]<void>)pErrClear,
                GValueInit = (delegate* unmanaged[Cdecl]<GValueRaw*, nuint, GValueRaw*>)pGValInit,
                GValueSetObject = (delegate* unmanaged[Cdecl]<GValueRaw*, IntPtr, void>)pGValSetObj,
                GValueGetBoxed = (delegate* unmanaged[Cdecl]<GValueRaw*, IntPtr>)pGValGetBoxed,
                GValueUnset = (delegate* unmanaged[Cdecl]<GValueRaw*, void>)pGValUnset,
                GObjectSetProperty = (delegate* unmanaged[Cdecl]<IntPtr, byte*, GValueRaw*, void>)pGObjSetProp,
                GObjectGetProperty = (delegate* unmanaged[Cdecl]<IntPtr, byte*, GValueRaw*, void>)pGObjGetProp,
                GObjectUnref = unref,
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool TryExport(IntPtr library, string symbol, out IntPtr address) =>
        NativeLibrary.TryGetExport(library, symbol, out address);
}
