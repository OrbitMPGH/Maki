using System.Text.RegularExpressions;

namespace Maki.Api.Services.Upscaling;

public sealed partial class UpscaleCache(AppPaths paths, IAppSettings settings, ILogger<UpscaleCache> logger)
{
    private static readonly TimeSpan TmpGrace = TimeSpan.FromHours(1);
    private static readonly string[] Extensions = ["webp", "jxl", "jpg"];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _index = new(StringComparer.Ordinal);
    private HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _trim = new(1, 1);
    private long _bytes;
    private Task? _seeding;

    // Bump with FileName() regex and frontend ENHANCE_GENERATION when output changes.
    internal const string Generation = "g8";

    [GeneratedRegex(@"^(\d+)-(\d+)(?:-w[0-9a-f]+)?-(\d+)\.([a-z0-9-]+)\.g8\.(webp|jxl|jpg)$")]
    internal static partial Regex FileName();

    public string Root { get; } = Path.GetFullPath(Path.Combine(paths.CacheDir, "upscale"));
    internal long? CapBytesOverride { get; set; }
    internal Func<bool> JpegXlReadable { get; set; } = () => Maki.Core.Images.JpegXl.IsAvailable;

    public string PathFor(UpscaleWorkKey key, string extension) => $"{Stem(key)}.{extension}";

    private string Stem(UpscaleWorkKey key) => Path.Combine(
        Root, key.ChapterFileId.ToString(CultureInfo.InvariantCulture),
        $"{key.ArchiveVersion}{key.Marks}-{key.AbsIndex.ToString(CultureInfo.InvariantCulture)}.{key.Model}.{Generation}");

    private bool IsHeld(string path) => _held.Contains(path[..path.LastIndexOf('.')]);

    public void Hold(IEnumerable<UpscaleWorkKey> keys)
    {
        var held = keys.Select(Stem).ToHashSet(StringComparer.Ordinal);
        lock (_gate) _held = held;
    }

    public long? SizeOf(UpscaleWorkKey key)
    {
        var stem = Stem(key);
        lock (_gate)
            foreach (var ext in Extensions)
                if (_index.TryGetValue($"{stem}.{ext}", out var entry)) return entry.Bytes;
        return null;
    }

    public (long Bytes, int Files, long AveragePage) HeldStats()
    {
        lock (_gate)
        {
            long bytes = 0;
            var files = 0;
            foreach (var (path, entry) in _index)
            {
                if (IsHeld(path)) { bytes += entry.Bytes; files++; }
            }
            return (bytes, files, _index.Count == 0 ? 0 : _bytes / _index.Count);
        }
    }

    public static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".webp" => "image/webp",
        ".jxl" => "image/jxl",
        _ => "image/jpeg"
    };

    public static bool IsJpegXl(string path) => path.EndsWith(".jxl", StringComparison.OrdinalIgnoreCase);

    public Task EnsureSeededAsync() { lock (_gate) return _seeding ??= Task.Run(Seed); }

    public string? TryGet(UpscaleWorkKey key)
    {
        foreach (var ext in Extensions)
        {
            if (ext == "jxl" && !JpegXlReadable()) continue;
            var path = PathFor(key, ext);
            if (File.Exists(path)) { Touch(path); return path; }
            Forget(path);
        }
        return null;
    }

    public void Discard(string path) => DeleteAndForget(path);

    public async Task<string> WriteAsync(UpscaleWorkKey key, byte[] bytes, string extension, CancellationToken ct)
    {
        if (extension is not ("webp" or "jxl" or "jpg"))
            throw new ArgumentOutOfRangeException(nameof(extension), extension, "webp, jxl or jpg");

        await EnsureSeededAsync();
        var path = PathFor(key, extension);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            try { File.Move(tmp, path, overwrite: true); }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException && File.Exists(path))
            {
                // File currently open on Windows; duplicate upscale produces identical bytes.
                File.Delete(tmp);
            }
        }
        catch { TryDeleteFile(tmp); throw; }

        var length = new FileInfo(path).Length;
        lock (_gate)
        {
            if (_index.Remove(path, out var previous)) _bytes -= previous.Bytes;
            _index[path] = new Entry(length, DateTime.UtcNow);
            _bytes += length;
        }

        await TrimAsync(path, ct);
        return path;
    }

    public Task EnforceCapAsync(CancellationToken ct) => TrimAsync(null, ct);

    public async Task ClearAsync(CancellationToken ct)
    {
        await EnsureSeededAsync();
        DeleteWhere(_ => true, ct);
    }

    public async Task RemoveModelAsync(string model, CancellationToken ct)
    {
        await EnsureSeededAsync();
        DeleteWhere(name => FileName().Match(name) is { Success: true } m && m.Groups[4].Value == model, ct);
    }

    public async Task RemoveFilesAsync(IReadOnlyCollection<int> chapterFileIds, CancellationToken ct)
    {
        await EnsureSeededAsync();
        foreach (var id in chapterFileIds)
        {
            if (ct.IsCancellationRequested) return;
            var dir = Path.Combine(Root, id.ToString(CultureInfo.InvariantCulture));
            if (Directory.Exists(dir)) ClearDir(dir);
        }
    }

    public (long Bytes, int Files) Stats() { lock (_gate) return (_bytes, _index.Count); }

    public async Task PruneAsync(IReadOnlyDictionary<int, long> sizeByFileId, CancellationToken ct)
    {
        await EnsureSeededAsync();
        if (!Directory.Exists(Root)) return;

        foreach (var dir in Directory.GetDirectories(Root))
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var name = Path.GetFileName(dir);
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var fileId)
                    || !sizeByFileId.TryGetValue(fileId, out var size))
                {
                    ClearDir(dir);
                    continue;
                }
                PruneDir(dir, size.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not clean upscale cache dir {Dir}", dir);
            }
        }

        await EnforceCapAsync(ct);
    }

    private void PruneDir(string dir, string currentSize)
    {
        var files = new List<(string Path, bool Sized, long Stamp)>();
        foreach (var file in Directory.GetFiles(dir))
        {
            var match = FileName().Match(Path.GetFileName(file));
            if (!match.Success)
            {
                if (!IsFreshTmp(file)) files.Add((file, false, -1));
                continue;
            }
            files.Add((file, match.Groups[1].Value == currentSize,
                long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) ? stamp : -1));
        }

        var newest = files.Where(f => f.Sized).Select(f => f.Stamp).DefaultIfEmpty(-1).Max();
        foreach (var (path, sized, stamp) in files)
            if (!sized || stamp != newest) DeleteAndForget(path);
    }

    private void ClearDir(string dir, Func<string, bool>? matches = null)
    {
        try
        {
            foreach (var file in Directory.GetFiles(dir))
                if (!IsFreshTmp(file) && (matches is null || matches(Path.GetFileName(file)))) DeleteAndForget(file);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not clean upscale cache dir {Dir}", dir);
        }
    }

    private static bool IsFreshTmp(string file) =>
        file.EndsWith(".tmp", StringComparison.Ordinal) && File.GetLastWriteTimeUtc(file) > DateTime.UtcNow - TmpGrace;

    private async Task TrimAsync(string? keep, CancellationToken ct)
    {
        var cap = CapBytesOverride ?? (await UpscaleOptions.LoadAsync(settings, ct)).CacheMb * 1024L * 1024L;
        await _trim.WaitAsync(ct);
        try
        {
            List<string> victims;
            long held;
            lock (_gate)
            {
                held = _index.Where(e => IsHeld(e.Key)).Sum(e => e.Value.Bytes);
                if (_bytes - held <= cap) return;
                victims = _index.Where(e => e.Key != keep && !IsHeld(e.Key))
                    .OrderBy(e => e.Value.LastAccessUtc).Select(e => e.Key).ToList();
            }

            foreach (var path in victims)
            {
                lock (_gate) if (_bytes - held <= cap) return;
                DeleteAndForget(path);
            }
        }
        finally { _trim.Release(); }
    }

    private void DeleteWhere(Func<string, bool> matches, CancellationToken ct)
    {
        if (!Directory.Exists(Root)) return;
        foreach (var dir in Directory.GetDirectories(Root))
        {
            if (ct.IsCancellationRequested) return;
            ClearDir(dir, matches);
        }
    }

    private void Seed()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (!FileName().IsMatch(file.Name)) continue;
                lock (_gate)
                    if (_index.TryAdd(file.FullName, new Entry(file.Length, file.LastWriteTimeUtc))) _bytes += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read the upscale cache at {Root}", Root);
        }
    }

    private void Touch(string path)
    {
        lock (_gate)
            if (_index.TryGetValue(path, out var entry)) { _index[path] = entry with { LastAccessUtc = DateTime.UtcNow }; return; }

        try
        {
            var length = new FileInfo(path).Length;
            lock (_gate)
                if (_index.TryAdd(path, new Entry(length, DateTime.UtcNow))) _bytes += length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Forget(string path)
    {
        lock (_gate) if (_index.Remove(path, out var entry)) _bytes -= entry.Bytes;
    }

    private void DeleteAndForget(string path) { if (TryDeleteFile(path)) Forget(path); }

    private bool TryDeleteFile(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete {Path}", path);
            return false;
        }
    }

    private readonly record struct Entry(long Bytes, DateTime LastAccessUtc);
}
