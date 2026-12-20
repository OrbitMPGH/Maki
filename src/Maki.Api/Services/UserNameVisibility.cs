namespace Maki.Api.Services;

public static class UserNameVisibility {
    public static string? For(ICurrentUser reader, int userId, string? displayName, string? loginName, bool loginNamesVisible = false) =>
        ShownName(displayName, loginName, loginNamesVisible || reader.Has(MakiPermission.Admin) || userId == reader.UserId);
    public static string? ShownName(string? displayName, string? loginName, bool loginNameAllowed) =>
        !string.IsNullOrWhiteSpace(displayName) ? displayName : loginNameAllowed ? loginName : null;
    public static async Task<bool> LoginNamesVisibleAsync(IAppSettings? settings, CancellationToken ct) =>
        settings is not null && await settings.GetAsync(SettingKeys.LoginNamesVisible, ct) == "true";
}
