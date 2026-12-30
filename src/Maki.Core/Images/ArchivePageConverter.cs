using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Reading;
using NetVips;

namespace Maki.Core.Images;

public enum ArchiveConversionOutcome
{
    /// <summary>The target holds the converted archive.</summary>
    Converted,

    /// <summary>No page got enough smaller, or the file as a whole would not shrink enough.</summary>
    NotSmaller,

    /// <summary>A page did not decode, an entry failed its checksum or declared more than the health scan allows; the file is the health scan's business.</summary>
    Unreadable,

    /// <summary>The new extensions would reorder the pages or collide with another entry.</summary>
    NamesConflict,

    NoPages
}

public sealed record ArchiveConversionResult(
    ArchiveConversionOutcome Outcome,
    long SourceBytes,
    long ResultBytes,
    int PagesConverted,
    int PagesKept,
    string SourceFormat,
    string ResultFormat,
    IReadOnlyDictionary<PageSkip, int> Skipped,
    PageSplitMap? Split = null,
    IReadOnlyList<string>? PagesBefore = null)
{
    /// <summary>Can be negative for a file whose tall pages were split: the split is kept even when it grows the file.</summary>
    public long SavedBytes => Outcome == ArchiveConversionOutcome.Converted ? SourceBytes - ResultBytes : 0;
}

/// <summary>A page the probe already converted, with the zip directory's checksum and size of the entry it came from.</summary>
public sealed record ProbedPage(string Name, uint Crc32, long Length, PageConversion.Page Page);

/// <summary>
/// What <see cref="ArchivePageConverter.ProbePagesAsync"/> found: whether a full conversion is worth running,
/// the pages it converted on the way (<see cref="Pages"/>), and any pages it encoded and kept as-is
/// (<see cref="Rejected"/>), so <see cref="ArchivePageConverter.ConvertAsync(string, string, PageConversionSettings, IReadOnlyList{ProbedPage}?, CancellationToken)"/>
/// never encodes a probed page a second time.
/// </summary>
public sealed record ArchiveProbe(bool Worth, IReadOnlyList<ProbedPage> Pages, IReadOnlyList<ProbedPage>? Rejected = null)
{
    public static readonly ArchiveProbe Run = new(true, []);

    /// <summary>All probed page decisions (both converted and rejected) for passing to <see cref="ArchivePageConverter.ConvertAsync(string, string, PageConversionSettings, IReadOnlyList{ProbedPage}?, CancellationToken)"/>.</summary>
    public IReadOnlyList<ProbedPage> AllPages => Rejected is { Count: > 0 } ? [.. Pages, .. Rejected] : Pages;
}

/// <summary>
/// Rewrites a CBZ with its JPEG and PNG pages converted (<see cref="PageConversion"/>). Every other
/// entry, ComicInfo.xml included, is copied byte for byte in its original order. A page keeps its
/// name and changes only its extension, so chapter markers in volume page names survive, and the
/// result is refused when that would change the page order <see cref="CbzReader.PageNames(ZipArchive)"/>
/// reads. A tall strip the settings split becomes pages named after it with "-01", "-02" and so on,
/// and then ComicInfo.xml moves to the end with its PageCount updated. The source is never touched:
/// the result is written to <c>target.partial</c> and moved onto the target only when it is worth keeping.
/// </summary>
public static class ArchivePageConverter
{
    private static readonly AsyncLocal<Action<string>?> PageEncodeObserver = new();

    internal static IDisposable ObservePageEncodes(Action<string> onEncode)
    {
        var previous = PageEncodeObserver.Value;
        PageEncodeObserver.Value = onEncode;
        return new ObserverScope(previous);
    }

    private sealed class ObserverScope(Action<string>? previous) : IDisposable
    {
        public void Dispose() => PageEncodeObserver.Value = previous;
    }

    private static void NotifyPageEncode(string entryName) => PageEncodeObserver.Value?.Invoke(entryName);

    public static Task<ArchiveConversionResult> ConvertAsync(
        string sourcePath, string targetPath, PageConversionSettings settings, CancellationToken ct) =>
        ConvertAsync(sourcePath, targetPath, settings, carried: null, ct);

    /// <param name="carried">
    /// Pages the probe already evaluated (converted or rejected). One is reused as-is when an entry of that
    /// name has the same checksum and size, so the bytes it came from are the ones here; anything else is
    /// encoded as usual.
    /// </param>
    public static async Task<ArchiveConversionResult> ConvertAsync(
        string sourcePath, string targetPath, PageConversionSettings settings, IReadOnlyList<ProbedPage>? carried,
        CancellationToken ct)
    {
        var probed = carried is { Count: > 0 } && settings.SplitHeight is null
            ? carried.GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
            : null;
        Dictionary<string, InlineProbed>? inlineProbed = null;
        var written = new List<string>();
        var sourceBytes = new FileInfo(sourcePath).Length;
        var partial = FileNameSanitizer.PartialPath(targetPath);
        var skipped = new Dictionary<PageSkip, int>();
        var sourceFormats = new List<string>();
        var resultFormats = new List<string>();
        var renamed = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var pieces = new Dictionary<int, int>();
        List<string>? order = null;
        Dictionary<string, int>? indexOf = null;
        (ZipArchiveEntry Entry, byte[] Bytes)? comicInfo = null;
        var converted = 0;
        var kept = 0;
        var expanded = 0L;
        var pending = new Queue<Pending>();
        var sameOrder = false;
        var bailedNotSmaller = false;
        var maxAllowedBytes = sourceBytes * (1 - PageConversion.MinFileSaving);
        var activeEncodes = 0;
        var activeMegabytes = 0;
        using var encodes = CancellationTokenSource.CreateLinkedTokenSource(ct);

        ArchiveConversionResult Result(ArchiveConversionOutcome outcome, long resultBytes = 0) => new(
            outcome, sourceBytes, resultBytes, converted, kept, PageConversion.ResolveFormat(sourceFormats),
            PageConversion.ResolveFormat(resultFormats), skipped,
            pieces.Count > 0 ? new PageSplitMap(pieces) : null, pieces.Count > 0 ? order : null);

        try
        {
            using (var source = LegacyText.OpenZip(sourcePath))
            {
                order = CbzReader.PageNames(source);
                if (order.Count == 0)
                {
                    return Result(ArchiveConversionOutcome.NoPages);
                }

                // When no probe ran ahead of ConvertAsync on a multi-page archive without splitting,
                // launch one parallel wave of middle-third pages filling all active conversion lanes.
                // NotSmaller archives bail out after that wave; converting archives immediately enter
                // the main loop as soon as savings clear MinFileSaving, handing any still-running
                // wave tasks and both converted/rejected results straight to the writer with zero
                // idle lanes, zero re-reads, and zero re-encodes.
                if (probed is null && settings.SplitHeight is null && !settings.SplitOnly && order.Count >= 6)
                {
                    var maxPick = Math.Clamp(ImageWorkGate.ConversionLimit, 3, 4);
                    var picked = MiddleEntries(source, maxPick, ct);
                    if (picked.Count > 0)
                    {
                        var probeWeights = new ConversionWeight[picked.Count];
                        for (var i = 0; i < picked.Count; i++)
                        {
                            probeWeights[i] = PageConversion.WeightOf(
                                picked[i].Buffer.Span, picked[i].Extension, settings, picked[i].Buffer.OpenRead);
                        }

                        var probeSlots = ImageWorkGate.InFlightSlotsFor(probeWeights[0], background: true);
                        var initialCount = Math.Min(picked.Count, Math.Clamp(probeSlots, 2, 4));
                        var initialInputBytes = 0L;
                        for (var i = 0; i < initialCount; i++)
                        {
                            initialInputBytes += picked[i].Length;
                        }

                        var tieBreakerBytes = initialCount == 2 && picked.Count >= 3 ? picked[2].Length : 0L;
                        var earlyPassSaving = (initialInputBytes + tieBreakerBytes) * PageConversion.MinFileSaving;

                        var launched = new List<(MiddleEntry Entry, Task<IReadOnlyList<PageConversion.Page>> Task)>(picked.Count);
                        inlineProbed = new Dictionary<string, InlineProbed>(picked.Count, StringComparer.Ordinal);

                        Task<IReadOnlyList<PageConversion.Page>> StartInlineProbe(MiddleEntry entry, ConversionWeight weight)
                        {
                            var jxlThreads = ImageWorkGate.JxlThreadsFor(weight, background: true);
                            Interlocked.Increment(ref activeEncodes);
                            Interlocked.Add(ref activeMegabytes, weight.Megabytes);
                            try
                            {
                                var task = Task.Run<IReadOnlyList<PageConversion.Page>>(async () =>
                                {
                                    try
                                    {
                                        var encoded = await ImageWorkGate.RunConversionAsync(
                                            () =>
                                            {
                                                NotifyPageEncode(entry.Name);
                                                return PageConversion.ConvertSpan(
                                                    entry.Buffer.Span, entry.Buffer.OpenRead, entry.Extension, settings, jxlThreads);
                                            },
                                            weight, encodes.Token, background: true);
                                        if (encoded.Converted)
                                        {
                                            entry.Buffer.Dispose();
                                        }

                                        return [encoded];
                                    }
                                    finally
                                    {
                                        Interlocked.Decrement(ref activeEncodes);
                                        Interlocked.Add(ref activeMegabytes, -weight.Megabytes);
                                    }
                                }, CancellationToken.None);
                                inlineProbed[entry.Name] = new InlineProbed(entry.Crc32, entry.Length, entry.Buffer, task);
                                return task;
                            }
                            catch
                            {
                                Interlocked.Decrement(ref activeEncodes);
                                Interlocked.Add(ref activeMegabytes, -weight.Megabytes);
                                entry.Buffer.Dispose();
                                throw;
                            }
                        }

                        var nextUnlaunched = 0;
                        try
                        {
                            for (var i = 0; i < initialCount; i++)
                            {
                                nextUnlaunched = i + 1;
                                launched.Add((picked[i], StartInlineProbe(picked[i], probeWeights[i])));
                            }

                            var remaining = launched.ToList();
                            var probeConverted = 0;
                            var probeSavedBytes = 0L;
                            var probeKeptList = new List<PageConversion.Page>(picked.Count);
                            var probeRejectedList = new List<PageConversion.Page>(picked.Count);
                            var passedEarly = false;

                            while (remaining.Count > 0)
                            {
                                var done = await Task.WhenAny(remaining.Select(p => p.Task));
                                var idx = remaining.FindIndex(p => p.Task == done);
                                var item = remaining[idx];
                                remaining.RemoveAt(idx);
                                var pageResult = (await done)[0];
                                if (pageResult.Converted)
                                {
                                    probeConverted++;
                                    probeSavedBytes += item.Entry.Length - pageResult.Bytes.Length;
                                    probeKeptList.Add(pageResult);
                                    if (probeSavedBytes >= earlyPassSaving)
                                    {
                                        passedEarly = true;
                                        break;
                                    }
                                }
                                else
                                {
                                    probeRejectedList.Add(pageResult);
                                }
                            }

                            var worth = passedEarly;
                            if (!worth)
                            {
                                if (probeConverted == 0)
                                {
                                    worth = false;
                                }
                                else if (probeConverted == initialCount || (initialCount >= 3 && probeConverted * 2 > initialCount))
                                {
                                    worth = true;
                                }
                                else if (initialCount == 2 && probeConverted == 1)
                                {
                                    if (picked.Count < 3)
                                    {
                                        worth = true;
                                    }
                                    else
                                    {
                                        nextUnlaunched = 3;
                                        var thirdTask = StartInlineProbe(picked[2], probeWeights[2]);
                                        var thirdResult = (await thirdTask)[0];
                                        if (thirdResult.Converted)
                                        {
                                            probeKeptList.Add(thirdResult);
                                            worth = true;
                                        }
                                        else
                                        {
                                            probeRejectedList.Add(thirdResult);
                                            worth = false;
                                        }
                                    }
                                }
                                else
                                {
                                    worth = probeSavedBytes >= initialInputBytes * PageConversion.MinFileSaving;
                                }
                            }

                            // Dispose any middle-third entries that were read as tie-breaker candidates but never launched.
                            for (var i = nextUnlaunched; i < picked.Count; i++)
                            {
                                picked[i].Buffer.Dispose();
                            }

                            nextUnlaunched = picked.Count;

                            if (!worth)
                            {
                                foreach (var page in probeKeptList)
                                {
                                    converted++;
                                    sourceFormats.Add(page.SourceFormat);
                                    resultFormats.Add(page.Extension.TrimStart('.'));
                                }

                                foreach (var page in probeRejectedList)
                                {
                                    kept++;
                                    if (page.Skipped is { } skip)
                                    {
                                        skipped[skip] = skipped.GetValueOrDefault(skip) + 1;
                                    }

                                    sourceFormats.Add(page.SourceFormat);
                                    resultFormats.Add(page.SourceFormat);
                                }

                                return Result(ArchiveConversionOutcome.NotSmaller);
                            }
                        }
                        catch
                        {
                            for (var i = nextUnlaunched; i < picked.Count; i++)
                            {
                                picked[i].Buffer.Dispose();
                            }

                            throw;
                        }
                    }
                }

                var pages = order.ToHashSet(StringComparer.Ordinal);
                indexOf = order.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => p.i, StringComparer.Ordinal);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
                await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                using var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

                async Task WriteAsync(Pending item)
                {
                    var entry = item.Entry;
                    if (item.IsDirectory)
                    {
                        target.CreateEntry(entry.FullName).LastWriteTime = entry.LastWriteTime;
                        written.Add(entry.FullName);
                        return;
                    }

                    if (settings.SplitHeight is not null && IsComicInfo(entry))
                    {
                        comicInfo = (entry, item.Bytes!);
                        return;
                    }

                    var name = entry.FullName;
                    var level = CompressionLevel.Optimal;
                    byte[]? bytes = null;
                    using var sourceBuffer = item.Source;
                    if (item.Page is { } encoding)
                    {
                        var result = await encoding;
                        if (result.Count > 1)
                        {
                            await WritePiecesAsync(entry, result);
                            return;
                        }

                        var page = result[0];
                        sourceFormats.Add(page.SourceFormat);
                        if (page.Converted)
                        {
                            converted++;
                            name = name[..^Path.GetExtension(name).Length] + page.Extension;
                            renamed[entry.FullName] = [name];
                            resultFormats.Add(page.Extension.TrimStart('.'));
                            bytes = page.Bytes;
                        }
                        else
                        {
                            kept++;
                            skipped[page.Skipped!.Value] = skipped.GetValueOrDefault(page.Skipped.Value) + 1;
                            resultFormats.Add(page.SourceFormat);
                        }

                        level = CompressionLevel.NoCompression;
                    }
                    else
                    {
                        bytes = item.Bytes!;
                    }

                    var created = target.CreateEntry(name, level);
                    created.LastWriteTime = entry.LastWriteTime;
                    written.Add(name);
                    await using var stream = created.Open();
                    if (bytes is not null)
                    {
                        await stream.WriteAsync(bytes, ct);
                    }
                    else if (sourceBuffer is { Length: > 0 })
                    {
                        using var keptStream = sourceBuffer.OpenRead();
                        await keptStream.CopyToAsync(stream, ct);
                    }
                }

                async Task WritePiecesAsync(ZipArchiveEntry entry, IReadOnlyList<PageConversion.Page> split)
                {
                    var stem = entry.FullName[..^Path.GetExtension(entry.FullName).Length];
                    var digits = split.Count > 99 ? "D3" : "D2";
                    var names = new List<string>(split.Count);
                    converted++;
                    sourceFormats.Add(split[0].SourceFormat);
                    pieces[indexOf![entry.FullName]] = split.Count;
                    for (var i = 0; i < split.Count; i++)
                    {
                        var name = $"{stem}-{(i + 1).ToString(digits, CultureInfo.InvariantCulture)}{split[i].Extension}";
                        names.Add(name);
                        resultFormats.Add(PageConversion.FormatOf(split[i].Bytes, split[i].Extension));
                        var created = target.CreateEntry(name, CompressionLevel.NoCompression);
                        created.LastWriteTime = entry.LastWriteTime;
                        written.Add(name);
                        await using var stream = created.Open();
                        await stream.WriteAsync(split[i].Bytes, ct);
                    }

                    renamed[entry.FullName] = names;
                }

                // Pages encode ahead of the writer, bounded to active gate lanes and the background
                // memory budget while allowing one buffered page behind a slow head so freed lanes stay
                // busy on mixed-weight archives. Entries are still written in exact source order.
                var pendingPages = 0;
                var lastSlotLimit = ImageWorkGate.ConversionLimit;
                var lastSaturatesCores = false;

                var canBailNotSmaller = settings.SplitHeight is null && !settings.SplitOnly && order.Count >= 6;

                async Task DrainHeadAsync()
                {
                    var head = pending.Peek();
                    await WriteAsync(head);
                    pending.Dequeue();
                    if (head.Page is not null)
                    {
                        pendingPages--;
                    }

                    if (canBailNotSmaller && pieces.Count == 0 && output.Length > maxAllowedBytes)
                    {
                        bailedNotSmaller = true;
                        await encodes.CancelAsync();
                    }
                }

                async Task DrainCompletedHeadsAsync()
                {
                    while (!bailedNotSmaller && pending.TryPeek(out var head) && (head.Page is null || head.Page.IsCompleted))
                    {
                        await DrainHeadAsync();
                    }
                }

                async Task WaitForAnyActiveAsync()
                {
                    List<Task>? running = null;
                    foreach (var item in pending)
                    {
                        if (item.Page is { IsCompleted: false } task)
                        {
                            (running ??= []).Add(task);
                        }
                    }

                    if (inlineProbed is { Count: > 0 })
                    {
                        foreach (var item in inlineProbed.Values)
                        {
                            if (!item.Task.IsCompleted)
                            {
                                (running ??= []).Add(item.Task);
                            }
                        }
                    }

                    if (running is { Count: > 0 })
                    {
                        await Task.WhenAny(running).WaitAsync(ct);
                    }
                }

                foreach (var entry in source.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (bailedNotSmaller)
                    {
                        break;
                    }

                    if (entry.FullName.EndsWith('/'))
                    {
                        pending.Enqueue(new Pending(entry, null, null, null, IsDirectory: true));
                        continue;
                    }

                    var isPage = pages.Contains(entry.FullName);
                    if (isPage)
                    {
                        await DrainCompletedHeadsAsync();
                        if (bailedNotSmaller)
                        {
                            break;
                        }

                        var preSlotLimit = lastSlotLimit == 1 && !lastSaturatesCores
                            ? Math.Min(ImageWorkGate.ConversionLimit, 2)
                            : lastSlotLimit;
                        var preMaxPending = preSlotLimit > 1 ? preSlotLimit + 1 : 1;
                        while (!bailedNotSmaller && pendingPages > 0 && (
                            pendingPages >= preMaxPending ||
                            Volatile.Read(ref activeEncodes) >= preSlotLimit))
                        {
                            if (pendingPages >= preMaxPending || pending.Peek().Page is null || pending.Peek().Page!.IsCompleted)
                            {
                                await DrainHeadAsync();
                            }
                            else
                            {
                                await WaitForAnyActiveAsync();
                            }

                            await DrainCompletedHeadsAsync();
                        }

                        if (bailedNotSmaller)
                        {
                            break;
                        }
                    }

                    expanded += entry.Length;
                    if (isPage && inlineProbed is not null && inlineProbed.Remove(entry.FullName, out var inlinePage) &&
                        inlinePage.Crc32 == entry.Crc32 && inlinePage.Length == entry.Length)
                    {
                        if (expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
                        {
                            inlinePage.Source.Dispose();
                            throw new InvalidDataException($"{entry.FullName} is too large to convert");
                        }

                        // Entry bytes and CRC were already validated when MiddleEntries read this entry
                        // from the same open archive; reuse the in-flight or completed task directly.
                        pendingPages++;
                        pending.Enqueue(new Pending(entry, null, inlinePage.Source, inlinePage.Task, IsDirectory: false));
                        continue;
                    }

                    if (isPage && probed is not null && probed.Remove(entry.FullName, out var carriedPage) &&
                        carriedPage.Crc32 == entry.Crc32 && carriedPage.Length == entry.Length)
                    {
                        // Still read: the limits and the read itself vouch for this file's bytes as they do
                        // for every other page; only the encode is saved. Converted pages drop the source
                        // buffer immediately; rejected pages keep it for WriteAsync to copy verbatim.
                        var carriedSource = ReadAllNative(entry, expanded);
                        if (carriedPage.Page.Converted)
                        {
                            carriedSource.Dispose();
                            carriedSource = null;
                        }

                        pendingPages++;
                        pending.Enqueue(new Pending(entry, null, carriedSource,
                            Task.FromResult<IReadOnlyList<PageConversion.Page>>([carriedPage.Page]), IsDirectory: false));
                        continue;
                    }

                    if (!isPage)
                    {
                        var bytes = ReadAll(entry, expanded);
                        pending.Enqueue(new Pending(entry, bytes, null, null, IsDirectory: false));
                        continue;
                    }

                    var raw = ReadAllNative(entry, expanded);
                    ConversionWeight weight;
                    Task<IReadOnlyList<PageConversion.Page>> page;
                    try
                    {
                        var extension = Path.GetExtension(entry.FullName);
                        weight = PageConversion.WeightOf(raw.Span, extension, settings, raw.OpenRead);
                        var incomingSlots = ImageWorkGate.InFlightSlotsFor(weight, background: true);
                        var incomingMaxPending = incomingSlots > 1 ? incomingSlots + 1 : 1;

                        while (!bailedNotSmaller && pendingPages > 0 && (
                            pendingPages >= incomingMaxPending ||
                            Volatile.Read(ref activeEncodes) >= incomingSlots ||
                            Volatile.Read(ref activeMegabytes) + weight.Megabytes > ImageWorkGate.BackgroundConversionBudgetMegabytes))
                        {
                            if (pendingPages >= incomingMaxPending || pending.Peek().Page is null || pending.Peek().Page!.IsCompleted)
                            {
                                await DrainHeadAsync();
                            }
                            else
                            {
                                await WaitForAnyActiveAsync();
                            }

                            await DrainCompletedHeadsAsync();
                        }

                        if (bailedNotSmaller)
                        {
                            raw.Dispose();
                            break;
                        }

                        var jxlThreads = ImageWorkGate.JxlThreadsFor(weight, background: true);
                        var maxSplitPieces = weight.SplitPieces;
                        Interlocked.Increment(ref activeEncodes);
                        Interlocked.Add(ref activeMegabytes, weight.Megabytes);
                        try
                        {
                            page = Task.Run(async () =>
                            {
                                try
                                {
                                    var encoded = await ImageWorkGate.RunConversionAsync(
                                        () =>
                                        {
                                            NotifyPageEncode(entry.FullName);
                                            return PageConversion.ConvertPageSpan(raw.Span, raw.OpenRead, extension, settings,
                                                jxlThreads, maxSplitPieces);
                                        },
                                        weight, encodes.Token, background: true);
                                    // Free the native source buffer as soon as the page is converted or split so it
                                    // is released before waiting in the reorder queue. Kept pages release it after
                                    // WriteAsync copies the original bytes into the output archive.
                                    if (encoded.Count > 1 || encoded[0].Converted)
                                    {
                                        raw.Dispose();
                                    }

                                    return encoded;
                                }
                                finally
                                {
                                    Interlocked.Decrement(ref activeEncodes);
                                    Interlocked.Add(ref activeMegabytes, -weight.Megabytes);
                                }
                            }, CancellationToken.None);
                        }
                        catch
                        {
                            Interlocked.Decrement(ref activeEncodes);
                            Interlocked.Add(ref activeMegabytes, -weight.Megabytes);
                            throw;
                        }

                        lastSlotLimit = incomingSlots;
                        lastSaturatesCores = weight.HeavySplit || weight.Avif || weight.MultiThreaded;
                    }
                    catch
                    {
                        raw.Dispose();
                        throw;
                    }

                    pendingPages++;
                    pending.Enqueue(new Pending(entry, null, raw, page, IsDirectory: false));
                }

                while (!bailedNotSmaller && pending.Count > 0)
                {
                    await DrainHeadAsync();
                }

                if (bailedNotSmaller)
                {
                    target.Dispose();
                }
                else
                {
                    if (comicInfo is var (infoEntry, infoBytes))
                    {
                        var newCount = order.Count + pieces.Values.Sum(n => n - 1);
                        var created = target.CreateEntry(infoEntry.FullName);
                        created.LastWriteTime = infoEntry.LastWriteTime;
                        written.Add(infoEntry.FullName);
                        await using var stream = created.Open();
                        await stream.WriteAsync(pieces.Count > 0 ? WithPageCount(infoBytes, newCount, pieces) : infoBytes, ct);
                    }

                    // On disk before any rename, so a crash never leaves a renamed archive whose data never
                    // landed, and clean, so the caller can drop it from the page cache. A copy that will not
                    // be kept is not worth the flush.
                    target.Dispose();
                    sameOrder = converted > 0 && SameOrder(order, renamed, written);
                    if (sameOrder && (pieces.Count > 0 || output.Length <= maxAllowedBytes))
                    {
                        output.Flush(flushToDisk: true);
                    }
                }
            }

            if (bailedNotSmaller || converted == 0)
            {
                TryDelete(partial);
                return Result(ArchiveConversionOutcome.NotSmaller);
            }

            if (!sameOrder)
            {
                TryDelete(partial);
                return Result(ArchiveConversionOutcome.NamesConflict);
            }

            var resultBytes = new FileInfo(partial).Length;
            if (pieces.Count == 0 && resultBytes > sourceBytes * (1 - PageConversion.MinFileSaving))
            {
                TryDelete(partial);
                return Result(ArchiveConversionOutcome.NotSmaller, resultBytes);
            }

            File.Move(partial, targetPath, overwrite: true);
            return Result(ArchiveConversionOutcome.Converted, resultBytes);
        }
        catch (Exception ex) when (ex is VipsException or InvalidDataException or EndOfStreamException)
        {
            TryDelete(partial);
            return Result(ArchiveConversionOutcome.Unreadable);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
        finally
        {
            // Encodes still queued behind a failed or bailed-out page must not outlive the call.
            await encodes.CancelAsync();
            var inFlight = pending.Select(p => p.Page).OfType<Task>();
            if (inlineProbed is { Count: > 0 })
            {
                inFlight = inFlight.Concat(inlineProbed.Values.Select(p => (Task)p.Task));
            }

            await Task.WhenAll(inFlight).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            while (pending.TryDequeue(out var leftover))
            {
                leftover.Source?.Dispose();
            }

            if (inlineProbed is { Count: > 0 })
            {
                foreach (var leftover in inlineProbed.Values)
                {
                    leftover.Source.Dispose();
                }

                inlineProbed.Clear();
            }
        }
    }

    /// <summary>An inline-probed middle page handed directly into the write pipeline without re-reading or re-encoding.</summary>
    private sealed record InlineProbed(
        uint Crc32, long Length, NativeByteBuffer Source, Task<IReadOnlyList<PageConversion.Page>> Task);

    /// <summary>An entry read and waiting to be written; <see cref="Bytes"/> is set only for non-page file entries.</summary>
    private sealed record Pending(
        ZipArchiveEntry Entry, byte[]? Bytes, NativeByteBuffer? Source,
        Task<IReadOnlyList<PageConversion.Page>>? Page, bool IsDirectory);

    private static bool IsComicInfo(ZipArchiveEntry entry) =>
        string.Equals(entry.FullName, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ComicInfo.xml with its PageCount set to the new count and its <c>Pages</c> block renumbered:
    /// a split page's first piece keeps its entry (FrontCover and all) minus the size and double-page
    /// attributes that no longer hold, and each further piece gets a bare entry. A block that cannot be
    /// renumbered goes. Anything that does not parse is left as it was.
    /// </summary>
    internal static byte[] WithPageCount(byte[] xml, int pageCount, IReadOnlyDictionary<int, int>? pieces = null)
    {
        try
        {
            var document = XDocument.Parse(LegacyText.Decode(xml), LoadOptions.PreserveWhitespace);

            if (document.Root is not { } root)
            {
                return xml;
            }

            var ns = root.Name.Namespace;
            if (root.Element(ns + "Pages") is { } pagesBlock && !RenumberPages(pagesBlock, pieces ?? new Dictionary<int, int>()))
            {
                pagesBlock.Remove();
            }

            var count = pageCount.ToString(CultureInfo.InvariantCulture);
            if (root.Element(ns + "PageCount") is { } existing)
            {
                existing.Value = count;
            }
            else
            {
                root.Add(new XElement(ns + "PageCount", count));
            }

            using var output = new MemoryStream();
            using (var writer = XmlWriter.Create(output, new XmlWriterSettings
                   {
                       Encoding = new System.Text.UTF8Encoding(false),
                       OmitXmlDeclaration = document.Declaration is null
                   }))
            {
                document.Save(writer);
            }

            return output.ToArray();
        }
        catch (XmlException)
        {
            return xml;
        }
    }

    private static bool RenumberPages(XElement block, IReadOnlyDictionary<int, int> pieces)
    {
        var ns = block.Name.Namespace;
        var entries = new List<(int Index, XElement Page)>();
        foreach (var page in block.Elements(ns + "Page"))
        {
            if (!int.TryParse((string?)page.Attribute("Image"), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                return false;
            }

            entries.Add((index, page));
        }

        var shift = 0;
        var renumbered = new List<XElement>();
        foreach (var (index, page) in entries.OrderBy(e => e.Index))
        {
            var count = pieces.TryGetValue(index, out var n) ? n : 1;
            var first = new XElement(page);
            first.SetAttributeValue("Image", (index + shift).ToString(CultureInfo.InvariantCulture));
            if (count > 1)
            {
                foreach (var stale in new[] { "DoublePage", "ImageWidth", "ImageHeight", "ImageSize" })
                {
                    first.Attribute(stale)?.Remove();
                }
            }

            renumbered.Add(first);
            for (var i = 1; i < count; i++)
            {
                renumbered.Add(new XElement(ns + "Page", new XAttribute("Image", (index + shift + i).ToString(CultureInfo.InvariantCulture))));
            }

            shift += count - 1;
        }

        block.ReplaceNodes(renumbered);
        return true;
    }

    private const int MaxProbeReads = 12;


    /// <summary>Whether any page is a strip taller than <paramref name="maxHeight"/>, read from page headers only.</summary>
    public static bool HasTallPage(ZipArchive zip, int maxHeight, CancellationToken ct) =>
        PageShapes(zip, ct).Any(p => TallPageSplitter.IsTall(p.Width, p.Height, maxHeight));

    /// <summary>
    /// Each page's index in reading order and its size, read from the first bytes of the page where the
    /// header is there and from the whole page otherwise. Pages no permitted loader reads are left out.
    /// </summary>
    public static IEnumerable<(int Index, int Width, int Height)> PageShapes(ZipArchive zip, CancellationToken ct)
    {
        var entries = zip.Entries
            .GroupBy(e => e.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var names = CbzReader.PageNames(zip);
        for (var i = 0; i < names.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(names[i], out var entry))
            {
                continue;
            }

            var prefix = new byte[(int)Math.Min(entry.Length, ImageCodec.HeaderPrefixBytes)];
            using (var stream = entry.Open())
            {
                stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
            }

            var shape = ImageCodec.TryShape(prefix);
            if (shape is null && entry.Length > prefix.Length)
            {
                using var whole = ReadAllNative(entry, entry.Length);
                shape = ImageCodec.TryShape(whole.Span);
            }

            if (shape is { } s)
            {
                yield return (i, s.Width, s.Height);
            }
        }
    }

    /// <summary>
    /// Whether a full conversion is worth running: encodes up to two pages over
    /// <see cref="PageConversion.MinPageBytes"/> from the middle third of the archive, one per source
    /// format when it mixes JPEG and PNG, and answers whether any came out smaller by the page floor.
    /// Anything it cannot read, or a file with nothing to probe, answers true so the full pass decides.
    /// When the settings split, any page that is a strip over the height answers true first.
    /// </summary>
    public static async Task<bool> ProbeAsync(string path, PageConversionSettings settings, CancellationToken ct) =>
        (await ProbePagesAsync(path, settings, ct)).Worth;

    /// <summary>
    /// <see cref="ProbeAsync"/>, keeping the pages it converted so the full pass does not encode them again.
    /// </summary>
    public static async Task<ArchiveProbe> ProbePagesAsync(string path, PageConversionSettings settings, CancellationToken ct)
    {
        try
        {
            List<MiddleEntry> picked;
            using (var zip = LegacyText.OpenZip(path))
            {
                if (settings.SplitHeight is { } height && HasTallPage(zip, height, ct))
                {
                    return ArchiveProbe.Run;
                }

                if (settings.SplitOnly)
                {
                    return new ArchiveProbe(false, []);
                }

                picked = MiddleEntries(zip, 3, ct);
            }

            try
            {
                var (worth, kept, rejected) = await ProbePickedCoreAsync(picked, settings, ct);
                return worth ? new ArchiveProbe(true, kept, rejected) : new ArchiveProbe(false, []);
            }
            finally
            {
                Dispose(picked);
            }
        }
        catch (Exception ex) when (ex is VipsException or InvalidDataException or EndOfStreamException or IOException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            return ArchiveProbe.Run;
        }
    }

    /// <summary>
    /// Encodes the first two picked pages in parallel via <see cref="Task.WhenAll"/>. When both convert or
    /// the single converting page already clears <see cref="PageConversion.MinFileSaving"/> across all three
    /// candidates, returns immediately carrying both converted and rejected decisions; when neither converts,
    /// stops immediately; only when one barely passes and one fails does it encode the third tie-breaker page.
    /// </summary>
    private static async Task<(bool Worth, List<ProbedPage> Kept, List<ProbedPage> Rejected)> ProbePickedCoreAsync(
        List<MiddleEntry> picked, PageConversionSettings settings, CancellationToken ct)
    {
        if (picked.Count == 0)
        {
            return (true, [], []);
        }

        var initialCount = Math.Min(2, picked.Count);
        var initialInputBytes = 0L;
        for (var i = 0; i < initialCount; i++)
        {
            initialInputBytes += picked[i].Length;
        }

        Task<PageConversion.Page> EncodeOne(MiddleEntry entry, CancellationToken token) => Task.Run(() =>
        {
            var weight = PageConversion.WeightOf(entry.Buffer.Span, entry.Extension, settings, entry.Buffer.OpenRead);
            var jxlThreads = ImageWorkGate.JxlThreadsFor(weight, background: true);
            return ImageWorkGate.RunConversionAsync(
                () =>
                {
                    NotifyPageEncode(entry.Name);
                    return PageConversion.ConvertSpan(
                        entry.Buffer.Span, entry.Buffer.OpenRead, entry.Extension, settings, jxlThreads);
                },
                weight, token, background: true);
        }, token);

        var initialTasks = new Task<PageConversion.Page>[initialCount];
        for (var i = 0; i < initialCount; i++)
        {
            initialTasks[i] = EncodeOne(picked[i], ct);
        }

        var initialResults = await Task.WhenAll(initialTasks);
        var kept = new List<ProbedPage>(picked.Count);
        var rejected = new List<ProbedPage>(picked.Count);
        var savedBytes = 0L;
        for (var i = 0; i < initialCount; i++)
        {
            var entry = picked[i];
            var page = initialResults[i];
            if (page.Converted)
            {
                kept.Add(new ProbedPage(entry.Name, entry.Crc32, entry.Length, page));
                savedBytes += entry.Length - page.Bytes.Length;
            }
            else
            {
                rejected.Add(new ProbedPage(entry.Name, entry.Crc32, entry.Length, page));
            }
        }

        if (kept.Count == 0)
        {
            return (false, [], rejected);
        }

        if (kept.Count == initialCount || picked.Count < 3)
        {
            return (true, kept, rejected);
        }

        // If the single converting page already saves >= MinFileSaving across all 3 candidates,
        // the outcome is guaranteed true even if the 3rd page failed, so skip the serial tie-breaker.
        var totalInputBytes = initialInputBytes + picked[2].Length;
        if (savedBytes >= totalInputBytes * PageConversion.MinFileSaving)
        {
            return (true, kept, rejected);
        }

        var third = picked[2];
        var thirdPage = await EncodeOne(third, ct);
        if (thirdPage.Converted)
        {
            kept.Add(new ProbedPage(third.Name, third.Crc32, third.Length, thirdPage));
            return (true, kept, rejected);
        }

        rejected.Add(new ProbedPage(third.Name, third.Crc32, third.Length, thirdPage));
        return (false, kept, rejected);
    }

    /// <summary>
    /// Up to <paramref name="wanted"/> JPEG or PNG pages of at least <see cref="PageConversion.MinPageBytes"/>
    /// from the middle third of the archive, so never a cover or a credits page. When the archive mixes
    /// the two formats the pages alternate between them. Reads at most twelve entries. Throws what
    /// reading a damaged archive throws.
    /// </summary>
    public static List<(byte[] Bytes, string Extension)> MiddlePages(ZipArchive zip, int wanted, CancellationToken ct)
    {
        var picked = MiddleEntries(zip, wanted, ct);
        try
        {
            return picked.Select(p => (p.Buffer.Span.ToArray(), p.Extension)).ToList();
        }
        finally
        {
            Dispose(picked);
        }
    }

    /// <summary>
    /// A page <see cref="MiddleEntries"/> picked, in a native buffer the caller frees, with what its zip
    /// directory entry says about it.
    /// </summary>
    internal sealed record MiddleEntry(string Name, uint Crc32, long Length, NativeByteBuffer Buffer, string Extension);

    private static void Dispose(IEnumerable<MiddleEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.Buffer.Dispose();
        }
    }

    /// <inheritdoc cref="MiddlePages"/>
    internal static List<MiddleEntry> MiddleEntries(ZipArchive zip, int wanted, CancellationToken ct)
    {
        var formats = new Dictionary<string, List<MiddleEntry>>(StringComparer.Ordinal);
        try
        {
            return PickMiddleEntries(zip, wanted, formats, ct);
        }
        catch
        {
            Dispose(formats.Values.SelectMany(l => l));
            throw;
        }
    }

    /// <summary>
    /// Fills <paramref name="formats"/> with every page read and kept, frees the pages read but not kept, and
    /// returns the pages picked from it. Pages left in <paramref name="formats"/> and not picked are freed too.
    /// </summary>
    private static List<MiddleEntry> PickMiddleEntries(ZipArchive zip, int wanted,
        Dictionary<string, List<MiddleEntry>> formats, CancellationToken ct)
    {
        var order = CbzReader.PageNames(zip);
        var entries = zip.Entries
            .GroupBy(e => e.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var looked = 0;
        for (var i = order.Count / 3; i < Math.Max(order.Count / 3 + 1, order.Count * 2 / 3); i++)
        {
            ct.ThrowIfCancellationRequested();
            if ((formats.Count == 2 && formats.Values.Sum(l => l.Count) >= wanted) || looked >= MaxProbeReads)
            {
                break;
            }

            if (i >= order.Count || !entries.TryGetValue(order[i], out var entry) || entry.Length < PageConversion.MinPageBytes)
            {
                continue;
            }

            // Enough pages of a format are all it needs of that one; read on only for the other.
            if (ExtensionFormat(entry.FullName) is { } named && formats.TryGetValue(named, out var have) && have.Count >= wanted)
            {
                continue;
            }

            looked++;
            var buffer = ReadAllNative(entry, entry.Length);
            var extension = Path.GetExtension(entry.FullName);
            var format = PageConversion.FormatOf(buffer.Span, extension);
            if (format is "jpg" or "png")
            {
                var list = formats.TryGetValue(format, out var found) ? found : formats[format] = [];
                if (list.Count < wanted)
                {
                    list.Add(new MiddleEntry(entry.FullName, entry.Crc32, entry.Length, buffer, extension));
                    continue;
                }
            }

            buffer.Dispose();
        }

        var picked = new List<MiddleEntry>();
        for (var round = 0; picked.Count < wanted && formats.Values.Any(l => l.Count > round); round++)
        {
            foreach (var list in formats.Values)
            {
                if (round < list.Count && picked.Count < wanted)
                {
                    picked.Add(list[round]);
                }
            }
        }

        Dispose(formats.Values.SelectMany(l => l).Except(picked));
        return picked;
    }

    private static string? ExtensionFormat(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "jpg",
        ".png" => "png",
        _ => null
    };

    /// <summary>
    /// The written archive has to list the same pages in the same order, each under its new name,
    /// and no two entries may share a name. Checked on the names as they were written, the same list
    /// and order <see cref="CbzReader.PageNames(ZipArchive)"/> reads back from the archive.
    /// </summary>
    internal static bool SameOrder(List<string> order, Dictionary<string, IReadOnlyList<string>> renamed, List<string> written)
    {
        if (written.Distinct(StringComparer.OrdinalIgnoreCase).Count() != written.Count)
        {
            return false;
        }

        var expected = order.SelectMany(n => renamed.TryGetValue(n, out var names) ? names : [n]);
        return written.Where(CbzReader.IsImage).Order(NaturalFileNameComparer.Instance)
            .SequenceEqual(expected, StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads an entry to the end, so the zip's checksum is checked, into a buffer of exactly the size
    /// its header declares. The health scan's limits are checked before allocating, since the header
    /// of an imported archive can declare anything.
    /// </summary>
    private static byte[] ReadAll(ZipArchiveEntry entry, long expanded)
    {
        if (entry.Length > ArchiveHealthAnalyzer.MaxEntryBytes || expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
        {
            throw new InvalidDataException($"{entry.FullName} is too large to convert");
        }

        var bytes = new byte[entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException($"{entry.FullName} is longer than its header says");
        }

        return bytes;
    }

    /// <summary><see cref="ReadAll"/> into an exact-sized native buffer, which keeps page-sized arrays off the LOH.</summary>
    private static NativeByteBuffer ReadAllNative(ZipArchiveEntry entry, long expanded)
    {
        if (entry.Length > ArchiveHealthAnalyzer.MaxEntryBytes || expanded > ArchiveHealthAnalyzer.MaxExpandedBytes)
        {
            throw new InvalidDataException($"{entry.FullName} is too large to convert");
        }

        var buffer = NativeByteBuffer.Allocate((int)entry.Length);
        try
        {
            using var stream = entry.Open();
            stream.ReadExactly(buffer.WritableSpan);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidDataException($"{entry.FullName} is longer than its header says");
            }

            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
