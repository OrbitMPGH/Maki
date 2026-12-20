using System.Buffers;

namespace Maki.Sources.GigaViewer;

public static class GigaViewerDescrambler {
    private const int StackRowLimit = 4096;
    public static byte[] Descramble(byte[] bytes) {
        using var source = Raster.DecodeNative(bytes);
        var blockWidth = source.Width / 32 * 8;
        var blockHeight = source.Height / 32 * 8;
        if (blockWidth == 0 || blockHeight == 0) return bytes;
        TransposeInPlace(source, blockWidth, blockHeight);
        return Raster.EncodeJpeg(source, 90);
    }

    public static Raster Descramble(Raster source) {
        var result = source.Clone();
        var blockWidth = source.Width / 32 * 8;
        var blockHeight = source.Height / 32 * 8;
        if (blockWidth > 0 && blockHeight > 0) TransposeInPlace(result, blockWidth, blockHeight);
        return result;
    }

    private static void TransposeInPlace(NativeRaster image, int blockWidth, int blockHeight) {
        var rowBytes = blockWidth * image.Bands;
        byte[]? rented = null;
        var rowBuf = rowBytes <= StackRowLimit
            ? stackalloc byte[rowBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(rowBytes)).AsSpan(0, rowBytes);
        try {
            for (var row = 0; row < 4; row++)
                for (var col = row + 1; col < 4; col++)
                    for (var y = 0; y < blockHeight; y++) {
                        var aRow = image.WritableRow(row * blockHeight + y).Slice(col * rowBytes, rowBytes);
                        var bRow = image.WritableRow(col * blockHeight + y).Slice(row * rowBytes, rowBytes);
                        aRow.CopyTo(rowBuf);
                        bRow.CopyTo(aRow);
                        rowBuf.CopyTo(bRow);
                    }
        } finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
    }

    private static void TransposeInPlace(Raster image, int blockWidth, int blockHeight) {
        var rowBytes = blockWidth * image.Bands;
        byte[]? rented = null;
        var rowBuf = rowBytes <= StackRowLimit
            ? stackalloc byte[rowBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(rowBytes)).AsSpan(0, rowBytes);
        try {
            for (var row = 0; row < 4; row++)
                for (var col = row + 1; col < 4; col++)
                    for (var y = 0; y < blockHeight; y++) {
                        var aRow = image.Row(row * blockHeight + y).Slice(col * rowBytes, rowBytes);
                        var bRow = image.Row(col * blockHeight + y).Slice(row * rowBytes, rowBytes);
                        aRow.CopyTo(rowBuf);
                        bRow.CopyTo(aRow);
                        rowBuf.CopyTo(bRow);
                    }
        } finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
    }
}
