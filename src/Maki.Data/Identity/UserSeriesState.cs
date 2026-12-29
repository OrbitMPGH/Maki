using Maki.Core.Entities;
using Maki.Core.Security;

namespace Maki.Data.Identity;

/// <summary>
/// The parts of a series that belong to the reader rather than to the series: their score, and their
/// per-series reader override. Both used to be columns on <c>Series</c> — a shared row — which meant
/// one person's rating was pushed to <em>another</em> person's AniList profile and one person's
/// right-to-left preference applied to everybody.
/// <para>
/// Rows are created on demand: no row means "unrated, reader defaults", which is also what a fresh
/// user starts with, so nothing has to seed this table when an account is created.
/// </para>
/// </summary>
public class UserSeriesState : IUserOwned
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public DateTime? AddedToLibraryAtUtc { get; set; }
    public string? AddedFrom { get; set; }

    /// <summary>
    /// The user's own rating on a 1–10 scale (null = unrated). Pushed as a score to <em>their</em>
    /// connected trackers (MAL 0–10, AniList 0–100, MangaBaka) and used to weight the recommendation
    /// seed vector — highly-rated series pull recommendations harder than unrated ones.
    /// </summary>
    public double? Rating { get; set; }

    /// <summary>
    /// A "so far" score on the same 1–10 scale, set while the reader is partway through. Not pushed
    /// to trackers, and steers recommendations at reduced strength (<c>ProvisionalRatingPolicy</c>).
    /// Cleared whenever <see cref="Rating"/> is set: the final rating wins, and two live scores
    /// would leave the page showing one number while the recommender uses the other.
    /// </summary>
    public double? ProvisionalRating { get; set; }

    public DateTime? ProvisionalRatedAt { get; set; }

    /// <summary>
    /// Per-category scores as a JSON object of category key to a whole 1-10 score. Display and
    /// history only: it never sets <see cref="Rating"/> by itself.
    /// </summary>
    public string? RatingBreakdownJson { get; set; }

    /// <summary>
    /// The highest chapter number read when <see cref="ProvisionalRating"/> was set, for the
    /// "so far, at ch. 34" caption. Display only: confidence is worked out from read counts.
    /// </summary>
    public double? ProvisionalAtChapter { get; set; }

    /// <summary>The checkpoint waiting to be answered, or <see cref="RatingCheckpoints.None"/>.</summary>
    public RatingCheckpoints PendingRatingCheckpoint { get; set; }

    /// <summary>Checkpoints already asked on this series, answered or dismissed.</summary>
    public RatingCheckpoints RatingCheckpointsSeen { get; set; }

    /// <summary>When a checkpoint was last armed on this series. Also what the one-per-day cap reads.</summary>
    public DateTime? LastRatingCheckpointAt { get; set; }

    /// <summary>Checkpoints dismissed in a row on this series; three stops asking. Any answer resets it.</summary>
    public int RatingPromptDismissals { get; set; }

    /// <summary>
    /// Per-series built-in-reader display override, as a <c>ReaderPrefsSpec</c> JSON blob; null means
    /// "use this user's global defaults". Opaque to the server apart from the one serializer in
    /// <c>ReaderPrefsSpec</c> — this is what lets a manhwa open vertical and left-to-right while
    /// manga stays paged and right-to-left.
    /// </summary>
    public string? ReaderPrefsJson { get; set; }

    /// <summary>
    /// A <c>ReadingProfile</c> pinned to this series by hand, overriding the one its type would
    /// have selected; null means "whatever the type resolves to".
    /// <para>
    /// Mutually exclusive with <see cref="ReaderPrefsJson"/> — the write paths clear whichever one
    /// the caller did not set. Two live answers to "what does this series look like" would leave
    /// the reader's picker showing a profile whose settings are not the ones on screen, and no way
    /// to tell from the UI which of the two is winning.
    /// </para>
    /// </summary>
    public int? ReadingProfileId { get; set; }

    /// <summary>
    /// The page width, in source pixels, this reader's Original size and Continuous Fit height are
    /// drawn against. Taken from the first chapter read in those fits, so a chapter from another
    /// group or site at another resolution is drawn at the same size. Null until then.
    /// </summary>
    public int? ReaderPageWidth { get; set; }

    /// <summary>
    /// How loudly this reader wants to hear about this series in their inbox.
    /// <see cref="SeriesNotificationMode.Default"/> (the value every pre-existing row carries)
    /// defers to their global <c>InboxPrefsSpec.SeriesDefault</c>.
    /// </summary>
    public SeriesNotificationMode NotificationMode { get; set; }

    /// <summary>
    /// When this reader removed the series from Home's reading rails. It stays off them only until
    /// a <c>ChapterProgress</c> row for it is touched after this moment, so reading it again brings
    /// it back without a separate "unhide" anywhere.
    /// </summary>
    public DateTime? HiddenFromHomeAt { get; set; }

    /// <summary>
    /// The chapter number the "start where the anime ended" callout covered to when this reader
    /// dismissed it. The callout stays hidden only while it would say the same number.
    /// </summary>
    public double? AnimeResumeDismissedAt { get; set; }

    /// <summary>
    /// The chapter number this reader asked to mark watched from the anime before the series had
    /// any chapter rows, which is every add from the catalogue. The chapter sync that first brings
    /// chapters up to it ticks them off and clears it.
    /// </summary>
    public double? AnimeWatchPendingTo { get; set; }

    /// <summary>When this reader dismissed the series page's "finished, archive it?" hint.</summary>
    public DateTime? ArchiveHintDismissedAt { get; set; }

    /// <summary>When this reader dismissed the series page's "finished, rate it?" hint.</summary>
    public DateTime? RateHintDismissedAt { get; set; }

    /// <summary>
    /// When this reader answered "not yet" to marking a finished series Completed after reading every
    /// chapter they kept while leaving some out.
    /// </summary>
    public DateTime? CompleteHintDismissedAt { get; set; }

    /// <summary>
    /// This reader's status for the series. No row reads as <see cref="ReadingStatus.PlanToRead"/>.
    /// A read moves anything else to <see cref="ReadingStatus.Reading"/> in <c>MakiDbContext</c>'s
    /// save hook, so no read path has to remember it. A read that reaches the end then moves it on to
    /// <see cref="ReadingStatus.Completed"/> (<c>ReadingProgressService</c>, after the save).
    /// </summary>
    public ReadingStatus Status { get; set; }

    /// <summary>When <see cref="Status"/> last changed; null on rows that never changed it.</summary>
    public DateTime? StatusChangedAt { get; set; }

    /// <summary>
    /// <see cref="Status"/> was set by an auto rule (<c>ReadingStatusAutoService</c>), not by hand.
    /// The drop rule moves an automatic On hold on but leaves a hand-set one alone.
    /// </summary>
    public bool StatusAuto { get; set; }

    /// <summary>
    /// When this reader began reading the finished series again, or null while they are not. Chapters
    /// keep their read marks. A chapter counts as read this time once its
    /// <see cref="ChapterProgress.CompletedAt"/> is later than this. Cleared when the last chapter on
    /// disk is read, or by hand.
    /// </summary>
    public DateTime? RereadStartedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
