using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

/// <param name="Covers">Volume number to the address of its cover. A volume that is not in here has none.</param>
/// <param name="More">Some volumes have no file of their own to show, so <c>volume-covers/sites</c> may know them.</param>
public record VolumeCoversDto(IReadOnlyDictionary<string, string> Covers, bool More);

/// <summary>
/// The covers of a series' volumes, for the shelf. Read by anyone who can see the series: every action goes
/// through the <c>Series</c> query filter first, like <see cref="MediaCoverController.Cover"/>.
/// </summary>
[ApiController]
[Route("api/v1/series")]
public class VolumeCoverController(MakiDbContext db, VolumeCoverService volumeCovers, ReaderService reader, IRequestLocale locale) : ControllerBase
{
    /// <summary>The volumes whose own file starts with their cover. Asks nobody, so an open shelf has these at once.</summary>
    [HttpGet("{id:int}/volume-covers")]
    public async Task<IActionResult> Covers(int id, CancellationToken ct)
    {
        if (await ShelfAsync(id, ct) is not { } shelf)
        {
            return NotFound();
        }

        return Ok(new VolumeCoversDto(
            shelf.Volumes.Where(v => v.File is { Named: true })
                .ToDictionary(v => v.Number.ToString(), v => FileAddress(id, v.Number, v.File!)),
            shelf.Volumes.Any(v => v.File is not { Named: true })));
    }

    /// <summary>
    /// The other volumes. The first time it may wait for MangaBaka and MangaDex. One neither has a cover for
    /// shows the first page of its file, when that file is all of the volume.
    /// </summary>
    [HttpGet("{id:int}/volume-covers/sites")]
    public async Task<IActionResult> SiteCovers(int id, CancellationToken ct)
    {
        if (await ShelfAsync(id, ct) is not { } shelf)
        {
            return NotFound();
        }

        var open = shelf.Volumes.Where(v => v.File is not { Named: true }).ToList();
        var found = open.Count > 0 ? await FromSitesAsync(shelf, ct) : new Dictionary<string, VolumeCover>();
        var covers = new Dictionary<string, string>();
        foreach (var volume in open)
        {
            var number = volume.Number.ToString();
            if (found.TryGetValue(number, out var cover))
            {
                covers[number] = $"/api/v1/series/{id}/volume-cover/{number}?site={cover.Site}&file={Uri.EscapeDataString(cover.File)}";
            }
            else if (volume.File is { } file)
            {
                covers[number] = FileAddress(id, volume.Number, file);
            }
        }

        return Ok(new VolumeCoversDto(covers, false));
    }

    /// <param name="volume">The volume the address was given for.</param>
    /// <param name="site">Which site's list names <paramref name="file"/>.</param>
    /// <param name="file">Which of the stored covers of that volume; any other name answers 404.</param>
    /// <param name="chapter">Instead of those two: a chapter in the volume's own file.</param>
    [HttpGet("{id:int}/volume-cover/{volume}")]
    public async Task<IActionResult> Cover(
        int id, string volume, [FromQuery] string? site, [FromQuery] string? file, [FromQuery] int? chapter, CancellationToken ct)
    {
        if (chapter is { } chapterId)
        {
            if (await db.Chapters.AsNoTracking().AnyAsync(c => c.Id == chapterId && c.SeriesId == id, ct)
                && await reader.PageSliceAsync(chapterId, ct) is { } slice
                && await volumeCovers.FromFileAsync(slice, ct) is { } page)
            {
                return Picture(page, forGood: true);
            }

            // A jacket laid flat, or a file that can't be read right now.
            return await ShelfAsync(id, ct) is { } shelf
                && (await FromSitesAsync(shelf, ct)).TryGetValue(volume, out var other)
                && await volumeCovers.PictureAsync(shelf.Ids, volume, other, ct) is { } picture
                    ? Picture(picture, forGood: false)
                    : NotFound();
        }

        if (string.IsNullOrEmpty(site) || string.IsNullOrEmpty(file) || await IdsAsync(id, ct) is not { } ids
            || !int.TryParse(volume, out var number))
        {
            return NotFound();
        }

        if (await volumeCovers.PictureAsync(ids, volume, new VolumeCover(site, file), ct) is not { } path)
        {
            // The site no longer has it, or can't be reached: the first page of the volume's file, as without one.
            return (await ShelfAsync(id, ct))?.Volumes.FirstOrDefault(v => v.Number == number)?.File is { } own
                && await reader.PageSliceAsync(own.ChapterId, ct) is { } pages
                && await volumeCovers.FromFileAsync(pages, ct) is { } first
                    ? Picture(first, forGood: false)
                    : NotFound();
        }

        // Both sites give a replaced cover a new name, so an address never changes its picture.
        return Picture(path, forGood: true);
    }

    private PhysicalFileResult Picture(string path, bool forGood)
    {
        Response.Headers.CacheControl = forGood ? "private, max-age=31536000, immutable" : "private, max-age=86400";
        var info = new FileInfo(path);
        return PhysicalFile(path, "image/jpeg", lastModified: null,
            entityTag: new EntityTagHeaderValue($"\"v-{info.Length:x}-{Path.GetFileNameWithoutExtension(path)}\""));
    }

    /// <param name="Named">Its name says it is this volume, so its first page is the cover.</param>
    /// <param name="Version">Another one with every other file.</param>
    private sealed record VolumeFile(int ChapterId, string Version, bool Named);

    private sealed record ShelfVolume(int Number, VolumeFile? File);

    /// <param name="FileLanguage">What the volume files on this shelf are in, null without any.</param>
    private sealed record Shelf(VolumeCoverIds Ids, List<ShelfVolume> Volumes, string? FileLanguage);

    private Task<IReadOnlyDictionary<string, VolumeCover>> FromSitesAsync(Shelf shelf, CancellationToken ct) =>
        volumeCovers.ForShelfAsync(
            shelf.Ids, shelf.Volumes.Select(v => v.Number.ToString()).ToHashSet(), shelf.FileLanguage ?? locale.Locale, ct);

    private static string FileAddress(int id, int volume, VolumeFile file) =>
        $"/api/v1/series/{id}/volume-cover/{volume}?chapter={file.ChapterId}&v={file.Version}";

    private async Task<VolumeCoverIds?> IdsAsync(int id, CancellationToken ct) =>
        await db.Series.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => (VolumeCoverIds?)new VolumeCoverIds(s.MangaBakaId, s.MangaDexUuid))
            .FirstOrDefaultAsync(ct);

    private async Task<Shelf?> ShelfAsync(int id, CancellationToken ct)
    {
        if (await IdsAsync(id, ct) is not { } ids)
        {
            return null;
        }

        // The shelf's own rule (volumeOf in chapterTable.ts): the chapter's volume, else the first one its volume file names.
        var chapters = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == id && (c.Volume != null || c.ChapterFileId != null))
            .Select(c => new { c.Id, c.Volume, c.Number, c.Language, c.ChapterFileId })
            .ToListAsync(ct);
        var files = (await db.ChapterFiles.AsNoTracking()
                .Where(f => f.SeriesId == id)
                .Select(f => new { f.Id, f.RelativePath, f.Size, Since = f.ReplacedAtUtc ?? f.DateAdded })
                .ToListAsync(ct))
            .ToDictionary(f => f.Id, f => (Version: $"{f.Size:x}-{f.Since.Ticks:x}", Volume: FirstVolume(ChapterController.VolumeFileLabel(f.RelativePath))));
        var rows = chapters
            .Select(c => (Chapter: c, Volume: c.Volume ?? (c.ChapterFileId is { } file ? files.GetValueOrDefault(file).Volume : null)))
            .Where(c => c.Volume is not null)
            .ToList();
        var volumesOfFile = rows.Where(r => r.Chapter.ChapterFileId is not null)
            .ToLookup(r => r.Chapter.ChapterFileId!.Value, r => r.Volume!.Value);
        var languages = new List<string>();
        var volumes = rows.GroupBy(r => r.Volume!.Value).Select(volume =>
        {
            var inFiles = volume.Where(r => r.Chapter.ChapterFileId is not null)
                .GroupBy(r => r.Chapter.ChapterFileId!.Value)
                .OrderByDescending(f => f.Count()).ThenBy(f => f.Key)
                .Select(f => (Id: f.Key, Chapters: f.OrderBy(r => r.Chapter.Number).Select(r => r.Chapter).ToList()))
                .ToList();
            var named = inFiles.FirstOrDefault(f => files.GetValueOrDefault(f.Id).Volume == volume.Key);
            if (named.Chapters is { } own)
            {
                languages.Add(own[0].Language);
                return new ShelfVolume(volume.Key, new VolumeFile(own[0].Id, files[named.Id].Version, Named: true));
            }

            // One file that holds all of the volume and nothing else. Its first page is a guess, so it comes last.
            var whole = inFiles is [var only] && only.Chapters.Count > 1 && only.Chapters.Count == volume.Count()
                && volumesOfFile[only.Id].All(v => v == volume.Key);
            return new ShelfVolume(volume.Key, whole
                ? new VolumeFile(inFiles[0].Chapters[0].Id, files.GetValueOrDefault(inFiles[0].Id).Version, Named: false)
                : null);
        }).ToList();
        return new Shelf(ids, volumes, languages.GroupBy(l => l).OrderByDescending(l => l.Count()).FirstOrDefault()?.Key);
    }

    private static int? FirstVolume(string? label) => int.TryParse(label?.Split('-')[0], out var volume) ? volume : null;
}
