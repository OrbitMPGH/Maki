using System.Text.Json.Serialization;
using Maki.Core.Parsing;

namespace Maki.Core.Entities;

public class Chapter
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }

    /// <summary>Parsed chapter number; supports decimals like 10.5. Null for one-shots.</summary>
    public decimal? Number { get; set; }

    /// <summary>The original, unparsed chapter identifier from the source. Always preserved.</summary>
    public string? NumberRaw { get; set; }

    /// <summary>Null when the source does not group chapters into volumes.</summary>
    public int? Volume { get; set; }

    public string? Title { get; set; }
    public bool IsOneShot { get; set; }

    /// <summary>BCP-47 language tag, e.g. "en".</summary>
    public string Language { get; set; } = "en";

    public DateTime? ReleaseDate { get; set; }

    /// <summary>
    /// Whether the user wants this chapter at all. Purely their intent: it decides what counts
    /// toward a series' chapter total and what is eligible to download, and nothing else.
    /// <para>
    /// Only five things write it: <c>ChapterSyncService</c> stamps it once when a chapter is first
    /// discovered (see <see cref="WantedUnder"/>), the user flips it, the duplicate merge ORs it,
    /// a fold of split chapters does too (<c>ChapterFoldService</c>, which stamps a whole it creates), and
    /// read file cleanup clears it on the chapters whose file it deleted (<see cref="FileAutoRemoved"/>).
    /// The download pipeline must never write it: <c>SmartDownloadJob</c> used to rewrite every flag
    /// on each top-up so only its current window stayed set, which silently undid the user's own
    /// choices and made a held-back series read "10 / 10" instead of "10 / 207".
    /// </para>
    /// </summary>
    public bool Wanted { get; set; } = true;

    public int? ChapterFileId { get; set; }
    public ChapterFile? ChapterFile { get; set; }

    /// <summary>
    /// When Maki deleted this chapter's file on purpose, else null. A chapter carrying it with no
    /// file is <em>removed</em>: it still counts toward the series total and its reads still count,
    /// but it is not missing, so nothing queues it again. Separate from <see cref="Wanted"/> so a
    /// delete never rewrites user intent. <c>MakiDbContext</c> clears it whenever a file is linked,
    /// so a later unlink of that new file reads as missing again rather than as removed.
    /// </summary>
    public DateTime? FileRemovedAt { get; set; }

    /// <summary>
    /// The removal at <see cref="FileRemovedAt"/> was read file cleanup's, not a user's, so the chapter
    /// list can say so. Only meaningful while <see cref="FileRemovedAt"/> is set; every writer of that
    /// stamp writes this too.
    /// </summary>
    public bool FileAutoRemoved { get; set; }

    /// <summary>
    /// When a sync left this chapter with no live source link after at least one had listed it, else
    /// null. Cleared when a source links it again or the user keeps it. Never set for a chapter no
    /// source ever listed. Display only: nothing reads it to decide a download.
    /// </summary>
    public DateTime? DelistedAt { get; set; }

    /// <summary>
    /// When the user last set this chapter's number, volume or title by hand, else null. Sync never
    /// rewrites those three on such a row, and a source whose link recorded the chapter under another
    /// number keeps finding it through that link (<c>ChapterSyncService</c>, <c>ChapterSourceResolver</c>).
    /// </summary>
    public DateTime? EditedAt { get; set; }

    /// <summary>The per-source listings that currently support this chapter.</summary>
    [JsonIgnore]
    public List<ChapterSourceLink> SourceLinks { get; set; } = [];

    /// <summary>
    /// Wanted, not on disk, and not removed on purpose: what downloads go looking for. Every
    /// download selector and missing count uses this. The SQL tallies in <c>LibraryListRows</c> spell
    /// the same condition out, since EF can't translate a method call.
    /// </summary>
    public static bool IsMissing(Chapter c) => c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null;

    /// <summary>The file was deleted on purpose and nothing has replaced it.</summary>
    public static bool IsRemoved(Chapter c) => c.ChapterFileId == null && c.FileRemovedAt != null;

    /// <summary>
    /// A whole volume standing in for its chapters: a volume file on disk with no chapter markers in
    /// its pages, for a volume no source lists chapters of (<c>ChapterFromFilesService</c>). No number
    /// and not a one-shot, so source sync never matches it; the chapters a source lists later take its
    /// file and its reads over.
    /// </summary>
    public static bool IsVolumeEntry(Chapter c) => c.Number is null && !c.IsOneShot && c.Volume is not null;

    /// <summary>A special is a decimal-numbered chapter (10.5 omake etc.); one-shots are not specials.</summary>
    public static bool IsSpecial(decimal? number) => number is { } n && n % 1 != 0;

    /// <summary>
    /// What <see cref="Wanted"/> is stamped as when a chapter with this number is first discovered.
    /// <para>
    /// <c>All</c> ignores <paramref name="skipSpecials"/> on purpose: the global setting already
    /// downgrades a new series' mode from All to MainOnly in
    /// <c>SeriesCreationService.DefaultedMonitorMode</c>, and that is the only place it should decide
    /// a mode. <c>Smart</c> has to honour it directly, since it can't be combined with MainOnly.
    /// </para>
    /// <para>
    /// <paramref name="skipChapterZero"/> holds under every mode: no mode leaves chapter 0 out, so
    /// there is nothing for the setting to narrow a new series' mode to.
    /// </para>
    /// </summary>
    public static bool WantedUnder(
        NewChapterMonitorMode mode, decimal? number, bool skipSpecials, bool skipChapterZero = false) =>
        !(skipChapterZero && number == 0) && mode switch
        {
            NewChapterMonitorMode.All => true,
            NewChapterMonitorMode.MainOnly => !IsSpecial(number),
            NewChapterMonitorMode.Smart => !skipSpecials || !IsSpecial(number),
            _ => false // None
        };

    /// <summary>
    /// The next <paramref name="count"/> chapters a user would expect to get: wanted, not yet on
    /// disk, in chapter-number order. Shared by Smart top-ups and the series page's "download next N",
    /// so the two can't disagree about what "next" means.
    /// <para>
    /// Ordering is done in memory because <see cref="Number"/> is stored as REAL and EF Core SQLite
    /// can't ORDER BY it. Whole volumes come in volume order; one-shots have no number to sort on and go last.
    /// Where every volume starts again at chapter 1, one volume comes after the other.
    /// </para>
    /// </summary>
    /// <param name="skip">
    /// Chapters to leave out before counting, so they free their place in the window rather than
    /// holding it. Smart passes the ones whose last download failed and is not yet due a retry.
    /// </param>
    /// <param name="byVolume">Whether the numbers start over in each volume, for a caller that passes only some of the chapters.</param>
    public static List<int> NextWanted(
        IEnumerable<Chapter> chapters, int count, IReadOnlySet<int>? skip = null, bool? byVolume = null)
    {
        var all = chapters as IReadOnlyCollection<Chapter> ?? [.. chapters];
        var restarts = byVolume ?? NumbersRestart(all);
        return all
            .Where(c => IsMissing(c) && (skip is null || !skip.Contains(c.Id)))
            .OrderBy(c => restarts ? PlaceByVolume(c).Volume : 0)
            .ThenBy(c => c.Number ?? decimal.MaxValue)
            .ThenBy(c => IsVolumeEntry(c) ? c.Volume : int.MaxValue)
            .ThenBy(c => c.Id)
            .Take(count)
            .Select(c => c.Id)
            .ToList();
    }

    /// <summary>Whether each volume of the series starts again at chapter 1 (<see cref="VolumeNumbering"/>).</summary>
    public static bool NumbersRestart(IEnumerable<Chapter> chapters) =>
        VolumeNumbering.Restarts(chapters.Select(c => (c.Number, c.Volume, c.Language)));

    /// <summary>
    /// Where a chapter comes in a series whose numbers start over in each volume. One without a volume is
    /// newer than the volumes, unless its number says it comes before chapter 1; a whole volume ends its own.
    /// </summary>
    public static (int Volume, decimal Number) PlaceByVolume(Chapter c) =>
        (c.Volume ?? (c.Number < 1 ? int.MinValue : int.MaxValue), c.Number ?? decimal.MaxValue);
}
