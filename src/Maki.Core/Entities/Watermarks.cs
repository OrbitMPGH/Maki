namespace Maki.Core.Entities;

/// <summary>
/// A translucent stamp an aggregator put on a series' pages, learned from the pages themselves
/// (<c>WatermarkLearner</c>). <see cref="Template"/> is a serialised <c>WatermarkTemplate</c>; it only
/// applies to pages <see cref="PageWidth"/> wide.
/// </summary>
public class WatermarkStamp
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int PageWidth { get; set; }
    public byte[] Template { get; set; } = [];

    /// <summary>Pages the stamp was seen alone on a flat background on when it was learned.</summary>
    public int Pages { get; set; }

    public DateTime LearnedAtUtc { get; set; }

    /// <summary><c>WatermarkScanWorker.Version</c> it was learned under.</summary>
    public int Version { get; set; }
}

/// <summary>
/// Where a series' stamps sit in one chapter file, so a page is cleaned as it is served without being
/// searched again. A row whose <see cref="FileSize"/> or <see cref="Version"/> is not current is
/// ignored, never served.
/// </summary>
public class WatermarkScan
{
    public int ChapterFileId { get; set; }
    public int SeriesId { get; set; }
    public long FileSize { get; set; }

    /// <summary><c>WatermarkScanWorker.Version</c> it was found under.</summary>
    public int Version { get; set; }

    /// <summary>
    /// One entry per stamp found, <c>page:stamp:x:y</c> separated by <c>;</c>: the page's index in the
    /// archive, the <see cref="WatermarkStamp"/> id, and the top-left corner of the stamp's box. Empty when none.
    /// </summary>
    public string Hits { get; set; } = string.Empty;

    public DateTime ScannedAtUtc { get; set; }
}

/// <summary>When stamps were last looked for in a series, so a series without any is not searched on every pass.</summary>
public class WatermarkLearning
{
    public int SeriesId { get; set; }
    public DateTime TriedAtUtc { get; set; }

    /// <summary>Chapter files the series had then; a few more and it is tried again.</summary>
    public int Files { get; set; }

    public int Version { get; set; }
}
