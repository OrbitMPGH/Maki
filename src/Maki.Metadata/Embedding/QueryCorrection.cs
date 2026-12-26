using System.Numerics.Tensors;
using System.Runtime.InteropServices;

namespace Maki.Metadata.Embedding;

/// <summary>
/// A linear correction for the vector of a described story. The embedding model was not made for "manhwa where
/// the female lead dies and wakes up as a child"; this 256 by 256 matrix, trained on real questions with known
/// answers against the shipped series vectors, moves such a question closer to the series it means. The series
/// vectors stay as they are. How it was made: docs/agent-notes/recommendations.md.
/// </summary>
internal sealed class QueryCorrection
{
    public const int Size = 256;

    private const string Resource = "Maki.Metadata.Embedding.query-correction.f16";

    private static readonly Lazy<QueryCorrection> Embedded = new(() =>
    {
        using var stream = typeof(QueryCorrection).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"{Resource} is not embedded.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Read(bytes);
    });

    private readonly float[] _matrix;

    private QueryCorrection(float[] matrix) => _matrix = matrix;

    /// <summary>The shipped matrix, or null for a model it was not trained for.</summary>
    public static QueryCorrection? For(EmbeddingModelProfile model) =>
        model is { Kind: "base", Dimensions: Size } ? Embedded.Value : null;

    /// <param name="halves">Row-major half-precision values, little-endian.</param>
    public static QueryCorrection Read(ReadOnlySpan<byte> halves)
    {
        var values = MemoryMarshal.Cast<byte, Half>(halves);
        if (values.Length != Size * Size)
        {
            throw new InvalidDataException($"Expected {Size * Size} values, got {values.Length}.");
        }

        var matrix = new float[values.Length];
        TensorPrimitives.ConvertToSingle(values, matrix);
        return new QueryCorrection(matrix);
    }

    public float[] Apply(ReadOnlySpan<float> vector)
    {
        var corrected = new float[Size];
        for (var i = 0; i < Size; i++)
        {
            TensorPrimitives.MultiplyAdd(_matrix.AsSpan(i * Size, Size), vector[i], corrected, corrected);
        }

        EmbeddingMath.NormalizeInPlace(corrected);
        return corrected;
    }
}
