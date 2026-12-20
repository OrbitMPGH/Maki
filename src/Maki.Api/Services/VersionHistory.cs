namespace Maki.Api.Services;

public static class VersionHistory {
    public const string BeforeTracking = "0.0.0";
    public static async Task RecordAsync(IAppSettings settings, string current, bool freshDatabase, CancellationToken ct = default) {
        var running = await settings.GetAsync(SettingKeys.VersionRunning, ct);
        if (string.Equals(running, current, StringComparison.OrdinalIgnoreCase)) return;
        if (running is null) {
            // No record on a database that already had data means an install from before this key
            // existed: everything tagged is new to it. A fresh database has nothing to compare against.
            await settings.SetAsync(SettingKeys.VersionUpgradedFrom, freshDatabase ? null : BeforeTracking, ct);
        } else if (IsUpgrade(running, current)) await settings.SetAsync(SettingKeys.VersionUpgradedFrom, running, ct);
        await settings.SetAsync(SettingKeys.VersionRunning, current, ct);
    }

    private static bool IsUpgrade(string from, string to) {
        if (from.EndsWith("-dev", StringComparison.Ordinal)) return false;
        return !Version.TryParse(from.Split('-', '+')[0], out var a)
            || !Version.TryParse(to.Split('-', '+')[0], out var b)
            || b >= a;
    }
}
