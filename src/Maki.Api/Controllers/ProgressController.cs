namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/progress")]
public class ProgressController(
    ILocalizer localizer, MakiDbContext db, UserMetricsService metrics, AchievementService achievements,
    IUserSettings userSettings, IUserSettingsStore userSettingsStore, ICurrentUser currentUser, UserViewResolver userView,
    TimeProvider clock) : MakiControllerBase(localizer) {
    const int RecentUnlocks = 4;
    IActionResult? Resolve(int? requested, out int userId) =>
        userView.TryResolve(requested, out userId) ? null : Forbid();
    async Task<ProgressSpec> SpecFor(int userId, CancellationToken ct) =>
        ProgressSpec.Parse(
        userId == currentUser.UserId ? await userSettings.GetAsync(UserGamification, ct) : await userSettingsStore.GetAsync(userId, UserGamification, ct));
    public record ProgressSettingsDto(bool Enabled, bool ShowStreaks, bool ShowOnLeaderboard, string TimeZone);
    [HttpGet("settings")]
    public async Task<IActionResult> Settings(CancellationToken ct) {
        var stored = await userSettings.GetManyAsync([UserGamification, SettingKeys.UserTimeZone], ct);
        var spec = ProgressSpec.Parse(stored.GetValueOrDefault(UserGamification));
        return Ok(
            new ProgressSettingsDto(spec.Enabled, spec.ShowStreaks, spec.ShowOnLeaderboard, stored.GetValueOrDefault(SettingKeys.UserTimeZone) ?? ""));
    }

    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings(ProgressSettingsDto request, CancellationToken ct) {
        var timeZone = (request.TimeZone ?? "").Trim();
        if (timeZone.Length > 0 && !IsKnownTimeZone(timeZone)) return Fail("error.progress.unknownTimeZone");
        var wasEnabled = ProgressSpec.Parse(await userSettings.GetAsync(UserGamification, ct)).Enabled;
        if (request.Enabled && !wasEnabled) await achievements.ResetNotificationBaselineAsync(currentUser.UserId, ct);
        await userSettings.SetAsync(UserGamification, ProgressSpec.Serialize(new ProgressSpec(request.Enabled, request.ShowStreaks, request.ShowOnLeaderboard)), ct);

        await userSettings.SetAsync(SettingKeys.UserTimeZone, timeZone.Length == 0 ? null : timeZone, ct);

        metrics.Invalidate(currentUser.UserId);
        return await Settings(ct);
    }

    static bool IsKnownTimeZone(string id) {
        try {
            TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    [HttpGet("summary")]
    public async Task<IActionResult> Summary(int? userId, CancellationToken ct) {
        if (Resolve(userId, out var target) is { } denied) return denied;
        var spec = await SpecFor(target, ct);
        if (!spec.Enabled) return Ok(Disabled());
        var snapshot = await metrics.GetAsync(target, ct);

        await achievements.EvaluateAsync(target, snapshot, ct);
        var held = await HeldAsync(target, ct);
        var level = LevelMath.Progress(
            LevelMath.Xp(snapshot.ChaptersRead, snapshot.VolumesRead, snapshot.ReadingSeconds, snapshot.SeriesFinished, held.Select(h => h.Tier)));
        var recent = TopTierPerKey(held).OrderByDescending(h => h.UnlockedAt).ThenByDescending(h => h.Id).Take(RecentUnlocks)
            .Select(h => Describe(h, snapshot, held))
            .Where(d => d is not null)
            .Select(d => d!)
            .ToList();
        var (earned, total) = BadgeCounts(held);
        return Ok(
        new ProgressSummaryDto(
            true, spec.ShowStreaks, ToDto(level), snapshot.ChaptersRead + snapshot.VolumesRead, snapshot.ReadingSeconds,
            snapshot.SeriesFinished, snapshot.DaysRead, snapshot.CurrentStreak, snapshot.LongestStreak, earned, total, recent,
            await GoalsForAsync(target, ct, snapshot)));
    }

    internal static (int Earned, int Total) BadgeCounts(IReadOnlyList<UserAchievement> held) {
        var earned = 0;
        var total = 0;
        foreach (var definition in AchievementCatalog.All) {
            var tiers = held.Count(h => h.Key == definition.Key && h.Tier >= 1 && h.Tier <= definition.Tiers.Count);
            if (definition.Hidden && tiers == 0) continue;
            earned += tiers;
            total += definition.Tiers.Count;
        }
        return (earned, total);
    }

    [HttpGet("achievements")]
    public async Task<IActionResult> Achievements(int? userId, CancellationToken ct) {
        if (Resolve(userId, out var target) is { } denied) return denied;
        if (!(await SpecFor(target, ct)).Enabled) return Ok(Array.Empty<object>());
        var snapshot = await metrics.GetAsync(target, ct);
        await achievements.EvaluateAsync(target, snapshot, ct);
        var held = await HeldAsync(target, ct);
        var rows = AchievementCatalog.All.Where(a => !a.Hidden || held.Any(h => h.Key == a.Key))
            .Select(a => Describe(a, snapshot, held))
            .ToList();
        return Ok(rows);
    }

    [HttpGet("heatmap")]
    public async Task<IActionResult> Heatmap(int? userId, int? days = null, CancellationToken ct = default) {
        if (Resolve(userId, out var target) is { } denied) return denied;
        if (!(await SpecFor(target, ct)).Enabled) return Ok(Array.Empty<object>());
        var snapshot = await metrics.GetAsync(target, ct);
        var rows = snapshot.Days.AsEnumerable();
        if (days is > 0) {
            var tz = await metrics.TimeZoneForAsync(target, ct);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, tz));
            var clampedDays = Clamp(days.Value, 1, 36500);
            var cutoff = today.AddDays(-(clampedDays - 1));
            rows = rows.Where(d => d.Date >= cutoff);
        }
        return Ok(rows.OrderBy(d => d.Date).Select(d => new HeatmapDayDto(d.Date, d.Chapters, d.Seconds)).ToList());
    }

    [HttpGet("goals")]
    public async Task<IActionResult> Goals(int? userId, CancellationToken ct) {
        if (Resolve(userId, out var target) is { } denied) return denied;
        return Ok(await GoalsForAsync(target, ct));
    }

    public record SaveGoalRequest(string Period, string Metric, int Target);
    [HttpPut("goals")]
    public async Task<IActionResult> SaveGoal(SaveGoalRequest request, CancellationToken ct) {
        if (!Enum.TryParse<GoalPeriod>(request.Period, true, out var period) ||
            !Enum.TryParse<GoalMetric>(request.Metric, true, out var metric))
            return Fail("error.progress.unknownPeriodOrMetric");
        var existing = await db.ReadingGoals.FirstOrDefaultAsync(g => g.Period == period && g.Metric == metric, ct);
        if (request.Target <= 0) {
            if (existing is not null) {
                db.ReadingGoals.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            return NoContent();
        }
        var now = clock.GetUtcNow().UtcDateTime;
        if (existing is null)
            db.ReadingGoals.Add(
        new ReadingGoal { UserId = currentUser.UserId, Period = period, Metric = metric, Target = request.Target, CreatedAt = now, UpdatedAt = now});
        else {
            existing.Target = request.Target;
            existing.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return Ok(await GoalsForAsync(currentUser.UserId, ct));
    }

    [HttpDelete("goals/{id:int}")]
    public async Task<IActionResult> DeleteGoal(int id, CancellationToken ct) {
        var goal = await db.ReadingGoals.FirstOrDefaultAsync(g => g.Id == id, ct);
        if (goal is null) return NotFound();
        db.ReadingGoals.Remove(goal);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpGet("leaderboard")]
    public async Task<IActionResult> Leaderboard(CancellationToken ct, [FromServices] IAppSettings? appSettings = null) {
        var loginNamesVisible = await UserNameVisibility.LoginNamesVisibleAsync(appSettings, ct);
        var users = await db.Users.Where(u => !u.Disabled && !u.PendingSetup).Select(u => new { u.Id, u.UserName, u.DisplayName })
            .ToListAsync(ct);
        List<LeaderboardRowDto> rows = [];
        foreach (var user in users) {
            var spec = ProgressSpec.Parse(await userSettingsStore.GetAsync(user.Id, UserGamification, ct));
            if (!spec.Enabled || !spec.ShowOnLeaderboard) continue;
            var snapshot = await metrics.GetAsync(user.Id, ct);
            var tiers = await db.UserAchievements.IgnoreQueryFilters().Where(a => a.UserId == user.Id).Select(a => a.Tier).ToListAsync(ct);
            var level = LevelMath.LevelForXp(LevelMath.Xp(snapshot.ChaptersRead, snapshot.VolumesRead, snapshot.ReadingSeconds, snapshot.SeriesFinished, tiers));
            rows.Add(
        new LeaderboardRowDto(
                user.Id, UserNameVisibility.For(currentUser, user.Id, user.DisplayName, user.UserName, loginNamesVisible), level,
                snapshot.ChaptersRead + snapshot.VolumesRead, spec.ShowStreaks ? snapshot.CurrentStreak : null));
        }
        return Ok(rows.Count < 2 ? [] : rows.OrderByDescending(r => r.Level).ThenByDescending(r => r.ChaptersRead).ToList());
    }

    static IEnumerable<UserAchievement> TopTierPerKey(IEnumerable<UserAchievement> rows) =>
        rows.GroupBy(a => a.Key, Ord).Select(g => g.OrderByDescending(a => a.Tier).First());
    async Task<List<UserAchievement>> HeldAsync(int userId, CancellationToken ct) =>
        await db.UserAchievements.AsNoTracking().IgnoreQueryFilters().Where(a => a.UserId == userId).ToListAsync(ct);
    async Task<List<ReadingGoalDto>> GoalsForAsync(int userId, CancellationToken ct, UserMetrics? snapshot = null) {
        var goals = await db.ReadingGoals.AsNoTracking().IgnoreQueryFilters().Where(g => g.UserId == userId).OrderBy(g => g.Period).ThenBy(g => g.Metric)
            .ToListAsync(ct);
        if (goals.Count == 0) return [];
        if (goals.Any(g => g.Metric != GoalMetric.SeriesFinished)) snapshot ??= await metrics.GetAsync(userId, ct);
        var tz = await metrics.TimeZoneForAsync(userId, ct);
        var rows = new List<ReadingGoalDto>(goals.Count);
        foreach (var goal in goals)
            rows.Add(
        new ReadingGoalDto(
                goal.Id, goal.Period.ToString(), goal.Metric.ToString(), goal.Target,
                await metrics.GoalProgressAsync(userId, goal.Period, goal.Metric, ct, snapshot, tz)));
        return rows;
    }

    internal static (int Tier, DateTime? UnlockedAt) DisplayedTier(AchievementDefinition definition, UserMetrics snapshot, IReadOnlyList<UserAchievement> held) {
        var heldTier = held.Where(h => h.Key == definition.Key).Select(h => h.Tier).DefaultIfEmpty(0).Max();
        var tier = Min(Max(definition.TierFor(snapshot), heldTier), definition.Tiers.Count);
        var unlockedAt = held.Where(h => h.Key == definition.Key && h.Tier == tier).Select(h => (DateTime?)h.UnlockedAt)
            .FirstOrDefault();
        return (tier, unlockedAt);
    }

    AchievementDto Describe(AchievementDefinition definition, UserMetrics snapshot, List<UserAchievement> held) {
        var (tier, unlockedAt) = DisplayedTier(definition, snapshot, held);
        return new AchievementDto(
            definition.Key, Localizer.AchievementName(definition.Key), Localizer.AchievementDescription(definition.Key),
            definition.Track.ToString(), definition.Icon, definition.Graded, definition.Hidden, tier,
            Localizer.AchievementTier(definition, tier), definition.Value(snapshot),
            tier < definition.Tiers.Count ? definition.Tiers[tier] : null, definition.Tiers, unlockedAt);
    }

    AchievementDto? Describe(UserAchievement row, UserMetrics snapshot, List<UserAchievement> held) {
        var definition = AchievementCatalog.Find(row.Key);
        if (definition is null) return null;
        return Describe(definition, snapshot, held) with {
            Tier = row.Tier, TierName = Localizer.AchievementTier(definition, row.Tier), UnlockedAt = row.UnlockedAt,
            UnlockId = row.Id};
    }

    static LevelDto ToDto(LevelMath.LevelProgress p) =>
        new(p.Level, p.Xp, p.IntoLevel, p.LevelSpan, p.NextLevelXp, p.Progress);
    static ProgressSummaryDto Disabled() =>
        new(false, false, new LevelDto(1, 0, 0, 1, 0, 0), 0, 0, 0, 0, 0, 0, 0, 0, [], []);
}
