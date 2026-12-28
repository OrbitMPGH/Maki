using System.Globalization;
using System.IO.Compression;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Sources;

namespace Maki.Core.ComicInfo;

/// <summary>
/// Rewrites the ComicInfo.xml inside CBZ files Maki adopts (library imports,
/// completed torrents, rescans) so Kavita groups them with Maki's own downloads:
/// series-level fields are standardized to Maki's metadata (English title, summary,
/// authors, genres), file-level fields (chapter/volume number, title, dates) are kept
/// or filled from the linked chapter / parsed file name. Fields Maki has no opinion
/// on (imprint, characters, ...) are preserved as-is. A Pages block the file already has is kept as
/// written: whoever wrote it may have listed only some pages, or bookmarks Maki has no way to rebuild.
/// </summary>
public static class ComicInfoUpdater
{
    private const long MaxComicInfoBytes = 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif", ".bmp", ".jxl"
    };

    /// <summary>
    /// Standardizes the ComicInfo.xml of <paramref name="cbzPath"/> in place (atomic rewrite).
    /// Returns true when the file was rewritten, false when it was already up to date.
    /// </summary>
    /// <param name="provenance">
    /// Source, URL and tier for Notes. Notes from a source replace whatever the file said; without a
    /// source they are only written into a file that has none, since an imported file's own notes
    /// are its uploader's.
    /// </param>
    /// <param name="chapterTitleFormat">Optional display title format; blank/null uses Automatic.</param>
    /// <param name="replaceChapterTitle">
    /// When true, overwrites an existing embedded <c>&lt;Title&gt;</c> on single-chapter files with
    /// the resolved title; when false, only fills blank titles or replaces confirmed release-group
    /// junk tags.
    /// </param>
    /// <param name="releaseName">Original release name for corroborating junk tags.</param>
    public static bool UpdateFile(
        string cbzPath, Series series, ParsedReleaseFile parsed, Chapter? chapter, string? group = null,
        IEnumerable<string>? userTags = null, ComicInfoProvenance? provenance = null,
        string? chapterTitleFormat = null, bool replaceChapterTitle = false, string? releaseName = null)
    {
        // A PDF read in place is left exactly as it was found; there is no ComicInfo.xml to write.
        if (Reading.ComicFile.IsPdf(cbzPath)) return false;

        string newXml;
        using (var source = LegacyText.OpenZip(cbzPath))
        {
            var existingEntry = FindComicInfoEntry(source);
            ComicInfo? info = null;
            string? existingXml = null;
            if (existingEntry != null)
            {
                using var entryStream = existingEntry.Open();
                var bytes = PooledStreams.ReadAllBytesCapped(
                    entryStream, MaxComicInfoBytes, "comicinfo", existingEntry.Length);
                if (bytes != null)
                {
                    existingXml = LegacyText.Decode(bytes);
                    info = ComicInfoBuilder.Deserialize(new StringReader(existingXml));
                }
            }

            info ??= new ComicInfo();
            var pageNames = Reading.CbzReader.PageNames(source);
            var pageCount = pageNames.Count;
            Standardize(info, series, parsed, chapter, pageCount, group, userTags, provenance,
                chapterTitleFormat, replaceChapterTitle, releaseName, cbzPath);
            if (info.Pages is not { Count: > 0 })
            {
                info.Pages = ComicInfoPages.Build(pageCount, ComicInfoPages.WideFromArchive(source, pageNames));
            }

            newXml = ComicInfoBuilder.Serialize(info);
            if (existingXml != null && XmlEquals(existingXml, newXml))
            {
                return false;
            }
        }

        RewriteArchive(cbzPath, newXml);
        return true;
    }

    /// <summary>The ComicInfo.xml of an archive, or null when it has none or one that cannot be read.</summary>
    public static ComicInfo? Read(string cbzPath)
    {
        using var source = LegacyText.OpenZip(cbzPath);
        if (FindComicInfoEntry(source) is not { } entry)
        {
            return null;
        }

        using var stream = entry.Open();
        return PooledStreams.ReadAllBytesCapped(stream, MaxComicInfoBytes, "comicinfo", entry.Length) is { } bytes
            ? ComicInfoBuilder.Deserialize(new StringReader(LegacyText.Decode(bytes)))
            : null;
    }

    private static void Standardize(
        ComicInfo info, Series series, ParsedReleaseFile parsed, Chapter? chapter, int pageCount, string? group,
        IEnumerable<string>? userTags, ComicInfoProvenance? provenance,
        string? chapterTitleFormat, bool replaceChapterTitle, string? releaseName, string cbzPath)
    {
        // Series-level fields: always Maki's view, so imports and downloads agree.
        info.Series = series.Title;
        // Series-level like the line above, but fill-don't-overwrite: an imported file may already
        // carry a localized name Maki has no equivalent for, and clearing it would lose it.
        info.LocalizedSeries =
            ComicInfoBuilder.LocalizedSeriesFor(series, chapter?.Language ?? SourceLanguages.Default)
            ?? info.LocalizedSeries;
        info.Summary = series.Overview ?? info.Summary;
        info.Writer = ComicInfoBuilder.JoinList(series.AuthorStory) ?? info.Writer;
        info.Penciller = ComicInfoBuilder.JoinList(series.AuthorArt) ?? info.Penciller;
        info.Publisher = ComicInfoBuilder.JoinList(series.Publisher) ?? info.Publisher;
        info.Genre = ComicInfoBuilder.JoinList(series.Genres) ?? info.Genre;
        info.Tags = ComicInfoBuilder.JoinList(series.Tags) ?? info.Tags;
        info.SeriesGroup = ComicInfoBuilder.SeriesGroupFor(userTags) ?? info.SeriesGroup;
        info.Web = SeriesWebLinks.Joined(series) ?? info.Web;
        info.AgeRating = ComicInfoBuilder.AgeRatingFor(series.ContentRating) ?? info.AgeRating;
        info.Manga = ComicInfoBuilder.MangaFor(series.Type)
            ?? (string.IsNullOrWhiteSpace(info.Manga) ? ComicInfoBuilder.DefaultManga : info.Manga);

        // File-level fields: prefer the linked chapter, then the parsed file name,
        // then whatever the file already declared.
        var number = chapter?.Number ?? parsed.Number;
        if (chapter is { IsOneShot: true, Number: null } && !string.IsNullOrWhiteSpace(provenance?.Source))
        {
            // A download of Maki's own never has a number here, so one in the file or its name is from before
            // the chapter turned out to be an extra.
            number = null;
            info.Number = null;
        }
        else if (number is decimal n)
        {
            info.Number = n.ToString("0.###", CultureInfo.InvariantCulture);
        }

        var volume = chapter?.Volume ?? parsed.Volume;
        if (volume is int v)
        {
            info.VolumeSerialized = v.ToString(CultureInfo.InvariantCulture);
        }

        info.CountSerialized = ComicInfoBuilder.CountFor(series, info.Number, info.VolumeSerialized);

        if (chapter is not null)
        {
            var editedMatch = string.Equals(info.Title?.Trim(), chapter.Title?.Trim(), StringComparison.Ordinal)
                ? chapter.EditedAt
                : null;
            var existingIsJunk = ChapterTitles.IsJunk(
                chapter.Number, chapter.IsOneShot, info.Title, editedAt: editedMatch, group, releaseName, cbzPath);
            if (replaceChapterTitle || string.IsNullOrWhiteSpace(info.Title) || existingIsJunk)
            {
                info.Title = ChapterDisplayTitle.ForComicInfo(
                    chapterTitleFormat, series, chapter, group, releaseName, cbzPath,
                    fallbackNumber: parsed.Number, fallbackVolume: parsed.Volume);
            }
        }
        else
        {
            var existingIsJunk = ChapterTitles.IsCorroboratedBracketTag(info.Title, group, releaseName, cbzPath);
            if (string.IsNullOrWhiteSpace(info.Title) || existingIsJunk)
            {
                info.Title = number is decimal num
                    ? $"Chapter {num.ToString("0.###", CultureInfo.InvariantCulture)}"
                    : parsed.Volume is int vol
                        ? $"Volume {vol}"
                        : null;
            }
        }

        if (chapter?.ReleaseDate is DateTime released)
        {
            info.Year = released.Year.ToString(CultureInfo.InvariantCulture);
            info.Month = released.Month.ToString(CultureInfo.InvariantCulture);
            info.Day = released.Day.ToString(CultureInfo.InvariantCulture);
        }

        info.ScanInformation = ComicInfoBuilder.ScanInformationFor(group) ?? info.ScanInformation;
        info.Translator = ComicInfoBuilder.ScanInformationFor(group) ?? info.Translator;
        if (ComicInfoPages.NotesFor(provenance) is { } notes &&
            (!string.IsNullOrWhiteSpace(provenance?.Source) || string.IsNullOrWhiteSpace(info.Notes)))
        {
            info.Notes = notes;
        }

        info.LanguageISO = chapter?.Language ?? info.LanguageISO;
        info.PageCount = pageCount > 0 ? pageCount.ToString(CultureInfo.InvariantCulture) : info.PageCount;
    }

    private static ZipArchiveEntry? FindComicInfoEntry(ZipArchive archive)
        => archive.Entries
            .Where(e => string.Equals(e.Name, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Length) // prefer the root entry over nested copies
            .FirstOrDefault();

    /// <summary>
    /// Copies every non-ComicInfo entry into a new archive with the new ComicInfo.xml at
    /// the root, then swaps it into place — a crash never leaves a torn file behind.
    /// </summary>
    private static void RewriteArchive(string cbzPath, string comicInfoXml)
    {
        var partialPath = FileNameSanitizer.PartialPath(cbzPath);
        try
        {
            // One a killed run left: creating the archive refuses a name that is taken.
            File.Delete(partialPath);
            using (var source = LegacyText.OpenZip(cbzPath))
            using (var target = ZipFile.Open(partialPath, ZipArchiveMode.Create))
            {
                var comicInfo = target.CreateEntry("ComicInfo.xml", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(comicInfo.Open()))
                {
                    writer.Write(comicInfoXml);
                }

                foreach (var entry in source.Entries)
                {
                    if (entry.Name.Length == 0 || // directory entries
                        string.Equals(entry.Name, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (entry.Length > CbzReader.MaxEntryBytes)
                    {
                        throw new InvalidDataException(
                            $"Zip entry '{entry.FullName}' exceeds the {CbzReader.MaxEntryBytes} byte limit.");
                    }

                    var compression = ImageExtensions.Contains(Path.GetExtension(entry.Name))
                        ? CompressionLevel.NoCompression // already-compressed formats
                        : CompressionLevel.Optimal;
                    var copied = target.CreateEntry(entry.FullName, compression);
                    copied.LastWriteTime = entry.LastWriteTime;
                    using var input = entry.Open();
                    using var output = copied.Open();
                    if (!CbzReader.CopyBounded(input, output, CbzReader.MaxEntryBytes))
                    {
                        throw new InvalidDataException(
                            $"Zip entry '{entry.FullName}' exceeds the {CbzReader.MaxEntryBytes} byte limit.");
                    }
                }
            }

            MoveOver(partialPath, cbzPath);
        }
        catch
        {
            if (File.Exists(partialPath))
            {
                File.Delete(partialPath);
            }

            throw;
        }
    }

    /// <summary>
    /// Windows refuses to replace a file somebody has open. A reader is done with a page in a moment, so a few
    /// tries are worth it before the archive keeps its old ComicInfo.xml.
    /// </summary>
    private static void MoveOver(string partialPath, string cbzPath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(partialPath, cbzPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 6 && OperatingSystem.IsWindows() &&
                                       (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static bool XmlEquals(string a, string b)
        => string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    private static string Normalize(string xml)
        => xml.Replace("\r\n", "\n").TrimStart('﻿').Trim();
}
