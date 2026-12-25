using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The archives of several chapters each source lists for a series (<see cref="SourceRelease"/>). Chapter sync
/// keeps them in step with the listing; <see cref="ReleaseContentsReader"/> reads what is inside.
/// </summary>
public class SourceReleaseCatalogue(MakiDbContext db)
{
    /// <param name="existing">The mapping's rows, tracked. The caller saves.</param>
    public static void Reconcile(
        MakiDbContext db, SourceMapping mapping, IReadOnlyList<SourceRelease> existing, ReleaseListing listing, DateTime now)
    {
        var gone = existing.ToDictionary(r => r.Path, StringComparer.Ordinal);
        foreach (var file in listing.Files)
        {
            if (!gone.Remove(file.Path, out var release))
            {
                release = new SourceRelease { SourceMapping = mapping, Path = file.Path, FirstSeenAt = now };
                db.SourceReleases.Add(release);
            }
            else if (release.SizeBytes != file.SizeBytes || release.UploadedAt != file.UploadedAt)
            {
                release.ForgetContents();
            }

            release.Language = SourceLanguages.Canonical(file.Language);
            release.SizeBytes = file.SizeBytes;
            release.UploadedAt = file.UploadedAt;
            release.VolumeStart = file.VolumeStart;
            release.VolumeEnd = file.VolumeEnd;
            if (file.NamedChapters.Count > 0)
            {
                release.ForgetContents();
                release.Contents = ReleaseContentState.FromName;
                release.MarkersJson = SourceRelease.FormatMarkers(file.NamedChapters);
            }
            else if (release.Contents == ReleaseContentState.FromName)
            {
                release.ForgetContents();
            }
        }

        if (listing.Complete)
        {
            db.SourceReleases.RemoveRange(gone.Values);
        }
    }

    /// <summary>
    /// A series' releases, and whether each one's chapter numbers are the series' own
    /// (<see cref="ReleaseContents.Judge"/>).
    /// </summary>
    public async Task<IReadOnlyDictionary<SourceRelease, ReleaseVerdict>> ForSeriesAsync(int seriesId, CancellationToken ct = default)
    {
        var releases = await db.SourceReleases.AsNoTracking()
            .Where(r => r.SourceMapping!.SeriesId == seriesId)
            .ToListAsync(ct);
        if (releases.Count == 0)
        {
            return ReleaseContents.Judge([], []);
        }

        // A mapping cannot vouch for its own archives: its chapter links take their volume from the same file names.
        var own = releases.Select(r => r.SourceMappingId).Distinct().ToList();
        var numbers = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.Number != null)
            .Select(c => new { Number = c.Number!.Value, c.Language })
            .ToListAsync(ct);
        var filed = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.Chapter!.SeriesId == seriesId && l.Chapter.Number != null && l.Volume != null &&
                        !own.Contains(l.SourceMappingId))
            .Select(l => new { Number = l.Chapter!.Number!.Value, l.Chapter.Language, l.Volume })
            .ToListAsync(ct);
        return ReleaseContents.Judge(releases,
        [
            .. numbers.Select(c => new KnownChapter(c.Number, c.Language)),
            .. filed.Select(c => new KnownChapter(c.Number, c.Language, c.Volume))
        ]);
    }
}
