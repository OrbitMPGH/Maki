using System.Collections.Concurrent;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Progress;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

// Forward-only, idempotent achievement evaluator; unique index on (UserId, Key, Tier) handles races.
public class AchievementService(
    MakiDbContext db, UserMetricsService metrics, IUserSettingsStore userSettings,
    InboxService inbox, TimeProvider clock, ILogger<AchievementService> logger)
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> LevelGates = new();

    public async Task<IReadOnlyList<UserAchievement>> EvaluateAsync(int userId, CancellationToken ct = default) =>
        await EnabledForAsync(userId, ct) ? await EvaluateAsync(userId, await metrics.GetAsync(userId, ct), ct) : [];

    public async Task<IReadOnlyList<UserAchievement>> EvaluateAsync(int userId, UserMetrics snapshot, CancellationToken ct = default)
    {
        var held = await db.UserAchievements.IgnoreQueryFilters()
            .Where(a => a.UserId == userId).Select(a => new { a.Key, a.Tier }).ToListAsync(ct);
        var already = held.Select(h => (h.Key, h.Tier)).ToHashSet();
        var now = clock.GetUtcNow().UtcDateTime;
        List<UserAchievement> unlocked = [];

        foreach (var definition in AchievementCatalog.All)
            for (var t = 1; t <= definition.TierFor(snapshot); t++)
                if (!already.Contains((definition.Key, t)))
                    unlocked.Add(new UserAchievement { UserId = userId, Key = definition.Key, Tier = t, UnlockedAt = now });

        if (unlocked.Count == 0)
        {
            await NotifyLevelAsync(userId, snapshot, held.Select(h => h.Tier), ct);
            return [];
        }

        db.UserAchievements.AddRange(unlocked);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            foreach (var row in unlocked) db.Entry(row).State = EntityState.Detached;
            logger.LogDebug("Achievement unlock raced for user {UserId}; rows already recorded", userId);
            await NotifyLevelAsync(userId, snapshot, held.Select(h => h.Tier), ct);
            return [];
        }

        // Unseeded means first run (or re-enabled): record silently instead of flooding the inbox.
        if (int.TryParse(await userSettings.GetAsync(userId, SettingKeys.ProgressLastNotifiedLevel, ct), out _))
            NotifyUnlocks(userId, unlocked);

        await NotifyLevelAsync(userId, snapshot, held.Select(h => h.Tier).Concat(unlocked.Select(u => u.Tier)), ct);
        return unlocked;
    }

    private void NotifyUnlocks(int userId, List<UserAchievement> unlocked)
    {
        foreach (var group in unlocked.GroupBy(u => u.Key))
        {
            var top = group.MaxBy(u => u.Tier)!;
            var definition = AchievementCatalog.All.FirstOrDefault(d => d.Key == top.Key);
            if (definition is null) continue;
            var tier = definition.Graded && top.Tier >= 1 && top.Tier <= AchievementCatalog.TierNames.Length ? top.Tier : 0;
            inbox.Raise(InboxEventType.AchievementUnlocked, new InboxMessage(
                Key: "inbox.achievement.unlocked", Params: InboxMessage.Args(new { achievement = definition.Key, tier }), Url: "/stats"),
                InboxAudience.User(userId));
        }
    }

    internal async Task NotifyLevelAsync(int userId, UserMetrics snapshot, IEnumerable<int> tiers, CancellationToken ct)
    {
        var gate = LevelGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        try { await gate.WaitAsync(ct); }
        catch (OperationCanceledException) { return; }

        try
        {
            var level = LevelMath.LevelForXp(LevelMath.Xp(
                snapshot.ChaptersRead, snapshot.VolumesRead, snapshot.ReadingSeconds, snapshot.SeriesFinished, tiers));
            var stored = await userSettings.GetAsync(userId, SettingKeys.ProgressLastNotifiedLevel, ct);
            if (!int.TryParse(stored, out var lastNotified))
            {
                await userSettings.SetAsync(userId, SettingKeys.ProgressLastNotifiedLevel, level.ToString(), ct);
                return;
            }
            if (level <= lastNotified) return;

            await userSettings.SetAsync(userId, SettingKeys.ProgressLastNotifiedLevel, level.ToString(), ct);
            inbox.Raise(InboxEventType.LevelUp, new InboxMessage(
                Key: lastNotified + 1 == level ? "inbox.levelUp" : "inbox.levelUpJump",
                Params: InboxMessage.Args(new { level, previous = lastNotified }), Url: "/stats"),
                InboxAudience.User(userId));
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not evaluate level notification for user {UserId}", userId); }
        finally { gate.Release(); }
    }

    public Task ResetNotificationBaselineAsync(int userId, CancellationToken ct = default) =>
        userSettings.SetAsync(userId, SettingKeys.ProgressLastNotifiedLevel, null, ct);

    public async Task<bool> EnabledForAsync(int userId, CancellationToken ct = default) =>
        ProgressSpec.Parse(await userSettings.GetAsync(userId, SettingKeys.UserGamification, ct)).Enabled;
}
