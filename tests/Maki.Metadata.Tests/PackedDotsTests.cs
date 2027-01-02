using Maki.Metadata.Embedding;

namespace Maki.Metadata.Tests;

public class PackedDotsTests
{
    [Theory]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(288)]
    [InlineData(384)]
    [InlineData(768)]
    [InlineData(1024)]
    [InlineData(64)]
    public void Sums_equal_the_unpacked_integer_dot(int dimensions)
    {
        var rng = new Random(dimensions);
        var queries = Enumerable.Range(0, 5)
            .Select(q => Enumerable.Range(0, dimensions).Select(_ => q == 0 ? 1f : (float)(rng.NextDouble() - 0.5)).ToArray())
            .ToList();
        var dots = new PackedDots(queries, dimensions);
        var row = new byte[EmbeddingMath.PackedStride(dimensions)];
        var unpacked = new sbyte[dimensions];
        var scratch = new sbyte[dimensions];
        var sums = new int[queries.Count];
        for (var pass = 0; pass < 20; pass++)
        {
            // The first two rows are the widest levels either way, where a lane is closest to overflowing.
            var levels = Enumerable.Range(0, dimensions)
                .Select(_ => pass == 0 ? (sbyte)127 : pass == 1 ? (sbyte)-127 : (sbyte)rng.Next(-127, 128)).ToArray();
            EmbeddingMath.PackQuantized(levels, row);
            EmbeddingMath.UnpackQuantized(row, unpacked);

            dots.Dot(row, scratch, sums);

            for (var q = 0; q < queries.Count; q++)
            {
                var query = EmbeddingMath.QuantizeQuery(queries[q], out var scale);
                Assert.Equal(scale, dots.Scales[q]);
                Assert.Equal(query.Select((v, i) => v * unpacked[i]).Sum(), sums[q]);
            }
        }
    }
}
