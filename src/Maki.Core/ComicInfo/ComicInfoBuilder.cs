using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using Maki.Core.Naming;
using Maki.Core.Sources;
using Maki.Core.Xml;

namespace Maki.Core.ComicInfo;

public static class ComicInfoBuilder
{
    internal const string DefaultManga = "YesAndRightToLeft";
    private const long MaxComicInfoCharacters = 1024 * 1024;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        MaxCharactersInDocument = MaxComicInfoCharacters
    };

    private static readonly PropertyInfo[] TextProperties =
        [.. typeof(ComicInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) && p.CanRead && p.CanWrite)];

    // XmlAnyElement matches case-sensitively, so "<summary>" lands in Unmodelled; promote it into the modelled property if blank.
    private static readonly Dictionary<string, PropertyInfo> TextByElement = TextProperties.ToDictionary(
        p => p.GetCustomAttribute<XmlElementAttribute>()?.ElementName ?? p.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ModelledElements = new(
        typeof(ComicInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<XmlAnyElementAttribute>() is null && p.GetCustomAttribute<XmlAnyAttributeAttribute>() is null)
            .Select(p => p.GetCustomAttribute<XmlElementAttribute>()?.ElementName ?? p.Name),
        StringComparer.OrdinalIgnoreCase);

    internal static readonly string[] SchemaOrder =
    [
        "Title", "Series", "LocalizedSeries", "Number", "Count", "Volume", "AlternateSeries", "AlternateNumber",
        "AlternateCount", "Summary", "Notes", "Year", "Month", "Day", "Writer", "Penciller", "Inker",
        "Colorist", "Letterer", "CoverArtist", "Editor", "Translator", "Publisher", "Imprint", "Genre", "Tags",
        "Web", "PageCount", "LanguageISO", "Format", "BlackAndWhite", "Manga", "Characters", "Teams",
        "Locations", "ScanInformation", "StoryArc", "StoryArcNumber", "SeriesGroup", "AgeRating", "Pages",
        "CommunityRating", "MainCharacterOrTeam", "Review", "GTIN",
    ];

    private static readonly Dictionary<string, int> SchemaIndex =
        SchemaOrder.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i, StringComparer.Ordinal);

    public static ComicInfo Build(
        Series series, Chapter chapter, int pageCount, string? group = null, IEnumerable<string>? userTags = null,
        ComicInfoProvenance? provenance = null, IReadOnlyList<bool>? widePages = null,
        string? chapterTitleFormat = null)
    {
        var number = chapter.Number?.ToString("0.###", CultureInfo.InvariantCulture);
        var volume = chapter.Volume?.ToString(CultureInfo.InvariantCulture);
        var scanInfo = ScanInformationFor(group);
        return new()
        {
            Series = series.Title,
            LocalizedSeries = LocalizedSeriesFor(series, chapter.Language),
            Title = ChapterDisplayTitle.ForComicInfo(chapterTitleFormat, series, chapter, group),
            Number = number,
            VolumeSerialized = volume,
            CountSerialized = CountFor(series, number, volume),
            Summary = series.Overview,
            Notes = ComicInfoPages.NotesFor(provenance),
            Year = chapter.ReleaseDate?.Year.ToString(CultureInfo.InvariantCulture),
            Month = chapter.ReleaseDate?.Month.ToString(CultureInfo.InvariantCulture),
            Day = chapter.ReleaseDate?.Day.ToString(CultureInfo.InvariantCulture),
            Writer = JoinList(series.AuthorStory),
            Penciller = JoinList(series.AuthorArt),
            Translator = scanInfo,
            Publisher = JoinList(series.Publisher),
            Genre = JoinList(series.Genres),
            Tags = JoinList(series.Tags),
            SeriesGroup = SeriesGroupFor(userTags),
            Web = SeriesWebLinks.Joined(series),
            LanguageISO = chapter.Language,
            Manga = MangaFor(series.Type) ?? DefaultManga,
            AgeRating = AgeRatingFor(series.ContentRating),
            ScanInformation = scanInfo,
            PageCount = pageCount.ToString(CultureInfo.InvariantCulture),
            Pages = ComicInfoPages.Build(pageCount, widePages)
        };
    }

    internal static string? CountFor(Series series, string? number, string? volume)
    {
        if (series.Status != SeriesStatus.Completed)
            return null;
        // Kavita compares Count against highest volume when files carry no chapter number.
        var volumeOnly = string.IsNullOrWhiteSpace(number) && !string.IsNullOrWhiteSpace(volume);
        return (volumeOnly ? series.TotalVolumes : series.TotalChapters)?.ToString(CultureInfo.InvariantCulture);
    }

    internal static string? JoinList(IEnumerable<string?> items)
    {
        var names = items
            .Select(item => string.Join(' ', (item ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(name => name.Length > 0)
            .ToList();
        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    internal static string? JoinList(string? joined) => joined is null ? null : JoinList(joined.Split(','));

    internal static string? MangaFor(string? seriesType) => seriesType switch
    {
        SeriesTypes.Manga => DefaultManga,
        SeriesTypes.Manhwa or SeriesTypes.Manhua => "Yes",
        SeriesTypes.Oel or SeriesTypes.Other => "No",
        _ => null
    };

    internal static string? AgeRatingFor(string? contentRating) => contentRating?.Trim().ToLowerInvariant() switch
    {
        "safe" => "Teen",
        "suggestive" => "Mature 17+",
        "erotica" => "Adults Only 18+",
        "pornographic" => "X18+",
        _ => null
    };

    internal static string? SeriesGroupFor(IEnumerable<string>? userTags) =>
        userTags is null ? null : JoinList(userTags.Select(t => t.Trim()).Order(StringComparer.OrdinalIgnoreCase));

    internal static string? ScanInformationFor(string? group) =>
        string.IsNullOrWhiteSpace(group) ? null : group.Trim();

    internal static string? LocalizedSeriesFor(Series series, string language) =>
        language.Equals(SourceLanguages.Default, StringComparison.OrdinalIgnoreCase)
            ? series.OriginalTitle
            : LocalizedTitle.Pick(series.AltTitles, [language]) ?? series.OriginalTitle;

    public static ComicInfo? Deserialize(Stream stream) => Deserialize(XmlReader.Create(stream, ReaderSettings));

    public static ComicInfo? Deserialize(TextReader text) => Deserialize(XmlReader.Create(text, ReaderSettings));

    private static ComicInfo? Deserialize(XmlReader xml)
    {
        try
        {
            using (xml) return new XmlSerializer(typeof(ComicInfo)).Deserialize(xml) as ComicInfo;
        }
        catch (Exception) { return null; }
    }

    public static string Serialize(ComicInfo info)
    {
        foreach (var element in info.Unmodelled ?? [])
        {
            if (TextByElement.TryGetValue(element.LocalName, out var prop)
                && string.IsNullOrWhiteSpace((string?)prop.GetValue(info))
                && !string.IsNullOrWhiteSpace(element.InnerText))
                prop.SetValue(info, element.InnerText.Trim());
        }

        info.Unmodelled = info.Unmodelled?.Where(e => !ModelledElements.Contains(e.LocalName)).ToArray();
        foreach (var prop in TextProperties)
            prop.SetValue(info, XmlChars.Strip((string?)prop.GetValue(info)));

        var serializer = new XmlSerializer(typeof(ComicInfo));
        var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
            InSchemaOrder(serializer, info).Save(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static XDocument InSchemaOrder(XmlSerializer serializer, ComicInfo info)
    {
        var document = new XDocument();
        using (var writer = document.CreateWriter())
            serializer.Serialize(writer, info);

        var root = document.Root!;
        var ordered = root.Elements()
            .Select((element, i) => (element, i))
            .OrderBy(x => SchemaIndex.GetValueOrDefault(x.element.Name.LocalName, int.MaxValue))
            .ThenBy(x => x.i)
            .Select(x => x.element)
            .ToList();
        foreach (var element in ordered)
            element.Remove();
        root.Add(ordered);
        return document;
    }
}
