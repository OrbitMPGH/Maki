using System.Collections.Concurrent;
using System.Globalization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.Watermarks;

/// <summary>
/// Serves pages with the marks sites put on them taken out, from what <see cref="WatermarkScanWorker"/>
/// found. The archive is never touched: a page with a mark on it is decoded, cleaned and encoded again
/// as it is served, and the same cleaned bytes feed the upscaler.
/// <para>
/// Every chapter file with a mark found is kept in memory (a few bytes a page), so the page URLs'
/// version (<see cref="Suffix"/>) is answered without a query. It changes when the switch flips or a file
/// is scanned again, so a browser never keeps a page from before.
/// </para>
/// </summary>
public sealed class WatermarkPages(
    IServiceScopeFactory scopes, IAppSettings settings, IWatermarkNet net, ILogger<WatermarkPages> logger) : IHostedService
{
    /// <summary>WebP quality a cleaned page is encoded at: one more lossy generation, kept close to invisible.</summary>
    public const int Quality = 92;

    /// <summary>WebP encoder effort for ephemeral cleaned pages: 2.3 to 2.9x faster than default 4.</summary>
    public const int WebpEffort = 2;

    /// <summary>One file's current hits; read once per request, so its version and its cleaning agree.</summary>
    public sealed record FileHits(long FileSize, long Scanned, IReadOnlyDictionary<int, WatermarkBox[]> Pages)
    {
        public string Suffix => string.Create(CultureInfo.InvariantCulture, $"-w{Scanned:x}");
    }

    /// <summary>A cleaned page and its media type.</summary>
    public readonly record struct Cleaned(byte[] Bytes, string ContentType);

    private volatile bool _enabled;
    private volatile ConcurrentDictionary<int, FileHits> _files = new();

    public bool Enabled => _enabled;

    /// <summary>Chapter files with a mark found, for the settings card.</summary>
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

    /// <summary>Reads every current row with a mark found.</summary>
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

    private static FileHits? Parse(WatermarkScan row)
    {
        var pages = new Dictionary<int, List<WatermarkBox>>();
        foreach (var entry in row.Hits.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(':');
            if (parts.Length != 5
                || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out var page)
                || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out var x)
                || !int.TryParse(parts[2], CultureInfo.InvariantCulture, out var y)
                || !int.TryParse(parts[3], CultureInfo.InvariantCulture, out var width)
                || !int.TryParse(parts[4], CultureInfo.InvariantCulture, out var height))
            {
                continue;
            }

            if (!pages.TryGetValue(page, out var list))
            {
                pages[page] = list = [];
            }

            list.Add(new WatermarkBox(x, y, width, height));
        }

        return pages.Count == 0
            ? null
            : new FileHits(row.FileSize, new DateTimeOffset(DateTime.SpecifyKind(row.ScannedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                pages.ToDictionary(p => p.Key, p => p.Value.ToArray()));
    }

    public static string Format(IEnumerable<(int Page, WatermarkBox Box)> hits) =>
        string.Join(';', hits.Select(h => string.Create(CultureInfo.InvariantCulture, $"{h.Page}:{h.Box.X}:{h.Box.Y}:{h.Box.Width}:{h.Box.Height}")));

    /// <summary>This file's hits while its pages are served cleaned, or null.</summary>
    public FileHits? Current(int chapterFileId, long fileSize) =>
        _enabled && _files.TryGetValue(chapterFileId, out var f) && f.FileSize == fileSize ? f : null;

    /// <summary>
    /// What a page URL's version gains while this file's pages are served cleaned: empty otherwise, so
    /// every other file keeps its URLs (and offline copies) as they were.
    /// </summary>
    public string Suffix(int chapterFileId, long fileSize) =>
        Current(chapterFileId, fileSize)?.Suffix ?? string.Empty;

    /// <summary>Whether a page of this file has a mark to take out right now.</summary>
    public bool Applies(int chapterFileId, long fileSize, int absIndex) =>
        Current(chapterFileId, fileSize)?.Pages.ContainsKey(absIndex) == true;

    /// <summary>
    /// The page with its marks taken out, or null when it has none, the switch is off, or it could not
    /// be cleaned (the caller then serves it as it is).
    /// </summary>
    public Task<Cleaned?> CleanAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<Cleaned?>(null);

    /// <summary>As above, against hits read earlier in the same request.</summary>
    public Task<Cleaned?> CleanAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct) =>
        CleanAsync<Cleaned?>(file, chapterFileId, absIndex, page, boxes => CleanEncoded(page, boxes), ct);

    /// <summary>
    /// The page decoded to an upright 3-band 8-bit sRGB <see cref="NativeRaster"/> with its marks
    /// taken out, or null when it has none, the switch is off, or it could not be cleaned (the caller
    /// then decodes the source bytes as they are). Caller owns and must dispose the returned raster.
    /// </summary>
    public Task<NativeRaster?> CleanToNativeAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanToNativeAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<NativeRaster?>(null);

    /// <summary>As above, against hits read earlier in the same request.</summary>
    public Task<NativeRaster?> CleanToNativeAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct) =>
        CleanAsync(file, chapterFileId, absIndex, page, boxes => CleanNative(page, boxes), ct);

    private async Task<T?> CleanAsync<T>(FileHits file, int chapterFileId, int absIndex, byte[] page, Func<WatermarkBox[], T?> clean, CancellationToken ct)
    {
        // A page with transparency would lose it; the scan never marks one.
        if (!file.Pages.TryGetValue(absIndex, out var boxes) || Raster.TryPageShape(page) is not { Bands: 1 or 3 } shape)
        {
            return default;
        }

        try
        {
            return await ImageWorkGate.RunAsync(
                () => Task.FromResult(clean(boxes)), ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not clean page {Page} of chapter file {File}; serving it as it is", absIndex, chapterFileId);
            return default;
        }
    }

    private Cleaned? CleanEncoded(byte[] page, WatermarkBox[] boxes)
    {
        var bands = boxes.Select(b => (b.Y - WatermarkNet.Context, b.Bottom + WatermarkNet.Context));
        return Raster.EditBandsEncoded(page, bands, (rows, top) => Restore(rows, top, boxes), Quality, WebpEffort) is { } cleaned
            ? new Cleaned(cleaned.Bytes, cleaned.ContentType)
            : null;
    }

    /// <summary>Takes out the marks that lie wholly in these rows of the page, which start at <paramref name="top"/>.</summary>
    private bool Restore(NativeRaster rows, int top, WatermarkBox[] boxes)
    {
        var here = boxes.Where(b => b.Y >= top && b.Bottom <= top + rows.Height).Select(b => b with { Y = b.Y - top }).ToList();
        return here.Count > 0 && net.Restore(rows.WritableSpan, rows.Width, rows.Height, here);
    }

    private NativeRaster? CleanNative(byte[] page, WatermarkBox[] boxes)
    {
        var raster = Raster.DecodeNative(page, out var orientation);
        try
        {
            if (!Restore(raster, 0, boxes))
            {
                raster.Dispose();
                return null;
            }

            var upright = Raster.ApplyOrientation(raster, orientation);
            if (!ReferenceEquals(upright, raster))
            {
                raster.Dispose();
            }

            return upright;
        }
        catch
        {
            raster.Dispose();
            throw;
        }
    }
}
