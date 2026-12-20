namespace Maki.Core.Mihon;

public static class MihonFloat {
    public static double Narrow(float value) =>
        double.Parse(value.ToString(Inv), Inv);
    public static decimal? NarrowToDecimal(float value) =>
        float.IsFinite(value)
        && decimal.TryParse(value.ToString(Inv), Float, Inv, out var result)
            ? result
            : null;
}
