namespace Maki.Data.Identity;

public enum AuthEventType {
    LoginSucceeded = 0, LoginFailed = 1, LockedOut = 2, LoggedOut = 3, SetupCompleted = 4, PasswordChanged = 5,
    TwoFactorEnabled = 6, TwoFactorDisabled = 7, ApiKeyCreated = 8, ApiKeyRevoked = 9, UserCreated = 10, UserUpdated = 11,
    UserDeleted = 12, PermissionsChanged = 13, SessionsRevoked = 14, OidcLinked = 15, OidcProvisioned = 16}
public class AuthEvent {
    public long Id { get; set; }
    public DateTime Timestamp { get; set; }
    public int? UserId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public AuthEventType Type { get; set; }
    public string? ClientIp { get; set; }
    public string? UserAgent { get; set; }
    public string? Detail { get; set; }
}
