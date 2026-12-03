using System.Reflection;
using System.Runtime.InteropServices;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The few calls of OpenVINO's C API (<c>openvino_c</c>) the tile loop needs, bound with
/// <see cref="DllImportAttribute"/> against the copy Maki ships in <c>openvino/</c>. The library is
/// loaded by absolute path: on Linux the wheel's <c>$ORIGIN</c> RPATH and on Windows the DLL's own
/// folder resolve its dependencies (core, TBB), and OpenVINO finds the CPU plugin and the ONNX
/// frontend beside its core library. Nothing here loads until <see cref="Load"/> runs.
/// </summary>
internal static class OpenVinoNative
{
    private const string Library = "openvino_c";

    public const int Ok = 0;
    public const int InferCancelled = -13;
    public const uint ElementF16 = 3;
    public const uint ElementF32 = 4;

    private static readonly Lock Gate = new();
    private static IntPtr _handle;
    private static bool _resolverSet;

    /// <summary>The library file inside the shipped folder, by platform.</summary>
    internal static string FileName => OperatingSystem.IsWindows() ? "openvino_c.dll" : "libopenvino_c.so.2641";

    internal static bool IsLoaded
    {
        get
        {
            lock (Gate)
            {
                return _handle != IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Loads <c>openvino_c</c> from <paramref name="folder"/> once per process. A later call with a
    /// different folder keeps the first library: a native library cannot be swapped once loaded.
    /// </summary>
    public static void Load(string folder)
    {
        lock (Gate)
        {
            if (_handle != IntPtr.Zero)
            {
                return;
            }

            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"{FileName} is not in {folder}.", path);
            }

            // One resolver per assembly; nothing else in Maki.Api sets one (libjxl's is on Maki.Core).
            if (!_resolverSet)
            {
                NativeLibrary.SetDllImportResolver(typeof(OpenVinoNative).Assembly, Resolve);
                _resolverSet = true;
            }

            _handle = NativeLibrary.Load(path);
        }
    }

    // Answering zero would let the runtime probe system paths and load some other OpenVINO.
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path) =>
        name != Library ? IntPtr.Zero
        : _handle != IntPtr.Zero ? _handle
        : throw new DllNotFoundException("OpenVINO is not loaded.");

    public static string Version()
    {
        Check(ov_get_openvino_version(out var version), "reading the version");
        try
        {
            return Marshal.PtrToStringUTF8(version.BuildNumber) ?? "unknown";
        }
        finally
        {
            ov_version_free(ref version);
        }
    }

    /// <summary>A device property as text, or null when the device does not have it.</summary>
    public static string? CoreProperty(IntPtr core, string device, string key)
    {
        if (ov_core_get_property(core, device, key, out var value) != Ok)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(value);
        }
        finally
        {
            ov_free(value);
        }
    }

    public static void Check(int status, string what)
    {
        if (status == Ok)
        {
            return;
        }

        if (status == InferCancelled)
        {
            throw new OperationCanceledException($"OpenVINO cancelled {what}.");
        }

        // A fresh new[] copy per call (ov_common.cpp), freed with ov_free. The message is process-global,
        // so a failure on another thread may have replaced it.
        var copy = ov_get_last_err_msg();
        string? message;
        try
        {
            message = copy == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(copy);
        }
        finally
        {
            if (copy != IntPtr.Zero)
            {
                ov_free(copy);
            }
        }

        throw new OpenVinoException($"OpenVINO failed {what} (status {status}): {message?.Trim()}");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OvVersion
    {
        public IntPtr BuildNumber;
        public IntPtr Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OvShape
    {
        public long Rank;
        public IntPtr Dims;
    }

    /// <summary><c>ov_partial_shape_t</c>: the rank as an <c>ov_dimension_t</c> (min, max), then the dimensions.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct OvPartialShape
    {
        public long RankMin;
        public long RankMax;
        public IntPtr Dims;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OvProperty
    {
        public IntPtr Key;
        public IntPtr Value;
    }

    [DllImport(Library)]
    internal static extern int ov_get_openvino_version(out OvVersion version);

    [DllImport(Library)]
    internal static extern void ov_version_free(ref OvVersion version);

    [DllImport(Library)]
    internal static extern IntPtr ov_get_last_err_msg();

    [DllImport(Library)]
    internal static extern void ov_free(IntPtr content);

    [DllImport(Library)]
    internal static extern int ov_core_create(out IntPtr core);

    [DllImport(Library)]
    internal static extern void ov_core_free(IntPtr core);

    /// <summary>Loads only <paramref name="device"/>'s plugin, unlike <c>ov_core_get_available_devices</c>, which loads every one.</summary>
    [DllImport(Library)]
    internal static extern int ov_core_get_property(
        IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string device, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        out IntPtr value);

    [DllImport(Library)]
    internal static extern int ov_core_read_model(
        IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath, IntPtr binPath, out IntPtr model);

    [DllImport(Library)]
    internal static extern int ov_core_read_model_unicode(
        IntPtr core, [MarshalAs(UnmanagedType.LPWStr)] string modelPath, IntPtr binPath, out IntPtr model);

    [DllImport(Library)]
    internal static extern int ov_core_compile_model_props(
        IntPtr core, IntPtr model, [MarshalAs(UnmanagedType.LPUTF8Str)] string device, nuint count,
        [In] OvProperty[] properties, out IntPtr compiledModel);

    [DllImport(Library)]
    internal static extern void ov_model_free(IntPtr model);

    [DllImport(Library)]
    internal static extern int ov_model_const_input_by_index(IntPtr model, nuint index, out IntPtr port);

    [DllImport(Library)]
    internal static extern int ov_model_const_output_by_index(IntPtr model, nuint index, out IntPtr port);

    [DllImport(Library)]
    internal static extern int ov_model_reshape_single_input(IntPtr model, OvPartialShape shape);

    [DllImport(Library)]
    internal static extern int ov_partial_shape_create_static(long rank, [In] long[] dims, out OvPartialShape shape);

    [DllImport(Library)]
    internal static extern void ov_partial_shape_free(ref OvPartialShape shape);

    [DllImport(Library)]
    internal static extern int ov_port_get_element_type(IntPtr port, out uint type);

    [DllImport(Library)]
    internal static extern int ov_const_port_get_shape(IntPtr port, out OvShape shape);

    [DllImport(Library)]
    internal static extern int ov_shape_free(ref OvShape shape);

    [DllImport(Library)]
    internal static extern void ov_output_const_port_free(IntPtr port);

    [DllImport(Library)]
    internal static extern void ov_compiled_model_free(IntPtr compiledModel);

    [DllImport(Library)]
    internal static extern int ov_compiled_model_get_property(
        IntPtr compiledModel, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, out IntPtr value);

    [DllImport(Library)]
    internal static extern int ov_compiled_model_create_infer_request(IntPtr compiledModel, out IntPtr request);

    [DllImport(Library)]
    internal static extern void ov_infer_request_free(IntPtr request);

    [DllImport(Library)]
    internal static extern int ov_infer_request_set_input_tensor_by_index(IntPtr request, nuint index, IntPtr tensor);

    [DllImport(Library)]
    internal static extern int ov_infer_request_set_output_tensor_by_index(IntPtr request, nuint index, IntPtr tensor);

    [DllImport(Library)]
    internal static extern int ov_infer_request_start_async(IntPtr request);

    [DllImport(Library)]
    internal static extern int ov_infer_request_wait(IntPtr request);

    [DllImport(Library)]
    internal static extern int ov_infer_request_cancel(IntPtr request);

    [DllImport(Library)]
    internal static extern int ov_tensor_create_from_host_ptr(uint type, OvShape shape, IntPtr hostPointer, out IntPtr tensor);

    [DllImport(Library)]
    internal static extern void ov_tensor_free(IntPtr tensor);
}

internal sealed class OpenVinoException(string message) : Exception(message);
