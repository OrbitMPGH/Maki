namespace Maki.Api.Auth;

public class AccountSecurityAlerts(InboxService inbox, TimeProvider clock) {
    public const string PasswordChanged = "inbox.account.passwordChanged";
    public const string PasswordReset = "inbox.account.passwordReset";
    public const string TwoFactorEnabled = "inbox.account.twoFactorEnabled";
    public const string TwoFactorDisabled = "inbox.account.twoFactorDisabled";
    public const string TwoFactorReset = "inbox.account.twoFactorReset";
    public const string ApiKeyCreated = "inbox.account.apiKeyCreated";
    public const string OpdsTokenCreated = "inbox.account.opdsTokenCreated";
    public const string OpdsTokenRotated = "inbox.account.opdsTokenRotated";
    public const string PermissionsChanged = "inbox.account.permissionsChanged";
    public const string FolderAccessChanged = "inbox.account.folderAccessChanged";
    public Task RaiseAsync(int userId, string key, string? name = null, CancellationToken ct = default, IReadOnlyList<PushDevice>? devices = null) {
        var when = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var args = name is null ? InboxMessage.Args(new { when }) : InboxMessage.Args(new { when, name });
        return inbox.RaiseAsync(
            InboxEventType.AccountSecurity, new InboxMessage(key, args, NotificationLevel.Warning, Url: "/settings"),
            InboxAudience.User(userId), ct, devices);
    }
}
