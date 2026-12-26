using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Progress;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Maki.Api.Controllers;

/// <param name="CoverUrl">
/// The series' poster, when the notification names one that still exists and the caller can see it.
/// Resolved at read time rather than stored on the row: a poster is replaced in place by a metadata
/// refresh, and a URL frozen at write time would serve a stale cache-buster forever.
/// </param>
/// <param name="Badge">An unlocked achievement's icon key and tier, so its row shows the badge.</param>
/// <param name="SeriesTitle">The caller's own title of the series, under the same rule as <paramref name="CoverUrl"/>.</param>
/// <param name="News">The body without the series in front. Only with <paramref name="SeriesTitle"/>.</param>
/// <param name="ReadChapterId">The chapter to read now: on disk and not finished by the caller.</param>
/// <param name="Kind">What small news is folded by, see <see cref="InboxFolding"/>.</param>
/// <param name="From">What a status change went from, with <paramref name="To"/>: ongoing, completed, hiatus or cancelled.</param>
public record InboxItemDto(
    int Id,
    string Type,
    string Level,
    string Title,
    string Body,
    int? SeriesId,
    int? ChapterId,
    string? Url,
    string? CoverUrl,
    DateTime CreatedAt,
    bool Read,
    InboxBadgeDto? Badge = null,
    int RepeatCount = 1,
    string? SeriesTitle = null,
    string? News = null,
    int? ReadChapterId = null,
    string? Kind = null,
    string? From = null,
    string? To = null);

/// <param name="Icon">The achievement's icon key from <see cref="AchievementCatalog"/>.</param>
/// <param name="Tier">1-based tier, or 0 for an ungraded achievement.</param>
public record InboxBadgeDto(string Icon, int Tier);

/// <param name="NextCursor">
/// Pass back as <c>before</c> to fetch the following page. Null when the feed is exhausted.
/// </param>
public record InboxPageDto(IReadOnlyList<InboxItemDto> Items, int Unread, int? NextCursor);

/// <summary>
/// The signed-in user's notification inbox.
/// <para>
/// No <c>[Authorize]</c> attribute and no access check of its own: the fail-closed
/// <c>FallbackPolicy</c> already requires sign-in, and the global query filter on
/// <see cref="UserNotification"/> narrows every read to the caller (the hot reads repeat it through
/// <see cref="UserScopedQuery"/>, for the index, not for access). Same posture as
/// <see cref="ReadingProfilesController"/>. Nothing here is admin-gated — an inbox nobody but its
/// owner can read needs no second gate, and there is deliberately no way to read somebody else's
/// (unlike stats, where an admin genuinely needs to; a notification carries no library fact an
/// admin cannot already see).
/// </para>
/// <para>
/// Distinct from <c>NotificationsController</c>, which manages instance-wide Discord/webhook
/// connections and is admin-only.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/inbox")]
public class InboxController(
    MakiDbContext db,
    IUserSettings userSettings,
    ICurrentUser currentUser,
    InboxRenderer renderer,
    IRequestLocale requestLocale,
    TimeProvider time,
    ILocalizer localizer,
    InboxService? inbox = null,
    RemovedInboxRows? removedRows = null) : ControllerBase
{
    /// <summary>One page of the feed. Deliberately modest: the bell shows far fewer.</summary>
    private const int MaxTake = 100;

    private const int DefaultTake = 25;

    /// <summary>
    /// Newest first, paged by id rather than by offset. Ids are monotonic here (rows are only ever
    /// appended) so an id cursor cannot skip or repeat a row when something arrives mid-scroll, which
    /// an OFFSET would.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int? before = null,
        [FromQuery] bool unreadOnly = false,
        [FromQuery] string? type = null,
        [FromQuery] int take = DefaultTake,
        CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, MaxTake);

        var query = db.UserNotifications.OwnedByScopeUser(db);

        if (before is { } cursor)
        {
            query = query.Where(n => n.Id < cursor);
        }

        if (unreadOnly)
        {
            query = query.Where(n => n.ReadAt == null);
        }

        if (ParseType(type) is { } wanted)
        {
            query = query.Where(n => n.Type == wanted);
        }

        // One extra row, only to learn whether another page exists — cheaper than a second count.
        var rows = await query
            .AsNoTracking()
            .OrderByDescending(n => n.Id)
            .Take(take + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > take;
        var page = hasMore ? rows.Take(take).ToList() : rows;
        var series = await SeriesForAsync(page, ct);
        var toRead = await ToReadAsync(page, ct);

        return Ok(new InboxPageDto(
            page.Select(n => ToDto(n, series, toRead)).ToList(),
            await UnreadAsync(ct),
            hasMore ? page[^1].Id : null));
    }

    /// <summary>
    /// Poster URLs for the series named by a page of notifications, in one query.
    /// <para>
    /// Runs with the <c>Series</c> query filter <b>on</b>, which is the access check: a notification
    /// can outlive the grant that produced it (or name a series since moved to a folder the caller
    /// lost), and that must degrade to "no cover" rather than leaking the poster. A series that was
    /// deleted outright simply has no row, which lands in the same place.
    /// </para>
    /// </summary>
    private async Task<Dictionary<int, SeriesLine>> SeriesForAsync(
        List<UserNotification> page, CancellationToken ct)
    {
        var ids = page.Where(n => n.SeriesId is not null).Select(n => n.SeriesId!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.Series
            .AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .ToListAsync(ct);

        // The caller's own title preference, the same one the library and the series page use. A
        // notification naming a series in English while every other surface names it in Japanese was
        // the old behaviour, and it fell out of the title being frozen into the row at write time.
        var titleLanguage = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);

        return rows.ToDictionary(
            s => s.Id,
            s => new SeriesLine(
                SeriesDto.DisplayTitleFor(s, titleLanguage),
                SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh)));
    }

    /// <summary>
    /// The chapter each row of finished downloads leads to, by the row's id, in at most three queries for
    /// the whole page. The query filters guard it like the cover: a chapter of a series the caller cannot
    /// see is not there.
    /// </summary>
    private async Task<Dictionary<int, int>> ToReadAsync(List<UserNotification> page, CancellationToken ct)
    {
        var toRead = new Dictionary<int, int>();

        var singles = page.Where(n => n.MessageKey == InboxEventTypes.ChapterDownloadedKey && n.ChapterId is not null).ToList();
        if (singles.Count > 0)
        {
            var ids = singles.Select(n => n.ChapterId!.Value).Distinct().ToList();
            var read = db.ChapterProgress.OwnedByScopeUser(db).Where(p => p.Completed);
            var there = (await db.Chapters
                    .AsNoTracking()
                    .Where(c => ids.Contains(c.Id) && c.ChapterFileId != null && !read.Any(p => p.ChapterId == c.Id))
                    .Select(c => c.Id)
                    .ToListAsync(ct))
                .ToHashSet();
            foreach (var n in singles.Where(n => there.Contains(n.ChapterId!.Value)))
            {
                toRead[n.Id] = n.ChapterId!.Value;
            }
        }

        var batches = page.Where(n => n.MessageKey == InboxEventTypes.ChaptersDownloadedKey && n.SeriesId is not null).ToList();
        if (batches.Count > 0)
        {
            var next = await new ContinueReadingService(db).NextIdsForAsync(
                batches.Select(n => n.SeriesId!.Value).Distinct().ToList(), [currentUser.UserId], ct);
            foreach (var n in batches)
            {
                if (next.TryGetValue((currentUser.UserId, n.SeriesId!.Value), out var chapterId))
                {
                    toRead[n.Id] = chapterId;
                }
            }
        }

        return toRead;
    }

    /// <summary>What a page of notifications needs to know about one series it names.</summary>
    private record SeriesLine(string Title, string? CoverUrl);

    /// <summary>Just the badge. Its own endpoint because the header polls it without the feed.</summary>
    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct) =>
        Ok(new { count = await UnreadAsync(ct) });

    /// <summary>Idempotent: marking an already-read row changes nothing and still returns 204.</summary>
    [HttpPost("{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct)
    {
        if (await LiveIdAsync(id, ct) is not { } live)
        {
            // Not there, or not the caller's. Both answer the same way: there is nothing unread with
            // that id for you. Distinguishing them would confirm another user's notification by its id.
            return NotFound();
        }

        await db.UserNotifications
            .Where(n => n.Id == live && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, time.GetUtcNow().UtcDateTime), ct);
        return NoContent();
    }

    /// <summary>
    /// <paramref name="id"/> when the caller has that row, else the row a repeat stacked it into while
    /// the reader looked at it. The query filter keeps both to the caller's own rows.
    /// </summary>
    private async Task<int?> LiveIdAsync(int id, CancellationToken ct)
    {
        if (await db.UserNotifications.AnyAsync(n => n.Id == id, ct))
        {
            return id;
        }

        return inbox?.ReplacementOf(id) is { } next && await db.UserNotifications.AnyAsync(n => n.Id == next, ct)
            ? next
            : null;
    }

    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var updated = await db.UserNotifications
            .Where(n => n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);

        return Ok(new { marked = updated });
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Dismiss(int id, CancellationToken ct)
    {
        var row = await TakeOutAsync(id, ct);
        if (row is null && inbox?.ReplacementOf(id) is { } next)
        {
            row = await TakeOutAsync(next, ct);
        }

        if (row is null)
        {
            return NotFound();
        }

        removedRows?.Remember(id, row);
        return NoContent();
    }

    /// <summary>Deletes the caller's row and returns it as it was, for Undo; null when it is not there.</summary>
    private async Task<UserNotification?> TakeOutAsync(int id, CancellationToken ct)
    {
        var row = await db.UserNotifications.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct);
        return row is not null && await db.UserNotifications.Where(n => n.Id == id).ExecuteDeleteAsync(ct) > 0
            ? row
            : null;
    }

    /// <summary>
    /// Puts back a notification dismissed in the last day, under its old id and so in its old
    /// place in the feed. Only the user who dismissed it can.
    /// </summary>
    [HttpPost("{id:int}/restore")]
    public async Task<IActionResult> Restore(int id, CancellationToken ct)
    {
        if (removedRows?.Take(currentUser.UserId, id) is not { } row)
        {
            return NotFound();
        }

        db.UserNotifications.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // Undo offers another try, which needs the row again.
            removedRows.Remember(id, row);
            throw;
        }

        return NoContent();
    }

    /// <summary>Empties the caller's inbox. Read and unread alike — "clear all" means all.</summary>
    [HttpDelete]
    public async Task<IActionResult> Clear(CancellationToken ct)
    {
        var deleted = await db.UserNotifications.ExecuteDeleteAsync(ct);
        return Ok(new { deleted });
    }

    /// <summary>
    /// Always merged before it is returned, so the client renders every event type this build knows
    /// rather than only the ones the user has an opinion about.
    /// </summary>
    [HttpGet("prefs")]
    public async Task<IActionResult> GetPrefs(CancellationToken ct) =>
        Ok(InboxPrefsSpec.Parse(await userSettings.GetAsync(SettingKeys.NotificationsInbox, ct)));

    [HttpPut("prefs")]
    public async Task<IActionResult> SavePrefs([FromBody] InboxPrefsSpec spec, CancellationToken ct)
    {
        // Rejected rather than coerced: unlike an unknown event-type key, this one is a single
        // visible control, and silently storing "All" for a client that asked for something else
        // would leave the picker disagreeing with what actually gets delivered.
        // Absent is fine and means "no opinion" — a client built before this setting existed sends
        // no such field, and must not be 400'd out of saving the switches it does know about.
        if (!string.IsNullOrWhiteSpace(spec.SeriesDefault) && !SeriesDefaults.IsAllowed(spec.SeriesDefault))
        {
            return this.Fail(localizer, "error.inbox.unknownSeriesDefault",
                new { allowed = string.Join(", ", SeriesDefaults.Allowed) });
        }

        var merged = spec.Merge();

        // Silently drop admin-only types from a non-admin's spec rather than rejecting the whole
        // save: the client hides those switches, so a stored value for one can only come from an
        // account that was demoted after setting it, and refusing the save would strand them.
        if (!currentUser.Has(MakiPermission.Admin))
        {
            merged = merged with
            {
                Types = merged.Types!
                    .Where(kv => !InboxEventTypes.All
                        .Any(t => InboxEventTypes.IsAdminOnly(t) && InboxEventTypes.Key(t) == kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
            };
        }

        await userSettings.SetAsync(SettingKeys.NotificationsInbox, InboxPrefsSpec.Serialize(merged), ct);
        return Ok(InboxPrefsSpec.Parse(await userSettings.GetAsync(SettingKeys.NotificationsInbox, ct)));
    }

    private Task<int> UnreadAsync(CancellationToken ct) =>
        db.UserNotifications.OwnedByScopeUser(db).CountAsync(n => n.ReadAt == null, ct);

    /// <summary>
    /// Matches the camelCase key the DTOs and the preference spec use, so a client filters by the
    /// same string it was given. An unknown name yields null, which the caller reads as "no filter"
    /// rather than "match nothing" — a stale bookmark should show the feed, not an empty page.
    /// </summary>
    private static InboxEventType? ParseType(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : InboxEventTypes.All
                .Cast<InboxEventType?>()
                .FirstOrDefault(t => string.Equals(
                    InboxEventTypes.Key(t!.Value), key, StringComparison.OrdinalIgnoreCase));

    private InboxItemDto ToDto(UserNotification n, Dictionary<int, SeriesLine> series, Dictionary<int, int> toRead)
    {
        var line = n.SeriesId is { } sid ? series.GetValueOrDefault(sid) : null;
        var (title, body) = renderer.Render(
            requestLocale.Locale, n.MessageKey, n.ParamsJson, n.Title, n.Body, line?.Title);
        var (from, to) = line is null ? (null, null) : InboxFolding.StatusChange(n.MessageKey, n.ParamsJson);

        return new InboxItemDto(
            n.Id,
            InboxEventTypes.Key(n.Type),
            n.Level.ToString().ToLowerInvariant(),
            title,
            body,
            n.SeriesId,
            n.ChapterId,
            n.Url,
            line?.CoverUrl,
            n.CreatedAt,
            n.ReadAt is not null,
            n.Type == InboxEventType.AchievementUnlocked ? BadgeFor(n.ParamsJson) : null,
            n.RepeatCount,
            line?.Title,
            renderer.RenderNews(requestLocale.Locale, n.MessageKey, n.ParamsJson, line?.Title),
            toRead.TryGetValue(n.Id, out var chapterId) ? chapterId : null,
            line is null ? null : InboxFolding.KindOf(n.MessageKey),
            from,
            to);
    }

    /// <summary>Null when the row predates keyed params or names an achievement that no longer exists.</summary>
    private static InboxBadgeDto? BadgeFor(string? paramsJson)
    {
        if (string.IsNullOrEmpty(paramsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(paramsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("achievement", out var key)
                || key.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var definition = AchievementCatalog.All.FirstOrDefault(d => d.Key == key.GetString());
            if (definition is null)
            {
                return null;
            }

            var tier = root.TryGetProperty("tier", out var t) && t.TryGetInt32(out var n) ? n : 0;
            return new InboxBadgeDto(definition.Icon, tier);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
