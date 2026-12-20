using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Api.Services;

public sealed record SignInMosaic(byte[] Webp, string ETag);

public sealed class SignInMosaicService(IServiceScopeFactory scopes, IAppSettings settings, CoverService covers, ILogger<SignInMosaicService> logger) {
    internal const int Columns = 8;
    internal const int MaxCovers = Columns * 3;
    internal const int MinCovers = 8;
    internal const int TileWidth = 100;
    internal const int TileHeight = 150;
    internal const int Gap = 10;
    internal const double BlurSigma = 2.5;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SignInMosaic? _cached;
    private string? _failedEtag;
    public async Task<SignInMosaic?> GetAsync(CancellationToken ct) {
        if (await settings.GetAsync(SettingKeys.SignInCoverMosaic, ct) != "true") return null;
        List<int> ids;
        await using (var scope = scopes.CreateAsyncScope())
            ids = await PickAsync(scope.ServiceProvider.GetRequiredService<MakiDbContext>(), ct);
        var files = ids.Select(covers.CoverPathFor).Where(File.Exists).ToList();
        if (files.Count < MinCovers) return null;
        // The set of files and when each was last written: a new series, a removed one or a replaced
        // poster changes it, and nothing else should cost a re-render.
        var etag = Tag(files);
        if (_cached?.ETag == etag) return _cached;
        if (_failedEtag == etag) return null;
        await _gate.WaitAsync(ct);
        try {
            if (_cached?.ETag == etag) return _cached;
            if (_failedEtag == etag) return null;
            // Not cancellable: the gate is held until the render ends, so a dropped request cannot
            // leave a half-written cache or start a second render beside this one.
            var webp = await Task.Run(() => Render(files));
            if (webp is null) {
                _failedEtag = etag;
                logger.LogWarning("Too many sign-in cover mosaic covers could not be read; drawing nothing until the library changes");
                return null;
            }
            _cached = new SignInMosaic(webp, etag);
            return _cached;
        } catch (VipsException ex) {
            _failedEtag = etag;
            logger.LogWarning(ex, "Could not build the sign-in cover mosaic");
            return null;
        } finally { _gate.Release(); }
    }

    internal static Task<List<int>> PickAsync(MakiDbContext db, CancellationToken ct) =>
        db.Series.IgnoreQueryFilters()
            .Where(s => s.ContentRating == "safe" && s.CoverPath != null
                && !db.Users.Any(u => !u.AllRootFolders && !db.UserRootFolders.Any(g => g.UserId == u.Id && g.RootFolderId == s.RootFolderId)))
            .OrderByDescending(s => s.Added)
            .Select(s => s.Id)
            .Take(MaxCovers)
            .ToListAsync(ct);
    internal static byte[]? Render(IReadOnlyList<string> files, double blurSigma = BlurSigma) {
        var tiles = new List<VipsImage>(files.Count);
        try {
            foreach (var file in files) try { tiles.Add(Tile(file)); } catch (VipsException) { }
            if (tiles.Count < MinCovers) return null;
            using var grid = VipsImage.Arrayjoin([.. tiles], across: Columns, shim: Gap, background: [0, 0, 0, 0]);
            // Blurred premultiplied, or the transparent gaps bleed black into every cover's edge.
            using var premultiplied = grid.Premultiply();
            using var blurred = premultiplied.Gaussblur(blurSigma);
            using var straight = blurred.Unpremultiply();
            using var bytes = straight.Cast(Enums.BandFormat.Uchar);
            return bytes.WebpsaveBuffer(q: 65, keep: Enums.ForeignKeep.None);
        } finally { foreach (var tile in tiles) tile.Dispose(); }
    }

    private static VipsImage Tile(string file) {
        using var thumb = VipsImage.Thumbnail(file, TileWidth, height: TileHeight, size: Enums.Size.Both, crop: Enums.Interesting.Centre);
        using var srgb = thumb.Colourspace(Enums.Interpretation.Srgb);
        using var opaque = srgb.HasAlpha() ? srgb.Flatten(background: [0, 0, 0]) : srgb.Copy();
        using var withAlpha = opaque.Bandjoin(255);
        return withAlpha.CopyMemory();
    }

    private static string Tag(IEnumerable<string> files) {
        var key = string.Join('\n', files.Select(f => $"{f}|{File.GetLastWriteTimeUtc(f).Ticks}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
    }
}
