using System.Globalization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class ChapterFromFilesService(
    MakiDbContext db, ReadingProgressService progress, IAppSettings settings, ILogger<ChapterFromFilesService> logger)
{
    public sealed record FileOnDisk(int FileId, string Path, ParsedReleaseFile Parsed);

    public async Task<int> BuildAsync(
        Series series, List<Chapter> chapters, IReadOnlyCollection<FileOnDisk> files, CancellationToken ct,
        Func<string, IReadOnlyList<decimal>>? markers = null)
    {
        var linked = chapters.Where(c => c.ChapterFileId != null).Select(c => c.ChapterFileId!.Value).ToHashSet();
        var unlinked = files.Where(f => f.Parsed.IsRecognized && !linked.Contains(f.FileId)).ToList();
        if (unlinked.Count == 0) return 0;

        var sourceListed = await db.ChapterSourceLinks.AnyAsync(l => l.Chapter!.SeriesId == series.Id, ct);
        var skipSpecials = await settings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true";
        var built = Plan(series, chapters, unlinked, VolumeEntriesAbove(chapters, sourceListed),
            markers ?? VolumeChapterScanner.ScanCbz, skipSpecials);
        foreach (var chapter in built)
        {
            db.Chapters.Add(chapter);
            chapters.Add(chapter);
        }

        if (built.Count > 0)
        {
            logger.LogInformation("Built {Count} chapter(s) of '{Title}' from files no source lists",
                built.Count, series.Title);
        }

        return built.Select(c => c.ChapterFileId).Distinct().Count();
    }

    internal static int? VolumeEntriesAbove(IEnumerable<Chapter> chapters, bool sourceListed) =>
        !sourceListed ? 0 : chapters.Where(c => c.Number is not null).Max(c => c.Volume);

    internal static List<Chapter> Plan(
        Series series, IReadOnlyList<Chapter> chapters, IEnumerable<FileOnDisk> unlinked, int? volumeEntriesAbove,
        Func<string, IReadOnlyList<decimal>> markers, bool skipSpecials)
    {
        var seriesLanguages = ChapterFileLanguage.SeriesLanguages(chapters);
        var built = new List<Chapter>();

        // The languages each number and each volume entry already has, kept up to date as rows are built,
        // so a file's numbers are checked against them rather than against every chapter of the series.
        var numberLanguages = new Dictionary<decimal, List<string>>();
        var volumeEntryLanguages = new Dictionary<int, List<string>>();
        void Note(Chapter c)
        {
            if (c.Number is { } number)
            {
                (numberLanguages.TryGetValue(number, out var list) ? list : numberLanguages[number] = []).Add(ChapterFileLanguage.Of(c));
            }

            if (Chapter.IsVolumeEntry(c) && c.Volume is { } entryVolume)
            {
                (volumeEntryLanguages.TryGetValue(entryVolume, out var list) ? list : volumeEntryLanguages[entryVolume] = [])
                    .Add(ChapterFileLanguage.Of(c));
            }
        }

        static bool Has<TKey>(Dictionary<TKey, List<string>> languages, TKey key, string language) where TKey : notnull =>
            languages.TryGetValue(key, out var list) && list.Any(l => SourceLanguages.Same(l, language));

        foreach (var chapter in chapters)
            Note(chapter);

        foreach (var file in unlinked.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            // A name that could be several of the series' languages names none of them.
            var language = ChapterFileLanguage.FromName(file.Path, seriesLanguages) switch
            {
                null => seriesLanguages.FirstOrDefault() ?? FileNameBuilder.DefaultLanguage,
                { Count: 1 } one => one.First(),
                _ => null
            };
            if (language is null) continue;

            var parsed = file.Parsed;
            var volume = parsed.VolumeEnd is null ? parsed.Volume : null;
            List<decimal> numbers = parsed.IsChapter ? [parsed.Number!.Value] : [.. markers(file.Path)];
            var fresh = numbers.Where(n => n > 0 && !Has(numberLanguages, n, language)).ToList();
            foreach (var number in fresh)
            {
                Add(new Chapter
                {
                    SeriesId = series.Id,
                    Number = number,
                    NumberRaw = number.ToString("0.###", CultureInfo.InvariantCulture),
                    Volume = volume,
                    Language = language,
                    Wanted = Chapter.WantedUnder(series.MonitorNewItems, number, skipSpecials),
                    ChapterFileId = file.FileId
                });
            }

            if (!parsed.IsVolume || numbers.Count > 0 || volumeEntriesAbove is not { } above) continue;

            for (var v = parsed.Volume!.Value; v <= (parsed.VolumeEnd ?? parsed.Volume.Value); v++)
            {
                if (v <= above || Has(volumeEntryLanguages, v, language)) continue;

                Add(new Chapter
                {
                    SeriesId = series.Id,
                    Volume = v,
                    Language = language,
                    // Nothing can download a volume entry, so it never counts as missing; while it
                    // has its file, the file alone counts it toward the total.
                    Wanted = false,
                    ChapterFileId = file.FileId
                });
            }
        }

        return built;

        void Add(Chapter chapter)
        {
            built.Add(chapter);
            Note(chapter);
        }
    }

    public async Task<int> RetireVolumeEntriesAsync(Series series, List<Chapter> chapters, CancellationToken ct)
    {
        var retiring = chapters
            .Where(c => Chapter.IsVolumeEntry(c) && c.ChapterFileId is { } fileId &&
                        chapters.Any(o => o.Number != null && o.ChapterFileId == fileId))
            .ToList();
        if (retiring.Count == 0) return 0;

        // Progress can only move onto rows that have ids.
        await db.SaveChangesAsync(ct);
        var rows = await db.ChapterProgress.IgnoreQueryFilters().Where(p => p.SeriesId == series.Id).ToListAsync(ct);
        var bookmarks = await db.ReaderBookmarks.IgnoreQueryFilters()
            .Where(b => b.SeriesId == series.Id).ToListAsync(ct);
        var notes = await db.ChapterNotes.IgnoreQueryFilters().Where(n => n.SeriesId == series.Id).ToListAsync(ct);
        var silentMarks = new Dictionary<int, (decimal Chapter, int Volume)>();

        foreach (var entry in retiring)
        {
            var takers = ChapterOrder.Sort(
                chapters.Where(c => c.Number != null && c.ChapterFileId == entry.ChapterFileId),
                c => c.Number, c => c.Volume, c => c.Id);
            foreach (var row in rows.Where(p => p.ChapterId == entry.Id).ToList())
            {
                var free = takers.Where(t => !rows.Any(p => p.UserId == row.UserId && p.ChapterId == t.Id)).ToList();
                if (free.Count == 0 || (row.UnreadAt is not null && !row.Completed))
                {
                    db.ChapterProgress.Remove(row);
                    rows.Remove(row);
                    continue;
                }

                row.ChapterId = free[0].Id;
                if (!row.Completed) continue;

                foreach (var taker in free.Skip(1))
                {
                    var copy = new ChapterProgress
                    {
                        UserId = row.UserId,
                        SeriesId = series.Id,
                        ChapterId = taker.Id,
                        Completed = true,
                        Watched = row.Watched,
                        BulkMarked = true,
                        StartedAt = row.StartedAt,
                        UpdatedAt = row.UpdatedAt,
                        CompletedAt = row.CompletedAt
                    };
                    db.ChapterProgress.Add(copy);
                    rows.Add(copy);
                }

                var highest = (takers.Max(t => t.Number!.Value), entry.Volume!.Value);
                silentMarks[row.UserId] = silentMarks.TryGetValue(row.UserId, out var mark) && mark.Chapter >= highest.Item1
                    ? mark
                    : highest;
            }

            foreach (var bookmark in bookmarks.Where(b => b.ChapterId == entry.Id).ToList())
            {
                if (takers.Count > 0 &&
                    !bookmarks.Any(b => b.ChapterId == takers[0].Id && b.UserId == bookmark.UserId && b.PageIndex == bookmark.PageIndex))
                    bookmark.ChapterId = takers[0].Id;
                else
                {
                    db.ReaderBookmarks.Remove(bookmark);
                    bookmarks.Remove(bookmark);
                }
            }

            // A volume's page index means nothing in one chapter's slice, so the note keeps only its chapter.
            foreach (var note in notes.Where(n => n.ChapterId == entry.Id))
            {
                note.ChapterId = takers[0].Id;
                note.PageIndex = null;
            }

            db.Chapters.Remove(entry);
            chapters.Remove(entry);
        }

        await db.SaveChangesAsync(ct);
        foreach (var (userId, (chapter, volume)) in silentMarks)
            await progress.ImportSilentAsync(userId, series.Id, null, series.Title, (double)chapter, volume, ct);

        logger.LogInformation("Handed {Count} volume entries of '{Title}' over to the chapters a source lists",
            retiring.Count, series.Title);
        return retiring.Count;
    }
}
