namespace Maki.Api.Services;

public static class TasteClustering {
    public static double Dot(float[] a, float[] b) {
        var sum = 0.0;
        var length = Math.Min(a.Length, b.Length);
        for (var d = 0; d < length; d++) sum += a[d] * b[d];
        return sum;
    }

    public static bool Normalize(float[] vec) {
        var norm = Math.Sqrt(vec.Sum(v => (double)v * v));
        if (norm <= 1e-9) return false;
        for (var d = 0; d < vec.Length; d++) vec[d] = (float)(vec[d] / norm);
        return true;
    }

    public static float[]? Centroid(IReadOnlyList<float[]> vectors) {
        if (vectors.Count == 0) return null;
        var sum = new float[vectors[0].Length];
        foreach (var v in vectors)
            for (var d = 0; d < sum.Length; d++) sum[d] += v[d];
        return Normalize(sum) ? sum : null;
    }
}
