using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Maki.Api.Configuration;
using Maki.Core.Images;
using Maki.Core.Io;

namespace Maki.Api.Services;

/// <summary>
/// The colour each cover lends to the chrome around it (<see cref="CoverAccent"/>), computed once
/// per cover version and kept in memory. Keyed on the poster's write time, the same version the
/// cover URL's cache-buster follows, so a replaced cover gets a fresh colour and an unchanged one
/// never decodes twice. The known colours are also kept in <see cref="AppPaths.CoverAccentsPath"/>,
/// because after a restart Home waits for every cover on its first rows to be read and decoded.
/// </summary>
public class CoverAccentCache
{
    private readonly CoverService covers;
    private readonly ILogger<CoverAccentCache> logger;
    private readonly ConcurrentDictionary<int, (long Version, string? Hex)> cache = new();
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
    /// The colour if it is already known, without decoding anything. A cover not seen yet (or
    /// replaced since) is queued for one background worker and reads as its last known colour, or
    /// null, until then. For the library list, which would otherwise decode every cover on disk
    /// inside the first request after a restart; the next fetch picks the colours up.
    /// </summary>
    public string? CachedAccentFor(int seriesId)
    {
        var version = CoverVersionCache.Get(covers.CoverPathFor(seriesId));
        if (version is null)
        {
            return null;
        }

        _ = restored.Value;
        var known = cache.TryGetValue(seriesId, out var hit);
        if (known && hit.Version == version)
        {
            return hit.Hex;
        }

        if (queued.TryAdd(seriesId, 0))
        {
            pending.Writer.TryWrite(seriesId);
            if (Interlocked.Exchange(ref workerStarted, 1) == 0)
            {
                _ = Task.Run(DrainAsync);
            }
        }

        return known ? hit.Hex : null;
    }

    private async Task DrainAsync()
    {
        await foreach (var seriesId in pending.Reader.ReadAllAsync())
        {
            try
            {
                // A library-wide sweep on the first Library load after a restart, so the posters it
                // reads leave the page cache; a single lookup (AccentFor) keeps its pages.
                AccentFor(seriesId, dropAfterRead: true);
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
    public string? AccentFor(int seriesId) => AccentFor(seriesId, dropAfterRead: false);

    private string? AccentFor(int seriesId, bool dropAfterRead)
    {
        var path = covers.CoverPathFor(seriesId);
        var version = CoverVersionCache.Get(path);
        if (version is null)
        {
            return null;
        }

        _ = restored.Value;
        if (cache.TryGetValue(seriesId, out var hit) && hit.Version == version)
        {
            return hit.Hex;
        }

        string? hex = null;
        var failed = false;
        try
        {
            hex = CoverAccent.FromImage(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A cover that will not decode is a cosmetic loss here; the cover endpoint reports it.
            failed = true;
            logger.LogDebug(ex, "Could not read a colour from the cover of series {SeriesId}", seriesId);
        }
        finally
        {
            if (dropAfterRead)
            {
                DropCache(path);
            }
        }

        if (failed)
        {
            // Remembered for this run only: a share that was offline must not cost the cover its colour for good.
            // Marked before it is published, or a save in between would write it.
            unread[seriesId] = 0;
            cache[seriesId] = (version.Value, null);
        }
        else
        {
            cache[seriesId] = (version.Value, hex);
            unread.TryRemove(seriesId, out _);
            QueueSave();
        }

        return hex;
    }

    private static string Header => string.Create(CultureInfo.InvariantCulture, $"maki-cover-accents {CoverAccent.Version}");

    private bool Restore()
    {
        if (savedPath is null)
        {
            return false;
        }

        try
        {
            using var lines = File.ReadLines(savedPath).GetEnumerator();
            if (!lines.MoveNext() || lines.Current != Header)
            {
                return false;
            }

            while (lines.MoveNext())
            {
                var parts = lines.Current.Split(' ');
                if (parts is [var id, var version, var hex]
                    && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var seriesId)
                    && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                    && (hex == "-" || hex is ['#', ..] && hex.Length == 7))
                {
                    cache.TryAdd(seriesId, (ticks, hex == "-" ? null : hex));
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
                        CultureInfo.InvariantCulture, $"{entry.Key} {entry.Value.Version} {entry.Value.Hex ?? "-"}"))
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
