namespace Maki.Sources.Custom.Inference;

public static class EngineDetector {
    public sealed record Match(string Engine, CustomEngineOptions Options);
    public static Match? Run(CustomPage series) {

        var segments = series.Url.AbsolutePath.Split('/', RemoveEmptyEntries);
        if (segments.Length != 2) return null;
        var doc = series.Document;
        var options = new CustomEngineOptions { SeriesPath = segments[0] };
        var madara = doc.Body?.ClassList.Any(c => c.Contains("wp-manga", Ordinal)) == true
            || doc.QuerySelector("#manga-chapters-holder, li.wp-manga-chapter") is not null
            || series.Body.Contains("manga_get_chapters", Ordinal);
        if (madara)
            return new Match(CustomEngines.Madara, options with {
                ChapterList = MadaraParser.ParseChapters(doc).Count > 0 ? CustomEngineOptions.Inline : CustomEngineOptions.Ajax});
        if (doc.QuerySelector("#chapterlist li, div.eplister li") is not null
            || series.Body.Contains("wp-content/themes/mangareader", Ordinal))
            return new Match(CustomEngines.MangaThemesia, options);
        if (doc.QuerySelector("#chapters > a[href*='/chapter/']") is not null) return new Match(CustomEngines.Keyoapp, options);
        return null;
    }
}
