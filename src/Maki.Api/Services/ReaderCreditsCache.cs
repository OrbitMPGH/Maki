namespace Maki.Api.Services;

public sealed class ReaderCreditsCache(
    ReaderArchiveCache archives, IPageTextReader text, CreditStore store, CreditStrips strips, CreditBank bank,
    CreditNoticeStore notices, ILogger<ReaderCreditsCache> logger) {
    const int MaxResults = 512;
    const int MaxStrips = 64;
    const int ProbePages = 2;
    const int MaxBankTries = 4;
    readonly ConcurrentDictionary<string, Lazy<Task<CreditPages>>> _results = new();
    readonly ConcurrentDictionary<string, Lazy<Task<CreditDetector.Edges>>> _strips = new();
    readonly ConcurrentQueue<KeyValuePair<string, Lazy<Task<CreditDetector.Edges>>>> _stripOrder = new();
    int _decoding;
    int _peakDecoding;
    long _lastUsedTicks;
    int _active;
    internal bool IsActive => Volatile.Read(ref _active) > 0;
    void Touch() => Volatile.Write(ref _lastUsedTicks, UtcNow.Ticks);
    public bool ReleaseIfIdle(TimeSpan idleFor) {
        if (Volatile.Read(ref _active) > 0 || Volatile.Read(ref _decoding) > 0 || (_results.IsEmpty && _strips.IsEmpty))
            return false;
        if (UtcNow.Ticks - Volatile.Read(ref _lastUsedTicks) < idleFor.Ticks) return false;

        foreach (var entry in _results)
            if (!entry.Value.IsValueCreated || entry.Value.Value.IsCompleted) _results.TryRemove(entry);
        _strips.Clear();
        while (_stripOrder.TryDequeue(out _)) {
        }
        return true;
    }

    internal int PeakDecoding => Volatile.Read(ref _peakDecoding);
    public static bool Applies(ReaderService.ChapterSlice slice) =>
        !ComicFile.IsPdf(slice.ArchivePath) && slice.PageCount >= CreditDetector.MinPages;
    public static bool Usable(ReaderService.ChapterSlice slice) =>
        !ComicFile.IsPdf(slice.ArchivePath) && slice.PageCount >= CreditDetector.MinReferencePages;
    public async Task<CreditPages> FindAsync(
        ReaderService.ChapterSlice chapter, IReadOnlyList<ReaderService.ChapterSlice> references, CancellationToken ct,
        int parallelism = 0) =>
        (await SearchAsync(chapter, references, ct, parallelism)).Found;
    public async Task<(CreditPages Found, bool Failed)> SearchAsync(
        ReaderService.ChapterSlice chapter, IReadOnlyList<ReaderService.ChapterSlice> references, CancellationToken ct,
        int parallelism = 0) {
        if (!Applies(chapter)) return (CreditPages.None, false);
        Interlocked.Increment(ref _active);
        Touch();
        try { return await SearchAppliedAsync(chapter, references, ct, parallelism); } finally {
            Touch();
            Interlocked.Decrement(ref _active);
        }
    }

    async Task<(CreditPages Found, bool Failed)> SearchAppliedAsync(
        ReaderService.ChapterSlice chapter, IReadOnlyList<ReaderService.ChapterSlice> references, CancellationToken ct,
        int parallelism) {

        var usable = references.Where(Usable).ToList();
        var entries = await bank.EntriesAsync(ct);
        if (usable.Count == 0 && entries.Count == 0) return (CreditPages.None, false);

        var key = string.Join('|', usable.Select(Key).Prepend(Key(chapter))) +
            $"|bank{CreditBank.NewestId(entries)}|n{notices.Generation}";
        if (_results.Count >= MaxResults) _results.Clear();

        var run = _results.GetOrAdd(key, _ => {
            var pace = new Pace { Sequential = parallelism == 1 };
            return new PacedRun(pace, async () => {
                try { return await RunAsync(chapter, usable, parallelism > 0 ? parallelism : ImageWorkGate.Parallelism, pace); } finally { Touch(); }
            });
        });

        if (parallelism != 1 && run is PacedRun joined) joined.Pace.Sequential = false;
        try { return (await run.Value.WaitAsync(ct), false); } catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) {
            _results.TryRemove(new KeyValuePair<string, Lazy<Task<CreditPages>>>(key, run));
            logger.LogDebug(e, "Credit page search failed for chapter {ChapterId}", chapter.Chapter.Id);
            await TryAsync(() => store.SaveFailedAsync(chapter, CancellationToken.None), chapter);
            return (CreditPages.None, true);
        }
    }

    int _warming;
    public bool Warm(ReaderService.ChapterSlice chapter, IReadOnlyList<ReaderService.ChapterSlice> references) {
        if (Interlocked.CompareExchange(ref _warming, 1, 0) != 0) return false;
        _ = Task.Run(async () => {
            try { await FindAsync(chapter, references, CancellationToken.None); } finally { Volatile.Write(ref _warming, 0); }
        });
        return true;
    }

    public async Task<bool?> ProbeAsync(ReaderService.ChapterSlice slice, CancellationToken ct) {
        Interlocked.Increment(ref _active);
        Touch();
        try { return await ProbeTextAsync(slice, ct); } finally {
            Touch();
            Interlocked.Decrement(ref _active);
        }
    }

    async Task<bool?> ProbeTextAsync(ReaderService.ChapterSlice slice, CancellationToken ct) {
        if (!text.Available || ComicFile.IsPdf(slice.ArchivePath)) return false;
        var count = slice.Pages.Count;
        var pages = Enumerable.Range(0, Min(ProbePages, count))
            .Concat(Enumerable.Range(Max(0, count - ProbePages), Min(ProbePages, count)))
            .Distinct();
        foreach (var index in pages) {
            ct.ThrowIfCancellationRequested();
            var bytes = await ReadAsync(slice.ArchivePath, slice.Pages[index], ct);
            if (bytes is null) return null;
            var scanlator = await text.IsScanlatorAsync(bytes, 1, colour: false, ct);
            if (scanlator is null && !text.Available) return false;
            if (scanlator == true) return true;
        }
        return false;
    }

    static string Key(ReaderService.ChapterSlice slice) => slice.EdgeKey ?? ReaderRecapCache.Key(slice);
    class Pace {
        public volatile bool Sequential;
    }

    class PacedRun(Pace pace, Func<Task<CreditPages>> run) : Lazy<Task<CreditPages>>(run) {
        public Pace Pace => pace;
    }

    async Task<CreditPages> RunAsync(ReaderService.ChapterSlice chapter, IReadOnlyList<ReaderService.ChapterSlice> references, int parallelism, Pace pace) {
        var watch = Stopwatch.StartNew();
        var generation = notices.Generation;
        var slices = references.Prepend(chapter).ToList();
        var edges = new CreditDetector.Edges[slices.Count];
        var next = 0;
        while (next < slices.Count && pace.Sequential) {
            edges[next] = await EdgesAsync(slices[next], parallelism, pace);
            next++;
        }
        var rest = await Task.WhenAll(slices.Skip(next).Select(s => EdgesAsync(s, parallelism, pace)));
        rest.CopyTo(edges, next);
        var repeated = CreditDetector.Candidates(chapter.PageCount, edges[0], edges[1..]);

        var entries = await bank.EntriesAsync(CancellationToken.None);
        var nearby = references.Select(r => r.Chapter.Id).Append(chapter.Chapter.Id).ToHashSet();
        bool Eligible(CreditBank.Entry e) => e.SourceChapterId is not { } source || !nearby.Contains(source);
        List<JudgedCandidate> judged = [];
        async Task<(IReadOnlyList<CreditCandidate> Candidates, int Accepted, CreditBank.Match? Bank)> JudgeEdgeAsync(bool tail, IReadOnlyList<CreditCandidate> fromRepetition) {

            var lonePartial = tail && OnlyPartial(fromRepetition);
            if (fromRepetition.Count > 0 && !lonePartial)
                return (fromRepetition, await AcceptedAsync(chapter, edges[0], fromRepetition, tail, judged, fromBank: false), null);
            if (await BankAsync(tail) is { } fromBank) return fromBank;
            return lonePartial
                ? (fromRepetition, await AcceptedAsync(chapter, edges[0], fromRepetition, tail, judged, fromBank: false), null)
                : ([], 0, null);
        }
        async Task<(IReadOnlyList<CreditCandidate> Candidates, int Accepted, CreditBank.Match? Bank)?> BankAsync(bool tail) {

            var tried = 0;
            await foreach (var match in bank.MatchesAsync(chapter.PageCount, edges[0], tail, entries, Eligible)) {
                var accepted = await AcceptedAsync(chapter, edges[0], match.Candidates, tail, judged, fromBank: true);
                if (accepted > 0) return (match.Candidates, accepted, match);
                if (++tried >= MaxBankTries) break;
            }
            return null;
        }
        var (headCandidates, head, headBank) = await JudgeEdgeAsync(tail: false, repeated.Head);
        var (tailCandidates, tail, tailBank) = await JudgeEdgeAsync(tail: true, repeated.Tail);
        var candidates = new CreditCandidates(chapter.PageCount, headCandidates, tailCandidates);

        var judge = text.Available ? CreditJudge.Ocr : CreditJudge.Colour;
        var found = CreditDetector.Settle(candidates, head, tail);
        logger.LogDebug("Credit page search for chapter {ChapterId} took {Ms} ms: {Found}",
            chapter.Chapter.Id, watch.ElapsedMilliseconds, found);
        await TryAsync(() => store.SaveAsync(chapter, CreditStore.ReferencesKey(references), found, judge, judged,
            CancellationToken.None, bankSeen: CreditBank.NewestId(entries)), chapter);
        await TryAsync(() => notices.SaveLinksAsync(chapter.Chapter.Id, chapter.Series.Id, judged, CancellationToken.None), chapter);

        await TryAsync(() => notices.RequeueIfChangedAsync(chapter.Chapter.Id, generation,
            judged.Where(j => j.NoticeId is not null).Select(j => j.NoticeId!.Value).ToList(), CancellationToken.None), chapter);
        await TryAsync(() => LearnAsync(chapter, edges[0], candidates, judged, (headBank, head), (tailBank, tail)), chapter);
        return found;
    }

    async Task LearnAsync(ReaderService.ChapterSlice chapter, CreditDetector.Edges edges, CreditCandidates candidates,
        List<JudgedCandidate> judged, params (CreditBank.Match? Bank, int Accepted)[] sides) {
        for (var side = 0; side < sides.Length; side++) {
            var tail = side == 1;
            var (match, accepted) = sides[side];
            if (accepted == 0) continue;
            if (match is not null) {
                await bank.CountHitAsync(match.EntryId, CancellationToken.None);
                continue;
            }
            var first = (tail ? candidates.Tail : candidates.Head)[0];
            var read = judged.FirstOrDefault(j => j.Tail == tail && j.Page == first.Page && !j.FromBank);

            if (first.Page == 0 && (!tail || first.Share >= 1) && read is { Accepted: true, Text: not null })
                await bank.SeedAsync(chapter, edges, tail, CancellationToken.None);
        }
    }

    internal static bool OnlyPartial(IReadOnlyList<CreditCandidate> edge) => edge is [{ Page: 0, Share: < 1 }];
    async Task TryAsync(Func<Task> write, ReaderService.ChapterSlice chapter) {
        try { await write(); } catch (Exception e) {

            logger.LogDebug(e, "Could not store the credit answer for chapter {ChapterId}", chapter.Chapter.Id);
        }
    }

    async Task<int> AcceptedAsync(
        ReaderService.ChapterSlice slice, CreditDetector.Edges edges, IReadOnlyList<CreditCandidate> edge, bool tail,
        List<JudgedCandidate> judged, bool fromBank) {
        for (var c = 0; c < edge.Count; c++) {
            var (accepted, read, notice) = await IsScanlatorAsync(slice, edges, edge[c], tail, fromBank);

            accepted &= !fromBank || read is not null;
            judged.Add(new JudgedCandidate(tail, edge[c].Page, edge[c].Share, edge[c].Colour, read, accepted, fromBank, notice));
            if (!accepted) return c;
        }
        return edge.Count;
    }

    async Task<(bool Accepted, string? Text, int? Notice)> IsScanlatorAsync(ReaderService.ChapterSlice slice, CreditDetector.Edges edges, CreditCandidate candidate, bool tail, bool fromBank) {
        if (!text.Available) return (candidate.Colour, null, null);
        var at = slice.StartPage + (tail ? slice.PageCount - 1 - candidate.Page : candidate.Page);

        var bottom = tail && candidate.Share < 1;
        async Task<string?> ReadTextAsync(CancellationToken ct) {
            var bytes = await ReadAsync(slice.ArchivePath, slice.Pages[at], ct);
            if (bytes is null) return null;
            return bottom ? await text.ReadBottomAsync(bytes, candidate.Share, ct) : await text.ReadAsync(bytes, candidate.Share, ct);
        }
        if (CreditNotices.RegionOf(edges, tail, candidate) is not { } region || slice.Entries is not { } entries || at >= entries.Count) {
            var read = await ReadTextAsync(CancellationToken.None);
            return read is null ? (candidate.Colour, null, null) : (CreditText.IsScanlator(read, candidate.Colour), read, null);
        }
        var entry = entries[at];
        CreditNoticeStore.Verdict verdict;
        try {
            verdict = await notices.JudgeAsync(
                new CreditNoticeStore.Query(region.Rows, region.Height, candidate.Share >= 1, candidate.Share, entry.Crc, entry.Length, candidate.Colour, fromBank, slice.Chapter.Id, bottom),
                ReadTextAsync, CancellationToken.None);
        } catch (Exception e) when (e is not OperationCanceledException) {

            logger.LogWarning(e, "The credit notice store failed for chapter {ChapterId}; reading the page instead", slice.Chapter.Id);
            var read = await ReadTextAsync(CancellationToken.None);
            return read is null ? (candidate.Colour, null, null) : (CreditText.IsScanlator(read, candidate.Colour), read, null);
        }
        return verdict.Text is null ? (candidate.Colour, null, null) : (verdict.Accepted, verdict.Text, verdict.NoticeId);
    }

    async Task<byte[]?> ReadAsync(string archivePath, string entry, CancellationToken ct) {
        await using var source = await archives.OpenPageUnmarkedAsync(archivePath, entry, ct);
        if (source is null) return null;
        return await PooledStreams.ReadAllBytesAsync(source, "credit-page", ct);
    }

    async Task<CreditDetector.Edges> EdgesAsync(ReaderService.ChapterSlice slice, int parallelism, Pace pace) {
        var key = Key(slice);
        if (!_strips.TryGetValue(key, out var strip)) {
            var fresh = new Lazy<Task<CreditDetector.Edges>>(() => LoadEdgesAsync(slice, parallelism, pace));
            strip = _strips.GetOrAdd(key, fresh);
            if (ReferenceEquals(strip, fresh)) {
                _stripOrder.Enqueue(new(key, fresh));
                while (_strips.Count > MaxStrips && _stripOrder.TryDequeue(out var oldest)) _strips.TryRemove(oldest);
            }
        }
        try { return await strip.Value; } catch {
            _strips.TryRemove(new KeyValuePair<string, Lazy<Task<CreditDetector.Edges>>>(key, strip));
            throw;
        }
    }

    async Task<CreditDetector.Edges> LoadEdgesAsync(ReaderService.ChapterSlice slice, int parallelism, Pace pace) {
        if (slice.EdgeKey is { } edgeKey && strips.Read(edgeKey) is { } stored) return stored;
        CreditDetector.Edges edges;
        if (pace.Sequential) {
            var first = await ShrinkEdgeAsync(slice, tail: false, parallelism);
            edges = new CreditDetector.Edges(first, await ShrinkEdgeAsync(slice, tail: true, parallelism));
        } else {
            var head = ShrinkEdgeAsync(slice, tail: false, parallelism);
            var tail = ShrinkEdgeAsync(slice, tail: true, parallelism);
            edges = new CreditDetector.Edges(await head, await tail);
        }
        if (slice.EdgeKey is { } key) strips.Write(key, edges);
        return edges;
    }

    async Task<CreditDetector.Edge> ShrinkEdgeAsync(ReaderService.ChapterSlice slice, bool tail, int parallelism) {
        var limit = Min(CreditDetector.EdgePages, slice.PageCount);
        List<CreditPage?> pages = [];
        var rows = 0;
        while (rows < CreditDetector.EdgeRows && pages.Count < limit) {
            var typical = pages.Count == 0 ? 0 : Max(1, rows / pages.Count);
            var want = typical == 0
                ? 1
                : Clamp((CreditDetector.EdgeRows - rows + typical - 1) / typical, 1, limit - pages.Count);
            var batch = new CreditPage?[want];
            var from = pages.Count;
            await Parallel.ForAsync(0, want, new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                async (index, token) => {
                    var at = from + index;
                    batch[index] = await ShrinkAsync(slice, tail ? slice.PageCount - 1 - at : at, token);
                });
            foreach (var page in batch) {
                pages.Add(page);
                if (page is null) return CreditDetector.Edge.Of(pages, tail);
                rows += page.Height;
            }
        }
        return CreditDetector.Edge.Of(pages, tail);
    }

    async Task<CreditPage?> ShrinkAsync(ReaderService.ChapterSlice slice, int index, CancellationToken ct) {
        var entry = slice.Pages[slice.StartPage + index];
        return await ImageWorkGate.RunAsync<CreditPage?>(async () => {
            var now = Interlocked.Increment(ref _decoding);
            int peak;
            while (now > (peak = Volatile.Read(ref _peakDecoding)) &&
                   Interlocked.CompareExchange(ref _peakDecoding, now, peak) != peak) {
            }
            try {
                await using var source = await archives.OpenPageUnmarkedAsync(slice.ArchivePath, entry, ct);
                if (source is null) return null;
                try { return CreditDetector.Shrink(source); } catch (Exception e) when (e is not OperationCanceledException) { return null; }
            } finally { Interlocked.Decrement(ref _decoding); }
        }, ct);
    }
}
