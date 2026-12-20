using System.Diagnostics.CodeAnalysis;

namespace Maki.Api.Auth;

public class AuthRuntimeOptions {
    public const int DefaultLockoutMaxAttempts = 5;
    public const int DefaultLockoutMinutes = 15;
    public const int DefaultSessionDays = 30;

    public const int MaxLockoutMaxAttempts = 1000;
    public const int MaxLockoutMinutes = 10080;
    public const int MaxSessionDays = 3650;
    public bool RequireHttps { get; private set; }
    public IReadOnlyList<string> TrustedProxies { get; private set; } = [];
    public int LockoutMaxAttempts { get; private set; } = DefaultLockoutMaxAttempts;
    public TimeSpan LockoutDuration { get; private set; } = Mins(DefaultLockoutMinutes);
    public TimeSpan SessionLifetime { get; private set; } = Days(DefaultSessionDays);
    public async Task LoadAsync(MakiDbContext db, CancellationToken ct = default) {
        var rows = await db.AppConfig.AsNoTracking()
            .Where(
        c => c.Key == AuthRequireHttps || c.Key == AuthTrustedProxies || c.Key == AuthLockoutMaxAttempts || c.Key == AuthLockoutMinutes || c.Key == AuthSessionDays)
            .ToDictionaryAsync(c => c.Key, c => c.Value, ct);
        RequireHttps = rows.GetValueOrDefault(AuthRequireHttps) == "true";
        TrustedProxies = (rows.GetValueOrDefault(AuthTrustedProxies) ?? "")
            .Split(',', RemoveEmptyEntries | TrimEntries);
        LockoutMaxAttempts = LockoutMaxAttemptsFrom(rows.GetValueOrDefault(AuthLockoutMaxAttempts));
        LockoutDuration = Mins(LockoutMinutesFrom(rows.GetValueOrDefault(AuthLockoutMinutes)));
        SessionLifetime = Days(SessionDaysFrom(rows.GetValueOrDefault(AuthSessionDays)));

        await db.Users.Where(u => !u.LockoutEnabled).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnabled, true), ct);
    }

    public bool SessionCookieWouldBeDropped(string? origin) => RequireHttps && IsInsecureOrigin(origin);
    public static bool UseSecureCookie(HttpContext context) =>
        context.Request.IsHttps || context.RequestServices.GetService<AuthRuntimeOptions>()?.RequireHttps == true;
    public static bool IsInsecureOrigin(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
        && !uri.IsLoopback
        && !uri.Host.EndsWith(".localhost", OrdinalIgnoreCase);
    public static bool TryParseTrustedProxy(string entry, out IPAddress? proxy, out IPNetwork? network) {
        proxy = null;
        network = null;
        var slash = entry.IndexOf('/');
        if (slash < 0) return TryParseAddress(entry, out proxy);
        if (!TryParseAddress(entry[..slash], out var address) ||
            !int.TryParse(entry[(slash + 1)..], NumberStyles.None, Inv, out var prefix))
            return false;
        var bytes = address.GetAddressBytes();
        if (prefix > bytes.Length * 8) return false;
        for (var bit = prefix; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }

    static bool TryParseAddress(string text, [NotNullWhen(true)] out IPAddress? address) =>
        IPAddress.TryParse(text, out address) &&
        (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() == text);
    public static int LockoutMaxAttemptsFrom(string? stored) =>
        ReadInt(stored, DefaultLockoutMaxAttempts, min: 0, max: MaxLockoutMaxAttempts);
    public static int LockoutMinutesFrom(string? stored) =>
        ReadInt(stored, DefaultLockoutMinutes, min: 1, max: MaxLockoutMinutes);
    public static int SessionDaysFrom(string? stored) => ReadInt(stored, DefaultSessionDays, min: 1, max: MaxSessionDays);
    static int ReadInt(string? stored, int fallback, int min, int max) =>
        int.TryParse(stored, out var value) && value >= min ? Min(value, max) : fallback;
}
