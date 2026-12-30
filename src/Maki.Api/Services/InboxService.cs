using System.Collections.Concurrent;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Localization;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Writes in-app notifications and pushes them to whoever is connected.
/// <para>
/// Deliberately parallel to <see cref="NotificationService"/> rather than folded into it. That one
/// fans out to Discord and webhooks, which are instance-wide chat channels with no recipient: giving
/// them achievements, level-ups and per-user request outcomes would drown the download reports they
/// exist for. The two systems share raise <em>sites</em> and nothing else.
/// </para>
/// <para>
/// A singleton that opens its own scope per raise, because the callers include other singletons
/// (<see cref="DownloadBatchNotifier"/>), hosted services and Quartz jobs. That scope is unrestricted,
/// so every write names its user explicitly and the <c>IUserOwned</c> stamp never fires.
/// </para>
/// </summary>
public class InboxService(
    IServiceScopeFactory scopeFactory,
    InboxAudienceResolver audiences,
    EventBroadcaster events,
    WebPushSender push,
    TimeProvider time,
    ILogger<InboxService> logger)
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>How long a stacked row's old id still leads to the row that replaced it.</summary>
    internal static readonly TimeSpan ReplacementMemory = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<int, (int NewId, DateTime At)> _replacements = new();

    /// <summary>
    /// The row that replaced <paramref name="id"/> when a repeat stacked onto it, followed through later
    /// repeats, or null. Lets a reader who opened or dismissed the row just as a repeat landed act on its
    /// replacement instead of getting a 404 and leaving it unread. Kept in memory: the race lasts seconds.
    /// </summary>
    public int? ReplacementOf(int id)
    {
        int? found = null;
        for (var hops = 0; hops < 64 && _replacements.TryGetValue(id, out var next); hops++)
        {
            found = id = next.NewId;
        }

        return found;
    }

    private void RememberReplacements(List<(int OldId, UserNotification Row)> replaced, DateTime now)
    {
        foreach (var (oldId, row) in replaced)
        {
            _replacements[oldId] = (row.Id, now);
        }

        foreach (var (oldId, entry) in _replacements)
        {
            if (now - entry.At > ReplacementMemory)
            {
                _replacements.TryRemove(oldId, out _);
            }
        }
    }

    /// <summary>
    /// Fire-and-forget raise for hot paths (the download loop, jobs). Detached from the caller's
    /// scope and cancellation, and swallowing its own failures: a notification must never be the
    /// reason a download or a job fails. Virtual so tests can record without a database.
    /// </summary>
    public virtual void Raise(InboxEventType type, InboxMessage message, InboxAudience audience)
    {
        _ = Task.Run(() => RaiseAsync(type, message, audience, CancellationToken.None));
    }

    /// <summary>
    /// Fire-and-forget raise at whoever tracks a series, for callers that hold a series id but not
    /// its root folder. The lookup runs in this service's own unrestricted scope, the same place
    /// <c>EventBroadcaster.AudienceForAsync</c> resolves its audience, so it does not inherit the
    /// caller's filters. Callers that already have the root folder should pass
    /// <see cref="InboxAudience.SeriesTrackers"/> directly and save the query.
    /// </summary>
    public virtual void RaiseForSeries(InboxEventType type, InboxMessage message, int seriesId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var rootFolderId = await db.Series
                    .IgnoreQueryFilters()
                    .Where(s => s.Id == seriesId)
                    .Select(s => (int?)s.RootFolderId)
                    .FirstOrDefaultAsync(CancellationToken.None);

                if (rootFolderId is not { } folder)
                {
                    return;
                }

                await RaiseAsync(type, message, InboxAudience.SeriesTrackers(seriesId, folder));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not raise inbox notification {Event} for series {SeriesId}", type, seriesId);
            }
        });
    }

    /// <param name="pushDevices">
    /// For a <see cref="InboxAudienceKind.User"/> audience: the devices to push to instead of the
    /// user's current subscriptions, for an alert about a revocation that just forgot them.
    /// </param>
    public virtual async Task RaiseAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default,
        IReadOnlyList<PushDevice>? pushDevices = null)
    {
        try
        {
            await RaiseOrThrowAsync(type, message, audience, ct, pushDevices);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not raise inbox notification {Event}", type);
        }
    }

    /// <summary>
    /// <see cref="RaiseAsync"/> without the catch, for a caller that must know the rows were written
    /// before it records that the work is done.
    /// </summary>
    public virtual Task RaiseOrThrowAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default,
        IReadOnlyList<PushDevice>? pushDevices = null) =>
        RaiseCoreAsync(type, message, audience, null, ct, pushDevices);

    /// <summary>
    /// <see cref="RaiseOrThrowAsync"/> that also saves what <paramref name="alongside"/> changes on the same context, in the
    /// same save as the rows: both land or neither does. When nobody gets a row, it is saved on its own.
    /// </summary>
    public virtual async Task RaiseAlongsideAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, Action<MakiDbContext> alongside, CancellationToken ct = default)
    {
        if (!await RaiseCoreAsync(type, message, audience, alongside, ct, null))
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            alongside(db);
            await db.SaveChangesAsync(ct);
        }
    }

    /// <returns>Whether rows were written, with <paramref name="alongside"/>'s changes in the same save.</returns>
    private async Task<bool> RaiseCoreAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, Action<MakiDbContext>? alongside, CancellationToken ct,
        IReadOnlyList<PushDevice>? pushDevices)
    {
        if (type == InboxEventType.Unknown)
        {
            return false;
        }

        // An admin-only event raised at a non-admin audience means a call site named the wrong rule.
        // Delivering it anyway would show a reader the shape of the instance's internals, so it is
        // caught here rather than trusted to every call site.
        if (InboxEventTypes.IsAdminOnly(type) && audience.Kind != InboxAudienceKind.Admins)
        {
            logger.LogWarning(
                "Inbox event {Event} is admin-only but was raised for {Audience}; dropped", type, audience.Kind);
            return false;
        }

        var recipients = await audiences.ResolveAsync(audience, ct);
        if (recipients.Count == 0)
        {
            return false;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        // One query for every recipient's prefs rows rather than a scope+query per recipient
        // (recipients.Count can be every admin, or every tracker of a popular series).
        var prefRows = await db.UserSettings
            .AsNoTracking()
            .Where(s => recipients.Contains(s.UserId) &&
                        (s.Key == SettingKeys.NotificationsInbox || s.Key == SettingKeys.NotificationsPush ||
                         s.Key == SettingKeys.UiTitleLanguage))
            .Select(s => new { s.UserId, s.Key, s.Value })
            .ToListAsync(ct);
        var prefsByUser = prefRows.Where(s => s.Key == SettingKeys.NotificationsInbox)
            .ToDictionary(s => s.UserId, s => s.Value);
        var pushByUser = prefRows.Where(s => s.Key == SettingKeys.NotificationsPush)
            .ToDictionary(s => s.UserId, s => s.Value);
        var titleLanguageByUser = prefRows.Where(s => s.Key == SettingKeys.UiTitleLanguage)
            .ToDictionary(s => s.UserId, s => s.Value);

        var specByUser = recipients.ToDictionary(
            userId => userId,
            userId => InboxPrefsSpec.Parse(prefsByUser.GetValueOrDefault(userId)));

        var wanted = recipients.Where(userId => specByUser[userId].Wants(type)).ToList();

        if (wanted.Count == 0)
        {
            return false;
        }

        // The per-series layer runs second on purpose: it only ever removes recipients, so a
        // type switched off globally cannot be switched back on by pinning one series to All.
        // A finished month only names its most read series, so muting that one does not hold it back.
        if (message.SeriesId is { } seriesId && type != InboxEventType.RewindReady)
        {
            wanted = await FilterBySeriesModeAsync(db, type, wanted, seriesId, specByUser, ct);

            if (wanted.Count == 0)
            {
                return false;
            }
        }

        // English written alongside the key, from the same scope this raise already opened.
        // Not a translation: it is what a reader sees if a key ever leaves the catalogue, and it
        // keeps every row readable in logs and in an admin's database without a render step.
        var renderer = scope.ServiceProvider.GetRequiredService<InboxRenderer>();
        var series = message.SeriesId is { } sid
            ? await db.Series.AsNoTracking()
                .Where(x => x.Id == sid)
                .Select(x => new
                {
                    x.Id, x.Title, x.OriginalTitle, x.AltTitles, x.CoverPath, x.LastMetadataRefresh, x.RootFolderId,
                })
                .FirstOrDefaultAsync(ct)
            : null;
        var seriesTitle = series?.Title;
        var paramsJson = InboxRenderer.Serialize(message.Params);
        var (englishTitle, englishBody) = renderer.Render(
            SupportedLanguages.Default, message.Key, paramsJson,
            message.UnkeyedTitle ?? string.Empty, message.UnkeyedBody ?? string.Empty, seriesTitle);

        var now = time.GetUtcNow().UtcDateTime;
        // One raise at a time from the lookup to the save, or two repeats landing together both find
        // the same row and one count is lost, or both find none and the stack splits in two.
        await _writeGate.WaitAsync(ct);
        var rows = new List<UserNotification>();
        var replaced = new List<(int OldId, UserNotification Row)>();
        try
        {
            var stacks = await FindStacksAsync(db, type, message, wanted, paramsJson, now, renderer, seriesTitle, ct);
            // Only a replace needs one: the conditional delete and the insert land together or not at all.
            await using var transaction = stacks.Count > 0 ? await db.Database.BeginTransactionAsync(ct) : null;
            foreach (var userId in wanted)
            {
                // The gate does not cover the user's own requests: a row read or dismissed since the
                // lookup is left as they left it, and this event starts a fresh row instead.
                if (stacks.TryGetValue(userId, out var stack) &&
                    await db.UserNotifications.IgnoreQueryFilters()
                        .Where(n => n.Id == stack.ReplacesId && n.ReadAt == null)
                        .ExecuteDeleteAsync(ct) == 1)
                {
                    rows.Add(stack.Row);
                    replaced.Add((stack.ReplacesId, stack.Row));
                    continue;
                }

                rows.Add(new UserNotification
                {
                    UserId = userId,
                    Type = type,
                    Level = message.Level,
                    MessageKey = message.Key,
                    ParamsJson = paramsJson,
                    Title = englishTitle,
                    Body = englishBody,
                    SeriesId = message.SeriesId,
                    ChapterId = message.ChapterId,
                    Url = message.Url,
                    CreatedAt = now,
                });
            }

            db.UserNotifications.AddRange(rows);
            alongside?.Invoke(db);
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }

            RememberReplacements(replaced, now);
        }
        finally
        {
            _writeGate.Release();
        }

        // The rows are saved by here, so a push that fails is only a missed toast. It must not
        // surface as a failed raise to a caller that retries on failure and would write them twice.
        try
        {
            // Pushed after the save so the id is real and a client that reloads instead of patching
            // its cache sees the same row it was just told about. One grouped count rather than one
            // per recipient — a popular series can resolve to every account on the instance.
            var unreadByUser = await db.UserNotifications
                .IgnoreQueryFilters()
                .Where(n => wanted.Contains(n.UserId) && n.ReadAt == null)
                .GroupBy(n => n.UserId)
                .Select(g => new { UserId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

            // Rendered per recipient, not once: this is the same row going to several people who do
            // not necessarily read the same language, and the push is what the bell shows before any
            // fetch happens. Getting it wrong here means the toast is in one language and the list
            // it lands in is in another.
            var locales = scope.ServiceProvider.GetRequiredService<IUserLocaleResolver>();
            var rendered = new List<(UserNotification Row, string Title, string Body)>(rows.Count);
            foreach (var row in rows)
            {
                var locale = await locales.ResolveAsync(row.UserId, ct);
                var (title, body) = renderer.Render(
                    locale, row.MessageKey, row.ParamsJson, row.Title, row.Body, seriesTitle);
                rendered.Add((row, title, body));
            }

            // Pushes leave the write gate, so a repeat raised just after this one can have replaced
            // the row and pushed already. Sending this one now would put the older count back on the
            // phone, which replaces by series tag, so a row that is gone is not pushed at all.
            if (InboxStacking.Stacks(type, message))
            {
                var ids = rows.Select(r => r.Id).ToList();
                var live = await db.UserNotifications.IgnoreQueryFilters()
                    .Where(n => ids.Contains(n.Id)).Select(n => n.Id).ToListAsync(ct);
                rendered.RemoveAll(r => !live.Contains(r.Row.Id));
            }

            // Only an audience resolved against the series' own folder is known to see it. Asking for
            // anyone else would be a query each, and the toast then shows the title and body alone.
            var visible = series is not null && audience.Kind == InboxAudienceKind.SeriesTrackers
                && audience.RootFolderId == series.RootFolderId;
            var toRead = visible ? await ToReadAsync(db, message, wanted, ct) : [];

            foreach (var (row, title, body) in rendered)
            {
                var unread = unreadByUser.GetValueOrDefault(row.UserId, 1);
                if (PushPrefs.Parse(pushByUser.GetValueOrDefault(row.UserId)).Contains(type))
                {
                    push.Enqueue(new WebPushNotification(row.UserId, title, body, row.Url ?? "/notifications",
                        row.SeriesId is { } pushSeries ? $"series-{pushSeries}" : null,
                        audience.Kind == InboxAudienceKind.User ? pushDevices : null));
                }

                var payload = InboxNotificationPush.From(row, unread) with { Title = title, Body = body };
                if (visible)
                {
                    var ownTitle = SeriesDto.DisplayTitleFor(
                        series!.Title, series.OriginalTitle, series.AltTitles, titleLanguageByUser.GetValueOrDefault(row.UserId));
                    payload = payload with
                    {
                        CoverUrl = SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
                        SeriesTitle = ownTitle,
                        News = renderer.RenderNews(
                            await locales.ResolveAsync(row.UserId, ct), row.MessageKey, row.ParamsJson, ownTitle),
                        ReadChapterId = toRead.TryGetValue(row.UserId, out var chapterId) ? chapterId : null,
                    };
                }

                await events.InboxNotification(row.UserId, payload);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Saved inbox notification {Event} but could not push it", type);
        }

        return true;
    }

    /// <summary>
    /// The chapter the toast's Read opens, by recipient: the same rule as the feed's, for one event and
    /// everyone who gets it in at most two queries.
    /// </summary>
    private static async Task<Dictionary<int, int>> ToReadAsync(
        MakiDbContext db, InboxMessage message, List<int> recipients, CancellationToken ct)
    {
        if (message.Key == InboxEventTypes.ChaptersDownloadedKey && message.SeriesId is { } seriesId)
        {
            var next = await new ContinueReadingService(db).NextIdsForAsync([seriesId], recipients, ct);
            return next.ToDictionary(n => n.Key.UserId, n => n.Value);
        }

        if (message.Key != InboxEventTypes.ChapterDownloadedKey || message.ChapterId is not { } chapterId
            || !await db.Chapters.AnyAsync(c => c.Id == chapterId && c.ChapterFileId != null, ct))
        {
            return [];
        }

        var finished = await db.ChapterProgress
            .Where(p => p.ChapterId == chapterId && p.Completed && recipients.Contains(p.UserId))
            .Select(p => p.UserId)
            .ToListAsync(ct);
        return recipients.Except(finished).ToDictionary(userId => userId, _ => chapterId);
    }

    /// <summary>
    /// For each recipient with an unread row of the same type, series and message key from within
    /// <see cref="InboxStacking.Window"/>, that row's id and the row to replace it with. Replaced
    /// rather than updated, because the feed orders and pages by id: an updated row would keep its
    /// place below everything raised since. The replacement stays unread, so the badge does not move.
    /// </summary>
    private static async Task<Dictionary<int, (int ReplacesId, UserNotification Row)>> FindStacksAsync(
        MakiDbContext db, InboxEventType type, InboxMessage message, List<int> recipients, string? paramsJson,
        DateTime now, InboxRenderer renderer, string? seriesTitle, CancellationToken ct)
    {
        if (!InboxStacking.Stacks(type, message))
        {
            return [];
        }

        var since = now - InboxStacking.Window;
        var candidates = await db.UserNotifications
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(n => recipients.Contains(n.UserId) && n.ReadAt == null && n.Type == type &&
                        n.SeriesId == message.SeriesId && n.MessageKey == message.Key && n.CreatedAt >= since)
            .ToListAsync(ct);

        var stacks = new Dictionary<int, (int, UserNotification)>();
        foreach (var old in candidates.GroupBy(n => n.UserId)
                     .Select(g => g.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).First()))
        {
            var merged = InboxStacking.MergeParams(old.ParamsJson, paramsJson);
            var (title, body) = renderer.Render(
                SupportedLanguages.Default, message.Key, merged,
                message.UnkeyedTitle ?? string.Empty, message.UnkeyedBody ?? string.Empty, seriesTitle);

            stacks[old.UserId] = (old.Id, new UserNotification
            {
                UserId = old.UserId,
                Type = type,
                Level = InboxStacking.MergeLevel(old.Level, message.Level),
                MessageKey = message.Key,
                ParamsJson = merged,
                Title = title,
                Body = body,
                SeriesId = message.SeriesId,
                ChapterId = message.ChapterId,
                Url = message.Url,
                CreatedAt = now,
                RepeatCount = old.RepeatCount + 1,
            });
        }

        return stacks;
    }

    /// <summary>
    /// Narrows recipients to the ones who want to hear about <em>this series</em>, per their
    /// <see cref="SeriesNotificationMode"/> for it, falling back to their global
    /// <c>InboxPrefsSpec.SeriesDefault</c> where they have expressed no opinion.
    /// <para>
    /// Keyed off <c>InboxMessage.SeriesId</c> rather than a list of event types, so a series-scoped
    /// event added later is covered without a second place to remember. The one carve-out is
    /// <c>InboxEventTypes.IsOperational</c>: an admin keeps receiving those however they set the
    /// series, since a muted series whose downloads are broken is still broken.
    /// </para>
    /// <para>
    /// Note what this does to <see cref="InboxAudienceKind.SeriesTrackers"/>' admin fallback: an
    /// admin who sets their default to Reading has no progress rows for a series nobody tracks, so
    /// they stop hearing about it. That is the setting working, not a hole in the audience rule.
    /// </para>
    /// </summary>
    private static async Task<List<int>> FilterBySeriesModeAsync(
        MakiDbContext db,
        InboxEventType type,
        List<int> recipients,
        int seriesId,
        IReadOnlyDictionary<int, InboxPrefsSpec> specByUser,
        CancellationToken ct)
    {
        // IgnoreQueryFilters throughout, same as every other read here: the scope is unrestricted
        // and each query names its users explicitly. Absent row = Default = follow the global.
        var modes = await db.UserSeriesStates
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.SeriesId == seriesId && recipients.Contains(s.UserId))
            .Select(s => new { s.UserId, s.NotificationMode })
            .ToDictionaryAsync(x => x.UserId, x => x.NotificationMode, ct);

        // GetValueOrDefault lands on Default (0) for a user with no row, which is the same answer
        // as an explicitly stored Default: consult their global setting.
        static SeriesNotificationMode Effective(SeriesNotificationMode mode, InboxPrefsSpec spec) =>
            mode == SeriesNotificationMode.Default ? spec.ResolvedSeriesDefault : mode;

        var effective = recipients.ToDictionary(
            userId => userId,
            userId => Effective(modes.GetValueOrDefault(userId), specByUser[userId]));

        // Only pay for the "who is reading this" queries when somebody's answer depends on them,
        // which on an instance nobody has reconfigured is never.
        var reading = effective.Values.Contains(SeriesNotificationMode.Reading)
            ? await ReadersOfAsync(db, recipients, seriesId, ct)
            : [];

        // A failed download still reaches the people who can fix it, whatever they set the series
        // to. Muting is a reading preference, not an ops switch.
        var exempt = InboxEventTypes.IsOperational(type)
            ? await AdminsAmongAsync(db, recipients, ct)
            : [];

        return recipients
            .Where(userId => exempt.Contains(userId) || effective[userId] switch
            {
                SeriesNotificationMode.Muted => false,
                SeriesNotificationMode.Reading => reading.Contains(userId),
                _ => true,
            })
            .ToList();
    }

    /// <summary>
    /// Which of <paramref name="recipients"/> hold the Admin bit. Tests the flag directly rather
    /// than through <c>MakiPermissions.Grants</c> so it translates to SQL, the same way
    /// <see cref="InboxAudienceResolver"/> does — Admin is the one flag where the bare bit test and
    /// the grant semantics agree. No usable-account filter: these ids already came back from the
    /// resolver, which applied it.
    /// </summary>
    private static async Task<HashSet<int>> AdminsAmongAsync(
        MakiDbContext db, List<int> recipients, CancellationToken ct) =>
        [.. await db.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => recipients.Contains(u.Id) && (u.Permissions & MakiPermission.Admin) != 0)
            .Select(u => u.Id)
            .ToListAsync(ct)];

    /// <summary>
    /// Which of <paramref name="recipients"/> is still reading the series: they have progress on it
    /// — from the built-in reader (<see cref="ChapterProgress"/>) or a Kavita high-water mark
    /// (<see cref="ReadingState"/>) — and have not marked it finished. Being caught up still counts;
    /// a reader waiting on the next chapter is exactly who the notification is for.
    /// </summary>
    private static async Task<HashSet<int>> ReadersOfAsync(
        MakiDbContext db, List<int> recipients, int seriesId, CancellationToken ct)
    {
        var progressed = await db.ChapterProgress
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => p.SeriesId == seriesId && recipients.Contains(p.UserId))
            .Select(p => p.UserId)
            .Distinct()
            .ToListAsync(ct);

        var states = await db.ReadingStates
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.SeriesId == seriesId && recipients.Contains(r.UserId))
            .Select(r => new { r.UserId, r.Finished })
            .ToListAsync(ct);

        var reading = progressed.Concat(states.Select(r => r.UserId)).ToHashSet();
        reading.ExceptWith(states.Where(r => r.Finished).Select(r => r.UserId));
        return reading;
    }
}

/// <summary>
/// What a client receives over SignalR: the row it would have got from the REST feed, plus the
/// recipient's new unread count so the badge doesn't need a second round trip to update. The last four
/// are null when it is not known without a query per recipient whether they may see the series.
/// </summary>
public record InboxNotificationPush(
    int Id,
    string Type,
    string Level,
    string Title,
    string Body,
    int? SeriesId,
    int? ChapterId,
    string? Url,
    DateTime CreatedAt,
    int Unread,
    int RepeatCount = 1,
    string? Stack = null,
    string? CoverUrl = null,
    string? SeriesTitle = null,
    string? News = null,
    int? ReadChapterId = null)
{
    public static InboxNotificationPush From(UserNotification row, int unread) => new(
        row.Id,
        InboxEventTypes.Key(row.Type),
        row.Level.ToString().ToLowerInvariant(),
        row.Title,
        row.Body,
        row.SeriesId,
        row.ChapterId,
        row.Url,
        row.CreatedAt,
        unread,
        row.RepeatCount,
        InboxStacking.StackKey(row.Type, row.SeriesId, row.MessageKey));
}
