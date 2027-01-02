using System.Globalization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Chapter rows built from the files on disk for what no source lists, so a series that is all on
/// disk can still be read, marked read and finished. Runs at the end of every link pass
/// (<see cref="CbzLinkService"/>), after the linker has placed what it could.
/// <para>
/// A chapter file gets a row under its parsed number. A volume file gets one row per chapter its
/// page names mark, or, without markers, one <see cref="Chapter.IsVolumeEntry"/> per volume it spans,
/// but only for a volume past every volume the series' chapters carry while a source lists any of
/// them (<see cref="VolumeEntriesAbove"/>): an earlier volume holds chapters a source lists without
/// saying so. A row is never built for a number or volume the series already has: the linker
/// declined that file for a reason. One-shots (no number
/// in the name) and chapter 0 are left to the linker as before.
/// </para>
/// <para>
/// Numbered rows need nothing more when a source lists them later: sync matches by number and
/// language and adds its link to the same row. A volume entry is retired by
/// <see cref="RetireVolumeEntriesAsync"/> once the linker gives its file to numbered chapters.
/// </para>
/// </summary>
public class ChapterFromFilesService(
    MakiDbContext db, ReadingProgressService progress, IAppSettings settings, ILogger<ChapterFromFilesService> logger)
{
    public sealed record FileOnDisk(int FileId, string Path, ParsedReleaseFile Parsed);

    /// <summary>
    /// Adds a row for every file in <paramref name="files"/> that no chapter in
    /// <paramref name="chapters"/> points at, to the context and to the list. The caller saves.
    /// Returns how many files gained a chapter.
    /// </summary>
    /// <param name="markers">A volume's chapter markers; a link pass hands over the ones it already read.</param>
    /// <param name="language">The language of every file, when known; null reads it off each name.</param>
    public async Task<int> BuildAsync(
        Series series, List<Chapter> chapters, IReadOnlyCollection<FileOnDisk> files, CancellationToken ct,
        Func<string, IReadOnlyList<decimal>>? markers = null, string? language = null)
    {
        var linked = chapters.Where(c => c.ChapterFileId != null).Select(c => c.ChapterFileId!.Value).ToHashSet();
        var open = files.Where(f => f.Parsed.IsRecognized && (!linked.Contains(f.FileId) || f.Parsed.Chapters is not null)).ToList();
        if (open.Count == 0)
        {
            return 0;
        }

        // Before ranges were read, a file named for one got its first chapter only. It gets the rest here,
        // unless a source lists the series and so says which chapters there are.
        var sourceListed = await db.ChapterSourceLinks.AnyAsync(l => l.Chapter!.SeriesId == series.Id, ct);
        var unlinked = sourceListed ? open.Where(f => !linked.Contains(f.FileId)).ToList() : open;
        var folded = (await db.ChapterFolds.AsNoTracking().Where(f => f.SeriesId == series.Id).ToListAsync(ct))
            .SelectMany(f => f.Parts.Select(p => (p.Number, f.Language))).ToList();
        var skipSpecials = await settings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true";
        var built = Plan(series, chapters, unlinked, VolumeEntriesAbove(chapters, sourceListed),
            markers ?? VolumeChapterScanner.ScanCbz, skipSpecials, language, folded);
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

    /// <summary>
    /// The volume above which a markerless volume file may become a volume entry: none (0) while no
    /// source lists a chapter, the highest volume a numbered chapter carries once one does, and null
    /// (never) when a source lists chapters but none of them has a volume.
    /// </summary>
    internal static int? VolumeEntriesAbove(IEnumerable<Chapter> chapters, bool sourceListed) =>
        !sourceListed ? 0 : chapters.Where(c => c.Number is not null).Max(c => c.Volume);

    /// <param name="volumeEntriesAbove">
    /// Volumes above this may become volume entries when their file has no chapter markers; null for none.
    /// </param>
    /// <param name="folded">
    /// Parts that were made into one chapter. A part file still on disk, because it could not go to the recycle
    /// bin, does not bring its chapter back.
    /// </param>
    internal static List<Chapter> Plan(
        Series series, IReadOnlyList<Chapter> chapters, IEnumerable<FileOnDisk> unlinked, int? volumeEntriesAbove,
        Func<string, IReadOnlyList<decimal>> markers, bool skipSpecials, string? fileLanguage = null,
        IReadOnlyCollection<(decimal Number, string Language)>? folded = null)
    {
        var seriesLanguages = ChapterFileLanguage.SeriesLanguages(chapters);
        var built = new List<Chapter>();

        // The languages each number and each volume entry already has, kept up to date as rows are built,
        // so a file's numbers are checked against them rather than against every chapter of the series.
        // Volume 2's chapter 1 is a chapter of its own only when the numbering starts over in each volume.
        var files = unlinked.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var restarts = VolumeNumbering.Restarts(chapters.Select(c => (c.Number, c.Volume))
            .Concat(files.Select(f => (f.Parsed.Number ?? f.Parsed.Chapters?.First, f.Parsed.Volume))));
        var numberLanguages = new Dictionary<decimal, List<(string Language, int? Volume)>>();
        var volumeEntryLanguages = new Dictionary<int, List<string>>();
        void Note(Chapter c)
        {
            if (c.Number is { } number)
            {
                (numberLanguages.TryGetValue(number, out var list) ? list : numberLanguages[number] = [])
                    .Add((ChapterFileLanguage.Of(c), c.Volume));
            }

            if (Chapter.IsVolumeEntry(c) && c.Volume is { } entryVolume)
            {
                (volumeEntryLanguages.TryGetValue(entryVolume, out var list) ? list : volumeEntryLanguages[entryVolume] = [])
                    .Add(ChapterFileLanguage.Of(c));
            }
        }

        bool HasNumber(decimal number, int? volume, string language) =>
            numberLanguages.TryGetValue(number, out var list) && list.Any(l => SourceLanguages.Same(l.Language, language) &&
                (!restarts || VolumeNumbering.SameVolume(l.Volume, volume)));
        bool HasVolumeEntry(int volume, string language) =>
            volumeEntryLanguages.TryGetValue(volume, out var list) && list.Any(l => SourceLanguages.Same(l, language));

        foreach (var chapter in chapters)
        {
            Note(chapter);
        }

        foreach (var file in files)
        {
            // A name that could be several of the series' languages names none of them.
            var language = fileLanguage ?? ChapterFileLanguage.FromName(file.Path, seriesLanguages) switch
            {
                null => seriesLanguages.FirstOrDefault() ?? FileNameBuilder.DefaultLanguage,
                { Count: 1 } one => one.First(),
                _ => null
            };
            if (language is null)
            {
                continue;
            }

            var parsed = file.Parsed;
            var volume = parsed.VolumeEnd is null ? parsed.Volume : null;
            IReadOnlyList<decimal> numbers = parsed.IsChapter && parsed.Chapters is null
                ? [parsed.Number!.Value]
                : parsed.Contents(markers(file.Path), parsed.NamedChapters.Select(n => (decimal?)n));
            var fresh = numbers
                .Where(n => n > 0 && !HasNumber(n, volume, language) &&
                            folded?.Any(p => p.Number == n && SourceLanguages.Same(p.Language, language)) is not true)
                .ToList();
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

            if (!parsed.IsVolume || numbers.Count > 0 || volumeEntriesAbove is not { } above)
            {
                continue;
            }

            for (var v = parsed.Volume!.Value; v <= (parsed.VolumeEnd ?? parsed.Volume.Value); v++)
            {
                if (v <= above || HasVolumeEntry(v, language))
                {
                    continue;
                }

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

    /// <summary>
    /// Removes every volume entry whose file now also backs numbered chapters, moving each reader's
    /// progress onto them: a finished volume marks all of them read (as a bulk mark, with the high
    /// water mark raised silently, since the read was already counted once), a volume part read marks
    /// the chapters before the page reached the same way and keeps its place in the one that holds it.
    /// Without chapter starts, marked by hand or in the page names, the place stays on the first of them. Saves.
    /// </summary>
    public async Task<int> RetireVolumeEntriesAsync(Series series, List<Chapter> chapters, CancellationToken ct)
    {
        var retiring = chapters
            .Where(c => Chapter.IsVolumeEntry(c) && c.ChapterFileId is { } fileId &&
                        chapters.Any(o => o.Number != null && o.ChapterFileId == fileId))
            .ToList();
        if (retiring.Count == 0)
        {
            return 0;
        }

        // Progress can only move onto rows that have ids.
        await db.SaveChangesAsync(ct);
        var rows = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.SeriesId == series.Id)
            .ToListAsync(ct);
        var bookmarks = await db.ReaderBookmarks.IgnoreQueryFilters()
            .Where(b => b.SeriesId == series.Id)
            .ToListAsync(ct);
        var notes = await db.ChapterNotes.IgnoreQueryFilters()
            .Where(n => n.SeriesId == series.Id)
            .ToListAsync(ct);
        var silentMarks = new Dictionary<int, (decimal Chapter, int Volume)>();

        foreach (var entry in retiring)
        {
            var takers = ChapterOrder.Sort(
                chapters.Where(c => c.Number != null && c.ChapterFileId == entry.ChapterFileId),
                c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, Chapter.NumbersRestart(chapters));
            var places = rows.Any(p => p.ChapterId == entry.Id && !p.Completed && p.UnreadAt is null) ||
                         bookmarks.Any(b => b.ChapterId == entry.Id)
                ? await PlacesAsync(series, entry, takers, ct)
                : [];
            foreach (var row in rows.Where(p => p.ChapterId == entry.Id).ToList())
            {
                var free = takers.Where(t => !rows.Any(p => p.UserId == row.UserId && p.ChapterId == t.Id)).ToList();
                if (free.Count == 0)
                {
                    db.ChapterProgress.Remove(row);
                    rows.Remove(row);
                    continue;
                }

                if (row.UnreadAt is not null && !row.Completed)
                {
                    // Every chapter keeps the mark, or the next Kavita or tracker import reads them again.
                    row.ChapterId = free[0].Id;
                    foreach (var taker in free.Skip(1))
                    {
                        var copy = new ChapterProgress
                        {
                            UserId = row.UserId, SeriesId = series.Id, ChapterId = taker.Id,
                            StartedAt = row.StartedAt, UpdatedAt = row.UpdatedAt, UnreadAt = row.UnreadAt
                        };
                        db.ChapterProgress.Add(copy);
                        rows.Add(copy);
                    }

                    continue;
                }

                List<Chapter> read;
                if (row.Completed)
                {
                    row.ChapterId = free[0].Id;
                    read = free.Skip(1).ToList();
                }
                else if (PlaceOf(places, row.PageIndex) is { } place)
                {
                    read = free.Where(t => places.Any(p => p.Chapter == t && p.End <= place.Start)).ToList();
                    if (free.Contains(place.Chapter))
                    {
                        row.ChapterId = place.Chapter.Id;
                        row.PageIndex = Math.Max(0, row.PageIndex - place.Start);
                        row.PageCount = place.End - place.Start;
                    }
                    else
                    {
                        db.ChapterProgress.Remove(row);
                        rows.Remove(row);
                    }
                }
                else
                {
                    row.ChapterId = free[0].Id;
                    continue;
                }

                foreach (var taker in read)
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
                        CompletedAt = row.CompletedAt ?? row.UpdatedAt
                    };
                    db.ChapterProgress.Add(copy);
                    rows.Add(copy);
                }

                if (!row.Completed && read.Count == 0)
                {
                    continue;
                }

                var highest = row.Completed
                    ? (Chapter: takers.Max(t => t.Number!.Value), Volume: entry.Volume!.Value)
                    : (Chapter: read.Max(t => t.Number!.Value), Volume: 0);
                var mark = silentMarks.GetValueOrDefault(row.UserId);
                silentMarks[row.UserId] = (Math.Max(mark.Chapter, highest.Chapter), Math.Max(mark.Volume, highest.Volume));
            }

            foreach (var bookmark in bookmarks.Where(b => b.ChapterId == entry.Id).ToList())
            {
                var place = PlaceOf(places, bookmark.PageIndex);
                var taker = place?.Chapter ?? takers[0];
                var page = Math.Max(0, bookmark.PageIndex - (place?.Start ?? 0));
                if (!bookmarks.Any(b => b.ChapterId == taker.Id && b.UserId == bookmark.UserId && b.PageIndex == page))
                {
                    (bookmark.ChapterId, bookmark.PageIndex) = (taker.Id, page);
                }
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

        using (db.MovingReads())
        {
            await db.SaveChangesAsync(ct);
        }

        foreach (var (userId, (chapter, volume)) in silentMarks)
        {
            await progress.ImportSilentAsync(userId, series.Id, null, series.Title, (double)chapter, volume, ct);
        }

        logger.LogInformation("Handed {Count} volume entries of '{Title}' over to the chapters a source lists",
            retiring.Count, series.Title);
        return retiring.Count;
    }

    /// <summary>The pages of a volume file one chapter holds; <paramref name="End"/> is the page after the last.</summary>
    private sealed record Place(Chapter Chapter, int Start, int End);

    /// <summary>
    /// Which pages of the entry's file each taker holds, as the reader cuts them: by the starts marked by hand, which
    /// may leave some of them out, else by the page names. Empty when those do not say so for every one of them, or
    /// the file cannot be read.
    /// </summary>
    private async Task<List<Place>> PlacesAsync(Series series, Chapter entry, List<Chapter> takers, CancellationToken ct)
    {
        var file = await db.ChapterFiles.Where(f => f.Id == entry.ChapterFileId)
            .Select(f => new { f.RelativePath, f.ChapterMarks }).FirstOrDefaultAsync(ct);
        var root = await db.RootFolders.Where(r => r.Id == series.RootFolderId).Select(r => r.Path).FirstOrDefaultAsync(ct);
        if (file is null || root is null || LibraryPaths.Resolve(root, file.RelativePath) is not { } path)
        {
            return [];
        }

        var (total, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(path);
        var marks = ChapterMarks.Parse(file.ChapterMarks) is { } set && set.PageCount == total ? set : null;
        boundaries = marks?.Boundaries ?? boundaries;
        var places = new List<Place>();
        foreach (var taker in takers)
        {
            var marked = boundaries.Where(b => b.Chapter == taker.Number).ToList();
            if (marked.Count != 1)
            {
                if (marks is not null)
                {
                    continue;
                }

                return [];
            }

            var after = boundaries.Where(b => b.PageIndex > marked[0].PageIndex).Select(b => b.PageIndex);
            places.Add(new Place(taker, marked[0].PageIndex, after.DefaultIfEmpty(total).Min()));
        }

        return places;
    }

    /// <summary>The chapter holding a page of the volume; pages no chapter claims go with the one before them.</summary>
    private static Place? PlaceOf(List<Place> places, int page) =>
        places.Where(p => p.Start <= page).MaxBy(p => p.Start) ?? places.MinBy(p => p.Start);
}
