namespace Maki.Api.Jobs;

public static class IdleWindow {
    public static int Resolve(string? value, int defaultMinutes) {
        if (Blank(value)) return defaultMinutes;
        return int.TryParse(value.Trim(), Integer, Inv, out var minutes)
            && minutes >= 0
                ? minutes
                : defaultMinutes;
    }
}
