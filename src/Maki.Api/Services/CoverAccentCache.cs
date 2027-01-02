using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Maki.Api.Configuration;
using Maki.Core.Images;
using Maki.Core.Io;

namespace Maki.Api.Services;

/// <summary>What a cover lends the page before its picture is there: a <c>#rrggbb</c> accent and a ThumbHash.</summary>
public readonly record struct CoverTint(string? Accent, string? ThumbHash);

/// <summary>
/// The colour each cover lends to the chrome around it (<see cref="CoverAccent"/>) and the blur it
/// waits as (<see cref="ThumbHash"/>), computed once
/// per cover version and kept in memory. Keyed on the poster's write time, the same version the
/// cover URL's cache-buster follows, so a replaced cover gets a fresh colour and an unchanged one
/// never decodes twice. The known colours are also kept in <see cref="AppPaths.CoverAccentsPath"/>,
/// because after a restart Home waits for every cover on its first rows to be read and decoded.
/// </summary>
public class CoverAccentCache
{
    private readonly CoverService covers;
    private readonly ILogger<CoverAccentCache> logger;
    private readonly ConcurrentDictionary<int, (long Version, CoverTint Tint)> cache = new();
    private readonly ConcurrentDictionary<int, byte> queued = new();
    private readonly ConcurrentDictionary<int, byte> unread = new();
    private readonly Channel<int> pending = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
    private readonly string? savedPath;
    private readonly Lazy<bool> restored;
    private readonly Lock saving = new();
    private int workerStarted;
    private int saveQueued;

    public CoverAccentCache(CoverService covers, ILogger<CoverAccentCache> logger, AppPaths? paths = null)
    {
        this.covers = covers;
        this.logger = logger;
        savedPath = paths?.CoverAccentsPath;
        restored = new Lazy<bool>(Restore);
        covers.CoverDeleted += Remove;
    }

    /// <summary>One write for a burst of new colours, such as the first Library load after an import.</summary>
    internal TimeSpan SaveDelay { get; init; } = TimeSpan.FromSeconds(5);

    internal Task LastSave { get; private set; } = Task.CompletedTask;

    public void Remove(int seriesId)
    {
        _ = restored.Value;
        if (cache.TryRemove(seriesId, out _))
        {
            QueueSave();
        }
    }

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;

    /// <summary>
    /// The colour and blur if they are already known, without decoding anything. A cover not seen yet (or
    /// replaced since) is queued for one background worker and reads as its last known colour, or
    /// null, until then. For the library list, which would otherwise decode every cover on disk
    /// inside the first request after a restart; the next fetch picks the colours up.
    /// </summary>
    public CoverTint CachedTintFor(int seriesId)
    {
        var version = CoverVersionCache.Get(covers.CoverPathFor(seriesId));
        if (version is null)
        {
            return default;
        }

        _ = restored.Value;
        var known = cache.TryGetValue(seriesId, out var hit);
        if (!known || hit.Version != version || NeedsBlur(seriesId, hit.Tint))
        {
            QueueRead(seriesId);
        }

        return known ? hit.Tint : default;
    }

    public string? CachedAccentFor(int seriesId) => CachedTintFor(seriesId).Accent;

    /// <summary>A colour saved before blurs were kept. It stands until the background worker has read the cover again.</summary>
    private bool NeedsBlur(int seriesId, CoverTint tint) => tint.ThumbHash is null && !unread.ContainsKey(seriesId);

    private void QueueRead(int seriesId)
    {
        if (queued.TryAdd(seriesId, 0))
        {
            pending.Writer.TryWrite(seriesId);
            if (Interlocked.Exchange(ref workerStarted, 1) == 0)
            {
                _ = Task.Run(DrainAsync);
            }
        }
    }

    private async Task DrainAsync()
    {
        await foreach (var seriesId in pending.Reader.ReadAllAsync())
        {
            try
            {
                // A library-wide sweep on the first Library load after a restart, so the posters it
                // reads leave the page cache; a single lookup (AccentFor) keeps its pages.
                Read(seriesId, background: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogDebug(ex, "Could not work out the cover colour of series {SeriesId}", seriesId);
            }
            finally
            {
                queued.TryRemove(seriesId, out _);
            }
        }
    }

    /// <returns>A <c>#rrggbb</c> colour, or null when there is no cover or it has no hue to lend.</returns>
    public string? AccentFor(int seriesId) => TintFor(seriesId).Accent;

    /// <summary>The colour and blur, reading the cover here when it was never read before.</summary>
    public CoverTint TintFor(int seriesId) => Read(seriesId, background: false);

    private CoverTint Read(int seriesId, bool background)
    {
        var path = covers.CoverPathFor(seriesId);
        var version = CoverVersionCache.Get(path);
        if (version is null)
        {
            return default;
        }

        _ = restored.Value;
        if (cache.TryGetValue(seriesId, out var hit) && hit.Version == version)
        {
            if (!NeedsBlur(seriesId, hit.Tint))
            {
                return hit.Tint;
            }

            if (!background)
            {
                QueueRead(seriesId);
                return hit.Tint;
            }
        }

        CoverTint tint = default;
        var failed = false;
        try
        {
            var (accent, thumbHash) = CoverAccent.Read(File.ReadAllBytes(path));
            tint = new CoverTint(accent, thumbHash);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A cover that will not decode is a cosmetic loss here; the cover endpoint reports it.
            failed = true;
            logger.LogDebug(ex, "Could not read a colour from the cover of series {SeriesId}", seriesId);
        }
        finally
        {
            if (background)
            {
                DropCache(path);
            }
        }

        if (failed)
        {
            // Remembered for this run only: a share that was offline must not cost the cover its colour for good.
            // Marked before it is published, or a save in between would write it.
            unread[seriesId] = 0;
            tint = hit.Version == version ? hit.Tint : default;
            cache[seriesId] = (version.Value, tint);
        }
        else
        {
            cache[seriesId] = (version.Value, tint);
            Publish(seriesId, version.Value, tint);
            unread.TryRemove(seriesId, out _);
            QueueSave();
        }

        return tint;
    }

    /// <summary>
    /// Reads the saved file now rather than on the first question, so the first page after a restart
    /// already has its blurs, whichever page that is.
    /// </summary>
    public void Load() => _ = restored.Value;

    private void Publish(int seriesId, long version, CoverTint tint)
    {
        if (tint.ThumbHash is { } hash)
        {
            CoverVersionCache.SetBlur(covers.CoverPathFor(seriesId), version, hash.TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        }
    }

    private static string Header => string.Create(CultureInfo.InvariantCulture, $"maki-cover-accents {CoverAccent.Version}");

    /// <summary>The file from before blurs were kept. Its colours are still right.</summary>
    private const string ColoursOnlyHeader = "maki-cover-accents 1";

    private bool Restore()
    {
        if (savedPath is null)
        {
            return false;
        }

        try
        {
            using var lines = File.ReadLines(savedPath).GetEnumerator();
            if (!lines.MoveNext() || (lines.Current != Header && lines.Current != ColoursOnlyHeader))
            {
                return false;
            }

            while (lines.MoveNext())
            {
                var parts = lines.Current.Split(' ');
                if (parts is [var id, var version, var hex, .. var rest] && rest.Length <= 1
                    && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var seriesId)
                    && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                    && (hex == "-" || hex is ['#', ..] && hex.Length == 7))
                {
                    var tint = new CoverTint(hex == "-" ? null : hex, rest.FirstOrDefault());
                    if (cache.TryAdd(seriesId, (ticks, tint)))
                    {
                        Publish(seriesId, ticks, tint);
                    }
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "No saved cover colours to read");
            return false;
        }
    }

    private void QueueSave()
    {
        if (savedPath is not null && Interlocked.Exchange(ref saveQueued, 1) == 0)
        {
            LastSave = Task.Delay(SaveDelay).ContinueWith(_ => Save(savedPath), TaskScheduler.Default);
        }
    }

    private void Save(string path)
    {
        Interlocked.Exchange(ref saveQueued, 0);
        lock (saving)
        {
            var temp = path + ".tmp";
            try
            {
                File.WriteAllLines(temp, cache
                    .Where(entry => !unread.ContainsKey(entry.Key))
                    .Select(entry => string.Create(
                        CultureInfo.InvariantCulture, $"{entry.Key} {entry.Value.Version} {entry.Value.Tint.Accent ?? "-"} {entry.Value.Tint.ThumbHash}").TrimEnd())
                    .Prepend(Header));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not save the cover colours");
            }
        }
    }
}
