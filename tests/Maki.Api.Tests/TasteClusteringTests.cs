namespace Maki.Api.Tests;
public class TasteClusteringTests {
    [Fact] public void Centroid_of_opposing_vectors_is_null_rather_than_zero() {
        var up = new float[] { 1, 0, 0 };
        var down = new float[] { -1, 0, 0 };
        Assert.Null(TasteClustering.Centroid([up, down]));
    }
    [Fact] public void Centroid_points_between_its_inputs() {
        var a = new float[] { 1, 0, 0 };
        var b = new float[] { 0, 1, 0 };
        var centroid = TasteClustering.Centroid([a, b]); Assert.NotNull(centroid); Assert.Equal(TasteClustering.Dot(centroid!, a), TasteClustering.Dot(centroid, b), 5); Assert.Equal(1.0, Math.Sqrt(centroid.Sum(v => (double)v * v)), 5);
    }
}
