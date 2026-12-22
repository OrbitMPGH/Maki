using System.Buffers;
using Maki.Core.Images;

namespace Maki.Sources.GigaViewer;

/// <summary>
/// Reverses GigaViewer's ("choJuGiga": "baku") page scramble: the image is cut into a 4x4 grid
/// of blocks (each block's size floored to a multiple of 8px, which leaves a strip on the
/// bottom/right edges outside the grid untouched) and the blocks are transposed, (row, col)
/// swapping with (col, row). The transpose is its own inverse, which is what the descrambler
/// unit test round-trips through.
/// </summary>
public static class GigaViewerDescrambler
{
    private const int StackRowLimit = 4096;

    /// <summary>Decodes, descrambles and re-encodes as JPEG. Untouched bytes back when the image
    /// is too small for a 4x4 grid (bw or bh floors to 0) rather than a pointless re-encode.</summary>
    public static byte[] Descramble(byte[] bytes)
    {
        using var source = Raster.DecodeNative(bytes);
        var blockWidth = source.Width / 32 * 8;
        var blockHeight = source.Height / 32 * 8;
        if (blockWidth == 0 || blockHeight == 0)
        {
            return bytes;
        }

        TransposeInPlace(source.WritableRow, blockWidth * source.Bands, blockHeight);
        return Raster.EncodeJpeg(source, 90);
    }

    /// <summary>The pixel transform alone, for unit testing without a lossy JPEG round trip.</summary>
    public static Raster Descramble(Raster source)
    {
        var result = source.Clone();
        var blockWidth = source.Width / 32 * 8;
        var blockHeight = source.Height / 32 * 8;
        if (blockWidth > 0 && blockHeight > 0)
        {
            TransposeInPlace(result.Row, blockWidth * result.Bands, blockHeight);
        }

        return result;
    }

    private delegate Span<byte> RowAccess(int y);

    /// <summary>
    /// Swaps each off-diagonal block (row, col) with (col, row) in place, one row at a time.
    /// Off-diagonal blocks occupy disjoint row ranges, so one block-row scratch buffer suffices.
    /// </summary>
    private static void TransposeInPlace(RowAccess pixelRow, int blockBytes, int blockHeight)
    {
        byte[]? rented = null;
        var rowBuf = blockBytes <= StackRowLimit
            ? stackalloc byte[blockBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(blockBytes)).AsSpan(0, blockBytes);
        try
        {
            for (var row = 0; row < 4; row++)
            {
                for (var col = row + 1; col < 4; col++)
                {
                    for (var y = 0; y < blockHeight; y++)
                    {
                        var aRow = pixelRow(row * blockHeight + y).Slice(col * blockBytes, blockBytes);
                        var bRow = pixelRow(col * blockHeight + y).Slice(row * blockBytes, blockBytes);
                        aRow.CopyTo(rowBuf);
                        bRow.CopyTo(aRow);
                        rowBuf.CopyTo(bRow);
                    }
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
