using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using Maki.Api.Configuration;
using Maki.Core.Images;
using Maki.Metadata.Embedding;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Api.Services.Ocr;

/// <summary>Reads the text on a page, for telling a scanlator's credit page from a publisher's.</summary>
public interface IPageTextReader
{
    /// <summary>False once the models turned out to be missing or broken; true before the first read.</summary>
    bool Available { get; }

    /// <summary>
    /// The text lines read off the top <paramref name="share"/> of the page (1 for all of it), joined
    /// with <c>" | "</c>, or null when the reader is not available or the page could not be read.
    /// Never throws for either.
    /// </summary>
    Task<string?> ReadAsync(byte[] image, double share, CancellationToken ct);

    /// <summary>
    /// <see cref="ReadAsync"/> on the bottom <paramref name="share"/> of the page instead of the top: a
    /// banner fused into the bottom of a chapter's last page.
    /// </summary>
    Task<string?> ReadBottomAsync(byte[] image, double share, CancellationToken ct);

    /// <summary>
    /// Whether the page reads as a scanlator's (<see cref="CreditText.IsScanlator"/>), returning null
    /// when the reader is not available or the page could not be read. May stop early once the verdict
    /// is already settled (two publisher markers guarantee false regardless of remaining lines).
    /// </summary>
    async Task<bool?> IsScanlatorAsync(byte[] image, double share, bool colour, CancellationToken ct)
    {
        var text = await ReadAsync(image, share, ct);
        return text is null ? null : CreditText.IsScanlator(text, colour);
    }

    /// <summary>
    /// The text lines on the whole page with where each one is, for a page whose layout says what belongs
    /// together. Null like <see cref="ReadAsync"/>.
    /// </summary>
    Task<IReadOnlyList<TextLine>?> ReadLinesAsync(byte[] image, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TextLine>?>(null);

    /// <summary>Loads the models now, so a read that follows does not wait for them. Never throws.</summary>
    Task PrepareAsync();
}

/// <summary>
/// PP-OCRv3 text detection and recognition (PaddleOCR, Apache-2.0; the ONNX files as RapidOCR 1.2.3
/// ships them) on the CPU, without OpenCV: connected components on the detector's map, each turned
/// into an oriented box by its principal direction, cut out upright and read in batches.
/// <para>
/// Ported from the reference in the git-ignored <c>research/credit-pages/2026-11-12-probe</c>
/// (<c>ocr_ref.py</c>, <c>OCR_SPEC.md</c>), which matched RapidOCR's own pipeline on the
/// hand-labelled credit pages. Change a constant only against that set.
/// </para>
/// <para>
/// Both sessions load on the first read and go after <see cref="IdleWindow"/> without one
/// (<see cref="ReleaseIfIdle"/>, from <c>UpscalerIdleUnloadJob</c>). One read runs at a time, and
/// only its decode runs under <see cref="ImageWorkGate"/>, taken after the reader's own lock.
/// </para>
/// </summary>
public sealed class PageTextReader : IPageTextReader, IDisposable
{
    public const string FolderName = "OcrModels";

    /// <summary>Bumped whenever the models or the reading steps change what text comes out; stored text below it is read again.</summary>
    public const int Version = 1;
    public const string DetectionFile = "ch_PP-OCRv3_det_infer.onnx";
    public const string RecognitionFile = "ch_PP-OCRv3_rec_infer.onnx";

    public static readonly TimeSpan IdleWindow = TimeSpan.FromMinutes(1);

    private const int ShortSide = 736;
    private const int LongSide = 1600;

    /// <summary>
    /// Detection maps are at most <see cref="LongSide"/> a side, which is what lets <see cref="Boxes"/> pack a
    /// map pixel as <c>(y &lt;&lt; 16) | x</c>. A short, so a <see cref="LongSide"/> past 32767 fails to compile.
    /// </summary>
    private const short MaxMapSide = LongSide;
    private const double MaxUpscale = 2.0;
    private const float Threshold = 0.3f;
    private const double BoxThreshold = 0.5;
    private const double Unclip = 1.6;
    private const double MinSide = 5;
    private const double AspectForAngle = 1.5;
    private const int MinComponentSide = 3;
    private const int LineHeight = 48;
    private const int LineWidth = 320;
    private const int MinLineWidth = 96;
    private const int Batch = 6;
    private const double TextScore = 0.5;

    /// <summary>Schema version embedded in cached ORT optimized model filenames; bump if session options affecting serialized graphs change.</summary>
    private const int CacheSchemaVersion = 1;

    /// <summary>A cached model or temp file older than this, other than the current one, belongs to no load in progress and is deleted.</summary>
    private static readonly TimeSpan StaleCacheFileAge = TimeSpan.FromMinutes(5);

    /// <summary>Each model file's digest for the cache name, kept while its length and write time stay the same.</summary>
    private static readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc, string Digest)> ModelDigests = new(StringComparer.Ordinal);

    /// <summary>Maximum total recognition width (items * width) for batches wider than <see cref="LineWidth"/>.</summary>
    private const int MaxWideRecBatchWidth = Batch * LineWidth;

    /// <summary>
    /// Recognition batches exceeding this total width (e.g. a wide line padded across several items)
    /// mark the shared CPU arena to shrink at page end so oversized buffers are not retained.
    /// </summary>
    private const int ShrinkAboveRecBatchWidth = Batch * LineWidth;

    /// <summary>A region taller than this many widths is read in tiles <see cref="TileWidths"/> widths tall.</summary>
    private const double TileAbove = 2.2;

    private const double TileWidths = 2.0;
    private const double TileStep = 1.8;

    /// <summary>Detection tiles larger than this shrink the shared CPU arena once the page finishes.</summary>
    private const int ShrinkAbovePixels = 900_000;

    /// <summary>
    /// Flush a large cached ORT arena before decoding images at or above this megapixel weight
    /// (over 7 MP, such as tall webtoon strips) so a large decode does not stack on top of it.
    /// </summary>
    private const int FlushBeforeDecodeMegapixels = 8;

    /// <summary>Minimum cached detection pixel area before a pre-decode flush is worthwhile.</summary>
    private const int FlushBeforeDecodeArenaPixels = 500_000;

    /// <summary>Smallest valid recognition input width used to flush an unreferenced CPU arena when no boxes ran.</summary>
    private const int ArenaFlushWidth = 32;

    private static readonly float[] DetectionMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] DetectionStd = [0.229f, 0.224f, 0.225f];
    private static readonly long[] FlushShape = [1, 3, LineHeight, ArenaFlushWidth];
    private static readonly IComparer<Box> BoxTopToBottomComparer = Comparer<Box>.Create(CompareBoxTopToBottom);

    private readonly string _folder;
    private readonly string? _cacheFolder;
    private readonly ILogger<PageTextReader> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Models? _models;
    private Scratch? _scratch;
    private volatile bool _failed;
    private int _disposed;
    private int _arenaShrinkCount;
    private volatile bool _lastFlushUsedCallerOwnedOutput;

    /// <summary>Set by every read and cleared by <see cref="ShrinkArenaIfIdle"/>, so repeated shrinks with no read between them cost nothing.</summary>
    private volatile bool _readSinceShrink;
    private DateTime _lastUsedUtc;

    public PageTextReader(ILogger<PageTextReader> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName), Path.Combine(AppPaths.ResolveConfigDir(), "cache", "ocr"))
    {
    }

    public PageTextReader(ILogger<PageTextReader> logger, string folder, string? cacheFolder = null)
    {
        _logger = logger;
        _folder = folder;
        _cacheFolder = cacheFolder;
    }

    public bool Available => !_failed;

    internal bool HasScratch => _scratch is not null;

    internal bool HasRetainedArena => _models is { HasArenaAllocations: true };

    internal int ArenaShrinkCount => Volatile.Read(ref _arenaShrinkCount);

    internal bool LastFlushUsedCallerOwnedOutput => _lastFlushUsedCallerOwnedOutput;

    internal int MinRecognitionWidth { get; set; } = MinLineWidth;

    internal int LastRecognitionBatchesRun { get; private set; }

    public async Task PrepareAsync()
    {
        if (_failed || _models is not null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (_failed || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _models ??= Load();
            _lastUsedUtc = DateTime.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<string?> ReadAsync(byte[] image, double share, CancellationToken ct) =>
        ReadTextAsync(image, share, bottom: false, ct);

    public Task<string?> ReadBottomAsync(byte[] image, double share, CancellationToken ct) =>
        ReadTextAsync(image, share, bottom: true, ct);

    public async Task<bool?> IsScanlatorAsync(byte[] image, double share, bool colour, CancellationToken ct)
    {
        var (text, stoppedOfficial) = await ReadCoreAsync(image, share, bottom: false, stopOnOfficial: true, ct);
        if (stoppedOfficial)
        {
            return false;
        }

        return text is null ? null : CreditText.IsScanlator(text, colour);
    }

    public async Task<IReadOnlyList<TextLine>?> ReadLinesAsync(byte[] image, CancellationToken ct)
    {
        var placed = new List<TextLine>();
        return (await ReadCoreAsync(image, 1, bottom: false, stopOnOfficial: false, ct, placed)).Text is null ? null : placed;
    }

    private async Task<string?> ReadTextAsync(byte[] image, double share, bool bottom, CancellationToken ct) =>
        (await ReadCoreAsync(image, share, bottom, stopOnOfficial: false, ct)).Text;

    private async Task<(string? Text, bool StoppedOfficial)> ReadCoreAsync(
        byte[] image, double share, bool bottom, bool stopOnOfficial, CancellationToken ct, List<TextLine>? placed = null)
    {
        LastRecognitionBatchesRun = 0;
        if (_failed || Volatile.Read(ref _disposed) != 0)
        {
            return (null, false);
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_failed || Volatile.Read(ref _disposed) != 0)
            {
                return (null, false);
            }

            var models = _models ??= Load();
            if (models is null)
            {
                return (null, false);
            }

            _readSinceShrink = true;
            var scratch = _scratch ??= new Scratch();
            scratch.Placed = placed;
            _lastUsedUtc = DateTime.UtcNow;
            try
            {
                var header = ImageCodec.TryIdentify(image);
                var weight = header is { } h ? ImageWorkGate.Weigh(h.Width, h.Height) : 1;
                if (models.UsesEnvArena &&
                    weight >= FlushBeforeDecodeMegapixels &&
                    models.ArenaMaxHeight * models.ArenaMaxWidth > FlushBeforeDecodeArenaPixels)
                {
                    FlushArena(models);
                }

                var streamTiles = false;
                // Only JPEG and PNG decode scanline-by-scanline in libvips; whole-frame loaders
                // (WebP, AVIF, GIF, JXL) retain their full decoder frame while open, so they stay
                // on the full-image path that disposes the decoder before ORT inference runs.
                if (header is { } hdr && hdr.Format is ImageFormat.Jpeg or ImageFormat.Png)
                {
                    var (_, regionHeight) = ComputeRegion(hdr.Height, share, bottom);
                    streamTiles = regionHeight > TileAbove * hdr.Width;
                }

                if (streamTiles)
                {
                    var (streamedText, streamedStopped, streamedBatches) = await ReadStreamedAsync(
                        models, scratch, image, share, bottom, MinRecognitionWidth, stopOnOfficial, ct);
                    LastRecognitionBatchesRun = streamedBatches;
                    return (streamedText, streamedStopped);
                }

                // Only the decode holds an image permit; inference runs outside the gate.
                using var page = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(Decode(image, share, bottom)), weight, ct);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return (null, false);
                }

                var (text, stoppedOfficial, batchesRun) = await ReadPageAsync(models, scratch, page, MinRecognitionWidth, stopOnOfficial, ct);
                LastRecognitionBatchesRun = batchesRun;
                return (text, stoppedOfficial);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogDebug(e, "Could not read the text on a page");
                return (null, false);
            }
            finally
            {
                scratch.Placed = null;
                scratch.TrimOversized();
                _lastUsedUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Shrinks the shared ORT CPU arena and releases idle scratch buffers when no read is in flight,
    /// keeping the loaded models warm for the next chapter without retaining detection working sets.
    /// </summary>
    public bool ShrinkArenaIfIdle()
    {
        if (!_readSinceShrink || Volatile.Read(ref _disposed) != 0 || !_gate.Wait(0))
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _models is not { } models)
            {
                return false;
            }

            _readSinceShrink = false;
            var shrunk = false;
            if (models.UsesEnvArena && (models.HasArenaAllocations || models.NeedsShrink))
            {
                FlushArena(models);
                shrunk = true;
            }

            if (_scratch is { } scratch && scratch.ReleaseIdleBuffers())
            {
                shrunk = true;
            }

            return shrunk;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Disposes both sessions and drops scratch buffers when nothing has read for <paramref name="idleFor"/>. True when they went.</summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_gate.Wait(0))
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _models is not { } models ||
                (idleFor > TimeSpan.Zero && DateTime.UtcNow - _lastUsedUtc < idleFor))
            {
                return false;
            }

            _models = null;
            try
            {
                models.Dispose();
            }
            finally
            {
                _scratch?.Dispose();
                _scratch = null;
                _readSinceShrink = false;
            }
            if (idleFor > TimeSpan.Zero)
            {
                _logger.LogInformation("Unloaded the OCR models after {Minutes:F0} idle minute(s)", idleFor.TotalMinutes);
            }
            else
            {
                _logger.LogDebug("Unloaded the OCR models");
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Wait for any in-flight read or prepare to leave native ORT sessions before disposing them.
        // _gate is intentionally not disposed (no AvailableWaitHandle is allocated), so queued
        // callers wake up, see _disposed, and exit without throwing ObjectDisposedException.
        _gate.Wait();
        try
        {
            var models = _models;
            _models = null;
            try
            {
                models?.Dispose();
            }
            finally
            {
                _scratch?.Dispose();
                _scratch = null;
                _readSinceShrink = false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private Models? Load()
    {
        var detection = Path.Combine(_folder, DetectionFile);
        var recognition = Path.Combine(_folder, RecognitionFile);
        if (!File.Exists(detection) || !File.Exists(recognition))
        {
            _failed = true;
            _logger.LogInformation("OCR models not found in {Folder}; credit pages are judged by colour alone", _folder);
            return null;
        }

        OrtCpuArena? arenaLease = null;
        InferenceSession? det = null;
        InferenceSession? rec = null;
        RunOptions? normalRunOptions = null;
        RunOptions? shrinkRunOptions = null;
        try
        {
            // Two threads cost 20% less CPU than four and avoid +13-48 MiB of extra per-thread ORT
            // scratchpad memory on multi-tile and wide-box pages; almost every read is the background
            // scan's, and a reader's cold search does at most a few.
            // Keep the CPU arena enabled: turning it off slows reads ~2.4x (471 ms vs 197 ms).
            // Detection and recognition run sequentially behind _gate and share one kSameAsRequested
            // env arena (with adaptive page-end shrinkage), avoiding power-of-two over-allocation and
            // keeping both sessions in one working set until ReleaseIfIdle unloads them.
            arenaLease = OrtCpuArena.TryAcquire();
            var intraOpThreads = 1;
            var useEnvAllocator = arenaLease is not null;
            if (!useEnvAllocator)
            {
                _logger.LogDebug("Shared CPU arena could not be registered; using per-session arenas");
            }

            det = LoadSession(detection, "det", intraOpThreads, useEnvAllocator, requireCharacterMetadata: false);
            rec = LoadSession(recognition, "rec", intraOpThreads, useEnvAllocator, requireCharacterMetadata: true);
            if (!rec.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var list))
            {
                throw new InvalidDataException("The recognition model carries no character list");
            }

            normalRunOptions = new RunOptions();
            shrinkRunOptions = OrtCpuArena.CreateShrinkRunOptions();

            // Class 0 is the CTC blank, then the model's list, then a space.
            string[] characters = ["", .. list.Split('\n'), " "];
            return new Models(
                det, det.InputMetadata.Keys.First(),
                rec, rec.InputMetadata.Keys.First(),
                characters, normalRunOptions, shrinkRunOptions, arenaLease, FlushArena, _logger);
        }
        catch (Exception e)
        {
            det?.Dispose();
            rec?.Dispose();
            normalRunOptions?.Dispose();
            shrinkRunOptions?.Dispose();
            arenaLease?.Dispose();
            _failed = true;
            _logger.LogWarning(e, "Could not load the OCR models from {Folder}; credit pages are judged by colour alone", _folder);
            return null;
        }
    }

    private InferenceSession LoadSession(
        string sourcePath, string stem, int intraOpThreads, bool useEnvAllocator, bool requireCharacterMetadata)
    {
        if (string.IsNullOrWhiteSpace(_cacheFolder))
        {
            using var plainOptions = CreateSessionOptions(intraOpThreads, useEnvAllocator, GraphOptimizationLevel.ORT_ENABLE_ALL, optimizedPath: null);
            return new InferenceSession(sourcePath, plainOptions);
        }

        SweepStaleTempFiles(_cacheFolder, stem);

        var cachedPath = BuildOptimizedCachePath(_cacheFolder, sourcePath, stem);
        if (cachedPath is not null && File.Exists(cachedPath))
        {
            var seenWriteUtc = TryGetLastWriteTimeUtc(cachedPath);
            try
            {
                using var cachedOptions = CreateSessionOptions(intraOpThreads, useEnvAllocator, GraphOptimizationLevel.ORT_DISABLE_ALL, optimizedPath: null);
                var cached = new InferenceSession(cachedPath, cachedOptions);
                try
                {
                    if (!requireCharacterMetadata || cached.ModelMetadata.CustomMetadataMap.ContainsKey("character"))
                    {
                        return cached;
                    }
                }
                catch
                {
                    cached.Dispose();
                    throw;
                }

                cached.Dispose();
                TryDeleteIfUnchanged(cachedPath, seenWriteUtc);
            }
            catch (Exception e) when (e is OnnxRuntimeException or IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(e, "Cached optimized OCR model {Path} could not be loaded; rebuilding", cachedPath);
                TryDeleteIfUnchanged(cachedPath, seenWriteUtc);
            }
        }

        if (cachedPath is not null)
        {
            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(_cacheFolder);
                tempPath = $"{cachedPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                using var saveOptions = CreateSessionOptions(intraOpThreads, useEnvAllocator, GraphOptimizationLevel.ORT_ENABLE_ALL, tempPath);
                var session = new InferenceSession(sourcePath, saveOptions);
                try
                {
                    if (File.Exists(tempPath))
                    {
                        var moved = false;
                        for (var attempt = 0; ; attempt++)
                        {
                            try
                            {
                                File.Move(tempPath, cachedPath, overwrite: true);
                                moved = true;
                                break;
                            }
                            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 40)
                            {
                                Thread.Sleep(50);
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                            {
                                break;
                            }
                        }

                        if (!moved)
                        {
                            TryDeleteFile(tempPath);
                        }

                        PruneStaleCacheFiles(_cacheFolder, stem, Path.GetFileName(cachedPath));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(e, "Could not save optimized OCR model to {Path}", cachedPath);
                    TryDeleteFile(tempPath);
                }

                return session;
            }
            catch (Exception e) when (e is OnnxRuntimeException or IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(e, "Could not write optimized OCR cache in {Folder}; loading source model directly", _cacheFolder);
                if (tempPath is not null)
                {
                    TryDeleteFile(tempPath);
                }
            }
        }

        using var fallbackOptions = CreateSessionOptions(intraOpThreads, useEnvAllocator, GraphOptimizationLevel.ORT_ENABLE_ALL, optimizedPath: null);
        return new InferenceSession(sourcePath, fallbackOptions);
    }

    internal static Microsoft.ML.OnnxRuntime.SessionOptions CreateSessionOptions(
        int intraOpThreads, bool useEnvAllocator, GraphOptimizationLevel optimizationLevel, string? optimizedPath)
    {
        var options = OnnxMemoryOptions.Create(intraOpThreads: intraOpThreads, fixedShapes: false);
        options.EnableCpuMemArena = true;
        options.GraphOptimizationLevel = optimizationLevel;
        if (useEnvAllocator)
        {
            options.AddSessionConfigEntry("session.use_env_allocators", "1");
        }

        if (optimizedPath is not null)
        {
            // Suppress ORT's expected warning about NchwcTransformer hardware-specific serialization;
            // the cache filename already keys on schema, ORT version, architecture, hardware ISA and model digest.
            options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
            options.OptimizedModelFilePath = optimizedPath;
        }

        return options;
    }

    private static string? BuildOptimizedCachePath(string cacheFolder, string sourcePath, string stem)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return null;
            }

            var digest = ModelDigest(sourcePath);
            var ortVersion = SanitizeCacheToken(OrtEnv.Instance().GetVersionString());
            var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            var isa = ComputeHardwareIsaMask();
            var name = $"{stem}-s{CacheSchemaVersion}-ort{ortVersion}-{arch}-isa{isa:x}-{digest}.onnx";
            return Path.Combine(cacheFolder, name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ModelDigest(string sourcePath)
    {
        var info = new FileInfo(sourcePath);
        var (length, writeUtc) = (info.Length, info.LastWriteTimeUtc);
        if (ModelDigests.TryGetValue(sourcePath, out var known) && known.Length == length && known.WriteUtc == writeUtc)
        {
            return known.Digest;
        }

        string digest;
        using (var stream = File.OpenRead(sourcePath))
        {
            digest = Convert.ToHexStringLower(SHA256.HashData(stream).AsSpan(0, 8));
        }

        ModelDigests[sourcePath] = (length, writeUtc, digest);
        return digest;
    }

    /// <summary>
    /// Reads hardware ISA feature bits directly (via CPUID on x86/x64, ignoring DOTNET_EnableAVX*
    /// overrides that ORT's native MLAS does not observe) so cached NCHWc models match the host CPU.
    /// </summary>
    private static uint ComputeHardwareIsaMask()
    {
        var mask = IsaMask.None;
        if (X86Base.IsSupported)
        {
            var maxLeaf = X86Base.CpuId(0, 0).Eax;
            if (maxLeaf >= 1)
            {
                var ecx = (uint)X86Base.CpuId(1, 0).Ecx;
                mask |= Flag(ecx, CpuIdBit.Leaf1EcxAvx, IsaMask.Avx);
                mask |= Flag(ecx, CpuIdBit.Leaf1EcxFma, IsaMask.Fma);
                mask |= Flag(ecx, CpuIdBit.Leaf1EcxOsxsave, IsaMask.Osxsave);
            }

            if (maxLeaf >= 7)
            {
                var leaf7 = X86Base.CpuId(7, 0);
                var ebx = (uint)leaf7.Ebx;
                var ecx = (uint)leaf7.Ecx;
                mask |= Flag(ebx, CpuIdBit.Leaf7EbxAvx2, IsaMask.Avx2);
                mask |= Flag(ebx, CpuIdBit.Leaf7EbxAvx512F, IsaMask.Avx512F);
                mask |= Flag(ebx, CpuIdBit.Leaf7EbxAvx512Bw, IsaMask.Avx512Bw);
                mask |= Flag(ecx, CpuIdBit.Leaf7EcxAvx512Vbmi, IsaMask.Avx512Vbmi);
                mask |= Flag(ecx, CpuIdBit.Leaf7EcxAvx512Vnni, IsaMask.Avx512Vnni);
                if (leaf7.Eax >= 1)
                {
                    mask |= Flag((uint)X86Base.CpuId(7, 1).Eax, CpuIdBit.Leaf7Sub1EaxAvxVnni, IsaMask.AvxVnni);
                }
            }
        }
        else
        {
            if (AdvSimd.IsSupported) mask |= IsaMask.AdvSimd;
            if (Dp.IsSupported) mask |= IsaMask.Dp;
        }

        return (uint)mask;

        static IsaMask Flag(uint register, int bit, IsaMask flag) => (register & (1u << bit)) != 0 ? flag : IsaMask.None;
    }

    /// <summary>Feature bit positions in the CPUID registers <see cref="ComputeHardwareIsaMask"/> reads.</summary>
    private static class CpuIdBit
    {
        public const int Leaf1EcxFma = 12;
        public const int Leaf1EcxOsxsave = 27;
        public const int Leaf1EcxAvx = 28;
        public const int Leaf7EbxAvx2 = 5;
        public const int Leaf7EbxAvx512F = 16;
        public const int Leaf7EbxAvx512Bw = 30;
        public const int Leaf7EcxAvx512Vbmi = 1;
        public const int Leaf7EcxAvx512Vnni = 11;
        public const int Leaf7Sub1EaxAvxVnni = 4;
    }

    /// <summary>The ISA bits in the optimized model's cache name. Their positions are part of the name, so never move one.</summary>
    [Flags]
    private enum IsaMask : uint
    {
        None = 0,
        Avx = 1u << 0,
        Fma = 1u << 1,
        Osxsave = 1u << 2,
        Avx2 = 1u << 3,
        Avx512F = 1u << 4,
        Avx512Bw = 1u << 5,
        Avx512Vbmi = 1u << 6,
        Avx512Vnni = 1u << 7,
        AvxVnni = 1u << 8,
        AdvSimd = 1u << 16,
        Dp = 1u << 17,
    }

    private static string SanitizeCacheToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_')
            {
                sb.Append(c);
            }
        }

        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    private static void SweepStaleTempFiles(string cacheFolder, string stem)
    {
        try
        {
            if (!Directory.Exists(cacheFolder))
            {
                return;
            }

            var staleCutoff = DateTime.UtcNow - StaleCacheFileAge;
            foreach (var file in Directory.EnumerateFiles(cacheFolder, stem + "-*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(file) < staleCutoff)
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void PruneStaleCacheFiles(string cacheFolder, string stem, string keepFileName)
    {
        try
        {
            var staleCutoff = DateTime.UtcNow - StaleCacheFileAge;
            foreach (var file in Directory.EnumerateFiles(cacheFolder, stem + "-*.onnx"))
            {
                if (!string.Equals(Path.GetFileName(file), keepFileName, StringComparison.OrdinalIgnoreCase) &&
                    File.GetLastWriteTimeUtc(file) < staleCutoff)
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static DateTime? TryGetLastWriteTimeUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDeleteIfUnchanged(string path, DateTime? expectedWriteUtc)
    {
        if (expectedWriteUtc is null)
        {
            return;
        }

        var current = TryGetLastWriteTimeUtc(path);
        if (current == expectedWriteUtc)
        {
            TryDeleteFile(path);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The page as 8-bit sRGB with alpha flattened on white in native memory, cut to its top
    /// <paramref name="share"/>, or its bottom one. Like the top, the bottom is cut from the stored
    /// orientation (no EXIF rotation) and is at least 8 rows tall.
    /// </summary>
    internal static NativeRaster Decode(byte[] image, double share, bool bottom)
    {
        using var rgb = OpenRgbRegion(image, share, bottom);
        return NativeRaster.FromVips(rgb);
    }

    private static (int RegionTop, int RegionHeight) ComputeRegion(int sourceHeight, double share, bool bottom)
    {
        // The bottom rounds its top edge down, as the research read it, so it never starts inside the region.
        var rows = bottom ? sourceHeight - (int)Math.Floor(sourceHeight * (1 - share)) : (int)(sourceHeight * share);
        var height = share >= 1 ? sourceHeight : Math.Clamp(rows, Math.Min(8, sourceHeight), sourceHeight);
        var top = bottom ? sourceHeight - height : 0;
        return (top, height);
    }

    private static VipsImage OpenRgb(byte[] image)
    {
        var source = ImageCodec.Load(image, access: Enums.Access.Sequential);
        if (source.Interpretation == Enums.Interpretation.Srgb &&
            !source.HasAlpha() &&
            source.Format == Enums.BandFormat.Uchar &&
            source.Bands == 3)
        {
            return source;
        }

        using (source)
        {
            return NormalizeToRgb(source);
        }
    }

    private static VipsImage OpenRgbRegion(byte[] image, double share, bool bottom)
    {
        using var source = ImageCodec.Load(image, access: Enums.Access.Sequential);
        var (regionTop, regionHeight) = ComputeRegion(source.Height, share, bottom);
        var cut = regionHeight == source.Height
            ? source.Copy()
            : source.Crop(0, regionTop, source.Width, regionHeight);
        if (cut.Interpretation == Enums.Interpretation.Srgb &&
            !cut.HasAlpha() &&
            cut.Format == Enums.BandFormat.Uchar &&
            cut.Bands == 3)
        {
            return cut;
        }

        using (cut)
        {
            return NormalizeToRgb(cut);
        }
    }

    private static VipsImage NormalizeToRgb(VipsImage input)
    {
        using var srgb = input.Interpretation == Enums.Interpretation.Srgb
            ? input.Copy()
            : input.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var cast = flat.Format == Enums.BandFormat.Uchar ? flat.Copy() : flat.Cast(Enums.BandFormat.Uchar);
        return cast.Bands switch
        {
            3 => cast.Copy(),
            > 3 => cast.ExtractBand(0, 3),
            _ => cast.Bandjoin(cast, cast),
        };
    }

    private async Task<(string? Text, bool StoppedOfficial, int BatchesRun)> ReadStreamedAsync(
        Models models, Scratch scratch, byte[] image, double share, bool bottom,
        int minRecWidth, bool stopOnOfficial, CancellationToken ct)
    {
        var tiles = scratch.Tiles;
        using var stream = new TileBandStream(OpenRgb(image), share, bottom, tiles);
        if (tiles.Count <= 1)
        {
            using var single = await ImageWorkGate.RunAsync(
                () => Task.FromResult(stream.MaterializeRegion()),
                ImageWorkGate.Weigh(stream.Width, stream.RegionHeight), ct);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return (null, false, 0);
            }

            return await ReadPageAsync(models, scratch, single, minRecWidth, stopOnOfficial, ct);
        }

        return await ReadTilesAsync(models, scratch, new StreamedTiles(this, stream), tiles, minRecWidth, stopOnOfficial, ct);
    }

    private ValueTask<(string? Text, bool StoppedOfficial, int BatchesRun)> ReadPageAsync(
        Models models, Scratch scratch, NativeRaster page, int minRecWidth, bool stopOnOfficial, CancellationToken ct)
    {
        var tiles = scratch.Tiles;
        ComputeTiles(page.Width, page.Height, tiles);
        return ReadTilesAsync(models, scratch, new PageTiles(page), tiles, minRecWidth, stopOnOfficial, ct);
    }

    /// <summary>
    /// Reads <paramref name="tiles"/> top to bottom, stopping at the first tile that settles an official
    /// verdict. Null when <paramref name="source"/> stops loading because the reader was disposed.
    /// </summary>
    private async ValueTask<(string? Text, bool StoppedOfficial, int BatchesRun)> ReadTilesAsync<TSource>(
        Models models, Scratch scratch, TSource source, List<(int Top, int Bottom)> tiles,
        int minRecWidth, bool stopOnOfficial, CancellationToken ct)
        where TSource : struct, ITileSource
    {
        var lines = scratch.Lines;
        lines.Clear();
        var multiTile = tiles.Count > 1;
        var totalBatches = 0;

        for (var t = 0; t < tiles.Count; t++)
        {
            var (top, bottom) = tiles[t];
            var tileHeight = bottom - top;
            var isLastTile = t == tiles.Count - 1;
            if (!await source.LoadAsync(t, top, bottom, isLastTile, ct))
            {
                lines.Clear();
                return (null, false, totalBatches);
            }

            scratch.TileTop = top;
            var (stoppedOfficial, batchesRun) = ReadTile(
                models, scratch, source.Tile(top, tileHeight), source.Width, tileHeight, lines,
                multiTile, isLastTile, minRecWidth, stopOnOfficial);
            totalBatches += batchesRun;
            if (stoppedOfficial)
            {
                lines.Clear();
                return (string.Empty, true, totalBatches);
            }

            if (!isLastTile)
            {
                source.Finish(t, tiles[t + 1].Top);
            }
        }

        var joined = string.Join(" | ", lines);
        lines.Clear();
        return (joined, false, totalBatches);
    }

    /// <summary>Where <see cref="ReadTilesAsync"/> gets each tile's rows from.</summary>
    private interface ITileSource
    {
        int Width { get; }

        /// <summary>Makes the tile's rows available; false when the read must stop and return null.</summary>
        ValueTask<bool> LoadAsync(int index, int top, int bottom, bool isLast, CancellationToken ct);

        ReadOnlySpan<byte> Tile(int top, int height);

        void Finish(int index, int nextTop);
    }

    /// <summary>Tiles cut from a page already decoded in full.</summary>
    private readonly struct PageTiles(NativeRaster page) : ITileSource
    {
        public int Width => page.Width;

        public ValueTask<bool> LoadAsync(int index, int top, int bottom, bool isLast, CancellationToken ct) => new(true);

        public ReadOnlySpan<byte> Tile(int top, int height) => page.Rows(top, height);

        public void Finish(int index, int nextTop)
        {
        }
    }

    /// <summary>Tiles streamed from a tall strip, each fetch holding an image permit for the rows it decodes.</summary>
    private readonly struct StreamedTiles : ITileSource
    {
        private readonly PageTextReader _owner;
        private readonly TileBandStream _stream;

        public StreamedTiles(PageTextReader owner, TileBandStream stream)
        {
            _owner = owner;
            _stream = stream;
        }

        public int Width => _stream.Width;

        public async ValueTask<bool> LoadAsync(int index, int top, int bottom, bool isLast, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _owner._disposed) != 0)
            {
                return false;
            }

            var plan = _stream.PrepareTile(index, top, bottom, isLast);
            if (plan.FetchRows > 0)
            {
                using (await ImageWorkGate.HoldAsync(ImageWorkGate.Weigh(_stream.Width, plan.FetchRows), ct))
                {
                    _stream.FetchNewRows(plan);
                }
            }

            return Volatile.Read(ref _owner._disposed) == 0;
        }

        public ReadOnlySpan<byte> Tile(int top, int height) => _stream.CurrentTileSpan(height);

        public void Finish(int index, int nextTop) => _stream.FinishTile(index, nextTop);
    }

    private (bool StoppedOfficial, int BatchesRun) ReadTile(
        Models models, Scratch scratch, ReadOnlySpan<byte> tile, int tileWidth, int tileHeight,
        List<string> lines, bool multiTile, bool isLastTile, int minRecWidth, bool stopOnOfficial)
    {
        var detShape = DetectionShape(tileWidth, tileHeight);

        if (models.UsesEnvArena &&
            models.ArenaMaxHeight > 0 &&
            (detShape.Height > models.ArenaMaxHeight || detShape.Width > models.ArenaMaxWidth))
        {
            FlushArena(models);
        }

        Boxes(models, scratch, tile, tileWidth, tileHeight, detShape.Width, detShape.Height);
        if (scratch.Boxes.Count > 0 || isLastTile)
        {
            // Release the native detection input buffer before recognition so it never stacks on
            // recognition activations. It is reused only across consecutive empty tiles of one page:
            // Scratch.TrimOversized frees it after every page.
            scratch.ReleaseDetInput();
        }

        if (models.UsesEnvArena)
        {
            models.HasArenaAllocations = true;
            if (detShape.Height > models.ArenaMaxHeight) models.ArenaMaxHeight = detShape.Height;
            if (detShape.Width > models.ArenaMaxWidth) models.ArenaMaxWidth = detShape.Width;
            if (multiTile || detShape.Height * detShape.Width > ShrinkAbovePixels)
            {
                models.NeedsShrink = true;
            }
        }

        var (shrunk, stoppedOfficial, batchesRun) = Recognise(
            models, scratch, tile, tileWidth, tileHeight, lines,
            isLastTile, minRecWidth, stopOnOfficial);
        if (shrunk)
        {
            models.NeedsShrink = false;
            models.ArenaMaxHeight = 0;
            models.ArenaMaxWidth = 0;
        }
        else if (models.UsesEnvArena && models.NeedsShrink && (isLastTile || stoppedOfficial))
        {
            FlushArena(models);
        }

        return (stoppedOfficial, batchesRun);
    }

    private static (int Height, int Width) DetectionShape(int w, int h)
    {
        var s = Math.Min(Math.Min((double)ShortSide / Math.Min(h, w), (double)LongSide / Math.Max(h, w)), MaxUpscale);
        var dw = Math.Max(32, (int)Math.Round(w * s / 32) * 32);
        var dh = Math.Max(32, (int)Math.Round(h * s / 32) * 32);
        return (dh, dw);
    }

    /// <summary>
    /// Runs a minimal recognition inference with <see cref="Models.ShrinkRunOptions"/> so ORT's
    /// <c>BFCArena::Shrink()</c> releases all unreferenced <c>cpu:0</c> arena regions. When the
    /// recognition output shape is known, passes a caller-owned output buffer so ORT does not keep
    /// an arena chunk alive for the dummy run's output tensor while another lease holds the arena.
    /// </summary>
    private unsafe void FlushArena(Models models)
    {
        const int flushFloats = 3 * LineHeight * ArenaFlushWidth;
        var ptr = NativeMemory.AllocZeroed((nuint)flushFloats, sizeof(float));
        try
        {
            using var input = OrtValue.CreateTensorValueWithData(
                OrtMemoryInfo.DefaultInstance, TensorElementType.Float, FlushShape, (IntPtr)ptr, (long)flushFloats * sizeof(float));
            if (TryRunFlushWithCallerOutput(models, input))
            {
                _lastFlushUsedCallerOwnedOutput = true;
            }
            else
            {
                using var fallback = models.Recognition.Run(
                    models.ShrinkRunOptions, models.RecognitionInputNames, [input], models.RecognitionOutputNames);
                if (fallback.Count == 1)
                {
                    models.FlushOutputShape = [.. fallback[0].GetTensorTypeAndShape().Shape];
                }

                _lastFlushUsedCallerOwnedOutput = false;
            }
        }
        finally
        {
            NativeMemory.Free(ptr);
        }

        Interlocked.Increment(ref _arenaShrinkCount);
        models.NeedsShrink = false;
        models.HasArenaAllocations = false;
        models.ArenaMaxHeight = 0;
        models.ArenaMaxWidth = 0;
    }

    private static unsafe bool TryRunFlushWithCallerOutput(Models models, OrtValue input)
    {
        if (models.FlushOutputShape is not { Length: > 0 } outputShape || models.RecognitionOutputNames.Length != 1)
        {
            return false;
        }

        long elements = 1;
        foreach (var dim in outputShape)
        {
            if (dim <= 0)
            {
                return false;
            }

            elements = checked(elements * dim);
        }

        var outPtr = NativeMemory.Alloc((nuint)elements, sizeof(float));
        try
        {
            using var output = OrtValue.CreateTensorValueWithData(
                OrtMemoryInfo.DefaultInstance, TensorElementType.Float, outputShape, (IntPtr)outPtr, elements * sizeof(float));
            models.Recognition.Run(
                models.ShrinkRunOptions, models.RecognitionInputNames, [input], models.RecognitionOutputNames, [output]);
            return true;
        }
        catch (OnnxRuntimeException)
        {
            models.FlushOutputShape = null;
            return false;
        }
        finally
        {
            NativeMemory.Free(outPtr);
        }
    }

    private static void ComputeTiles(int width, int height, List<(int Top, int Bottom)> tiles)
    {
        tiles.Clear();
        if (height <= TileAbove * width)
        {
            tiles.Add((0, height));
            return;
        }

        var step = (int)(TileStep * width);
        var tall = (int)(TileWidths * width);
        var end = Math.Max(1, height - (int)((TileWidths - TileStep) * width));
        for (var y = 0; y < end; y += step)
        {
            tiles.Add((y, Math.Min(height, y + tall)));
        }
    }

    private static IDisposableReadOnlyCollection<OrtValue> RunDetection(
        Models models, Scratch scratch, ReadOnlySpan<byte> tile, int w, int h, int dw, int dh)
    {
        var detFloats = checked(3 * dw * dh);
        var detSpan = scratch.RentDetInput(detFloats, out var detPtr);
        Resample.ResizeToDetectionTensor(tile, w, h, dw, dh, detSpan, DetectionMean, DetectionStd, scratch.Resample);

        var shape = scratch.DetShape;
        shape[2] = dh;
        shape[3] = dw;
        using var input = OrtValue.CreateTensorValueWithData(
            OrtMemoryInfo.DefaultInstance, TensorElementType.Float, shape, detPtr, (long)detFloats * sizeof(float));
        var inputs = scratch.SingleInput;
        inputs[0] = input;
        try
        {
            return models.Detection.Run(models.NormalRunOptions, models.DetectionInputNames, inputs, models.DetectionOutputNames);
        }
        finally
        {
            inputs[0] = null!;
        }
    }

    /// <summary>Oriented text boxes in the tile's own pixels, top to bottom, written into <see cref="Scratch.Boxes"/>.</summary>
    private static void Boxes(Models models, Scratch scratch, ReadOnlySpan<byte> tile, int w, int h, int dw, int dh)
    {
        using var results = RunDetection(models, scratch, tile, w, h, dw, dh);
        var output = results[0];
        var dims = output.GetTensorTypeAndShape().Shape;
        var mapH = (int)dims[2];
        var mapW = (int)dims[3];
        Debug.Assert(mapW <= MaxMapSide && mapH <= MaxMapSide, "A detection map side must fit the 16-bit packed coordinates.");

        var prob = output.GetTensorDataAsSpan<float>();

        var total = mapW * mapH;
        var words = (total + 63) >> 6;
        var maskBits = scratch.RentMaskBits(words);
        maskBits.Clear();

        var thresholdVec = new Vector<float>(Threshold);
        var vecWidth = Vector<float>.Count;
        for (var y = 0; y < mapH; y++)
        {
            var row = y * mapW;
            var hasBelow = y + 1 < mapH;
            var x = 0;
            if (Vector.IsHardwareAccelerated && mapW >= vecWidth)
            {
                var limit = mapW - vecWidth;
                for (; x <= limit; x += vecWidth)
                {
                    if (!Vector.GreaterThanAny(new Vector<float>(prob.Slice(row + x, vecWidth)), thresholdVec))
                    {
                        continue;
                    }

                    for (var i = 0; i < vecWidth; i++)
                    {
                        var cx = x + i;
                        if (prob[row + cx] > Threshold)
                        {
                            MarkDilated2x2(maskBits, row + cx, cx, mapW, hasBelow);
                        }
                    }
                }
            }

            for (; x < mapW; x++)
            {
                if (prob[row + x] > Threshold)
                {
                    MarkDilated2x2(maskBits, row + x, x, mapW, hasBelow);
                }
            }
        }

        double fx = (double)w / mapW, fy = (double)h / mapH;
        var boxes = scratch.Boxes;
        boxes.Clear();
        var pixels = scratch.Pixels;
        var stack = scratch.Stack;
        stack.Clear();

        for (var wordIndex = 0; wordIndex < words; wordIndex++)
        {
            ulong word;
            while ((word = maskBits[wordIndex]) != 0)
            {
                var bit = BitOperations.TrailingZeroCount(word);
                var start = (wordIndex << 6) + bit;
                maskBits[wordIndex] = word & (word - 1);

                var seedY = Math.DivRem(start, mapW, out var seedX);
                int x0 = seedX, x1 = seedX, y0 = seedY, y1 = seedY;
                double score = 0;
                long sumDx = 0, sumDy = 0, sumDx2 = 0, sumDy2 = 0, sumDxDy = 0;

                pixels.Clear();
                stack.Push((seedY << 16) | seedX);
                while (stack.Count > 0)
                {
                    var packed = stack.Pop();
                    pixels.Add(packed);
                    var ax = packed & 0xFFFF;
                    var ay = packed >> 16;
                    if (ax < x0) x0 = ax;
                    if (ax > x1) x1 = ax;
                    if (ay < y0) y0 = ay;
                    if (ay > y1) y1 = ay;

                    score += prob[ay * mapW + ax];
                    long dx = ax - seedX;
                    long dy = ay - seedY;
                    sumDx += dx;
                    sumDy += dy;
                    sumDx2 += dx * dx;
                    sumDy2 += dy * dy;
                    sumDxDy += dx * dy;

                    var nyStart = ay > 0 ? ay - 1 : 0;
                    var nyEnd = ay + 1 < mapH ? ay + 1 : mapH - 1;
                    var nxStart = ax > 0 ? ax - 1 : 0;
                    var nxEnd = ax + 1 < mapW ? ax + 1 : mapW - 1;
                    for (var ny = nyStart; ny <= nyEnd; ny++)
                    {
                        var nRow = ny * mapW;
                        for (var nx = nxStart; nx <= nxEnd; nx++)
                        {
                            var next = nRow + nx;
                            var nextWord = next >> 6;
                            var nextMask = 1UL << (next & 63);
                            if ((maskBits[nextWord] & nextMask) != 0)
                            {
                                maskBits[nextWord] &= ~nextMask;
                                stack.Push((ny << 16) | nx);
                            }
                        }
                    }
                }

                if (Component(pixels, seedX, seedY, x0, x1, y0, y1, score, sumDx, sumDy, sumDx2, sumDy2, sumDxDy, fx, fy, boxes.Count) is { } box)
                {
                    boxes.Add(box);
                }
            }
        }

        boxes.Sort(BoxTopToBottomComparer);
    }

    private static int CompareBoxTopToBottom(Box a, Box b)
    {
        var cmp = (a.Cy - a.Thickness / 2).CompareTo(b.Cy - b.Thickness / 2);
        if (cmp != 0) return cmp;
        cmp = a.Cx.CompareTo(b.Cx);
        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
    }

    private static void MarkDilated2x2(Span<ulong> maskBits, int idx, int x, int mapW, bool hasBelow)
    {
        maskBits[idx >> 6] |= 1UL << (idx & 63);
        var hasRight = x + 1 < mapW;
        if (hasRight)
        {
            var rIdx = idx + 1;
            maskBits[rIdx >> 6] |= 1UL << (rIdx & 63);
        }

        if (hasBelow)
        {
            var bIdx = idx + mapW;
            maskBits[bIdx >> 6] |= 1UL << (bIdx & 63);
            if (hasRight)
            {
                var brIdx = bIdx + 1;
                maskBits[brIdx >> 6] |= 1UL << (brIdx & 63);
            }
        }
    }

    private static Box? Component(
        List<int> pixels, int seedX, int seedY, int x0, int x1, int y0, int y1,
        double score, long sumDx, long sumDy, long sumDx2, long sumDy2, long sumDxDy,
        double fx, double fy, int order)
    {
        var count = pixels.Count;
        if (Math.Min(x1 - x0 + 1, y1 - y0 + 1) < MinComponentSide || score / count < BoxThreshold)
        {
            return null;
        }

        var meanDx = (double)sumDx / count;
        var meanDy = (double)sumDy / count;
        var mx = (seedX + meanDx + 0.5) * fx;
        var my = (seedY + meanDy + 0.5) * fy;
        var sxx = (sumDx2 - sumDx * meanDx) * fx * fx;
        var syy = (sumDy2 - sumDy * meanDy) * fy * fy;
        var sxy = (sumDxDy - sumDx * meanDy) * fx * fy;

        var theta = 0.5 * Math.Atan2(2 * sxy / count, (sxx - syy) / count);
        var (ux, uy) = (Math.Cos(theta), Math.Sin(theta));
        var (minU, maxU, minV, maxV) = Spans(CollectionsMarshal.AsSpan(pixels), fx, fy, mx, my, ux, uy);
        double length = maxU - minU + fx, thickness = maxV - minV + fy;
        if (length < AspectForAngle * thickness)
        {
            // Too square for its direction to mean anything: keep it upright.
            (ux, uy) = (1, 0);
            minU = (x0 + 0.5) * fx - mx;
            maxU = (x1 + 0.5) * fx - mx;
            minV = (y0 + 0.5) * fy - my;
            maxV = (y1 + 0.5) * fy - my;
            (length, thickness) = (maxU - minU + fx, maxV - minV + fy);
        }

        double cu = (maxU + minU) / 2, cv = (maxV + minV) / 2;
        var cx = mx + cu * ux - cv * uy;
        var cy = my + cu * uy + cv * ux;
        var grow = length * thickness * Unclip / (2 * (length + thickness));
        length += 2 * grow;
        thickness += 2 * grow;
        if (Math.Min(length, thickness) < MinSide * fx)
        {
            return null;
        }

        if (thickness > length)
        {
            // A tall upright box is vertical text: read it top to bottom.
            (ux, uy, length, thickness) = (0, 1, thickness, length);
        }

        return new Box(cx, cy, ux, uy, length, thickness, order);
    }

    private static (double MinU, double MaxU, double MinV, double MaxV) Spans(
        ReadOnlySpan<int> pixels, double fx, double fy, double mx, double my, double ux, double uy)
    {
        double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
        var uxFx = fx * ux;
        var uyFy = fy * uy;
        var uyFx = fx * uy;
        var uxFy = fy * ux;
        var baseX = 0.5 * fx - mx;
        var baseY = 0.5 * fy - my;
        var baseU = baseX * ux + baseY * uy;
        var baseV = -baseX * uy + baseY * ux;
        foreach (var packed in pixels)
        {
            var x = packed & 0xFFFF;
            var y = packed >> 16;
            var u = x * uxFx + y * uyFy + baseU;
            var v = -x * uyFx + y * uxFy + baseV;
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        return (minU, maxU, minV, maxV);
    }

    private static (int Width, int Height) CropSize(Box box) =>
        (Math.Max(1, (int)Math.Round(box.Length)), Math.Max(1, (int)Math.Round(box.Thickness)));

    /// <summary>The box cut out upright into <see cref="Scratch.CropBuffer"/>: its length along x, its thickness along y, sampled bilinearly with edges repeated.</summary>
    private static (int Width, int Height) CropInto(ReadOnlySpan<byte> source, int w, int h, Box box, Scratch scratch)
    {
        if (w <= 0 || h <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(w));
        }

        var srcBytes = checked(w * h * 3);
        if (source.Length < srcBytes)
        {
            throw new ArgumentException("Source buffer is smaller than w * h * 3.", nameof(source));
        }

        var (wd, ht) = CropSize(box);
        var cropBytes = checked(wd * ht * 3);
        double vx = -box.Uy, vy = box.Ux;
        var ox = box.Cx - box.Ux * box.Length / 2 - vx * box.Thickness / 2;
        var oy = box.Cy - box.Uy * box.Length / 2 - vy * box.Thickness / 2;
        var output = scratch.RentCropBuffer(cropBytes);
        if (output.Length < cropBytes)
        {
            throw new InvalidOperationException("Crop scratch buffer is smaller than required.");
        }

        var maxX = w - 1;
        var maxY = h - 1;
        ref var srcRef = ref MemoryMarshal.GetReference(source);
        ref var dstBaseRef = ref MemoryMarshal.GetReference(output);
        var rowStrideBytes = w * 3;

        if (box.Ux == 1.0 && box.Uy == 0.0)
        {
            CropUprightHorizontal(ref srcRef, w, maxX, maxY, rowStrideBytes, ref dstBaseRef, wd, ht, ox, oy);
            return (wd, ht);
        }

        for (var y = 0; y < ht; y++)
        {
            var dstRowBase = y * wd * 3;
            var vxY = vx * y;
            var vyY = vy * y;
            for (var x = 0; x < wd; x++)
            {
                // Keep (Ux * x + vx * y) + ox association identical to the reference crop.
                var sx = box.Ux * x + vxY + ox;
                var sy = box.Uy * x + vyY + oy;
                var ix = (int)Math.Floor(sx);
                var iy = (int)Math.Floor(sy);
                var ax = sx - ix;
                var ay = sy - iy;
                var oneMinusAx = 1 - ax;
                var oneMinusAy = 1 - ay;
                int o00, o01, o10, o11;
                if ((uint)ix < (uint)maxX && (uint)iy < (uint)maxY)
                {
                    o00 = iy * rowStrideBytes + ix * 3;
                    o01 = o00 + 3;
                    o10 = o00 + rowStrideBytes;
                    o11 = o10 + 3;
                }
                else
                {
                    var xa = Math.Clamp(ix, 0, maxX) * 3;
                    var xb = Math.Clamp(ix + 1, 0, maxX) * 3;
                    var yaOff = Math.Clamp(iy, 0, maxY) * rowStrideBytes;
                    var ybOff = Math.Clamp(iy + 1, 0, maxY) * rowStrideBytes;
                    o00 = yaOff + xa;
                    o01 = yaOff + xb;
                    o10 = ybOff + xa;
                    o11 = ybOff + xb;
                }

                var dst = dstRowBase + x * 3;
                var top0 = Unsafe.Add(ref srcRef, o00) * oneMinusAx + Unsafe.Add(ref srcRef, o01) * ax;
                var bot0 = Unsafe.Add(ref srcRef, o10) * oneMinusAx + Unsafe.Add(ref srcRef, o11) * ax;
                Unsafe.Add(ref dstBaseRef, dst) = (byte)Math.Clamp(Math.Round(top0 * oneMinusAy + bot0 * ay), 0, 255);

                var top1 = Unsafe.Add(ref srcRef, o00 + 1) * oneMinusAx + Unsafe.Add(ref srcRef, o01 + 1) * ax;
                var bot1 = Unsafe.Add(ref srcRef, o10 + 1) * oneMinusAx + Unsafe.Add(ref srcRef, o11 + 1) * ax;
                Unsafe.Add(ref dstBaseRef, dst + 1) = (byte)Math.Clamp(Math.Round(top1 * oneMinusAy + bot1 * ay), 0, 255);

                var top2 = Unsafe.Add(ref srcRef, o00 + 2) * oneMinusAx + Unsafe.Add(ref srcRef, o01 + 2) * ax;
                var bot2 = Unsafe.Add(ref srcRef, o10 + 2) * oneMinusAx + Unsafe.Add(ref srcRef, o11 + 2) * ax;
                Unsafe.Add(ref dstBaseRef, dst + 2) = (byte)Math.Clamp(Math.Round(top2 * oneMinusAy + bot2 * ay), 0, 255);
            }
        }

        return (wd, ht);
    }

    private static void CropUprightHorizontal(
        ref byte srcRef, int w, int maxX, int maxY, int rowStrideBytes,
        ref byte dstBaseRef, int wd, int ht, double ox, double oy)
    {
        var ix0 = (int)Math.Floor(ox);
        var iy0 = (int)Math.Floor(oy);
        if (ox == ix0 && oy == iy0 && ix0 >= 0 && ix0 + wd <= w)
        {
            var copyBytes = wd * 3;
            var srcXOff = ix0 * 3;
            for (var y = 0; y < ht; y++)
            {
                var ya = Math.Clamp(iy0 + y, 0, maxY);
                Unsafe.CopyBlockUnaligned(
                    ref Unsafe.Add(ref dstBaseRef, y * copyBytes),
                    ref Unsafe.Add(ref srcRef, ya * rowStrideBytes + srcXOff),
                    (uint)copyBytes);
            }

            return;
        }

        for (var y = 0; y < ht; y++)
        {
            // Keep per-coordinate addition (y + oy, x + ox) identical to ReferenceCrop to preserve exact rounding.
            var sy = y + oy;
            var iy = (int)Math.Floor(sy);
            var ay = sy - iy;
            var oneMinusAy = 1.0 - ay;
            var yaOff = Math.Clamp(iy, 0, maxY) * rowStrideBytes;
            var ybOff = Math.Clamp(iy + 1, 0, maxY) * rowStrideBytes;
            ref var rowA = ref Unsafe.Add(ref srcRef, yaOff);
            ref var rowB = ref Unsafe.Add(ref srcRef, ybOff);
            ref var dstRow = ref Unsafe.Add(ref dstBaseRef, y * wd * 3);

            for (var x = 0; x < wd; x++)
            {
                var sx = x + ox;
                var ix = (int)Math.Floor(sx);
                var ax = sx - ix;
                var oneMinusAx = 1.0 - ax;
                int xa, xb;
                if ((uint)ix < (uint)maxX)
                {
                    xa = ix * 3;
                    xb = xa + 3;
                }
                else
                {
                    xa = Math.Clamp(ix, 0, maxX) * 3;
                    xb = Math.Clamp(ix + 1, 0, maxX) * 3;
                }

                SampleBilinearPixel(ref rowA, ref rowB, xa, xb, ref dstRow, x * 3, oneMinusAx, ax, oneMinusAy, ay);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleBilinearPixel(
        ref byte rowA, ref byte rowB, int xa, int xb, ref byte dstRow, int dst,
        double oneMinusAx, double ax, double oneMinusAy, double ay)
    {
        var top0 = Unsafe.Add(ref rowA, xa) * oneMinusAx + Unsafe.Add(ref rowA, xb) * ax;
        var bot0 = Unsafe.Add(ref rowB, xa) * oneMinusAx + Unsafe.Add(ref rowB, xb) * ax;
        Unsafe.Add(ref dstRow, dst) = (byte)Math.Clamp(Math.Round(top0 * oneMinusAy + bot0 * ay), 0, 255);

        var top1 = Unsafe.Add(ref rowA, xa + 1) * oneMinusAx + Unsafe.Add(ref rowA, xb + 1) * ax;
        var bot1 = Unsafe.Add(ref rowB, xa + 1) * oneMinusAx + Unsafe.Add(ref rowB, xb + 1) * ax;
        Unsafe.Add(ref dstRow, dst + 1) = (byte)Math.Clamp(Math.Round(top1 * oneMinusAy + bot1 * ay), 0, 255);

        var top2 = Unsafe.Add(ref rowA, xa + 2) * oneMinusAx + Unsafe.Add(ref rowA, xb + 2) * ax;
        var bot2 = Unsafe.Add(ref rowB, xa + 2) * oneMinusAx + Unsafe.Add(ref rowB, xb + 2) * ax;
        Unsafe.Add(ref dstRow, dst + 2) = (byte)Math.Clamp(Math.Round(top2 * oneMinusAy + bot2 * ay), 0, 255);
    }

    /// <summary>
    /// Groups aspect-sorted boxes into recognition batches: normal lines (at or below <see cref="LineWidth"/>)
    /// stay up to <see cref="Batch"/> items, while wide banners shrink to fit <see cref="MaxWideRecBatchWidth"/>
    /// without dragging narrow crops into an outlier wide width.
    /// </summary>
    internal static void PlanRecognitionBatches(
        ReadOnlySpan<int> order, ReadOnlySpan<int> recWidths, int count, int minRecWidth,
        List<(int Start, int Length, int Width)> planned)
    {
        planned.Clear();
        for (var b = 0; b < count;)
        {
            var batchLen = 1;
            var width = AlignBatchWidth(recWidths[order[b]], minRecWidth);
            while (batchLen < Batch && b + batchLen < count)
            {
                var candWidth = AlignBatchWidth(recWidths[order[b + batchLen]], minRecWidth);
                var nextLen = batchLen + 1;
                if (candWidth > width &&
                    (candWidth > width * 2 || (candWidth > LineWidth && batchLen * (candWidth - width) > LineWidth)))
                {
                    break;
                }

                if (candWidth > LineWidth && nextLen * candWidth > MaxWideRecBatchWidth)
                {
                    break;
                }

                width = candWidth;
                batchLen = nextLen;
            }

            planned.Add((b, batchLen, width));
            b += batchLen;
        }
    }

    /// <summary>
    /// Crops and recognises every box in <see cref="Scratch.Boxes"/> in batches of similar shape,
    /// appending accepted lines to <paramref name="lines"/>.
    /// </summary>
    private (bool Shrunk, bool StoppedOfficial, int BatchesRun) Recognise(
        Models models, Scratch scratch, ReadOnlySpan<byte> tile, int tileWidth, int tileHeight,
        List<string> lines, bool isLastTile, int minRecWidth, bool stopOnOfficial)
    {
        var boxes = scratch.Boxes;
        var count = boxes.Count;
        if (count == 0)
        {
            return (false, false, 0);
        }

        var order = scratch.RentOrder(count);
        var aspects = scratch.RentAspects(count);
        var recWidths = scratch.RentRecWidths(count);
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
            var (wd, ht) = CropSize(boxes[i]);
            aspects[i] = (double)wd / ht;
            recWidths[i] = Math.Max(1, (int)Math.Ceiling((double)LineHeight * wd / ht));
        }

        // Stable O(n log n) sort matching Enumerable.Range(0, count).OrderBy(aspect).
        scratch.SortOrderByAspect(count);

        var results = scratch.RentResults(count);
        bool[]? recognized = stopOnOfficial ? scratch.RentRecognized(count) : null;
        if (recognized is not null)
        {
            recognized.AsSpan(0, count).Clear();
        }

        var shrunk = false;
        var batchesRun = 0;
        var planned = scratch.PlannedBatches;
        PlanRecognitionBatches(order, recWidths, count, minRecWidth, planned);

        // If the very first batch is ultra-wide while a detection arena is cached, flush before running it
        // so its recognition buffers do not stack on top of the detection chunks.
        if (models.UsesEnvArena &&
            models.ArenaMaxHeight * models.ArenaMaxWidth > 0 &&
            planned[0].Width > LineWidth * 2)
        {
            FlushArena(models);
        }

        for (var p = 0; p < planned.Count; p++)
        {
            var (b, batchLen, width) = planned[p];
            var isUltraWide = width > LineWidth * 2;
            if (models.UsesEnvArena && (batchLen * width > ShrinkAboveRecBatchWidth || isUltraWide))
            {
                models.NeedsShrink = true;
            }

            var plane = checked(LineHeight * width);
            var batchFloats = checked(batchLen * 3 * plane);
            var recSpan = scratch.RentRecInput(batchFloats, out var recPtr);
            recSpan.Clear();

            for (var j = 0; j < batchLen; j++)
            {
                var idx = order[b + j];
                var box = boxes[idx];
                var (wd, ht) = CropInto(tile, tileWidth, tileHeight, box, scratch);
                var rw = Math.Min(width, recWidths[idx]);
                Resample.ResizeToRecognitionTensor(
                    scratch.CropSpan(wd * ht * 3), wd, ht, rw, LineHeight, width,
                    recSpan.Slice(j * 3 * plane, 3 * plane), scratch.Resample);
            }

            var recShape = scratch.RecShape;
            recShape[0] = batchLen;
            recShape[3] = width;
            var isLastBatch = p == planned.Count - 1;
            var nextBatchWidth = !isLastBatch ? planned[p + 1].Width : 0;
            var nextBatchNeedsArenaReset = !isLastBatch &&
                models.UsesEnvArena &&
                nextBatchWidth > LineWidth * 2 &&
                (models.ArenaMaxHeight * models.ArenaMaxWidth > 0 || nextBatchWidth > width);
            var shrinkNow = models.UsesEnvArena && ((models.NeedsShrink && isLastTile && isLastBatch) || nextBatchNeedsArenaReset);
            var runOptions = shrinkNow ? models.ShrinkRunOptions : models.NormalRunOptions;
            var inputs = scratch.SingleInput;

            using (var input = OrtValue.CreateTensorValueWithData(
                OrtMemoryInfo.DefaultInstance, TensorElementType.Float, recShape, recPtr, (long)batchFloats * sizeof(float)))
            {
                inputs[0] = input;
                try
                {
                    using var output = models.Recognition.Run(
                        runOptions, models.RecognitionInputNames, inputs, models.RecognitionOutputNames);
                    batchesRun++;
                    if (shrinkNow)
                    {
                        Interlocked.Increment(ref _arenaShrinkCount);
                        // An ultra-wide batch's output tensor is still live during ORT's end-of-Run shrink;
                        // keep NeedsShrink set so ReadTile flushes that output region after disposal.
                        if (isUltraWide)
                        {
                            shrunk = false;
                            models.NeedsShrink = true;
                        }
                        else
                        {
                            shrunk = isLastBatch;
                            models.NeedsShrink = false;
                        }

                        models.ArenaMaxHeight = 0;
                        models.ArenaMaxWidth = 0;
                    }

                    if (models.UsesEnvArena)
                    {
                        models.HasArenaAllocations = true;
                    }

                    var probs = output[0];
                    var dims = probs.GetTensorTypeAndShape().Shape;
                    var steps = (int)dims[1];
                    var classes = (int)dims[2];

                    var flat = probs.GetTensorDataAsSpan<float>();
                    for (var j = 0; j < batchLen; j++)
                    {
                        var idx = order[b + j];
                        results[idx] = DecodeCtc(
                            flat.Slice(j * steps * classes, steps * classes), steps, classes, models.Characters, scratch.TextBuilder);
                        if (recognized is not null)
                        {
                            recognized[idx] = true;
                        }
                    }
                }
                finally
                {
                    inputs[0] = null!;
                }
            }

            if (recognized is not null && (!isLastBatch || !isLastTile) &&
                HasGuaranteedOfficialVerdict(lines, results, recognized, count, scratch.TextBuilder))
            {
                results.AsSpan(0, count).Clear();
                return (shrunk, true, batchesRun);
            }
        }

        for (var i = 0; i < count; i++)
        {
            var (text, score) = results[i];
            if (score >= TextScore && !string.IsNullOrWhiteSpace(text))
            {
                lines.Add(text);
                scratch.Placed?.Add(boxes[i].Line(text, scratch.TileTop));
            }
        }

        results.AsSpan(0, count).Clear();
        return (shrunk, false, batchesRun);
    }

    /// <summary>
    /// Buckets recognition widths to a small set of coarse multiples of 32 (96, 160, 224, 320, then 64 px
    /// steps above 320) to cut padding FLOPs while keeping shared CPU arena chunk diversity low.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlignBatchWidth(int rw, int minWidth)
    {
        if (rw <= minWidth)
        {
            return minWidth;
        }

        if (rw <= LineWidth)
        {
            if (rw <= 96) return 96;
            if (rw <= 160) return 160;
            if (rw <= 224) return 224;
            return LineWidth;
        }

        return checked(((rw + 63) / 64) * 64);
    }

    /// <summary>
    /// Checks whether the lines recognized so far already contain at least two publisher markers
    /// (in which case <see cref="CreditText.IsScanlator"/> is guaranteed false regardless of remaining lines).
    /// Unread slots are separated by <c>\x01</c> so squashed phrases cannot falsely bridge across unread gaps.
    /// </summary>
    private static bool HasGuaranteedOfficialVerdict(
        List<string> priorLines, (string Text, double Score)[] results, bool[] recognized, int count, StringBuilder sb)
    {
        sb.Clear();
        for (var i = 0; i < priorLines.Count; i++)
        {
            if (sb.Length > 0) sb.Append(" | ");
            sb.Append(priorLines[i]);
        }

        var gapPending = false;
        for (var i = 0; i < count; i++)
        {
            if (!recognized[i])
            {
                gapPending = true;
                continue;
            }

            var (text, score) = results[i];
            if (score < TextScore || string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (gapPending)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append('\x01');
                gapPending = false;
            }

            if (sb.Length > 0) sb.Append(" | ");
            sb.Append(text);
        }

        if (sb.Length == 0)
        {
            return false;
        }

        // Appending a guaranteed strong sign isolated by \x01 returns false if and only if official >= 2.
        sb.Append(" | \x01 | discord");
        return !CreditText.IsScanlator(sb.ToString(), colour: false);
    }

    /// <summary>Greedy CTC: the best class per step, blanks and repeats dropped; the score is the mean of the kept steps.</summary>
    private static (string Text, double Score) DecodeCtc(
        ReadOnlySpan<float> probs, int steps, int classes, string[] characters, StringBuilder text)
    {
        // The bundled PP-OCRv3 recognition model ends in Softmax (non-negative probabilities summing to 1),
        // so any class above 0.5001 is necessarily the unique argmax for that timestep.
        const float DominantProbability = 0.5001f;

        text.Clear();
        double total = 0;
        var kept = 0;
        var previous = 0;
        ref var probsRef = ref MemoryMarshal.GetReference(probs);
        for (var t = 0; t < steps; t++)
        {
            ref var rowRef = ref Unsafe.Add(ref probsRef, t * classes);
            var best = 0;
            var bestVal = rowRef;
            if (bestVal <= DominantProbability)
            {
                var k = 1;
                if (Vector256.IsHardwareAccelerated && classes > 32)
                {
                    var bestVec = Vector256.Create(bestVal);
                    var limit32 = classes - 32;
                    for (; k <= limit32; k += 32)
                    {
                        var v0 = Vector256.LoadUnsafe(ref rowRef, (nuint)k);
                        var v1 = Vector256.LoadUnsafe(ref rowRef, (nuint)(k + 8));
                        var v2 = Vector256.LoadUnsafe(ref rowRef, (nuint)(k + 16));
                        var v3 = Vector256.LoadUnsafe(ref rowRef, (nuint)(k + 24));
                        var max01 = Vector256.Max(v0, v1);
                        var max23 = Vector256.Max(v2, v3);
                        var maxAll = Vector256.Max(max01, max23);
                        if (Vector256.GreaterThanAny(maxAll, bestVec))
                        {
                            for (var i = 0; i < 32; i++)
                            {
                                var v = Unsafe.Add(ref rowRef, k + i);
                                if (v > bestVal)
                                {
                                    best = k + i;
                                    bestVal = v;
                                }
                            }

                            if (bestVal > DominantProbability)
                            {
                                k = classes;
                                break;
                            }

                            bestVec = Vector256.Create(bestVal);
                        }
                    }

                    var limit8 = classes - 8;
                    for (; k <= limit8; k += 8)
                    {
                        var v = Vector256.LoadUnsafe(ref rowRef, (nuint)k);
                        if (Vector256.GreaterThanAny(v, bestVec))
                        {
                            for (var i = 0; i < 8; i++)
                            {
                                var val = Unsafe.Add(ref rowRef, k + i);
                                if (val > bestVal)
                                {
                                    best = k + i;
                                    bestVal = val;
                                }
                            }

                            if (bestVal > DominantProbability)
                            {
                                k = classes;
                                break;
                            }

                            bestVec = Vector256.Create(bestVal);
                        }
                    }
                }
                else if (Vector128.IsHardwareAccelerated && classes > 16)
                {
                    var bestVec = Vector128.Create(bestVal);
                    var limit16 = classes - 16;
                    for (; k <= limit16; k += 16)
                    {
                        var v0 = Vector128.LoadUnsafe(ref rowRef, (nuint)k);
                        var v1 = Vector128.LoadUnsafe(ref rowRef, (nuint)(k + 4));
                        var v2 = Vector128.LoadUnsafe(ref rowRef, (nuint)(k + 8));
                        var v3 = Vector128.LoadUnsafe(ref rowRef, (nuint)(k + 12));
                        var maxAll = Vector128.Max(Vector128.Max(v0, v1), Vector128.Max(v2, v3));
                        if (Vector128.GreaterThanAny(maxAll, bestVec))
                        {
                            for (var i = 0; i < 16; i++)
                            {
                                var v = Unsafe.Add(ref rowRef, k + i);
                                if (v > bestVal)
                                {
                                    best = k + i;
                                    bestVal = v;
                                }
                            }

                            if (bestVal > DominantProbability)
                            {
                                k = classes;
                                break;
                            }

                            bestVec = Vector128.Create(bestVal);
                        }
                    }
                }

                for (; k < classes; k++)
                {
                    var v = Unsafe.Add(ref rowRef, k);
                    if (v > bestVal)
                    {
                        best = k;
                        bestVal = v;
                        if (bestVal > DominantProbability)
                        {
                            break;
                        }
                    }
                }
            }

            if (best != 0 && best != previous)
            {
                text.Append(best < characters.Length ? characters[best] : "");
                total += bestVal;
                kept++;
            }

            previous = best;
        }

        return (text.ToString(), kept == 0 ? 0 : total / kept);
    }

    internal static bool HasGuaranteedOfficialVerdictForTest(
        IReadOnlyList<string> priorLines, (string Text, double Score)[] results, bool[] recognized) =>
        HasGuaranteedOfficialVerdict([.. priorLines], results, recognized, results.Length, new StringBuilder(128));

    internal static (byte[] Pixels, int Width, int Height) CropForTest(
        ReadOnlySpan<byte> source, int width, int height,
        double cx, double cy, double ux, double uy, double length, double thickness)
    {
        using var scratch = new Scratch();
        var (wd, ht) = CropInto(source, width, height, new Box(cx, cy, ux, uy, length, thickness, 0), scratch);
        return (scratch.CropSpan(wd * ht * 3).ToArray(), wd, ht);
    }

    internal static List<(int Top, int Bottom, int Width, byte[] Pixels)> StreamTilesForTest(
        byte[] image, double share, bool bottom)
    {
        var tiles = new List<(int Top, int Bottom)>();
        var output = new List<(int Top, int Bottom, int Width, byte[] Pixels)>();
        using var stream = new TileBandStream(OpenRgb(image), share, bottom, tiles);
        if (tiles.Count <= 1)
        {
            using var whole = stream.MaterializeRegion();
            output.Add((0, whole.Height, whole.Width, whole.Span.ToArray()));
            return output;
        }

        for (var t = 0; t < tiles.Count; t++)
        {
            var (top, tileBottom) = tiles[t];
            var tileHeight = tileBottom - top;
            var isLastTile = t == tiles.Count - 1;
            var plan = stream.PrepareTile(t, top, tileBottom, isLastTile);
            if (plan.FetchRows > 0)
            {
                stream.FetchNewRows(plan);
            }

            output.Add((top, tileBottom, stream.Width, stream.CurrentTileSpan(tileHeight).ToArray()));
            if (!isLastTile)
            {
                stream.FinishTile(t, tiles[t + 1].Top);
            }
        }

        return output;
    }

    private readonly record struct Box(double Cx, double Cy, double Ux, double Uy, double Length, double Thickness, int Order)
    {
        public TextLine Line(string text, int tileTop)
        {
            var halfWidth = (Math.Abs(Ux) * Length + Math.Abs(Uy) * Thickness) / 2;
            var halfHeight = (Math.Abs(Uy) * Length + Math.Abs(Ux) * Thickness) / 2;
            return new TextLine(text, Cx - halfWidth, tileTop + Cy - halfHeight, Cx + halfWidth, tileTop + Cy + halfHeight);
        }
    }

    /// <summary>
    /// One tile's fetch, worked out once by <see cref="TileBandStream.PrepareTile"/>: source rows
    /// <see cref="FetchStart"/> onwards (<see cref="FetchRows"/> of them, aligned) are decoded, rows up to
    /// <see cref="NeedSrcEnd"/> land in the tile buffer at <see cref="DstRowOffset"/>, and the rest is kept as the tail.
    /// </summary>
    private readonly record struct TilePlan(
        int Index, int Top, int Bottom, bool IsLast,
        int FetchStart, int FetchRows, int NeedSrcStart, int NeedSrcEnd, int DstRowOffset);

    /// <summary>
    /// Streams a tall sequential <see cref="VipsImage"/> tile by tile into native memory, retaining only
    /// the vertical overlap rows between adjacent tiles instead of materializing the full strip.
    /// Source pulls are aligned to <see cref="StripAlign"/> rows so libvips' sequential loader never
    /// sees a mid-MCU/mid-tile boundary across consecutive pulls.
    /// </summary>
    private sealed unsafe class TileBandStream : IDisposable
    {
        private const int StripAlign = 16;

        private VipsImage? _rgb;
        private NativeRaster? _firstTile;
        private IntPtr _tileBuf;
        private IntPtr _tailBuf;
        private readonly long _stride;
        private readonly long _tileBufBytes;
        private readonly long _tailBufBytes;
        private readonly int _sourceHeight;
        private readonly int _regionTop;
        private int _prevTop;
        private int _prevBottom;
        private int _srcDecodedTo;
        private int _tailSrcTop;
        private int _tailRows;

        public TileBandStream(VipsImage rgb, double share, bool bottom, List<(int Top, int Bottom)> tiles)
        {
            _rgb = rgb;
            try
            {
                Width = rgb.Width;
                _sourceHeight = rgb.Height;
                (_regionTop, RegionHeight) = ComputeRegion(_sourceHeight, share, bottom);
                _stride = checked((long)Width * 3);
                ComputeTiles(Width, RegionHeight, tiles);

                var maxTileHeight = 0;
                for (var i = 0; i < tiles.Count; i++)
                {
                    var h = tiles[i].Bottom - tiles[i].Top;
                    if (h > maxTileHeight) maxTileHeight = h;
                }

                _tileBufBytes = checked(_stride * maxTileHeight);
                _tailBufBytes = checked(_stride * StripAlign);
                if (tiles.Count > 1 && _tileBufBytes > int.MaxValue)
                {
                    throw new InvalidOperationException("Tile buffer exceeds span limit.");
                }
            }
            catch
            {
                _rgb.Dispose();
                _rgb = null;
                throw;
            }
        }

        public int Width { get; }
        public int RegionHeight { get; }

        public NativeRaster MaterializeRegion()
        {
            var rgb = _rgb ?? throw new ObjectDisposedException(nameof(TileBandStream));
            try
            {
                if (_regionTop == 0 && RegionHeight == _sourceHeight)
                {
                    return NativeRaster.FromVips(rgb);
                }

                using var cut = rgb.Crop(0, _regionTop, Width, RegionHeight);
                return NativeRaster.FromVips(cut);
            }
            finally
            {
                ReleaseSource();
            }
        }

        /// <summary>
        /// Moves the overlap rows into place and takes what it can from the saved tail, then says which
        /// source rows <see cref="FetchNewRows"/> still has to decode. With nothing to fetch the tile is
        /// complete, and the source is released after the last tile.
        /// </summary>
        public TilePlan PrepareTile(int tileIndex, int top, int bottom, bool isLastTile)
        {
            var needSrcEnd = _regionTop + bottom;
            if (tileIndex == 0)
            {
                var wantSrcStart = _regionTop + top;
                var alignedStart = (wantSrcStart / StripAlign) * StripAlign;
                var alignedEnd = AlignUp(needSrcEnd, _sourceHeight);
                return new TilePlan(tileIndex, top, bottom, isLastTile, alignedStart, alignedEnd - alignedStart, wantSrcStart, needSrcEnd, 0);
            }

            var keepRows = Math.Max(0, _prevBottom - top);
            if (keepRows > 0 && _tileBuf != IntPtr.Zero)
            {
                var srcRowOffset = top - _prevTop;
                if (srcRowOffset > 0)
                {
                    var keepBytes = checked(keepRows * _stride);
                    var srcOffset = checked(srcRowOffset * _stride);
                    Buffer.MemoryCopy((byte*)_tileBuf + srcOffset, (byte*)_tileBuf, _tileBufBytes, keepBytes);
                }
            }

            var needSrcStart = _regionTop + top + keepRows;
            var copiedFromTail = ConsumeTail(needSrcStart, needSrcEnd, keepRows);
            int fetchRows;
            if (needSrcStart + copiedFromTail >= needSrcEnd)
            {
                _prevTop = top;
                _prevBottom = bottom;
                fetchRows = 0;
            }
            else
            {
                fetchRows = Math.Max(0, AlignUp(needSrcEnd, _sourceHeight) - _srcDecodedTo);
            }

            if (fetchRows == 0 && isLastTile)
            {
                ReleaseSource();
            }

            var alreadyCopied = Math.Max(0, Math.Min(needSrcEnd, _srcDecodedTo) - needSrcStart);
            return new TilePlan(tileIndex, top, bottom, isLastTile, _srcDecodedTo, fetchRows, needSrcStart, needSrcEnd, keepRows + alreadyCopied);
        }

        public void FetchNewRows(in TilePlan plan)
        {
            var rgb = _rgb ?? throw new ObjectDisposedException(nameof(TileBandStream));
            var (top, bottom, isLastTile) = (plan.Top, plan.Bottom, plan.IsLast);
            if (plan.Index == 0)
            {
                var wantSrcStart = plan.NeedSrcStart;
                var wantSrcEnd = plan.NeedSrcEnd;
                var alignedStart = plan.FetchStart;
                var alignedEnd = plan.FetchStart + plan.FetchRows;
                var pullRows = plan.FetchRows;

                if (alignedStart == wantSrcStart && alignedEnd == wantSrcEnd)
                {
                    using var strip = rgb.Crop(0, alignedStart, Width, pullRows);
                    _firstTile = NativeRaster.FromVips(strip);
                }
                else
                {
                    _tileBuf = (IntPtr)NativeMemory.Alloc((nuint)_tileBufBytes);
                    using var strip = rgb.Crop(0, alignedStart, Width, pullRows);
                    var ptr = strip.WriteToMemory(out var size);
                    try
                    {
                        var expectedBytes = checked((ulong)pullRows * (ulong)_stride);
                        if (ptr == IntPtr.Zero || size != expectedBytes)
                        {
                            throw new InvalidOperationException("Decoded tile strip size mismatch.");
                        }

                        var skipRows = wantSrcStart - alignedStart;
                        var tileRows = wantSrcEnd - wantSrcStart;
                        var tileBytes = checked(tileRows * _stride);
                        Buffer.MemoryCopy((byte*)ptr + skipRows * _stride, (byte*)_tileBuf, _tileBufBytes, tileBytes);

                        var extraRows = alignedEnd - wantSrcEnd;
                        if (extraRows > 0 && !isLastTile)
                        {
                            SaveTail((byte*)ptr + (skipRows + tileRows) * _stride, wantSrcEnd, extraRows);
                        }
                    }
                    finally
                    {
                        if (ptr != IntPtr.Zero)
                        {
                            global::NetVips.NetVips.Free(ptr);
                        }
                    }
                }

                _srcDecodedTo = alignedEnd;
                _prevTop = top;
                _prevBottom = bottom;
                if (isLastTile)
                {
                    ReleaseSource();
                }

                return;
            }

            var needSrcEnd = plan.NeedSrcEnd;
            var dstRowOffset = plan.DstRowOffset;
            var fetchStart = plan.FetchStart;
            var fetchRows = plan.FetchRows;
            var alignedFetchEnd = fetchStart + fetchRows;
            if (fetchRows > 0)
            {
                using var strip = rgb.Crop(0, fetchStart, Width, fetchRows);
                var ptr = strip.WriteToMemory(out var size);
                try
                {
                    var expectedBytes = checked((ulong)fetchRows * (ulong)_stride);
                    if (ptr == IntPtr.Zero || size != expectedBytes)
                    {
                        throw new InvalidOperationException("Decoded tile strip size mismatch.");
                    }

                    var neededNow = Math.Max(0, needSrcEnd - fetchStart);
                    if (neededNow > 0)
                    {
                        var dstOffset = checked(dstRowOffset * _stride);
                        var copyBytes = checked(neededNow * _stride);
                        Buffer.MemoryCopy((void*)ptr, (byte*)_tileBuf + dstOffset, _tileBufBytes - dstOffset, copyBytes);
                    }

                    var extraRows = alignedFetchEnd - needSrcEnd;
                    if (extraRows > 0 && !isLastTile)
                    {
                        SaveTail((byte*)ptr + neededNow * _stride, needSrcEnd, extraRows);
                    }
                    else
                    {
                        _tailRows = 0;
                    }
                }
                finally
                {
                    if (ptr != IntPtr.Zero)
                    {
                        global::NetVips.NetVips.Free(ptr);
                    }
                }

                _srcDecodedTo = alignedFetchEnd;
            }

            _prevTop = top;
            _prevBottom = bottom;
            if (isLastTile)
            {
                ReleaseSource();
            }
        }

        private int ConsumeTail(int needSrcStart, int needSrcEnd, int dstRowOffset)
        {
            if (_tailRows <= 0 || needSrcStart >= needSrcEnd)
            {
                return 0;
            }

            var tailEnd = _tailSrcTop + _tailRows;
            if (needSrcStart < _tailSrcTop || needSrcStart >= tailEnd)
            {
                _tailRows = 0;
                return 0;
            }

            var available = Math.Min(needSrcEnd, tailEnd) - needSrcStart;
            if (available <= 0)
            {
                return 0;
            }

            var srcOff = checked((needSrcStart - _tailSrcTop) * _stride);
            var dstOff = checked(dstRowOffset * _stride);
            var bytes = checked(available * _stride);
            Buffer.MemoryCopy((byte*)_tailBuf + srcOff, (byte*)_tileBuf + dstOff, _tileBufBytes - dstOff, bytes);

            var consumedTo = needSrcStart + available;
            var remaining = tailEnd - consumedTo;
            if (remaining > 0)
            {
                Buffer.MemoryCopy((byte*)_tailBuf + (consumedTo - _tailSrcTop) * _stride, (byte*)_tailBuf, _tailBufBytes, checked(remaining * _stride));
                _tailSrcTop = consumedTo;
                _tailRows = remaining;
            }
            else
            {
                _tailRows = 0;
            }

            return available;
        }

        private void SaveTail(byte* src, int srcTop, int rows)
        {
            if (_tailBuf == IntPtr.Zero)
            {
                _tailBuf = (IntPtr)NativeMemory.Alloc((nuint)_tailBufBytes);
            }

            Buffer.MemoryCopy(src, (byte*)_tailBuf, _tailBufBytes, checked(rows * _stride));
            _tailSrcTop = srcTop;
            _tailRows = rows;
        }

        private static int AlignUp(int value, int limit) =>
            Math.Min(limit, ((value + StripAlign - 1) / StripAlign) * StripAlign);

        public ReadOnlySpan<byte> CurrentTileSpan(int tileHeight)
        {
            if (_firstTile is not null)
            {
                return _firstTile.Span;
            }

            return new ReadOnlySpan<byte>((void*)_tileBuf, checked((int)(tileHeight * _stride)));
        }

        public void FinishTile(int tileIndex, int nextTop)
        {
            if (tileIndex == 0 && _firstTile is not null)
            {
                try
                {
                    _tileBuf = (IntPtr)NativeMemory.Alloc((nuint)_tileBufBytes);
                    var keepRows = Math.Max(0, _prevBottom - nextTop);
                    if (keepRows > 0)
                    {
                        var srcOffset = checked((nextTop - _prevTop) * _stride);
                        var keepBytes = checked(keepRows * _stride);
                        Buffer.MemoryCopy((byte*)_firstTile.Pointer + srcOffset, (byte*)_tileBuf, _tileBufBytes, keepBytes);
                    }

                    // Overlap rows now sit at offset 0 of _tileBuf for tile 1.
                    _prevTop = nextTop;
                }
                finally
                {
                    _firstTile.Dispose();
                    _firstTile = null;
                }
            }
        }

        public void ReleaseSource()
        {
            _rgb?.Dispose();
            _rgb = null;
        }

        public void Dispose()
        {
            _firstTile?.Dispose();
            _firstTile = null;
            ReleaseSource();
            var ptr = Interlocked.Exchange(ref _tileBuf, IntPtr.Zero);
            if (ptr != IntPtr.Zero)
            {
                NativeMemory.Free((void*)ptr);
            }

            var tail = Interlocked.Exchange(ref _tailBuf, IntPtr.Zero);
            if (tail != IntPtr.Zero)
            {
                NativeMemory.Free((void*)tail);
            }
        }
    }

    private sealed unsafe class NativeBuffer<T> : IDisposable where T : unmanaged
    {
        private IntPtr _ptr;
        private int _capacity;

        public IntPtr Pointer => Volatile.Read(ref _ptr);

        public Span<T> Rent(int required)
        {
            if (required <= 0)
            {
                return Span<T>.Empty;
            }

            if (_capacity < required)
            {
                Release();
                var bytes = checked((nuint)required * (nuint)sizeof(T));
                _ptr = (IntPtr)NativeMemory.Alloc(bytes);
                _capacity = required;
            }

            return new Span<T>((void*)_ptr, required);
        }

        public Span<T> AsSpan(int length) => length == 0 ? Span<T>.Empty : new Span<T>((void*)_ptr, length);

        public bool ReleaseIfAllocated()
        {
            if (Volatile.Read(ref _ptr) == IntPtr.Zero)
            {
                return false;
            }

            Release();
            return true;
        }

        public void TrimAbove(int maxCapacity)
        {
            if (_capacity > maxCapacity)
            {
                Release();
            }
        }

        public void Dispose()
        {
            Release();
            GC.SuppressFinalize(this);
        }

        ~NativeBuffer() => Release();

        private void Release()
        {
            var ptr = Interlocked.Exchange(ref _ptr, IntPtr.Zero);
            _capacity = 0;
            if (ptr != IntPtr.Zero)
            {
                NativeMemory.Free((void*)ptr);
            }
        }
    }

    /// <summary>
    /// Reusable per-tile and per-batch scratch buffers owned behind <see cref="_gate"/>.
    /// Large pixel/tensor buffers live in unmanaged memory to avoid LOH churn. The detection input is
    /// freed after any tile with boxes and after every page; the others are trimmed to a cap after every
    /// page and released on end-of-chapter shrink or idle unload.
    /// </summary>
    private sealed class Scratch : IDisposable
    {
        private const int MaxRetainedCropBytes = 1 * 1024 * 1024;
        private const int MaxRetainedRecFloats = 1 * 1024 * 1024;
        private const int MaxRetainedComponentCapacity = 65_536;
        private const int MaxRetainedBoxArrays = 1024;

        public ResampleScratch Resample { get; } = new();
        public List<string> Lines { get; } = new(32);

        /// <summary>Set for a read that wants to know where each line is.</summary>
        public List<TextLine>? Placed { get; set; }
        public int TileTop { get; set; }
        public List<(int Top, int Bottom)> Tiles { get; } = new(8);
        public List<Box> Boxes { get; } = new(64);
        public List<(int Start, int Length, int Width)> PlannedBatches { get; } = new(16);
        public List<int> Pixels { get; } = new(1024);
        public Stack<int> Stack { get; } = new(1024);
        public StringBuilder TextBuilder { get; } = new(128);
        public long[] DetShape { get; } = [1, 3, 0, 0];
        public long[] RecShape { get; } = [0, 3, LineHeight, 0];
        public OrtValue[] SingleInput { get; } = new OrtValue[1];

        private readonly NativeBuffer<float> _detInput = new();
        private readonly NativeBuffer<ulong> _maskBits = new();
        private readonly NativeBuffer<byte> _cropBuffer = new();
        private readonly NativeBuffer<float> _recInput = new();
        private int[] _order = [];
        private double[] _aspects = [];
        private int[] _recWidths = [];
        private bool[] _recognized = [];
        private (string Text, double Score)[] _results = [];
        private readonly IComparer<int> _aspectComparer;

        public Scratch()
        {
            _aspectComparer = Comparer<int>.Create((a, b) =>
            {
                var cmp = _aspects[a].CompareTo(_aspects[b]);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }

        public void SortOrderByAspect(int count) => Array.Sort(_order, 0, count, _aspectComparer);

        public Span<float> RentDetInput(int required, out IntPtr pointer)
        {
            var span = _detInput.Rent(required);
            pointer = _detInput.Pointer;
            return span;
        }

        public bool ReleaseDetInput() => _detInput.ReleaseIfAllocated();

        public Span<ulong> RentMaskBits(int words) => _maskBits.Rent(words);

        public Span<byte> RentCropBuffer(int required) => _cropBuffer.Rent(required);

        public ReadOnlySpan<byte> CropSpan(int length) => _cropBuffer.AsSpan(length);

        public Span<float> RentRecInput(int required, out IntPtr pointer)
        {
            var span = _recInput.Rent(required);
            pointer = _recInput.Pointer;
            return span;
        }

        public int[] RentOrder(int count)
        {
            if (_order.Length < count)
            {
                _order = new int[count];
            }

            return _order;
        }

        public double[] RentAspects(int count)
        {
            if (_aspects.Length < count)
            {
                _aspects = new double[count];
            }

            return _aspects;
        }

        public int[] RentRecWidths(int count)
        {
            if (_recWidths.Length < count)
            {
                _recWidths = new int[count];
            }

            return _recWidths;
        }

        public bool[] RentRecognized(int count)
        {
            if (_recognized.Length < count)
            {
                _recognized = new bool[count];
            }

            return _recognized;
        }

        public (string Text, double Score)[] RentResults(int count)
        {
            if (_results.Length < count)
            {
                _results = new (string, double)[count];
            }

            return _results;
        }

        public void TrimOversized()
        {
            Resample.TrimOversized();
            Lines.Clear();
            Tiles.Clear();
            Boxes.Clear();
            PlannedBatches.Clear();
            Pixels.Clear();
            Stack.Clear();
            TextBuilder.Clear();
            Array.Clear(_results);
            _detInput.ReleaseIfAllocated();
            _cropBuffer.TrimAbove(MaxRetainedCropBytes);
            _recInput.TrimAbove(MaxRetainedRecFloats);
            if (_order.Length > MaxRetainedBoxArrays) _order = [];
            if (_aspects.Length > MaxRetainedBoxArrays) _aspects = [];
            if (_recWidths.Length > MaxRetainedBoxArrays) _recWidths = [];
            if (_recognized.Length > MaxRetainedBoxArrays) _recognized = [];
            if (_results.Length > MaxRetainedBoxArrays) _results = [];
            if (Pixels.Capacity > MaxRetainedComponentCapacity) Pixels.TrimExcess();
            if (Stack.Capacity > MaxRetainedComponentCapacity) Stack.TrimExcess();
            if (TextBuilder.Capacity > 4096) TextBuilder.Capacity = 128;
        }

        public bool ReleaseIdleBuffers()
        {
            var released = _detInput.ReleaseIfAllocated();
            released |= _recInput.ReleaseIfAllocated();
            released |= _maskBits.ReleaseIfAllocated();
            released |= _cropBuffer.ReleaseIfAllocated();
            TrimOversized();
            return released;
        }

        public void Dispose()
        {
            _detInput.Dispose();
            _maskBits.Dispose();
            _cropBuffer.Dispose();
            _recInput.Dispose();
        }
    }

    private sealed class Models(
        InferenceSession detection,
        string detectionInput,
        InferenceSession recognition,
        string recognitionInput,
        string[] characters,
        RunOptions normalRunOptions,
        RunOptions shrinkRunOptions,
        OrtCpuArena? arenaLease,
        Action<Models> flushArena,
        ILogger logger)
        : IDisposable
    {
        private int _disposed;

        public InferenceSession Detection { get; } = detection;
        public string[] DetectionInputNames { get; } = [detectionInput];
        public string[] DetectionOutputNames { get; } = [.. detection.OutputNames];
        public InferenceSession Recognition { get; } = recognition;
        public string[] RecognitionInputNames { get; } = [recognitionInput];
        public string[] RecognitionOutputNames { get; } = [.. recognition.OutputNames];
        public string[] Characters { get; } = characters;
        public RunOptions NormalRunOptions { get; } = normalRunOptions;
        public RunOptions ShrinkRunOptions { get; } = shrinkRunOptions;
        public bool UsesEnvArena => arenaLease is not null;
        public int ArenaMaxHeight { get; set; }
        public int ArenaMaxWidth { get; set; }
        public bool HasArenaAllocations { get; set; }
        public bool NeedsShrink { get; set; }
        public long[]? FlushOutputShape { get; set; } = ResolveFlushOutputShape(recognition, recognition.OutputNames);

        private static long[]? ResolveFlushOutputShape(InferenceSession recognition, IReadOnlyList<string> outputNames)
        {
            if (outputNames.Count != 1 || !recognition.OutputMetadata.TryGetValue(outputNames[0], out var meta))
            {
                return null;
            }

            var dims = meta.Dimensions;
            if (dims.Length == 3 && dims[2] > 0)
            {
                var steps = dims[1] > 0 ? dims[1] : ArenaFlushWidth / 8;
                return [1, steps, dims[2]];
            }

            return null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (UsesEnvArena && (HasArenaAllocations || NeedsShrink))
                {
                    try
                    {
                        flushArena(this);
                    }
                    catch (Exception ex) when (ex is OnnxRuntimeException or ObjectDisposedException)
                    {
                        logger.LogDebug(ex, "Could not flush the OCR CPU arena before unloading models");
                    }
                }
            }
            finally
            {
                Detection.Dispose();
                Recognition.Dispose();
                NormalRunOptions.Dispose();
                ShrinkRunOptions.Dispose();
                arenaLease?.Dispose();
            }
        }
    }
}
