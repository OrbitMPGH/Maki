namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/notifications")]

[AdminOnly]
public class NotificationsController(ILocalizer localizer, MakiDbContext db, NotificationService notifications, ILogger<NotificationsController> logger) : MakiControllerBase(localizer) {
    public record EventsDto(
        bool ChapterDownloaded, bool DownloadFailed, bool NewChapterAvailable, bool ImportCompleted, bool HealthIssue,
        bool UpdateAvailable, bool SeriesAdded = false, bool SeriesRemoved = false, bool RequestSubmitted = false,
        bool RequestResolved = false, bool ManualMatchNeeded = false, bool SeriesStatusChanged = false,
        bool SeriesArchived = false);
    public record NotificationDto(
        int Id, string Name, NotificationType Type, bool Enabled, Dictionary<string, string> Config, EventsDto Events,
        int[] TagIds, DateTime? LastAttemptAt = null, DateTime? LastSuccessAt = null, string? LastError = null,
        int ConsecutiveFailures = 0);
    public record NotificationRequest(
        string Name, NotificationType Type, bool Enabled,
        Dictionary<string, string>? Config, EventsDto Events, int[]? TagIds = null);
    [HttpGet("providers")]
    public IActionResult Providers() => Ok(notifications.Descriptors);
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok((await db.Notifications.Include(n => n.Tags).OrderBy(n => n.Id).ToListAsync(ct)).Select(ToDto));
    [HttpPost]
    public async Task<IActionResult> Create(NotificationRequest request, CancellationToken ct) {
        if (Validate(request) is { } invalid) return invalid;
        if (await ValidateTagsAsync(request, ct) is { } badTags) return badTags;
        var entity = new Notification();
        Apply(entity, request);
        db.Notifications.Add(entity);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(entity));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, NotificationRequest request, CancellationToken ct) {
        if (Validate(request) is { } invalid) return invalid;
        if (await ValidateTagsAsync(request, ct) is { } badTags) return badTags;
        var entity = await db.Notifications.Include(n => n.Tags).FirstOrDefaultAsync(n => n.Id == id, ct);
        if (entity is null) return NotFound();
        Apply(entity, request);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(entity));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var entity = await db.Notifications.FirstOrDefaultAsync(n => n.Id == id, ct);
        if (entity is null) return NotFound();
        db.Notifications.Remove(entity);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("test")]
    public async Task<IActionResult> Test(NotificationRequest request, CancellationToken ct, int? id = null) {
        if (Validate(request) is { } invalid) return invalid;
        var transient = new Notification();
        Apply(transient, request);

        var message = new NotificationMessage(
            NotificationEventType.Test, Title: Localizer.Get("notify.test.title"),
            Body: Localizer.Get("notify.test.body", new { name = request.Name }));
        var recordAs = await SavedConnectionIdAsync(id, transient, ct);
        try {
            await notifications.SendToAsync(transient, message, ct);
            if (recordAs is { } okId) await notifications.RecordResultAsync(okId, null, ct);
            return Ok(new { success = true });
        } catch (NotificationDeliveryException ex) when (ex.StatusCode is { } status) {
            await RecordFailureAsync(recordAs, ex, ct);
            const string key = "error.notifications.deliveryRejected";
            var error = Localizer.Get(key, new {
                provider = ex.Provider, status = status.ToString(Inv),
                hasDetail = Blank(ex.Detail) ? "no" : "yes", detail = ex.Detail ?? ""});
            return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code = key, error });
        } catch (InvalidOperationException ex) {
            await RecordFailureAsync(recordAs, ex, ct);
            logger.LogWarning(ex, "Test notification through {Provider} failed", request.Type);
            const string key = "error.notifications.deliveryFailed";
            return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code = key, error = Localizer.Get(key) });
        } catch (Exception ex) {
            await RecordFailureAsync(recordAs, ex, ct);
            logger.LogWarning(ex, "Test notification through {Provider} failed", request.Type);
            const string key = "error.notifications.deliveryFailed";
            return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code = key, error = Localizer.Get(key) });
        }
    }

    async Task<int?> SavedConnectionIdAsync(int? id, Notification tested, CancellationToken ct) {
        if (id is not { } savedId) return null;
        var saved = await db.Notifications.AsNoTracking().Where(n => n.Id == savedId).Select(n => new { n.Type, n.ConfigJson })
            .FirstOrDefaultAsync(ct);
        return saved is not null && saved.Type == tested.Type && saved.ConfigJson == tested.ConfigJson ? savedId : null;
    }

    async Task RecordFailureAsync(int? id, Exception ex, CancellationToken ct) {
        if (id is { } savedId) await notifications.RecordResultAsync(savedId, ex, ct);
    }

    IActionResult? Validate(NotificationRequest request) {
        if (Blank(request.Name)) return Fail("error.notifications.nameRequired");
        if (notifications.DescriptorFor(request.Type) is not { } descriptor)
            return Fail("error.notifications.unknownType");
        var config = Incoming(request.Config);
        foreach (var field in descriptor.Fields) {
            config.TryGetValue(field.Key, out var value);
            if (Blank(value)) {
                if (field.Required) return RequiredFailure(request.Type, field.Key);
                continue;
            }
            value = value.Trim();
            var isNumber = int.TryParse(value, Integer, Inv, out var number);
            var failure = field.Kind switch {
                NotificationFieldKind.Url when !IsHttpUrl(value) => Fail("error.notifications.urlMustBeHttp"),
                NotificationFieldKind.Number when !isNumber =>
                    Fail("error.notifications.fieldMustBeNumber", new { field = field.Key }),
                NotificationFieldKind.Number when (field.Min is { } min && number < min) || (field.Max is { } max && number > max) =>
                    RangeFailure(field),
                NotificationFieldKind.Boolean when !bool.TryParse(value, out _) =>
                    Fail("error.notifications.fieldMustBeBoolean", new { field = field.Key }),
                _ => null
            };
            if (failure is not null) return failure;
        }
        if (notifications.ValidateConfig(request.Type, new NotificationFields(config)) is { } key)
            return Fail(key);
        return null;
    }

    async Task<IActionResult?> ValidateTagsAsync(NotificationRequest request, CancellationToken ct) {
        var ids = TagIds(request);
        if (ids.Length == 0) return null;
        var known = await db.Tags.CountAsync(t => ids.Contains(t.Id), ct);
        return known == ids.Length ? null : Fail("error.notifications.unknownTag");
    }

    static int[] TagIds(NotificationRequest request) => (request.TagIds ?? []).Distinct().ToArray();
    IActionResult RangeFailure(NotificationField field) =>
        Fail("error.notifications.fieldOutOfRange", new {
        field = field.Key, min = (field.Min ?? int.MinValue).ToString(Inv),
        max = (field.Max ?? int.MaxValue).ToString(Inv)});
    IActionResult RequiredFailure(NotificationType type, string key) => (type, key) switch {
        (NotificationType.Discord, "webhookUrl") => Fail("error.notifications.discordWebhookUrlRequired"),
        (NotificationType.Webhook, "url") => Fail("error.notifications.webhookUrlRequired"),
        _ => Fail("error.notifications.fieldRequired", new { field = key })
    };
    static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    static Dictionary<string, string> Incoming(Dictionary<string, string>? config) {
        var result = new Dictionary<string, string>(OrdIgnoreCase);
        if (config is null) return result;
        foreach (var (key, value) in config)
            result[key] = value;
        return result;
    }

    void Apply(Notification entity, NotificationRequest request) {
        entity.Name = request.Name.Trim();
        entity.Type = request.Type;
        entity.Enabled = request.Enabled;
        entity.ConfigJson = SerializeConfig(request.Type, request.Config);
        entity.OnChapterDownloaded = request.Events.ChapterDownloaded;
        entity.OnDownloadFailed = request.Events.DownloadFailed;
        entity.OnNewChapterAvailable = request.Events.NewChapterAvailable;
        entity.OnImportCompleted = request.Events.ImportCompleted;
        entity.OnHealthIssue = request.Events.HealthIssue;
        entity.OnUpdateAvailable = request.Events.UpdateAvailable;
        entity.OnSeriesAdded = request.Events.SeriesAdded;
        entity.OnSeriesRemoved = request.Events.SeriesRemoved;
        entity.OnRequestSubmitted = request.Events.RequestSubmitted;
        entity.OnRequestResolved = request.Events.RequestResolved;
        entity.OnManualMatchNeeded = request.Events.ManualMatchNeeded;
        entity.OnSeriesStatusChanged = request.Events.SeriesStatusChanged;
        entity.OnSeriesArchived = request.Events.SeriesArchived;
        var tagIds = TagIds(request);
        foreach (var stale in entity.Tags.Where(t => !tagIds.Contains(t.TagId)).ToList()) entity.Tags.Remove(stale);
        foreach (var tagId in tagIds.Where(id => entity.Tags.All(t => t.TagId != id)))
            entity.Tags.Add(new NotificationTag { TagId = tagId });
    }

    string SerializeConfig(NotificationType type, Dictionary<string, string>? config) {
        var incoming = Incoming(config);
        Dictionary<string, string> stored = [];
        foreach (var field in notifications.DescriptorFor(type)?.Fields ?? [])
            if (incoming.TryGetValue(field.Key, out var value) && !Blank(value))
                stored[field.Key] = value.Trim();
        return JsonSerializer.Serialize(stored);
    }

    NotificationDto ToDto(Notification n) {
        var fields = NotificationConfig.Fields(n.ConfigJson);
        Dictionary<string, string> config = [];
        foreach (var field in notifications.DescriptorFor(n.Type)?.Fields ?? [])
            if (fields[field.Key] is { } value) config[field.Key] = value;
        return new NotificationDto(
        n.Id, n.Name, n.Type, n.Enabled, config,
        new EventsDto(
            n.OnChapterDownloaded, n.OnDownloadFailed, n.OnNewChapterAvailable, n.OnImportCompleted, n.OnHealthIssue,
            n.OnUpdateAvailable, n.OnSeriesAdded, n.OnSeriesRemoved, n.OnRequestSubmitted, n.OnRequestResolved,
            n.OnManualMatchNeeded, n.OnSeriesStatusChanged, n.OnSeriesArchived),
        n.Tags.Select(t => t.TagId).Order().ToArray(), n.LastAttemptAt, n.LastSuccessAt, n.LastError, n.ConsecutiveFailures);
    }
}
