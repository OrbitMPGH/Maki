using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Sources;

namespace Maki.Core.ComicInfo;

public static class ComicInfoUpdater
{
    private const long MaxComicInfoBytes = 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif", ".bmp", ".jxl"
    };

    public static bool UpdateFile(
        string cbzPath, Series series, ParsedReleaseFile parsed, Chapter? chapter, string? group = null,
        IEnumerable<string>? userTags = null, ComicInfoProvenance? provenance = null,
        string? chapterTitleFormat = null, bool replaceChapterTitle = false, string? releaseName = null)
    {
        if (ComicFile.IsPdf(cbzPath))
            return false;

        string newXml;
        using (var source = ZipFile.OpenRead(cbzPath))
        {
            ComicInfo? info = null;
            string? existingXml = null;
            if (FindComicInfoEntry(source) is { } existingEntry)
            {
                using var entryStream = existingEntry.Open();
                if (PooledStreams.ReadAllBytesCapped(entryStream, MaxComicInfoBytes, "comicinfo", existingEntry.Length) is { } bytes)
                {
                    using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
                    existingXml = reader.ReadToEnd();
                    info = ComicInfoBuilder.Deserialize(new StringReader(existingXml));
                }
            }

            info ??= new();
            var pageNames = CbzReader.PageNames(source);
            Standardize(info, series, parsed, chapter, pageNames.Count, group, userTags, provenance,
                chapterTitleFormat, replaceChapterTitle, releaseName, cbzPath);
            if (info.Pages is not { Count: > 0 })
                info.Pages = ComicInfoPages.Build(pageNames.Count, ComicInfoPages.WideFromArchive(source, pageNames));

            newXml = ComicInfoBuilder.Serialize(info);
            if (existingXml is not null && XmlEquals(existingXml, newXml))
                return false;
        }

        RewriteArchive(cbzPath, newXml);
        return true;
    }

    private static void Standardize(
        ComicInfo info, Series series, ParsedReleaseFile parsed, Chapter? chapter, int pageCount, string? group,
        IEnumerable<string>? userTags, ComicInfoProvenance? provenance,
        string? chapterTitleFormat, bool replaceChapterTitle, string? releaseName, string cbzPath)
    {
        info.Series = series.Title;
        info.LocalizedSeries = ComicInfoBuilder.LocalizedSeriesFor(series, chapter?.Language ?? SourceLanguages.Default) ?? info.LocalizedSeries;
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

        var number = chapter?.Number ?? parsed.Number;
        if (number is decimal n) info.Number = n.ToString("0.###", CultureInfo.InvariantCulture);

        var volume = chapter?.Volume ?? parsed.Volume;
        if (volume is int v) info.VolumeSerialized = v.ToString(CultureInfo.InvariantCulture);

        info.CountSerialized = ComicInfoBuilder.CountFor(series, info.Number, info.VolumeSerialized);

        if (chapter is not null)
        {
            var editedMatch = string.Equals(info.Title?.Trim(), chapter.Title?.Trim(), StringComparison.Ordinal) ? chapter.EditedAt : null;
            var existingIsJunk = ChapterTitles.IsJunk(
                chapter.Number, chapter.IsOneShot, info.Title, editedAt: editedMatch, group, releaseName, cbzPath);
            if (replaceChapterTitle || string.IsNullOrWhiteSpace(info.Title) || existingIsJunk)
                info.Title = ChapterDisplayTitle.ForComicInfo(
                    chapterTitleFormat, series, chapter, group, releaseName, cbzPath,
                    fallbackNumber: parsed.Number, fallbackVolume: parsed.Volume);
        }
        else if (string.IsNullOrWhiteSpace(info.Title)
            || ChapterTitles.IsCorroboratedBracketTag(info.Title, group, releaseName, cbzPath))
        {
            info.Title = number is decimal num
                ? $"Chapter {num.ToString("0.###", CultureInfo.InvariantCulture)}"
                : parsed.Volume is int vol ? $"Volume {vol}" : null;
        }

        if (chapter?.ReleaseDate is DateTime released)
        {
            info.Year = released.Year.ToString(CultureInfo.InvariantCulture);
            info.Month = released.Month.ToString(CultureInfo.InvariantCulture);
            info.Day = released.Day.ToString(CultureInfo.InvariantCulture);
        }

        var scanInfo = ComicInfoBuilder.ScanInformationFor(group);
        info.ScanInformation = scanInfo ?? info.ScanInformation;
        info.Translator = scanInfo ?? info.Translator;
        if (ComicInfoPages.NotesFor(provenance) is { } notes
            && (!string.IsNullOrWhiteSpace(provenance?.Source) || string.IsNullOrWhiteSpace(info.Notes)))
            info.Notes = notes;

        info.LanguageISO = chapter?.Language ?? info.LanguageISO;
        info.PageCount = pageCount > 0 ? pageCount.ToString(CultureInfo.InvariantCulture) : info.PageCount;
    }

    private static ZipArchiveEntry? FindComicInfoEntry(ZipArchive archive) =>
        archive.Entries
            .Where(e => string.Equals(e.Name, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Length) // prefer root entry over nested copies
            .FirstOrDefault();

    private static void RewriteArchive(string cbzPath, string comicInfoXml)
    {
        var partialPath = cbzPath + ".partial";
        try
        {
            using (var source = ZipFile.OpenRead(cbzPath))
            using (var target = ZipFile.Open(partialPath, ZipArchiveMode.Create))
            {
                var comicInfo = target.CreateEntry("ComicInfo.xml", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(comicInfo.Open()))
                    writer.Write(comicInfoXml);

                foreach (var entry in source.Entries)
                {
                    if (entry.Name.Length == 0 || string.Equals(entry.Name, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (entry.Length > CbzReader.MaxEntryBytes)
                        throw new InvalidDataException($"Zip entry '{entry.FullName}' exceeds the {CbzReader.MaxEntryBytes} byte limit.");

                    var compression = ImageExtensions.Contains(Path.GetExtension(entry.Name))
                        ? CompressionLevel.NoCompression
                        : CompressionLevel.Optimal;
                    var copied = target.CreateEntry(entry.FullName, compression);
                    copied.LastWriteTime = entry.LastWriteTime;
                    using var input = entry.Open();
                    using var output = copied.Open();
                    if (!CbzReader.CopyBounded(input, output, CbzReader.MaxEntryBytes))
                        throw new InvalidDataException($"Zip entry '{entry.FullName}' exceeds the {CbzReader.MaxEntryBytes} byte limit.");
                }
            }

            File.Move(partialPath, cbzPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(partialPath)) File.Delete(partialPath);
            throw;
        }
    }

    private static bool XmlEquals(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    private static string Normalize(string xml) => xml.Replace("\r\n", "\n").TrimStart('\uFEFF').Trim();
}
