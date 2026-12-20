namespace Maki.Api.Tests;
public class ImageCacheRebuildUsableCoverTests : IDisposable {
    private readonly string _dir =
        Combine(GetTempPath(), "maki-usable-cover-" + Guid.NewGuid().ToString("N")[..8]);
    public ImageCacheRebuildUsableCoverTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);
    private string WriteJpeg() {
        var path = Combine(_dir, "cover.jpg");
        var rng = new Random(1);
        var image = new Raster(200, 300, bands: 3);
        for (var y = 0; y < image.Height; y++) {
            for (var x = 0; x < image.Width; x++) { image[x, y] = new Rgba((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)); }
        }
        File.WriteAllBytes(path, image.EncodeJpeg(90));
        return path;
    }
    [Fact] public void AWholeJpegIsUsable() => True(ImageCacheRebuildService.IsUsableCover(WriteJpeg()));
    [Fact] public void AMissingOrEmptyFileIsNotUsable() { False(ImageCacheRebuildService.IsUsableCover(Combine(_dir, "nope.jpg"))); var empty = Combine(_dir, "empty.jpg"); File.WriteAllBytes(empty, []); False(ImageCacheRebuildService.IsUsableCover(empty)); }
    [Fact] public void AJpegCutOffMidwayIsNotUsable() { var path = WriteJpeg(); var bytes = File.ReadAllBytes(path); File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]); False(ImageCacheRebuildService.IsUsableCover(path)); }
}
