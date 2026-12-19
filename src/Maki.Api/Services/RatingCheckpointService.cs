using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class RatingCheckpointService
{
    public const int HookedChapters = 10;
    public const double HookedShare = 0.15;
    public const int HookedMinChapters = 3;
    public const int MaxDismissals = 3;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(30);
    public const double StaleShare = 0.25;

    public static async Task ArmAsync(
        MakiDbContext db, int userId, Series series, DateTime nowUtc, CancellationToken ct, Chapter? completed = null)
    {
        if (series.Incognito == IncognitoMode.Full) return;
        var today = nowUtc.Date;
        if (await db.UserSeriesStates.AnyAsync(s => s.LastRatingCheckpointAt >= today, ct)) return;

        var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == series.Id, ct);
        if (state is { Rating: not null } or { PendingRatingCheckpoint: not RatingCheckpoints.None } ||
            state?.RatingPromptDismissals >= MaxDismissals)
            return;

        var prompts = await db.UserSettings
            .Where(s => s.Key == SettingKeys.RatingPrompts || s.Key == SettingKeys.RatingPromptsVolumes)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        if (prompts.GetValueOrDefault(SettingKeys.RatingPrompts) == "off" || await FinishedAsync(db, userId, series.Id, ct))
            return;

        var volumes = completed is { Volume: not null } && prompts.GetValueOrDefault(SettingKeys.RatingPromptsVolumes) == "on";
        var checkpoint = await DueAsync(db, userId, series, state, nowUtc, volumes ? completed : null, ct);
        if (checkpoint == RatingCheckpoints.None) return;

        if (state is null)
        {
            state = new UserSeriesState { UserId = userId, SeriesId = series.Id };
            db.UserSeriesStates.Add(state);
        }
        state.PendingRatingCheckpoint = checkpoint;
        state.LastRatingCheckpointAt = nowUtc;
        state.UpdatedAt = nowUtc;
        await db.SaveChangesAsync(ct);
    }

    private static async Task<RatingCheckpoints> DueAsync(
        MakiDbContext db, int userId, Series series, UserSeriesState? state, DateTime nowUtc, Chapter? volumeChapter, CancellationToken ct)
    {
        var seen = state?.RatingCheckpointsSeen ?? RatingCheckpoints.None;
        if (!seen.HasFlag(RatingCheckpoints.Hooked) && state?.ProvisionalRating is null &&
            await DistinctReadAsync(db, userId, series.Id, ct) >= HookedThreshold(series.TotalChapters))
            return RatingCheckpoints.Hooked;

        if (state?.LastRatingCheckpointAt is { } last && nowUtc - last < StaleAfter) return RatingCheckpoints.None;

        var reads = ReadCounts.Read(db);
        var wanted = await db.Chapters.CountAsync(c => c.SeriesId == series.Id &&
            (c.Wanted || c.ChapterFileId != null || c.FileRemovedAt != null || reads.Any(p => p.ChapterId == c.Id)), ct);
        if (wanted == 0) return RatingCheckpoints.None;

        var candidate = RatingCheckpoints.None;
        if (series.Status != SeriesStatus.Completed && await reads.CountAsync(p => p.SeriesId == series.Id, ct) >= wanted)
            candidate = RatingCheckpoints.CaughtUp;
        if (candidate == RatingCheckpoints.None && volumeChapter is not null && await EndsVolumeAsync(db, series.Id, volumeChapter, ct))
            candidate = RatingCheckpoints.VolumeEnd;

        return candidate != RatingCheckpoints.None && await StaleAsync(db, series.Id, state, wanted, nowUtc, ct)
            ? candidate : RatingCheckpoints.None;
    }

    private static async Task<bool> EndsVolumeAsync(MakiDbContext db, int seriesId, Chapter chapter, CancellationToken ct)
    {
        if (chapter.Volume is not { } volume) return false;
        if (chapter.Number is null) return Chapter.IsVolumeEntry(chapter);
        var numbers = await db.Chapters.Where(c => c.SeriesId == seriesId && c.Volume == volume && c.Number != null)
            .Select(c => c.Number!.Value).ToListAsync(ct);
        return numbers.Count > 0 && chapter.Number.Value >= numbers.Max();
    }

    public static int HookedThreshold(int? totalChapters) =>
        totalChapters is > 0
            ? Math.Max(HookedMinChapters, Math.Min(HookedChapters, (int)Math.Ceiling(totalChapters.Value * HookedShare)))
            : HookedChapters;

    private static async Task<bool> StaleAsync(
        MakiDbContext db, int seriesId, UserSeriesState? state, int wanted, DateTime nowUtc, CancellationToken ct)
    {
        if (state?.ProvisionalRating is null || state.ProvisionalRatedAt is not { } ratedAt ||
            nowUtc - ratedAt > StaleAfter || state.ProvisionalAtChapter is not { } at)
            return true;
        return (await HighestReadChapterAsync(db, seriesId, ct) ?? at) - at >= wanted * StaleShare;
    }

    private static async Task<int> DistinctReadAsync(MakiDbContext db, int userId, int seriesId, CancellationToken ct)
    {
        var numbers = await ReadCounts.ReadFor(db, userId).Where(p => p.SeriesId == seriesId)
            .Join(db.Chapters, p => p.ChapterId, c => c.Id, (_, c) => c.Number).ToListAsync(ct);
        return numbers.Count(n => n is null) + numbers.Where(n => n is not null).Distinct().Count();
    }

    public static async Task<double?> HighestReadChapterAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var numbers = await ReadCounts.Read(db).Where(p => p.SeriesId == seriesId)
            .Join(db.Chapters, p => p.ChapterId, c => c.Id, (_, c) => c.Number)
            .Where(n => n != null).ToListAsync(ct);
        return numbers.Count == 0 ? null : (double)numbers.Max()!.Value;
    }

    public static Task<bool> FinishedAsync(MakiDbContext db, int userId, int seriesId, CancellationToken ct) =>
        db.ReadingStates.AnyAsync(r => r.UserId == userId && r.SeriesId == seriesId && r.Finished, ct);

    public static void Answered(UserSeriesState state)
    {
        state.RatingCheckpointsSeen |= state.PendingRatingCheckpoint;
        state.PendingRatingCheckpoint = RatingCheckpoints.None;
        state.RatingPromptDismissals = 0;
    }

    public static void Dismissed(UserSeriesState state)
    {
        if (state.PendingRatingCheckpoint == RatingCheckpoints.None) return;
        state.RatingCheckpointsSeen |= state.PendingRatingCheckpoint;
        state.PendingRatingCheckpoint = RatingCheckpoints.None;
        state.RatingPromptDismissals++;
    }

    public static string? WireName(RatingCheckpoints checkpoint) => checkpoint switch
    {
        RatingCheckpoints.Hooked => "hooked",
        RatingCheckpoints.CaughtUp => "caughtUp",
        RatingCheckpoints.VolumeEnd => "volumeEnd",
        _ => null,
    };
}
