using System.Runtime.InteropServices;
using Maki.Metadata.Embedding;

namespace Maki.Metadata.Tests;

public class QueryCorrectionTests
{
    [Fact]
    public void For_LoadsTheShippedMatrixOnlyForTheModelItWasTrainedFor()
    {
        var model = EmbeddingModelProfile.Base;
        var shipped = QueryCorrection.For(model);

        Assert.NotNull(shipped);
        Assert.Null(QueryCorrection.For(model with { Dimensions = 768 }));
        Assert.Null(QueryCorrection.For(model with { Kind = "other" }));

        var query = Enumerable.Range(0, QueryCorrection.Size).Select(i => MathF.Sin(i)).ToArray();
        EmbeddingMath.NormalizeInPlace(query);
        var corrected = shipped.Apply(query);

        Assert.Equal(1f, corrected.Sum(v => v * v), 1e-4f);
        Assert.InRange(corrected.Zip(query, (a, b) => a * b).Sum(), 0.5f, 0.9999f);
    }

    [Fact]
    public void Apply_MultipliesARowVectorByTheMatrix()
    {
        // Sends the first axis to the second and leaves the rest alone.
        var matrix = new Half[QueryCorrection.Size * QueryCorrection.Size];
        for (var i = 0; i < QueryCorrection.Size; i++)
        {
            matrix[(i * QueryCorrection.Size) + (i == 0 ? 1 : i)] = Half.One;
        }

        var query = new float[QueryCorrection.Size];
        query[0] = 1f;
        var corrected = QueryCorrection.Read(MemoryMarshal.AsBytes(matrix.AsSpan())).Apply(query);

        Assert.Equal(0f, corrected[0]);
        Assert.Equal(1f, corrected[1], 1e-6f);
        Assert.Equal(1f, query[0]);
    }

    [Fact]
    public void Read_RefusesAnotherSize() => Assert.Throws<InvalidDataException>(() => QueryCorrection.Read(new byte[64]));
}
