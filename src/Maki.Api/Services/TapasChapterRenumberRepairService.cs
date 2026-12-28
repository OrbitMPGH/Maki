using Maki.Core.Entities;
using Maki.Data;
using Maki.Sources.Common;
using Maki.Sources.Tapas;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// One-time renumber of Tapas chapters synced while titles like "118. Homecoming" were not read as
/// numbered. Those series were numbered by their place in the site's list, which also counts announcements
/// and other extras, so chapter 100 could be stored as chapter 118. <c>ChapterSyncService</c> matches on the
/// number, so left alone the next sync would move every link to the row that has the right number and leave
/// each file on the row it was downloaded for, beside the wrong one.
/// <para>
/// The numbers come from the links' stored titles through <see cref="TapasSource.DottedNumbers"/>, the same
/// reading the source now lists. An extra becomes a one-shot under its title. Files, reads and wanted flags
/// stay with their rows. A series is left alone when another source lists its chapters too, when a file on it did
/// not come from Tapas, when the user edited or folded chapters of it, and when a new number is already
/// taken by a chapter Tapas does not list.
/// </para>
/// <para>
/// Marker-gated in AppConfig like <see cref="BaoziChapterRenumberRepairService"/>, and runs at startup
/// before Kestrel and Quartz so it cannot overlap a live sync.
/// </para>
/// </summary>
public class TapasChapterRenumberRepairService(
    MakiDbContext db,
    ILogger<TapasChapterRenumberRepairService> logger)
{
    public const string MarkerKey = "library.tapasChapterRenumberRepairDone";

    /// <summary><see cref="TapasSource.Name"/>.</summary>
    internal const string TapasSourceName = "tapas";

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        if (await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct))
        {
            return;
        }

        var (renumbered, series, skipped) = await RepairAsync(ct);
        logger.LogInformation(
            "Tapas chapter renumber repair complete: renumbered {Count} chapter(s) across {Series} series, skipped {Skipped}",
            renumbered, series, skipped);
    }

    /// <summary>
    /// Renumbers every qualifying series and writes the marker in the same transaction. Returns
    /// chapters renumbered, series renumbered and series skipped.
    /// </summary>
    public async Task<(int Renumbered, int Series, int Skipped)> RepairAsync(CancellationToken ct = default)
    {
        var mappings = await db.SourceMappings.IgnoreQueryFilters()
            .Select(m => new { m.Id, m.SeriesId, m.SourceName })
            .ToListAsync(ct);

        var renumbered = 0;
        var skipped = 0;
        var renumberedSeriesIds = new List<int>();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var group in mappings.GroupBy(m => m.SeriesId))
        {
            if (group.FirstOrDefault(m => m.SourceName == TapasSourceName) is not { } mapping)
            {
                continue;
            }

            var links = await db.ChapterSourceLinks.IgnoreQueryFilters()
                .Where(l => l.SourceMappingId == mapping.Id)
                .Select(l => new { l.ChapterId, l.NumberRaw })
                .ToListAsync(ct);
            var chapters = await db.Chapters.IgnoreQueryFilters()
                .Include(c => c.ChapterFile)
                .Where(c => c.SeriesId == mapping.SeriesId)
                .ToListAsync(ct);

            // Oldest episode first: the extras ahead of the first numbered episode never had a number.
            var labels = links.ToDictionary(l => l.ChapterId, l => l.NumberRaw?.Trim() ?? string.Empty);
            var listed = chapters.Where(c => labels.ContainsKey(c.Id)).OrderBy(c => c.Number ?? decimal.MinValue).ToList();
            // Numbering by place left nothing else without a number, so this series took its numbers from its titles.
            if (listed.Any(c => c.Number is null && !TapasSource.IsExtra(labels[c.Id])))
            {
                continue;
            }

            if (TapasSource.DottedNumbers([.. listed.Select(c => labels[c.Id])]) is not { } numbers ||
                !listed.Zip(numbers).Any(row => row.First.Number != row.Second))
            {
                continue;
            }

            var others = group.Where(m => m.Id != mapping.Id).Select(m => m.Id).ToList();
            var reason = await db.ChapterSourceLinks.IgnoreQueryFilters().AnyAsync(l => others.Contains(l.SourceMappingId), ct)
                ? "another source lists its chapters too"
                : await ReasonToSkipAsync(mapping.SeriesId, chapters, listed, numbers, ct);
            if (reason is not null)
            {
                skipped++;
                logger.LogWarning(
                    "Tapas chapter renumber repair skipped series {SeriesId}: {Reason}. Its chapters move to their new numbers with the next refresh, so check that its files still match",
                    mapping.SeriesId, reason);
                continue;
            }

            // As the source lists them, "Notice" and "Notice (2)": two one-shots of one title count as the same chapter.
            var titles = EpisodeTitles.DistinctUnnumbered(
                [.. listed.Zip(numbers).Select(row => (row.Second, (int?)null, labels[row.First.Id]))]);
            foreach (var (chapter, number, title) in listed.Zip(numbers, titles))
            {
                if (chapter.Number == number && (number is not null || chapter.Title == title))
                {
                    continue;
                }

                chapter.Number = number;
                chapter.IsOneShot = number is null;
                if (number is null)
                {
                    chapter.Title = title;
                }

                renumbered++;
            }

            // A chapter Tapas took down keeps its place in the old list as its number. Above the new ones, a later
            // episode would be taken for it.
            foreach (var gone in chapters.Where(c => !labels.ContainsKey(c.Id) && c.Number > numbers.Max() &&
                                                     c.ChapterFile?.SourceName == TapasSourceName))
            {
                gone.Number = null;
                gone.IsOneShot = true;
                gone.Title = string.IsNullOrWhiteSpace(gone.NumberRaw) ? gone.Title : gone.NumberRaw.Trim();
                renumbered++;
            }

            renumberedSeriesIds.Add(mapping.SeriesId);
        }

        db.AppConfig.Add(new AppConfigEntry { Key = MarkerKey, Value = DateTime.UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        if (renumberedSeriesIds.Count > 0)
        {
            logger.LogInformation(
                "Tapas chapter renumber repair: files and ComicInfo still carry the old numbers in series {SeriesIds}; run Rename on them",
                string.Join(", ", renumberedSeriesIds));
        }

        return (renumbered, renumberedSeriesIds.Count, skipped);
    }

    private async Task<string?> ReasonToSkipAsync(
        int seriesId, List<Chapter> chapters, List<Chapter> listed, List<decimal?> numbers, CancellationToken ct)
    {
        if (chapters.Any(c => c.EditedAt is not null))
        {
            return "it has chapters edited by hand";
        }

        if (await db.ChapterFolds.IgnoreQueryFilters().AnyAsync(f => f.SeriesId == seriesId, ct))
        {
            return "it has joined chapters";
        }

        if (listed.Any(c => c.ChapterFile is { } file && file.SourceName != TapasSourceName))
        {
            return "some of its files did not come from Tapas";
        }

        var listedIds = listed.Select(c => c.Id).ToHashSet();
        var taken = chapters.Where(c => !listedIds.Contains(c.Id) && c.Number is not null).Select(c => c.Number).ToHashSet();
        return numbers.Any(n => n is not null && taken.Contains(n))
            ? "a new number is already taken by another chapter"
            : null;
    }
}
