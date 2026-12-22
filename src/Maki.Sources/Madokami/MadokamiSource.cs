using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Maki.Core.Configuration;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;

namespace Maki.Sources.Madokami;

/// <summary>
/// Madokami, a directory listing of archives behind HTTP Basic auth. The series id is the decoded
/// directory path ("Manga/A/AI/AISH/Aishiteru Game wo Owarasetai"), a chapter id the decoded path of
/// one archive in it. A download takes the archive whole and stages its pages on disk; a sample of a
/// few pages, or a page count, comes from the site's reader, which serves the archive's own images.
/// </summary>
public partial class MadokamiSource(
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    ILogger<MadokamiSource> logger,
    string? stagingRoot = null) : ISource, ILoginSource, IPreviewPagesSource, IPageCountSource, IWebReleaseSource,
    IArchiveReleaseSource
{
    public const string HttpClientName = "source-madokami";

    /// <summary>Streams archives: no body buffering and no whole-request deadline, only <see cref="ArchiveIdleTimeout"/>.</summary>
    public const string ArchiveHttpClientName = "source-madokami-archive";

    /// <summary>The site's reader: keeps its own cookies and follows no redirect, so a lapsed session is seen.</summary>
    public const string ReaderHttpClientName = "source-madokami-reader";
    public const string SourceName = "madokami";

    /// <summary>A volume archive is a few hundred MB; anything past this is not one chapter.</summary>
    internal const long MaxArchiveBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>How long an archive download may go without receiving a byte.</summary>
    internal static readonly TimeSpan ArchiveIdleTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Entries of any kind, as <see cref="ArchiveHealthAnalyzer"/> allows for a library file.</summary>
    internal const int MaxArchiveEntries = 10_000;

    /// <summary>Folders like <c>!chapters</c> hold the rest of a series; read this many at most.</summary>
    internal const int MaxSubfolders = 6;

    private static readonly TimeSpan StaleStagingAge = TimeSpan.FromHours(6);

    internal static readonly string[] ArchiveExtensions = [".cbz", ".zip", ".cbr", ".rar", ".cb7", ".7z"];

    private static readonly HtmlParser Parser = new();

    private readonly string _stagingRoot = string.IsNullOrWhiteSpace(stagingRoot)
        ? Path.Combine(Path.GetTempPath(), "maki-madokami")
        : stagingRoot;

    public string Name => SourceName;
    public string DisplayName => "Madokami";
    public string BaseUrl => "https://manga.madokami.al";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsLogin;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    // File times are upload times, and older series were bulk-uploaded long after release.
    public bool ReleaseDatesAreReliable => false;

    // A chapter id is a path, so a re-upload under the same name keeps it.
    public bool ReplacesUploadsInPlace => true;

    public IReadOnlyList<string> SupportedLanguages => ["en", "ja"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var host = new Uri(BaseUrl).Host;
        if (!url.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = Uri.UnescapeDataString(url.AbsolutePath).Trim('/');
        // A pasted archive link names its folder, and a "!chapters" folder belongs to its series.
        if (IsArchive(path))
        {
            path = Parent(path);
        }

        if (path.Length > 0 && path[(path.LastIndexOf('/') + 1)..].StartsWith('!'))
        {
            path = Parent(path);
        }

        return IsSafePath(path) && IsSeriesPath(path) ? path : null;
    }

    private static string Parent(string path) => path.LastIndexOf('/') is var slash and > 0 ? path[..slash] : "";

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        // Without a login every request is a 401. Search runs across every enabled source, so it
        // stays quiet rather than failing each one.
        if (await LoadLoginAsync(ct) is not { } login)
        {
            return [];
        }

        var html = await GetStringAsync($"search?q={Uri.EscapeDataString(title)}", login, ct);
        return ParseSearch(html);
    }

    internal IReadOnlyList<SourceSeriesResult> ParseSearch(string html)
    {
        var doc = Parser.ParseDocument(html);
        var results = new List<SourceSeriesResult>();
        foreach (var link in doc.QuerySelectorAll("div.container table tbody tr td a[href]"))
        {
            var path = Uri.UnescapeDataString(link.GetAttribute("href")!).Trim('/');
            if (!IsSeriesPath(path) || IsArchive(path))
            {
                continue;
            }

            var last = path[(path.LastIndexOf('/') + 1)..];
            // A "!scanlation" subfolder is read with its series; on its own it has no title.
            if (last.StartsWith('!'))
            {
                continue;
            }

            results.Add(new SourceSeriesResult(path, last, UrlFor(path), Language: LanguageOf(path)));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(sourceSeriesId, ct);
        var info = doc.QuerySelector("div.manga-info");
        var title = info?.QuerySelector("[itemprop=name]")?.TextContent.Trim();
        if (string.IsNullOrEmpty(title))
        {
            title = sourceSeriesId[(sourceSeriesId.LastIndexOf('/') + 1)..];
        }

        var cover = info?.QuerySelector("img[itemprop=image]")?.GetAttribute("src");
        var status = info?.QuerySelector("span.scanstatus")?.TextContent.Trim() is { } scanned &&
                     scanned.Equals("Yes", StringComparison.OrdinalIgnoreCase)
            ? "Completed"
            : null;
        return new SourceSeriesDetail(sourceSeriesId, title, UrlFor(sourceSeriesId), Absolute(cover), Status: status);
    }

    /// <summary>The series panel links its MangaUpdates entry.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(sourceSeriesId, ct);
        var links = doc.QuerySelectorAll("div.manga-info a[href]")
            .Select(a => a.GetAttribute("href"))
            .Where(href => href != null && href.StartsWith("http", StringComparison.OrdinalIgnoreCase));
        return SourceExternalIds.FromUrls(links);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) =>
        (await ListWithReleasesAsync(sourceSeriesId, languageFilter, ct)).Chapters;

    public async Task<ChapterListing> ListWithReleasesAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var series = RequireSeriesPath(sourceSeriesId);
        var login = await RequireLoginAsync(ct);
        var listing = ParseListing(await GetStringAsync(EncodePath(series), login, ct));
        var files = new List<ListedFile>(listing.Files);

        // The series folder comes first, so where a subfolder repeats a chapter the top-level file wins,
        // unless only the other one is the web release.
        var folders = listing.Folders
            .Where(f => f.Name.StartsWith('!') && f.Path.StartsWith(series + "/", StringComparison.Ordinal) && IsSafePath(f.Path))
            .ToList();
        foreach (var folder in folders.Take(MaxSubfolders))
        {
            var sub = ParseListing(await GetStringAsync(EncodePath(folder.Path), login, ct));
            files.AddRange(sub.Files);
        }

        var chapters = SourceChapterList.Normalize(files.Select(f => ToChapter(sourceSeriesId, f)),
            same => same.FirstOrDefault(c => IsWebRelease(c.SourceChapterId)) ?? same.First());
        // Normalize keeps "004" and "v01 c004" apart, yet sync files both under one chapter and takes the first.
        var web = chapters.Where(c => IsWebRelease(c.SourceChapterId)).ToLookup(c => (c.Number, c.Language));
        chapters = [.. chapters.Where(c => IsWebRelease(c.SourceChapterId) || c.Number is null ||
            !web[(c.Number, c.Language)].Any(w => w.Volume is null || c.Volume is null))];
        // A page with no table at all parses as an empty folder, so an empty listing proves nothing gone.
        return new ChapterListing(chapters, Complete: true, Releases: new ReleaseListing(
            [.. files.Select(ToRelease).OfType<SourceReleaseFile>().DistinctBy(f => f.Path, StringComparer.Ordinal)],
            Complete: files.Count > 0 && folders.Count <= MaxSubfolders));
    }

    /// <summary>Past this a range is a typo rather than contents.</summary>
    private const int MaxNamedChapters = 2000;

    /// <summary>The archive as a release, or null when it holds a single chapter or says nothing.</summary>
    internal static SourceReleaseFile? ToRelease(ListedFile file)
    {
        var parsed = ReleaseNameParser.ParseFileName(file.Name);
        var volume = AsVolume(parsed);
        var range = parsed is { Number: { } first, NumberEnd: { } last } && last - first >= 1 ? (first, last) : ((decimal, decimal)?)null;
        if (!volume.IsVolume && range is null)
        {
            return null;
        }

        return new SourceReleaseFile(file.Path, LanguageOf(file.Path), file.Size, file.Uploaded,
            volume.Volume, volume.VolumeEnd ?? volume.Volume, range is { } named ? Named(named.Item1, named.Item2) : []);
    }

    /// <summary>"c006-014.5" names 6, 7 … 14 and 14.5: the whole numbers, and the ends as written.</summary>
    private static IReadOnlyList<decimal> Named(decimal first, decimal last)
    {
        if (last - first > MaxNamedChapters)
        {
            return [];
        }

        var numbers = new SortedSet<decimal> { first, last };
        for (var n = decimal.Ceiling(first); n <= last; n++)
        {
            numbers.Add(n);
        }

        return [.. numbers];
    }

    public Task<IReadOnlyList<string>> ReadPageNamesAsync(string path, CancellationToken ct = default) =>
        ReaderEntriesAsync(RequireArchivePath(path), ct);

    /// <summary>
    /// A single chapter whose name says Digital, dig or web. Not under "!scanlation", where fan scans of a
    /// web raw carry the same tag ("Dandadan - c001 (web) [A pair of 2+].zip").
    /// </summary>
    public bool IsWebRelease(string sourceChapterId)
    {
        var segments = sourceChapterId.Split('/');
        if (segments[..^1].Any(s => s.StartsWith("!scan", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var parsed = ReleaseNameParser.ParseFileName(segments[^1]);
        return parsed.Number is { } number && !(parsed.NumberEnd - number >= 1) && ReleaseTags.IsWebRelease(parsed.Tags);
    }

    internal sealed record ListedFile(string Path, string Name, DateTime? Uploaded, long? Size = null);

    internal sealed record ListedFolder(string Path, string Name);

    internal sealed record Listing(IReadOnlyList<ListedFile> Files, IReadOnlyList<ListedFolder> Folders);

    internal static Listing ParseListing(string html)
    {
        var doc = Parser.ParseDocument(html);
        var files = new List<ListedFile>();
        var folders = new List<ListedFolder>();
        foreach (var row in doc.QuerySelectorAll("table#index-table > tbody > tr"))
        {
            var cells = row.QuerySelectorAll("td");
            var link = cells.FirstOrDefault()?.QuerySelector("a[href]");
            if (link is null)
            {
                continue;
            }

            var path = Uri.UnescapeDataString(link.GetAttribute("href")!).Trim('/');
            var text = link.TextContent.Trim();
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (text.EndsWith('/'))
            {
                folders.Add(new ListedFolder(path, name));
                continue;
            }

            if (!IsArchive(name))
            {
                continue;
            }

            files.Add(new ListedFile(path, name,
                cells.Length > 2 ? ParseTime(cells[2].TextContent) : null,
                cells.Length > 1 ? ParseSize(cells[1].TextContent) : null));
        }

        return new Listing(files, folders);
    }

    // Two digits at least: "(v2)" marks a second scan of the same chapters, not volume 2.
    [GeneratedRegex(@"^v(?:ol\.?\s*)?([0-9]{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeTag();

    /// <summary>
    /// "Title - c006-014x1 (v02) [dig] [Group].zip" is volume 2 under its chapter numbers. The parser reads
    /// the first of them, which would fetch the whole volume as chapter 6.
    /// </summary>
    private static ParsedReleaseFile AsVolume(ParsedReleaseFile parsed)
    {
        if (parsed is not { Number: { } first, NumberEnd: { } last } || last - first < 1)
        {
            return parsed;
        }

        var volume = parsed.Volume ?? parsed.Tags
            .Select(t => VolumeTag().Match(t))
            .Where(m => m.Success)
            .Select(m => (int?)int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .FirstOrDefault();
        return volume is null ? parsed : parsed with { Number = null, NumberEnd = null, Volume = volume };
    }

    internal SourceChapter ToChapter(string sourceSeriesId, ListedFile file)
    {
        var parsed = AsVolume(ReleaseNameParser.ParseFileName(file.Name));
        var bare = Path.GetFileNameWithoutExtension(file.Name);
        // A volume archive (a range files under its first volume) is a volume entry: no title, so
        // sync tells it apart by volume and it labels itself "Vol.N".
        string? title = null;
        if (!parsed.IsRecognized)
        {
            title = ReleaseNameParser.CleanFolderTitle(bare);
        }

        return new SourceChapter(
            Name,
            sourceSeriesId,
            file.Path,
            bare,
            parsed.Number,
            parsed.Volume,
            title,
            LanguageOf(file.Path),
            file.Uploaded,
            Url: UrlFor(file.Path),
            Group: ReleaseTags.Group(parsed.Tags),
            WholeVolume: parsed.IsVolume);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        RequireArchivePath(chapter.SourceChapterId);
        var login = await RequireLoginAsync(ct);
        SweepStaleStaging();
        var directory = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var archive = Path.Combine(directory, "archive" + Path.GetExtension(chapter.SourceChapterId));
            var contentId = await DownloadAsync(chapter.SourceChapterId, archive, login, ct);
            var pages = ExtractPages(archive, directory, ct);
            File.Delete(archive);
            if (pages.Count == 0)
            {
                throw new InvalidOperationException($"Madokami archive {chapter.SourceChapterId} holds no images");
            }

            // The downloader names each page by the extension its URL path ends in.
            var url = UrlFor(chapter.SourceChapterId);
            var requests = pages
                .Select(page => new PageRequest(
                    $"{url}/{Path.GetFileName(page.Path)}",
                    Fetch: token => File.ReadAllBytesAsync(page.Path, token),
                    SkipCooldown: true))
                .ToList();
            return new ChapterPages(requests, () => TryDeleteDirectory(directory)) { ContentId = contentId };
        }
        catch
        {
            TryDeleteDirectory(directory);
            throw;
        }
    }

    /// <summary>
    /// The same pages <see cref="GetPagesAsync"/> stages, each fetched on its own when it is read. There is no
    /// falling back to the archive: a sample is not worth hundreds of MB, so a reader that cannot open it fails.
    /// </summary>
    public async Task<ChapterPages> GetPreviewPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var path = RequireArchivePath(chapter.SourceChapterId);
        var entries = await ReaderEntriesAsync(path, ct);
        // The downloader names each page by the extension its URL path ends in.
        var url = UrlFor(path);
        return new ChapterPages([.. entries.Select((entry, i) => new PageRequest(
            $"{url}/{i.ToString("D5", CultureInfo.InvariantCulture)}{Path.GetExtension(entry).ToLowerInvariant()}",
            Fetch: token => ReaderImageAsync(path, entry, token)))]);
    }

    public async Task<int> CountPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
        (await ReaderEntriesAsync(RequireArchivePath(chapter.SourceChapterId), ct)).Count;

    private static string RequireArchivePath(string path) =>
        IsSafePath(path) && IsArchive(path) ? path : throw new ArgumentException($"Not a Madokami archive path: {path}");

    /// <summary>The archive's image entries in reading order, as the reader page lists them.</summary>
    private async Task<IReadOnlyList<string>> ReaderEntriesAsync(string path, CancellationToken ct)
    {
        // The reader takes the whole path as one segment, so its slashes are encoded twice.
        var html = Encoding.UTF8.GetString(await GetFromReaderAsync(
            $"reader/{Uri.EscapeDataString(Uri.EscapeDataString("/" + path))}", ct));
        var json = Parser.ParseDocument(html).QuerySelector("#reader")?.GetAttribute("data-files")
                   ?? throw new InvalidOperationException($"Madokami's reader page for {path} has no page list");
        List<string>? files;
        try
        {
            files = JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Madokami's reader listed {path} in a form Maki cannot read", ex);
        }

        var entries = (files ?? []).Where(CbzReader.IsImage).Order(NaturalFileNameComparer.Instance).ToList();
        return entries.Count switch
        {
            0 => throw new ReleaseUnreadableException($"Madokami's reader lists no pages for {path}"),
            > ArchiveHealthAnalyzer.MaxPages =>
                throw new ReleaseUnreadableException($"Madokami archive has more than {ArchiveHealthAnalyzer.MaxPages} pages"),
            _ => entries
        };
    }

    private Task<byte[]> ReaderImageAsync(string path, string entry, CancellationToken ct) =>
        GetFromReaderAsync($"reader/image?path={Uri.EscapeDataString("/" + path)}&file={Uri.EscapeDataString(entry)}", ct);

    /// <summary>The cookies a signed-in visit to /login handed out, for the login they belong to.</summary>
    private sealed record ReaderSession(MadokamiLogin Login, CookieContainer Cookies);

    private readonly SemaphoreSlim _signingIn = new(1, 1);
    private ReaderSession? _readerSession;

    /// <summary>
    /// The reader ignores Basic auth on its own and wants the session /login starts. One that lapsed
    /// redirects to /login, so it is replaced once and the request sent again.
    /// </summary>
    private async Task<byte[]> GetFromReaderAsync(string relative, CancellationToken ct)
    {
        var login = await RequireLoginAsync(ct);
        ReaderSession? lapsed = null;
        while (true)
        {
            var session = await ReaderSessionAsync(login, lapsed, ct);
            using var response = await SendToReaderAsync(relative, session, ct);
            if ((int)response.StatusCode is < 300 or >= 400)
            {
                EnsureSignedIn(response);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(ct);
            }

            if (lapsed is not null)
            {
                throw new HttpRequestException("Madokami's reader did not accept the session it was given", null, response.StatusCode);
            }

            lapsed = session;
        }
    }

    private async Task<ReaderSession> ReaderSessionAsync(MadokamiLogin login, ReaderSession? lapsed, CancellationToken ct)
    {
        await _signingIn.WaitAsync(ct);
        try
        {
            // Another page may have replaced the lapsed session while this one waited.
            if (_readerSession is { } current && current.Login == login && !ReferenceEquals(current, lapsed))
            {
                return current;
            }

            var session = new ReaderSession(login, new CookieContainer());
            using var response = await SendToReaderAsync("login", session, ct);
            EnsureSignedIn(response);
            if ((int)response.StatusCode >= 400)
            {
                response.EnsureSuccessStatusCode();
            }

            if (session.Cookies.Count == 0)
            {
                throw new HttpRequestException("Madokami's reader started no session", null, response.StatusCode);
            }

            _readerSession = session;
            return session;
        }
        finally
        {
            _signingIn.Release();
        }
    }

    private async Task<HttpResponseMessage> SendToReaderAsync(string relative, ReaderSession session, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(ReaderHttpClientName);
        var uri = OnSite(client, relative);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = Basic(session.Login);
        if (session.Cookies.GetCookieHeader(uri) is { Length: > 0 } cookies)
        {
            request.Headers.Add("Cookie", cookies);
        }

        var response = await client.SendAsync(request, ct);
        if (response.Headers.TryGetValues("Set-Cookie", out var set))
        {
            foreach (var cookie in set)
            {
                session.Cookies.SetCookies(uri, cookie);
            }
        }

        return response;
    }

    /// <summary>Signs in with the given login; for the settings card's Test button.</summary>
    public async Task<HttpStatusCode> TestLoginAsync(string username, string password, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "Manga");
        request.Headers.Authorization = Basic(new MadokamiLogin(username, password));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.StatusCode;
    }

    internal sealed record StagedPage(string Entry, string Path);

    /// <summary>
    /// Image entries in reading order, each written to its own file in <paramref name="directory"/>.
    /// SharpCompress reads the format off the bytes, so a RAR uploaded under a ".cbz" name opens too.
    /// Expansion is capped as for any other untrusted archive.
    /// </summary>
    internal static List<StagedPage> ExtractPages(string archivePath, string directory, CancellationToken ct)
    {
        var staged = new List<StagedPage>();
        long expanded = 0;
        var entries = 0;
        using var archive = ArchiveFactory.OpenArchive(archivePath);

        // A solid archive shares one window across entries, so it is walked once in stored order.
        if (archive.IsSolid)
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                CountEntry(ref entries, staged.Count);
                if (reader.Entry.IsDirectory || reader.Entry.Key is not { Length: > 0 } key || !CbzReader.IsImage(key))
                {
                    // Skipping an entry of a solid archive still decompresses it.
                    expanded += Math.Max(0, reader.Entry.Size);
                    if (expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
                    {
                        throw new InvalidDataException("Madokami archive expands past the size limit");
                    }

                    continue;
                }

                using var input = reader.OpenEntryStream();
                staged.Add(Stage(input, key, directory, staged.Count, ref expanded));
            }

            return staged.OrderBy(p => p.Entry, NaturalFileNameComparer.Instance).ToList();
        }

        if (archive.Entries.Count() > MaxArchiveEntries)
        {
            throw new InvalidDataException($"Madokami archive has more than {MaxArchiveEntries} entries");
        }

        foreach (var entry in archive.Entries
                     .Where(e => !e.IsDirectory && e.Key is { Length: > 0 } key && CbzReader.IsImage(key))
                     .OrderBy(e => e.Key, NaturalFileNameComparer.Instance))
        {
            ct.ThrowIfCancellationRequested();
            if (staged.Count >= ArchiveHealthAnalyzer.MaxPages)
            {
                throw new InvalidDataException($"Madokami archive has more than {ArchiveHealthAnalyzer.MaxPages} pages");
            }

            using var input = entry.OpenEntryStream();
            staged.Add(Stage(input, entry.Key!, directory, staged.Count, ref expanded));
        }

        return staged;
    }

    private static void CountEntry(ref int entries, int pages)
    {
        if (++entries > MaxArchiveEntries || pages >= ArchiveHealthAnalyzer.MaxPages)
        {
            throw new InvalidDataException("Madokami archive has more entries or pages than allowed");
        }
    }

    private static StagedPage Stage(Stream input, string entry, string directory, int index, ref long expanded)
    {
        var target = StagedPath(directory, index, entry);
        using var output = File.Create(target);
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            copied += read;
            expanded += read;
            if (copied > ArchiveHealthAnalyzer.MaxEntryBytes || expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
            {
                throw new InvalidDataException($"Madokami archive page {entry} expands past the size limit");
            }

            output.Write(buffer, 0, read);
        }

        return new StagedPage(entry, target);
    }

    // Entry names come from the archive, so they never become a path of their own.
    private static string StagedPath(string directory, int index, string entry) =>
        Path.Combine(directory, index.ToString("D5", CultureInfo.InvariantCulture) + Path.GetExtension(entry).ToLowerInvariant());

    /// <returns>The archive's SHA-256.</returns>
    private async Task<string> DownloadAsync(string path, string target, MadokamiLogin login, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(ArchiveHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, OnSite(client, EncodePath(path)));
        request.Headers.Authorization = Basic(login);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSignedIn(response);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
        {
            throw new InvalidOperationException($"Madokami archive {path} is larger than {MaxArchiveBytes / (1024 * 1024)} MB");
        }

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(idle.Token);
            await using var output = File.Create(target);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long written = 0;
            while (true)
            {
                idle.CancelAfter(ArchiveIdleTimeout);
                var read = await input.ReadAsync(buffer, idle.Token);
                if (read == 0)
                {
                    return Convert.ToHexString(hash.GetHashAndReset());
                }

                hash.AppendData(buffer, 0, read);
                written += read;
                if (written > MaxArchiveBytes)
                {
                    throw new InvalidOperationException($"Madokami archive {path} is larger than {MaxArchiveBytes / (1024 * 1024)} MB");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), idle.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"Madokami stopped sending archive {path}");
        }
    }

    private async Task<IDocument> GetDocumentAsync(string path, CancellationToken ct)
    {
        var series = RequireSeriesPath(path);
        var login = await RequireLoginAsync(ct);
        return await Parser.ParseDocumentAsync(await GetStringAsync(EncodePath(series), login, ct), ct);
    }

    private async Task<string> GetStringAsync(string relative, MadokamiLogin login, CancellationToken ct)
    {
        var client = Client;
        using var request = new HttpRequestMessage(HttpMethod.Get, OnSite(client, relative));
        request.Headers.Authorization = Basic(login);
        using var response = await client.SendAsync(request, ct);
        EnsureSignedIn(response);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static void EnsureSignedIn(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new HttpRequestException(
                "Madokami refused the username and password set in Settings", null, HttpStatusCode.Unauthorized);
        }
    }

    internal sealed record MadokamiLogin(string Username, string Password);

    private async Task<MadokamiLogin?> LoadLoginAsync(CancellationToken ct)
    {
        var username = await settings.GetAsync(SettingKeys.MadokamiUsername, ct);
        var password = await settings.GetAsync(SettingKeys.MadokamiPassword, ct);
        return string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)
            ? null
            : new MadokamiLogin(username.Trim(), password);
    }

    public async Task<bool> HasLoginAsync(CancellationToken ct = default) => await LoadLoginAsync(ct) is not null;

    private async Task<MadokamiLogin> RequireLoginAsync(CancellationToken ct) =>
        await LoadLoginAsync(ct)
        ?? throw new InvalidOperationException("Madokami needs a username and password in Settings > Downloads");

    private static AuthenticationHeaderValue Basic(MadokamiLogin login) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login.Username}:{login.Password}")));

    /// <summary>Raws hold the Japanese originals; everything else on the site is English.</summary>
    internal static string LanguageOf(string path) =>
        path.StartsWith("Raws/", StringComparison.OrdinalIgnoreCase) ? "ja" : "en";

    /// <summary>
    /// A folder that can hold a series: under Manga or Raws, and not one of the
    /// <c>Manga/A/AB/ABSO</c> index levels the site files series under.
    /// </summary>
    internal static bool IsSeriesPath(string path)
    {
        var segments = path.Split('/');
        if (segments[0] is not ("Manga" or "Raws") || segments.Length < 2)
        {
            return false;
        }

        // Series under the letter index sit at Manga/A/AB/ABSO/Title; "Manga/Oneshots/..." and
        // "Manga/_Autouploads/..." are not indexed that way.
        return segments[0] != "Manga" || segments[1].Length != 1 || segments.Length >= 5;
    }

    private static bool IsArchive(string path) =>
        ArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A decoded path that names a folder or file on the site and nothing else: no empty, "." or ".."
    /// segment (so never "//host"), under Manga or Raws. Every request carries the login, and series
    /// ids can be typed in by anyone allowed to link a source.
    /// </summary>
    internal static bool IsSafePath(string path)
    {
        if (path.Length == 0 || path.Contains('\\'))
        {
            return false;
        }

        var segments = path.Split('/');
        return segments[0] is "Manga" or "Raws" &&
               segments.All(s => s.Length > 0 && s != "." && s != ".." && !s.Any(char.IsControl));
    }

    private static string RequireSeriesPath(string path) =>
        IsSafePath(path) && IsSeriesPath(path) ? path : throw new ArgumentException($"Not a Madokami series path: {path}");

    /// <summary>The absolute URI for <paramref name="relative"/>, refused unless it stays on the site.</summary>
    private static Uri OnSite(HttpClient client, string relative)
    {
        var baseAddress = client.BaseAddress ?? throw new InvalidOperationException("The Madokami client has no base address");
        var uri = new Uri(baseAddress, relative);
        if (!string.Equals(uri.Scheme, baseAddress.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, baseAddress.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != baseAddress.Port)
        {
            throw new ArgumentException($"Madokami request left the site: {relative}");
        }

        return uri;
    }

    internal static string EncodePath(string path) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private string UrlFor(string path) => $"{BaseUrl}/{EncodePath(path)}";

    private string? Absolute(string? src) =>
        string.IsNullOrWhiteSpace(src) ? null
        : Uri.TryCreate(new Uri(BaseUrl + "/"), src, out var uri) ? uri.ToString()
        : null;

    private static DateTime? ParseTime(string text) =>
        DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : null;

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)\s*([KMGT]?)B?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizePattern();

    private static long? ParseSize(string text)
    {
        var match = SizePattern().Match(text.Trim());
        if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount) || amount > 1_000_000_000_000m)
        {
            return null;
        }

        var power = "KMGT".IndexOf(match.Groups[2].Value.ToUpperInvariant(), StringComparison.Ordinal);
        var unit = match.Groups[2].Value.Length == 0 ? 1m : 1L << (10 * (power + 1));
        return amount * unit <= long.MaxValue ? (long)(amount * unit) : null;
    }

    private void SweepStaleStaging()
    {
        try
        {
            if (!Directory.Exists(_stagingRoot))
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(_stagingRoot))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > StaleStagingAge)
                {
                    TryDeleteDirectory(dir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not sweep Madokami staging under {Root}", _stagingRoot);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
