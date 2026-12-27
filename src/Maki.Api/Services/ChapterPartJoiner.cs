using System.IO.Compression;
using Maki.Api.Configuration;
using Maki.Core.ComicInfo;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>A joined archive waiting in the root's <c>.maki/tmp</c>, and the file row it gets once placed.</summary>
/// <param name="Pages">Pages each part file gave, in order.</param>
public sealed record JoinedParts(string TempPath, string FinalPath, ChapterFile File, IReadOnlyList<int> Pages);

/// <summary>
/// Joins the files of a chapter's parts into the whole chapter's file for <see cref="ChapterFoldService"/>,
/// so a folded chapter that is already on disk is not downloaded again. The part files are only read.
/// </summary>
public sealed class ChapterPartJoiner(
    MakiDbContext db,
    NamingService naming,
    ChapterFileQualityService quality,
    SourceRegistry sources,
    AppPaths paths,
    ILogger<ChapterPartJoiner> logger)
{
    /// <summary>
    /// Null when a part file is not a CBZ on disk or cannot be read: its chapter then stays in parts.
    /// The caller moves <see cref="JoinedParts.TempPath"/> into place, or deletes it.
    /// </summary>
    public async Task<JoinedParts?> JoinAsync(
        Series series, Chapter whole, IReadOnlyList<ChapterFile> files, string? url, CancellationToken ct)
    {
        if (series.RootFolder?.Path is not { } root)
        {
            return null;
        }

        var paths = files.Select(f => LibraryPaths.ResolveForDelete(root, f.RelativePath)).OfType<string>().ToList();
        if (paths.Count != files.Count || !paths.All(p => ComicFile.IsCbz(p) && File.Exists(p)))
        {
            return null;
        }

        var source = sources.Find(files[0].SourceName);
        var group = files.Select(f => f.Group).Distinct().Count() == 1 ? files[0].Group : null;
        var tier = files.Min(f => f.Tier);
        var tags = await TagService.LabelsForSeriesAsync(db, series.Id, ct);
        var titleFormat = await naming.ChapterTitleFormatAsync(ct);
        var relativePath = await FreePathAsync(
            root, series.Id, await naming.BuildChapterRelativePathAsync(series, whole, ct, group, source?.DisplayName, tier), ct);
        var temp = Path.Combine(root, ".maki", "tmp", $"join-{Guid.NewGuid():N}.cbz");
        try
        {
            var pages = CbzPackager.Join(
                paths,
                (count, wide) => ComicInfoBuilder.Serialize(ComicInfoBuilder.Build(
                    series, whole, count, group, tags,
                    source is null ? null : new ComicInfoProvenance(source.DisplayName, url, tier), wide, titleFormat)),
                temp);
            var file = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = relativePath,
                Size = new FileInfo(temp).Length,
                SourceName = files[0].SourceName,
                SourceChapterId = files[0].SourceChapterId,
                ReleaseName = Shared(f => f.ReleaseName),
                ReleaseHash = Shared(f => f.ReleaseHash),
                DateAdded = files.Max(f => f.DateAdded),
                NamedByMaki = true,
                Trusted = files.Any(f => f.Trusted),
            };
            quality.Stamp(file, temp, tier, group, ChapterFileMeasureService.SampleSize, ct);
            CarryPageWork(file, files, pages.Sum());
            return new JoinedParts(temp, Path.Combine(root, relativePath), file, pages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Discard(temp);
            logger.LogWarning(ex, "Could not join {Parts} into one chapter file; they stay as they are",
                string.Join(", ", files.Select(f => f.RelativePath)));
            return null;
        }
        catch
        {
            Discard(temp);
            throw;
        }

        string? Shared(Func<ChapterFile, string?> of) => files.Select(of).Distinct().Count() == 1 ? of(files[0]) : null;
    }

    public void Discard(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete {File}", temp);
        }
    }

    /// <summary>
    /// What conversion, splitting and the upscale check said about the parts holds for the same pages in one
    /// file, but only where every part was looked at the same way; otherwise the joined file is looked at afresh.
    /// </summary>
    private static void CarryPageWork(ChapterFile file, IReadOnlyList<ChapterFile> parts, int pages)
    {
        if (parts.Any(p => p.SplitPageCount is not null))
        {
            file.PageCount = parts.All(p => p.PageCount is > 0) ? parts.Sum(p => p.PageCount) : pages;
            file.SplitPageCount = pages;
        }

        // A file that names an original format counts as converted all through, so a part still to convert would be missed.
        if (parts.All(p => p.OriginalImageFormat is not null))
        {
            file.ConversionSavedBytes = parts.Sum(p => p.ConversionSavedBytes);
            file.OriginalImageFormat = parts[0].OriginalImageFormat;
        }

        file.ConversionQueuedAtUtc = parts.Max(p => p.ConversionQueuedAtUtc);
        if (file.ConversionQueuedAtUtc is null && parts.All(p => p.ConversionCheckedAtUtc is not null) &&
            parts.Select(p => p.CheckedWith).Distinct().Count() == 1)
        {
            file.ConversionCheckedAtUtc = parts.Min(p => p.ConversionCheckedAtUtc);
            file.CheckedWith = parts[0].CheckedWith;
        }

        if (parts.All(p => p.UpscaleCheckedAtUtc is not null) && parts.Select(p => p.UpscaleFactor).Distinct().Count() == 1)
        {
            file.UpscaleCheckedAtUtc = parts.Min(p => p.UpscaleCheckedAtUtc);
            file.UpscaleFactor = parts[0].UpscaleFactor;
        }
    }

    /// <summary>
    /// Whether the archive at <paramref name="path"/> holds the parts' pages, for a file already under the
    /// whole's number: a page count alone would let part of the chapter, or another one, replace the parts.
    /// </summary>
    public async Task<bool> HoldsAsync(string path, IReadOnlyList<PageEvidence> parts, CancellationToken ct)
    {
        if (!ComicFile.IsCbz(path))
        {
            return false;
        }

        var dir = Path.Combine(paths.PageHashDir, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var pages = new List<string>();
            using (var archive = LegacyText.OpenZip(path))
            {
                foreach (var name in CbzReader.PageNames(archive))
                {
                    pages.Add(Path.Combine(dir, $"{pages.Count:D5}.page"));
                    archive.GetEntry(name)!.ExtractToFile(pages[^1]);
                }
            }

            return await PageHashStore.OfAsync(pages, logger, ct) is { } whole &&
                   (ChapterPageMatch.Compare(whole.Pages, [.. parts.Select(p => p.Pages)]).Verdict == PageMatchVerdict.Match ||
                    (whole.Strip is { } strip && parts.All(p => p.Strip is not null) &&
                     ChapterPageMatch.CompareStrips(strip, [.. parts.Select(p => p.Strip!)]).Verdict == PageMatchVerdict.Match));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogDebug(ex, "Could not read {File} to compare it with its parts", path);
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The path, or a numbered variant of it: a join never writes over a file, whoever it belongs to.</summary>
    private async Task<string> FreePathAsync(string root, int seriesId, string relativePath, CancellationToken ct)
    {
        var taken = (await db.ChapterFiles.Where(f => f.SeriesId == seriesId).Select(f => f.RelativePath).ToListAsync(ct))
            .Select(LibraryPaths.ComparisonKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extension = Path.GetExtension(relativePath);
        var stem = relativePath[..^extension.Length];
        var candidate = relativePath;
        for (var n = 2; taken.Contains(LibraryPaths.ComparisonKey(candidate)) || File.Exists(Path.Combine(root, candidate)); n++)
        {
            candidate = $"{stem} ({n}){extension}";
        }

        return candidate;
    }
}
