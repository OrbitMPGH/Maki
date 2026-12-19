using Maki.Core;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;

namespace Maki.Api.Services.Watermarks;

// Serves pages with aggregator stamps removed on the fly from WatermarkScanWorker's hits; the archive is never modified.
public sealed class WatermarkPages(
    IServiceScopeFactory scopes, IAppSettings settings, ILogger<WatermarkPages> logger) : IHostedService
{
    public const int Quality = 92;
    public const int WebpEffort = 2;

    public readonly record struct Hit(int StampId, int X, int Y);

    public sealed record FileHits(long FileSize, long Scanned, IReadOnlyDictionary<int, Hit[]> Pages)
    {
        public string Suffix => string.Create(CultureInfo.InvariantCulture, $"-w{Scanned:x}");
    }

    public readonly record struct Cleaned(byte[] Bytes, string ContentType);

    private volatile bool _enabled;
    private volatile ConcurrentDictionary<int, FileHits> _files = new();
    private readonly ConcurrentDictionary<int, WatermarkTemplate?> _templates = new();
    private readonly IdleStamp _served = new();

    public bool Enabled => _enabled;
    public int MarkedFiles => _files.Count;
    internal int CachedTemplates => _templates.Count;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _enabled = await settings.GetAsync(SettingKeys.WatermarkRemoval, cancellationToken) == "true";
            await ReloadAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not load the watermark positions; pages are served as they are");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public void SetEnabled(bool enabled) => _enabled = enabled;

    public async Task ReloadAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var rows = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.Version == WatermarkScanWorker.Version && r.Hits != "")
            .ToListAsync(ct);
        var files = new ConcurrentDictionary<int, FileHits>();
        foreach (var row in rows)
            if (Parse(row) is { } hits) files[row.ChapterFileId] = hits;
        _files = files;
    }

    public void Update(WatermarkScan row)
    {
        if (row.Version == WatermarkScanWorker.Version && Parse(row) is { } hits)
            _files[row.ChapterFileId] = hits;
        else
            _files.TryRemove(row.ChapterFileId, out _);
    }

    public void Forget(IEnumerable<int> chapterFileIds)
    {
        foreach (var id in chapterFileIds) _files.TryRemove(id, out _);
    }

    public void ForgetTemplates() => _templates.Clear();

    public bool ForgetTemplatesIfIdle(TimeSpan idleFor)
    {
        if (_templates.IsEmpty || _served.Idle < idleFor) return false;
        _templates.Clear();
        return true;
    }

    private static FileHits? Parse(WatermarkScan row)
    {
        var pages = new Dictionary<int, List<Hit>>();
        foreach (var entry in row.Hits.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(':');
            if (parts.Length != 4
                || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out var page)
                || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out var stamp)
                || !int.TryParse(parts[2], CultureInfo.InvariantCulture, out var x)
                || !int.TryParse(parts[3], CultureInfo.InvariantCulture, out var y))
                continue;

            if (!pages.TryGetValue(page, out var list)) pages[page] = list = [];
            list.Add(new Hit(stamp, x, y));
        }

        return pages.Count == 0
            ? null
            : new FileHits(row.FileSize, new DateTimeOffset(DateTime.SpecifyKind(row.ScannedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                pages.ToDictionary(p => p.Key, p => p.Value.ToArray()));
    }

    public static string Format(IEnumerable<(int Page, Hit Hit)> hits) =>
        string.Join(';', hits.Select(h => string.Create(CultureInfo.InvariantCulture, $"{h.Page}:{h.Hit.StampId}:{h.Hit.X}:{h.Hit.Y}")));

    public FileHits? Current(int chapterFileId, long fileSize) =>
        _enabled && _files.TryGetValue(chapterFileId, out var f) && f.FileSize == fileSize ? f : null;

    public string Suffix(int chapterFileId, long fileSize) => Current(chapterFileId, fileSize)?.Suffix ?? string.Empty;

    public bool Applies(int chapterFileId, long fileSize, int absIndex) =>
        Current(chapterFileId, fileSize)?.Pages.ContainsKey(absIndex) == true;

    public Task<Cleaned?> CleanAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<Cleaned?>(null);

    public Task<Cleaned?> CleanAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct) =>
        RunCleanAsync<Cleaned?>(file, chapterFileId, absIndex, page, t => CleanEncoded(page, t), toNative: false, ct);

    public Task<NativeRaster?> CleanToNativeAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanToNativeAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<NativeRaster?>(null);

    public Task<NativeRaster?> CleanToNativeAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct) =>
        RunCleanAsync<NativeRaster?>(file, chapterFileId, absIndex, page, t => CleanNative(page, t, autoRotate: true), toNative: true, ct);

    private async Task<T> RunCleanAsync<T>(
        FileHits file, int chapterFileId, int absIndex, byte[] page,
        Func<List<(WatermarkTemplate Template, Hit Hit)>, T> clean, bool toNative, CancellationToken ct)
    {
        var templates = await LoadTemplatesAsync(file, absIndex, ct);
        // Pages with alpha would lose transparency; the scan never marks them.
        if (templates is null || Raster.TryNonJxlShape(page) is not { Bands: 1 or 3 } shape)
            return default!;

        try
        {
            return await ImageWorkGate.RunAsync(() => Task.FromResult(clean(templates)), ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (toNative)
                logger.LogWarning(e, "Could not clean page {Page} of chapter file {File} to native raster", absIndex, chapterFileId);
            else
                logger.LogWarning(e, "Could not clean page {Page} of chapter file {File}; serving it as it is", absIndex, chapterFileId);
            return default!;
        }
    }

    private async Task<List<(WatermarkTemplate Template, Hit Hit)>?> LoadTemplatesAsync(FileHits file, int absIndex, CancellationToken ct)
    {
        if (!file.Pages.TryGetValue(absIndex, out var hits)) return null;
        var templates = new List<(WatermarkTemplate Template, Hit Hit)>(hits.Length);
        foreach (var hit in hits)
            if (await TemplateAsync(hit.StampId, ct) is { } t) templates.Add((t, hit));
        return templates.Count == 0 ? null : templates;
    }

    private static Cleaned? CleanEncoded(byte[] page, List<(WatermarkTemplate Template, Hit Hit)> hits)
    {
        var items = new (WatermarkTemplate Template, int X, int Y)[hits.Count];
        for (var i = 0; i < hits.Count; i++) items[i] = (hits[i].Template, hits[i].Hit.X, hits[i].Hit.Y);
        return Raster.CleanWatermarksEncoded(page, items, Quality, WebpEffort) is { } cleaned
            ? new Cleaned(cleaned.Bytes, cleaned.ContentType) : null;
    }

    private static NativeRaster? CleanNative(byte[] page, List<(WatermarkTemplate Template, Hit Hit)> hits, bool autoRotate)
    {
        var raster = Raster.DecodeNative(page, out var orientation);
        try
        {
            var changed = false;
            foreach (var (t, h) in hits)
                if (raster.Width == t.PageWidth)
                    changed |= WatermarkRemover.Remove(raster.WritableSpan, raster.Width, raster.Height, t, h.X, h.Y);

            if (!changed) { raster.Dispose(); return null; }

            if (autoRotate && orientation is >= 2 and <= 8)
            {
                var upright = Raster.ApplyOrientation(raster, orientation);
                if (!ReferenceEquals(upright, raster)) { raster.Dispose(); raster = upright; }
            }

            var result = raster;
            raster = null!;
            return result;
        }
        finally { raster?.Dispose(); }
    }

    private async Task<WatermarkTemplate?> TemplateAsync(int stampId, CancellationToken ct)
    {
        _served.Touch();
        if (_templates.TryGetValue(stampId, out var known)) return known;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var data = await db.WatermarkStamps.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.Id == stampId).Select(s => s.Template).FirstOrDefaultAsync(ct);
        var t = data is null ? null : WatermarkTemplate.Deserialize(data);
        _templates[stampId] = t;
        return t;
    }
}
