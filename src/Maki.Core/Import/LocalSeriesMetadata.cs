using System.Globalization;
using System.IO.Compression;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Metadata;
using Maki.Core.Paths;
using Maki.Core.Reading;

namespace Maki.Core.Import;

/// <summary>
/// A series made from what an import folder holds when no metadata provider knows it: the title
/// the importer typed, the rest from the ComicInfo.xml of its first CBZ, and a cover from an image
/// in the folder or the first page of its first comic. The series has no provider ids, so metadata
/// refreshes pass it over until someone links it to MangaBaka.
/// </summary>
public static class LocalSeriesMetadata
{
    public const int MaxTitleLength = 300;

    private const long MaxCoverBytes = 30 * 1024 * 1024;

    internal static readonly string[] CoverNames = ["cover", "folder", "poster"];

    public static SeriesMetadata From(string title, ComicInfo.ComicInfo? info) => new()
    {
        ProviderId = string.Empty,
        Title = title.Trim(),
        Description = Clean(info?.Summary),
        Year = int.TryParse(info?.Year, NumberStyles.None, CultureInfo.InvariantCulture, out var year) &&
               year is >= 1900 and <= 2200
            ? year
            : null,
        AuthorStory = Clean(info?.Writer),
        AuthorArt = Clean(info?.Penciller),
        Publisher = Clean(info?.Publisher),
        Genres = Genres(info?.Genre),
        Tags = Split(info?.Tags),
        Type = info?.Manga?.Trim().ToLowerInvariant() is "yes" or "yesandrighttoleft" ? SeriesTypes.Manga : null,
        ContentRating = ContentRatingOf(info?.AgeRating),
        Status = SeriesStatus.Unknown,
    };

    /// <summary>
    /// The bytes of a cover.jpg, folder.png or similar beside the comics, else of the first page of
    /// the first comic in name order. Null when neither can be read.
    /// </summary>
    public static byte[]? FindCover(string dir, IReadOnlyList<ComicSource> comics)
    {
        try
        {
            var named = Directory.EnumerateFiles(dir)
                .Where(f => CbzReader.IsImage(f) && !LibraryPaths.IsLink(f) &&
                            CoverNames.Contains(Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase))
                .OrderBy(f => Array.FindIndex(CoverNames,
                    n => n.Equals(Path.GetFileNameWithoutExtension(f), StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault();
            if (named is not null && new FileInfo(named).Length is > 0 and <= MaxCoverBytes)
            {
                return File.ReadAllBytes(named);
            }

            var first = comics
                .Where(c => c.Slice is null && c.Entry is null && c.Pages.Count > 0 &&
                            c.Kind is ComicSourceKind.Cbz or ComicSourceKind.Zip or ComicSourceKind.LooseImages)
                .OrderBy(c => c.Name, NaturalFileNameComparer.Instance)
                .FirstOrDefault();
            if (first is null)
            {
                return null;
            }

            if (first.Kind == ComicSourceKind.LooseImages)
            {
                var page = Path.Combine(first.Path, first.Pages[0]);
                return new FileInfo(page).Length is > 0 and <= MaxCoverBytes ? File.ReadAllBytes(page) : null;
            }

            using var zip = LegacyText.OpenZip(first.Path);
            var entry = zip.GetEntry(first.Pages[0]);
            if (entry is null || entry.Length is <= 0 or > MaxCoverBytes)
            {
                return null;
            }

            using var stream = entry.Open();
            return PooledStreams.ReadAllBytesCapped(stream, MaxCoverBytes, "local-cover", expectedLength: entry.Length);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The ComicInfo AgeRating vocabulary, read back to the four ratings. The four values
    /// <c>ComicInfoBuilder.AgeRatingFor</c> writes come back as what it wrote them for.
    /// </summary>
    private static string? ContentRatingOf(string? ageRating) => ageRating?.Trim().ToLowerInvariant() switch
    {
        "early childhood" or "everyone" or "everyone 10+" or "g" or "kids to adults" or "pg" or "teen" => "safe",
        "m" or "ma15+" or "mature 17+" => "suggestive",
        "adults only 18+" or "r18+" => "erotica",
        "x18+" => "pornographic",
        _ => null,
    };

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// The genre names, without the group Komikku writes in front of them ("Demographic: Shounen", "Tags: Romance").
    /// Its content rating is not a genre.
    /// </summary>
    private static IReadOnlyList<string> Genres(string? list) =>
        Split(list)
            .Where(g => !g.StartsWith("Content Rating:", StringComparison.OrdinalIgnoreCase))
            .Select(g => GenreGroups.FirstOrDefault(p => g.StartsWith(p, StringComparison.OrdinalIgnoreCase)) is { } group
                ? g[group.Length..].Trim()
                : g)
            .Where(g => g.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static readonly string[] GenreGroups = ["Tags:", "Demographic:"];

    private static IReadOnlyList<string> Split(string? list) =>
        string.IsNullOrWhiteSpace(list)
            ? []
            : list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
}
