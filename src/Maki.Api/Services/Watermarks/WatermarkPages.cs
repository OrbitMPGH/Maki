using System.Collections.Concurrent;
using System.Globalization;
using Maki.Core;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.Watermarks;

/// <summary>
/// Serves pages with their aggregator stamps taken out, from what <see cref="WatermarkScanWorker"/>
/// found. The archive is never touched: a page with a stamp on it is decoded, cleaned and encoded again
/// as it is served, and the same cleaned bytes feed the upscaler.
/// <para>
/// Every chapter file with a stamp found is kept in memory (a few bytes a page), so the page URLs'
/// version (<see cref="Suffix"/>) is answered without a query. It changes when the switch flips or a file
/// is scanned again, so a browser never keeps a page from before.
/// </para>
/// </summary>
public sealed class WatermarkPages(
    IServiceScopeFactory scopes, IAppSettings settings, ILogger<WatermarkPages> logger) : IHostedService
{
    /// <summary>WebP quality a cleaned page is encoded at: one more lossy generation, kept close to invisible.</summary>
    public const int Quality = 92;

    /// <summary>WebP encoder effort for ephemeral cleaned pages: 2.3 to 2.9x faster than default 4.</summary>
    public const int WebpEffort = 2;

    public readonly record struct Hit(int StampId, int X, int Y);

    /// <summary>One file's current hits; read once per request, so its version and its cleaning agree.</summary>
    public sealed record FileHits(long FileSize, long Scanned, IReadOnlyDictionary<int, Hit[]> Pages)
    {
        public string Suffix => string.Create(CultureInfo.InvariantCulture, $"-w{Scanned:x}");
    }

    /// <summary>A cleaned page and its media type.</summary>
    public readonly record struct Cleaned(byte[] Bytes, string ContentType);

    private volatile bool _enabled;
    private volatile ConcurrentDictionary<int, FileHits> _files = new();
    private readonly ConcurrentDictionary<int, WatermarkTemplate?> _templates = new();
    private readonly IdleStamp _served = new();

    public bool Enabled => _enabled;

    /// <summary>Chapter files with a stamp found, for the settings card.</summary>
    public int MarkedFiles => _files.Count;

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

    /// <summary>Reads every current row with a stamp found.</summary>
    public async Task ReloadAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var rows = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.Version == WatermarkScanWorker.Version && r.Hits != "")
            .ToListAsync(ct);
        var files = new ConcurrentDictionary<int, FileHits>();
        foreach (var row in rows)
        {
            if (Parse(row) is { } hits)
            {
                files[row.ChapterFileId] = hits;
            }
        }

        _files = files;
    }

    /// <summary>Takes in a row the scan just wrote.</summary>
    public void Update(WatermarkScan row)
    {
        if (row.Version == WatermarkScanWorker.Version && Parse(row) is { } hits)
        {
            _files[row.ChapterFileId] = hits;
        }
        else
        {
            _files.TryRemove(row.ChapterFileId, out _);
        }
    }

    /// <summary>Drops these files' hits, after their scans were deleted to search them again.</summary>
    public void Forget(IEnumerable<int> chapterFileIds)
    {
        foreach (var id in chapterFileIds)
        {
            _files.TryRemove(id, out _);
        }
    }

    /// <summary>Drops cached templates, after the scan learned or replaced a series' stamps.</summary>
    public void ForgetTemplates() => _templates.Clear();

    /// <summary>Templates loaded now, for tests.</summary>
    internal int CachedTemplates => _templates.Count;

    /// <summary>
    /// Drops cached templates (about half a megabyte a stamp) once no page has been cleaned for
    /// <paramref name="idleFor"/>; the next cleaned page reads its stamps again. True when it dropped any.
    /// </summary>
    public bool ForgetTemplatesIfIdle(TimeSpan idleFor)
    {
        if (_templates.IsEmpty || _served.Idle < idleFor)
        {
            return false;
        }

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
            {
                continue;
            }

            if (!pages.TryGetValue(page, out var list))
            {
                pages[page] = list = [];
            }

            list.Add(new Hit(stamp, x, y));
        }

        return pages.Count == 0
            ? null
            : new FileHits(row.FileSize, new DateTimeOffset(DateTime.SpecifyKind(row.ScannedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                pages.ToDictionary(p => p.Key, p => p.Value.ToArray()));
    }

    public static string Format(IEnumerable<(int Page, Hit Hit)> hits) =>
        string.Join(';', hits.Select(h => string.Create(CultureInfo.InvariantCulture, $"{h.Page}:{h.Hit.StampId}:{h.Hit.X}:{h.Hit.Y}")));

    /// <summary>This file's hits while its pages are served cleaned, or null.</summary>
    public FileHits? Current(int chapterFileId, long fileSize) =>
        _enabled && _files.TryGetValue(chapterFileId, out var f) && f.FileSize == fileSize ? f : null;

    /// <summary>
    /// What a page URL's version gains while this file's pages are served cleaned: empty otherwise, so
    /// every other file keeps its URLs (and offline copies) as they were.
    /// </summary>
    public string Suffix(int chapterFileId, long fileSize) =>
        Current(chapterFileId, fileSize)?.Suffix ?? string.Empty;

    /// <summary>Whether a page of this file has a stamp to take out right now.</summary>
    public bool Applies(int chapterFileId, long fileSize, int absIndex) =>
        Current(chapterFileId, fileSize)?.Pages.ContainsKey(absIndex) == true;

    /// <summary>
    /// The page with its stamps taken out, or null when it has none, the switch is off, or it could not
    /// be cleaned (the caller then serves it as it is).
    /// </summary>
    public Task<Cleaned?> CleanAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<Cleaned?>(null);

    /// <summary>As above, against hits read earlier in the same request.</summary>
    public async Task<Cleaned?> CleanAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct)
    {
        var templates = await LoadTemplatesAsync(file, absIndex, ct);
        if (templates is null)
        {
            return null;
        }

        // A page with transparency would lose it; the scan never marks one.
        if (Raster.TryNonJxlShape(page) is not { Bands: 1 or 3 } shape)
        {
            return null;
        }

        try
        {
            return await ImageWorkGate.RunAsync(
                () => Task.FromResult(CleanEncoded(page, templates)),
                ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not clean page {Page} of chapter file {File}; serving it as it is", absIndex, chapterFileId);
            return null;
        }
    }

    /// <summary>
    /// The page decoded to an upright 3-band 8-bit sRGB <see cref="NativeRaster"/> with its stamps
    /// taken out, or null when it has none, the switch is off, or it could not be cleaned (the caller
    /// then decodes the source bytes as they are). Caller owns and must dispose the returned raster.
    /// </summary>
    public Task<NativeRaster?> CleanToNativeAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanToNativeAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<NativeRaster?>(null);

    /// <summary>As above, against hits read earlier in the same request.</summary>
    public async Task<NativeRaster?> CleanToNativeAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct)
    {
        var templates = await LoadTemplatesAsync(file, absIndex, ct);
        if (templates is null)
        {
            return null;
        }

        if (Raster.TryNonJxlShape(page) is not { Bands: 1 or 3 } shape)
        {
            return null;
        }

        try
        {
            return await ImageWorkGate.RunAsync(
                () => Task.FromResult(CleanNative(page, templates, autoRotate: true)),
                ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not clean page {Page} of chapter file {File} to native raster", absIndex, chapterFileId);
            return null;
        }
    }

    private async Task<List<(WatermarkTemplate Template, Hit Hit)>?> LoadTemplatesAsync(FileHits file, int absIndex, CancellationToken ct)
    {
        if (!file.Pages.TryGetValue(absIndex, out var hits))
        {
            return null;
        }

        var templates = new List<(WatermarkTemplate Template, Hit Hit)>(hits.Length);
        foreach (var hit in hits)
        {
            if (await TemplateAsync(hit.StampId, ct) is { } t)
            {
                templates.Add((t, hit));
            }
        }

        return templates.Count == 0 ? null : templates;
    }

    private static Cleaned? CleanEncoded(byte[] page, List<(WatermarkTemplate Template, Hit Hit)> hits)
    {
        var items = new (WatermarkTemplate Template, int X, int Y)[hits.Count];
        for (var i = 0; i < hits.Count; i++)
        {
            items[i] = (hits[i].Template, hits[i].Hit.X, hits[i].Hit.Y);
        }

        return Raster.CleanWatermarksEncoded(page, items, Quality, WebpEffort) is { } cleaned
            ? new Cleaned(cleaned.Bytes, cleaned.ContentType)
            : null;
    }

    private static NativeRaster? CleanNative(byte[] page, List<(WatermarkTemplate Template, Hit Hit)> hits, bool autoRotate)
    {
        var raster = Raster.DecodeNative(page, out var orientation);
        try
        {
            var changed = false;
            foreach (var (t, h) in hits)
            {
                if (raster.Width == t.PageWidth)
                {
                    changed |= WatermarkRemover.Remove(raster.WritableSpan, raster.Width, raster.Height, t, h.X, h.Y);
                }
            }

            if (!changed)
            {
                raster.Dispose();
                return null;
            }

            if (autoRotate && orientation is >= 2 and <= 8)
            {
                var upright = Raster.ApplyOrientation(raster, orientation);
                if (!ReferenceEquals(upright, raster))
                {
                    raster.Dispose();
                    raster = upright;
                }
            }

            var result = raster;
            raster = null!;
            return result;
        }
        finally
        {
            raster?.Dispose();
        }
    }

    private async Task<WatermarkTemplate?> TemplateAsync(int stampId, CancellationToken ct)
    {
        _served.Touch();
        if (_templates.TryGetValue(stampId, out var known))
        {
            return known;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var data = await db.WatermarkStamps.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.Id == stampId)
            .Select(s => s.Template)
            .FirstOrDefaultAsync(ct);
        var t = data is null ? null : WatermarkTemplate.Deserialize(data);
        _templates[stampId] = t;
        return t;
    }
}
