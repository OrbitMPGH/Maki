namespace Maki.Api.Services;

public static class UserTimeZone {
    public static async Task<TimeZoneInfo> ResolveAsync(IUserSettingsStore userSettings, int userId, CancellationToken ct = default) =>
        await TryResolveAsync(userSettings, userId, ct) ?? TimeZoneInfo.Utc;
    public static async Task SeedAsync(IUserSettingsStore userSettings, int userId, string? browserZone, CancellationToken ct = default) {
        var id = browserZone?.Trim();
        if (Empty(id) || id.Length > 64 ||
            !Blank(await userSettings.GetAsync(userId, SettingKeys.UserTimeZone, ct)) ||
            !IsKnown(id))
            return;
        await userSettings.SetAsync(userId, SettingKeys.UserTimeZone, id, ct);
    }

    static bool IsKnown(string id) {
        try {
            TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    public static async Task<TimeZoneInfo?> TryResolveAsync(IUserSettingsStore userSettings, int userId, CancellationToken ct = default) => FromId(await userSettings.GetAsync(userId, SettingKeys.UserTimeZone, ct));
    public static TimeZoneInfo? FromId(string? id) {
        if (Blank(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }
}
