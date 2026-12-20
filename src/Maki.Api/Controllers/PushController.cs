using System.Buffers.Text;

namespace Maki.Api.Controllers;

public record PushSubscriptionRequest(string? Endpoint, PushSubscriptionKeys? Keys);
public record PushSubscriptionKeys(string? P256dh, string? Auth);
public record PushEndpointRequest(string? Endpoint);
public record PushPrefsRequest(string[]? Types);

[ApiController, Route("api/v1/push")]
public class PushController(
    MakiDbContext db, ILocalizer localizer, ICurrentUser currentUser, IUserSettings userSettings, WebPushKeys keys,
    WebPushSender sender, TimeProvider time) : MakiControllerBase(localizer) {
    const int MaxEndpointLength = 2048;
    const int MaxUserAgentLength = 256;
    internal const int MaxSubscriptionsPerUser = 20;
    [HttpGet("public-key")]
    public async Task<IActionResult> PublicKey(CancellationToken ct) =>
        Ok(new { publicKey = (await keys.GetAsync(ct)).PublicKey });
    [HttpPost("subscription")]
    public async Task<IActionResult> Subscribe(PushSubscriptionRequest request, CancellationToken ct) {
        if (!IsValid(request, out var endpoint, out var p256dh, out var auth))
            return Fail("error.push.invalidSubscription");
        var userAgent = Request.Headers.UserAgent.ToString();
        if (userAgent.Length > MaxUserAgentLength) userAgent = userAgent[..MaxUserAgentLength];
        try { await UpsertAsync(endpoint, p256dh, auth, userAgent, ct); } catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e)) {

            db.ChangeTracker.Clear();
            await UpsertAsync(endpoint, p256dh, auth, userAgent, ct);
        }
        return Ok(new { subscribed = true });
    }

    async Task UpsertAsync(string endpoint, string p256dh, string auth, string userAgent, CancellationToken ct) {
        var row = await db.PushSubscriptions.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Endpoint == endpoint, ct);
        if (row is null) {
            row = new PushSubscription { Endpoint = endpoint, CreatedAt = time.GetUtcNow().UtcDateTime };
            db.PushSubscriptions.Add(row);
        }
        row.UserId = currentUser.UserId;
        row.P256dh = p256dh;
        row.Auth = auth;
        row.UserAgent = Empty(userAgent) ? null : userAgent;
        row.FailureCount = 0;
        await db.SaveChangesAsync(ct);

        var surplus = await db.PushSubscriptions.Where(s => s.UserId == currentUser.UserId && s.Id != row.Id)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .Skip(MaxSubscriptionsPerUser - 1)
            .Select(s => s.Id)
            .ToListAsync(ct);
        if (surplus.Count > 0) await db.PushSubscriptions.Where(s => surplus.Contains(s.Id)).ExecuteDeleteAsync(ct);
    }

    [HttpDelete("subscription")]
    public async Task<IActionResult> Unsubscribe(PushEndpointRequest request, CancellationToken ct) {
        if (!Empty(request.Endpoint))
            await db.PushSubscriptions.Where(s => s.Endpoint == request.Endpoint).ExecuteDeleteAsync(ct);
        return NoContent();
    }

    [HttpPost("test")]
    public async Task<IActionResult> Test(CancellationToken ct) {
        if (!await db.PushSubscriptions.AnyAsync(ct)) return NotFoundMsg("error.push.noSubscription");
        var (sent, failed, error) = await sender.SendAsync(new WebPushNotification(
            currentUser.UserId, Localizer.Get("inbox.pushTest.title"), Localizer.Get("inbox.pushTest.body"), "/settings",
            "push-test"), ct);
        return Ok(new { sent, failed, error });
    }

    [HttpGet("prefs")]
    public async Task<IActionResult> GetPrefs(CancellationToken ct) =>
        Ok(new { types = PushPrefs.Keys(PushPrefs.Parse(await userSettings.GetAsync(NotificationsPush, ct))) });
    [HttpPut("prefs")]
    public async Task<IActionResult> SavePrefs(PushPrefsRequest request, CancellationToken ct) {
        var types = PushPrefs.FromKeys(request.Types ?? [])
            .Where(t => currentUser.Has(MakiPermission.Admin) || !InboxEventTypes.IsAdminOnly(t))
            .ToHashSet();
        await userSettings.SetAsync(NotificationsPush, PushPrefs.Serialize(types), ct);
        return Ok(new { types = PushPrefs.Keys(types) });
    }

    static bool IsValid(PushSubscriptionRequest request, out string endpoint, out string p256dh, out string auth) {
        endpoint = request.Endpoint?.Trim() ?? "";
        p256dh = request.Keys?.P256dh?.Trim() ?? "";
        auth = request.Keys?.Auth?.Trim() ?? "";

        return endpoint.Length <= MaxEndpointLength && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
               uri.Scheme == Uri.UriSchemeHttps &&
               PublicAddressGuard.IsAllowedUrl(uri) &&
               DecodesTo(p256dh, 65) &&
               DecodesTo(auth, 16);
    }

    static bool DecodesTo(string base64Url, int length) {
        try { return base64Url.Length is > 0 and < 256 && Base64Url.DecodeFromChars(base64Url.TrimEnd('=')).Length == length; } catch (FormatException) { return false; }
    }
}
