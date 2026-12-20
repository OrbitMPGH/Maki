namespace Maki.Api.Auth;

public class OidcRuntimeOptions {
    public const string DefaultDisplayName = "Single sign-on";
    public const string DefaultUsernameClaim = "preferred_username";
    public const string DefaultScopes = "profile email";
    public const string CallbackPath = "/api/v1/auth/oidc/callback";
    public const string BreakGlassVariable = "MAKI_ALLOW_LOCAL_LOGIN";
    public string Authority { get; private set; } = string.Empty;
    public string ClientId { get; private set; } = string.Empty;
    public string ClientSecret { get; private set; } = string.Empty;
    public IReadOnlyList<string> Scopes { get; private set; } = [];
    public string DisplayName { get; private set; } = DefaultDisplayName;
    public bool DisplayNameIsCustom { get; private set; }
    public string UsernameClaim { get; private set; } = DefaultUsernameClaim;
    public bool AutoProvision { get; private set; }
    public ClaimRule? AdminClaim { get; private set; }
    public string PermissionClaim { get; private set; } = string.Empty;
    private bool _enabled;
    private bool _oidcOnly;
    public bool Enabled => _enabled && Authority.Length > 0 && ClientId.Length > 0;
    public bool OidcOnly => _oidcOnly && Enabled && !BreakGlassSet;
    public static bool BreakGlassSet => Environment.GetEnvironmentVariable(BreakGlassVariable) is "1" or "true" or "True";
    public bool MapsPermissions => AdminClaim is not null || PermissionClaim.Length > 0;
    public bool AuthorityIsHttps => Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    public static readonly string[] Keys =
    [
        SettingKeys.AuthOidcEnabled, SettingKeys.AuthOidcAuthority, SettingKeys.AuthOidcClientId,
        SettingKeys.AuthOidcClientSecret, SettingKeys.AuthOidcScopes, SettingKeys.AuthOidcDisplayName, SettingKeys.AuthOidcOnly,
        SettingKeys.AuthOidcAutoProvision, SettingKeys.AuthOidcUsernameClaim, SettingKeys.AuthOidcAdminClaim,
        SettingKeys.AuthOidcPermissionClaim];
    public void Load(string databasePath) {
        var rows = new Dictionary<string, string>();
        try {
            if (File.Exists(databasePath)) {
                using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT Key, Value FROM AppConfig WHERE Key LIKE 'auth.oidc%'";
                using var reader = command.ExecuteReader();
                while (reader.Read()) rows[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            }
        } catch (SqliteException) {
            // A database from before AppConfig existed, or one still being created. Not configured.
        }
        Apply(rows);
    }

    public async Task LoadAsync(MakiDbContext db, CancellationToken ct = default) {
        var rows = await db.AppConfig.AsNoTracking().Where(c => Keys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, c => c.Value, ct);
        Apply(rows);
    }

    private void Apply(Dictionary<string, string> rows) {
        _enabled = rows.GetValueOrDefault(SettingKeys.AuthOidcEnabled) == "true";
        _oidcOnly = rows.GetValueOrDefault(SettingKeys.AuthOidcOnly) == "true";
        // Trailing slashes are stripped: the handler builds the discovery URL by concatenation, and
        // "https://idp/.well-known/..." with a doubled slash is a 404 on several providers.
        Authority = (rows.GetValueOrDefault(SettingKeys.AuthOidcAuthority) ?? string.Empty).Trim().TrimEnd('/');
        ClientId = (rows.GetValueOrDefault(SettingKeys.AuthOidcClientId) ?? string.Empty).Trim();
        ClientSecret = rows.GetValueOrDefault(SettingKeys.AuthOidcClientSecret) ?? string.Empty;
        Scopes = ParseScopes(rows.GetValueOrDefault(SettingKeys.AuthOidcScopes));
        var customDisplayName = Blank(rows.GetValueOrDefault(SettingKeys.AuthOidcDisplayName));
        DisplayName = customDisplayName ?? DefaultDisplayName;
        DisplayNameIsCustom = customDisplayName is not null;
        UsernameClaim = Blank(rows.GetValueOrDefault(SettingKeys.AuthOidcUsernameClaim)) ?? DefaultUsernameClaim;
        AutoProvision = rows.GetValueOrDefault(SettingKeys.AuthOidcAutoProvision) == "true";
        AdminClaim = ClaimRule.Parse(rows.GetValueOrDefault(SettingKeys.AuthOidcAdminClaim));
        PermissionClaim = (rows.GetValueOrDefault(SettingKeys.AuthOidcPermissionClaim) ?? string.Empty).Trim();
    }

    public static IReadOnlyList<string> ParseScopes(string? raw) =>
        (Blank(raw) ?? DefaultScopes)
        .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(s => !string.Equals(s, "openid", StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record ClaimRule(string Name, string? Value) {
    public static ClaimRule? Parse(string? raw) {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var split = text.IndexOf('=');
        return split < 0 ? new ClaimRule(text, null) : new ClaimRule(text[..split].Trim(), text[(split + 1)..].Trim());
    }

    public bool IsSatisfiedBy(IEnumerable<System.Security.Claims.Claim> claims) =>
        claims.Any(
        c => string.Equals(c.Type, Name, StringComparison.OrdinalIgnoreCase) && (Value is null || string.Equals(c.Value, Value, StringComparison.Ordinal)));
}
