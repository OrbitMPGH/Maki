namespace Maki.Api.Jobs;

public static class IdleWindow {
    public static int Resolve(string? value, int defaultMinutes) {
        if (string.IsNullOrWhiteSpace(value)) return defaultMinutes;
        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            && minutes >= 0
                ? minutes
                : defaultMinutes;
    }
}
