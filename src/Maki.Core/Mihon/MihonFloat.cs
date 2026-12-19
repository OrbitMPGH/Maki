namespace Maki.Core.Mihon;

// Mihon stores chapter numbers as 32-bit floats; shortest-form formatting recovers what the user wrote.
public static class MihonFloat
{
    public static double Narrow(float value) =>
        double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public static decimal? NarrowToDecimal(float value) =>
        float.IsFinite(value)
        && decimal.TryParse(value.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
}
