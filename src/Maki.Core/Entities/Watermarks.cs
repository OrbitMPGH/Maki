namespace Maki.Core.Entities;

/// <summary>
/// Where site watermarks sit in one chapter file, so a page is cleaned as it is served without being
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
    /// One entry per mark, <c>page:x:y:width:height</c> separated by <c>;</c>: the page's index in the
    /// archive, and the mark's box in the page's own pixels. Empty when none.
    /// </summary>
    public string Hits { get; set; } = string.Empty;

    public DateTime ScannedAtUtc { get; set; }
}
