using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Content identity of a comic archive based on exact SHA-256 hashes of every page's bytes
/// (never file sizes alone).
/// </summary>
internal sealed record ComicFingerprint(string Label, IReadOnlyList<string> PageHashes)
{
    public bool Matches(ComicFingerprint other) =>
        PageHashes.Count == other.PageHashes.Count &&
        PageHashes.SequenceEqual(other.PageHashes, StringComparer.Ordinal);

    public string Key => string.Join('|', PageHashes);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".avif", ".jxl", ".tif", ".tiff",
    };

    public static ComicFingerprint FromArchive(string path, string? label = null)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = File.ReadAllBytes(path);
            return new ComicFingerprint(label ?? Path.GetFileName(path), [Convert.ToHexString(SHA256.HashData(bytes))]);
        }

        using var zip = LegacyText.OpenZip(path);
        var entries = zip.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name) && ImageExtensions.Contains(Path.GetExtension(e.Name)))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (entries.Count == 0)
        {
            throw new InvalidDataException($"Archive {path} contains no image pages.");
        }

        var hashes = new List<string>(entries.Count);
        foreach (var entry in entries)
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            if (ms.Length == 0)
            {
                throw new InvalidDataException($"Archive {path} has empty page entry {entry.FullName}.");
            }

            hashes.Add(Convert.ToHexString(SHA256.HashData(ms.ToArray())));
        }

        return new ComicFingerprint(label ?? Path.GetFileName(path), hashes);
    }

    public static bool TryFromArchive(string path, out ComicFingerprint? fingerprint, out string? error)
    {
        try
        {
            fingerprint = FromArchive(path);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            fingerprint = null;
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Creates a real valid CBZ with distinct deterministic PNG pages (embedded unique marker chunk/text or distinct colours)
    /// so every chapter/version has unique, reproducible page hashes.
    /// </summary>
    public static ComicFingerprint WriteTestCbz(
        string path,
        string tag,
        int pageCount = 3,
        int width = 200,
        int height = 300,
        string? comicInfoXml = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hashes = new List<string>(pageCount);
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            for (var i = 0; i < pageCount; i++)
            {
                // Distinct dimensions slightly modulated or distinct PNG with trailing tEXt/unique bytes?
                // Use real valid PNGs with distinct grey shades via TestQuality / NetVips or minimal valid PNG generator.
                var pngBytes = MakeDistinctPng(width, height, tag, i);
                hashes.Add(Convert.ToHexString(SHA256.HashData(pngBytes)));
                var entry = zip.CreateEntry($"{i + 1:D3}.png", CompressionLevel.NoCompression);
                using var es = entry.Open();
                es.Write(pngBytes);
            }

            if (comicInfoXml is not null)
            {
                var meta = zip.CreateEntry("ComicInfo.xml", CompressionLevel.Fastest);
                using var ms = meta.Open();
                ms.Write(Encoding.UTF8.GetBytes(comicInfoXml));
            }
        }

        return new ComicFingerprint(tag, hashes);
    }

    /// <summary>Produces a valid PNG image with a unique tEXt chunk so page bytes are distinct and valid for NetVips/ArchiveHealthAnalyzer.</summary>
    public static byte[] MakeDistinctPng(int width, int height, string tag, int pageIndex)
    {
        var basePng = TestQuality.Png(width, height);
        // Insert a valid PNG tEXt chunk right before the final IEND chunk (last 12 bytes of a PNG).
        var keyword = Encoding.Latin1.GetBytes($"MakiTag\0{tag}-p{pageIndex}");
        var chunkLen = keyword.Length;
        var chunk = new byte[4 + 4 + chunkLen + 4];
        chunk[0] = (byte)(chunkLen >> 24);
        chunk[1] = (byte)(chunkLen >> 16);
        chunk[2] = (byte)(chunkLen >> 8);
        chunk[3] = (byte)chunkLen;
        chunk[4] = (byte)'t';
        chunk[5] = (byte)'E';
        chunk[6] = (byte)'X';
        chunk[7] = (byte)'t';
        Buffer.BlockCopy(keyword, 0, chunk, 8, chunkLen);
        var crc = ComputeCrc32(chunk.AsSpan(4, 4 + chunkLen));
        chunk[8 + chunkLen] = (byte)(crc >> 24);
        chunk[9 + chunkLen] = (byte)(crc >> 16);
        chunk[10 + chunkLen] = (byte)(crc >> 8);
        chunk[11 + chunkLen] = (byte)crc;

        // Find IEND (last 12 bytes).
        var iendPos = basePng.Length - 12;
        var result = new byte[basePng.Length + chunk.Length];
        Buffer.BlockCopy(basePng, 0, result, 0, iendPos);
        Buffer.BlockCopy(chunk, 0, result, iendPos, chunk.Length);
        Buffer.BlockCopy(basePng, iendPos, result, iendPos + chunk.Length, 12);
        return result;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320 : crc >> 1;
            }
        }

        return ~crc;
    }
}

internal sealed record InvariantViolation(int Rule, string Message);

/// <summary>
/// Checks the 6 fault-injection rules after every cut and recovery.
/// </summary>
internal static class FaultInvariants
{
    private static readonly string[] TempSuffixes = [".partial", ".tmp", ".maki-replace", ".converted", ".aside", ".maki-rename"];
    private static readonly HashSet<string> FinalComicExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".zip", ".pdf" };

    public static bool IsTempName(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var suffix in TempSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return name.Equals(".maki-rename", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("conv-hardlink.probe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rule 1: Every comic that existed before still exists somewhere Maki knows about, with exact page hashes.
    /// "Somewhere Maki knows about" = library (tracked or discoverable by rescan/health), upgrade/conversion trash
    /// referenced by DB (or valid in trash), recycle bin referenced by DB, health staging original.cbz, or extraKnownDirs (original download).
    /// </summary>
    public static List<InvariantViolation> CheckRule1_NoComicLost(
        FaultWorkspace workspace,
        MakiDbContext db,
        IReadOnlyList<ComicFingerprint> preExistingComics,
        IReadOnlyList<string>? extraKnownDirs = null,
        IReadOnlySet<string>? intentionallyReplacedKeys = null)
    {
        var violations = new List<InvariantViolation>();
        var foundKeys = new HashSet<string>(StringComparer.Ordinal);
        var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var roots = db.RootFolders.AsNoTracking().ToList();
        var rootById = roots.ToDictionary(r => r.Id, r => r.Path);

        // 1. All tracked ChapterFiles
        var seriesRoots = db.Series.IgnoreQueryFilters().AsNoTracking()
            .Select(s => new { s.Id, s.RootFolderId })
            .ToDictionary(x => x.Id, x => x.RootFolderId);

        foreach (var cf in db.ChapterFiles.IgnoreQueryFilters().AsNoTracking().ToList())
        {
            if (seriesRoots.TryGetValue(cf.SeriesId, out var rfId) && rootById.TryGetValue(rfId, out var rootPath))
            {
                var full = LibraryPaths.Resolve(rootPath, cf.RelativePath);
                if (full is not null && File.Exists(full))
                {
                    candidatePaths.Add(full);
                }
            }
        }

        // 2. All final comic files inside library roots (excluding .maki and .maki-trash)
        foreach (var root in roots)
        {
            if (!Directory.Exists(root.Path))
            {
                continue;
            }

            foreach (var file in SafeEnumerateFiles(root.Path))
            {
                var rel = Path.GetRelativePath(root.Path, file);
                if (rel.StartsWith(".maki-trash", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith(".maki" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!IsTempName(file) && FinalComicExtensions.Contains(Path.GetExtension(file)))
                {
                    candidatePaths.Add(file);
                }
            }
        }

        // 3. UpgradeHistory & PageConversionHistory trash files that Maki knows about (DB row points to them)
        foreach (var uh in db.UpgradeHistory.IgnoreQueryFilters().AsNoTracking().Where(h => h.TrashPath != null).ToList())
        {
            if (seriesRoots.TryGetValue(uh.SeriesId, out var rfId) && rootById.TryGetValue(rfId, out var rootPath))
            {
                var full = LibraryPaths.Resolve(rootPath, uh.TrashPath!);
                if (full is not null && File.Exists(full))
                {
                    candidatePaths.Add(full);
                }
            }
        }

        foreach (var pch in db.PageConversionHistory.IgnoreQueryFilters().AsNoTracking().Where(h => h.TrashPath != null).ToList())
        {
            if (seriesRoots.TryGetValue(pch.SeriesId, out var rfId) && rootById.TryGetValue(rfId, out var rootPath))
            {
                var full = LibraryPaths.Resolve(rootPath, pch.TrashPath!);
                if (full is not null && File.Exists(full))
                {
                    candidatePaths.Add(full);
                }
            }
        }

        // 4. RecycleBinEntry files
        foreach (var rbe in db.RecycleBin.AsNoTracking().ToList())
        {
            var full = LibraryPaths.Resolve(rbe.RootPath, rbe.BinPath);
            if (full is not null && File.Exists(full))
            {
                candidatePaths.Add(full);
            }
        }

        // 5. HealthOperation staging original.cbz (tracked by HealthOperation rows via HealthFile)
        var healthFileRoots = db.HealthFiles.AsNoTracking()
            .Select(f => new { f.Id, f.RootFolderId })
            .ToDictionary(x => x.Id, x => x.RootFolderId);
        foreach (var op in db.HealthOperations.AsNoTracking().ToList())
        {
            if (healthFileRoots.TryGetValue(op.FileId, out var rfId) && rootById.TryGetValue(rfId, out var rootPath))
            {
                var orig = Path.Combine(rootPath, ".maki", "health", op.Id.ToString(), "original.cbz");
                if (File.Exists(orig))
                {
                    candidatePaths.Add(orig);
                }
            }
        }

        // 6. Extra known directories (e.g. original torrent download / import source)
        if (extraKnownDirs is not null)
        {
            foreach (var dir in extraKnownDirs)
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                foreach (var file in SafeEnumerateFiles(dir))
                {
                    if (!IsTempName(file) && FinalComicExtensions.Contains(Path.GetExtension(file)))
                    {
                        candidatePaths.Add(file);
                    }
                }
            }
        }

        foreach (var path in candidatePaths)
        {
            if (ComicFingerprint.TryFromArchive(path, out var fp, out _) && fp is not null)
            {
                foundKeys.Add(fp.Key);
            }
        }

        foreach (var expected in preExistingComics)
        {
            if (intentionallyReplacedKeys?.Contains(expected.Key) == true)
            {
                continue;
            }

            if (!foundKeys.Contains(expected.Key))
            {
                violations.Add(new InvariantViolation(1,
                    $"Pre-existing comic '{expected.Label}' ({expected.PageHashes.Count} pages) was lost or is unknown to Maki."));
            }
        }

        return violations;
    }

    /// <summary>
    /// Rule 2: No file under its final name is half-written or corrupt.
    /// </summary>
    public static List<InvariantViolation> CheckRule2_NoHalfWrittenFinalFiles(
        FaultWorkspace workspace,
        IEnumerable<string>? additionalDirs = null)
    {
        var violations = new List<InvariantViolation>();
        var dirsToCheck = new List<string> { workspace.LibraryDir, workspace.SecondaryLibraryDir };
        if (additionalDirs is not null)
        {
            dirsToCheck.AddRange(additionalDirs);
        }

        foreach (var dir in dirsToCheck.Where(Directory.Exists))
        {
            foreach (var file in SafeEnumerateFiles(dir))
            {
                var rel = Path.GetRelativePath(dir, file);
                if (rel.StartsWith(".maki" + Path.DirectorySeparatorChar + "tmp", StringComparison.OrdinalIgnoreCase) ||
                    IsTempName(file))
                {
                    continue;
                }

                var ext = Path.GetExtension(file);
                if (ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase) || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ComicFingerprint.TryFromArchive(file, out _, out var err))
                    {
                        violations.Add(new InvariantViolation(2, $"Half-written or corrupt archive under final name '{file}': {err}"));
                    }
                }
            }
        }

        // Check backups under final .zip name (ignoring .zip.partial)
        var backupsDir = Path.Combine(workspace.ConfigDir, "backups");
        if (Directory.Exists(backupsDir))
        {
            foreach (var file in Directory.EnumerateFiles(backupsDir, "*.zip"))
            {
                try
                {
                    using var zip = ZipFile.OpenRead(file);
                    foreach (var entry in zip.Entries)
                    {
                        using var s = entry.Open();
                        var buf = new byte[4096];
                        while (s.Read(buf, 0, buf.Length) > 0) { }
                    }
                }
                catch (Exception ex)
                {
                    violations.Add(new InvariantViolation(2, $"Half-written backup zip '{file}': {ex.Message}"));
                }
            }
        }

        // Check config.json if present
        var configJson = Path.Combine(workspace.ConfigDir, "config.json");
        if (File.Exists(configJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(configJson));
            }
            catch (Exception ex)
            {
                violations.Add(new InvariantViolation(2, $"Corrupt config.json: {ex.Message}"));
            }
        }

        // Check SQLite integrity
        if (File.Exists(workspace.DbPath))
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={workspace.DbPath};Mode=ReadOnly;Pooling=False");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check;";
                var integrity = cmd.ExecuteScalar()?.ToString();
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add(new InvariantViolation(2, $"SQLite integrity_check failed: {integrity}"));
                }
            }
            catch (Exception ex)
            {
                violations.Add(new InvariantViolation(2, $"SQLite DB unreadable: {ex.Message}"));
            }
        }

        return violations;
    }

    /// <summary>
    /// Rule 3: Database and disk agree (no chapter points at missing file, sizes match, no missing trash/bin targets,
    /// no duplicate ChapterFiles, and optionally no untracked final files in series folders).
    /// </summary>
    public static List<InvariantViolation> CheckRule3_DbAndDiskAgree(
        MakiDbContext db,
        bool allowUntrackedInLibrary = false,
        IReadOnlySet<int>? offlineRootIds = null,
        bool allowSettlingRecycleBin = false)
    {
        var violations = new List<InvariantViolation>();
        var roots = db.RootFolders.AsNoTracking().ToDictionary(r => r.Id, r => r.Path);
        var seriesRoots = db.Series.IgnoreQueryFilters().AsNoTracking()
            .ToDictionary(s => s.Id, s => s.RootFolderId);

        var files = db.ChapterFiles.IgnoreQueryFilters().AsNoTracking().ToList();
        var fileById = files.ToDictionary(f => f.Id);

        // Duplicate ChapterFile path check
        foreach (var group in files.GroupBy(f => (f.SeriesId, LibraryPaths.ComparisonKey(f.RelativePath))))
        {
            if (group.Count() > 1)
            {
                violations.Add(new InvariantViolation(3,
                    $"Duplicate ChapterFile rows ({group.Count()}) for series {group.Key.SeriesId} path '{group.Key.Item2}'."));
            }
        }

        var trackedAbsolute = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cf in files)
        {
            if (!seriesRoots.TryGetValue(cf.SeriesId, out var rfId) || !roots.TryGetValue(rfId, out var rootPath))
            {
                violations.Add(new InvariantViolation(3, $"ChapterFile {cf.Id} belongs to missing series/root."));
                continue;
            }

            if (offlineRootIds?.Contains(rfId) == true)
            {
                continue;
            }

            var full = LibraryPaths.Resolve(rootPath, cf.RelativePath);
            if (full is null || !File.Exists(full))
            {
                violations.Add(new InvariantViolation(3, $"ChapterFile {cf.Id} points at missing file '{cf.RelativePath}'."));
                continue;
            }

            trackedAbsolute.Add(Path.GetFullPath(full));
            var diskLen = new FileInfo(full).Length;
            if (cf.Size > 0 && cf.Size != diskLen)
            {
                violations.Add(new InvariantViolation(3,
                    $"ChapterFile {cf.Id} ('{cf.RelativePath}') DB Size={cf.Size} disagrees with disk Length={diskLen}."));
            }
        }

        // Chapters pointing at missing ChapterFile rows
        foreach (var ch in db.Chapters.IgnoreQueryFilters().AsNoTracking().Where(c => c.ChapterFileId != null).ToList())
        {
            if (!fileById.ContainsKey(ch.ChapterFileId!.Value))
            {
                violations.Add(new InvariantViolation(3, $"Chapter {ch.Id} points at non-existent ChapterFile {ch.ChapterFileId}."));
            }
        }

        // UpgradeHistory trash references
        foreach (var uh in db.UpgradeHistory.IgnoreQueryFilters().AsNoTracking().Where(h => h.TrashPath != null).ToList())
        {
            if (seriesRoots.TryGetValue(uh.SeriesId, out var rfId) && offlineRootIds?.Contains(rfId) != true &&
                roots.TryGetValue(rfId, out var rootPath))
            {
                var full = LibraryPaths.Resolve(rootPath, uh.TrashPath!);
                if (full is null || !File.Exists(full))
                {
                    violations.Add(new InvariantViolation(3, $"UpgradeHistory {uh.Id} points at missing TrashPath '{uh.TrashPath}'."));
                }
            }
        }

        // PageConversionHistory trash references
        foreach (var pch in db.PageConversionHistory.IgnoreQueryFilters().AsNoTracking().Where(h => h.TrashPath != null).ToList())
        {
            if (seriesRoots.TryGetValue(pch.SeriesId, out var rfId) && offlineRootIds?.Contains(rfId) != true &&
                roots.TryGetValue(rfId, out var rootPath))
            {
                var full = LibraryPaths.Resolve(rootPath, pch.TrashPath!);
                if (full is null || !File.Exists(full))
                {
                    violations.Add(new InvariantViolation(3, $"PageConversionHistory {pch.Id} points at missing TrashPath '{pch.TrashPath}'."));
                }
            }
        }

        // RecycleBinEntry references
        foreach (var rbe in db.RecycleBin.AsNoTracking().ToList())
        {
            if (allowSettlingRecycleBin && DateTime.UtcNow - rbe.DeletedAtUtc < TimeSpan.FromMinutes(5))
            {
                continue;
            }

            var full = LibraryPaths.Resolve(rbe.RootPath, rbe.BinPath);
            if (full is null || !File.Exists(full))
            {
                violations.Add(new InvariantViolation(3, $"RecycleBinEntry {rbe.Id} points at missing BinPath '{rbe.BinPath}'."));
            }
        }

        // Untracked final files in library roots
        if (!allowUntrackedInLibrary)
        {
            foreach (var (rfId, rootPath) in roots)
            {
                if (offlineRootIds?.Contains(rfId) == true || !Directory.Exists(rootPath))
                {
                    continue;
                }

                foreach (var file in SafeEnumerateFiles(rootPath))
                {
                    var rel = Path.GetRelativePath(rootPath, file);
                    if (rel.StartsWith(".maki-trash", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith(".maki" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        IsTempName(file) ||
                        !FinalComicExtensions.Contains(Path.GetExtension(file)))
                    {
                        continue;
                    }

                    if (!trackedAbsolute.Contains(Path.GetFullPath(file)))
                    {
                        violations.Add(new InvariantViolation(3, $"Untracked comic file left on disk: '{rel}'."));
                    }
                }
            }
        }

        return violations;
    }

    /// <summary>
    /// Rule 5: Checks for leftover temporary files anywhere in library roots or config dir after housekeeping.
    /// </summary>
    public static List<InvariantViolation> CheckRule5_NoLeftoverTempFiles(FaultWorkspace workspace)
    {
        var violations = new List<InvariantViolation>();
        foreach (var root in new[] { workspace.LibraryDir, workspace.SecondaryLibraryDir }.Where(Directory.Exists))
        {
            // Check .maki/tmp
            var tmpDir = Path.Combine(root, ".maki", "tmp");
            if (Directory.Exists(tmpDir))
            {
                foreach (var file in SafeEnumerateFiles(tmpDir))
                {
                    violations.Add(new InvariantViolation(5, $"Leftover temp file in .maki/tmp after housekeeping: '{Path.GetRelativePath(root, file)}'."));
                }
            }

            // Check series folders for temp suffixes (*.partial, *.tmp, .*.maki-replace, .maki-rename, etc.)
            foreach (var file in SafeEnumerateFiles(root))
            {
                var rel = Path.GetRelativePath(root, file);
                if (rel.StartsWith(".maki-trash", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith(".maki" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsTempName(file))
                {
                    violations.Add(new InvariantViolation(5, $"Leftover temp file in library after housekeeping: '{rel}'."));
                }
            }

            foreach (var dir in SafeEnumerateDirs(root))
            {
                if (Path.GetFileName(dir).Equals(".maki-rename", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add(new InvariantViolation(5, $"Leftover .maki-rename directory after housekeeping: '{Path.GetRelativePath(root, dir)}'."));
                }
            }
        }

        // Check config dir leftovers (backups/*.partial, backups/.*.db.tmp, config.json.tmp, .restore-staging-*, .restore-previous-*)
        if (Directory.Exists(workspace.ConfigDir))
        {
            var configTmp = Path.Combine(workspace.ConfigDir, "config.json.tmp");
            if (File.Exists(configTmp))
            {
                violations.Add(new InvariantViolation(5, "Leftover config.json.tmp after housekeeping."));
            }

            var backupsDir = Path.Combine(workspace.ConfigDir, "backups");
            if (Directory.Exists(backupsDir))
            {
                foreach (var file in SafeEnumerateFiles(backupsDir))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        violations.Add(new InvariantViolation(5, $"Leftover backup temp file after housekeeping: '{name}'."));
                    }
                }
            }

            var dlCache = workspace.Paths.DownloadCacheDir;
            if (Directory.Exists(dlCache))
            {
                foreach (var sub in Directory.EnumerateDirectories(dlCache))
                {
                    violations.Add(new InvariantViolation(5, $"Leftover download cache dir after housekeeping: '{Path.GetFileName(sub)}'."));
                }
            }
        }

        return violations;
    }

    public static IEnumerable<string> SafeEnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                yield return f;
            }

            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    stack.Push(sub);
                }
            }
            catch
            {
            }
        }
    }

    private static IEnumerable<string> SafeEnumerateDirs(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subs;
            try
            {
                subs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subs)
            {
                yield return sub;
                stack.Push(sub);
            }
        }
    }
}
