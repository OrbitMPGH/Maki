using Maki.Core.Security;

namespace Maki.Core.Entities;

/// <summary>
/// Per-chapter read state. One row per chapter, created the first time it is opened in the
/// built-in reader or the first time Kavita reports it read.
/// <para>
/// This table is the <b>ground truth for what has been read</b> — every read count the UI shows
/// is a count of rows here. <c>ReadingState.MaxChapter</c> is not: it is a forward-only aggregate
/// kept for Rewind's deltas and for forward-only tracker pushes, and it deliberately cannot be
/// lowered, which makes it wrong to display (a mark of 1 left behind by a since-corrected Kavita
/// read reported "1 chapter read" on a series that had never been opened).
/// </para>
/// <para>
/// Three progress semantics live in the codebase and must not be conflated:
/// <see cref="PageIndex"/> is a <em>resume position</em> and is free to move backwards;
/// <see cref="Completed"/> is <em>sticky</em> and only clears through an explicit
/// mark-unread; <c>ReadingState.MaxChapter</c> is a <em>forward-only high-water mark</em>
/// that nothing here may ever lower.
/// </para>
/// </summary>
public class ChapterProgress : IUserOwned
{
    public int Id { get; set; }

    /// <summary>
    /// Whose read this is. Part of the row's identity — the unique index is
    /// <c>(UserId, ChapterId)</c>, so two people reading the same chapter get two rows and neither
    /// sees the other's position. Never nullable: a progress row with no reader has no meaning, and
    /// a nullable column would need every read path to decide what "everyone's" progress means.
    /// </summary>
    public int UserId { get; set; }

    public int SeriesId { get; set; }
    public int ChapterId { get; set; }

    /// <summary>Zero-based page within the chapter's own slice, not within the archive.</summary>
    public int PageIndex { get; set; }

    /// <summary>
    /// How far down <see cref="PageIndex"/> the built-in reader's continuous strip was, as a share of
    /// that page's height (0 to 1), so a tall webtoon slice resumes mid-page. A share rather than
    /// pixels because a slice's height depends on the screen it is read on. Reader-internal: OPDS,
    /// Komga, KOReader and the trackers neither read nor send it, and any write without one resets it to 0.
    /// </summary>
    public double PageOffset { get; set; }

    /// <summary>Page count of the chapter's slice, snapshotted so "% read" needs no archive open.</summary>
    public int PageCount { get; set; }

    /// <summary>
    /// Sticky. Doubles as the idempotency token for the read events a chapter emits —
    /// only the false → true transition may emit, so a re-read never double-counts.
    /// </summary>
    public bool Completed { get; set; }

    /// <summary>
    /// The read came from outside Maki's own reader (Kavita, a Mihon backup, a tracker), so no page position is
    /// known (<see cref="PageCount"/> stays 0 until the chapter is opened here). It separates "you read
    /// this here" from "something else says you read this" on screen, and lets the quiet-series rule
    /// trust the date of a recurring sync. Nothing else branches on it.
    /// </summary>
    public bool External { get; set; }

    /// <summary>
    /// When the user explicitly marked this chapter unread in Maki, else null. A row that carries
    /// it is a <em>tombstone</em>: the chapter is unread, and the recurring Kavita scan must leave
    /// it alone. Without that, un-reading a chapter Kavita still reports as read would silently
    /// undo itself on the next tick. Cleared when the chapter is read again.
    /// </summary>
    public DateTime? UnreadAt { get; set; }

    /// <summary>
    /// Marked off without being read — "I have seen the anime, I am not reading this run". Always
    /// carried on a row that also has <see cref="Completed"/> set, so every read count the UI shows
    /// treats it as read and it stops counting toward "left to read".
    /// <para>
    /// It emits no StatsEvent and is excluded from <c>ReadCounts.ReadFor</c>, so Rewind, streaks
    /// and achievements never see it: marking a watched season off must not credit hundreds of
    /// chapters read on the day it was clicked. The high-water mark <em>is</em> raised, silently,
    /// for the same reason the Kavita import raises it — it is the baseline the next genuine read's
    /// delta is measured against.
    /// </para>
    /// <para>
    /// Opening the chapter leaves it set; it clears on the save that completes the chapter, which is what turns it into a real read.
    /// </para>
    /// </summary>
    public bool Watched { get; set; }

    /// <summary>
    /// Active seconds spent on this chapter in the built-in reader, accumulated from the deltas
    /// the reader reports as it goes. "Active" is the client's judgement — the tab visible and
    /// focused, and the user not idle — because nothing the server sees can tell reading from a
    /// tab left open overnight.
    /// <para>
    /// Native reader only. OPDS page streaming has no notion of a window being on screen, and a
    /// reading app that prefetches a whole chapter would otherwise report a sitting that never
    /// happened, so that path reports nothing and this stays at zero.
    /// </para>
    /// </summary>
    public int ReadSeconds { get; set; }

    /// <summary>
    /// How much of <see cref="ReadSeconds"/> has already been written to the StatsEvents log.
    /// The difference is what the next flush emits, and advancing this is what makes the emit
    /// idempotent.
    /// <para>
    /// It exists so the log stays bounded: reporting every position write as its own event would
    /// append a row per page turn. Instead the seconds pile up here and cross into Rewind in
    /// chunks, which also keeps them dated close to when the reading actually happened.
    /// </para>
    /// </summary>
    public int ReportedSeconds { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// When <see cref="Completed"/> last went from false to true. Stamped and cleared by
    /// <c>MakiDbContext</c> on save, so no writer has to remember it. Opening a finished chapter again
    /// leaves it alone, unlike <see cref="UpdatedAt"/>. Finishing it again moves it only while the
    /// reader is reading the series again (<c>UserSeriesState.RereadStartedAt</c>). Rows completed before the column existed carry their
    /// <see cref="UpdatedAt"/>, which can only be later than the real completion.
    /// </summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// Completed by a bulk mark-read or a Kavita import rather than by reading, so the date it was
    /// completed on says nothing about when anybody read it. Reading-day statistics skip these rows
    /// (a ticked-off back catalogue must not become the biggest day); read counts do not. Cleared
    /// when the chapter is marked unread or genuinely completed in the reader. Rows from before the
    /// column default to false.
    /// </summary>
    public bool BulkMarked { get; set; }

    /// <summary>
    /// When this row's read was first counted as a one-shot <c>ChaptersRead</c> event, else null.
    /// Never cleared, unlike <see cref="Completed"/>, so reading a one-shot again after marking it
    /// unread cannot count it twice. Numbered chapters do not need it, since the forward-only mark
    /// absorbs a second completion, unless the numbers start over in each volume. Rows from before the column are null, so the next genuine
    /// completion counts once.
    /// </summary>
    public DateTime? CountedAt { get; set; }

    /// <summary>
    /// The op ids of the last <c>ReaderService.RecentOpIdLimit</c> progress writes applied to this
    /// row, space-separated, oldest first. A write whose id is already here is a replay of one that
    /// landed (an offline queue resending a write the server got before the connection dropped)
    /// and is acknowledged without changing anything. Null until a client sends op ids.
    /// </summary>
    public string? RecentOpIds { get; set; }
}

/// <summary>
/// A named set of reader display settings, private to one user, optionally claiming a set of
/// <see cref="SeriesTypes"/> so it is picked automatically.
/// <para>
/// The point of the type claim is that a manhwa opens as a continuous left-to-right strip and a
/// manga stays single-page right-to-left without anybody configuring either. Three profiles are
/// seeded per account (<c>ReadingProfileSeeder</c>); they are ordinary rows, so they can be
/// renamed, retuned, re-pointed at other types or deleted like any profile the user writes.
/// </para>
/// <para>
/// Resolution order for a series, in <c>ReadingProfileService.ResolveAsync</c>: the series'
/// own ad-hoc override, then the profile explicitly pinned to the series, then the profile
/// claiming the series' type, then the user's global <c>reader.prefs</c>. The last step is why
/// nothing had to be migrated: a library whose series have no type yet, or whose types no profile
/// claims, behaves exactly as it did before profiles existed.
/// </para>
/// </summary>
public class ReadingProfile : IUserOwned
{
    public int Id { get; set; }
    public int UserId { get; set; }

    /// <summary>Display name, unique per user (NOCASE), and how the reader's picker labels it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>A <c>ReaderPrefsSpec</c> blob, same never-rename-a-property discipline as everywhere else it is stored.</summary>
    public string PrefsJson { get; set; } = string.Empty;

    /// <summary>
    /// Comma-separated <see cref="SeriesTypes"/> values this profile is auto-selected for; empty
    /// means "never automatically, only when pinned to a series". A type is claimed by at most one
    /// of a user's profiles — the write path rejects a second claimant rather than picking a winner,
    /// because a silent tie-break is a setting that appears to have been ignored.
    /// </summary>
    public string SeriesTypes { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public IReadOnlyList<string> Types() =>
        SeriesTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// A page the user marked to come back to. Separate from <see cref="ChapterProgress"/> because a
/// chapter has one position but any number of bookmarks, and because clearing progress
/// (mark-unread) must not throw bookmarks away.
/// </summary>
public class ReaderBookmark : IUserOwned
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public int ChapterId { get; set; }

    /// <summary>Zero-based page within the chapter's own slice, like ChapterProgress.PageIndex.</summary>
    public int PageIndex { get; set; }

    public DateTime CreatedAt { get; set; }
}
