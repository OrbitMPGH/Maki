using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using Maki.Core.Reading;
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

    private const int MaxListEntries = 50_000;
    private const int CopyBufferBytes = 128 * 1024;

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

    private static readonly Lazy<ToolInfo?> CachedTool = new(DiscoverTool, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Test hook to override tool resolution without mutating process-wide environment variables.</summary>
    internal static Func<ToolInfo?>? ToolOverrideForTests { get; set; }

    /// <summary>Test hook called inside the native extract gate around extraction, for concurrency tests.</summary>
    internal static Action? OnNativeExtractEnteredForTests { get; set; }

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
            var result = SevenZipProcess.RunCapture(executablePath, ["i"], ProbeTimeout, CancellationToken.None);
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
    /// <param name="anySize">Take small and stored archives too: SharpCompress already failed on this one.</param>
    internal static bool ShouldUseNative(
        string archivePath, ArchiveSignature.Format format, out ToolInfo tool, out long fileLength, bool anySize = false)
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

        if (!anySize && fileLength < MinArchiveBytes)
        {
            return false;
        }

        // Stored (-m0) RAR archives need no decompression dictionary; streaming directly from
        // SharpCompress into the CBZ avoids a staging pass and runs at disk bandwidth.
        if (!anySize && format == ArchiveSignature.Format.Rar && IsStoredArchive(archivePath))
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

    /// <summary>The files of an archive SharpCompress could not open, or null when 7-Zip cannot read it either.</summary>
    internal static IReadOnlyList<(string Name, long Size)>? TryList(string archivePath)
    {
        try
        {
            if (!ShouldUseNative(archivePath, ArchiveSignature.Detect(archivePath), out var tool, out var fileLength, anySize: true))
            {
                return null;
            }

            // Listing takes no dictionary and no disk space, so it does not queue behind an extraction.
            return TryListEntries(tool, archivePath, fileLength, CancellationToken.None)?
                .Where(e => !e.IsDirectory && e.NormalizedPath.Length > 0)
                .Select(e => (e.NormalizedPath, e.Size))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or TimeoutException or System.ComponentModel.Win32Exception || EncryptedArchive.Is(ex))
        {
            return null;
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
        CancellationToken ct,
        bool anySize = false)
    {
        var format = ArchiveSignature.Detect(archivePath);
        if (!ShouldUseNative(archivePath, format, out var tool, out var fileLength, anySize))
        {
            return false;
        }

        try
        {
            using var native = NativeExtraction.Open(archivePath, tool, fileLength, ct);
            if (native.Entries is not { } entries)
            {
                return false;
            }

            var selected = entries
                .Where(e => !e.IsDirectory && e.NormalizedPath.Length > 0 &&
                            ComicSourceConverter.IsKept(e.NormalizedPath) && InSlice(e.NormalizedPath, slice))
                .OrderBy(e => e.NormalizedPath, NaturalFileNameComparer.Instance)
                .ToList();

            if (selected.Any(e => e.IsEncrypted))
            {
                throw EncryptedArchive.Exception(archivePath);
            }

            // SharpCompress holds these limits while it reads; here they rest on what the archive declares.
            if (anySize && (selected.Any(e => e.Size > ArchiveHealthAnalyzer.MaxEntryBytes) ||
                            SumEntrySizes(selected) > ArchiveHealthAnalyzer.MaxExpandedBytes))
            {
                return false;
            }

            if (selected.Count == 0)
            {
                using var emptyZip = ZipFile.Open(partialZipPath, ZipArchiveMode.Create);
                return true;
            }

            if (native.Extract(selected, SumEntrySizes(selected), targetPath, ct) is not { } staged)
            {
                return false;
            }

            // The 7-Zip child has already exited and returned its dictionary RAM to the OS, so
            // pack the extracted pages into the target CBZ while deleting each temp file as we go.
            native.ReleaseNativeGate();
            using (var zipStream = new FileStream(
                       partialZipPath, FileMode.Create, FileAccess.Write, FileShare.None,
                       bufferSize: CopyBufferBytes, FileOptions.SequentialScan))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                for (var i = 0; i < selected.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = selected[i];
                    var extractedPath = staged.ExtractedPath(i);
                    if (!File.Exists(extractedPath))
                    {
                        // A filename that 7-Zip skipped or mangled (for example unexpected encoding):
                        // discard partial output and let SharpCompress stream the archive instead.
                        zip.Dispose();
                        zipStream.Dispose();
                        TryDeleteFile(partialZipPath);
                        return false;
                    }

                    var zipKey = WithoutSlice(entry.NormalizedPath, slice);
                    using (var dest = zip.CreateEntry(zipKey, CompressionLevel.NoCompression).Open())
                    using (var src = new FileStream(
                               extractedPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                               bufferSize: CopyBufferBytes, FileOptions.SequentialScan | FileOptions.DeleteOnClose))
                    {
                        src.CopyTo(dest, CopyBufferBytes);
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            TryDeleteFile(partialZipPath);
            if (ReachesCaller(ex))
            {
                throw;
            }

            // Any unexpected native staging/extraction failure falls back cleanly to SharpCompress.
            return false;
        }
    }

    /// <summary>
    /// Attempts to extract a single nested archive entry (<see cref="ComicSource.Entry"/>) into an
    /// owner-only workspace using native 7-Zip. Caller owns disposing <paramref name="workspace"/>.
    /// </summary>
    internal static bool TryExtractSingleEntry(
        string archivePath,
        string entryName,
        string targetPath,
        CancellationToken ct,
        [NotNullWhen(true)] out ExtractedEntryWorkspace? workspace,
        bool anySize = false)
    {
        workspace = null;
        var format = ArchiveSignature.Detect(archivePath);
        if (!ShouldUseNative(archivePath, format, out var tool, out var fileLength, anySize))
        {
            return false;
        }

        try
        {
            using var native = NativeExtraction.Open(archivePath, tool, fileLength, ct);
            if (native.Entries is not { } entries)
            {
                return false;
            }

            var normalizedTarget = entryName.Replace(SevenZipPathValidator.Backslash, '/');
            var match = entries.FirstOrDefault(e => string.Equals(e.RawPath, entryName, StringComparison.Ordinal))
                ?? entries.FirstOrDefault(e => string.Equals(e.NormalizedPath, normalizedTarget, StringComparison.Ordinal));

            if (match is null)
            {
                throw new FileNotFoundException($"'{entryName}' is no longer in {Path.GetFileName(archivePath)}");
            }

            if (match.IsDirectory || match.IsLinkOrSpecial || (anySize && match.Size > ArchiveHealthAnalyzer.MaxExpandedBytes))
            {
                return false;
            }

            if (match.IsEncrypted)
            {
                throw EncryptedArchive.Exception(archivePath);
            }

            if (native.Extract([match], Math.Max(0, match.Size), targetPath, ct) is not { } staged)
            {
                return false;
            }

            var extracted = staged.ExtractedPath(0);
            if (!File.Exists(extracted))
            {
                return false;
            }

            // Keep the nested file inside the owner-only workspace with a non-comic suffix so a
            // crash never leaves a stray .cb7/.cbr visible to scanners or other local users.
            var scratch = Path.Combine(staged.WorkspaceDir, "nested.tmp");
            File.Move(extracted, scratch);
            TryDeleteFile(staged.ListPath);
            SevenZipStaging.TryDeleteDirectory(staged.OutDir);

            workspace = new ExtractedEntryWorkspace(native.TakeWorkspace(), scratch);
            return true;
        }
        catch (Exception ex) when (!ReachesCaller(ex) && ex is not FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Cancellation, a timeout and an encrypted archive reach the caller of either entry point;
    /// any other failure on the native path falls back to SharpCompress.
    /// </summary>
    private static bool ReachesCaller(Exception ex) =>
        ex is OperationCanceledException or TimeoutException || EncryptedArchive.Is(ex);

    /// <summary>
    /// The steps both entry points share, so a check added here covers both. <see cref="Open"/>
    /// takes the staging gate, then the native gate (held across listing and extraction so there is
    /// no window between the pre-flight and the extract), pins the archive, records its length and
    /// write time, lists it and refuses unsafe entries. <see cref="Extract"/> reserves staging
    /// space, validates the selected names and extracts them, checking before and after that the
    /// archive did not change. Disposing releases everything still held.
    /// </summary>
    private sealed class NativeExtraction : IDisposable
    {
        private readonly string _archivePath;
        private readonly ToolInfo _tool;
        private readonly long _fileLength;
        private (long Length, DateTime LastWriteUtc) _beforeStamp;
        private FileStream? _sourcePin;
        private StagingWorkspace? _workspace;
        private bool _holdingZipGate;
        private bool _holdingNativeGate;

        private NativeExtraction(string archivePath, ToolInfo tool, long fileLength)
        {
            _archivePath = archivePath;
            _tool = tool;
            _fileLength = fileLength;
        }

        /// <summary>Every entry in the archive, or null when native extraction should not be used.</summary>
        public List<ArchiveEntry>? Entries { get; private set; }

        public static NativeExtraction Open(string archivePath, ToolInfo tool, long fileLength, CancellationToken ct)
        {
            var native = new NativeExtraction(archivePath, tool, fileLength);
            try
            {
                StagingZipGate.Wait(ct);
                native._holdingZipGate = true;

                NativeExtractGate.Wait(ct);
                native._holdingNativeGate = true;

                // Keep a read handle open across both passes (blocks writers/renames on Windows and
                // pins the inode on Linux) and check length + write timestamp before and after.
                native._sourcePin = OpenSourcePin(archivePath);
                native._beforeStamp = ReadFileStamp(archivePath);

                var entries = TryListEntries(tool, archivePath, fileLength, ct);
                native.Entries = entries is not null && SevenZipPathValidator.AreAllArchiveEntriesSafeForNativeExtract(entries)
                    ? entries
                    : null;
                return native;
            }
            catch
            {
                native.Dispose();
                throw;
            }
        }

        /// <summary>Extracts <paramref name="selected"/> into a new workspace, or returns null when the caller should fall back.</summary>
        public StagedEntries? Extract(
            IReadOnlyList<ArchiveEntry> selected, long requiredBytes, string targetPath, CancellationToken ct)
        {
            _workspace = StagingWorkspace.TryCreate(targetPath, requiredBytes);
            if (_workspace is null)
            {
                return null;
            }

            var outDir = Path.Combine(_workspace.Directory, "out");
            Directory.CreateDirectory(outDir);
            var listPath = Path.Combine(_workspace.Directory, "list.lst");

            if (!SevenZipPathValidator.TryValidateSelectedPaths(selected, outDir, out var relativePaths))
            {
                return null;
            }

            if (!FileStampMatches(_archivePath, _beforeStamp))
            {
                return null;
            }

            WriteListFile(listPath, selected);
            if (!TryRunNativeExtract(_tool, _archivePath, outDir, listPath, _fileLength, ct))
            {
                return null;
            }

            if (!FileStampMatches(_archivePath, _beforeStamp))
            {
                return null;
            }

            return new StagedEntries(_workspace.Directory, outDir, listPath, relativePaths);
        }

        public void ReleaseNativeGate()
        {
            _sourcePin?.Dispose();
            _sourcePin = null;
            if (_holdingNativeGate)
            {
                _holdingNativeGate = false;
                NativeExtractGate.Release();
            }
        }

        /// <summary>Hands the workspace and its reservation to the caller, so disposing this no longer deletes it.</summary>
        public StagingWorkspace TakeWorkspace()
        {
            var workspace = _workspace ?? throw new InvalidOperationException("Nothing was extracted");
            _workspace = null;
            return workspace;
        }

        public void Dispose()
        {
            ReleaseNativeGate();
            _workspace?.Dispose();
            _workspace = null;
            if (_holdingZipGate)
            {
                _holdingZipGate = false;
                StagingZipGate.Release();
            }
        }
    }

    private sealed class StagedEntries(string workspaceDir, string outDir, string listPath, string[] relativePaths)
    {
        private readonly string _outDirWithSep =
            SevenZipPathValidator.EnsureTrailingSeparator(Path.GetFullPath(outDir));

        public string WorkspaceDir { get; } = workspaceDir;

        public string OutDir { get; } = outDir;

        public string ListPath { get; } = listPath;

        /// <summary>Where the selected entry at <paramref name="index"/> was written, refusing a path that escaped or became a link.</summary>
        public string ExtractedPath(int index) =>
            SevenZipPathValidator.ResolveSafeExtractedFile(OutDir, _outDirWithSep, relativePaths[index]);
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
            foreach (var dir in Directory.EnumerateDirectories(directory, SevenZipStaging.WorkspacePrefix + "*"))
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
            workspace = SevenZipStaging.CreateOwnerOnlyWorkspace(Path.GetTempPath());
            var archivePath = Path.Combine(workspace, "probe.cbr");
            var outDir = Path.Combine(workspace, "out");
            Directory.CreateDirectory(outDir);

            // Minimal valid RAR5 archive containing a single stored file "p.jpg" with bytes "OK".
            File.WriteAllBytes(archivePath, SelfTestRar5Bytes);

            var result = SevenZipProcess.RunCapture(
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
                SevenZipStaging.TryDeleteDirectory(workspace);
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

        var result = SevenZipProcess.RunCapture(tool.ExecutablePath, args, timeout, ct);
        if (result.ExitCode == 0 && !result.OutputTruncated)
        {
            return true;
        }

        if (IndicatesEncryptionError(result.Stderr, result.Stdout, archivePath))
        {
            throw EncryptedArchive.Exception(archivePath);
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
            (exitCode, stderr, outputTruncated) = SevenZipProcess.RunStreamStdout(
                tool.ExecutablePath, args, ComputeListTimeout(archiveBytes), ct, parser.FeedLine);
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
                throw EncryptedArchive.Exception(archivePath);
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
                _rawPath.Replace(SevenZipPathValidator.Backslash, '/'),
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

    private static void WriteListFile(string listPath, IReadOnlyList<ArchiveEntry> entries)
    {
        using var writer = new StreamWriter(listPath, append: false, SevenZipProcess.Utf8NoBom);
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

    private static bool InSlice(string normalizedKey, string? slice) =>
        slice is null || normalizedKey.StartsWith(slice, StringComparison.Ordinal);

    private static string WithoutSlice(string normalizedKey, string? slice) =>
        slice is null ? normalizedKey : normalizedKey[slice.Length..];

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
}
