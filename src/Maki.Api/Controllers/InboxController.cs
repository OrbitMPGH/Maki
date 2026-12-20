namespace Maki.Api.Controllers;

public record InboxItemDto(
    int Id, string Type, string Level, string Title, string Body, int? SeriesId, int? ChapterId, string? Url, string? CoverUrl,
    DateTime CreatedAt, bool Read, InboxBadgeDto? Badge = null, int RepeatCount = 1);

public record InboxBadgeDto(string Icon, int Tier);
public record InboxPageDto(IReadOnlyList<InboxItemDto> Items, int Unread, int? NextCursor);

[ApiController, Route("api/v1/inbox")]
public class InboxController(
    MakiDbContext db, IUserSettings userSettings, ICurrentUser currentUser, InboxRenderer renderer, IRequestLocale requestLocale,
    TimeProvider time, ILocalizer localizer, InboxService? inbox = null) : ControllerBase {
    private const int MaxTake = 100;
    private const int DefaultTake = 25;
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int? before = null, [FromQuery] bool unreadOnly = false, [FromQuery] string? type = null,
        [FromQuery] int take = DefaultTake, CancellationToken ct = default) {
        take = Math.Clamp(take, 1, MaxTake);
        var query = db.UserNotifications.OwnedByScopeUser(db);
        if (before is { } cursor) query = query.Where(n => n.Id < cursor);
        if (unreadOnly) query = query.Where(n => n.ReadAt == null);
        if (ParseType(type) is { } wanted) query = query.Where(n => n.Type == wanted);
        // One extra row, only to learn whether another page exists — cheaper than a second count.
        var rows = await query.AsNoTracking().OrderByDescending(n => n.Id).Take(take + 1).ToListAsync(ct);
        var hasMore = rows.Count > take;
        var page = hasMore ? rows.Take(take).ToList() : rows;
        var series = await SeriesForAsync(page, ct);
        return Ok(new InboxPageDto(page.Select(n => ToDto(n, series)).ToList(), await UnreadAsync(ct), hasMore ? page[^1].Id : null));
    }

    private async Task<Dictionary<int, SeriesLine>> SeriesForAsync(List<UserNotification> page, CancellationToken ct) {
        var ids = page.Where(n => n.SeriesId is not null).Select(n => n.SeriesId!.Value).Distinct().ToList();
        if (ids.Count == 0) return [];
        var rows = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        // The caller's own title preference, the same one the library and the series page use. A
        // notification naming a series in English while every other surface names it in Japanese was
        // the old behaviour, and it fell out of the title being frozen into the row at write time.
        var titleLanguage = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        return rows.ToDictionary(
            s => s.Id,
            s => new SeriesLine(SeriesDto.DisplayTitleFor(s, titleLanguage), SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh)));
    }

    private record SeriesLine(string Title, string? CoverUrl);
    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct) => Ok(new { count = await UnreadAsync(ct) });
    [HttpPost("{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct) {
        if (await LiveIdAsync(id, ct) is not { } live) {
            // Not there, or not the caller's. Both answer the same way: there is nothing unread with
            // that id for you. Distinguishing them would confirm another user's notification by its id.
            return NotFound();
        }
        await db.UserNotifications.Where(n => n.Id == live && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, time.GetUtcNow().UtcDateTime), ct);
        return NoContent();
    }

    private async Task<int?> LiveIdAsync(int id, CancellationToken ct) {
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
        Ok(InboxPrefsSpec.Parse(await userSettings.GetAsync(SettingKeys.NotificationsInbox, ct)));
    [HttpPut("prefs")]
    public async Task<IActionResult> SavePrefs([FromBody] InboxPrefsSpec spec, CancellationToken ct) {
        // Rejected rather than coerced: unlike an unknown event-type key, this one is a single
        // visible control, and silently storing "All" for a client that asked for something else
        // would leave the picker disagreeing with what actually gets delivered.
        // Absent is fine and means "no opinion" — a client built before this setting existed sends
        // no such field, and must not be 400'd out of saving the switches it does know about.
        if (!string.IsNullOrWhiteSpace(spec.SeriesDefault) && !SeriesDefaults.IsAllowed(spec.SeriesDefault))
            return this.Fail(localizer, "error.inbox.unknownSeriesDefault", new { allowed = string.Join(", ", SeriesDefaults.Allowed) });
        var merged = spec.Merge();
        // Silently drop admin-only types from a non-admin's spec rather than rejecting the whole
        // save: the client hides those switches, so a stored value for one can only come from an
        // account that was demoted after setting it, and refusing the save would strand them.
        if (!currentUser.Has(MakiPermission.Admin))
            merged = merged with {
                Types = merged.Types!
                    .Where(kv => !InboxEventTypes.All.Any(t => InboxEventTypes.IsAdminOnly(t) && InboxEventTypes.Key(t) == kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
            };
        await userSettings.SetAsync(SettingKeys.NotificationsInbox, InboxPrefsSpec.Serialize(merged), ct);
        return Ok(InboxPrefsSpec.Parse(await userSettings.GetAsync(SettingKeys.NotificationsInbox, ct)));
    }

    private Task<int> UnreadAsync(CancellationToken ct) =>
        db.UserNotifications.OwnedByScopeUser(db).CountAsync(n => n.ReadAt == null, ct);
    private static InboxEventType? ParseType(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : InboxEventTypes.All.Cast<InboxEventType?>()
                .FirstOrDefault(t => string.Equals(InboxEventTypes.Key(t!.Value), key, StringComparison.OrdinalIgnoreCase));
    private InboxItemDto ToDto(UserNotification n, Dictionary<int, SeriesLine> series) {
        var line = n.SeriesId is { } sid ? series.GetValueOrDefault(sid) : null;
        var (title, body) = renderer.Render(requestLocale.Locale, n.MessageKey, n.ParamsJson, n.Title, n.Body, line?.Title);
        return new InboxItemDto(
            n.Id, InboxEventTypes.Key(n.Type), n.Level.ToString().ToLowerInvariant(), title, body, n.SeriesId, n.ChapterId, n.Url,
            line?.CoverUrl, n.CreatedAt, n.ReadAt is not null,
            n.Type == InboxEventType.AchievementUnlocked ? BadgeFor(n.ParamsJson) : null, n.RepeatCount);
    }

    private static InboxBadgeDto? BadgeFor(string? paramsJson) {
        if (string.IsNullOrEmpty(paramsJson)) return null;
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
