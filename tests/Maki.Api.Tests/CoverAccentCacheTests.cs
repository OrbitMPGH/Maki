namespace Maki.Api.Tests;
public sealed class CoverAccentCacheTests : IDisposable {
    private readonly TempDir _root = new();
    private readonly CoverService _covers;
    private readonly CoverAccentCache _accents;
    public CoverAccentCacheTests() { _covers = new CoverService(null!, new AppPaths(_root), new FakeAppSettings(), NullLogger<CoverService>.Instance); _accents = new CoverAccentCache(_covers, NullLogger<CoverAccentCache>.Instance); }
    public void Dispose() => _root.Dispose();
    private void WriteRedCover(int seriesId) { var path = _covers.CoverPathFor(seriesId); Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllBytes(path, new Raster(60, 84, new Rgba(190, 28, 46), bands: 3).EncodeJpeg(90)); }
    [Fact] public async Task TheBackgroundPassDropsEachPosterItReadAndALookupKeepsIt() {
        WriteRedCover(7);
        WriteRedCover(8);
        var dropped = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var accents = new CoverAccentCache(_covers, NullLogger<CoverAccentCache>.Instance) { DropCache = dropped.Enqueue };
        NotNull(accents.AccentFor(8));
        Empty(dropped);
        Null(accents.CachedAccentFor(7));
        for (var i = 0; i < 100 && accents.CachedAccentFor(7) is null; i++) { await Task.Delay(50); }
        NotNull(accents.CachedAccentFor(7));
        Equal([_covers.CoverPathFor(7)], dropped);
        NotNull(accents.CachedAccentFor(8));
        Equal([_covers.CoverPathFor(7)], dropped);
    }
    [Fact] public void DeleteCover_evicts_cached_accent() { WriteRedCover(19); var first = _accents.AccentFor(19); NotNull(first); Equal(first, _accents.CachedAccentFor(19)); _covers.DeleteCover(19); Null(_accents.CachedAccentFor(19)); Null(_accents.AccentFor(19)); }
}
