using System.IO.MemoryMappedFiles;
using System.Text.Json.Serialization;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Core.Storage;

namespace Maki.Api.Services.Upscaling;

// Shared memory-mapped tile ring between server and GPU worker; each slot is page-aligned.
internal sealed unsafe class GpuTileMap : IDisposable
{
    public const int Slots = 4;
    public const int MaxContext = UpscaleTiling.GpuTileSize + 2 * UpscaleTiling.ContextPad;
    public const int MaxModelScale = 4;
    public const int InputBytes = MaxContext * MaxContext * 3;
    public const int OutputBytes = MaxContext * MaxModelScale * MaxContext * MaxModelScale * 3;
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
            _map = MemoryMappedFile.CreateFromFile(file, null, Length, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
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

    internal static string Folder() =>
        OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") && DiskSpace.AvailableFor("/dev/shm") >= ShmRoom
            ? "/dev/shm"
            : System.IO.Path.GetTempPath();

    public static GpuTileMap Create(string folder)
    {
        var path = System.IO.Path.Combine(folder, $"maki-gpu-{Environment.ProcessId}-{Guid.NewGuid():N}.map");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        try { file.SetLength(Length); }
        catch { file.Dispose(); TryDelete(path); throw; }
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

    public void Unlink() => TryDelete(Path);

    public void Dispose()
    {
        if (_base == null) return;
        _base = null;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _map.Dispose();
        _file.Dispose();
        TryDelete(Path);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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

    public int Count { get { lock (_gate) return _entries.Count; } }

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

                // Drop the oldest non-fitting entry so incompatible shapes do not pin a slot.
                if (backing is null && _entries.Count > 0) _entries.RemoveAt(0);
            }
        }

        backing ??= new SharedTileBacking(reqResized, contextWidth);
        return new SharedTileBuffers(map, slot, backing, this, crop, contextWidth, contextHeight, modelScale, outputScale);
    }

    public void Return(SharedTileBacking backing)
    {
        lock (_gate)
        {
            if (!_disposed && _entries.Count < GpuTileMap.Slots) _entries.Add(backing);
        }
    }

    public bool Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0) return false;
            _entries.Clear();
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _entries.Clear(); }
    }
}

internal sealed class SharedTileBuffers : TileBuffers
{
    private readonly GpuTileMap _map;
    private readonly SharedTileBacking _backing;
    private readonly SharedTileBufferPool? _pool;
    private readonly int[] _columns;
    private int _returned;

    public SharedTileBuffers(GpuTileMap map, int slot, int crop, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : this(map, slot, new SharedTileBacking(
            modelScale == outputScale ? 0 : (contextWidth - 2 * crop) * outputScale * (contextHeight - 2 * crop) * outputScale * 3,
            contextWidth), pool: null, crop, contextWidth, contextHeight, modelScale, outputScale) { }

    internal SharedTileBuffers(
        GpuTileMap map, int slot, SharedTileBacking backing, SharedTileBufferPool? pool,
        int crop, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : base(crop, contextWidth, contextHeight, modelScale, outputScale, backing.Resized)
    {
        if (InputLength > GpuTileMap.InputBytes || OutputLength > GpuTileMap.OutputBytes)
            throw new InvalidOperationException($"A {contextWidth}x{contextHeight} context does not fit a GPU slot.");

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
        if (_pool is not null && Interlocked.Exchange(ref _returned, 1) == 0) _pool.Return(_backing);
    }
}

internal sealed record GpuWorkerOptions(
    string Backend, string Device, string Map, int InFlight = EngineChoice.GpuInFlight, string? OpenVinoFolder = null,
    int TestDelayMs = 0, int TestHangAt = 0, int ParentPid = 0, int ShutdownMs = 3000, int TestSkew = 0, string? CacheDir = null);

internal sealed record GpuWorkerRequest(
    long Id, string Op, string? Model = null, string? Path = null, int Width = 0, int Height = 0, int Slot = -1)
{
    public const string Load = "load", Run = "run", Unload = "unload", Stats = "stats", Quit = "quit";
}

internal sealed record GpuWorkerReply(
    long Id, bool Ok, string? Error = null, bool Ready = false, long CompileMs = 0, bool Compiled = false,
    string? Streams = null, string? Precision = null, int OutputWidth = 0, int OutputHeight = 0, GpuWorkerStats? Stats = null);

public sealed record GpuWorkerStats(
    int Pid, long RssBytes, long? AnonBytes, long? FileBytes, string? GpuMemory, int MostInFlight, long Runs, long? PeakRssBytes = null);

internal sealed class GpuWorkerException(string message, bool crash = true, Exception? inner = null, string? worker = null)
    : Exception(message, inner)
{
    public bool Crash { get; } = crash;
    public string? Worker { get; } = worker;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GpuWorkerOptions))]
[JsonSerializable(typeof(GpuWorkerRequest))]
[JsonSerializable(typeof(GpuWorkerReply))]
[JsonSerializable(typeof(GpuWorkerStats))]
internal sealed partial class GpuWorkerJsonContext : JsonSerializerContext;

// Zero-reflection fast-path JSON framing for hot run requests and ok replies; source-gen fallback for control ops.
internal static class GpuWorkerProtocol
{
    private const string RunIdPrefix = "{\"id\":";
    private const string RunOpMid = ",\"op\":\"run\",\"model\":\"";
    private const string RunSlotMid = "\",\"slot\":";
    private const string OkReplySuffix = ",\"ok\":true}";

    public static string SerializeRequest(GpuWorkerRequest request, long id) =>
        request.Op == GpuWorkerRequest.Run && request.Model is { Length: > 0 } model && IsSafeSlug(model)
            ? string.Create(CultureInfo.InvariantCulture, $"{RunIdPrefix}{id}{RunOpMid}{model}{RunSlotMid}{request.Slot}}}")
            : JsonSerializer.Serialize(request with { Id = id }, GpuWorkerJsonContext.Default.GpuWorkerRequest);

    public static GpuWorkerRequest? DeserializeRequest(string line)
    {
        if (TryParseRunRequest(line, out var fast)) return fast;
        try { return JsonSerializer.Deserialize(line, GpuWorkerJsonContext.Default.GpuWorkerRequest); }
        catch (JsonException) { return null; }
    }

    public static string SerializeReply(GpuWorkerReply reply) =>
        reply is { Ok: true, Error: null, Ready: false, CompileMs: 0, Compiled: false, Streams: null, Precision: null, OutputWidth: 0, OutputHeight: 0, Stats: null }
            ? string.Create(CultureInfo.InvariantCulture, $"{RunIdPrefix}{reply.Id}{OkReplySuffix}")
            : JsonSerializer.Serialize(reply, GpuWorkerJsonContext.Default.GpuWorkerReply);

    public static GpuWorkerReply? DeserializeReply(string line)
    {
        if (TryParseOkReply(line, out var id)) return new GpuWorkerReply(id, true);
        try { return JsonSerializer.Deserialize(line, GpuWorkerJsonContext.Default.GpuWorkerReply); }
        catch (JsonException) { return null; }
    }

    private static bool IsSafeSlug(string value)
    {
        foreach (var ch in value)
            if (ch is '"' or '\\' or < (char)0x20) return false;
        return true;
    }

    private static bool TryParseRunRequest(string line, out GpuWorkerRequest request)
    {
        request = null!;
        var span = line.AsSpan();
        if (!span.StartsWith(RunIdPrefix, StringComparison.Ordinal) || span.Length == 0 || span[^1] != '}') return false;

        var pos = RunIdPrefix.Length;
        var mid = span[pos..].IndexOf(RunOpMid, StringComparison.Ordinal);
        if (mid <= 0 || !long.TryParse(span.Slice(pos, mid), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return false;

        pos += mid + RunOpMid.Length;
        var slotMid = span[pos..].IndexOf(RunSlotMid, StringComparison.Ordinal);
        if (slotMid <= 0) return false;

        var modelSpan = span.Slice(pos, slotMid);
        foreach (var ch in modelSpan)
            if (ch is '"' or '\\') return false;

        pos += slotMid + RunSlotMid.Length;
        if (!int.TryParse(span[pos..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot)) return false;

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
            return false;

        return long.TryParse(
            span.Slice(RunIdPrefix.Length, span.Length - RunIdPrefix.Length - OkReplySuffix.Length),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
    }
}
