namespace Maki.Api.Tests;
public class CoverServiceStoreTests : IDisposable {
    private readonly TempDir _configDir = new();
    private readonly CoverService _covers;
    public CoverServiceStoreTests() { _covers = new CoverService(null!, new AppPaths(_configDir), new FakeAppSettings(), NullLogger<CoverService>.Instance); }
    public void Dispose() => _configDir.Dispose();
    private static MemoryStream AnimatedGif(int frames, Rgba first) {
        var strip = new Raster(600, 800 * frames, bands: 3);
        for (var i = 0; i < frames; i++) { var colour = i == 0 ? first : new Rgba((byte)(i * 20), 0, 0); for (var y = 0; y < 800; y++) for (var x = 0; x < 600; x++) strip[x, i * 800 + y] = colour; }
        using var image = NetVips.Image.NewFromMemory(strip.Pixels, strip.Width, strip.Height, 3, NetVips.Enums.BandFormat.Uchar);
        using var srgb = image.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        using var paged = srgb.Mutate(m => m.Set(NetVips.GValue.GIntType, "page-height", 800));
        return new MemoryStream(paged.GifsaveBuffer());
    }
    [Fact] public async Task An_animated_upload_becomes_a_poster_from_its_first_frame() {
        await using var gif = AnimatedGif(6, new Rgba(0, 200, 0));
        var path = await _covers.StoreUploadedCoverAsync(5, gif);
        var poster = Raster.Decode(await File.ReadAllBytesAsync(path));
        Equal(ImageFormat.Jpeg, ImageCodec.IdentifyFile(path).Format);
        Equal(400, poster.Width);
        Equal(533, poster.Height);
        var pixel = poster[10, 10];
        True(pixel.G > 150 && pixel.R < 60, $"expected the green first frame, got {pixel}");
    }
    [Fact] public async Task Concurrent_uploads_for_one_series_do_not_collide_on_the_temp_file() {
        var uploads = Enumerable.Range(0, 8).Select(async i => { await using var gif = AnimatedGif(1, new Rgba((byte)(i * 30), 100, 100)); return await _covers.StoreUploadedCoverAsync(9, gif); });
        var paths = await WhenAll(uploads);
        All(paths, p => Equal(_covers.CoverPathFor(9), p));
        Equal(["cover-sm.jpg", "cover-sm.webp", "cover.jpg", "cover.webp"], Directory.GetFiles(GetDirectoryName(paths[0])!).Select(f => GetFileName(f)).Order());
    }
    [Fact] public async Task Storing_a_poster_also_writes_the_240_px_one() {
        await using var gif = AnimatedGif(1, new Rgba(0, 200, 0));
        await _covers.StoreUploadedCoverAsync(11, gif);
        var small = _covers.SmallCoverPathFor(11);
        Equal(ImageFormat.Jpeg, ImageCodec.IdentifyFile(small).Format);
        Equal(240, Raster.Decode(await File.ReadAllBytesAsync(small)).Width);
    }
    [Fact] public async Task A_cover_without_a_small_one_gets_it_made_on_first_request() {
        await using var gif = AnimatedGif(1, new Rgba(0, 200, 0));
        await _covers.StoreUploadedCoverAsync(12, gif);
        File.Delete(_covers.SmallCoverPathFor(12));
        var path = await _covers.EnsureSmallCoverAsync(12);
        Equal(_covers.SmallCoverPathFor(12), path);
        Equal(240, Raster.Decode(await File.ReadAllBytesAsync(path!)).Width);
    }
    [Fact] public async Task A_small_cover_older_than_its_poster_is_remade() {
        await using var gif = AnimatedGif(1, new Rgba(0, 200, 0));
        await _covers.StoreUploadedCoverAsync(13, gif);
        var small = _covers.SmallCoverPathFor(13);
        File.SetLastWriteTimeUtc(small, File.GetLastWriteTimeUtc(_covers.CoverPathFor(13)).AddMinutes(-5));
        var stale = File.GetLastWriteTimeUtc(small);
        await _covers.EnsureSmallCoverAsync(13);
        True(File.GetLastWriteTimeUtc(small) > stale);
    }
    [Fact] public async Task No_small_cover_exists_for_a_series_without_a_poster() { Null(await _covers.EnsureSmallCoverAsync(14)); }
}
