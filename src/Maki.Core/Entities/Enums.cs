namespace Maki.Core.Entities;

public enum SeriesStatus
{
    Unknown = 0,
    Ongoing = 1,
    Completed = 2,
    Hiatus = 3,
    Cancelled = 4
}

/// <summary>
/// MangaBaka's <c>type</c> vocabulary, minus <c>novel</c> (which the provider refuses outright, so
/// no library series can ever carry it). A plain string rather than an enum because it is stored on
/// <see cref="Series.Type"/> exactly as the provider spelled it and is matched against the same
/// values the Discover filters already send.
/// <para>
/// It is what auto-selects a reading profile: manhwa and manhua are read as a vertical strip,
/// manga right-to-left. A series whose metadata has never been refreshed carries null, which
/// matches no profile and falls back to the user's global reader defaults.
/// </para>
/// </summary>
public static class SeriesTypes
{
    public const string Manga = "manga";
    public const string Manhwa = "manhwa";
    public const string Manhua = "manhua";

    /// <summary>Original English language: western-drawn comics in the manga format.</summary>
    public const string Oel = "oel";

    public const string Other = "other";

    public static readonly string[] All = [Manga, Manhwa, Manhua, Oel, Other];

    /// <summary>Lowercases and drops anything outside <see cref="All"/>, so a provider that grows a new value stores null rather than a type nothing understands.</summary>
    public static string? Normalize(string? value)
    {
        var lowered = value?.Trim().ToLowerInvariant();
        return lowered is not null && All.Contains(lowered) ? lowered : null;
    }
}

/// <summary>
/// Whether a series' read chapter files are deleted after the configured number of days. Default
/// follows the instance switch, which is off unless an admin turns it on; On and Off override it.
/// </summary>
public enum ReadFileCleanup
{
    Default = 0,
    On = 1,
    Off = 2
}

/// <summary>
/// A series' own page conversion choice. Default follows the rules and the default stop, Never
/// leaves its files alone, and the rest convert every file at that stop.
/// </summary>
public enum PageConversionOverride
{
    Default = 0,
    Never = 1,
    Smallest = 2,
    Compact = 3,
    Balanced = 4,
    High = 5,
    Lossless = 6
}

public enum NewChapterMonitorMode
{
    All = 0,
    None = 1,

    /// <summary>Monitor whole-numbered chapters and one-shots; skip specials (decimal chapters).</summary>
    MainOnly = 2,
    Smart = 3
}

public enum IncognitoMode
{
    Off = 0,

    /// <summary>Excluded from scrobbling only. Still counted in Rewind and read history.</summary>
    ScrobbleOnly = 1,

    /// <summary>Hides saved activity from Rewind and reading history and skips scrobbling.</summary>
    Full = 2
}

/// <summary>
/// How loudly one reader wants to hear about one series, stored per user in
/// <c>UserSeriesState.NotificationMode</c>. Persisted as an int, so these values are
/// <b>append only</b> and must never be renumbered or reused, same rule as <c>InboxEventType</c>.
/// <para>
/// Purely a filter on the inbox raise path, never an escalation: a user who switched an event type
/// off globally is not resubscribed to it by setting a series to <see cref="All"/>.
/// </para>
/// </summary>
public enum SeriesNotificationMode
{
    /// <summary>
    /// No opinion recorded for this series; follow the user's global default
    /// (<c>InboxPrefsSpec.SeriesDefault</c>). Every row that predates the column reads as this,
    /// which is why it has to be zero.
    /// </summary>
    Default = 0,

    /// <summary>Always notify, whatever the global default says.</summary>
    All = 1,

    /// <summary>
    /// Notify only while the user is actually reading the series: they have reading progress on it
    /// and have not marked it finished. Someone caught up on an ongoing series still counts.
    /// </summary>
    Reading = 2,

    /// <summary>
    /// Never notify about this series. Covers every series-scoped event, with one carve-out: an
    /// admin still receives the operational ones (<c>InboxEventTypes.IsOperational</c>), because
    /// muting is a reading preference and somebody has to hear that downloads are failing.
    /// </summary>
    Muted = 3
}

/// <summary>
/// What a library import still owes a series once its sources are found
/// (<see cref="Series.PendingImportLink"/>). Persisted as an int, so append only.
/// </summary>
public enum PendingImportLink
{
    None = 0,

    /// <summary>Link the registered files to chapters and leave their ComicInfo.xml alone.</summary>
    Link = 1,

    /// <summary>Link the registered files and standardize their ComicInfo.xml in the same pass.</summary>
    LinkAndComicInfo = 2
}

public enum AcquisitionProtocol
{
    Scraper = 0,
    Torrent = 1,

    /// <summary>An archive of several chapters downloaded from a linked source (<see cref="SourceRelease"/>) by the queue workers.</summary>
    Direct = 2
}

/// <summary>
/// How a <see cref="SourceMapping"/> came to exist. Existing rows predate this column and carry
/// <see cref="Unknown"/> rather than a guessed value.
/// </summary>
public enum SourceMappingOrigin
{
    Unknown = 0,

    /// <summary>Matched by <c>SourceMatchService</c> on title similarity.</summary>
    TitleSearch = 1,

    /// <summary>
    /// Matched by a shared cross-site tracker id — either the source's own search result agreed
    /// with a tracker id the series already had, or the mapping was seeded from another source's
    /// cross-reference (<c>SourceMatchService.SeedFromCrossRefsAsync</c>).
    /// </summary>
    CrossId = 2,

    /// <summary>Added by hand through <c>SourceMappingController.Create</c>.</summary>
    Manual = 3
}

public enum QueueStatus
{
    Queued = 0,
    FetchingPages = 1,
    Downloading = 2,
    Validating = 3,
    Packaging = 4,
    Importing = 5,
    Completed = 6,
    Failed = 7,
    Cancelled = 8,

    /// <summary>
    /// The source rate-limited us. The item stays in the queue and is retried after a
    /// cooldown rather than failing — see <c>DownloadQueueService</c> cooldown gate.
    /// </summary>
    RateLimited = 9,

    /// <summary>
    /// Enqueued but which mapping actually has this chapter hasn't been found yet — finding out
    /// means listing each source's catalog over the network, too slow to make the enqueue call
    /// wait on. <c>SourceMappingId</c>/<c>SourceChapterId</c> are still null; not yet claimable.
    /// </summary>
    Resolving = 10,

    /// <summary>
    /// A finished torrent whose files cover chapters the library already has. It is downloaded but
    /// deliberately not imported: replacing files is not something to do behind the user's back, so
    /// the item waits in the activity list until someone picks what happens to the existing files.
    /// Nothing in the pipeline may advance it on its own — see <c>TorrentImportService</c>.
    /// </summary>
    AwaitingImport = 11,

    /// <summary>
    /// A chapter the source still holds behind early access. Parked until <c>NextAttempt</c>, when it is
    /// claimable again like a Queued row. Not a failure: it spends no attempt, raises no notification,
    /// and bulk retry and "remove failed" leave it alone.
    /// </summary>
    Waiting = 12
}

/// <summary>
/// The moments the reader is asked how a series is going so far. Flags, persisted in
/// <c>UserSeriesState</c>: append only, never renumber.
/// </summary>
[Flags]
public enum RatingCheckpoints
{
    None = 0,

    /// <summary>About ten chapters in, with no rating of either kind yet.</summary>
    Hooked = 1,

    /// <summary>Read up to the last wanted chapter of a series that is still running.</summary>
    CaughtUp = 2,

    /// <summary>Finished the last chapter of a volume. Opt-in (<c>ratings.prompts.volumes</c>), and repeatable.</summary>
    VolumeEnd = 4,
}

/// <summary>Where a <c>RatingSnapshot</c> came from. Persisted: append only.</summary>
public enum RatingSnapshotOrigin
{
    /// <summary>The stars on the series page or a card.</summary>
    Manual = 0,

    /// <summary>A "how is it so far?" prompt.</summary>
    Checkpoint = 1,

    /// <summary>Keeping a "so far" score as the rating.</summary>
    Finish = 2,

    /// <summary>The tracker rating import.</summary>
    Import = 3,
}

/// <summary>
/// One reader's own status for one series, stored in <c>UserSeriesState.Status</c>. Persisted as an
/// int: append only, never renumber.
/// <para>
/// Finished is not a status here. It stays <c>ReadingState.Finished</c>, which the trackers already
/// turn into Completed, so a Reading series that is finished reads as Completed there.
/// </para>
/// </summary>
public enum ReadingStatus
{
    /// <summary>Not started. Every row that predates the column, and every new series, reads as this.</summary>
    PlanToRead = 0,

    /// <summary>Set by any read Maki sees, through <c>MakiDbContext</c>'s save hook.</summary>
    Reading = 1,

    /// <summary>Off Home's reading rail until the next read. Pushed to trackers as paused.</summary>
    OnHold = 2,

    /// <summary>Off Home's reading rail until the next read. Pushed to trackers as dropped.</summary>
    Dropped = 3,

    /// <summary>
    /// Read to the end. Set when a read reaches the last chapter of a finished series and every chapter
    /// its progress total counts is read, or by hand. Pushed to trackers as completed.
    /// </summary>
    Completed = 4,
}
