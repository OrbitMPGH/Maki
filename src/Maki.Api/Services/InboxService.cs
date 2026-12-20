namespace Maki.Api.Services;

public class InboxService(
    IServiceScopeFactory scopeFactory, InboxAudienceResolver audiences, EventBroadcaster events, WebPushSender push,
    TimeProvider time, ILogger<InboxService> logger) {
    readonly SemaphoreSlim _writeGate = new(1, 1);
    internal static readonly TimeSpan ReplacementMemory = Hours(1);
    readonly ConcurrentDictionary<int, (int NewId, DateTime At)> _replacements = new();
    public int? ReplacementOf(int id) {
        int? found = null;
        for (var hops = 0; hops < 64 && _replacements.TryGetValue(id, out var next); hops++) found = id = next.NewId;
        return found;
    }

    void RememberReplacements(List<(int OldId, UserNotification Row)> replaced, DateTime now) {
        foreach (var (oldId, row) in replaced)
            _replacements[oldId] = (row.Id, now);
        foreach (var (oldId, entry) in _replacements)
            if (now - entry.At > ReplacementMemory) _replacements.TryRemove(oldId, out _);
    }

    public virtual void Raise(InboxEventType type, InboxMessage message, InboxAudience audience) => _ = Task.Run(() => RaiseAsync(type, message, audience, CancellationToken.None));
    public virtual void RaiseForSeries(InboxEventType type, InboxMessage message, int seriesId) => _ = Task.Run(async () => {
            try {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var rootFolderId = await db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId).Select(s => (int?)s.RootFolderId)
                    .FirstOrDefaultAsync(CancellationToken.None);
                if (rootFolderId is not { } folder) return;
                await RaiseAsync(type, message, InboxAudience.SeriesTrackers(seriesId, folder));
            } catch (Exception ex) {
                logger.LogWarning(ex, "Could not raise inbox notification {Event} for series {SeriesId}", type, seriesId);
            }
        });
    public virtual async Task RaiseAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default,
        IReadOnlyList<PushDevice>? pushDevices = null) {
        try { await RaiseOrThrowAsync(type, message, audience, ct, pushDevices); } catch (Exception ex) { logger.LogWarning(ex, "Could not raise inbox notification {Event}", type); }
    }

    public virtual Task RaiseOrThrowAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default,
        IReadOnlyList<PushDevice>? pushDevices = null) =>
        RaiseCoreAsync(type, message, audience, null, ct, pushDevices);
    public virtual async Task RaiseAlongsideAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, Action<MakiDbContext> alongside, CancellationToken ct = default) {
        if (!await RaiseCoreAsync(type, message, audience, alongside, ct, null)) {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            alongside(db);
            await db.SaveChangesAsync(ct);
        }
    }

    async Task<bool> RaiseCoreAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, Action<MakiDbContext>? alongside, CancellationToken ct,
        IReadOnlyList<PushDevice>? pushDevices) {
        if (type == InboxEventType.Unknown) return false;

        if (InboxEventTypes.IsAdminOnly(type) && audience.Kind != InboxAudienceKind.Admins) {
            logger.LogWarning("Inbox event {Event} is admin-only but was raised for {Audience}; dropped", type, audience.Kind);
            return false;
        }
        var recipients = await audiences.ResolveAsync(audience, ct);
        if (recipients.Count == 0) return false;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var prefRows = await db.UserSettings.AsNoTracking()
            .Where(s => recipients.Contains(s.UserId) &&
                        (s.Key == NotificationsInbox || s.Key == NotificationsPush))
            .Select(s => new { s.UserId, s.Key, s.Value })
            .ToListAsync(ct);
        var prefsByUser = prefRows.Where(s => s.Key == NotificationsInbox).ToDictionary(s => s.UserId, s => s.Value);
        var pushByUser = prefRows.Where(s => s.Key == NotificationsPush).ToDictionary(s => s.UserId, s => s.Value);
        var specByUser = recipients.ToDictionary(userId => userId, userId => InboxPrefsSpec.Parse(prefsByUser.GetValueOrDefault(userId)));
        var wanted = recipients.Where(userId => specByUser[userId].Wants(type)).ToList();
        if (wanted.Count == 0) return false;

        if (message.SeriesId is { } seriesId) {
            wanted = await FilterBySeriesModeAsync(db, type, wanted, seriesId, specByUser, ct);
            if (wanted.Count == 0) return false;
        }

        var renderer = scope.ServiceProvider.GetRequiredService<InboxRenderer>();
        var seriesTitle = message.SeriesId is { } sid
            ? await db.Series.AsNoTracking().Where(x => x.Id == sid).Select(x => x.Title).FirstOrDefaultAsync(ct)
            : null;
        var paramsJson = InboxRenderer.Serialize(message.Params);
        var (englishTitle, englishBody) = renderer.Render(
            SupportedLanguages.Default, message.Key, paramsJson,
            message.UnkeyedTitle ?? "", message.UnkeyedBody ?? "", seriesTitle);
        var now = time.GetUtcNow().UtcDateTime;

        await _writeGate.WaitAsync(ct);
        List<UserNotification> rows = [];
        var replaced = new List<(int OldId, UserNotification Row)>();
        try {
            var stacks = await FindStacksAsync(db, type, message, wanted, paramsJson, now, renderer, seriesTitle, ct);

            await using var transaction = stacks.Count > 0 ? await db.Database.BeginTransactionAsync(ct) : null;
            foreach (var userId in wanted) {

                if (stacks.TryGetValue(userId, out var stack) &&
                    await db.UserNotifications.IgnoreQueryFilters().Where(n => n.Id == stack.ReplacesId && n.ReadAt == null)
                        .ExecuteDeleteAsync(ct) == 1) {
                    rows.Add(stack.Row);
                    replaced.Add((stack.ReplacesId, stack.Row));
                    continue;
                }
                rows.Add(
        new UserNotification {
                    UserId = userId, Type = type, Level = message.Level, MessageKey = message.Key, ParamsJson = paramsJson,
                    Title = englishTitle, Body = englishBody, SeriesId = message.SeriesId, ChapterId = message.ChapterId,
                    Url = message.Url, CreatedAt = now});
            }
            db.UserNotifications.AddRange(rows);
            alongside?.Invoke(db);
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            RememberReplacements(replaced, now);
        } finally { _writeGate.Release(); }

        try {

            var unreadByUser = await db.UserNotifications.IgnoreQueryFilters().Where(n => wanted.Contains(n.UserId) && n.ReadAt == null)
                .GroupBy(n => n.UserId)
                .Select(g => new { UserId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

            var locales = scope.ServiceProvider.GetRequiredService<IUserLocaleResolver>();
            var rendered = new List<(UserNotification Row, string Title, string Body)>(rows.Count);
            foreach (var row in rows) {
                var locale = await locales.ResolveAsync(row.UserId, ct);
                var (title, body) = renderer.Render(locale, row.MessageKey, row.ParamsJson, row.Title, row.Body, seriesTitle);
                rendered.Add((row, title, body));
            }

            if (InboxStacking.Stacks(type, message)) {
                var ids = rows.Select(r => r.Id).ToList();
                var live = await db.UserNotifications.IgnoreQueryFilters().Where(n => ids.Contains(n.Id)).Select(n => n.Id).ToListAsync(ct);
                rendered.RemoveAll(r => !live.Contains(r.Row.Id));
            }
            foreach (var (row, title, body) in rendered) {
                var unread = unreadByUser.GetValueOrDefault(row.UserId, 1);
                if (PushPrefs.Parse(pushByUser.GetValueOrDefault(row.UserId)).Contains(type))
                    push.Enqueue(
                        new WebPushNotification(
                        row.UserId, title, body, row.Url ?? "/notifications",
                        row.SeriesId is { } pushSeries ? $"series-{pushSeries}" : null,
                        audience.Kind == InboxAudienceKind.User ? pushDevices : null));
                await events.InboxNotification(row.UserId, InboxNotificationPush.From(row, unread) with { Title = title, Body = body });
            }
        } catch (Exception ex) { logger.LogWarning(ex, "Saved inbox notification {Event} but could not push it", type); }
        return true;
    }

    static async Task<Dictionary<int, (int ReplacesId, UserNotification Row)>> FindStacksAsync(
        MakiDbContext db, InboxEventType type, InboxMessage message, List<int> recipients, string? paramsJson,
        DateTime now, InboxRenderer renderer, string? seriesTitle, CancellationToken ct) {
        if (!InboxStacking.Stacks(type, message)) return [];
        var since = now - InboxStacking.Window;
        var candidates = await db.UserNotifications.IgnoreQueryFilters().AsNoTracking()
            .Where(n => recipients.Contains(n.UserId) && n.ReadAt == null && n.Type == type && n.SeriesId == message.SeriesId && n.MessageKey == message.Key && n.CreatedAt >= since)
            .ToListAsync(ct);
        var stacks = new Dictionary<int, (int, UserNotification)>();
        foreach (var old in candidates.GroupBy(n => n.UserId)
                     .Select(g => g.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).First())) {
            var merged = InboxStacking.MergeParams(old.ParamsJson, paramsJson);
            var (title, body) = renderer.Render(
                SupportedLanguages.Default, message.Key, merged,
                message.UnkeyedTitle ?? "", message.UnkeyedBody ?? "", seriesTitle);
            stacks[old.UserId] = (old.Id, new UserNotification {
                UserId = old.UserId, Type = type, Level = InboxStacking.MergeLevel(old.Level, message.Level),
                MessageKey = message.Key, ParamsJson = merged, Title = title, Body = body, SeriesId = message.SeriesId,
                ChapterId = message.ChapterId, Url = message.Url, CreatedAt = now, RepeatCount = old.RepeatCount + 1});
        }
        return stacks;
    }

    static async Task<List<int>> FilterBySeriesModeAsync(
        MakiDbContext db, InboxEventType type, List<int> recipients, int seriesId,
        IReadOnlyDictionary<int, InboxPrefsSpec> specByUser, CancellationToken ct) {

        var modes = await db.UserSeriesStates.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.SeriesId == seriesId && recipients.Contains(s.UserId))
            .Select(s => new { s.UserId, s.NotificationMode })
            .ToDictionaryAsync(x => x.UserId, x => x.NotificationMode, ct);

        static SeriesNotificationMode Effective(SeriesNotificationMode mode, InboxPrefsSpec spec) =>
            mode == SeriesNotificationMode.Default ? spec.ResolvedSeriesDefault : mode;
        var effective = recipients.ToDictionary(userId => userId, userId => Effective(modes.GetValueOrDefault(userId), specByUser[userId]));

        var reading = effective.Values.Contains(SeriesNotificationMode.Reading)
            ? await ReadersOfAsync(db, recipients, seriesId, ct)
            : [];

        var exempt = InboxEventTypes.IsOperational(type) ? await AdminsAmongAsync(db, recipients, ct) : [];
        return recipients
            .Where(userId => exempt.Contains(userId) || effective[userId] switch {
                SeriesNotificationMode.Muted => false,
                SeriesNotificationMode.Reading => reading.Contains(userId),
                _ => true,
            })
            .ToList();
    }

    static async Task<HashSet<int>> AdminsAmongAsync(MakiDbContext db, List<int> recipients, CancellationToken ct) =>
        [.. await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => recipients.Contains(u.Id) && (u.Permissions & MakiPermission.Admin) != 0)
            .Select(u => u.Id)
            .ToListAsync(ct)];
    static async Task<HashSet<int>> ReadersOfAsync(MakiDbContext db, List<int> recipients, int seriesId, CancellationToken ct) {
        var progressed = await db.ChapterProgress.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.SeriesId == seriesId && recipients.Contains(p.UserId))
            .Select(p => p.UserId)
            .Distinct()
            .ToListAsync(ct);
        var states = await db.ReadingStates.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.SeriesId == seriesId && recipients.Contains(r.UserId))
            .Select(r => new { r.UserId, r.Finished })
            .ToListAsync(ct);
        var reading = progressed.Concat(states.Select(r => r.UserId)).ToHashSet();
        reading.ExceptWith(states.Where(r => r.Finished).Select(r => r.UserId));
        return reading;
    }
}

public record InboxNotificationPush(
    int Id, string Type, string Level, string Title, string Body, int? SeriesId, int? ChapterId, string? Url, DateTime CreatedAt,
    int Unread, int RepeatCount = 1, string? Stack = null) {
    public static InboxNotificationPush From(UserNotification row, int unread) => new(
        row.Id, InboxEventTypes.Key(row.Type), row.Level.ToString().ToLowerInvariant(), row.Title, row.Body, row.SeriesId,
        row.ChapterId, row.Url, row.CreatedAt, unread, row.RepeatCount,
        InboxStacking.StackKey(row.Type, row.SeriesId, row.MessageKey));
}
