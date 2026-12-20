namespace Maki.Api.Controllers;

public record InboxItemDto(
    int Id, string Type, string Level, string Title, string Body, int? SeriesId, int? ChapterId, string? Url, string? CoverUrl,
    DateTime CreatedAt, bool Read, InboxBadgeDto? Badge = null, int RepeatCount = 1);

public record InboxBadgeDto(string Icon, int Tier);
public record InboxPageDto(IReadOnlyList<InboxItemDto> Items, int Unread, int? NextCursor);

[ApiController, Route("api/v1/inbox")]
public class InboxController(
    MakiDbContext db, IUserSettings userSettings, ICurrentUser currentUser, InboxRenderer renderer, IRequestLocale requestLocale,
    TimeProvider time, ILocalizer localizer, InboxService? inbox = null) : MakiControllerBase(localizer) {
    const int MaxTake = 100;
    const int DefaultTake = 25;
    [HttpGet]
    public async Task<IActionResult> List(
        int? before = null, bool unreadOnly = false, string? type = null,
        int take = DefaultTake, CancellationToken ct = default) {
        take = Clamp(take, 1, MaxTake);
        var query = db.UserNotifications.OwnedByScopeUser(db);
        if (before is { } cursor) query = query.Where(n => n.Id < cursor);
        if (unreadOnly) query = query.Where(n => n.ReadAt == null);
        if (ParseType(type) is { } wanted) query = query.Where(n => n.Type == wanted);

        var rows = await query.AsNoTracking().OrderByDescending(n => n.Id).Take(take + 1).ToListAsync(ct);
        var hasMore = rows.Count > take;
        var page = hasMore ? rows.Take(take).ToList() : rows;
        var series = await SeriesForAsync(page, ct);
        return Ok(new InboxPageDto(page.Select(n => ToDto(n, series)).ToList(), await UnreadAsync(ct), hasMore ? page[^1].Id : null));
    }

    async Task<Dictionary<int, SeriesLine>> SeriesForAsync(List<UserNotification> page, CancellationToken ct) {
        var ids = page.Where(n => n.SeriesId is not null).Select(n => n.SeriesId!.Value).Distinct().ToList();
        if (ids.Count == 0) return [];
        var rows = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);

        var titleLanguage = await userSettings.GetAsync(UiTitleLanguage, ct);
        return rows.ToDictionary(
            s => s.Id,
            s => new SeriesLine(SeriesDto.DisplayTitleFor(s, titleLanguage), SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh)));
    }

    record SeriesLine(string Title, string? CoverUrl);
    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct) => Ok(new { count = await UnreadAsync(ct) });
    [HttpPost("{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct) {
        if (await LiveIdAsync(id, ct) is not { } live) {

            return NotFound();
        }
        await db.UserNotifications.Where(n => n.Id == live && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, time.GetUtcNow().UtcDateTime), ct);
        return NoContent();
    }

    async Task<int?> LiveIdAsync(int id, CancellationToken ct) {
        if (await db.UserNotifications.AnyAsync(n => n.Id == id, ct)) return id;
        return inbox?.ReplacementOf(id) is { } next && await db.UserNotifications.AnyAsync(n => n.Id == next, ct) ? next : null;
    }

    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct) {
        var now = time.GetUtcNow().UtcDateTime;
        var updated = await db.UserNotifications.Where(n => n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);
        return Ok(new { marked = updated });
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Dismiss(int id, CancellationToken ct) {
        var deleted = await db.UserNotifications.Where(n => n.Id == id).ExecuteDeleteAsync(ct);
        if (deleted == 0 && inbox?.ReplacementOf(id) is { } next)
            deleted = await db.UserNotifications.Where(n => n.Id == next).ExecuteDeleteAsync(ct);
        return deleted == 0 ? NotFound() : NoContent();
    }

    [HttpDelete]
    public async Task<IActionResult> Clear(CancellationToken ct) {
        var deleted = await db.UserNotifications.ExecuteDeleteAsync(ct);
        return Ok(new { deleted });
    }

    [HttpGet("prefs")]
    public async Task<IActionResult> GetPrefs(CancellationToken ct) =>
        Ok(InboxPrefsSpec.Parse(await userSettings.GetAsync(NotificationsInbox, ct)));
    [HttpPut("prefs")]
    public async Task<IActionResult> SavePrefs(InboxPrefsSpec spec, CancellationToken ct) {

        if (!Blank(spec.SeriesDefault) && !SeriesDefaults.IsAllowed(spec.SeriesDefault))
            return Fail("error.inbox.unknownSeriesDefault", new { allowed = string.Join(", ", SeriesDefaults.Allowed) });
        var merged = spec.Merge();

        if (!currentUser.Has(MakiPermission.Admin))
            merged = merged with {
                Types = merged.Types!
                    .Where(kv => !InboxEventTypes.All.Any(t => InboxEventTypes.IsAdminOnly(t) && InboxEventTypes.Key(t) == kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
            };
        await userSettings.SetAsync(NotificationsInbox, InboxPrefsSpec.Serialize(merged), ct);
        return Ok(InboxPrefsSpec.Parse(await userSettings.GetAsync(NotificationsInbox, ct)));
    }

    Task<int> UnreadAsync(CancellationToken ct) =>
        db.UserNotifications.OwnedByScopeUser(db).CountAsync(n => n.ReadAt == null, ct);
    static InboxEventType? ParseType(string? key) =>
        Blank(key)
            ? null
            : InboxEventTypes.All.Cast<InboxEventType?>()
                .FirstOrDefault(t => string.Equals(InboxEventTypes.Key(t!.Value), key, OrdinalIgnoreCase));
    InboxItemDto ToDto(UserNotification n, Dictionary<int, SeriesLine> series) {
        var line = n.SeriesId is { } sid ? series.GetValueOrDefault(sid) : null;
        var (title, body) = renderer.Render(requestLocale.Locale, n.MessageKey, n.ParamsJson, n.Title, n.Body, line?.Title);
        return new InboxItemDto(
            n.Id, InboxEventTypes.Key(n.Type), n.Level.ToString().ToLowerInvariant(), title, body, n.SeriesId, n.ChapterId, n.Url,
            line?.CoverUrl, n.CreatedAt, n.ReadAt is not null,
            n.Type == InboxEventType.AchievementUnlocked ? BadgeFor(n.ParamsJson) : null, n.RepeatCount);
    }

    static InboxBadgeDto? BadgeFor(string? paramsJson) {
        if (Empty(paramsJson)) return null;
        try {
            using var doc = JsonDocument.Parse(paramsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("achievement", out var key)
                || key.ValueKind != JsonValueKind.String)
                return null;
            var definition = AchievementCatalog.All.FirstOrDefault(d => d.Key == key.GetString());
            if (definition is null) return null;
            var tier = root.TryGetProperty("tier", out var t) && t.TryGetInt32(out var n) ? n : 0;
            return new InboxBadgeDto(definition.Icon, tier);
        } catch (JsonException) { return null; }
    }
}
