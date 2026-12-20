namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/kosync")]

[AllowAnonymous]
public class KoreaderSyncController(
    OpdsAccessService access, KoreaderSyncService sync, KoreaderPushWriter pushes, KoreaderDocumentIndexer indexer,
    MakiDbContext db, ISchedulerFactory schedulerFactory, ILocalizer localizer, ILogger<KoreaderSyncController> logger) : MakiControllerBase(localizer) {
    const int UnauthorizedCode = 2001;
    const int RegistrationCode = 2002;
    async Task<OpdsAccess?> AuthorizeAsync(string? token, CancellationToken ct) {
        var resolved = await access.ResolveAsync(token?.Trim(), ct);
        if (resolved is not null) {
            db.Scope.SetUser(resolved.UserId, resolved.AllRootFolders);
            HttpContext.Items[typeof(OpdsAccess)] = resolved;
            return resolved;
        }
        logger.LogWarning("KOReader sync request rejected: {Method} {Path}", Request.Method, Request.Path);
        return null;
    }

    string? HeaderToken => Request.Headers["x-auth-user"].FirstOrDefault();
    ObjectResult Unauthorized401() =>
        StatusCode(StatusCodes.Status401Unauthorized, new KoreaderError(UnauthorizedCode, Localizer.Get("error.koreaderSync.unauthorized")));
    [HttpGet("healthcheck")]
    public IActionResult Healthcheck() => Ok(new { state = "OK" });
    [HttpGet("users/auth")]
    public async Task<IActionResult> Auth(CancellationToken ct) =>
        await AuthorizeAsync(HeaderToken, ct) is null ? Unauthorized401() : Ok(new { authorized = "OK" });
    [HttpPost("users/create")]
    public async Task<IActionResult> Register(KoreaderRegisterRequest? request, CancellationToken ct) {
        if (await AuthorizeAsync(request?.Username, ct) is null)
            return StatusCode(StatusCodes.Status402PaymentRequired,
                new KoreaderError(RegistrationCode, Localizer.Get("error.koreaderSync.registerWithToken")));
        return StatusCode(StatusCodes.Status201Created, new { username = request!.Username });
    }

    [HttpPut("syncs/progress")]
    public async Task<IActionResult> Push(KoreaderProgressRequest request, CancellationToken ct) {
        if (await AuthorizeAsync(HeaderToken, ct) is not { } user) return Unauthorized401();
        if (Blank(request.Document)) return BadRequest();
        var progress = request.Progress.ValueKind switch {
            JsonValueKind.String => request.Progress.GetString(),
            JsonValueKind.Number => request.Progress.GetRawText(),
            _ => null
        };
        pushes.Enqueue(user.UserId, request.Document, progress, request.Percentage, request.Device, request.DeviceId);
        return Ok(new KoreaderPushResponse(request.Document, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    [HttpGet("syncs/progress/{document}")]
    public async Task<IActionResult> Pull(string document, CancellationToken ct) {
        if (await AuthorizeAsync(HeaderToken, ct) is not { } user) return Unauthorized401();
        if (await sync.PullAsync(user.UserId, document, ct) is not { } found) {
            await KoreaderDocumentIndexJob.TriggerSoonAsync(schedulerFactory, logger, () => indexer.AnyUnindexedAsync(ct));
            return Ok(new { });
        }
        return Ok(new KoreaderProgressResponse(document, found.Progress, found.Percentage, found.Device, found.DeviceId, found.Timestamp));
    }
}
