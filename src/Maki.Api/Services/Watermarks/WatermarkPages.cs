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
/// While the switch is on, every chapter file with a mark found is kept in memory (a few bytes a page), so the page URLs'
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

    /// <summary>Files whose marks by themselves are held at a time: the ones being read.</summary>
    private const int MostInks = 4;

    /// <summary>One file's current hits; read once per request, so its version and its cleaning agree.</summary>
    public sealed record FileHits(long FileSize, long Scanned, IReadOnlyDictionary<int, WatermarkHit[]> Pages)
    {
        public string Suffix => string.Create(CultureInfo.InvariantCulture, $"-w{Scanned:x}");
    }

    /// <summary>A cleaned page and its media type.</summary>
    public readonly record struct Cleaned(byte[] Bytes, string ContentType);

    private readonly Lock _inkSync = new();
    private readonly List<(int File, long Scanned, Task<List<WatermarkInk>> Inks)> _inks = [];
    private long _inksUsed;
    private volatile bool _enabled;
    private volatile ConcurrentDictionary<int, FileHits> _files = new();
    private readonly Lock _fileSync = new();
    private bool _loaded;

    /// <summary>Rows saved while <see cref="ReloadAsync"/> reads, which it may have read too early.</summary>
    private List<WatermarkScan>? _late;

    public bool Enabled => _enabled;

    /// <summary>Chapter files with a mark found, for the settings card.</summary>
    public int MarkedFiles => _files.Count;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _enabled = await settings.GetAsync(SettingKeys.WatermarkRemoval, cancellationToken) == "true";
            if (_enabled)
            {
                await ReloadAsync(cancellationToken);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not load the watermark positions; pages are served as they are");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Switching off lets go of everything held. Before switching on, <see cref="ReloadAsync"/> has to have read it again.</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_fileSync)
        {
            _enabled = enabled;
            if (enabled)
            {
                return;
            }

            _loaded = false;
            _files = new ConcurrentDictionary<int, FileHits>();
        }

        lock (_inkSync)
        {
            _inks.Clear();
        }
    }

    /// <summary>Reads every current row with a mark found.</summary>
    public async Task ReloadAsync(CancellationToken ct)
    {
        lock (_fileSync)
        {
            _late = [];
        }

        try
        {
            await ReadAllAsync(ct);
        }
        finally
        {
            lock (_fileSync)
            {
                _late = null;
            }
        }
    }

    private async Task ReadAllAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var rows = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.Version == WatermarkScanWorker.Version && r.Hits != "")
            .Select(r => new WatermarkScan { ChapterFileId = r.ChapterFileId, FileSize = r.FileSize, Hits = r.Hits, ScannedAtUtc = r.ScannedAtUtc })
            .ToListAsync(ct);
        var files = new ConcurrentDictionary<int, FileHits>();
        foreach (var row in rows)
        {
            if (Parse(row) is { } hits)
            {
                files[row.ChapterFileId] = hits;
            }
        }

        lock (_fileSync)
        {
            _late?.ForEach(row => Put(files, row));
            (_files, _loaded) = (files, true);
        }
    }

    /// <summary>Takes in a row the scan just wrote.</summary>
    public void Update(WatermarkScan row)
    {
        lock (_inkSync)
        {
            _inks.RemoveAll(i => i.File == row.ChapterFileId);
        }

        lock (_fileSync)
        {
            _late?.Add(row);
            if (_enabled || _loaded)
            {
                Put(_files, row);
            }
        }
    }

    private static void Put(ConcurrentDictionary<int, FileHits> files, WatermarkScan row)
    {
        if (row.Version == WatermarkScanWorker.Version && Parse(row) is { } hits)
        {
            files[row.ChapterFileId] = hits;
        }
        else
        {
            files.TryRemove(row.ChapterFileId, out _);
        }
    }

    private static FileHits? Parse(WatermarkScan row)
    {
        var hits = new List<WatermarkHit>();
        foreach (var entry in row.Hits.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(':');
            var n = new int[parts.Length];
            if (parts.Length is not (5 or 8 or 11) || !Enumerable.Range(0, n.Length).All(i => int.TryParse(parts[i], CultureInfo.InvariantCulture, out n[i])))
            {
                continue;
            }

            var box = new WatermarkBox(n[1], n[2], n[3], n[4]);
            hits.Add(n.Length == 5
                ? new WatermarkHit(n[0], box)
                : new WatermarkHit(n[0], box, n[5], n[6], n[7], Size: n.Length == 8 ? default : new WatermarkSize(n[8], n[9], n[10])));
        }

        return hits.Count == 0
            ? null
            : new FileHits(row.FileSize, row.ScannedAtUtc.Ticks, hits.GroupBy(h => h.Page).ToDictionary(g => g.Key, g => g.ToArray()));
    }

    /// <summary>The hits as they are stored (<see cref="WatermarkScan.Hits"/>).</summary>
    public static string Format(IEnumerable<WatermarkHit> hits) =>
        string.Join(';', hits.Select(h => string.Create(
            CultureInfo.InvariantCulture,
            $"{h.Page}:{h.Box.X}:{h.Box.Y}:{h.Box.Width}:{h.Box.Height}{(h.Mark < 0 ? "" : string.Create(CultureInfo.InvariantCulture, $":{h.Mark}:{h.X}:{h.Y}"))}{(h.Size.Same ? "" : string.Create(CultureInfo.InvariantCulture, $":{h.Size.Share}:{h.Size.QuarterX}:{h.Size.QuarterY}"))}")));

    /// <summary>A page's hits with the marks that are known by themselves.</summary>
    private async Task<List<WatermarkSpot>> SpotsAsync(FileHits file, int chapterFileId, WatermarkHit[] hits)
    {
        var inks = Array.Exists(hits, h => h.Mark >= 0) ? await InksAsync(chapterFileId, file.Scanned) : [];
        return [.. hits.Select(h => h.Mark >= 0 && h.Mark < inks.Count ? new WatermarkSpot(h.Box, inks[h.Mark].Resize(h.Size), h.X, h.Y) : new WatermarkSpot(h.Box))];
    }

    /// <summary>
    /// The marks of a file by themselves, held while its pages are read. The load runs to its end whatever
    /// happens to the request that started it, since other pages wait for it too.
    /// </summary>
    private Task<List<WatermarkInk>> InksAsync(int chapterFileId, long scanned)
    {
        lock (_inkSync)
        {
            _inksUsed = Environment.TickCount64;
            var at = _inks.FindIndex(i => i.File == chapterFileId && i.Scanned == scanned && !i.Inks.IsFaulted);
            var entry = at >= 0 ? _inks[at] : (chapterFileId, scanned, Task.Run(() => LoadInksAsync(chapterFileId, scanned)));
            _inks.RemoveAll(i => i.File == chapterFileId);
            _inks.Add(entry);
            if (_inks.Count > MostInks)
            {
                _inks.RemoveAt(0);
            }

            return entry.Item3;
        }
    }

    /// <summary>Drops the marks held for pages nobody has read for <paramref name="idleFor"/>. True when there were any.</summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        lock (_inkSync)
        {
            if (_inks.Count == 0 || Environment.TickCount64 - _inksUsed < idleFor.TotalMilliseconds)
            {
                return false;
            }

            _inks.Clear();
            return true;
        }
    }

    private async Task<List<WatermarkInk>> LoadInksAsync(int chapterFileId, long scanned)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var row = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.ChapterFileId == chapterFileId)
            .Select(r => new { r.Inks, r.ScannedAtUtc })
            .FirstOrDefaultAsync(CancellationToken.None);

        // Scanned again since: the numbers in the hits may name other marks now, and the page would not be the one its ETag names.
        return row?.Inks is { } packed && row.ScannedAtUtc.Ticks == scanned
            ? WatermarkInk.Unpack(packed)
            : throw new InvalidOperationException("The file was searched again since the page was asked for");
    }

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
        CleanAsync<Cleaned?>(file, chapterFileId, absIndex, page, (spots, height) => CleanEncoded(page, spots, height), ct);

    /// <summary>
    /// The page decoded to an upright 3-band 8-bit sRGB <see cref="NativeRaster"/> with its marks
    /// taken out, or null when it has none, the switch is off, or it could not be cleaned (the caller
    /// then decodes the source bytes as they are). Caller owns and must dispose the returned raster.
    /// </summary>
    public Task<NativeRaster?> CleanToNativeAsync(int chapterFileId, long fileSize, int absIndex, byte[] page, CancellationToken ct) =>
        Current(chapterFileId, fileSize) is { } file ? CleanToNativeAsync(file, chapterFileId, absIndex, page, ct) : Task.FromResult<NativeRaster?>(null);

    /// <summary>As above, against hits read earlier in the same request.</summary>
    public Task<NativeRaster?> CleanToNativeAsync(FileHits file, int chapterFileId, int absIndex, byte[] page, CancellationToken ct) =>
        CleanAsync(file, chapterFileId, absIndex, page, (spots, _) => CleanNative(page, spots), ct);

    private async Task<T?> CleanAsync<T>(FileHits file, int chapterFileId, int absIndex, byte[] page, Func<List<WatermarkSpot>, int, T?> clean, CancellationToken ct)
    {
        // A page with transparency would lose it; the scan never marks one.
        if (!file.Pages.TryGetValue(absIndex, out var hits) || Raster.TryPageShape(page) is not { Bands: 1 or 3 } shape)
        {
            return default;
        }

        try
        {
            var spots = await SpotsAsync(file, chapterFileId, hits);
            return await ImageWorkGate.RunAsync(
                () => Task.FromResult(clean(spots, shape.Height)), ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not clean page {Page} of chapter file {File}; serving it as it is", absIndex, chapterFileId);
            return default;
        }
    }

    private Cleaned? CleanEncoded(byte[] page, List<WatermarkSpot> spots, int height)
    {
        var bands = spots.Select(s => (s.Box.Y - WatermarkNet.Context, s.Box.Bottom + WatermarkNet.Context));
        var whole = true;
        return Raster.EditBandsEncoded(page, bands, (rows, top) => Restore(rows, top, height, spots, ref whole), Quality, WebpEffort) is { } cleaned && whole
            ? new Cleaned(cleaned.Bytes, cleaned.ContentType)
            : null;
    }

    /// <summary>
    /// Takes out the marks that lie wholly in these rows of the page, which start at <paramref name="top"/>.
    /// <paramref name="whole"/> goes false when they could not all be taken out.
    /// </summary>
    private bool Restore(NativeRaster rows, int top, int pageHeight, List<WatermarkSpot> spots, ref bool whole)
    {
        var here = spots.Where(s => s.Box.Y >= top && s.Box.Bottom <= top + rows.Height)
            .Select(s => s with { Box = s.Box with { Y = s.Box.Y - top }, Y = s.Y - top }).ToList();
        if (here.Count == 0)
        {
            return false;
        }

        var restored = net.Restore(rows.WritableSpan, rows.Width, rows.Height, here, pageHeight);
        whole &= restored;
        return restored;
    }

    private NativeRaster? CleanNative(byte[] page, List<WatermarkSpot> spots)
    {
        var raster = Raster.DecodeNative(page, out var orientation);
        try
        {
            var whole = true;
            if (!Restore(raster, 0, raster.Height, spots, ref whole))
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
