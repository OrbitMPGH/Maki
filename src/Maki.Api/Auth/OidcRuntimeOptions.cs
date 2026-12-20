namespace Maki.Api.Auth;

public class OidcRuntimeOptions {
    public const string DefaultDisplayName = "Single sign-on";
    public const string DefaultUsernameClaim = "preferred_username";
    public const string DefaultScopes = "profile email";
    public const string CallbackPath = "/api/v1/auth/oidc/callback";
    public const string BreakGlassVariable = "MAKI_ALLOW_LOCAL_LOGIN";
    public string Authority { get; private set; } = "";
    public string ClientId { get; private set; } = "";
    public string ClientSecret { get; private set; } = "";
    public IReadOnlyList<string> Scopes { get; private set; } = [];
    public string DisplayName { get; private set; } = DefaultDisplayName;
    public bool DisplayNameIsCustom { get; private set; }
    public string UsernameClaim { get; private set; } = DefaultUsernameClaim;
    public bool AutoProvision { get; private set; }
    public ClaimRule? AdminClaim { get; private set; }
    public string PermissionClaim { get; private set; } = "";
    bool _enabled;
    bool _oidcOnly;
    public bool Enabled => _enabled && Authority.Length > 0 && ClientId.Length > 0;
    public bool OidcOnly => _oidcOnly && Enabled && !BreakGlassSet;
    public static bool BreakGlassSet => Environment.GetEnvironmentVariable(BreakGlassVariable) is "1" or "true" or "True";
    public bool MapsPermissions => AdminClaim is not null || PermissionClaim.Length > 0;
    public bool AuthorityIsHttps => Authority.StartsWith("https://", OrdinalIgnoreCase);
    public static readonly string[] Keys =
    [
        AuthOidcEnabled, AuthOidcAuthority, AuthOidcClientId,
        AuthOidcClientSecret, AuthOidcScopes, AuthOidcDisplayName, AuthOidcOnly,
        AuthOidcAutoProvision, AuthOidcUsernameClaim, AuthOidcAdminClaim,
        AuthOidcPermissionClaim];
    public void Load(string databasePath) {
        Dictionary<string, string> rows = [];
        try {
            if (File.Exists(databasePath)) {
                using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT Key, Value FROM AppConfig WHERE Key LIKE 'auth.oidc%'";
                using var reader = command.ExecuteReader();
                while (reader.Read()) rows[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
            }
        } catch (SqliteException) {

        }
        Apply(rows);
    }

    public async Task LoadAsync(MakiDbContext db, CancellationToken ct = default) {
        var rows = await db.AppConfig.AsNoTracking().Where(c => Keys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, c => c.Value, ct);
        Apply(rows);
    }

    void Apply(Dictionary<string, string> rows) {
        _enabled = rows.GetValueOrDefault(AuthOidcEnabled) == "true";
        _oidcOnly = rows.GetValueOrDefault(AuthOidcOnly) == "true";

        Authority = (rows.GetValueOrDefault(AuthOidcAuthority) ?? "").Trim().TrimEnd('/');
        ClientId = (rows.GetValueOrDefault(AuthOidcClientId) ?? "").Trim();
        ClientSecret = rows.GetValueOrDefault(AuthOidcClientSecret) ?? "";
        Scopes = ParseScopes(rows.GetValueOrDefault(AuthOidcScopes));
        var customDisplayName = Blank(rows.GetValueOrDefault(AuthOidcDisplayName));
        DisplayName = customDisplayName ?? DefaultDisplayName;
        DisplayNameIsCustom = customDisplayName is not null;
        UsernameClaim = Blank(rows.GetValueOrDefault(AuthOidcUsernameClaim)) ?? DefaultUsernameClaim;
        AutoProvision = rows.GetValueOrDefault(AuthOidcAutoProvision) == "true";
        AdminClaim = ClaimRule.Parse(rows.GetValueOrDefault(AuthOidcAdminClaim));
        PermissionClaim = (rows.GetValueOrDefault(AuthOidcPermissionClaim) ?? "").Trim();
    }

    public static IReadOnlyList<string> ParseScopes(string? raw) =>
        (Blank(raw) ?? DefaultScopes)
        .Split([' ', ','], RemoveEmptyEntries | TrimEntries)
        .Where(s => !EqI(s, "openid"))
        .Distinct(OrdIgnoreCase)
        .ToList();
    static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record ClaimRule(string Name, string? Value) {
    public static ClaimRule? Parse(string? raw) {
        var text = raw?.Trim();
        if (Empty(text)) return null;
        var split = text.IndexOf('=');
        return split < 0 ? new ClaimRule(text, null) : new ClaimRule(text[..split].Trim(), text[(split + 1)..].Trim());
    }

    public bool IsSatisfiedBy(IEnumerable<System.Security.Claims.Claim> claims) =>
        claims.Any(
        c => EqI(c.Type, Name) && (Value is null || Eq(c.Value, Value)));
}
