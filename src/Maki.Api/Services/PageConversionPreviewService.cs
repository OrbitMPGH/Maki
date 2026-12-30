using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Maki.Api.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NetVips;

namespace Maki.Api.Services;

/// <param name="Page">0-based, in reading order.</param>
/// <param name="Reason">"greyscale", "colour", "heaviest", "custom", or "tall" for a split preview.</param>
/// <param name="Tier">The file's <see cref="QualityTier"/>, lowercase.</param>
public sealed record PageConversionSample(
    int FileId, int ChapterId, int SeriesId, string SeriesTitle, string ChapterLabel,
    int Page, int PageCount, string Reason, string Tier, long FileSize);

/// <param name="Cuts">The rows the page would be cut at, top to bottom; empty when it stays whole.</param>
public sealed record PageSplitPreview(PageConversionSample Sample, int Width, int Height, IReadOnlyList<int> Cuts);

/// <summary>
/// A preview page on disk. When <see cref="Kept"/>, <see cref="Path"/> is the stored page as it is
/// and <see cref="KeptReason"/> is the lowercase <see cref="PageSkip"/> name, or "unreadable".
/// <see cref="Colour"/> says the page takes the colour target, so the wizard knows which quality it is showing.
/// </summary>
public sealed record PageConversionPreview(
    string Path, string ContentType, long OriginalBytes, long EncodedBytes, bool Kept, string Key, string? KeptReason = null,
    bool Colour = false);

/// <summary>
/// The page conversion wizard's sample pages and previews. A preview goes through the same
/// <see cref="PageConversion.Convert"/> call as the library pass, so what the wizard shows is what
/// the pass would write.
/// </summary>
public partial class PageConversionPreviewService(
    MakiDbContext db, AppPaths paths, ILogger<PageConversionPreviewService> logger, IMemoryCache? cache = null)
{
    /// <summary>Archives one samples call may open.</summary>
    private const int MaxProbes = 24;

    private const int ColourTries = 12;

    private const int PagesPerArchive = 3;

    private const int MinSampleWidth = 400;

    private const int MinSampleHeight = 600;

    /// <summary>Bytes per pixel below which a page is nearly blank: a caption on white takes about 0.07, a drawn page over 0.1.</summary>
    private const double MinSampleDetail = 0.08;

    private const int MaxQualifyCacheEntries = 256;

    private static readonly TimeSpan SamplesCacheTtl = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan QualifyCacheSlidingTtl = TimeSpan.FromMinutes(30);

    private static readonly PageConversionSettings SampleSettings =
        new(PageConversionFormat.Webp, PageConversionStop.High, false);

    private static readonly string NotSmaller = PageSkip.NotSmaller.ToString().ToLowerInvariant();

    private static readonly string[] ColourTypes = [SeriesTypes.Manhwa, SeriesTypes.Manhua];

    private static readonly ConcurrentDictionary<string, Lazy<Task<bool>>> InFlight = new(StringComparer.Ordinal);

    private static readonly ConditionalWeakTable<IMemoryCache, SemaphoreSlim> SamplesGates = new();

    private static long _samplesVersion;

    /// <summary>Bumps the samples cache version after conversion, undo, or file deletion.</summary>
    public static void InvalidateSamples() => Interlocked.Increment(ref _samplesVersion);

    internal Action? OnQualifyMiss { get; init; }

    private sealed record Candidate(int Id, int SeriesId, string RelativePath, long Size, QualityTier Tier, string Root, string SeriesTitle);

    private sealed record Probe(
        int Page, int PageCount, string? FullPath = null, long Length = 0, long LastWriteUtcTicks = 0,
        string? PreviewPrefix = null, string? PreviewKey = null);

    private enum PageKind { Any, Colour, Grey }

    private readonly record struct LibraryFingerprint(int Count, int MaxId, long TotalBytes, long Version);

    private readonly record struct QualifyKey(int FileId, long Length, long LastWriteUtcTicks, PageKind Kind);

    private readonly record struct QualifyEntry(bool Qualified, int Page, int PageCount);

    private sealed record CachedSampleEntry(
        PageConversionSample Sample, string FullPath, long Length, long LastWriteUtcTicks,
        string PreviewPrefix, string PreviewKey);

    private sealed record CachedSamples(
        LibraryFingerprint Fingerprint, IReadOnlyList<CachedSampleEntry> Entries,
        IReadOnlyList<PageConversionSample> Samples);

    private sealed class QualifyCache(int capacity)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<QualifyKey, LinkedListNode<(QualifyKey Key, QualifyEntry Value)>> _map = new(capacity);
        private readonly LinkedList<(QualifyKey Key, QualifyEntry Value)> _order = new();

        public bool TryGet(QualifyKey key, out QualifyEntry value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    if (node != _order.First)
                    {
                        _order.Remove(node);
                        _order.AddFirst(node);
                    }

                    value = node.Value.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        public void Set(QualifyKey key, QualifyEntry value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    existing.Value = (key, value);
                    if (existing != _order.First)
                    {
                        _order.Remove(existing);
                        _order.AddFirst(existing);
                    }

                    return;
                }

                var node = new LinkedListNode<(QualifyKey, QualifyEntry)>((key, value));
                _order.AddFirst(node);
                _map[key] = node;
                while (_map.Count > capacity && _order.Last is { } oldest)
                {
                    _order.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }
            }
        }
    }

    private sealed record Encoded(byte[]? Bytes, string Extension, string? KeptReason, bool Colour = false);

    /// <summary>
    /// Up to three pages that show what a stop does: a greyscale manga page, a colour page and one
    /// from the tier that holds the most bytes. Fewer when the library has nothing that fits.
    /// </summary>
    public async Task<IReadOnlyList<PageConversionSample>> SamplesAsync(CancellationToken ct)
    {
        if (cache is null)
        {
            return (await ComputeSamplesAsync(default, ct)).Samples.Samples;
        }

        var fingerprint = await FingerprintAsync(ct);
        if (TryGetCachedSamples(fingerprint, out var cached))
        {
            return cached;
        }

        var gate = SamplesGates.GetValue(cache, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (TryGetCachedSamples(fingerprint, out cached))
            {
                return cached;
            }

            var (computed, hadTransientFailure) = await ComputeSamplesAsync(fingerprint, ct);
            if (!hadTransientFailure && (computed.Entries.Count > 0 || fingerprint.Count == 0))
            {
                cache.Set(SamplesCacheKey(), computed, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = SamplesCacheTtl
                });
            }
            return computed.Samples;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<LibraryFingerprint> FingerprintAsync(CancellationToken ct)
    {
        var version = Volatile.Read(ref _samplesVersion);
        var stats = await Candidates()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                MaxId = g.Max(f => f.Id),
                TotalBytes = g.Sum(f => f.Size)
            })
            .FirstOrDefaultAsync(ct);
        return stats is null
            ? new LibraryFingerprint(0, 0, 0, version)
            : new LibraryFingerprint(stats.Count, stats.MaxId, stats.TotalBytes, version);
    }

    private (string Tag, string Dir) SamplesCacheKey() => ("pageconversion:samples", paths.ConversionPreviewDir);

    private (string Tag, string Dir) QualifyCacheKey() => ("pageconversion:qualify", paths.ConversionPreviewDir);

    private QualifyCache? GetQualifyCache() =>
        cache?.GetOrCreate(QualifyCacheKey(), entry =>
        {
            entry.SlidingExpiration = QualifyCacheSlidingTtl;
            return new QualifyCache(MaxQualifyCacheEntries);
        });

    private bool TryGetCachedSamples(LibraryFingerprint fingerprint, out IReadOnlyList<PageConversionSample> samples)
    {
        samples = [];
        if (cache is null ||
            !cache.TryGetValue(SamplesCacheKey(), out CachedSamples? cached) ||
            cached is null ||
            cached.Fingerprint != fingerprint)
        {
            return false;
        }

        foreach (var entry in cached.Entries)
        {
            var info = new FileInfo(entry.FullPath);
            if (!info.Exists ||
                info.Length != entry.Length ||
                info.LastWriteTimeUtc.Ticks != entry.LastWriteUtcTicks ||
                Find(entry.PreviewPrefix, entry.PreviewKey, original: false) is null)
            {
                return false;
            }
        }

        samples = cached.Samples;
        return true;
    }

    private sealed class ProbeRunState
    {
        public bool HadTransientFailure { get; set; }
    }

    private async Task<(CachedSamples Samples, bool HadTransientFailure)> ComputeSamplesAsync(
        LibraryFingerprint fingerprint, CancellationToken ct)
    {
        var budget = MaxProbes;
        var usedSeries = new HashSet<int>();
        var probeState = new ProbeRunState();
        CachedSampleEntry? heaviest = null, colour = null, greyscale = null;

        var tiers = await Candidates()
            .GroupBy(f => f.Tier)
            .Select(g => new { Tier = g.Key, Bytes = g.Sum(f => f.Size), Count = g.Count() })
            .ToListAsync(ct);
        if (tiers.OrderByDescending(t => t.Bytes).FirstOrDefault() is { } heavy)
        {
            var median = await Project(Candidates().Where(f => f.Tier == heavy.Tier)
                    .OrderBy(f => f.Size).ThenBy(f => f.Id)
                    .Skip(heavy.Count / 2)
                    .Take(3))
                .ToListAsync(ct);
            foreach (var candidate in median)
            {
                if (budget-- <= 0) break;
                if (await ProbeAsync(candidate, PageKind.Any, ct, probeState) is { } probe)
                {
                    heaviest = ToCachedEntry(await SampleAsync(candidate, probe, "heaviest", ct), probe);
                    usedSeries.Add(candidate.SeriesId);
                    break;
                }
            }
        }

        var colourTries = Math.Min(ColourTries, budget);
        var colourFiles = await SpreadAsync(OfSeries(s => s.Type != null && ColourTypes.Contains(s.Type)), usedSeries, colourTries, ct);
        if (colourFiles.Count < colourTries)
        {
            colourFiles.AddRange(await SpreadAsync(
                OfSeries(s => s.Type == null || (s.Type != SeriesTypes.Manga && !ColourTypes.Contains(s.Type))),
                usedSeries, colourTries - colourFiles.Count, ct));
        }

        foreach (var candidate in colourFiles)
        {
            budget--;
            if (await ProbeAsync(candidate, PageKind.Colour, ct, probeState) is { } probe)
            {
                colour = ToCachedEntry(await SampleAsync(candidate, probe, "colour", ct), probe);
                usedSeries.Add(candidate.SeriesId);
                break;
            }
        }

        var manga = OfSeries(s => s.Type == SeriesTypes.Manga);
        var greyFiles = await SpreadAsync(manga.Where(f => f.Tier == QualityTier.Volume || f.Tier == QualityTier.Scanlator),
            usedSeries, budget, ct);
        if (greyFiles.Count < budget)
        {
            var seen = greyFiles.Select(f => f.SeriesId).Concat(usedSeries).ToHashSet();
            greyFiles.AddRange(await SpreadAsync(manga, seen, budget - greyFiles.Count, ct));
        }

        foreach (var candidate in greyFiles)
        {
            if (budget-- <= 0) break;
            if (await ProbeAsync(candidate, PageKind.Grey, ct, probeState) is { } probe)
            {
                greyscale = ToCachedEntry(await SampleAsync(candidate, probe, "greyscale", ct), probe);
                break;
            }
        }

        var entries = new[] { greyscale, colour, heaviest }.OfType<CachedSampleEntry>().ToList();
        var samples = entries.Select(e => e.Sample).ToList();
        return (new CachedSamples(fingerprint, entries, samples), probeState.HadTransientFailure);
    }

    private static CachedSampleEntry ToCachedEntry(PageConversionSample sample, Probe probe) =>
        new(sample, probe.FullPath ?? "", probe.Length, probe.LastWriteUtcTicks,
            probe.PreviewPrefix ?? "", probe.PreviewKey ?? "");

    /// <summary>The file the admin picked, with the page the wizard would suggest. Null when it is not a readable CBZ.</summary>
    public async Task<PageConversionSample?> SampleAsync(int fileId, CancellationToken ct)
    {
        var candidate = await Project(db.ChapterFiles.IgnoreQueryFilters().Where(f => f.Id == fileId)).FirstOrDefaultAsync(ct);
        if (candidate is null || !IsArchive(candidate.RelativePath))
        {
            return null;
        }

        return await ProbeAsync(candidate, null, ct) is { } probe
            ? await SampleAsync(candidate, probe, "custom", ct)
            : null;
    }

    /// <summary>
    /// One page encoded with <paramref name="settings"/>, or the stored page when they are null.
    /// Null when the file, its archive or the page is missing.
    /// </summary>
    public async Task<PageConversionPreview?> PreviewAsync(int fileId, int page, PageConversionSettings? settings,
        CancellationToken ct)
    {
        if (page < 0)
        {
            return null;
        }

        var row = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.Id == fileId)
            .Select(f => new
            {
                f.RelativePath,
                Root = db.Series.IgnoreQueryFilters().Where(s => s.Id == f.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct);
        if (row?.Root is null || !IsArchive(row.RelativePath) || LibraryPaths.Resolve(row.Root, row.RelativePath) is not { } path)
        {
            return null;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }

        var (prefix, key) = KeysFor(fileId, info, page, settings);
        if (Find(prefix, key, settings is null) is { } cached)
        {
            return cached;
        }

        if (!await SingleFlight(key, () => BuildAsync(path, page, prefix, key, settings)).WaitAsync(ct))
        {
            return null;
        }

        return Find(prefix, key, settings is null);
    }

    /// <summary>Files read when looking for the library's tallest strip, tallest median page first.</summary>
    private const int SplitCandidates = 6;

    /// <summary>
    /// Where a split at <paramref name="maxHeight"/> would cut one page: the page the admin picked, or
    /// the tallest page among the files with the tallest median pages. The page comes back with empty
    /// cuts when it stays whole. Null when there is no readable archive to look at.
    /// </summary>
    public async Task<PageSplitPreview?> SplitPreviewAsync(int maxHeight, int? fileId, int? page, CancellationToken ct)
    {
        var files = db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => (f.RelativePath.ToLower().EndsWith(".cbz") || f.RelativePath.ToLower().EndsWith(".zip")) &&
                        db.Chapters.IgnoreQueryFilters().Any(c => c.ChapterFileId == f.Id));
        var candidates = await Project(fileId is { } only
                ? files.Where(f => f.Id == only)
                : files.Where(f => f.MedianHeight != null).OrderByDescending(f => f.MedianHeight).ThenBy(f => f.Id).Take(SplitCandidates))
            .ToListAsync(ct);

        (Candidate Candidate, string Path, int Page, int PageCount, int Height)? best = null;
        foreach (var candidate in candidates)
        {
            if (LibraryPaths.Resolve(candidate.Root, candidate.RelativePath) is not { } path || !File.Exists(path))
            {
                continue;
            }

            try
            {
                using var zip = LegacyText.OpenZip(path);
                var count = CbzReader.PageNames(zip).Count;
                var shapes = ArchivePageConverter.PageShapes(zip, ct)
                    .Where(s => page is null || s.Index == page)
                    .ToList();
                if (shapes.Count == 0)
                {
                    continue;
                }

                var tallest = shapes.MaxBy(s => s.Height);
                if (best is null || tallest.Height > best.Value.Height)
                {
                    best = (candidate, path, tallest.Index, count, tallest.Height);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not read {Path} for a split preview", path);
            }
        }

        if (best is not { } found)
        {
            return null;
        }

        byte[]? bytes;
        try
        {
            using var zip = LegacyText.OpenZip(found.Path);
            bytes = ReadPage(zip, CbzReader.PageNames(zip)[found.Page]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read {Path} for a split preview", found.Path);
            return null;
        }

        if (bytes is null)
        {
            return null;
        }

        var settings = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false, maxHeight);
        var shape = await ImageWorkGate.RunConversionAsync(
            () => TallPageSplitter.Preview(bytes, maxHeight),
            PageConversion.WeightOf(bytes, ".page", settings), ct);
        if (shape is not { } cut)
        {
            return null;
        }

        var sample = await SampleAsync(found.Candidate, new Probe(found.Page, found.PageCount), "tall", ct);
        return new PageSplitPreview(sample, cut.Width, cut.Height, cut.Cuts);
    }

    private IQueryable<ChapterFile> Candidates() =>
        db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => f.OriginalImageFormat == null && f.PageCount >= 3 &&
                        (f.ImageFormat == "jpg" || f.ImageFormat == "png" || f.ImageFormat == "mixed") &&
                        (f.RelativePath.ToLower().EndsWith(".cbz") || f.RelativePath.ToLower().EndsWith(".zip")) &&
                        db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.PendingImportLink == PendingImportLink.None) &&
                        db.Chapters.IgnoreQueryFilters().Any(c => c.ChapterFileId == f.Id));

    private IQueryable<ChapterFile> OfSeries(System.Linq.Expressions.Expression<Func<Series, bool>> series)
    {
        var matching = db.Series.IgnoreQueryFilters().Where(series).Select(s => s.Id);
        return Candidates().Where(f => matching.Contains(f.SeriesId));
    }

    private IQueryable<Candidate> Project(IQueryable<ChapterFile> files) =>
        files.Join(db.Series.IgnoreQueryFilters(), f => f.SeriesId, s => s.Id,
            (f, s) => new Candidate(f.Id, f.SeriesId, f.RelativePath, f.Size, f.Tier, s.RootFolder!.Path, s.Title));

    /// <summary>One file per series, the series holding the most bytes first.</summary>
    private async Task<List<Candidate>> SpreadAsync(IQueryable<ChapterFile> files, IReadOnlySet<int> skipSeries, int take,
        CancellationToken ct)
    {
        if (take <= 0)
        {
            return [];
        }

        var picks = await files
            .GroupBy(f => f.SeriesId)
            .Select(g => new { SeriesId = g.Key, Bytes = g.Sum(f => f.Size), FileId = g.Min(f => f.Id) })
            .OrderByDescending(g => g.Bytes).ThenBy(g => g.SeriesId)
            .Take(take + skipSeries.Count)
            .ToListAsync(ct);
        var ids = picks.Where(p => !skipSeries.Contains(p.SeriesId)).Take(take).Select(p => p.FileId).ToList();
        var rows = await Project(db.ChapterFiles.IgnoreQueryFilters().Where(f => ids.Contains(f.Id))).ToListAsync(ct);
        return ids.Select(id => rows.FirstOrDefault(r => r.Id == id)).OfType<Candidate>().ToList();
    }

    private static (string Prefix, string Key) KeysFor(int fileId, FileInfo info, int page, PageConversionSettings? settings) =>
        KeysFor(fileId, info.Length, info.LastWriteTimeUtc.Ticks, page, settings);

    private static (string Prefix, string Key) KeysFor(int fileId, long length, long lastWriteUtcTicks, int page, PageConversionSettings? settings)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture,
            $"{fileId}-{length}-{lastWriteUtcTicks}-{page}");
        return (prefix, $"{prefix}-{(settings is null ? "original" : settings.Name().Replace(':', '-').Replace('+', '-').Replace('/', '_'))}");
    }

    /// <summary>
    /// The page the wizard would open on, or with a <paramref name="kind"/> the most detailed of up to three
    /// middle pages that decodes, is at least 400 by 600 and that the High stop converts. When only a nearly
    /// blank page converts, the most detailed page of that kind stands in for it. Its original and High
    /// encode go into the preview cache, so the wizard's first preview is a hit.
    /// </summary>
    private async Task<Probe?> ProbeAsync(Candidate candidate, PageKind? kind, CancellationToken ct, ProbeRunState? state = null)
    {
        if (LibraryPaths.Resolve(candidate.Root, candidate.RelativePath) is not { } path || !File.Exists(path))
        {
            if (state is not null)
            {
                state.HadTransientFailure = true;
            }
            return null;
        }

        try
        {
            if (kind is not { } wanted)
            {
                using var zip = LegacyText.OpenZip(path);
                var names = CbzReader.PageNames(zip);
                return names.Count == 0 ? null : new Probe(SuggestPage(zip, names), names.Count);
            }

            return await QualifyAsync(candidate.Id, path, wanted, ct, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (state is not null)
            {
                state.HadTransientFailure = true;
            }
            logger.LogDebug(ex, "Could not read {Path} for a conversion sample", path);
            return null;
        }
        catch (InvalidDataException ex)
        {
            logger.LogDebug(ex, "Could not read {Path} for a conversion sample", path);
            return null;
        }
    }

    private async Task<Probe?> QualifyAsync(int fileId, string path, PageKind kind, CancellationToken ct, ProbeRunState? state = null)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            if (state is not null)
            {
                state.HadTransientFailure = true;
            }
            return null;
        }

        var length = info.Length;
        var mtimeTicks = info.LastWriteTimeUtc.Ticks;
        var qualifyKey = new QualifyKey(fileId, length, mtimeTicks, kind);
        var qualifyCache = GetQualifyCache();
        if (qualifyCache is not null && qualifyCache.TryGet(qualifyKey, out var cached))
        {
            if (!cached.Qualified)
            {
                return null;
            }

            var (cachedPrefix, cachedKey) = KeysFor(fileId, length, mtimeTicks, cached.Page, SampleSettings);
            if (Find(cachedPrefix, cachedKey, original: false) is not null)
            {
                return new Probe(cached.Page, cached.PageCount, path, length, mtimeTicks, cachedPrefix, cachedKey);
            }
        }

        OnQualifyMiss?.Invoke();
        var candidates = new List<(int Page, string Extension, byte[] Bytes, double Detail)>();
        int pageCount;
        using (var zip = LegacyText.OpenZip(path))
        {
            var names = CbzReader.PageNames(zip);
            pageCount = names.Count;
            foreach (var page in MiddlePages(zip, names).Take(PagesPerArchive))
            {
                if (ReadPage(zip, names[page]) is { } bytes &&
                    ImageCodec.TryIdentify(bytes) is { } header &&
                    header.Width >= MinSampleWidth && header.Height >= MinSampleHeight)
                {
                    candidates.Add((page, Path.GetExtension(names[page]), bytes, bytes.Length / ((double)header.Width * header.Height)));
                }
            }
        }

        (int, string, byte[], Encoded)? fullest = null;
        foreach (var (page, extension, bytes, detail) in candidates.OrderByDescending(c => c.Detail))
        {
            var encoded = await ImageWorkGate.RunConversionAsync(
                () => kind != PageKind.Any &&
                      (ImageCodec.IsColour(bytes) is not { } colour || colour != (kind == PageKind.Colour))
                    ? null
                    : Encode(bytes, extension, SampleSettings),
                PageConversion.WeightOf(bytes, extension, SampleSettings), ct);
            if (encoded is null)
            {
                continue;
            }

            if (encoded.Bytes is null)
            {
                if (encoded.KeptReason == NotSmaller)
                {
                    fullest ??= (page, extension, bytes, encoded);
                }

                continue;
            }

            var (shown, shownExtension, shownBytes, shownEncoded) =
                detail < MinSampleDetail && fullest is { } fuller ? fuller : (page, extension, bytes, encoded);
            var (prefix, key) = KeysFor(fileId, length, mtimeTicks, shown, SampleSettings);
            Store(prefix, key, shownExtension, shownBytes, shownEncoded);
            qualifyCache?.Set(qualifyKey, new QualifyEntry(true, shown, pageCount));
            return new Probe(shown, pageCount, path, length, mtimeTicks, prefix, key);
        }

        qualifyCache?.Set(qualifyKey, new QualifyEntry(false, 0, pageCount));
        return null;
    }

    /// <summary>The first page over the 16 KiB floor in the middle third, never the cover.</summary>
    internal static int SuggestPage(ZipArchive zip, List<string> names)
    {
        foreach (var page in MiddlePages(zip, names))
        {
            return page;
        }

        return names.Count < 2 ? 0 : Math.Max(1, names.Count / 3);
    }

    private static IEnumerable<int> MiddlePages(ZipArchive zip, List<string> names)
    {
        var start = names.Count < 2 ? 0 : Math.Max(1, names.Count / 3);
        var end = Math.Min(names.Count, Math.Max(start + 1, names.Count * 2 / 3));
        for (var i = start; i < end; i++)
        {
            if (zip.GetEntry(names[i])?.Length > PageConversion.MinPageBytes)
            {
                yield return i;
            }
        }
    }

    private async Task<PageConversionSample> SampleAsync(Candidate candidate, Probe probe, string reason, CancellationToken ct)
    {
        var chapters = await db.Chapters.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.ChapterFileId == candidate.Id)
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot })
            .ToListAsync(ct);
        var first = chapters.OrderBy(c => c.Number is null ? 0 : 1).ThenBy(c => c.Number).ThenBy(c => c.Id).FirstOrDefault();
        return new PageConversionSample(candidate.Id, first?.Id ?? 0, candidate.SeriesId, candidate.SeriesTitle,
            first is null
                ? Path.GetFileNameWithoutExtension(candidate.RelativePath)
                : ChapterLabel.For(first.Number, first.Volume, first.Title, first.IsOneShot),
            probe.Page, probe.PageCount, reason, candidate.Tier.ToString().ToLowerInvariant(), candidate.Size);
    }

    private static bool IsArchive(string relativePath) =>
        relativePath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads one page within the health scan's limits, since the header of an imported archive can
    /// declare anything. Null when the entry is missing, too large or damaged.
    /// </summary>
    private static byte[]? ReadPage(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry is null || entry.Length > ArchiveHealthAnalyzer.MaxEntryBytes)
        {
            return null;
        }

        try
        {
            var bytes = new byte[entry.Length];
            using var stream = entry.Open();
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 ? bytes : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }

    private static Task<bool> SingleFlight(string key, Func<Task<bool>> work)
    {
        Lazy<Task<bool>>? mine = null;
        mine = new Lazy<Task<bool>>(() => Task.Run(Run));
        return InFlight.GetOrAdd(key, mine).Value;

        async Task<bool> Run()
        {
            try
            {
                return await work();
            }
            finally
            {
                InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(key, mine!));
            }
        }
    }

    /// <summary>
    /// Reads the page and writes the stored copy (<c>{prefix}-original.ext</c>) and, for a setting,
    /// the encoded one (<c>{key}.webp</c> or <c>.avif</c>, or a <c>{key}.kept</c> holding the reason
    /// when the page is left as it is). Shared by every request for the key, so it never takes their
    /// tokens. The encode waits for the conversion gate at its own weight, as the pass's do.
    /// </summary>
    private async Task<bool> BuildAsync(string path, int page, string prefix, string key, PageConversionSettings? settings)
    {
        byte[]? bytes;
        string name;
        try
        {
            using var zip = LegacyText.OpenZip(path);
            var names = CbzReader.PageNames(zip);
            if (page >= names.Count)
            {
                return false;
            }

            name = names[page];
            bytes = ReadPage(zip, name);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read {Path} for a conversion preview", path);
            return false;
        }

        if (bytes is null)
        {
            return false;
        }

        var extension = Path.GetExtension(name);
        var encoded = settings is null
            ? null
            : await ImageWorkGate.RunConversionAsync(() => Encode(bytes, extension, settings),
                PageConversion.WeightOf(bytes, extension, settings), CancellationToken.None);
        Store(prefix, key, extension, bytes, encoded);
        return true;
    }

    private Encoded Encode(byte[] bytes, string extension, PageConversionSettings settings)
    {
        try
        {
            var result = PageConversion.Convert(bytes, extension, settings);
            // Convert only looks for colour when the two targets differ; the wizard needs to know either way.
            var colour = settings.ByColour ? result.Colour : ImageCodec.IsColour(bytes) == true;
            return result.Converted
                ? new Encoded(result.Bytes, result.Extension, null, colour)
                : new Encoded(null, extension, result.Skipped.ToString()!.ToLowerInvariant(), colour);
        }
        catch (VipsException ex)
        {
            logger.LogInformation(ex, "A {Extension} page does not decode; previewed as kept", extension);
            return new Encoded(null, extension, "unreadable");
        }
    }

    private void Store(string prefix, string key, string extension, byte[] original, Encoded? encoded)
    {
        var dir = paths.ConversionPreviewDir;
        Directory.CreateDirectory(dir);
        var stored = Path.Combine(dir, $"{prefix}-original{extension.ToLowerInvariant()}");
        if (!File.Exists(stored))
        {
            WriteAtomic(stored, original);
        }

        if (encoded is null)
        {
            return;
        }

        if (encoded.Colour)
        {
            WriteAtomic(Path.Combine(dir, key + ColourMarker), []);
        }

        WriteAtomic(Path.Combine(dir, key + (encoded.Bytes is null ? ".kept" : encoded.Extension)),
            encoded.Bytes ?? System.Text.Encoding.UTF8.GetBytes(encoded.KeptReason!));
    }

    /// <summary>An empty file beside an encoded page that took the colour target. Written before the page, so a page found has its marker.</summary>
    private const string ColourMarker = ".colour";

    /// <summary>
    /// A hit renews the stored page and the file it returns, so the housekeeping sweep, which goes by
    /// write time, never takes a page that is still in use. A file that vanishes mid-read is a miss.
    /// </summary>
    private PageConversionPreview? Find(string prefix, string key, bool original)
    {
        try
        {
            return Lookup(prefix, key, original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Preview cache entry {Key} vanished while it was read", key);
            return null;
        }
    }

    private PageConversionPreview? Lookup(string prefix, string key, bool original)
    {
        var dir = paths.ConversionPreviewDir;
        if (!Directory.Exists(dir) ||
            Directory.EnumerateFiles(dir, $"{prefix}-original.*").FirstOrDefault() is not { } stored)
        {
            return null;
        }

        var storedLength = new FileInfo(stored).Length;
        var storedType = CbzReader.ContentType(stored);
        if (original)
        {
            Touch(stored);
            return new PageConversionPreview(stored, storedType, storedLength, storedLength, false, key);
        }

        foreach (var (extension, type) in new[] { (".webp", "image/webp"), (".avif", "image/avif"), (".jxl", JpegXlPages.MediaType) })
        {
            var encoded = new FileInfo(Path.Combine(dir, key + extension));
            if (encoded.Exists)
            {
                var length = encoded.Length;
                var colour = TouchColour(dir, key);
                Touch(stored, encoded.FullName);
                return new PageConversionPreview(encoded.FullName, type, storedLength, length, false, key, Colour: colour);
            }
        }

        var kept = Path.Combine(dir, key + ".kept");
        if (!File.Exists(kept))
        {
            return null;
        }

        var reason = File.ReadAllText(kept).Trim();
        var keptColour = TouchColour(dir, key);
        Touch(stored, kept);
        return new PageConversionPreview(stored, storedType, storedLength, storedLength, true, key,
            reason.Length == 0 ? PageSkip.NotSmaller.ToString().ToLowerInvariant() : reason, keptColour);
    }

    private static bool TouchColour(string dir, string key)
    {
        var marker = Path.Combine(dir, key + ColourMarker);
        if (!File.Exists(marker))
        {
            return false;
        }

        Touch(marker);
        return true;
    }

    private static void Touch(params string[] files)
    {
        var now = DateTime.UtcNow;
        foreach (var file in files)
        {
            try
            {
                File.SetLastWriteTimeUtc(file, now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path))
        {
            File.Delete(tmp);
        }
    }
}
