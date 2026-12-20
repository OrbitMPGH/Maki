using System.Text.Encodings.Web;
using Microsoft.Extensions.Options;

namespace Maki.Api.Auth;

public class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, MakiDbContext db,
    TimeProvider clock)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
    public const string HeaderName = "X-Api-Key";
    static readonly TimeSpan LastUsedGranularity = Mins(5);
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync() {

        if (Request.Path.StartsWithSegments("/komga")) return AuthenticateResult.NoResult();
        var presented = Request.Headers[HeaderName].FirstOrDefault();
        if (Empty(presented)) {

            return AuthenticateResult.NoResult();
        }
        var hash = ApiKeyCrypto.Hash(presented);
        var match = await db.UserApiKeys.Where(k => k.KeyHash == hash && k.RevokedAt == null && k.Scope == UserApiKeyScope.Full)
            .Join(db.Users, k => k.UserId, u => u.Id, (k, u) => new { KeyId = k.Id, k.LastUsedAt, u.Id, u.UserName, u.Disabled, u.PendingSetup })
            .FirstOrDefaultAsync();

        if (match is null || match.Disabled || match.PendingSetup) return AuthenticateResult.Fail("Invalid API key");
        var now = clock.GetUtcNow().UtcDateTime;
        if (match.LastUsedAt is null || now - match.LastUsedAt > LastUsedGranularity)
            await db.UserApiKeys.Where(k => k.Id == match.KeyId).ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, now));
        var identity = new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, match.Id.ToString()), new Claim(ClaimTypes.Name, match.UserName ?? "")],
        Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}
