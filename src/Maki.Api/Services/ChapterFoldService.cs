using System.Globalization;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Acts on the folds the pages confirmed (<see cref="ChapterReconciler.CheckPages"/>): a source's
/// sub-chapters 10.1 and 10.2 become part of the whole chapter row 10. The source's parts become one
/// link on that row (<see cref="ChapterSourceLink.Parts"/>), a <see cref="ChapterFold"/> keeps sync
/// listing them that way, and a part row no other source lists goes, its reads carried onto the whole.
/// <para>
/// Nothing is lost on the way. A floor waits, and is tried again at the next pass, while a part row is
/// downloading, while a part has a file and the whole has none yet (the whole is downloaded first), or
/// while a part's file also backs another chapter. A part file the whole replaces goes to the recycle
/// bin, so it can be restored. Reading positions, bookmarks and page notes move by the pages of the
/// parts before them, scaled to the whole's file when it has another page count.
/// </para>
/// <para>
/// A floor no source lists whole (<see cref="JoinedReason"/>) has no row to fold into, so
/// <see cref="JoinPartsAsync"/> makes it, and joins the part files into its file when all are on disk.
/// </para>
/// </summary>
public class ChapterFoldService(
    MakiDbContext db,
    ChapterFoldPreviewService previews,
    ChapterFileDeletion deletion,
    ChapterPartJoiner joiner,
    SourceRegistry sources,
    IAppSettings settings,
    TimeProvider time,
    ILogger<ChapterFoldService> logger,
    VolumeFirstDeferrals? deferrals = null,
    AppPaths? paths = null)
{
    public const string ConfirmedReason = "pagesMatch";

    /// <summary>The parts hold different pages and no source lists the whole they make up.</summary>
    public const string JoinedReason = "partsSeparate";

    /// <param name="decided">The floors <paramref name="seriesId"/> decides to, when the caller already has them.</param>
    /// <param name="newlyWanted">
    /// Collects the whole chapters made here that are wanted though none of their parts were: with specials
    /// off, nothing would have downloaded them. The caller queues them
    /// (<see cref="Jobs.RefreshMonitoredSeriesJob.QueueJoinedAsync"/>).
    /// </param>
    /// <returns>How many source runs of parts were folded.</returns>
    public async Task<int> ApplyAsync(
        int? seriesId, CancellationToken ct, IReadOnlyList<FoldFloor>? decided = null,
        ICollection<(int SeriesId, int ChapterId)>? newlyWanted = null)
    {
        var floors = decided ?? (await previews.DecideAsync(seriesId, ct)).Floors;
        var folded = 0;
        foreach (var series in floors
                     .Where(f => f.Decision is { State: FoldState.Merged, Fold: true, Reason: ConfirmedReason }
                         or { State: FoldState.AgreedSplit, Fold: true, Reason: JoinedReason })
                     .GroupBy(f => f.SeriesId))
        {
            try
            {
                using (await SeriesLocks.SeriesAsync(series.Key, ct))
                {
                    folded += await ApplySeriesAsync(series.Key, [.. series], newlyWanted, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not fold the chapters of series {SeriesId}", series.Key);
                db.ChangeTracker.Clear();
            }
        }

        if (folded > 0)
        {
            ChapterFoldPreviewService.Invalidate();
        }

        return folded;
    }

    private async Task<int> ApplySeriesAsync(
        int seriesId, List<FoldFloor> floors, ICollection<(int SeriesId, int ChapterId)>? newlyWanted, CancellationToken ct)
    {
        var series = await db.Series.Include(s => s.RootFolder).Include(s => s.SourceMappings)
            .FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null || series.ArchivedAt is not null)
        {
            return 0;
        }

        var chapters = await db.Chapters.Where(c => c.SeriesId == seriesId).Include(c => c.SourceLinks).ToListAsync(ct);
        var existing = await db.ChapterFolds.Where(f => f.SeriesId == seriesId).ToListAsync(ct);
        var chapterIds = chapters.Select(c => (int?)c.Id).ToList();
        var active = (await db.DownloadQueue.IgnoreQueryFilters()
                .Where(q => chapterIds.Contains(q.ActiveChapterId))
                .Select(q => q.ActiveChapterId!.Value)
                .ToListAsync(ct))
            .ToHashSet();

        var folded = 0;
        foreach (var floor in floors)
        {
            if (floor.Decision.State == FoldState.AgreedSplit)
            {
                var joined = await JoinPartsAsync(series, chapters, existing, active, floor, newlyWanted, ct);
                existing.AddRange(joined);
                folded += joined.Count;
                continue;
            }

            foreach (var (mappingName, numbers) in floor.Decision.Parts)
            {
                if (!floor.MappingIds.TryGetValue(mappingName, out var mappingId) ||
                    existing.Any(f => f.SourceMappingId == mappingId && f.Floor == floor.Decision.Floor &&
                                      SourceLanguages.Same(f.Language, floor.Language)))
                {
                    continue;
                }

                if (await FoldAsync(series, chapters, active, floor, mappingId, numbers, ct) is { } fold)
                {
                    existing.Add(fold);
                    folded++;
                }
            }
        }

        if (folded > 0 && series.NumberingClash is not null)
        {
            await NarrowClashAsync(series, ct);
        }

        if (folded > 0)
        {
            ChapterFoldPreviewService.Invalidate();
        }

        return folded;
    }

    /// <summary>
    /// The clash warning is set by sync, which would otherwise show it until the next full refresh even
    /// when the fold just removed the rows it was about. Pairs are only dropped here, never added: what
    /// the links hold is a snapshot, and only a sync sees the sources as they are now.
    /// </summary>
    private async Task NarrowClashAsync(Series series, CancellationToken ct)
    {
        var links = await db.ChapterSourceLinks
            .Where(l => l.Chapter!.SeriesId == series.Id && l.SourceMapping!.Enabled)
            .Select(l => new { l.SourceMapping!.SourceName, l.Chapter!.Number })
            .ToListAsync(ct);
        var numbersBySource = links.GroupBy(l => l.SourceName).ToDictionary(
            g => g.Key, IReadOnlyCollection<decimal?> (g) => [.. g.Select(l => l.Number)]);
        var still = NumberingClashDetector.Detect(numbersBySource)
            .Select(c => $"{c.SubChapterSource}|{c.WholeChapterSource}")
            .ToHashSet(StringComparer.Ordinal);
        var kept = series.NumberingClash!.Split(';').Where(still.Contains).ToList();
        var value = kept.Count == 0 ? null : string.Join(';', kept);
        if (value == series.NumberingClash)
        {
            return;
        }

        logger.LogInformation("Numbering clash on series {SeriesId} after folding: {Value}", series.Id, value ?? "cleared");
        series.NumberingClash = value;
        await db.SaveChangesAsync(ct);
    }

    private async Task<ChapterFold?> FoldAsync(
        Series series, List<Chapter> chapters, HashSet<int> active, FoldFloor floor, int mappingId,
        IReadOnlyList<decimal> numbers, CancellationToken ct)
    {
        // Two rows under one number (per-volume numbering) leave it unclear which is meant, so nothing folds.
        Chapter? Row(decimal number) => chapters.Where(c =>
            c.Number == number && SourceLanguages.Same(c.Language, floor.Language)).ToList() is [var only] ? only : null;

        var keeper = Row(floor.Decision.Floor);
        var parts = numbers.Select(Row).ToList();
        // A source listing "f, f.2" has its part 1 on the whole's own row, whose link and reads stand
        // for part 1 only; folding it would take that link away and read part 1's progress as the whole's.
        if (keeper is null || parts.Any(p => p is null) || parts.Contains(keeper))
        {
            return null;
        }

        var rows = parts.OfType<Chapter>().ToList();
        // A part the user numbered or titled by hand stays the row they set, so its floor does not fold.
        if (rows.Any(r => r.EditedAt is not null))
        {
            return null;
        }

        var links = rows.Select(r => r.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mappingId)).ToList();
        if (links.Any(l => l is null))
        {
            return null;
        }

        // The decision read these uploads' hashes. A part without them was re-uploaded since (sync drops
        // the hashes of a new upload), so its pages were never checked and it waits for the next pass.
        var partLinks = links.OfType<ChapterSourceLink>().ToList();
        var pages = partLinks.Select(l => ChapterPageMatch.Parse(l.PageHashes)?.Count ?? 0).ToList();
        if (pages.Any(p => p <= 0))
        {
            return null;
        }

        // A row another source lists stays a row; only this source's link leaves it.
        var leaving = rows.Where(r => r.SourceLinks.All(l => l.SourceMappingId == mappingId)).ToList();
        if (leaving.Any(r => active.Contains(r.Id)))
        {
            return null;
        }

        // Reads on a part sit in its file's page space, which a tall-strip split or another scan can make
        // longer or shorter than the source's pages; a part with no file is read as the source serves it.
        var partFiles = rows.Select(r => r.ChapterFileId).OfType<int>().Distinct().ToList();
        var filePages = await db.ChapterFiles.Where(f => partFiles.Contains(f.Id))
            .Select(f => new { f.Id, Pages = f.SplitPageCount ?? f.PageCount })
            .ToDictionaryAsync(f => f.Id, f => f.Pages, ct);
        var lengths = rows.Select((r, i) =>
                r.ChapterFileId is { } id && rows.Count(o => o.ChapterFileId == id) == 1 &&
                filePages.TryGetValue(id, out var n) && n is > 0
                    ? n.Value
                    : pages[i])
            .ToList();

        var files = new List<ChapterFile>();
        foreach (var fileId in leaving.Select(r => r.ChapterFileId).OfType<int>().Distinct().Where(id => id != keeper.ChapterFileId))
        {
            // The whole is downloaded first; a part file that also backs another chapter (a volume) stays.
            if (keeper.ChapterFileId is null || chapters.Any(c => c.ChapterFileId == fileId && !leaving.Contains(c)))
            {
                return null;
            }

            files.Add(await db.ChapterFiles.FirstAsync(f => f.Id == fileId, ct));
        }

        string? root = null;
        if (files.Count > 0)
        {
            root = series.RootFolder?.Path;
            var absolute = files.Select(f => root is null ? null : LibraryPaths.ResolveForDelete(root, f.RelativePath)).ToList();
            if (root is null || absolute.Any(a => a is null) || deletion.Bin.Refusal(root, absolute.OfType<string>()) is not null)
            {
                return null;
            }

            // The parts' files go only when the whole's is really there: a row can still point at a file
            // removed outside Maki until the next scan notices.
            var keeperPath = await db.ChapterFiles.Where(f => f.Id == keeper.ChapterFileId).Select(f => f.RelativePath).FirstOrDefaultAsync(ct);
            if (keeperPath is null || LibraryPaths.ResolveForDelete(root, keeperPath) is not { } keeperAbsolute ||
                !File.Exists(keeperAbsolute))
            {
                return null;
            }
        }

        var fold = FoldOf(series.Id, mappingId, keeper.Language, floor.Decision.Floor, rows, partLinks, pages);

        // Writing the fold first takes SQLite's write lock for the transaction, so nothing can queue a
        // part or save a progress, bookmark or note on it between the reads below and the delete: the
        // chapter's cascade would take a row saved in that gap with it.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChapterFolds.Add(fold);
        await db.SaveChangesAsync(ct);

        var leavingIds = leaving.Select(r => (int?)r.Id).ToList();
        if (await db.DownloadQueue.IgnoreQueryFilters().AnyAsync(q => leavingIds.Contains(q.ActiveChapterId), ct))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            db.Entry(fold).State = EntityState.Detached;
            return null;
        }

        if (keeper.SourceLinks.All(l => l.SourceMappingId != mappingId))
        {
            db.ChapterSourceLinks.Add(JoinedLink(keeper, mappingId, floor.Decision.Floor, partLinks, pages, fold.PartsJson, LatestUpload(series, mappingId)));
        }

        db.ChapterSourceLinks.RemoveRange(partLinks);
        foreach (var row in rows)
        {
            row.SourceLinks.Remove(partLinks[rows.IndexOf(row)]);
        }

        // A whole served as a slice of a shared volume file is read in its own pages, not the archive's.
        var wholePages = keeper.ChapterFileId is { } keeperFile &&
                         !chapters.Any(c => c.ChapterFileId == keeperFile && c.Id != keeper.Id && !leaving.Contains(c))
            ? await db.ChapterFiles.Where(f => f.Id == keeperFile).Select(f => f.SplitPageCount ?? f.PageCount).FirstOrDefaultAsync(ct)
            : null;
        if (wholePages <= 0)
        {
            wholePages = null;
        }

        var position = PartPositions.Of(rows, lengths, wholePages);
        await MoveReadsAsync(series.Id, keeper, [.. rows.Select(r => r.Id)], leaving, position, ct);
        foreach (var row in leaving)
        {
            keeper.Wanted |= row.Wanted;
            keeper.ReleaseDate ??= row.ReleaseDate;
            chapters.Remove(row);
            db.Chapters.Remove(row);
        }

        // Moving reads is not reading: the series' reading status stays as the reader left it.
        using (db.MovingReads())
        {
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        logger.LogInformation(
            "Folded {Parts} of mapping {MappingId} into chapter {Floor} of series {SeriesId}",
            string.Join(", ", numbers.Select(n => n.ToString(CultureInfo.InvariantCulture))), mappingId,
            floor.Decision.Floor, series.Id);

        await BinPartsAsync(series, files, floor.Decision.Floor);
        return fold;
    }

    /// <summary>
    /// Makes the whole chapter of a floor every source lists in parts, and folds every source's parts into it
    /// in one go: with one of them left out, the whole would sit beside its own parts. The parts' files are
    /// joined into the whole's file; when none has one, the whole is downloaded like any missing chapter,
    /// its parts joined. Waits while some parts are on disk and others are not, and wherever
    /// <see cref="FoldAsync"/> does.
    /// </summary>
    private async Task<IReadOnlyList<ChapterFold>> JoinPartsAsync(
        Series series, List<Chapter> chapters, List<ChapterFold> existing, HashSet<int> active, FoldFloor floor,
        ICollection<(int SeriesId, int ChapterId)>? newlyWanted, CancellationToken ct)
    {
        var number = floor.Decision.Floor;
        List<Chapter> At(decimal n) => [.. chapters.Where(c => c.Number == n && SourceLanguages.Same(c.Language, floor.Language))];

        // Until an import has linked its files, a part on disk still reads as missing.
        var candidates = floor.Decision.Parts.Values.First().Select(At).ToList();
        if (series.PendingImportLink != PendingImportLink.None || candidates.Any(c => c.Count != 1) || At(number) is { Count: > 1 })
        {
            return [];
        }

        var rows = candidates.Select(c => c[0]).ToList();
        var keeper = At(number).SingleOrDefault();
        if (rows.Any(r => r.EditedAt is not null || active.Contains(r.Id)) ||
            (keeper is not null && (active.Contains(keeper.Id) ||
                                    keeper.SourceLinks.Any(l => floor.MappingIds.Values.Contains(l.SourceMappingId)))))
        {
            return [];
        }

        var decided = floor.Decision.Parts.Keys.Select(name => floor.MappingIds[name]).ToList();
        var linking = decided.Concat(rows.SelectMany(r => r.SourceLinks).Select(l => l.SourceMappingId)).Distinct().ToList();
        var links = linking.ToDictionary(
            id => id, id => rows.Select(r => r.SourceLinks.FirstOrDefault(l => l.SourceMappingId == id)).OfType<ChapterSourceLink>().ToList());
        var evidence = linking.ToDictionary(id => id, id => links[id].Select(ChapterFoldPreviewService.Evidence).OfType<PageEvidence>().ToList());

        // Compared again on what the links hold now, under the series lock: an upload replaced, or hashed
        // anew, since the decision was made on other pages.
        bool Separate(int id) => links[id].Count == rows.Count && evidence[id].Count == rows.Count &&
                                 ChapterPageMatch.CompareParts(evidence[id]).Verdict == PartsVerdict.Separate;
        if (linking.Any(id => (decided.Contains(id) ? !Separate(id) : floor.MappingIds.Values.Contains(id)) ||
                              existing.Any(f => f.SourceMappingId == id && f.Floor == number && SourceLanguages.Same(f.Language, floor.Language))))
        {
            return [];
        }

        // A switched-off source folds along only on pages of its own. Otherwise its links go with the rows, and
        // its parts are checked against the whole once it is switched on and synced again.
        var mappingIds = linking.Where(Separate).ToList();
        var pages = mappingIds.ToDictionary(id => id, IReadOnlyList<int> (id) => [.. evidence[id].Select(e => e.Pages.Count)]);
        var listed = pages[decided[0]];

        var fileIds = rows.Select(r => r.ChapterFileId).OfType<int>().ToList();
        if (fileIds.Distinct().Count() != fileIds.Count || fileIds.Contains(keeper?.ChapterFileId ?? 0) ||
            chapters.Any(c => c.ChapterFileId is { } id && fileIds.Contains(id) && !rows.Contains(c)) ||
            (keeper?.ChapterFileId is null && fileIds.Count > 0 && fileIds.Count < rows.Count))
        {
            return [];
        }

        var byId = await db.ChapterFiles.Where(f => fileIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, ct);
        var files = fileIds.Select(id => byId[id]).ToList();
        var root = series.RootFolder?.Path;
        if (files.Count > 0)
        {
            var absolute = files.Select(f => root is null ? null : LibraryPaths.ResolveForDelete(root, f.RelativePath)).OfType<string>().ToList();
            if (root is null || absolute.Count != files.Count || deletion.Bin.Refusal(root, absolute) is not null)
            {
                return [];
            }
        }

        IReadOnlyList<int> lengths = [.. rows.Select((r, i) =>
            r.ChapterFileId is { } id && (byId[id].SplitPageCount ?? byId[id].PageCount) is > 0 and var n ? n : listed[i])];
        int? wholePages = null;
        if (keeper?.ChapterFileId is { } keeperFile)
        {
            // A file already under the whole number, from a fold that broke or an import: it stands for the
            // parts only when it holds their pages.
            var file = await db.ChapterFiles.FirstAsync(f => f.Id == keeperFile, ct);
            wholePages = file.SplitPageCount ?? file.PageCount;
            if (chapters.Any(c => c.ChapterFileId == keeperFile && c != keeper) ||
                wholePages is not > 0 ||
                root is null || LibraryPaths.ResolveForDelete(root, file.RelativePath) is not { } path || !File.Exists(path) ||
                !await joiner.HoldsAsync(path, evidence[decided[0]], ct))
            {
                return [];
            }
        }

        var whole = keeper ?? await NewWholeAsync(series, chapters, rows, number, ct);
        JoinedParts? joined = null;
        if (wholePages is null && files.Count > 0)
        {
            var origin = series.SourceMappings.FirstOrDefault(m =>
                linking.Contains(m.Id) && string.Equals(m.SourceName, files[0].SourceName, StringComparison.OrdinalIgnoreCase));
            joined = await joiner.JoinAsync(series, whole, files, origin is null ? null : links[origin.Id][0].Url ?? origin.Url, ct);
            if (joined is null)
            {
                return [];
            }

            lengths = joined.Pages;
        }

        var folds = mappingIds.Select(id => FoldOf(series.Id, id, rows[0].Language, number, rows, links[id], pages[id])).ToList();
        // Only the gap beside a chapter the reader has or is getting is filled. Inside a backlog they have not
        // downloaded it stays missing like the chapters around it.
        bool Getting(Chapter c) => c.ChapterFileId is not null || c.FileRemovedAt is not null || active.Contains(c.Id) ||
                                   newlyWanted?.Contains((series.Id, c.Id)) == true;
        var queueNew = keeper is null && joined is null && Chapter.IsMissing(whole) && !rows.Any(r => r.Wanted) &&
                       Neighbours(chapters, whole) is { Count: > 0 } beside && Getting(beside[0]);
        // Parts waiting for a volume release: the whole takes their place, or nothing would queue it afterwards.
        var held = joined is null && deferrals?.For(series.Id) is { } waiting && rows.Any(r => waiting.Contains(r.Id));
        var committed = false;
        using var journal = MoveJournal.Begin(paths, MoveCommit.FileRecorded, series.Id, series.RootFolder is { } folder ? [folder] : [], logger);
        try
        {
            // The folds go first for the write lock, as in FoldAsync.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.ChapterFolds.AddRange(folds);
            await db.SaveChangesAsync(ct);
            var leavingIds = rows.Concat(keeper is null ? [] : [keeper]).Select(r => (int?)r.Id).ToList();
            if (await db.DownloadQueue.IgnoreQueryFilters().AnyAsync(q => leavingIds.Contains(q.ActiveChapterId), ct))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                foreach (var fold in folds)
                {
                    db.Entry(fold).State = EntityState.Detached;
                }

                return [];
            }

            if (keeper is null)
            {
                db.Chapters.Add(whole);
                await db.SaveChangesAsync(ct);
                chapters.Add(whole);
            }

            if (joined is not null)
            {
                whole.ChapterFile = joined.File;
            }

            foreach (var (fold, id) in folds.Zip(mappingIds))
            {
                if (whole.SourceLinks.All(l => l.SourceMappingId != id))
                {
                    db.ChapterSourceLinks.Add(JoinedLink(whole, id, number, links[id], pages[id], fold.PartsJson, LatestUpload(series, id)));
                }
            }

            db.ChapterSourceLinks.RemoveRange(links.Values.SelectMany(l => l));
            whole.DelistedAt = null;
            if (keeper is not null)
            {
                keeper.Wanted |= rows.Any(r => r.Wanted);
                keeper.ReleaseDate ??= rows.Min(r => r.ReleaseDate);
            }

            await MoveReadsAsync(series.Id, whole, [.. rows.Select(r => r.Id)], rows, PartPositions.Of(rows, lengths, wholePages), ct);
            foreach (var row in rows)
            {
                chapters.Remove(row);
                db.Chapters.Remove(row);
            }

            using (db.MovingReads())
            {
                await db.SaveChangesAsync(ct);
            }

            // Last before the commit, so a crash has the least room to leave the joined file beside its parts.
            if (joined is not null)
            {
                journal.Moving(joined.TempPath, joined.FinalPath);
                Directory.CreateDirectory(Path.GetDirectoryName(joined.FinalPath)!);
                File.Move(joined.TempPath, joined.FinalPath, overwrite: false);
            }

            await transaction.CommitAsync(CancellationToken.None);
            committed = true;
            journal.Settled();
        }
        finally
        {
            // A commit can fail and still have been written, so the rows decide whether the joined file stays.
            if (joined is not null && !committed && (!journal.HasMoves || await journal.SettleAsync(db)))
            {
                joiner.Discard(joined.TempPath);
            }
        }

        logger.LogInformation(
            "Joined {Parts} into chapter {Floor} of series {SeriesId}, which {Count} source(s) list only in parts",
            string.Join(", ", rows.Select(r => r.Number!.Value.ToString(CultureInfo.InvariantCulture))), number, series.Id, folds.Count);
        if (held)
        {
            deferrals!.Add(series.Id, [whole.Id]);
        }

        if (queueNew)
        {
            newlyWanted?.Add((series.Id, whole.Id));
        }

        if (joined?.File.ConversionQueuedAtUtc is not null)
        {
            PageConversionWorker.Signal();
        }

        await BinPartsAsync(series, files, number);
        return folds;
    }

    /// <summary>
    /// The whole's new row. It is wanted when any part was, and also when only their numbers kept them out:
    /// with specials off 2.1 and 2.2 are never wanted, and chapter 2 would be skipped with them. A part turned
    /// off by hand looks the same then, so the chapters beside it decide: off when they are off. Parts whose
    /// files were all deleted on purpose leave it deleted too.
    /// </summary>
    private async Task<Chapter> NewWholeAsync(
        Series series, List<Chapter> chapters, List<Chapter> rows, decimal number, CancellationToken ct)
    {
        var skipSpecials = await settings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true";
        var skipChapterZero = await settings.GetAsync(SettingKeys.MonitoringSkipChapterZero, ct) == "true";
        bool Asked(decimal? n) => Chapter.WantedUnder(series.MonitorNewItems, n, skipSpecials, skipChapterZero);
        var removed = rows.Where(Chapter.IsRemoved).ToList();
        var stayRemoved = removed.Count > 0 && rows.All(r => r.ChapterFileId is null && !Chapter.IsMissing(r));
        var whole = new Chapter
        {
            SeriesId = series.Id,
            Number = number,
            NumberRaw = number.ToString(CultureInfo.InvariantCulture),
            Volume = rows.Select(r => r.Volume).FirstOrDefault(v => v is not null),
            Language = rows[0].Language,
            ReleaseDate = rows.Min(r => r.ReleaseDate),
            Wanted = rows.Any(r => r.Wanted),
            FileRemovedAt = stayRemoved ? removed.Max(r => r.FileRemovedAt) : null,
            FileAutoRemoved = stayRemoved && removed.All(r => r.FileAutoRemoved),
        };
        var beside = Neighbours(chapters, whole);
        whole.Wanted |= !stayRemoved && Asked(number) && !rows.Any(r => Asked(r.Number)) &&
                        (beside.Count == 0 || beside.Any(c => c.Wanted));
        return whole;
    }

    /// <summary>The nearest whole-numbered chapters of the same language: the one before, then the one after.</summary>
    private static List<Chapter> Neighbours(List<Chapter> chapters, Chapter whole)
    {
        var numbered = chapters.Where(c => c.Number is not null && c.Number != whole.Number && !Chapter.IsSpecial(c.Number) &&
                                           SourceLanguages.Same(c.Language, whole.Language)).ToList();
        return [.. new[]
        {
            numbered.Where(c => c.Number < whole.Number).MaxBy(c => c.Number),
            numbered.Where(c => c.Number > whole.Number).MinBy(c => c.Number),
        }.OfType<Chapter>()];
    }

    private ChapterFold FoldOf(
        int seriesId, int mappingId, string language, decimal floor, IReadOnlyList<Chapter> rows,
        IReadOnlyList<ChapterSourceLink> links, IReadOnlyList<int> pages) => new()
    {
        SeriesId = seriesId,
        SourceMappingId = mappingId,
        Language = language,
        Floor = floor,
        PartsJson = ChapterFoldPart.Format(rows.Select((r, i) =>
            new ChapterFoldPart(links[i].SourceChapterId, r.Number!.Value, links[i].NumberRaw, pages[i]))),
        FoldedAt = time.GetUtcNow().UtcDateTime,
    };

    /// <summary>Dated as <see cref="ChapterFoldListing.Rewrite"/> will date it, or the next sync reads a replaced upload.</summary>
    private bool LatestUpload(Series series, int mappingId) =>
        series.SourceMappings.FirstOrDefault(m => m.Id == mappingId) is { } mapping &&
        sources.Find(mapping.SourceName) is { ReplacesUploadsInPlace: true };

    /// <summary>The whole's link to a source that lists it in parts, standing for all of them.</summary>
    private static ChapterSourceLink JoinedLink(
        Chapter whole, int mappingId, decimal floor, IReadOnlyList<ChapterSourceLink> parts, IReadOnlyList<int> pages, string partsJson,
        bool latestUpload)
    {
        var first = parts[0];
        var hashes = parts.Select(l => ChapterPageMatch.Parse(l.PageHashes)).ToList();
        return new ChapterSourceLink
        {
            Chapter = whole,
            SourceMappingId = mappingId,
            SourceChapterId = first.SourceChapterId,
            NumberRaw = floor.ToString(CultureInfo.InvariantCulture),
            Volume = first.Volume,
            ReleaseDate = latestUpload ? parts.Max(l => l.ReleaseDate) : parts.Min(l => l.ReleaseDate),
            Group = first.Group,
            Url = first.Url,
            PageCount = pages.Sum(),
            PageHashes = hashes.All(h => h is not null) ? ChapterPageMatch.Format(hashes.SelectMany(h => h!)) : null,
            StripHashes = JoinedStrip(parts),
            Parts = partsJson,
            FirstSeenAt = parts.Select(l => l.FirstSeenAt).Min(),
        };
    }

    /// <summary>
    /// Runs after the fold and the reads are saved, so a bin move that fails, or a stop in between, leaves a
    /// part file on disk with no chapter, never reads that point at nothing.
    /// </summary>
    private async Task BinPartsAsync(Series series, List<ChapterFile> files, decimal floor)
    {
        if (files.Count == 0)
        {
            return;
        }

        var binned = await deletion.DeleteAsync(series, files, CancellationToken.None, RecycleReason.RemoveChapter);
        if (binned.Failed > 0)
        {
            logger.LogWarning(
                "Folded chapter {Floor} of series {SeriesId}, but {Failed} part file(s) could not go to the recycle bin and stay on disk",
                floor, series.Id, binned.Failed);
        }
    }

    /// <summary>
    /// The whole's strip, joined from the parts'. A part whose strip cannot be made makes the whole's
    /// unmakeable too (empty); a part never stripped leaves it unknown (null), so the hasher fetches every
    /// part again (<see cref="FoldLink.ToSourceChapters"/>).
    /// </summary>
    private static string? JoinedStrip(IReadOnlyList<ChapterSourceLink> parts)
    {
        if (parts.Any(l => l.StripHashes == string.Empty))
        {
            return string.Empty;
        }

        var strips = parts.Select(l => ChapterPageMatch.ParseStrip(l.StripHashes)).ToList();
        return strips.All(s => s is not null) ? ChapterPageMatch.FormatStrip([.. strips.SelectMany(s => s!)]) : null;
    }

    /// <summary>Where a page of a part lands in the whole: after the parts before it, scaled to the whole's file.</summary>
    private sealed record PartPositions(IReadOnlyDictionary<int, int> Offsets, int Total, int? WholePages)
    {
        public static PartPositions Of(IReadOnlyList<Chapter> rows, IReadOnlyList<int> lengths, int? wholePages)
        {
            var offsets = new Dictionary<int, int>();
            var offset = 0;
            for (var i = 0; i < rows.Count; i++)
            {
                offsets[rows[i].Id] = offset;
                offset += lengths[i];
            }

            return new PartPositions(offsets, offset, wholePages);
        }

        public int Map(int chapterId, int page)
        {
            var at = Offsets[chapterId] + Math.Max(0, page);
            if (WholePages is { } whole && whole > 0 && whole != Total)
            {
                at = (int)Math.Round((double)at * whole / Total);
            }

            return Math.Clamp(at, 0, Math.Max(0, (WholePages ?? Total) - 1));
        }

        public int Pages => WholePages ?? Total;
    }

    /// <summary>
    /// Every reader's progress, bookmarks and notes on the leaving part rows, moved onto the whole.
    /// A reader who finished every part has finished the whole; one part in, the whole is in progress at
    /// that page. The whole's own progress wins when it is further. Seconds read add up, and so do the
    /// seconds already reported, so nothing is reported twice.
    /// </summary>
    private async Task MoveReadsAsync(
        int seriesId, Chapter keeper, IReadOnlyList<int> parts, List<Chapter> leaving, PartPositions position, CancellationToken ct)
    {
        if (leaving.Count == 0)
        {
            return;
        }

        var ids = leaving.Select(r => r.Id).ToHashSet();
        var order = leaving.OrderBy(r => position.Offsets[r.Id]).Select(r => r.Id).ToList();
        var progress = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.SeriesId == seriesId && (parts.Contains(p.ChapterId) || p.ChapterId == keeper.Id))
            .ToListAsync(ct);
        foreach (var reader in progress.Where(p => ids.Contains(p.ChapterId)).GroupBy(p => p.UserId))
        {
            var rows = reader.OrderBy(p => order.IndexOf(p.ChapterId)).ToList();
            // The whole is finished only once every part is, the ones another source keeps as rows too.
            var all = parts.All(id => progress.Any(p =>
                p.UserId == reader.Key && p.ChapterId == id && p.Completed && p.UnreadAt is null));
            var current = rows.FirstOrDefault(p => !p.Completed || p.UnreadAt is not null) ?? rows[^1];
            var whole = progress.FirstOrDefault(p => p.ChapterId == keeper.Id && p.UserId == reader.Key);
            var carrier = whole ?? current;
            var at = all ? position.Pages - 1 : position.Map(current.ChapterId, current.PageIndex);
            // Finishing every part finishes the whole, even when the whole's own row sits on its last page.
            var ahead = whole is not null && whole.UnreadAt is null && (whole.Completed || (!all && whole.PageIndex >= at));
            var everyRow = whole is null ? rows : [.. rows, whole];

            carrier.ReadSeconds = everyRow.Sum(p => p.ReadSeconds);
            carrier.ReportedSeconds = everyRow.Sum(p => p.ReportedSeconds);
            carrier.StartedAt = everyRow.Min(p => p.StartedAt);
            carrier.UpdatedAt = everyRow.Max(p => p.UpdatedAt);
            carrier.CountedAt = everyRow.Select(p => p.CountedAt).Max();
            if (!ahead)
            {
                carrier.Completed = all;
                carrier.CompletedAt = all ? rows.Select(p => p.CompletedAt).Max() : null;
                carrier.Watched = all && rows.All(p => p.Watched);
                carrier.BulkMarked = all && rows.Any(p => p.BulkMarked);
                carrier.External = rows.All(p => p.External);
                carrier.UnreadAt = all ? null : current.UnreadAt;
                carrier.PageIndex = at;
                carrier.PageOffset = all ? 0 : current.PageOffset;
            }

            // A page count of 0 marks a read imported from a tracker or Kavita, which stats tell apart
            // from reading in Maki (as PageSplitRemap keeps it).
            if (carrier.PageCount > 0)
            {
                carrier.PageCount = position.Pages;
            }

            carrier.ChapterId = keeper.Id;
            foreach (var other in rows.Where(p => !ReferenceEquals(p, carrier)))
            {
                db.ChapterProgress.Remove(other);
            }
        }

        var bookmarks = await db.ReaderBookmarks.IgnoreQueryFilters()
            .Where(b => b.SeriesId == seriesId && (ids.Contains(b.ChapterId) || b.ChapterId == keeper.Id))
            .ToListAsync(ct);
        var taken = bookmarks.Where(b => b.ChapterId == keeper.Id).Select(b => (b.UserId, b.PageIndex)).ToHashSet();
        foreach (var mark in bookmarks.Where(b => ids.Contains(b.ChapterId)).ToList())
        {
            var page = position.Map(mark.ChapterId, mark.PageIndex);
            if (!taken.Add((mark.UserId, page)))
            {
                db.ReaderBookmarks.Remove(mark);
                continue;
            }

            mark.PageIndex = page;
            mark.ChapterId = keeper.Id;
        }

        foreach (var note in await db.ChapterNotes.IgnoreQueryFilters()
                     .Where(n => n.SeriesId == seriesId && ids.Contains(n.ChapterId))
                     .ToListAsync(ct))
        {
            note.PageIndex = note.PageIndex is { } page ? position.Map(note.ChapterId, page) : null;
            note.ChapterId = keeper.Id;
        }
    }
}
