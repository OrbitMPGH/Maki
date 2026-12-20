namespace Maki.Sources.MangaDenizi;

public static class MangaDeniziDescrambler {
    const uint Ta = 2463534242;
    const uint Vo = 2654435769;
    const uint Bo = 2246822507;
    public static NativeRaster Descramble(NativeRaster source, int grid, uint seed) {
        if (grid < 1) throw new ArgumentOutOfRangeException(nameof(grid), grid, "Scramble grid must be at least 1");
        var width = source.Width;
        var height = source.Height;
        var l = Max(1, Min(grid, Min(width, height)));
        var columns = Slices(width, l);
        var rows = Slices(height, l);
        var columnOrder = Shuffle(l, seed ^ Bo);
        var rowOrder = Shuffle(l, seed ^ Vo);
        var scrambledColumns = MapSlices(columns, columnOrder);
        var scrambledRows = MapSlices(rows, rowOrder);
        var result = NativeRaster.Allocate(width, height, source.Bands);
        try {
            for (var row = 0; row < l; row++)
                for (var col = 0; col < l; col++)
                    result.CopyFrom(
                        source, scrambledColumns[col].Offset, scrambledRows[row].Offset, scrambledColumns[col].Length,
                        scrambledRows[row].Length, columns[columnOrder[col]].Offset, rows[rowOrder[row]].Offset);
            return result;
        } catch {
            result.Dispose();
            throw;
        }
    }

    static uint Next(ref uint state) {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    internal static int[] Shuffle(int n, uint seed) {
        var count = Max(1, n);
        var order = new int[count];
        for (var i = 0; i < count; i++) order[i] = i;
        var state = seed == 0 ? Ta : seed;
        for (var k = count - 1; k >= 1; k--) {
            var i = (int)(Next(ref state) % (uint)(k + 1));
            (order[k], order[i]) = (order[i], order[k]);
        }
        return order;
    }

    internal static Slice[] Slices(int total, int pieces) {
        var r = Max(1, Min(pieces, total));
        var slices = new Slice[r];
        for (var i = 0; i < r; i++) {
            var offset = i * total / r;
            var length = Max(1, (i + 1) * total / r - offset);
            slices[i] = new Slice(offset, length);
        }
        return slices;
    }

    internal static Slice[] MapSlices(Slice[] slices, int[] order) {
        var mapped = new Slice[order.Length];
        var offset = 0;
        for (var i = 0; i < order.Length; i++) {
            var length = slices[order[i]].Length;
            mapped[i] = new Slice(offset, length);
            offset += length;
        }
        return mapped;
    }

    internal readonly record struct Slice(int Offset, int Length);
}
