namespace Maki.Core;

public static class MakiGlobals {
    public static CultureInfo Inv => CultureInfo.InvariantCulture;
    public static StringComparer Ord => StringComparer.Ordinal;
    public static StringComparer OrdIgnoreCase => StringComparer.OrdinalIgnoreCase;
    public static DateTime UtcNow => DateTime.UtcNow;
    public static TimeSpan Secs(double v) => TimeSpan.FromSeconds(v);
    public static TimeSpan Mins(double v) => TimeSpan.FromMinutes(v);
    public static TimeSpan Hours(double v) => TimeSpan.FromHours(v);
    public static TimeSpan Days(double v) => TimeSpan.FromDays(v);
    public static TimeSpan Ms(double v) => TimeSpan.FromMilliseconds(v);
    public static bool Blank([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? s) => string.IsNullOrWhiteSpace(s);
    public static bool Empty([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? s) => string.IsNullOrEmpty(s);
    public static bool EqI(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
}
