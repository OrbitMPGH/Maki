namespace Maki.Api.Auth;

public static class SingleUserMode {
    public static Task<int> EnabledAccountsAsync(MakiDbContext db, CancellationToken ct) =>
        db.Users.CountAsync(u => !u.Disabled, ct);
    public static async Task<bool> IsOnAsync(MakiDbContext db, IAppSettings? settings, CancellationToken ct) {
        if (settings is not null && await settings.GetAsync(SettingKeys.SingleUserMode, ct) == "false") return false;
        return await EnabledAccountsAsync(db, ct) <= 1;
    }
}
