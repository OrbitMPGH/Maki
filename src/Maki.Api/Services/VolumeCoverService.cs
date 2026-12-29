using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Core.Download;
using Maki.Core.Http.Proxy;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Sources;
using Maki.Metadata.MangaBaka;

namespace Maki.Api.Services;

/// <summary>The series as each site knows it, null where Maki has no id for it.</summary>
public readonly record struct VolumeCoverIds(int? MangaBaka, string? MangaDex);

/// <param name="Site">Whose list names the cover.</param>
public readonly record struct VolumeCover(string Site, string File);

/// <summary>
/// The covers of a series' volumes for the shelf on its page: the first page of a volume's own file, else
/// what MangaBaka or MangaDex has. A site's list is asked for once, when somebody opens a shelf that needs
/// it, and kept for <see cref="ListAge"/>; a picture is made or fetched when a card first comes into view.
/// Only an address built from a stored list is ever requested, and nothing about the reader or the library
/// goes out beyond the series' own id at that site.
/// </summary>
public sealed class VolumeCoverService(
    AppPaths paths,
    SourceRegistry sources,
    SourceAvailability availability,
    ISourceProxyResolver proxies,
    MangaBakaVolumeCovers mangaBaka,
    CoverFetcher fetcher,
    ReaderArchiveCache archives,
    ILogger<VolumeCoverService> logger)
{
    internal const string MangaBaka = "mangabaka";
    internal const string MangaDex = "mangadex";
    private const int CoverWidth = 320;
    private const int MaxCoverBytes = 2 * 1024 * 1024;

    /// <summary>25 to 60 KB a cover, so some three thousand volumes.</summary>
    internal const long MaxBytes = 150L * 1024 * 1024;

    internal static readonly TimeSpan ListAge = TimeSpan.FromDays(30);

    /// <summary>How soon the list is asked for again for a volume it does not name.</summary>
    internal static readonly TimeSpan NewVolumeAge = TimeSpan.FromDays(1);

    /// <summary>How long a failed list or picture is left alone.</summary>
    internal static readonly TimeSpan FailureRest = TimeSpan.FromHours(1);

    internal static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(20);

    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    private readonly ConcurrentDictionary<string, DateTime> resting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<StoredList?>>> asking = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> notUpright = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim pictures = new(3);

    /// <param name="Id">The series there, in the one form its folder and its addresses use.</param>
    private sealed record Site(string Name, string Id, IVolumeCoverSource Source)
    {
        public string Key => $"{Name}-{Id}";
    }

    /// <summary>MangaBaka first: every matched series has an id there, and its details come from there already.</summary>
    private IEnumerable<Site> SitesOf(VolumeCoverIds ids)
    {
        if (ids.MangaBaka is { } number)
        {
            yield return new Site(MangaBaka, number.ToString(CultureInfo.InvariantCulture), mangaBaka);
        }

        if (Guid.TryParse(ids.MangaDex, out var id) && sources.Find(MangaDex) is IVolumeCoverSource mangaDex)
        {
            yield return new Site(MangaDex, id.ToString("D"), mangaDex);
        }
    }

    /// <summary>MangaDex can be switched off as a source; MangaBaka is what the series was added from.</summary>
    private async ValueTask<bool> MayAskAsync(Site site, CancellationToken ct) =>
        site.Name != MangaDex || await availability.IsEnabledAsync(MangaDex, ct);

    internal sealed record StoredList(DateTime AskedAt, IReadOnlyList<SourceVolumeCover> Covers);

    /// <summary>The volume as the address and the shelf write it: "5", "12.5". Null for anything that is no number.</summary>
    public static string? VolumeKey(string? volume) =>
        decimal.TryParse(volume, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && number < 100_000
            ? number.ToString("0.####", CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// The cover of each volume, one edition for the whole shelf (<see cref="Choose"/>). MangaDex is asked only
    /// when MangaBaka has no edition with all of them. Empty when neither has anything or answers.
    /// </summary>
    /// <param name="volumes">All of the shelf's, also for one cover: they tell which edition counts its volumes the same way.</param>
    public async Task<IReadOnlyDictionary<string, VolumeCover>> ForShelfAsync(
        VolumeCoverIds ids, IReadOnlyCollection<string> volumes, string language, CancellationToken ct)
    {
        var covers = new List<(string Site, SourceVolumeCover Cover)>();
        foreach (var site in SitesOf(ids))
        {
            if (volumes.Count == 0 || HasWholeEdition(covers, volumes))
            {
                break;
            }

            var stored = await ReadListAsync(site, ct);
            var list = NeedsAsking(stored, volumes) && await MayAskAsync(site, ct)
                ? await AskAsync(site, ct) ?? stored
                : stored;
            covers.AddRange(list?.Covers.Select(c => (site.Name, c)) ?? []);
        }

        return Choose(covers, volumes, language);
    }

    private static bool HasWholeEdition(List<(string Site, SourceVolumeCover Cover)> covers, IReadOnlyCollection<string> volumes) =>
        covers.GroupBy(c => c.Cover.Language, StringComparer.OrdinalIgnoreCase)
            .Any(edition => !volumes.Except(edition.Select(c => c.Cover.Volume)).Any());

    private bool NeedsAsking(StoredList? stored, IReadOnlyCollection<string> volumes)
    {
        if (stored is null)
        {
            return true;
        }

        var age = Now() - stored.AskedAt;
        return age > ListAge
            || (age > NewVolumeAge && volumes.Except(stored.Covers.Select(c => c.Volume)).Any());
    }

    /// <summary>
    /// The reader's language when it covers as many of the volumes as any edition does, else the edition that
    /// covers the most, which is the original one for nearly every series. What is missing there comes from
    /// the next best, so a shelf is one row of spines with a gap filled in. An edition is one language, from
    /// both sites together. One that ends far earlier than the original is left out: it is mostly a two or
    /// three in one, where volume 4 is what the shelf calls volumes 7 and 8.
    /// </summary>
    internal static Dictionary<string, VolumeCover> Choose(
        IReadOnlyList<(string Site, SourceVolumeCover Cover)> covers, IReadOnlyCollection<string> volumes, string language)
    {
        var editions = covers
            .GroupBy(c => c.Cover.Language, StringComparer.OrdinalIgnoreCase)
            .Select(g => (
                Language: g.Key,
                Original: Array.IndexOf(OriginalLanguages, g.Key.ToLowerInvariant()) is var at && at < 0 ? int.MaxValue : at,
                Count: g.Count(),
                Last: g.Max(c => decimal.Parse(c.Cover.Volume, CultureInfo.InvariantCulture)),
                Files: g.Where(c => volumes.Contains(c.Cover.Volume)).GroupBy(c => c.Cover.Volume)
                    .ToDictionary(v => v.Key, v => new VolumeCover(v.First().Site, v.First().Cover.FileName))))
            .OrderBy(e => e.Original == int.MaxValue)
            .ThenByDescending(e => e.Count)
            .ToList();
        var last = editions.Count > 0 ? editions[0].Last : 0;
        var chosen = new Dictionary<string, VolumeCover>();
        foreach (var edition in editions
                     .Where(e => e.Last >= last * SameNumbering)
                     .OrderByDescending(e => e.Files.Count)
                     .ThenByDescending(e => string.Equals(e.Language, language, StringComparison.OrdinalIgnoreCase))
                     .ThenBy(e => e.Original)
                     .ThenBy(e => e.Language, StringComparer.Ordinal))
        {
            foreach (var (volume, file) in edition.Files)
            {
                chosen.TryAdd(volume, file);
            }
        }

        return chosen;
    }

    /// <summary>How far an edition has to reach, against the original one, to be counted the same way.</summary>
    private const decimal SameNumbering = 0.6m;

    private static readonly string[] OriginalLanguages = ["ja", "ko", "zh", "zh-hk"];

    /// <summary>
    /// The first page of a volume's own file, which is its cover: of 721 volume files checked, 710 began with
    /// an upright cover and the other 11 with the whole jacket laid flat. Null for such a wide page, a long
    /// strip and a page that can't be read. The file does not count as being read.
    /// </summary>
    public async Task<string?> FromFileAsync(ReaderService.PageSlice slice, CancellationToken ct)
    {
        var path = Path.Combine(paths.VolumeCoverDir, "files", $"{slice.ChapterFileId}-{slice.ArchiveVersion}.jpg");
        if (ReaderPageCache.Hit(path))
        {
            return path;
        }

        return notUpright.ContainsKey(path) || Resting(path)
            ? null
            : await ReaderPageCache.SingleFlightAsync(path, token => RenderAsync(slice, path, token), ct);
    }

    private async Task<string?> RenderAsync(ReaderService.PageSlice slice, string path, CancellationToken ct)
    {
        await pictures.WaitAsync(ct);
        try
        {
            if (File.Exists(path))
            {
                return path;
            }

            await using var page = await archives.OpenPageUnmarkedAsync(slice.ArchivePath, slice.Pages[0], ct);
            if (page is null)
            {
                Rest(path);
                return null;
            }

            var bytes = await ImageWorkGate.RunAsync(
                () => Task.FromResult(ImageCodec.JpegThumbnail(page, CoverWidth, 85, enlarge: false)), ct);
            if (ImageCodec.TryShape(bytes) is not var (width, height, _) || (double)width / height is < 0.5 or > 0.9)
            {
                notUpright[path] = true;
                return null;
            }

            await WriteAsync(path, bytes, ct);
            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Could not make a volume cover from {Path}", slice.ArchivePath);
            Rest(path);
            return null;
        }
        finally
        {
            pictures.Release();
        }
    }

    /// <summary>
    /// The picture on disk, fetched the first time. Null when the stored list does not name this file for
    /// this volume, so the address never carries anywhere else, or when the site is off or does not answer.
    /// </summary>
    public async Task<string?> PictureAsync(VolumeCoverIds ids, string volume, VolumeCover cover, CancellationToken ct)
    {
        if (SitesOf(ids).FirstOrDefault(s => s.Name == cover.Site) is not { } site || VolumeKey(volume) is not { } wanted)
        {
            return null;
        }

        if (await ReadListAsync(site, ct) is not { } list || !list.Covers.Any(c => c.Volume == wanted && c.FileName == cover.File)
            || site.Source.VolumeCoverUrl(site.Id, cover.File) is not { } address)
        {
            return null;
        }

        var path = Path.Combine(FolderOf(site), Path.GetFileNameWithoutExtension(cover.File) + ".jpg");
        if (ReaderPageCache.Hit(path))
        {
            return path;
        }

        if (Resting(path) || !await MayAskAsync(site, ct))
        {
            return null;
        }

        return await ReaderPageCache.SingleFlightAsync(path, token => FetchAsync(site, address, path, token), ct);
    }

    private async Task<string?> FetchAsync(Site site, Uri address, string path, CancellationToken ct)
    {
        await pictures.WaitAsync(ct);
        try
        {
            if (File.Exists(path))
            {
                return path;
            }

            if (Resting(PicturesOf(site)))
            {
                return null;
            }

            var mangaDex = site.Name == MangaDex;
            var route = mangaDex ? await proxies.ResolveAsync(MangaDex, ct) : null;
            var result = await fetcher.FetchAsync(
                address, hop => hop.Scheme == Uri.UriSchemeHttps && hop.Host == address.Host, MaxCoverBytes,
                mangaDex ? new Uri("https://mangadex.org/") : null, ct, route);
            if (result.Outcome != CoverFetcher.Outcome.Fetched)
            {
                // A refusal or an outage counts for every picture; a missing file only for itself.
                Rest(result.Status is 404 or 410 ? path : PicturesOf(site));
                return null;
            }

            var bytes = result.Bytes!;
            if (!Controllers.MediaCoverController.IsAcceptableImage(bytes))
            {
                Rest(path);
                return null;
            }

            if (ImageValidator.SniffMediaType(bytes.AsSpan(0, Math.Min(bytes.Length, 32))) != "image/jpeg")
            {
                bytes = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(ImageCodec.JpegThumbnail(bytes, CoverWidth, 85, enlarge: false)), ct);
            }

            await WriteAsync(path, bytes, ct);
            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Could not fetch a volume cover");
            Rest(path);
            return null;
        }
        finally
        {
            pictures.Release();
        }
    }

    private static string PicturesOf(Site site) => $"{site.Name} pictures";

    /// <summary>One question per title at a time. It outlives the page that asked, so leaving early still fills the shelf.</summary>
    private async Task<StoredList?> AskAsync(Site site, CancellationToken ct)
    {
        if (Resting(site.Key))
        {
            return null;
        }

        var question = asking.GetOrAdd(site.Key, _ => new Lazy<Task<StoredList?>>(() => AskSiteAsync(site)));
        return await question.Value.WaitAsync(ct);
    }

    private async Task<StoredList?> AskSiteAsync(Site site)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ListTimeout);
            var covers = await site.Source.ListVolumeCoversAsync(site.Id, timeout.Token);
            var list = new StoredList(Now(),
            [
                .. covers.Where(c => site.Source.VolumeCoverUrl(site.Id, c.FileName) is not null)
                    .Select(c => (Cover: c, Volume: VolumeKey(c.Volume)))
                    .Where(c => c.Volume is not null)
                    .Select(c => c.Cover with { Volume = c.Volume! }),
            ]);
            await WriteAsync(ListPath(site), JsonSerializer.SerializeToUtf8Bytes(list), CancellationToken.None);
            return list;
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "{Site} did not give the volume covers of {Id}", site.Name, site.Id);
            Rest(site.Key);
            return null;
        }
        finally
        {
            asking.TryRemove(site.Key, out _);
        }
    }

    private bool Resting(string key)
    {
        if (!resting.TryGetValue(key, out var until))
        {
            return false;
        }

        if (until > Now())
        {
            return true;
        }

        resting.TryRemove(key, out _);
        return false;
    }

    private void Rest(string key) => resting[key] = Now() + FailureRest;

    private string FolderOf(Site site) => Path.Combine(paths.VolumeCoverDir, site.Key);

    private string ListPath(Site site) => Path.Combine(FolderOf(site), "list.json");

    private async Task<StoredList?> ReadListAsync(Site site, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<StoredList>(await File.ReadAllBytesAsync(ListPath(site), ct));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static async Task WriteAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>
    /// Keeps the folder under <see cref="MaxBytes"/>, the covers looked at longest ago first, and drops the
    /// lists nobody opened in three list lifetimes.
    /// </summary>
    internal static void Sweep(AppPaths paths, long maxBytes = MaxBytes)
    {
        if (!Directory.Exists(paths.VolumeCoverDir))
        {
            return;
        }

        ReaderPageCache.Trim(paths.VolumeCoverDir, maxBytes);
        var stale = DateTime.UtcNow - 3 * ListAge;
        foreach (var folder in Directory.EnumerateDirectories(paths.VolumeCoverDir))
        {
            try
            {
                if (Directory.EnumerateFiles(folder).All(f => File.GetLastWriteTimeUtc(f) < stale))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
