namespace Maki.Api.Services;

public static class VersionHistory {
    public const string BeforeTracking = "0.0.0";
    public static async Task RecordAsync(IAppSettings settings, string current, bool freshDatabase, CancellationToken ct = default) {
        var running = await settings.GetAsync(VersionRunning, ct);
        if (EqI(running, current)) return;
        if (running is null) {

            await settings.SetAsync(VersionUpgradedFrom, freshDatabase ? null : BeforeTracking, ct);
        } else if (IsUpgrade(running, current)) await settings.SetAsync(VersionUpgradedFrom, running, ct);
        await settings.SetAsync(VersionRunning, current, ct);
    }

    static bool IsUpgrade(string from, string to) {
        if (from.EndsWith("-dev", Ordinal)) return false;
        return !Version.TryParse(from.Split('-', '+')[0], out var a)
            || !Version.TryParse(to.Split('-', '+')[0], out var b)
            || b >= a;
    }
}
