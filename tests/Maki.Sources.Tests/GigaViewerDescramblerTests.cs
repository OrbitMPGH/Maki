using Maki.Sources.GigaViewer; using Maki.Core.Images;
namespace Maki.Sources.Tests;
public class GigaViewerDescramblerTests {
    private const int Width = 128;
    private const int Height = 96;
    private const int BlockWidth = 32;
    private const int BlockHeight = 24;
    [Fact] public void Descramble_MapsTheScrambledGridBackToTheOriginalLayout() {
        var colors = BuildDistinctColors(); var original = BuildGrid(colors, blockAt: i => (i % 4, i / 4)); var scrambled = BuildGrid(colors, blockAt: i => (i / 4, i % 4)); var result = GigaViewerDescrambler.Descramble(scrambled);
        AssertPixelsEqual(original, result); AssertBlockColor(result, colors[1], col: 1, row: 0); AssertBlockColor(result, colors[4], col: 0, row: 1); Assert.False(PixelsEqual(original, scrambled));
    }
    [Fact] public void Descramble_LeavesTheMarginOutsideTheBlockGridUntouched() {
        var source = new Raster(100, 64); var blue = new Rgba(100, 149, 237); var crimson = new Rgba(220, 20, 60);
        for (var y = 0; y < 64; y++) {
            for (var x = 0; x < 100; x++) { source[x, y] = x >= 96 ? crimson : blue; }
        }
        var result = GigaViewerDescrambler.Descramble(source);
        for (var y = 0; y < 64; y++) {
            for (var x = 96; x < 100; x++) { Assert.Equal(source[x, y], result[x, y]); }
        }
    }
    [Fact] public void Descramble_ReturnsBytesUntouchedWhenTooSmallForAGrid() {
        var tiny = new Raster(16, 16); var yellow = new Rgba(255, 255, 0);
        for (var y = 0; y < 16; y++) {
            for (var x = 0; x < 16; x++) { tiny[x, y] = yellow; }
        }
        var bytes = tiny.EncodePng(); var result = GigaViewerDescrambler.Descramble(bytes); Assert.Equal(bytes, result);
    }
    [Fact] public void Descramble_bytes_matches_managed_reference_byte_for_byte_including_margins() {
        var source = new Raster(140, 108, bands: 3);
        for (var y = 0; y < source.Height; y++) {
            for (var x = 0; x < source.Width; x++) { source[x, y] = new Rgba((byte)((x * 7 + y) % 256), (byte)((y * 5 + x) % 256), (byte)((x ^ y) % 256)); }
        }
        var encodedInput = source.EncodePng(); var expected = GigaViewerDescrambler.Descramble(Raster.Decode(encodedInput, bands: 3)).EncodeJpeg(90); var actual = GigaViewerDescrambler.Descramble(encodedInput);
        Assert.Equal(expected, actual);
    }
    private static Rgba[] BuildDistinctColors() => Enumerable.Range(0, 16).Select(i => new Rgba((byte)(i * 16), (byte)(255 - i * 16), (byte)(i * 8 + 4), 255)).ToArray();
    private static Raster BuildGrid(Rgba[] colors, Func<int, (int Col, int Row)> blockAt) {
        var image = new Raster(Width, Height);
        for (var i = 0; i < 16; i++) {
            var (col, row) = blockAt(i); var blockX = col * BlockWidth; var blockY = row * BlockHeight;
            for (var y = 0; y < BlockHeight; y++) {
                for (var x = 0; x < BlockWidth; x++) { image[blockX + x, blockY + y] = colors[i]; }
            }
        }
        return image;
    }
    private static void AssertBlockColor(Raster image, Rgba expected, int col, int row) { var x = col * BlockWidth + BlockWidth / 2; var y = row * BlockHeight + BlockHeight / 2; Assert.Equal(expected, image[x, y]); }
    private static void AssertPixelsEqual(Raster a, Raster b) {
        Assert.Equal(a.Width, b.Width); Assert.Equal(a.Height, b.Height);
        for (var y = 0; y < a.Height; y++) {
            for (var x = 0; x < a.Width; x++) { Assert.Equal(a[x, y], b[x, y]); }
        }
    }
    private static bool PixelsEqual(Raster a, Raster b) {
        for (var y = 0; y < a.Height; y++) {
            for (var x = 0; x < a.Width; x++) {
                if (a[x, y] != b[x, y]) { return false; }
            }
        }
        return true;
    }
}
