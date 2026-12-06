using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Maki.Core.Reading;
using Maki.Core.Storage;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace Maki.Core.Import;

/// <summary>
/// Extracts large compressed 7z and RAR archives through a short-lived native 7-Zip process
/// (<c>7zzs</c> on Linux, <c>7z.exe</c> on Windows) so large LZMA and RAR5 dictionaries live in the
/// child process and return to the OS the instant it exits, rather than sitting on Maki's managed LOH.
/// Small archives, stored (uncompressed) RARs, plain zip slices, tars, and any archive carrying
/// filesystem-hostile names fall back to managed SharpCompress.
/// </summary>
public static class SevenZipExtractor
{
    public const string FolderName = "7zip";
    public const string DisableVariable = "MAKI_NATIVE_REPACK";
    public const string PathOverrideVariable = "MAKI_7ZIP_PATH";
    internal const string WorkspacePrefix = ".maki-repack-";

    /// <summary>
    /// Minimum 7-Zip version accepted. Older system/p7zip builds lack <c>-spd</c> or carry known
    /// extraction CVEs (GHSL-2026-115..122).
    /// </summary>
    internal static readonly (int Major, int Minor) MinSupportedVersion = (26, 6);

    /// <summary>
    /// Archives smaller than this stay on managed SharpCompress to avoid child-process spawn and
    /// disk-staging overhead. At 8 MiB+, native LZMA/RAR decoding is 2.5 to 3.8x faster than managed
    /// SharpCompress and avoids allocating 64 to 256 MB dictionaries on the managed LOH.
    /// </summary>
    internal const long DefaultMinArchiveBytes = 8L * 1024 * 1024;

    /// <summary>
    /// One native 7-Zip process at a time keeps peak dictionary memory to a single window and bounds
    /// listing concurrency. Native LZMA/RAR decoding is 3-4x faster than managed SharpCompress, so one
    /// native lane still beats two managed lanes on multi-archive batches while halving peak memory.
    /// </summary>
    internal const int MaxConcurrentNativeExtracts = 1;

    /// <summary>
    /// At most two extracted staging directories may be packing into CBZs at once, allowing the next
    /// native decode to overlap with the current zip write while bounding temporary disk usage.
    /// </summary>
    private const int MaxConcurrentStagingZips = 2;

    private const char Backslash = (char)92;
    private const long TempSpaceHeadroomBytes = 64L * 1024 * 1024;
    private const int MaxWindowsPathLength = 240;
    private const int MaxSegmentUtf8Bytes = 255;
    private const int MaxListEntries = 50_000;
    private const int MaxListOutputBytes = 16 * 1024 * 1024;
    private const int MaxCapturedStderrChars = 64 * 1024;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultListTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxScaledListTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultExtractTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxScaledExtractTimeout = TimeSpan.FromMinutes(60);

    internal static long MinArchiveBytes { get; set; } = DefaultMinArchiveBytes;
    internal static TimeSpan ListTimeout { get; set; } = DefaultListTimeout;
    internal static TimeSpan ExtractTimeout { get; set; } = DefaultExtractTimeout;

    private static readonly SemaphoreSlim NativeExtractGate = new(MaxConcurrentNativeExtracts, MaxConcurrentNativeExtracts);
    private static readonly SemaphoreSlim StagingZipGate = new(MaxConcurrentStagingZips, MaxConcurrentStagingZips);

    private static readonly object ReservationLock = new();
    private static long _reservedStagingBytes;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly Lazy<ToolInfo?> CachedTool = new(DiscoverTool, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Test hook to override tool resolution without mutating process-wide environment variables.</summary>
    internal static Func<ToolInfo?>? ToolOverrideForTests { get; set; }

    /// <summary>Test hook called inside the native extract gate around extraction, for concurrency tests.</summary>
    internal static Action? OnNativeExtractEnteredForTests { get; set; }

    /// <summary>Test hook called right after a child process starts, for in-flight cancellation tests.</summary>
    internal static Action<int>? OnProcessStartedForTests { get; set; }

    public sealed record ToolInfo(
        string ExecutablePath,
        bool Bundled,
        bool SupportsSevenZip,
        bool SupportsRar,
        bool SupportsRar5,
        string? VersionLine,
        int MajorVersion = 0,
        int MinorVersion = 0);

    internal sealed record ArchiveEntry(
        string RawPath,
        string NormalizedPath,
        long Size,
        bool IsDirectory,
        bool IsLinkOrSpecial,
        bool IsEncrypted);

    /// <summary>A nested archive staged by <see cref="TryExtractSingleEntry"/>; disposing it deletes the workspace and frees its disk reservation.</summary>
    internal sealed class ExtractedEntryWorkspace(string workspaceDir, string extractedFilePath, long reservedBytes) : IDisposable
    {
        private long _reservedBytes = reservedBytes;

        public string WorkspaceDir { get; } = workspaceDir;

        public string ExtractedFilePath { get; } = extractedFilePath;

        public void Dispose()
        {
            TryDeleteDirectory(WorkspaceDir);
            ReleaseReservation(Interlocked.Exchange(ref _reservedBytes, 0));
        }
    }

    public static ToolInfo? Current =>
        ToolOverrideForTests is { } over ? over() : CachedTool.Value;

    public static bool IsDisabled =>
        Environment.GetEnvironmentVariable(DisableVariable) is { } val &&
        (string.Equals(val, "0", StringComparison.Ordinal) ||
         string.Equals(val, "false", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Expected bundled executable path beside the server binary, or null when not present.
    /// </summary>
    public static string? BundledExecutablePath()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, FolderName);
        foreach (var name in BundledCandidateNames())
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static string[] BundledCandidateNames() =>
        OperatingSystem.IsWindows()
            ? ["7z.exe"]
            : ["7zzs", "7zz"];

    /// <summary>
    /// Discovers only the bundled 7-Zip binary or an explicit <see cref="PathOverrideVariable"/>.
    /// System <c>PATH</c> binaries are never executed automatically: unpinned/outdated system builds
    /// (such as p7zip 16.02 or pre-26.06 7-Zip) lack <c>-spd</c> or carry known extraction CVEs.
    /// </summary>
    private static ToolInfo? DiscoverTool()
    {
        if (IsDisabled)
        {
            return null;
        }

        var envOverride = Environment.GetEnvironmentVariable(PathOverrideVariable);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return File.Exists(envOverride) ? ProbeExecutable(envOverride, bundled: false) : null;
        }

        foreach (var name in BundledCandidateNames())
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, FolderName, name);
            if (File.Exists(bundled) && ProbeExecutable(bundled, bundled: true) is { } info)
            {
                return info;
            }

            var flat = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(flat) && ProbeExecutable(flat, bundled: true) is { } flatInfo)
            {
                return flatInfo;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs <c>i</c> against <paramref name="executablePath"/> to verify it is a working 7-Zip CLI
    /// meeting <see cref="MinSupportedVersion"/> and discover which archive formats it supports.
    /// </summary>
    public static ToolInfo? ProbeExecutable(string executablePath, bool bundled = false)
    {
        if (!File.Exists(executablePath))
        {
            return null;
        }

        try
        {
            var result = RunProcessCapture(executablePath, ["i"], ProbeTimeout, CancellationToken.None);
            if (result.ExitCode != 0 || result.OutputTruncated)
            {
                return null;
            }

            return ParseInfoOutput(executablePath, bundled, result.Stdout);
        }
        catch
        {
            return null;
        }
    }

    internal static ToolInfo? ParseInfoOutput(string executablePath, bool bundled, string stdout)
    {
        string? versionLine = null;
        var inFormats = false;
        var has7z = false;
        var hasRar = false;
        var hasRar5 = false;

        using var reader = new StringReader(stdout);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (versionLine is null && trimmed.Contains("7-Zip", StringComparison.OrdinalIgnoreCase))
            {
                versionLine = trimmed;
            }

            if (trimmed.Equals("Formats:", StringComparison.Ordinal))
            {
                inFormats = true;
                continue;
            }

            if (inFormats)
            {
                if (trimmed.Equals("Codecs:", StringComparison.Ordinal) ||
                    trimmed.Equals("Hashers:", StringComparison.Ordinal))
                {
                    break;
                }

                foreach (var token in trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.Equals("7z", StringComparison.Ordinal))
                    {
                        has7z = true;
                    }
                    else if (token.Equals("Rar", StringComparison.Ordinal))
                    {
                        hasRar = true;
                    }
                    else if (token.Equals("Rar5", StringComparison.Ordinal))
                    {
                        hasRar5 = true;
                    }
                }
            }
        }

        if (!has7z && !hasRar && !hasRar5)
        {
            return null;
        }

        if (!TryParseVersion(versionLine, out var major, out var minor) ||
            (major, minor).CompareTo(MinSupportedVersion) < 0)
        {
            return null;
        }

        return new ToolInfo(executablePath, bundled, has7z, hasRar, hasRar5, versionLine, major, minor);
    }

    internal static bool TryParseVersion(string? versionLine, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(versionLine))
        {
            return false;
        }

        // Examples:
        //   "7-Zip 26.06 (x64) : Copyright ..."
        //   "7-Zip (z) 26.06 (x64) : Copyright ..."
        foreach (var token in versionLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var dot = token.IndexOf('.');
            if (dot <= 0 || dot >= token.Length - 1)
            {
                continue;
            }

            if (int.TryParse(token.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
                int.TryParse(token.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out minor))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the active native tool should handle <paramref name="archivePath"/>.
    /// Small archives, plain zips, tars, and stored (uncompressed) RARs stay in-process so they never
    /// pay child-process spawn or staging disk overhead.
    /// </summary>
    internal static bool ShouldUseNative(string archivePath, ArchiveSignature.Format format, out ToolInfo tool, out long fileLength)
    {
        tool = null!;
        fileLength = 0;

        if (format is not (ArchiveSignature.Format.SevenZip or ArchiveSignature.Format.Rar))
        {
            return false;
        }

        if (IsDisabled)
        {
            return false;
        }

        try
        {
            fileLength = new FileInfo(archivePath).Length;
        }
        catch
        {
            return false;
        }

        if (fileLength < MinArchiveBytes)
        {
            return false;
        }

        // Stored (-m0) RAR archives need no decompression dictionary; streaming directly from
        // SharpCompress into the CBZ avoids a staging pass and runs at disk bandwidth.
        if (format == ArchiveSignature.Format.Rar && IsStoredArchive(archivePath))
        {
            return false;
        }

        if (Current is not { } resolved)
        {
            return false;
        }

        var supported = format switch
        {
            ArchiveSignature.Format.SevenZip => resolved.SupportsSevenZip,
            ArchiveSignature.Format.Rar => IsRar5(archivePath) ? resolved.SupportsRar5 : resolved.SupportsRar,
            _ => false
        };

        if (!supported)
        {
            return false;
        }

        tool = resolved;
        return true;
    }

    private static bool IsStoredArchive(string archivePath)
    {
        try
        {
            using var archive = ArchiveFactory.OpenArchive(archivePath);
            if (archive.IsSolid)
            {
                return false;
            }

            var hasFile = false;
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory)
                {
                    continue;
                }

                hasFile = true;
                // SharpCompress reports CompressionType.Rar even for stored (-m0) RAR entries, so
                // check both CompressionType.None and exact CompressedSize == Size on non-solid RARs.
                if (entry.CompressionType != CompressionType.None && entry.CompressedSize != entry.Size)
                {
                    return false;
                }
            }

            return hasFile;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRar5(string path)
    {
        Span<byte> head = stackalloc byte[8];
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < 8)
            {
                return false;
            }

            return head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21 &&
                   head[4] == 0x1A && head[5] == 0x07 && head[6] == 0x01 && head[7] == 0x00;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Attempts to repack image entries from <paramref name="archivePath"/> into a new CBZ at
    /// <paramref name="partialZipPath"/> using native 7-Zip. Returns <c>true</c> if handled (the
    /// zip has been written), or <c>false</c> when the caller should fall back to SharpCompress.
    /// </summary>
    internal static bool TryRepackImages(
        string archivePath,
        string partialZipPath,
        string? slice,
        string targetPath,
        CancellationToken ct)
    {
        var format = ArchiveSignature.Detect(archivePath);
        if (!ShouldUseNative(archivePath, format, out var tool, out var fileLength))
        {
            return false;
        }

        var holdingZipGate = false;
        var reservedBytes = 0L;
        string? workspaceDir = null;

        try
        {
            StagingZipGate.Wait(ct);
            holdingZipGate = true;

            List<ArchiveEntry> selected;
            string[] relativePaths;
            string stagingOutDir;

            // Hold NativeExtractGate across BOTH listing and extraction so listing memory/concurrency
            // is bounded to 1 and there is no gate-wait TOCTOU window between pre-flight and extract.
            NativeExtractGate.Wait(ct);
            try
            {
                // Keep a read handle open across both passes (blocks writers/renames on Windows and
                // pins the inode on Linux) and check length + write timestamp before and after.
                using var sourcePin = OpenSourcePin(archivePath);
                var beforeStamp = ReadFileStamp(archivePath);

                var entries = TryListEntries(tool, archivePath, fileLength, ct);
                if (entries is null || !AreAllArchiveEntriesSafeForNativeExtract(entries))
                {
                    return false;
                }

                selected = entries
                    .Where(e => !e.IsDirectory && e.NormalizedPath.Length > 0 &&
                                CbzReader.IsImage(e.NormalizedPath) && InSlice(e.NormalizedPath, slice))
                    .OrderBy(e => e.NormalizedPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (selected.Any(e => e.IsEncrypted))
                {
                    throw new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is encrypted");
                }

                if (selected.Count == 0)
                {
                    using var emptyZip = ZipFile.Open(partialZipPath, ZipArchiveMode.Create);
                    return true;
                }

                var totalBytes = SumEntrySizes(selected);
                var stagingParent = TryPickAndReserveStagingParent(targetPath, totalBytes, out reservedBytes);
                if (stagingParent is null)
                {
                    return false;
                }

                workspaceDir = CreateOwnerOnlyWorkspace(stagingParent);
                stagingOutDir = Path.Combine(workspaceDir, "out");
                Directory.CreateDirectory(stagingOutDir);
                var listPath = Path.Combine(workspaceDir, "list.lst");

                if (!TryValidateSelectedPaths(selected, stagingOutDir, out relativePaths))
                {
                    return false;
                }

                if (!FileStampMatches(archivePath, beforeStamp))
                {
                    return false;
                }

                WriteListFile(listPath, selected);
                if (!TryRunNativeExtract(tool, archivePath, stagingOutDir, listPath, fileLength, ct))
                {
                    return false;
                }

                if (!FileStampMatches(archivePath, beforeStamp))
                {
                    return false;
                }
            }
            finally
            {
                NativeExtractGate.Release();
            }

            // The 7-Zip child has already exited and returned its dictionary RAM to the OS, so
            // pack the extracted pages into the target CBZ while deleting each temp file as we go.
            var stagingRootWithSep = EnsureTrailingSeparator(Path.GetFullPath(stagingOutDir));
            using (var zip = ZipFile.Open(partialZipPath, ZipArchiveMode.Create))
            {
                for (var i = 0; i < selected.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = selected[i];
                    var extractedPath = ResolveSafeExtractedFile(stagingOutDir, stagingRootWithSep, relativePaths[i]);
                    if (!File.Exists(extractedPath))
                    {
                        // A filename that 7-Zip skipped or mangled (for example unexpected encoding):
                        // discard partial output and let SharpCompress stream the archive instead.
                        zip.Dispose();
                        TryDeleteFile(partialZipPath);
                        return false;
                    }

                    var zipKey = WithoutSlice(entry.NormalizedPath, slice);
                    using (var dest = zip.CreateEntry(zipKey, CompressionLevel.NoCompression).Open())
                    using (var src = new FileStream(
                               extractedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                               bufferSize: 128 * 1024, FileOptions.SequentialScan))
                    {
                        src.CopyTo(dest, 128 * 1024);
                    }

                    TryDeleteFile(extractedPath);
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partialZipPath);
            throw;
        }
        catch (TimeoutException)
        {
            TryDeleteFile(partialZipPath);
            throw;
        }
        catch (InvalidDataException ex) when (ex.Message.EndsWith("is encrypted", StringComparison.Ordinal))
        {
            TryDeleteFile(partialZipPath);
            throw;
        }
        catch (Exception)
        {
            // Any unexpected native staging/extraction failure falls back cleanly to SharpCompress.
            TryDeleteFile(partialZipPath);
            return false;
        }
        finally
        {
            if (workspaceDir is not null)
            {
                TryDeleteDirectory(workspaceDir);
            }

            ReleaseReservation(reservedBytes);
            if (holdingZipGate)
            {
                StagingZipGate.Release();
            }
        }
    }

    /// <summary>
    /// Attempts to extract a single nested archive entry (<see cref="ComicSource.Entry"/>) into an
    /// owner-only workspace using native 7-Zip. Caller owns deleting <see cref="ExtractedEntryWorkspace.WorkspaceDir"/>.
    /// </summary>
    internal static bool TryExtractSingleEntry(
        string archivePath,
        string entryName,
        string targetPath,
        CancellationToken ct,
        [NotNullWhen(true)] out ExtractedEntryWorkspace? workspace)
    {
        workspace = null;
        var format = ArchiveSignature.Detect(archivePath);
        if (!ShouldUseNative(archivePath, format, out var tool, out var fileLength))
        {
            return false;
        }

        var holdingZipGate = false;
        var reservedBytes = 0L;
        string? workspaceDir = null;
        var handoffComplete = false;

        try
        {
            StagingZipGate.Wait(ct);
            holdingZipGate = true;

            NativeExtractGate.Wait(ct);
            try
            {
                using var sourcePin = OpenSourcePin(archivePath);
                var beforeStamp = ReadFileStamp(archivePath);

                var entries = TryListEntries(tool, archivePath, fileLength, ct);
                if (entries is null || !AreAllArchiveEntriesSafeForNativeExtract(entries))
                {
                    return false;
                }

                var normalizedTarget = entryName.Replace(Backslash, '/');
                var match = entries.FirstOrDefault(e => string.Equals(e.RawPath, entryName, StringComparison.Ordinal))
                    ?? entries.FirstOrDefault(e => string.Equals(e.NormalizedPath, normalizedTarget, StringComparison.Ordinal));

                if (match is null)
                {
                    throw new FileNotFoundException($"'{entryName}' is no longer in {Path.GetFileName(archivePath)}");
                }

                if (match.IsDirectory || match.IsLinkOrSpecial)
                {
                    return false;
                }

                if (match.IsEncrypted)
                {
                    throw new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is encrypted");
                }

                var stagingParent = TryPickAndReserveStagingParent(targetPath, Math.Max(0, match.Size), out reservedBytes);
                if (stagingParent is null)
                {
                    return false;
                }

                workspaceDir = CreateOwnerOnlyWorkspace(stagingParent);
                var stagingOutDir = Path.Combine(workspaceDir, "out");
                Directory.CreateDirectory(stagingOutDir);
                var listPath = Path.Combine(workspaceDir, "list.lst");

                if (!TryValidateSelectedPaths([match], stagingOutDir, out var relativePaths))
                {
                    return false;
                }

                if (!FileStampMatches(archivePath, beforeStamp))
                {
                    return false;
                }

                WriteListFile(listPath, [match]);
                if (!TryRunNativeExtract(tool, archivePath, stagingOutDir, listPath, fileLength, ct))
                {
                    return false;
                }

                if (!FileStampMatches(archivePath, beforeStamp))
                {
                    return false;
                }

                var stagingRootWithSep = EnsureTrailingSeparator(Path.GetFullPath(stagingOutDir));
                var extracted = ResolveSafeExtractedFile(stagingOutDir, stagingRootWithSep, relativePaths[0]);
                if (!File.Exists(extracted))
                {
                    return false;
                }

                // Keep the nested file inside the owner-only workspace with a non-comic suffix so a
                // crash never leaves a stray .cb7/.cbr visible to scanners or other local users.
                var scratch = Path.Combine(workspaceDir, "nested.tmp");
                File.Move(extracted, scratch);
                TryDeleteFile(listPath);
                TryDeleteDirectory(stagingOutDir);

                workspace = new ExtractedEntryWorkspace(workspaceDir, scratch, reservedBytes);
                handoffComplete = true;
                return true;
            }
            finally
            {
                NativeExtractGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            throw;
        }
        catch (InvalidDataException ex) when (ex.Message.EndsWith("is encrypted", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (!handoffComplete)
            {
                if (workspaceDir is not null)
                {
                    TryDeleteDirectory(workspaceDir);
                }

                ReleaseReservation(reservedBytes);
            }
            if (holdingZipGate)
            {
                StagingZipGate.Release();
            }
        }
    }

    /// <summary>
    /// Removes orphaned <c>.maki-repack-*</c> staging directories older than <paramref name="maxAge"/>
    /// left behind after a hard kill. Safe to call on temp and library <c>.maki/tmp</c> folders.
    /// </summary>
    public static void SweepStaleWorkspaces(string directory, TimeSpan maxAge, CancellationToken ct = default)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var cutoff = DateTime.UtcNow - maxAge;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(directory, WorkspacePrefix + "*"))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    var info = new DirectoryInfo(dir);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                    {
                        continue;
                    }

                    if (info.LastWriteTimeUtc < cutoff)
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Runs a real extraction round-trip on a tiny in-memory RAR5 archive to prove the bundled 7-Zip
    /// binary can actually unpack bytes, not only answer <c>i</c>.
    /// </summary>
    public static bool VerifySelfTestExtraction(string executablePath, out string? error)
    {
        error = null;
        string? workspace = null;
        try
        {
            workspace = CreateOwnerOnlyWorkspace(Path.GetTempPath());
            var archivePath = Path.Combine(workspace, "probe.cbr");
            var outDir = Path.Combine(workspace, "out");
            Directory.CreateDirectory(outDir);

            // Minimal valid RAR5 archive containing a single stored file "p.jpg" with bytes "OK".
            File.WriteAllBytes(archivePath, SelfTestRar5Bytes);

            var result = RunProcessCapture(
                executablePath,
                ["x", "-y", "-bd", "-bb0", "-p", "-spd", "-snl-", "-snh-", "-sns-", "-mmt=1", "-o" + outDir, "--", archivePath],
                ProbeTimeout,
                CancellationToken.None);

            if (result.ExitCode != 0)
            {
                error = $"extract exited with {result.ExitCode}";
                return false;
            }

            var extracted = Path.Combine(outDir, "p.jpg");
            if (!File.Exists(extracted) || !File.ReadAllBytes(extracted).SequenceEqual("OK"u8.ToArray()))
            {
                error = "extracted bytes did not match probe payload";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (workspace is not null)
            {
                TryDeleteDirectory(workspace);
            }
        }
    }

    // Minimal spec-compliant RAR5 archive with one stored entry "p.jpg" ("OK").
    private static readonly byte[] SelfTestRar5Bytes = BuildSelfTestRar5();

    private static byte[] BuildSelfTestRar5()
    {
        using var ms = new MemoryStream();
        ms.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
        WriteRar5Header(ms, [1, 0, 0]); // Main archive header
        // File header: type=2, flags=2(data), dataSize=2, fileFlags=4(crc), unpSize=2, attr=0x20, crc32("OK"), comp=0, os=0, nameLen=5, "p.jpg"
        byte[] payload = [(byte)'O', (byte)'K'];
        var crc = ComputeCrc32(payload);
        WriteRar5Header(ms,
        [
            2, 2, 2, 4, 2, 0x20,
            (byte)(crc & 0xFF), (byte)((crc >> 8) & 0xFF), (byte)((crc >> 16) & 0xFF), (byte)((crc >> 24) & 0xFF),
            0, 0, 5, (byte)'p', (byte)'.', (byte)'j', (byte)'p', (byte)'g'
        ]);
        ms.Write(payload);
        WriteRar5Header(ms, [5, 0, 0]); // End of archive header
        return ms.ToArray();

        static void WriteRar5Header(Stream target, byte[] body)
        {
            var sizeAndBody = new byte[1 + body.Length];
            sizeAndBody[0] = (byte)body.Length;
            body.CopyTo(sizeAndBody, 1);
            var hCrc = ComputeCrc32(sizeAndBody);
            target.Write([(byte)(hCrc & 0xFF), (byte)((hCrc >> 8) & 0xFF), (byte)((hCrc >> 16) & 0xFF), (byte)((hCrc >> 24) & 0xFF)]);
            target.Write(sizeAndBody);
        }

        static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                c ^= b;
                for (var i = 0; i < 8; i++)
                {
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
                }
            }

            return ~c;
        }
    }

    private static bool TryRunNativeExtract(
        ToolInfo tool, string archivePath, string stagingDir, string listPath, long archiveBytes, CancellationToken ct)
    {
        OnNativeExtractEnteredForTests?.Invoke();

        var timeout = ComputeExtractTimeout(archiveBytes);
        var args = new[]
        {
            "x",
            "-y",
            "-bd",
            "-bb0",
            "-p",
            "-spd",
            "-snl-",
            "-snh-",
            "-sns-",
            "-mmt=1",
            "-scsUTF-8",
            "-sccUTF-8",
            "-o" + stagingDir,
            "-i@" + listPath,
            "--",
            archivePath
        };

        var result = RunProcessCapture(tool.ExecutablePath, args, timeout, ct);
        if (result.ExitCode == 0 && !result.OutputTruncated)
        {
            return true;
        }

        if (IndicatesEncryptionError(result.Stderr, result.Stdout, archivePath))
        {
            throw new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is encrypted");
        }

        return false;
    }

    private static TimeSpan ComputeExtractTimeout(long archiveBytes) =>
        ScaleTimeout(ExtractTimeout, DefaultExtractTimeout, MaxScaledExtractTimeout, archiveBytes);

    private static TimeSpan ComputeListTimeout(long archiveBytes) =>
        ScaleTimeout(ListTimeout, DefaultListTimeout, MaxScaledListTimeout, archiveBytes);

    private static TimeSpan ScaleTimeout(TimeSpan configured, TimeSpan defaultTimeout, TimeSpan max, long archiveBytes)
    {
        if (configured < defaultTimeout)
        {
            // Respect shortened test timeouts verbatim.
            return configured;
        }

        // Allow at least ~1 MB/s for very large archives on slow NAS storage.
        var scaledSeconds = archiveBytes / (1024.0 * 1024.0);
        var scaled = TimeSpan.FromSeconds(Math.Max(configured.TotalSeconds, scaledSeconds));
        return scaled > max ? max : scaled;
    }

    /// <summary>
    /// Lists the archive, or returns null when native extraction should not be used, a listing that
    /// times out included: SharpCompress may still read an archive 7-Zip lists slowly.
    /// </summary>
    private static List<ArchiveEntry>? TryListEntries(ToolInfo tool, string archivePath, long archiveBytes, CancellationToken ct)
    {
        var args = new[]
        {
            "l",
            "-slt",
            "-ba",
            "-sccUTF-8",
            "-p",
            "--",
            archivePath
        };

        var entries = new List<ArchiveEntry>();
        var parser = new SltStreamParser(entries, MaxListEntries);
        int exitCode;
        string stderr;
        bool outputTruncated;
        try
        {
            (exitCode, stderr, outputTruncated) = RunProcessStreamStdout(
                tool.ExecutablePath, args, ComputeListTimeout(archiveBytes), ct, parser.FeedLine, MaxListOutputBytes);
        }
        catch (TimeoutException)
        {
            return null;
        }

        if (outputTruncated || parser.LimitExceeded)
        {
            return null;
        }

        if (exitCode != 0)
        {
            if (IndicatesEncryptionError(stderr, string.Empty, archivePath))
            {
                throw new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is encrypted");
            }

            return null;
        }

        parser.Complete();
        return entries;
    }

    internal static bool IndicatesEncryptionError(string stderr, string stdout, string archivePath)
    {
        var fileName = Path.GetFileName(archivePath);
        foreach (var text in new[] { stderr, stdout })
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                // Strip the archive path/filename before matching so a file named
                // "bad encrypted.7z" or "wrong password.7z" never triggers a false positive.
                var scrubbed = line;
                if (!string.IsNullOrEmpty(archivePath))
                {
                    scrubbed = scrubbed.Replace(archivePath, string.Empty, StringComparison.OrdinalIgnoreCase);
                }

                if (!string.IsNullOrEmpty(fileName))
                {
                    scrubbed = scrubbed.Replace(fileName, string.Empty, StringComparison.OrdinalIgnoreCase);
                }

                if (scrubbed.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) ||
                    scrubbed.Contains("Cannot open encrypted archive", StringComparison.OrdinalIgnoreCase) ||
                    scrubbed.Contains("Data Error in encrypted file", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static List<ArchiveEntry> ParseSltOutput(string output)
    {
        var entries = new List<ArchiveEntry>();
        var parser = new SltStreamParser(entries, int.MaxValue);
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            parser.FeedLine(line);
        }

        parser.Complete();
        return entries;
    }

    private sealed class SltStreamParser(List<ArchiveEntry> target, int maxEntries)
    {
        private string? _rawPath;
        private long _size;
        private bool _isDir;
        private bool _isLinkOrSpecial;
        private bool _isEncrypted;

        public bool LimitExceeded { get; private set; }

        public bool FeedLine(string line)
        {
            if (LimitExceeded)
            {
                return false;
            }

            if (line.Length == 0)
            {
                Flush();
                return !LimitExceeded;
            }

            var eq = line.IndexOf(" = ", StringComparison.Ordinal);
            if (eq <= 0)
            {
                return true;
            }

            var key = line.AsSpan(0, eq);
            var value = line.AsSpan(eq + 3);

            if (key.SequenceEqual("Path"))
            {
                if (_rawPath is not null)
                {
                    Flush();
                    if (LimitExceeded)
                    {
                        return false;
                    }
                }

                _rawPath = value.ToString();
            }
            else if (key.SequenceEqual("Size"))
            {
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _size);
            }
            else if (key.SequenceEqual("Folder"))
            {
                if (value.SequenceEqual("+"))
                {
                    _isDir = true;
                }
            }
            else if (key.SequenceEqual("Attributes"))
            {
                var (attrDir, attrLinkOrSpecial) = ParseAttributes(value);
                _isDir |= attrDir;
                _isLinkOrSpecial |= attrLinkOrSpecial;
            }
            else if (key.SequenceEqual("Symbolic Link") || key.SequenceEqual("Hard Link"))
            {
                if (!value.IsWhiteSpace())
                {
                    _isLinkOrSpecial = true;
                }
            }
            else if (key.SequenceEqual("Encrypted"))
            {
                if (value.SequenceEqual("+"))
                {
                    _isEncrypted = true;
                }
            }

            return true;
        }

        public void Complete() => Flush();

        private void Flush()
        {
            if (_rawPath is null)
            {
                return;
            }

            if (target.Count >= maxEntries)
            {
                LimitExceeded = true;
                return;
            }

            target.Add(new ArchiveEntry(
                _rawPath,
                _rawPath.Replace(Backslash, '/'),
                _size,
                _isDir,
                _isLinkOrSpecial,
                _isEncrypted));

            _rawPath = null;
            _size = 0;
            _isDir = false;
            _isLinkOrSpecial = false;
            _isEncrypted = false;
        }
    }

    internal static (bool IsDirectory, bool IsLinkOrSpecial) ParseAttributes(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.IsEmpty)
        {
            return (false, false);
        }

        var isDir = false;
        var isLinkOrSpecial = false;

        var space = value.IndexOf(' ');
        ReadOnlySpan<char> dosPart;
        ReadOnlySpan<char> unixPart;

        if (space >= 0)
        {
            dosPart = value[..space];
            unixPart = value[(space + 1)..].TrimStart();
        }
        else if (LooksLikeUnixMode(value))
        {
            dosPart = [];
            unixPart = value;
        }
        else
        {
            dosPart = value;
            unixPart = [];
        }

        if (!dosPart.IsEmpty)
        {
            if (dosPart.IndexOf('D') >= 0)
            {
                isDir = true;
            }

            if (dosPart.IndexOf('L') >= 0)
            {
                isLinkOrSpecial = true;
            }
        }

        if (!unixPart.IsEmpty)
        {
            var modeType = unixPart[0];
            if (modeType == 'd')
            {
                isDir = true;
            }
            else if (modeType != '-')
            {
                isLinkOrSpecial = true;
            }
        }

        return (isDir, isLinkOrSpecial);
    }

    private static bool LooksLikeUnixMode(ReadOnlySpan<char> s)
    {
        if (s.Length < 10)
        {
            return false;
        }

        if (s[0] is not ('-' or 'd' or 'l' or 'p' or 'b' or 'c' or 's'))
        {
            return false;
        }

        for (var i = 1; i < 10; i++)
        {
            if (s[i] is not ('r' or 'w' or 'x' or 's' or 'S' or 't' or 'T' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Rejects native filesystem extraction if ANY entry in the archive (even a directory or
    /// non-image file) is a symlink/hardlink/special file or uses path traversal. Those archives
    /// fall back to SharpCompress, which streams bytes in memory and never creates files on disk.
    /// </summary>
    internal static bool AreAllArchiveEntriesSafeForNativeExtract(IReadOnlyList<ArchiveEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsLinkOrSpecial)
            {
                return false;
            }

            if (entry.NormalizedPath.Length == 0)
            {
                continue;
            }

            if (!IsRelativePathSafe(entry.NormalizedPath))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsRelativePathSafe(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        if (normalizedPath.IndexOf('\0') >= 0)
        {
            return false;
        }

        if (normalizedPath[0] == '/' || normalizedPath[0] == Backslash)
        {
            return false;
        }

        if (normalizedPath.Length >= 2 && normalizedPath[1] == ':')
        {
            return false;
        }

        var segments = normalizedPath.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates that every selected entry can round-trip through 7-Zip's listfile parser and the
    /// host filesystem under <paramref name="stagingDir"/> without trimming, mangling, or collisions.
    /// </summary>
    internal static bool TryValidateSelectedPaths(
        IReadOnlyList<ArchiveEntry> selected,
        string stagingDir,
        out string[] relativeOsPaths,
        bool? isWindowsOverride = null,
        bool? isCaseInsensitiveOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var caseInsensitive = isCaseInsensitiveOverride ?? (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());

        relativeOsPaths = new string[selected.Count];
        var seen = new HashSet<string>(caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var stagingFull = EnsureTrailingSeparator(Path.GetFullPath(stagingDir));

        for (var i = 0; i < selected.Count; i++)
        {
            var entry = selected[i];
            var raw = entry.RawPath;
            var normalized = entry.NormalizedPath;

            if (!IsRelativePathSafe(normalized))
            {
                return false;
            }

            // 7-Zip's listfile parser trims leading/trailing whitespace and interprets double quotes.
            if (char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1]) || raw.Contains('"'))
            {
                return false;
            }

            // Control characters (including \r, \n, DEL) and Unicode replacement chars cannot safely
            // round-trip through 7-Zip's technical listing and line-delimited listfile.
            foreach (var ch in raw)
            {
                if (ch < 0x20 || ch == 0x7F || ch == '\uFFFD')
                {
                    return false;
                }
            }

            var segments = normalized.Split('/');
            foreach (var segment in segments)
            {
                if (Encoding.UTF8.GetByteCount(segment) > MaxSegmentUtf8Bytes)
                {
                    return false;
                }

                if (isWindows && !IsSafeWindowsSegment(segment))
                {
                    return false;
                }
            }

            var relOs = string.Join(Path.DirectorySeparatorChar, segments);
            if (!seen.Add(relOs))
            {
                return false;
            }

            var combined = Path.GetFullPath(Path.Combine(stagingDir, relOs));
            if (isWindows && combined.Length >= MaxWindowsPathLength)
            {
                return false;
            }

            var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!combined.StartsWith(stagingFull, comparison))
            {
                return false;
            }

            relativeOsPaths[i] = relOs;
        }

        return true;
    }

    private static bool IsSafeWindowsSegment(string segment)
    {
        if (segment.Length == 0 || segment[^1] is '.' or ' ')
        {
            return false;
        }

        foreach (var ch in segment)
        {
            if (ch is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\' or '/' || ch < 0x20)
            {
                return false;
            }
        }

        var dot = segment.IndexOf('.');
        var stem = dot >= 0 ? segment[..dot] : segment;
        return !WindowsReservedNames.Contains(stem);
    }

    private static string ResolveSafeExtractedFile(string stagingDir, string stagingRootWithSep, string relativeOsPath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(stagingDir, relativeOsPath));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(stagingRootWithSep, comparison))
        {
            throw new InvalidDataException("Extracted path escaped staging directory");
        }

        var current = stagingDir;
        var parts = relativeOsPath.Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var isLast = i == parts.Length - 1;
            FileSystemInfo info = isLast ? new FileInfo(current) : new DirectoryInfo(current);
            if (info.Exists && ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null))
            {
                throw new InvalidDataException("Refusing to read symlink created during archive extraction");
            }
        }

        return fullPath;
    }

    private static string CreateOwnerOnlyWorkspace(string parentDir)
    {
        var workspace = Path.Combine(parentDir, $"{WorkspacePrefix}{Guid.NewGuid():N}");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(
                workspace,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(workspace);
        }

        return workspace;
    }

    private static void WriteListFile(string listPath, IReadOnlyList<ArchiveEntry> entries)
    {
        using var writer = new StreamWriter(listPath, append: false, Utf8NoBom);
        foreach (var entry in entries)
        {
            writer.WriteLine(entry.RawPath);
        }
    }

    private static long SumEntrySizes(IReadOnlyList<ArchiveEntry> entries)
    {
        long total = 0;
        foreach (var entry in entries)
        {
            if (entry.Size > 0)
            {
                total = total > long.MaxValue - entry.Size ? long.MaxValue : total + entry.Size;
            }
        }

        return total;
    }

    private static string? TryPickAndReserveStagingParent(string targetPath, long requiredBytes, out long reservedBytes)
    {
        reservedBytes = 0;

        var tempNeeded = SaturatingAdd(requiredBytes, TempSpaceHeadroomBytes);
        var tempPath = Path.GetTempPath();

        // Candidate 1: OS temp directory, unless it is RAM-backed tmpfs (which would charge the whole
        // extracted archive against a container's cgroup memory limit).
        if (!IsTmpfsPath(tempPath) && TryReserveOnDirectory(tempPath, tempNeeded, requiredBytes))
        {
            reservedBytes = requiredBytes;
            return tempPath;
        }

        // Candidate 2: library volume (.maki/tmp ancestor if present so HousekeepingJob sweeps crash
        // leftovers, else the target directory), requiring room for both staged pages and final CBZ.
        var targetNeeded = SaturatingAdd(SaturatingAdd(requiredBytes, requiredBytes), TempSpaceHeadroomBytes);
        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(targetDir))
        {
            var makiTmp = FindMakiTmpAncestor(targetDir);
            var fallbackDir = makiTmp ?? targetDir;
            if (Directory.Exists(fallbackDir) && !IsTmpfsPath(fallbackDir) &&
                TryReserveOnDirectory(fallbackDir, targetNeeded, requiredBytes))
            {
                reservedBytes = requiredBytes;
                return fallbackDir;
            }
        }

        return null;
    }

    private static string? FindMakiTmpAncestor(string dir)
    {
        try
        {
            var current = new DirectoryInfo(dir);
            while (current is not null)
            {
                var candidate = Path.Combine(current.FullName, ".maki", "tmp");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                current = current.Parent;
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool TryReserveOnDirectory(string directory, long neededBytes, long reserveBytes)
    {
        lock (ReservationLock)
        {
            var available = DiskSpace.AvailableFor(directory);
            if (available is { } free)
            {
                var effectiveNeeded = SaturatingAdd(neededBytes, _reservedStagingBytes);
                if (free < effectiveNeeded)
                {
                    return false;
                }
            }

            _reservedStagingBytes = SaturatingAdd(_reservedStagingBytes, reserveBytes);
            return true;
        }
    }

    internal static long ReservedStagingBytes
    {
        get
        {
            lock (ReservationLock)
            {
                return _reservedStagingBytes;
            }
        }
    }

    private static void ReleaseReservation(long reservedBytes)
    {
        if (reservedBytes <= 0)
        {
            return;
        }

        lock (ReservationLock)
        {
            _reservedStagingBytes = Math.Max(0, _reservedStagingBytes - reservedBytes);
        }
    }

    private static long SaturatingAdd(long a, long b) =>
        a > long.MaxValue - b ? long.MaxValue : a + b;

    private static bool IsTmpfsPath(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string? bestMount = null;
            string? bestFs = null;

            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var parts = line.Split(' ');
                if (parts.Length < 3)
                {
                    continue;
                }

                var mountPoint = parts[1].Replace(@"\040", " ", StringComparison.Ordinal);
                var fsType = parts[2];

                var matches = mountPoint == "/"
                    || string.Equals(full, mountPoint, StringComparison.Ordinal)
                    || full.StartsWith(mountPoint + "/", StringComparison.Ordinal);

                if (matches && (bestMount is null || mountPoint.Length > bestMount.Length))
                {
                    bestMount = mountPoint;
                    bestFs = fsType;
                }
            }

            return string.Equals(bestFs, "tmpfs", StringComparison.Ordinal) ||
                   string.Equals(bestFs, "ramfs", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static FileStream? OpenSourcePin(string archivePath)
    {
        try
        {
            return new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch
        {
            return null;
        }
    }

    private static (long Length, DateTime LastWriteUtc) ReadFileStamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    private static bool FileStampMatches(string path, (long Length, DateTime LastWriteUtc) expected)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == expected.Length && info.LastWriteTimeUtc == expected.LastWriteUtc;
        }
        catch
        {
            return false;
        }
    }

    private sealed record ProcessResult(int ExitCode, string Stdout, string Stderr, bool OutputTruncated);

    private static ProcessResult RunProcessCapture(
        string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var process = StartChildProcess(executablePath, arguments);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxListOutputBytes);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedStderrChars);

        WaitForChildOrThrow(process, arguments[0], timeout, ct, stdoutTask, stderrTask);

        if (!Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(10)))
        {
            return new ProcessResult(process.ExitCode, string.Empty, string.Empty, OutputTruncated: true);
        }

        var (stdout, outTruncated) = stdoutTask.Result;
        var (stderr, _) = stderrTask.Result;
        return new ProcessResult(process.ExitCode, stdout, stderr, outTruncated);
    }

    private static (int ExitCode, string Stderr, bool OutputTruncated) RunProcessStreamStdout(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        Func<string, bool> onLine,
        int maxStdoutBytes)
    {
        ct.ThrowIfCancellationRequested();

        using var process = StartChildProcess(executablePath, arguments);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedStderrChars);
        var stdoutTask = Task.Run(() =>
        {
            var bytesRead = 0L;
            string? line;
            while ((line = process.StandardOutput.ReadLine()) is not null)
            {
                bytesRead += line.Length + 1;
                if (bytesRead > maxStdoutBytes)
                {
                    TryKillTree(process);
                    return true; // truncated
                }

                if (!onLine(line))
                {
                    TryKillTree(process);
                    return true; // aborted by parser limit
                }
            }

            return false;
        });

        WaitForChildOrThrow(process, arguments[0], timeout, ct, stdoutTask, stderrTask);

        if (!Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(10)))
        {
            return (process.ExitCode, string.Empty, true);
        }

        var truncated = stdoutTask.Result;
        var (stderr, _) = stderrTask.Result;
        return (process.ExitCode, stderr, truncated);
    }

    private static Process StartChildProcess(string executablePath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {executablePath}");

        if (OperatingSystem.IsWindows())
        {
            WindowsChildJob.Assign(process);
        }

        // Close stdin immediately so 7-Zip can never block waiting for interactive prompts.
        process.StandardInput.Close();
        OnProcessStartedForTests?.Invoke(process.Id);
        return process;
    }

    private static void WaitForChildOrThrow(
        Process process, string command, TimeSpan timeout, CancellationToken ct, Task stdoutTask, Task stderrTask)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            process.WaitForExitAsync(linkedCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            DrainQuietly(stdoutTask, stderrTask);

            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            throw new TimeoutException(
                $"7-Zip timed out after {timeout.TotalSeconds:F0} s while running '{command}'");
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
        {
            if (sb.Length < maxChars)
            {
                var take = Math.Min(read, maxChars - sb.Length);
                sb.Append(buf, 0, take);
                if (take < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        return (sb.ToString(), truncated);
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
        }
    }

    private static void DrainQuietly(Task stdoutTask, Task stderrTask)
    {
        try
        {
            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
    }

    private static bool InSlice(string normalizedKey, string? slice) =>
        slice is null || normalizedKey.StartsWith(slice, StringComparison.Ordinal);

    private static string WithoutSlice(string normalizedKey, string? slice) =>
        slice is null ? normalizedKey : normalizedKey[slice.Length..];

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Assigns every Windows 7-Zip child to a kill-on-close Job Object so a hard kill of Maki.Api
    /// (for example by the tray app or Velopack uninstall) never leaves a stray <c>7z.exe</c> holding
    /// files in the install folder open.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static class WindowsChildJob
    {
        private const uint JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;

        private static readonly IntPtr JobHandle = CreateKillOnCloseJob();

        public static void Assign(Process process)
        {
            if (JobHandle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                AssignProcessToJobObject(JobHandle, process.Handle);
            }
            catch
            {
            }
        }

        private static IntPtr CreateKillOnCloseJob()
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new ExtendedLimitInformation
            {
                BasicLimitInformation = new BasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                }
            };

            var size = Marshal.SizeOf<ExtendedLimitInformation>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    CloseHandle(handle);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return handle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob, uint jobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
