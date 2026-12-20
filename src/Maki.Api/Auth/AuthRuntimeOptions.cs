using System.Diagnostics.CodeAnalysis;

namespace Maki.Api.Auth;

public class AuthRuntimeOptions {
    public const int DefaultLockoutMaxAttempts = 5;
    public const int DefaultLockoutMinutes = 15;
    public const int DefaultSessionDays = 30;
    // Upper bounds exist because TimeSpan.FromDays throws past about 10.6 million days, which would
    // stop the host from starting, and far smaller values still overflow the cookie's expiry date.
    public const int MaxLockoutMaxAttempts = 1000;
    public const int MaxLockoutMinutes = 10080;
    public const int MaxSessionDays = 3650;
    public bool RequireHttps { get; private set; }
    public IReadOnlyList<string> TrustedProxies { get; private set; } = [];
    public int LockoutMaxAttempts { get; private set; } = DefaultLockoutMaxAttempts;
    public TimeSpan LockoutDuration { get; private set; } = TimeSpan.FromMinutes(DefaultLockoutMinutes);
    public TimeSpan SessionLifetime { get; private set; } = TimeSpan.FromDays(DefaultSessionDays);
    public async Task LoadAsync(MakiDbContext db, CancellationToken ct = default) {
        var rows = await db.AppConfig.AsNoTracking()
            .Where(
        c => c.Key == SettingKeys.AuthRequireHttps || c.Key == SettingKeys.AuthTrustedProxies || c.Key == SettingKeys.AuthLockoutMaxAttempts || c.Key == SettingKeys.AuthLockoutMinutes || c.Key == SettingKeys.AuthSessionDays)
            .ToDictionaryAsync(c => c.Key, c => c.Value, ct);
        RequireHttps = rows.GetValueOrDefault(SettingKeys.AuthRequireHttps) == "true";
        TrustedProxies = (rows.GetValueOrDefault(SettingKeys.AuthTrustedProxies) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        LockoutMaxAttempts = LockoutMaxAttemptsFrom(rows.GetValueOrDefault(SettingKeys.AuthLockoutMaxAttempts));
        LockoutDuration = TimeSpan.FromMinutes(LockoutMinutesFrom(rows.GetValueOrDefault(SettingKeys.AuthLockoutMinutes)));
        SessionLifetime = TimeSpan.FromDays(SessionDaysFrom(rows.GetValueOrDefault(SettingKeys.AuthSessionDays)));
        // Lockout is expressed by the threshold alone (see ApplyLockout), so every account has to
        // carry LockoutEnabled. Accounts created by an older build while the threshold was zero got
        // false and would otherwise never lock out again once it was raised.
        await db.Users.Where(u => !u.LockoutEnabled).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnabled, true), ct);
    }

    public bool SessionCookieWouldBeDropped(string? origin) => RequireHttps && IsInsecureOrigin(origin);
    public static bool UseSecureCookie(HttpContext context) =>
        context.Request.IsHttps || context.RequestServices.GetService<AuthRuntimeOptions>()?.RequireHttps == true;
    public static bool IsInsecureOrigin(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
        && !uri.IsLoopback
        && !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    public static bool TryParseTrustedProxy(string entry, out IPAddress? proxy, out IPNetwork? network) {
        proxy = null;
        network = null;
        var slash = entry.IndexOf('/');
        if (slash < 0) return TryParseAddress(entry, out proxy);
        if (!TryParseAddress(entry[..slash], out var address) ||
            !int.TryParse(entry[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
            return false;
        var bytes = address.GetAddressBytes();
        if (prefix > bytes.Length * 8) return false;
        for (var bit = prefix; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }

    // IPAddress.TryParse takes legacy IPv4 shorthand ("10" is 0.0.0.10, "172.16" is 172.0.0.16), so
    // an IPv4 entry must read back exactly as written or "172.16/12" would quietly mean 172.0.0.0/12.
    private static bool TryParseAddress(string text, [NotNullWhen(true)] out IPAddress? address) =>
        IPAddress.TryParse(text, out address) &&
        (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() == text);
    public static int LockoutMaxAttemptsFrom(string? stored) =>
        ReadInt(stored, DefaultLockoutMaxAttempts, min: 0, max: MaxLockoutMaxAttempts);
    public static int LockoutMinutesFrom(string? stored) =>
        ReadInt(stored, DefaultLockoutMinutes, min: 1, max: MaxLockoutMinutes);
    public static int SessionDaysFrom(string? stored) => ReadInt(stored, DefaultSessionDays, min: 1, max: MaxSessionDays);
    private static int ReadInt(string? stored, int fallback, int min, int max) =>
        int.TryParse(stored, out var value) && value >= min ? Math.Min(value, max) : fallback;
}
