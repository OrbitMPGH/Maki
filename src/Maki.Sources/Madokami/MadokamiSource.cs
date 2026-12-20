using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
/// one archive in it. Each archive is downloaded whole and its pages staged on disk, since the site's
/// reader renders one page per request and the archive is the original.
/// </summary>
public class MadokamiSource(
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    ILogger<MadokamiSource> logger,
    string? stagingRoot = null) : ISource, ILoginSource
{
    public const string HttpClientName = "source-madokami";
    public const string SourceName = "madokami";

    /// <summary>A volume archive is a few hundred MB; anything past this is not one chapter.</summary>
    internal const long MaxArchiveBytes = 2L * 1024 * 1024 * 1024;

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
        if (path.Length == 0 || !IsSeriesPath(path))
        {
            return null;
        }

        // A pasted archive link names its folder.
        return IsArchive(path) ? path[..path.LastIndexOf('/')] : path;
    }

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
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var login = await RequireLoginAsync(ct);
        var listing = ParseListing(await GetStringAsync(EncodePath(sourceSeriesId), login, ct));
        var files = new List<ListedFile>(listing.Files);

        // The series folder comes first, so where a subfolder repeats a chapter the top-level file wins.
        foreach (var folder in listing.Folders.Where(f => f.Name.StartsWith('!')).Take(MaxSubfolders))
        {
            var sub = ParseListing(await GetStringAsync(EncodePath(folder.Path), login, ct));
            files.AddRange(sub.Files);
        }

        return SourceChapterList.Normalize(files.Select(f => ToChapter(sourceSeriesId, f)));
    }

    internal sealed record ListedFile(string Path, string Name, DateTime? Uploaded);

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

            files.Add(new ListedFile(path, name, cells.Length > 2 ? ParseTime(cells[2].TextContent) : null));
        }

        return new Listing(files, folders);
    }

    internal SourceChapter ToChapter(string sourceSeriesId, ListedFile file)
    {
        var parsed = ReleaseNameParser.ParseFileName(file.Name);
        var bare = Path.GetFileNameWithoutExtension(file.Name);
        string? title = null;
        if (parsed.IsVolume)
        {
            title = parsed.VolumeEnd is { } end && end != parsed.Volume
                ? $"Volumes {parsed.Volume}-{end}"
                : $"Volume {parsed.Volume}";
        }
        else if (!parsed.IsRecognized)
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
            Group: ReleaseTags.Group(parsed.Tags));
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var login = await RequireLoginAsync(ct);
        SweepStaleStaging();
        var directory = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var archive = Path.Combine(directory, "archive" + Path.GetExtension(chapter.SourceChapterId));
            await DownloadAsync(chapter.SourceChapterId, archive, login, ct);
            var pages = ExtractPages(archive, directory, ct);
            File.Delete(archive);
            if (pages.Count == 0)
            {
                throw new InvalidOperationException($"Madokami archive {chapter.SourceChapterId} holds no images");
            }

            var url = UrlFor(chapter.SourceChapterId);
            var requests = pages
                .Select(page => new PageRequest(
                    $"{url}#{Uri.EscapeDataString(page.Entry)}",
                    Fetch: token => File.ReadAllBytesAsync(page.Path, token),
                    SkipCooldown: true))
                .ToList();
            return new ChapterPages(requests, () => TryDeleteDirectory(directory));
        }
        catch
        {
            TryDeleteDirectory(directory);
            throw;
        }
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
        using var archive = ArchiveFactory.OpenArchive(archivePath);

        // A solid archive shares one window across entries, so it is walked once in stored order.
        if (archive.IsSolid)
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.Entry.IsDirectory || reader.Entry.Key is not { Length: > 0 } key || !CbzReader.IsImage(key))
                {
                    continue;
                }

                using var input = reader.OpenEntryStream();
                staged.Add(Stage(input, key, directory, staged.Count, ref expanded));
            }

            return staged.OrderBy(p => p.Entry, NaturalFileNameComparer.Instance).ToList();
        }

        foreach (var entry in archive.Entries
                     .Where(e => !e.IsDirectory && e.Key is { Length: > 0 } key && CbzReader.IsImage(key))
                     .OrderBy(e => e.Key, NaturalFileNameComparer.Instance))
        {
            ct.ThrowIfCancellationRequested();
            using var input = entry.OpenEntryStream();
            staged.Add(Stage(input, entry.Key!, directory, staged.Count, ref expanded));
        }

        return staged;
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

    private async Task DownloadAsync(string path, string target, MadokamiLogin login, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, EncodePath(path));
        request.Headers.Authorization = Basic(login);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSignedIn(response);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
        {
            throw new InvalidOperationException($"Madokami archive {path} is larger than {MaxArchiveBytes / (1024 * 1024)} MB");
        }

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(target);
        var buffer = new byte[128 * 1024];
        long written = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            written += read;
            if (written > MaxArchiveBytes)
            {
                throw new InvalidOperationException($"Madokami archive {path} is larger than {MaxArchiveBytes / (1024 * 1024)} MB");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private async Task<IDocument> GetDocumentAsync(string path, CancellationToken ct)
    {
        var login = await RequireLoginAsync(ct);
        return await Parser.ParseDocumentAsync(await GetStringAsync(EncodePath(path), login, ct), ct);
    }

    private async Task<string> GetStringAsync(string relative, MadokamiLogin login, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relative);
        request.Headers.Authorization = Basic(login);
        using var response = await Client.SendAsync(request, ct);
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
