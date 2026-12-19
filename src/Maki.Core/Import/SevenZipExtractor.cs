using System.Diagnostics.CodeAnalysis;
using Maki.Core.Reading;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace Maki.Core.Import;

/// <summary>Extracts large compressed 7z and RAR archives via short-lived native 7-Zip so dictionaries stay off the managed LOH.</summary>
public static class SevenZipExtractor
{
    public const string FolderName = "7zip";
    public const string DisableVariable = "MAKI_NATIVE_REPACK";
    public const string PathOverrideVariable = "MAKI_7ZIP_PATH";

    // Older system/p7zip builds lack -spd or carry known extraction CVEs (GHSL-2026-115..122).
    internal static readonly (int Major, int Minor) MinSupportedVersion = (26, 6);
    internal const long DefaultMinArchiveBytes = 8L * 1024 * 1024;
    internal const int MaxConcurrentNativeExtracts = 1;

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

    internal static Func<ToolInfo?>? ToolOverrideForTests { get; set; }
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

    public static string? BundledExecutablePath()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, FolderName);
        foreach (var name in BundledCandidateNames())
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) return path;
        }

        return null;
    }

    private static string[] BundledCandidateNames() =>
        OperatingSystem.IsWindows() ? ["7z.exe"] : ["7zzs", "7zz"];

    // Never probes system PATH: unpinned system builds may lack -spd or carry extraction CVEs.
    private static ToolInfo? DiscoverTool()
    {
        if (IsDisabled) return null;

        var envOverride = Environment.GetEnvironmentVariable(PathOverrideVariable);
        if (!string.IsNullOrWhiteSpace(envOverride))
            return File.Exists(envOverride) ? ProbeExecutable(envOverride, bundled: false) : null;

        foreach (var name in BundledCandidateNames())
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, FolderName, name);
            if (File.Exists(bundled) && ProbeExecutable(bundled, bundled: true) is { } info) return info;

            var flat = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(flat) && ProbeExecutable(flat, bundled: true) is { } flatInfo) return flatInfo;
        }

        return null;
    }

    public static ToolInfo? ProbeExecutable(string executablePath, bool bundled = false)
    {
        if (!File.Exists(executablePath)) return null;
        try
        {
            var result = SevenZipProcess.RunCapture(executablePath, ["i"], ProbeTimeout, CancellationToken.None);
            return result.ExitCode == 0 && !result.OutputTruncated
                ? ParseInfoOutput(executablePath, bundled, result.Stdout)
                : null;
        }
        catch { return null; }
    }

    internal static ToolInfo? ParseInfoOutput(string executablePath, bool bundled, string stdout)
    {
        string? versionLine = null;
        bool inFormats = false, has7z = false, hasRar = false, hasRar5 = false;

        using var reader = new StringReader(stdout);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (versionLine is null && trimmed.Contains("7-Zip", StringComparison.OrdinalIgnoreCase))
                versionLine = trimmed;

            if (trimmed == "Formats:") { inFormats = true; continue; }
            if (!inFormats) continue;
            if (trimmed is "Codecs:" or "Hashers:") break;

            foreach (var token in trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "7z") has7z = true;
                else if (token == "Rar") hasRar = true;
                else if (token == "Rar5") hasRar5 = true;
            }
        }

        if ((!has7z && !hasRar && !hasRar5) ||
            !TryParseVersion(versionLine, out var major, out var minor) ||
            (major, minor).CompareTo(MinSupportedVersion) < 0)
            return null;

        return new ToolInfo(executablePath, bundled, has7z, hasRar, hasRar5, versionLine, major, minor);
    }

    internal static bool TryParseVersion(string? versionLine, out int major, out int minor)
    {
        major = minor = 0;
        if (string.IsNullOrWhiteSpace(versionLine)) return false;

        foreach (var token in versionLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var dot = token.IndexOf('.');
            if (dot > 0 && dot < token.Length - 1 &&
                int.TryParse(token.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
                int.TryParse(token.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out minor))
                return true;
        }

        return false;
    }

    internal static bool ShouldUseNative(string archivePath, ArchiveSignature.Format format, out ToolInfo tool, out long fileLength)
    {
        tool = null!;
        fileLength = 0;
        if (format is not (ArchiveSignature.Format.SevenZip or ArchiveSignature.Format.Rar) || IsDisabled)
            return false;

        try { fileLength = new FileInfo(archivePath).Length; }
        catch { return false; }

        if (fileLength < MinArchiveBytes) return false;

        // Stored (-m0) RARs need no dictionary; streaming in-process avoids staging overhead.
        if (format == ArchiveSignature.Format.Rar && IsStoredArchive(archivePath)) return false;
        if (Current is not { } resolved) return false;

        var supported = format switch
        {
            ArchiveSignature.Format.SevenZip => resolved.SupportsSevenZip,
            ArchiveSignature.Format.Rar => IsRar5(archivePath) ? resolved.SupportsRar5 : resolved.SupportsRar,
            _ => false
        };
        if (!supported) return false;

        tool = resolved;
        return true;
    }

    private static bool IsStoredArchive(string archivePath)
    {
        try
        {
            using var archive = ArchiveFactory.OpenArchive(archivePath);
            if (archive.IsSolid) return false;

            var hasFile = false;
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory) continue;
                hasFile = true;
                // SharpCompress reports CompressionType.Rar even on stored (-m0) entries, so check sizes too.
                if (entry.CompressionType != CompressionType.None && entry.CompressedSize != entry.Size)
                    return false;
            }

            return hasFile;
        }
        catch { return false; }
    }

    private static bool IsRar5(string path)
    {
        Span<byte> head = stackalloc byte[8];
        ReadOnlySpan<byte> rar5 = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == 8 && head.SequenceEqual(rar5);
        }
        catch { return false; }
    }

    internal static bool TryRepackImages(
        string archivePath, string partialZipPath, string? slice, string targetPath, CancellationToken ct)
    {
        var format = ArchiveSignature.Detect(archivePath);
        if (!ShouldUseNative(archivePath, format, out var tool, out var fileLength)) return false;

        try
        {
            using var native = NativeExtraction.Open(archivePath, tool, fileLength, ct);
            if (native.Entries is not { } entries) return false;

            var selected = entries
                .Where(e => !e.IsDirectory && e.NormalizedPath.Length > 0 &&
                            CbzReader.IsImage(e.NormalizedPath) && InSlice(e.NormalizedPath, slice))
                .OrderBy(e => e.NormalizedPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (selected.Any(e => e.IsEncrypted)) throw EncryptedArchive.Exception(archivePath);

            if (selected.Count == 0)
            {
                using var emptyZip = ZipFile.Open(partialZipPath, ZipArchiveMode.Create);
                return true;
            }

            if (native.Extract(selected, SumEntrySizes(selected), targetPath, ct) is not { } staged)
                return false;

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
                        zip.Dispose();
                        zipStream.Dispose();
                        TryDeleteFile(partialZipPath);
                        return false;
                    }

                    using var dest = zip.CreateEntry(WithoutSlice(entry.NormalizedPath, slice), CompressionLevel.NoCompression).Open();
                    using var src = new FileStream(
                        extractedPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                        bufferSize: CopyBufferBytes, FileOptions.SequentialScan | FileOptions.DeleteOnClose);
                    src.CopyTo(dest, CopyBufferBytes);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            TryDeleteFile(partialZipPath);
            if (ReachesCaller(ex)) throw;
            return false;
        }
    }

    internal static bool TryExtractSingleEntry(
        string archivePath,
        string entryName,
        string targetPath,
        CancellationToken ct,
        [NotNullWhen(true)] out ExtractedEntryWorkspace? workspace)
    {
        workspace = null;
        var format = ArchiveSignature.Detect(archivePath);
        if (!ShouldUseNative(archivePath, format, out var tool, out var fileLength)) return false;

        try
        {
            using var native = NativeExtraction.Open(archivePath, tool, fileLength, ct);
            if (native.Entries is not { } entries) return false;

            var normalizedTarget = entryName.Replace(SevenZipPathValidator.Backslash, '/');
            var match = entries.FirstOrDefault(e => string.Equals(e.RawPath, entryName, StringComparison.Ordinal))
                ?? entries.FirstOrDefault(e => string.Equals(e.NormalizedPath, normalizedTarget, StringComparison.Ordinal))
                ?? throw new FileNotFoundException($"'{entryName}' is no longer in {Path.GetFileName(archivePath)}");

            if (match.IsDirectory || match.IsLinkOrSpecial) return false;
            if (match.IsEncrypted) throw EncryptedArchive.Exception(archivePath);

            if (native.Extract([match], Math.Max(0, match.Size), targetPath, ct) is not { } staged)
                return false;

            var extracted = staged.ExtractedPath(0);
            if (!File.Exists(extracted)) return false;

            // Use a non-comic suffix inside the owner-only workspace so a crash leaves no scannable archive.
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

    private static bool ReachesCaller(Exception ex) =>
        ex is OperationCanceledException or TimeoutException || EncryptedArchive.Is(ex);

    private sealed class NativeExtraction(string archivePath, ToolInfo tool, long fileLength) : IDisposable
    {
        private (long Length, DateTime LastWriteUtc) _beforeStamp;
        private FileStream? _sourcePin;
        private StagingWorkspace? _workspace;
        private bool _holdingZipGate;
        private bool _holdingNativeGate;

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

                // Pin the source file across listing and extraction to detect concurrent modification.
                native._sourcePin = OpenSourcePin(archivePath);
                native._beforeStamp = ReadFileStamp(archivePath);

                var entries = TryListEntries(tool, archivePath, fileLength, ct);
                native.Entries = entries is not null && SevenZipPathValidator.AreAllArchiveEntriesSafeForNativeExtract(entries)
                    ? entries : null;
                return native;
            }
            catch
            {
                native.Dispose();
                throw;
            }
        }

        public StagedEntries? Extract(
            IReadOnlyList<ArchiveEntry> selected, long requiredBytes, string targetPath, CancellationToken ct)
        {
            _workspace = StagingWorkspace.TryCreate(targetPath, requiredBytes);
            if (_workspace is null) return null;

            var outDir = Path.Combine(_workspace.Directory, "out");
            Directory.CreateDirectory(outDir);
            var listPath = Path.Combine(_workspace.Directory, "list.lst");

            if (!SevenZipPathValidator.TryValidateSelectedPaths(selected, outDir, out var relativePaths) ||
                !FileStampMatches(archivePath, _beforeStamp))
                return null;

            WriteListFile(listPath, selected);
            if (!TryRunNativeExtract(tool, archivePath, outDir, listPath, fileLength, ct) ||
                !FileStampMatches(archivePath, _beforeStamp))
                return null;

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
        private readonly string _outDirWithSep = SevenZipPathValidator.EnsureTrailingSeparator(Path.GetFullPath(outDir));

        public string WorkspaceDir { get; } = workspaceDir;
        public string OutDir { get; } = outDir;
        public string ListPath { get; } = listPath;

        public string ExtractedPath(int index) =>
            SevenZipPathValidator.ResolveSafeExtractedFile(OutDir, _outDirWithSep, relativePaths[index]);
    }

    public static void SweepStaleWorkspaces(string directory, TimeSpan maxAge, CancellationToken ct = default)
    {
        if (!Directory.Exists(directory)) return;
        var cutoff = DateTime.UtcNow - maxAge;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(directory, SevenZipStaging.WorkspacePrefix + "*"))
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var info = new DirectoryInfo(dir);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) continue;
                    if (info.LastWriteTimeUtc < cutoff) Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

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
            File.WriteAllBytes(archivePath, SelfTestRar5Bytes);

            var result = SevenZipProcess.RunCapture(
                executablePath,
                ["x", "-y", "-bd", "-bb0", "-p", "-spd", "-snl-", "-snh-", "-sns-", "-mmt=1", "-o" + outDir, "--", archivePath],
                ProbeTimeout, CancellationToken.None);
            if (result.ExitCode != 0)
            {
                error = $"extract exited with {result.ExitCode}";
                return false;
            }

            var extracted = Path.Combine(outDir, "p.jpg");
            if (!File.Exists(extracted) || !File.ReadAllBytes(extracted).AsSpan().SequenceEqual("OK"u8))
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
            if (workspace is not null) SevenZipStaging.TryDeleteDirectory(workspace);
        }
    }

    // Minimal valid RAR5 archive containing a single stored entry "p.jpg" ("OK").
    private static readonly byte[] SelfTestRar5Bytes = BuildSelfTestRar5();

    private static byte[] BuildSelfTestRar5()
    {
        using var ms = new MemoryStream();
        ms.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
        WriteRar5Header(ms, [1, 0, 0]);
        byte[] payload = [(byte)'O', (byte)'K'];
        var crc = ComputeCrc32(payload);
        WriteRar5Header(ms,
        [
            2, 2, 2, 4, 2, 0x20,
            (byte)crc, (byte)(crc >> 8), (byte)(crc >> 16), (byte)(crc >> 24),
            0, 0, 5, (byte)'p', (byte)'.', (byte)'j', (byte)'p', (byte)'g'
        ]);
        ms.Write(payload);
        WriteRar5Header(ms, [5, 0, 0]);
        return ms.ToArray();

        static void WriteRar5Header(Stream target, byte[] body)
        {
            var sizeAndBody = new byte[1 + body.Length];
            sizeAndBody[0] = (byte)body.Length;
            body.CopyTo(sizeAndBody, 1);
            var hCrc = ComputeCrc32(sizeAndBody);
            target.Write([(byte)hCrc, (byte)(hCrc >> 8), (byte)(hCrc >> 16), (byte)(hCrc >> 24)]);
            target.Write(sizeAndBody);
        }

        static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                c ^= b;
                for (var i = 0; i < 8; i++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            }

            return ~c;
        }
    }

    private static bool TryRunNativeExtract(
        ToolInfo tool, string archivePath, string stagingDir, string listPath, long archiveBytes, CancellationToken ct)
    {
        OnNativeExtractEnteredForTests?.Invoke();
        string[] args =
        [
            "x", "-y", "-bd", "-bb0", "-p", "-spd", "-snl-", "-snh-", "-sns-",
            "-mmt=1", "-scsUTF-8", "-sccUTF-8", "-o" + stagingDir, "-i@" + listPath, "--", archivePath
        ];

        var result = SevenZipProcess.RunCapture(
            tool.ExecutablePath, args, ScaleTimeout(ExtractTimeout, DefaultExtractTimeout, MaxScaledExtractTimeout, archiveBytes), ct);
        if (result.ExitCode == 0 && !result.OutputTruncated) return true;
        if (IndicatesEncryptionError(result.Stderr, result.Stdout, archivePath)) throw EncryptedArchive.Exception(archivePath);
        return false;
    }

    private static TimeSpan ScaleTimeout(TimeSpan configured, TimeSpan defaultTimeout, TimeSpan max, long archiveBytes)
    {
        if (configured < defaultTimeout) return configured; // Keep shortened test timeouts verbatim.
        var scaled = TimeSpan.FromSeconds(Math.Max(configured.TotalSeconds, archiveBytes / (1024.0 * 1024.0)));
        return scaled > max ? max : scaled;
    }

    private static List<ArchiveEntry>? TryListEntries(ToolInfo tool, string archivePath, long archiveBytes, CancellationToken ct)
    {
        string[] args = ["l", "-slt", "-ba", "-sccUTF-8", "-p", "--", archivePath];
        var entries = new List<ArchiveEntry>();
        var parser = new SltStreamParser(entries, MaxListEntries);
        int exitCode;
        string stderr;
        bool outputTruncated;
        try
        {
            (exitCode, stderr, outputTruncated) = SevenZipProcess.RunStreamStdout(
                tool.ExecutablePath, args, ScaleTimeout(ListTimeout, DefaultListTimeout, MaxScaledListTimeout, archiveBytes), ct, parser.FeedLine);
        }
        catch (TimeoutException) { return null; }

        if (outputTruncated || parser.LimitExceeded) return null;
        if (exitCode != 0)
        {
            if (IndicatesEncryptionError(stderr, string.Empty, archivePath)) throw EncryptedArchive.Exception(archivePath);
            return null;
        }

        parser.Complete();
        return entries;
    }

    internal static bool IndicatesEncryptionError(string stderr, string stdout, string archivePath)
    {
        var fileName = Path.GetFileName(archivePath);
        return HasError(stderr) || HasError(stdout);

        bool HasError(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                // Strip the path/filename so a file named "wrong password.7z" never triggers a false positive.
                var scrubbed = line;
                if (!string.IsNullOrEmpty(archivePath)) scrubbed = scrubbed.Replace(archivePath, string.Empty, StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(fileName)) scrubbed = scrubbed.Replace(fileName, string.Empty, StringComparison.OrdinalIgnoreCase);

                if (scrubbed.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) ||
                    scrubbed.Contains("Cannot open encrypted archive", StringComparison.OrdinalIgnoreCase) ||
                    scrubbed.Contains("Data Error in encrypted file", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    internal static List<ArchiveEntry> ParseSltOutput(string output)
    {
        var entries = new List<ArchiveEntry>();
        var parser = new SltStreamParser(entries, int.MaxValue);
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line) parser.FeedLine(line);
        parser.Complete();
        return entries;
    }

    private sealed class SltStreamParser(List<ArchiveEntry> target, int maxEntries)
    {
        private string? _rawPath;
        private long _size;
        private bool _isDir, _isLinkOrSpecial, _isEncrypted;

        public bool LimitExceeded { get; private set; }

        public bool FeedLine(string line)
        {
            if (LimitExceeded) return false;
            if (line.Length == 0) { Flush(); return !LimitExceeded; }

            var eq = line.IndexOf(" = ", StringComparison.Ordinal);
            if (eq <= 0) return true;

            var key = line.AsSpan(0, eq);
            var value = line.AsSpan(eq + 3);

            if (key.SequenceEqual("Path"))
            {
                if (_rawPath is not null) { Flush(); if (LimitExceeded) return false; }
                _rawPath = value.ToString();
            }
            else if (key.SequenceEqual("Size"))
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _size);
            else if (key.SequenceEqual("Folder"))
                _isDir |= value.SequenceEqual("+");
            else if (key.SequenceEqual("Attributes"))
            {
                var (attrDir, attrLinkOrSpecial) = ParseAttributes(value);
                _isDir |= attrDir;
                _isLinkOrSpecial |= attrLinkOrSpecial;
            }
            else if (key.SequenceEqual("Symbolic Link") || key.SequenceEqual("Hard Link"))
                _isLinkOrSpecial |= !value.IsWhiteSpace();
            else if (key.SequenceEqual("Encrypted"))
                _isEncrypted |= value.SequenceEqual("+");

            return true;
        }

        public void Complete() => Flush();

        private void Flush()
        {
            if (_rawPath is null) return;
            if (target.Count >= maxEntries) { LimitExceeded = true; return; }

            target.Add(new ArchiveEntry(
                _rawPath, _rawPath.Replace(SevenZipPathValidator.Backslash, '/'),
                _size, _isDir, _isLinkOrSpecial, _isEncrypted));

            _rawPath = null;
            _size = 0;
            _isDir = _isLinkOrSpecial = _isEncrypted = false;
        }
    }

    internal static (bool IsDirectory, bool IsLinkOrSpecial) ParseAttributes(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.IsEmpty) return (false, false);

        var space = value.IndexOf(' ');
        ReadOnlySpan<char> dosPart, unixPart;
        if (space >= 0) { dosPart = value[..space]; unixPart = value[(space + 1)..].TrimStart(); }
        else if (LooksLikeUnixMode(value)) { dosPart = []; unixPart = value; }
        else { dosPart = value; unixPart = []; }

        var isDir = (!dosPart.IsEmpty && dosPart.IndexOf('D') >= 0) || (!unixPart.IsEmpty && unixPart[0] == 'd');
        var isLinkOrSpecial = (!dosPart.IsEmpty && dosPart.IndexOf('L') >= 0) || (!unixPart.IsEmpty && unixPart[0] is not ('d' or '-'));
        return (isDir, isLinkOrSpecial);
    }

    private static bool LooksLikeUnixMode(ReadOnlySpan<char> s)
    {
        if (s.Length < 10 || s[0] is not ('-' or 'd' or 'l' or 'p' or 'b' or 'c' or 's')) return false;
        for (var i = 1; i < 10; i++)
            if (s[i] is not ('r' or 'w' or 'x' or 's' or 'S' or 't' or 'T' or '-')) return false;
        return true;
    }

    private static void WriteListFile(string listPath, IReadOnlyList<ArchiveEntry> entries)
    {
        using var writer = new StreamWriter(listPath, append: false, SevenZipProcess.Utf8NoBom);
        foreach (var entry in entries) writer.WriteLine(entry.RawPath);
    }

    private static long SumEntrySizes(IReadOnlyList<ArchiveEntry> entries)
    {
        long total = 0;
        foreach (var entry in entries)
            if (entry.Size > 0) total = SevenZipStaging.SaturatingAdd(total, entry.Size);
        return total;
    }

    private static FileStream? OpenSourcePin(string archivePath)
    {
        try { return new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch { return null; }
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
        catch { return false; }
    }

    private static bool InSlice(string normalizedKey, string? slice) =>
        slice is null || normalizedKey.StartsWith(slice, StringComparison.Ordinal);

    private static string WithoutSlice(string normalizedKey, string? slice) =>
        slice is null ? normalizedKey : normalizedKey[slice.Length..];

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
