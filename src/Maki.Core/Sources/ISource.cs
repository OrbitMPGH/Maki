namespace Maki.Core.Sources;

/// <summary>
/// A scrapeable manga site. Implementations live in Maki.Sources and are registered
/// in DI as IEnumerable&lt;ISource&gt;; a future plugin loader only needs to add registrations.
/// </summary>
public interface ISource
{
    /// <summary>Stable lowercase key, e.g. "mangadex". Persisted in SourceMapping.SourceName.</summary>
    string Name { get; }

    /// <summary>Human-readable display name, e.g. "MangaDex".</summary>
    string DisplayName { get; }

    /// <summary>Site base URL, used for UI links and default Referer.</summary>
    string BaseUrl { get; }

    SourceCapabilities Capabilities { get; }

    /// <summary>Who runs this source: the rightsholder, a scanlation group, or an aggregator.</summary>
    SourceKind Kind => SourceKind.Aggregator;

    /// <summary>
    /// False when <see cref="SourceChapter.ReleaseDate"/> is not when the chapter came out: a mirror
    /// that re-stamps re-uploads (MangaFire), an "updated at" field, or a relative "2 days ago".
    /// Release cadence and the upcoming estimate skip such dates; the chapter table still shows them.
    /// </summary>
    bool ReleaseDatesAreReliable => true;

    /// <summary>
    /// A new upload can take the place of an old one under the same chapter id, and only
    /// <see cref="SourceChapter.ReleaseDate"/> (its upload time) tells the two apart in the listing.
    /// </summary>
    bool ReplacesUploadsInPlace => false;

    /// <summary>Formats this source publishes.</summary>
    SourceContent Content => SourceContent.Manga;

    /// <summary>Adult = site is primarily 18+ content. Mature = frequent mature content but not adult-focused.</summary>
    SourceRating Rating => SourceRating.General;

    /// <summary>
    /// Language codes this source publishes content in, used to default a newly-registered
    /// source's global on/off switch (<c>SourceAvailability</c>) rather than to filter anything —
    /// that is <see cref="SourceCapabilities.SupportsLanguageFilter"/> and <c>SourceChapter.Language</c>'s
    /// job. Defaults to English-only, which is what all but a handful of sources are.
    /// </summary>
    IReadOnlyList<string> SupportedLanguages => ["en"];

    Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default);

    Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default);

    /// <param name="languageFilter">
    /// An ordered comma-separated list of language codes ("en,es"), as stored on
    /// <c>SourceMapping.LanguageFilter</c> — parse it with <c>SourceLanguages.Parse</c> rather than
    /// splitting it here. Null or blank means English, not "every language": an untouched mapping
    /// has to keep listing exactly what it listed before, or every existing series grows a chapter
    /// row per translation on the next sync.
    /// <para>
    /// Only sources declaring <see cref="SourceCapabilities.SupportsLanguageFilter"/> honour it;
    /// the rest publish one language and ignore it.
    /// </para>
    /// </param>
    Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default);

    /// <summary>
    /// Resolves page image URLs for a chapter. Must be called at download time, not enqueue
    /// time, since some sources (MangaDex at-home) return short-lived URLs. A response that lacks the page
    /// payload altogether throws <see cref="InvalidOperationException"/> naming the URL, and a
    /// locked chapter throws <see cref="ChapterLockedException"/>; an empty list means the site
    /// genuinely lists no pages.
    /// </summary>
    Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default);

    /// <summary>
    /// Extracts this source's series id from a pasted series-page URL, or null when
    /// the URL isn't on this site or isn't a series page. Lets the UI link a source
    /// directly from a URL without searching.
    /// </summary>
    string? ResolveSeriesIdFromUrl(Uri url) => null;

    /// <summary>
    /// Async form of <see cref="ResolveSeriesIdFromUrl"/>, for a source whose URL does not carry
    /// the id and has to be looked up (e.g. in a fetched catalog). Defaults to the sync method.
    /// Null means no such series; a lookup the site did not answer throws.
    /// </summary>
    ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default) =>
        ValueTask.FromResult(ResolveSeriesIdFromUrl(url));

    /// <summary>
    /// Extra hosts, beyond <see cref="BaseUrl"/>'s own domain, that this source serves cover images
    /// from. Matched as a domain suffix, so naming <c>pstatic.net</c> also permits
    /// <c>webtoon-phinf.pstatic.net</c>.
    /// <para>
    /// This is the allowlist for the cover proxy in <c>SearchController</c>, which fetches a
    /// caller-supplied URL server-side and is therefore an SSRF primitive if left open. Only override
    /// when a source's images live off its own domain — most do not, so most sources need nothing and
    /// adding a source stays "one implementation plus one registration". A blocked host is logged with
    /// its name, so the symptom of a missing entry is a warning line naming exactly what to add, not a
    /// silent hole.
    /// </para>
    /// </summary>
    IReadOnlyList<string> CoverHosts => [];

    /// <summary>
    /// Cross-site tracker ids the source publishes for one of its series (see
    /// <see cref="ExternalIdService"/> for the keys), or null when it publishes none.
    /// <para>
    /// Several sites link their entries to MyAnimeList/AniList/MangaUpdates/Kitsu/MangaDex, and we
    /// already hold those ids from MangaBaka, so where both sides name the same service a match can be
    /// confirmed (or a wrong result thrown out) by identity instead of title similarity. See
    /// <c>SourceMatchService</c> for how the verdict is used.
    /// </para>
    /// <para>
    /// This costs a request per candidate, so it is only called for a handful of candidates and only
    /// for a series that has ids to compare against. A source whose search results already carry the
    /// ids should fill <see cref="SourceSeriesResult.ExternalIds"/> instead and leave this alone — that
    /// path is free and is used for every result rather than a capped few. Default: no ids, so a source
    /// with nothing to publish needs no code.
    /// </para>
    /// </summary>
    Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>?>(null);

    /// <summary>
    /// The form of <paramref name="sourceSeriesId"/> two ids for the same entry share, for a source
    /// that accepts several spellings of one id. Only compared, never stored. Default: the id itself.
    /// </summary>
    string CanonicalSeriesId(string sourceSeriesId) => sourceSeriesId;

    /// <summary>
    /// Whether a search may cost a headless browser page or a FlareSolverr solve, which source
    /// discovery spends far more sparingly than a plain request. Default: read off the capabilities.
    /// </summary>
    bool SearchIsCostly =>
        (Capabilities & (SourceCapabilities.NeedsFlareSolverr | SourceCapabilities.NeedsBrowser)) != 0;
}

/// <summary>URL-parsing helpers shared by ISource.ResolveSeriesIdFromUrl implementations.</summary>
public static class SourceUrl
{
    /// <summary>
    /// Returns the path remainder after <paramref name="marker"/> when the URL is on the
    /// source's host (www. tolerated), else null. With <paramref name="firstSegmentOnly"/>
    /// the remainder is cut at the next slash (for sites whose ids are a single segment).
    /// </summary>
    public static string? PathTail(Uri url, string baseUrl, string marker, bool firstSegmentOnly = false)
    {
        var baseHost = new Uri(baseUrl).Host;
        if (!url.Host.Equals(baseHost, StringComparison.OrdinalIgnoreCase) &&
            !url.Host.Equals($"www.{baseHost}", StringComparison.OrdinalIgnoreCase) &&
            !baseHost.Equals($"www.{url.Host}", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = url.AbsolutePath;
        var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var tail = path[(index + marker.Length)..].Trim('/');
        if (tail.Length == 0)
        {
            return null;
        }

        return firstSegmentOnly ? tail.Split('/')[0] : tail;
    }
}

/// <summary>Who runs a source.</summary>
public enum SourceKind
{
    Official,
    Scanlator,
    Aggregator
}

/// <summary>Content formats a source publishes. A source can carry several.</summary>
[Flags]
public enum SourceContent
{
    None = 0,
    Manga = 1,
    Manhwa = 2,
    Manhua = 4,
    Webtoon = 8,
    Doujinshi = 16
}

/// <summary>How mature a source's content skews. Display only, does not gate anything.</summary>
public enum SourceRating
{
    General,
    Mature,
    Adult
}

[Flags]
public enum SourceCapabilities
{
    None = 0,

    /// <summary>Every page fetch goes through FlareSolverr; read by <c>HealthMonitor</c>.</summary>
    NeedsFlareSolverr = 1,

    /// <summary>
    /// <see cref="ISource.ListChaptersAsync"/> honours its <c>languageFilter</c>, so the series page
    /// offers a language picker on this source's mappings. Not the same as "has more than one
    /// language": MANGA Plus publishes nine and declares this false, because each of them is a
    /// separate series id rather than a filter over one list.
    /// </summary>
    SupportsLanguageFilter = 2,

    /// <summary>Launches a headless browser. Native builds install it on first use;
    /// <c>HealthMonitor</c> reports the install while such a source is enabled.</summary>
    NeedsBrowser = 4,

    /// <summary>
    /// The listing shows only the chapters free to read right now, so chapters leave it on a schedule.
    /// A chapter dropped from this source's listing is never counted as delisted (<c>Chapter.DelistedAt</c>).
    /// </summary>
    FreeWindowListing = 8,

    /// <summary>
    /// The listing marks chapters still behind early access or a paywall (<see cref="SourceChapter.Locked"/>).
    /// The download path checks the listing before fetching pages, so such a chapter waits for its unlock
    /// or moves to another source instead of failing on an empty page list.
    /// </summary>
    ListsLockedChapters = 16,

    /// <summary>
    /// Every request needs an account the admin enters in Settings. Such a source implements
    /// <see cref="ILoginSource"/>, starts switched on only once its login is saved, and searches
    /// nothing without one.
    /// </summary>
    NeedsLogin = 32
}

/// <summary>
/// A search hit on the source site. <see cref="ExternalIds"/> is set only by sources whose search
/// response already carries tracker ids (MangaDex does); everything else leaves it null and answers
/// <see cref="ISource.GetExternalIdsAsync"/> instead.
/// </summary>
/// <param name="UserGenerated">
/// Self-published by a site's users (WEBTOON's CANVAS, Tapas community comics) rather than a catalogued release. Anyone can
/// call their comic anything, so a matching title says nothing about which work it is.
/// </param>
/// <param name="Author">The creator credit the search result shows, when it shows one.</param>
/// <param name="Language">
/// Set by sources where each language edition is its own series id (WEBTOON locales, MANGA Plus),
/// so auto-matching can skip an edition in a language nobody enabled.
/// </param>
public record SourceSeriesResult(
    string SourceSeriesId,
    string Title,
    string Url,
    string? CoverUrl = null,
    string? Description = null,
    IReadOnlyDictionary<string, string>? ExternalIds = null,
    bool UserGenerated = false,
    string? Author = null,
    string? Language = null);

/// <summary>Full series info as the source presents it.</summary>
/// <param name="Authors">Writers and artists the page credits, one name each; null when it names nobody.</param>
/// <param name="ExternalIds">
/// Tracker ids the detail response already carries. A source that needs another request for them answers
/// <see cref="ISource.GetExternalIdsAsync"/> instead.
/// </param>
public record SourceSeriesDetail(
    string SourceSeriesId,
    string Title,
    string Url,
    string? CoverUrl = null,
    string? Description = null,
    string? Status = null,
    IReadOnlyList<string>? Authors = null,
    IReadOnlyDictionary<string, string>? ExternalIds = null);

/// <summary>
/// A chapter as listed by the source.
/// </summary>
/// <param name="Group">
/// Scanlation group (or joint groups, "A, B") of the upload the source kept, when the source
/// publishes one. Null for sources that don't (most of them) or a chapter with none attached.
/// </param>
/// <param name="Locked">
/// The listing says the chapter is still behind early access or a paywall, so a download that
/// fails over does not pick it. <see cref="SourceCapabilities.ListsLockedChapters"/> is for a source whose
/// pages do not show the lock: with it every download asks the listing first.
/// </param>
/// <param name="PageCount">
/// Pages the listing itself reports for the chapter (MangaDex, Atsumaru), so nothing is fetched to
/// learn it. Null for a source whose listing does not say.
/// </param>
/// <param name="UnlockAt">
/// When a <see cref="Locked"/> chapter opens, when the listing says. Null for unknown or never.
/// </param>
public record SourceChapter(
    string SourceName,
    string SourceSeriesId,
    string SourceChapterId,
    string? NumberRaw,
    decimal? Number,
    int? Volume,
    string? Title,
    string Language,
    DateTime? ReleaseDate,
    string? Url = null,
    string? Group = null,
    bool Locked = false,
    int? PageCount = null,
    DateTimeOffset? UnlockAt = null);

/// <summary>
/// Resolved page list for a chapter. Dispose once the pages have been downloaded so any source that
/// staged captured files to disk can delete them even if only a subset was read or the run cancelled.
/// </summary>
public sealed record ChapterPages(IReadOnlyList<PageRequest> Pages) : IDisposable
{
    private Action? _onDispose;

    /// <summary>
    /// Names the exact upload these pages came from, for a source that can replace one under the same id.
    /// Pages cached from another one are dropped rather than resumed.
    /// </summary>
    public string? ContentId { get; init; }

    public ChapterPages(IReadOnlyList<PageRequest> Pages, Action? onDispose) : this(Pages) => _onDispose = onDispose;

    public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
}

/// <summary>
/// A single page image fetch. Headers carry Referer/User-Agent/cookie requirements
/// end-to-end to the downloader — never fetch a page URL without its headers.
/// XorKeyHex, when set, is a hex-encoded key the downloader XOR-decrypts the fetched bytes with (MangaPlus serves images this way).
/// Data, when set, is already-fetched bytes the downloader writes directly instead of
/// issuing an HTTP request — for a source whose CDN only accepts a real browser's
/// in-page image fetch (e.g. TopManhua, blocked when re-requested by a plain client),
/// so the bytes must be captured during that browser session, not re-fetched by URL.
/// Fetch, when set, produces the page's bytes when the downloader writes it: for a source that has
/// to fetch and descramble each page itself, or read a file already staged on disk. Set
/// SkipCooldown to true when Fetch only reads local staged bytes so it does not wait on a source
/// rate-limit cooldown.
/// </summary>
public record PageRequest(
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? XorKeyHex = null,
    byte[]? Data = null,
    Func<CancellationToken, Task<byte[]>>? Fetch = null,
    bool SkipCooldown = false);
