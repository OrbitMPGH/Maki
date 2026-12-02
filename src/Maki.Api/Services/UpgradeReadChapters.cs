using Maki.Core.Configuration;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The chapters <c>upgrades.unreadOnly</c> keeps out of the upgrade paths. Every reader feeds
/// <c>ChapterProgress</c> (the built-in reader, OPDS, Komga, KOReader, Kavita, Mihon imports), so that
/// table alone says what has been read.
/// </summary>
public static class UpgradeReadChapters
{
    /// <summary>The chapters to leave alone, or empty while the setting is off.</summary>
    public static async Task<HashSet<int>> HeldBackAsync(
        MakiDbContext db, IAppSettings settings, int seriesId, CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.UpgradesUnreadOnly, ct) == "true"
            ? await FinishedByEveryoneAsync(db, seriesId, ct)
            : [];

    /// <summary>
    /// Chapters every user with progress in the series has finished, as read file cleanup counts them:
    /// a watched tick is not a read, and a user with no progress in the series holds nothing back.
    /// Query filters are off, so the answer is the same whoever asks.
    /// </summary>
    public static async Task<HashSet<int>> FinishedByEveryoneAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var progress = await db.ChapterProgress.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.SeriesId == seriesId)
            .Select(p => new { p.UserId, p.ChapterId, Read = p.Completed && !p.Watched })
            .ToListAsync(ct);
        var readers = progress.Select(p => p.UserId).Distinct().Count();
        return progress
            .Where(p => p.Read)
            .GroupBy(p => p.ChapterId)
            .Where(g => g.Select(p => p.UserId).Distinct().Count() == readers)
            .Select(g => g.Key)
            .ToHashSet();
    }
}
