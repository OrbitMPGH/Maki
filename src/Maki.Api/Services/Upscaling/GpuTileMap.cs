using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Core.Storage;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The file the server and the GPU worker both map, so tiles never pass through a pipe: <see cref="Slots"/> slots,
/// each an input (a context tile as interleaved 8-bit RGB) and an output (the model's result the same way), sized
/// for the hard limits whatever the model. The server creates it and deletes the name once the child has it open.
/// Linux puts it in <c>/dev/shm</c> when that has room, else the temp folder.
/// </summary>
internal sealed unsafe class GpuTileMap : IDisposable
{
    public const int Slots = 4;

    /// <summary>The largest context a GPU tile has: a 256 px tile and the widest supported pad on both sides.</summary>
    public const int MaxContext = UpscaleTiling.GpuTileSize + 2 * UpscaleTiling.MaxContextPad;

    public const int MaxModelScale = 4;
    public const int InputBytes = MaxContext * MaxContext * 3;
    public const int OutputBytes = MaxContext * MaxModelScale * MaxContext * MaxModelScale * 3;

    /// <summary>Each slot starts on a page.</summary>
    public const long SlotBytes = (InputBytes + OutputBytes + 4095L) / 4096 * 4096;

    public const long Length = Slots * SlotBytes;

    private const long ShmRoom = 32L << 20;

    private readonly FileStream _file;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _base;

    private GpuTileMap(string path, FileStream file)
    {
        Path = path;
        _file = file;
        try
        {
            _map = MemoryMappedFile.CreateFromFile(file, null, Length, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None,
                leaveOpen: true);
            _view = _map.CreateViewAccessor(0, Length, MemoryMappedFileAccess.ReadWrite);
            byte* pointer = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            _base = pointer + _view.PointerOffset;
        }
        catch
        {
            _view?.Dispose();
            _map?.Dispose();
            file.Dispose();
            throw;
        }
    }

    public string Path { get; }

    /// <summary>Where a new map goes: <c>/dev/shm</c> on Linux with 32 MB free (Docker gives 64 MB), else the temp folder.</summary>
    internal static string Folder() =>
        OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") && DiskSpace.AvailableFor("/dev/shm") >= ShmRoom
            ? "/dev/shm"
            : System.IO.Path.GetTempPath();

    public static GpuTileMap Create(string folder)
    {
        var path = System.IO.Path.Combine(folder, $"maki-gpu-{Environment.ProcessId}-{Guid.NewGuid():N}.map");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            file.SetLength(Length);
        }
        catch
        {
            file.Dispose();
            TryDelete(path);
            throw;
        }

        return new GpuTileMap(path, file);
    }

    public static GpuTileMap Open(string path) =>
        new(path, new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete));

    public Span<byte> Input(int slot, int length) => Region(slot, 0, length, InputBytes);

    public Span<byte> Output(int slot, int length) => Region(slot, InputBytes, length, OutputBytes);

    private Span<byte> Region(int slot, long offset, int length, int most)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)slot, (uint)(Slots - 1), nameof(slot));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, most);
        ObjectDisposedException.ThrowIf(_base == null, this);
        return new Span<byte>(_base + slot * SlotBytes + offset, length);
    }

    /// <summary>Deletes the name; the mapping lives on in both processes. A file that cannot go yet goes at <see cref="Dispose"/>.</summary>
    public void Unlink() => TryDelete(Path);

    public void Dispose()
    {
        if (_base == null)
        {
            return;
        }

        _base = null;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _map.Dispose();
        _file.Dispose();
        TryDelete(Path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class SharedTileBacking(int resizedCapacity, int columnsCapacity)
{
    public int[] Columns { get; } = new int[columnsCapacity];
    public byte[] Resized { get; } = resizedCapacity == 0 ? [] : GC.AllocateUninitializedArray<byte>(resizedCapacity);

    public bool Fits(int resizedLength, int contextWidth) =>
        (resizedLength == 0 ? Resized.Length == 0 : Resized.Length >= resizedLength)
        && Columns.Length >= contextWidth;
}

internal sealed class SharedTileBufferPool
{
    private readonly Lock _gate = new();
    private readonly List<SharedTileBacking> _entries = [];
    private bool _disposed;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public SharedTileBuffers Rent(GpuTileMap map, int slot, int crop, int contextWidth, int contextHeight, int modelScale, int outputScale)
    {
        var reqResized = modelScale == outputScale
            ? 0
            : (contextWidth - 2 * crop) * outputScale * (contextHeight - 2 * crop) * outputScale * 3;

        SharedTileBacking? backing = null;
        lock (_gate)
        {
            if (!_disposed)
            {
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    if (_entries[i].Fits(reqResized, contextWidth))
                    {
                        backing = _entries[i];
                        _entries.RemoveAt(i);
                        break;
                    }
                }

                // Drop the oldest non-fitting entry if present so incompatible shapes do not pin a slot.
                if (backing is null && _entries.Count > 0)
                {
                    _entries.RemoveAt(0);
                }
            }
        }

        backing ??= new SharedTileBacking(reqResized, contextWidth);
        return new SharedTileBuffers(map, slot, backing, this, crop, contextWidth, contextHeight, modelScale, outputScale);
    }

    public void Return(SharedTileBacking backing)
    {
        lock (_gate)
        {
            if (_disposed || _entries.Count >= GpuTileMap.Slots)
            {
                return;
            }

            _entries.Add(backing);
        }
    }

    public bool Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return false;
            }

            _entries.Clear();
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _entries.Clear();
        }
    }
}

/// <summary>
/// A GPU host worker's slot: <see cref="Fill"/> writes the context bytes into it, and <see cref="ReadSpan"/>
/// returns a direct view over the shared map's output region with no host copy.
/// </summary>
internal sealed class SharedTileBuffers : TileBuffers
{
    private readonly GpuTileMap _map;
    private readonly SharedTileBacking _backing;
    private readonly SharedTileBufferPool? _pool;
    private readonly int[] _columns;
    private int _returned;

    public SharedTileBuffers(GpuTileMap map, int slot, int crop, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : this(
            map,
            slot,
            new SharedTileBacking(
                modelScale == outputScale
                    ? 0
                    : (contextWidth - 2 * crop) * outputScale * (contextHeight - 2 * crop) * outputScale * 3,
                contextWidth),
            pool: null,
            crop, contextWidth, contextHeight, modelScale, outputScale)
    {
    }

    internal SharedTileBuffers(
        GpuTileMap map, int slot, SharedTileBacking backing, SharedTileBufferPool? pool,
        int crop, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : base(crop, contextWidth, contextHeight, modelScale, outputScale, backing.Resized)
    {
        if (InputLength > GpuTileMap.InputBytes || OutputLength > GpuTileMap.OutputBytes)
        {
            throw new InvalidOperationException($"A {contextWidth}x{contextHeight} context does not fit a GPU slot.");
        }

        _map = map;
        _backing = backing;
        _pool = pool;
        Slot = slot;
        _columns = backing.Columns;
    }

    public int Slot { get; }

    public override void Fill(UpscaleSource source, UpscaleTile tile) =>
        TilePixels.Gather(source, tile, _columns, _map.Input(Slot, InputLength));

    public override ReadOnlySpan<byte> ReadSpan(out int width, out int height)
    {
        width = ResultWidth;
        height = ResultHeight;
        return _map.Output(Slot, OutputLength);
    }

    public override void Dispose()
    {
        if (_pool is not null && Interlocked.Exchange(ref _returned, 1) == 0)
        {
            _pool.Return(_backing);
        }
    }
}

/// <summary>What the server starts the GPU worker with, as one JSON argument.</summary>
/// <param name="Backend"><see cref="UpscaleOptions.OpenVinoEngine"/>; <see cref="UpscaleOptions.OnnxRuntimeEngine"/> only in tests.</param>
/// <param name="Device">The OpenVINO device, such as <c>GPU.1</c>; <c>CPU</c> where tests run it.</param>
/// <param name="TestDelayMs">Tests: how long each tile stays on the device.</param>
/// <param name="TestHangAt">Tests: the run (counted from 1) that never answers.</param>
/// <param name="TestSkew">Tests: how many levels every output byte is moved, so a comparison has something to find.</param>
/// <param name="ParentPid">The server; on Linux the child is killed when it ends, and exits at once if it already has.</param>
/// <param name="ShutdownMs">How long the child tries to finish its work and free the device before it exits anyway.</param>
internal sealed record GpuWorkerOptions(
    string Backend,
    string Device,
    string Map,
    int InFlight = EngineChoice.GpuInFlight,
    string? OpenVinoFolder = null,
    int TestDelayMs = 0,
    int TestHangAt = 0,
    int ParentPid = 0,
    int ShutdownMs = 3000,
    int TestSkew = 0,
    string? CacheDir = null);

/// <summary>One request line to the GPU worker; every one but <c>quit</c> gets exactly one reply with its id.</summary>
internal sealed record GpuWorkerRequest(long Id, string Op, string? Model = null, string? Path = null, int Width = 0, int Height = 0,
    int Slot = -1)
{
    public const string Load = "load";
    public const string Run = "run";
    public const string Unload = "unload";
    public const string Stats = "stats";
    public const string Quit = "quit";
}

/// <param name="Ready">The first line, once the child has the map open.</param>
/// <param name="Compiled">A <c>load</c> compiled, rather than taking a shape the child kept compiled.</param>
internal sealed record GpuWorkerReply(
    long Id,
    bool Ok,
    string? Error = null,
    bool Ready = false,
    long CompileMs = 0,
    bool Compiled = false,
    string? Streams = null,
    string? Precision = null,
    int OutputWidth = 0,
    int OutputHeight = 0,
    GpuWorkerStats? Stats = null);

/// <summary>The worker's own memory, for <c>GET system/memory</c>.</summary>
/// <param name="AnonBytes"><c>Pss_Anon</c>, Linux only.</param>
/// <param name="FileBytes"><c>Pss_File</c>: mostly the driver's and OpenVINO's libraries.</param>
/// <param name="GpuMemory">The GPU plugin's <c>GPU_MEMORY_STATISTICS</c> as it prints them.</param>
/// <param name="MostInFlight">The most tiles inside the backend at once since the child started.</param>
/// <param name="PeakRssBytes">The worker's own high-water mark (<c>VmHWM</c>), for its process alone.</param>
public sealed record GpuWorkerStats(
    int Pid, long RssBytes, long? AnonBytes, long? FileBytes, string? GpuMemory, int MostInFlight, long Runs, long? PeakRssBytes = null);

/// <summary>The GPU worker failed: it exited, stopped answering or reported an error. The page runs on the CPU.</summary>
/// <param name="crash">
/// Counts toward the device's crash limit; false when the worker was stopped on purpose or did not start for want of
/// the runtime the page was chosen for, or a probe had the device.
/// </param>
/// <param name="worker">The child it was about, so one death is counted once however many pages saw it.</param>
internal sealed class GpuWorkerException(string message, bool crash = true, Exception? inner = null, string? worker = null)
    : Exception(message, inner)
{
    public bool Crash { get; } = crash;

    public string? Worker { get; } = worker;
}

/// <summary>Source-generated JSON metadata for GPU worker IPC so no tile path touches reflection serialization.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GpuWorkerOptions))]
[JsonSerializable(typeof(GpuWorkerRequest))]
[JsonSerializable(typeof(GpuWorkerReply))]
[JsonSerializable(typeof(GpuWorkerStats))]
internal sealed partial class GpuWorkerJsonContext : JsonSerializerContext;

/// <summary>
/// Wire-compatible JSON formatting and parsing for the GPU worker IPC hot path (<c>run</c> requests and minimal ok replies),
/// falling back to <see cref="GpuWorkerJsonContext"/> for control messages (<c>load</c>, <c>stats</c>, <c>ready</c>, errors).
/// </summary>
internal static class GpuWorkerProtocol
{
    private const string RunIdPrefix = "{\"id\":";
    private const string RunOpMid = ",\"op\":\"run\",\"model\":\"";
    private const string RunSlotMid = "\",\"slot\":";
    private const string OkReplySuffix = ",\"ok\":true}";

    public static string SerializeRequest(GpuWorkerRequest request, long id)
    {
        if (request.Op == GpuWorkerRequest.Run && request.Model is { Length: > 0 } model && IsSafeSlug(model))
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{RunIdPrefix}{id}{RunOpMid}{model}{RunSlotMid}{request.Slot}}}");
        }

        return JsonSerializer.Serialize(request with { Id = id }, GpuWorkerJsonContext.Default.GpuWorkerRequest);
    }

    public static GpuWorkerRequest? DeserializeRequest(string line)
    {
        if (TryParseRunRequest(line, out var fast))
        {
            return fast;
        }

        try
        {
            return JsonSerializer.Deserialize(line, GpuWorkerJsonContext.Default.GpuWorkerRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SerializeReply(GpuWorkerReply reply)
    {
        if (reply is { Ok: true, Error: null, Ready: false, CompileMs: 0, Compiled: false, Streams: null, Precision: null, OutputWidth: 0, OutputHeight: 0, Stats: null })
        {
            return string.Create(CultureInfo.InvariantCulture, $"{RunIdPrefix}{reply.Id}{OkReplySuffix}");
        }

        return JsonSerializer.Serialize(reply, GpuWorkerJsonContext.Default.GpuWorkerReply);
    }

    public static GpuWorkerReply? DeserializeReply(string line)
    {
        if (TryParseOkReply(line, out var id))
        {
            return new GpuWorkerReply(id, true);
        }

        try
        {
            return JsonSerializer.Deserialize(line, GpuWorkerJsonContext.Default.GpuWorkerReply);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSafeSlug(string value)
    {
        foreach (var ch in value)
        {
            if (ch is '"' or '\\' or < (char)0x20)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseRunRequest(string line, out GpuWorkerRequest request)
    {
        request = null!;
        var span = line.AsSpan();
        if (!span.StartsWith(RunIdPrefix, StringComparison.Ordinal) || span.Length == 0 || span[^1] != '}')
        {
            return false;
        }

        var pos = RunIdPrefix.Length;
        var mid = span[pos..].IndexOf(RunOpMid, StringComparison.Ordinal);
        if (mid <= 0 || !long.TryParse(span.Slice(pos, mid), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return false;
        }

        pos += mid + RunOpMid.Length;
        var slotMid = span[pos..].IndexOf(RunSlotMid, StringComparison.Ordinal);
        if (slotMid <= 0)
        {
            return false;
        }

        var modelSpan = span.Slice(pos, slotMid);
        foreach (var ch in modelSpan)
        {
            if (ch is '"' or '\\')
            {
                return false;
            }
        }

        pos += slotMid + RunSlotMid.Length;
        var slotSpan = span[pos..^1];
        if (!int.TryParse(slotSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot))
        {
            return false;
        }

        request = new GpuWorkerRequest(id, GpuWorkerRequest.Run, modelSpan.ToString(), Slot: slot);
        return true;
    }

    private static bool TryParseOkReply(string line, out long id)
    {
        id = 0;
        var span = line.AsSpan();
        if (span.Length <= RunIdPrefix.Length + OkReplySuffix.Length
            || !span.StartsWith(RunIdPrefix, StringComparison.Ordinal)
            || !span.EndsWith(OkReplySuffix, StringComparison.Ordinal))
        {
            return false;
        }

        return long.TryParse(
            span.Slice(RunIdPrefix.Length, span.Length - RunIdPrefix.Length - OkReplySuffix.Length),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
    }
}
