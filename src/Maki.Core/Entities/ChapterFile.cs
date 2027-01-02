using System.Linq.Expressions;
using Maki.Core.Quality;

namespace Maki.Core.Entities;

public class ChapterFile
{
    /// <summary><see cref="SourceName"/> of a file a relink adopted from disk.</summary>
    public const string RelinkSourceName = "relink";

    /// <summary>
    /// Files that brought something new to the library, for the recently added lists. A relink
    /// adopts a file that was already on disk, and a re-download or health repair restamps
    /// <see cref="DateAdded"/> with <see cref="ReplacedAtUtc"/> set to the same moment.
    /// </summary>
    public static readonly Expression<Func<ChapterFile, bool>> IsNewContent =
        f => f.SourceName != RelinkSourceName && (f.ReplacedAtUtc == null || f.ReplacedAtUtc != f.DateAdded);

    public int Id { get; set; }
    public int SeriesId { get; set; }

    /// <summary>Path relative to the series' root folder.</summary>
    public string RelativePath { get; set; } = string.Empty;

    public long Size { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public DateTime DateAdded { get; set; }

    /// <summary>Torrent release hash for phase-2 dedupe.</summary>
    public string? ReleaseHash { get; set; }

    /// <summary>
    /// The original torrent release name, kept so the UI can still show what release a
    /// file came from after the naming format renames it. Null for scraped and manually
    /// imported files.
    /// </summary>
    public string? ReleaseName { get; set; }

    public QualityTier Tier { get; set; } = QualityTier.Unknown;

    /// <summary>Scanlation group or release group that produced this file, when known.</summary>
    public string? Group { get; set; }

    /// <summary>
    /// The file name is one Maki built (a download or a rename), so it says nothing about the
    /// release and its tags must not be read as a group.
    /// </summary>
    public bool NamedByMaki { get; set; }

    public int? PageCount { get; set; }

    /// <summary>
    /// Pages in the archive after page conversion split tall strips, when it did. <see cref="PageCount"/>
    /// stays the count the copy was acquired with, which upgrade scoring compares against; whatever
    /// counts the pages a reader sees (Komga, mark read) takes this one first.
    /// </summary>
    public int? SplitPageCount { get; set; }

    /// <summary>
    /// Where each chapter starts, marked by hand (<see cref="Reading.ChapterMarks"/>). Null leaves it to
    /// the page names. Belongs to these pages, not to the row: whatever puts other pages here clears it,
    /// while a conversion carries it over.
    /// </summary>
    public string? ChapterMarks { get; set; }
    public int? MedianWidth { get; set; }
    public int? MedianHeight { get; set; }
    public string? ImageFormat { get; set; }

    /// <summary>
    /// How much the pages were enlarged before they reached Maki, from <c>UpscaleDetector</c>: 1 when
    /// the check read the copy as native, 2 when it read it as upscaled. Null means no verdict: never
    /// checked, or checked without one (narrow, unreadable, or converted by Maki). Quality scoring takes
    /// resolution points from <see cref="MedianWidth"/> divided by this, so an upscaled copy is
    /// scored at the width it was made from.
    /// </summary>
    public double? UpscaleFactor { get; set; }

    /// <summary>When the upscale check last ran on these bytes, verdict or not. Null means it still has to.</summary>
    public DateTime? UpscaleCheckedAtUtc { get; set; }

    /// <summary>When this file was last measured. Null means never measured.</summary>
    public DateTime? MeasuredAtUtc { get; set; }

    /// <summary>The source's own chapter id this file was downloaded from. Null for imports and torrents.</summary>
    public string? SourceChapterId { get; set; }

    /// <summary>"Protect from upgrades". A trusted file is never replaced by the upgrader.</summary>
    public bool Trusted { get; set; }

    /// <summary>
    /// Last successful upgrade, which keeps <see cref="DateAdded"/>. A re-download or health repair
    /// that restamps <see cref="DateAdded"/> sets this to the same value (see <see cref="IsNewContent"/>).
    /// </summary>
    public DateTime? ReplacedAtUtc { get; set; }

    /// <summary>
    /// When page conversion last looked at these bytes, whether it converted them or left them as
    /// they were. Null means never, or new bytes arrived since (<see cref="ResetConversion"/>).
    /// </summary>
    public DateTime? ConversionCheckedAtUtc { get; set; }

    /// <summary>How much smaller conversion made the file. 0 when it was left as it was.</summary>
    public long ConversionSavedBytes { get; set; }

    /// <summary>The page format before conversion. Null when the file was not converted.</summary>
    public string? OriginalImageFormat { get; set; }

    /// <summary>
    /// What the conversion plan answered when the file was last checked: "skip", or a settings name
    /// such as "webp:high". A settings change clears the check only where the answer is now different.
    /// Null on files checked before the plan was recorded.
    /// </summary>
    public string? CheckedWith { get; set; }

    /// <summary>
    /// Set when a download or import placed these bytes while conversion was on: the file waits for
    /// <c>PageConversionWorker</c>'s queue instead of a library pass. Cleared once the queue has decided it.
    /// </summary>
    public DateTime? ConversionQueuedAtUtc { get; set; }

    /// <summary>
    /// The size the file had when it was acquired. Upgrade scoring, source quality samples and quality
    /// snapshots read this and <see cref="QualityImageFormat"/>, so converting pages never makes a
    /// copy look like a worse release than the one that was downloaded.
    /// </summary>
    public long QualitySize => Size + ConversionSavedBytes;

    /// <inheritdoc cref="QualitySize"/>
    public string? QualityImageFormat => OriginalImageFormat ?? ImageFormat;

    /// <summary>
    /// Another file took this one's place, and Maki did not put it there. What was measured and recorded, the
    /// upload it came from included, was about the old one.
    /// </summary>
    public void ReplacedOutsideMaki(long size, DateTime now)
    {
        if (ReplacedAtUtc == DateAdded)
        {
            // The two being equal is what says a re-download is no new content.
            DateAdded = now;
        }

        ReplacedAtUtc = now;
        SourceChapterId = null;
        Size = size;
        ChapterMarks = null;
        PageCount = null;
        MeasuredAtUtc = null;
        ResetConversion();
        ForgetUpscaleCheck();
    }

    /// <summary>
    /// For new or restored bytes at this row: the upscale verdict described the old ones, so the check
    /// runs again. Page conversion does not call it: the verdict belongs to the copy as acquired.
    /// </summary>
    public void ForgetUpscaleCheck()
    {
        UpscaleFactor = null;
        UpscaleCheckedAtUtc = null;
    }

    /// <summary>For new bytes at this row: whatever conversion said about the old ones no longer holds.</summary>
    public void ResetConversion()
    {
        ConversionCheckedAtUtc = null;
        CheckedWith = null;
        ConversionSavedBytes = 0;
        OriginalImageFormat = null;
        SplitPageCount = null;
    }
}
