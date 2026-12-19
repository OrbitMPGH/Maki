namespace Maki.Core.Sources;

public sealed record ReconcileEntry(decimal Number, string? Title, int? Pages);

public sealed record ReconcileListing(string Mapping, IReadOnlyList<ReconcileEntry> Entries);

public enum FoldState { Plain, Keep, AgreedSplit, Merged, Pending }

public sealed record PageRatio(string WholeMapping, string PartsMapping, double Ratio, string Verdict, double Scale);

public sealed class FloorDecision(decimal floor)
{
    public decimal Floor { get; } = floor;
    public FoldState State { get; internal set; } = FoldState.Plain;
    public bool Fold { get; internal set; }
    public string Reason { get; internal set; } = string.Empty;
    public string? Certified { get; internal set; }
    public Dictionary<string, IReadOnlyList<decimal>> Parts { get; } = [];
    public List<string> Wholes { get; } = [];
    public Dictionary<string, string> Aliases { get; } = [];
    public List<PageRatio> Ratios { get; } = [];
    public List<(string Mapping, decimal Number)> Calibration { get; } = [];
    public string? Nominated { get; internal set; }
    public List<PageCheck> PageChecks { get; } = [];
    public Dictionary<string, IReadOnlyList<decimal>> Held { get; } = [];
    public Dictionary<string, IReadOnlyList<decimal>> Waiting { get; } = [];
    public List<(string Mapping, decimal Number)> MissingPages { get; } = [];
}

public sealed record PageCheck(
    string WholeMapping, string PartsMapping, string Verdict, IReadOnlyList<double> Shares, double Cover, string Method = "pages");

public sealed record PageEvidence(IReadOnlyList<ulong> Pages, IReadOnlyList<ulong>? Strip);

// Pure per-floor sub-chapter reconciliation (port of reconcile.py; tests hold it to the labelled corpus).
// Page counts nominate a merge; CheckPages confirms it against actual page/strip hashes.
public static partial class ChapterReconciler
{
    public const double Low = 0.75;
    public const double High = 1.45;
    public const double HighCertified = 1.75;

    private const double WholeOverPart = 1.15;
    private const int AliasPages = 2;
    private const int PairFloors = 3;
    private const double TinyTail = 0.5;
    private const int ScaleFloors = 3;
    private const int ScaleFloorsMax = 6;
    private const double ScaleSpread = 1.35;
    private const double ScaleSame = 1.15;

    [GeneratedRegex(
        @"\b(omake|extras?|special|bonus|side[- ]?story|gaiden|twitter|afterword|illustrations?|4-?koma|interlude|preview|pilot|prototype)\b|番外|おまけ|特別|卷末",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExtraTitle();

    [GeneratedRegex(@"\b(?:part|pt)\.?\s*(\d+)\b|\((\d)\)\s*$|\[(\d)\]\s*$|[-–]\s*(\d)\s*$|前編|中編|後編", RegexOptions.IgnoreCase)]
    private static partial Regex PartMarker();

    [GeneratedRegex(@"^\s*(?:chapter|ch\.?|episode|ep\.?)\s*\d+(?:\.\d+)?\s*[:\-–]?\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterLabel();

    [GeneratedRegex(@"^[(\[][^()\[\]]*[)\]]\z")]
    private static partial Regex BracketTag();

    private static readonly char[] StemTrim = [' ', '-', '–', ':', '(', ')', '[', ']'];

    public static IReadOnlyDictionary<decimal, FloorDecision> Decide(
        IReadOnlyList<ReconcileListing> listings, IReadOnlyCollection<decimal>? publisherNumbers = null,
        decimal? settledBelow = null)
    {
        var publisher = (publisherNumbers ?? []).GroupBy(decimal.Floor).ToDictionary(g => g.Key, g => g.Distinct().Count());
        var extras = ExtraNumbers(listings);
        var floors = listings.SelectMany(l => l.Entries).Select(e => decimal.Floor(e.Number)).Distinct().Order().ToList();
        var lastFloor = floors.Count > 0 ? floors[^1] : 0m;
        var settled = settledBelow ?? lastFloor;
        var decisions = new Dictionary<decimal, FloorDecision>();
        var scales = new Scales(listings, lastFloor);
        var pairVotes = new Dictionary<(string Whole, string Parts), int[]>();
        var pending = new List<(FloorDecision Decision, List<string> Wholes, OrderedDictionary<string, List<ReconcileEntry>> Runs)>();

        foreach (var floor in floors)
        {
            var d = new FloorDecision(floor);
            decisions[floor] = d;
            var wholes = new OrderedDictionary<string, ReconcileEntry>();
            var runs = new OrderedDictionary<string, List<ReconcileEntry>>();
            var firstRuns = new OrderedDictionary<string, List<ReconcileEntry>>();
            foreach (var listing in listings)
            {
                var (whole, run, firstRun) = RunOf(listing.Entries, floor, extras, keepTail: false);
                if (whole is not null) wholes[listing.Mapping] = whole;
                if (run.Count > 0) runs[listing.Mapping] = run;
                if (firstRun.Count > 0) firstRuns[listing.Mapping] = firstRun;
            }

            if (runs.Count == 0 && firstRuns.Count == 0) continue;
            if (floor == 0) { Settle(d, FoldState.Keep, "prologueNumbering"); continue; }

            (Verdict Verdict, int K, double? Ratio, double Scale) Check(
                string wholeMapping, ReconcileEntry whole, string partsMapping, List<ReconcileEntry> run, double high)
            {
                var scale = scales.Of(wholeMapping, partsMapping);
                if (scale.State == ScaleState.Unstable) return (Verdict.Unscaled, run.Count, null, 1);
                if (scale.State == ScaleState.Pending)
                {
                    foreach (var needed in scale.Needed.Where(n => !d.Calibration.Contains(n))) d.Calibration.Add(needed);
                    return (Verdict.Unknown, run.Count, null, 1);
                }

                var (verdict, k, ratio) = Verify(whole, run, high, scale.Factor);
                return (verdict, k, ratio, scale.Factor);
            }

            // "f, f.2" with no f.1: treat f as part 1 when another source's whole matches or titles have part markers.
            var aliasPending = new OrderedDictionary<string, List<ReconcileEntry>>();
            foreach (var (mapping, firstRun) in firstRuns)
            {
                var titled = firstRun.Any(e => IsPartMarker(e.Title));
                var checks = wholes.Where(w => w.Key != mapping)
                    .Select(w => Check(w.Key, w.Value, mapping, firstRun, titled ? HighCertified : High).Verdict)
                    .ToList();
                if (checks.Contains(Verdict.Merged) || (titled && wholes.Count == 1))
                {
                    runs[mapping] = firstRun;
                    wholes.Remove(mapping);
                    d.Aliases[mapping] = "part1";
                }
                else if (checks.Contains(Verdict.Unknown))
                {
                    aliasPending[mapping] = firstRun;
                }
            }

            var longRuns = new OrderedDictionary<string, List<ReconcileEntry>>();
            foreach (var (mapping, run) in runs)
                if (run.Count >= 2) longRuns[mapping] = run;

            if (longRuns.Count == 0)
            {
                if (aliasPending.Count > 0)
                {
                    Settle(d, FoldState.Pending, "needsPageCountPart1");
                    d.Wholes.AddRange(wholes.Keys.Where(m => !aliasPending.ContainsKey(m)));
                    AddParts(d, aliasPending, int.MaxValue);
                }
                else Settle(d, FoldState.Keep, "loneSubChapter");
                continue;
            }

            if (wholes.Count == 0)
            {
                Settle(d, FoldState.AgreedSplit, floor < settled ? "agreedSplit" : "agreedSplitNewest", fold: floor < settled);
                AddParts(d, longRuns, int.MaxValue);
                continue;
            }

            var certified = Certified(publisher, floor, longRuns);
            var high = certified is null ? High : HighCertified;
            if (floor >= lastFloor && certified is null)
            {
                // Trailing x.1/x.2 on the newest floor are often epilogues/specials.
                Settle(d, FoldState.Keep, "lastChapter");
                continue;
            }

            var merged = new List<(string Mapping, int K)>();
            var against = new List<string>();
            var repeats = new List<string>();
            int unscaled = 0, waits = 0;
            foreach (var (wholeMapping, whole) in wholes)
            {
                var verdicts = new List<(Verdict Verdict, int K)>();
                foreach (var (partsMapping, run) in longRuns)
                {
                    var check = Check(wholeMapping, whole, partsMapping, run, high);
                    if (check.Verdict == Verdict.Unscaled) { unscaled++; continue; }
                    if (check.Verdict == Verdict.Unknown) waits++;
                    if (check.Ratio is { } ratio)
                        d.Ratios.Add(new PageRatio(wholeMapping, partsMapping, Math.Round(ratio, 2), check.Verdict.ToString(), Math.Round(check.Scale, 2)));

                    verdicts.Add((check.Verdict, check.K));
                    if (check.Verdict == Verdict.Merged) Votes(pairVotes, wholeMapping, partsMapping)[0]++;
                    else if (check.Verdict != Verdict.Unknown) Votes(pairVotes, wholeMapping, partsMapping)[1]++;
                }

                if (verdicts.Any(v => v.Verdict == Verdict.Merged))
                    merged.Add((wholeMapping, verdicts.Where(v => v.Verdict == Verdict.Merged).Max(v => v.K)));
                else if (verdicts.Any(v => v.Verdict == Verdict.Alias) &&
                         verdicts.All(v => v.Verdict is Verdict.Alias or Verdict.Unknown or Verdict.Mismatch))
                    repeats.Add(wholeMapping);
                else if (verdicts.Any(v => v.Verdict != Verdict.Unknown))
                    against.Add(wholeMapping);
            }

            if (against.Count > 0 || (repeats.Count > 0 && merged.Count == 0))
            {
                Settle(d, FoldState.Keep, merged.Count == 0 ? "wholeIsNotTheParts" : "wholesDisagree");
                continue;
            }

            if (merged.Count > 0 && repeats.Count(m => !longRuns.ContainsKey(m)) > merged.Count)
            {
                Settle(d, FoldState.Keep, "wholesDisagree");
                continue;
            }

            if (merged.Count == 0 && unscaled > 0 && waits == 0)
            {
                Settle(d, FoldState.Keep, "pageScalesDisagree");
                continue;
            }

            if (merged.Count > 0)
            {
                Settle(d, FoldState.Merged, certified is null ? "pageCounts" : $"pageCounts+{certified}", fold: true);
                d.Wholes.AddRange(wholes.Keys.Where(m => !repeats.Contains(m)));
                foreach (var mapping in repeats) d.Aliases[mapping] = "part1UnderWhole";
                AddParts(d, longRuns, merged.Max(m => m.K));
                continue;
            }

            // Even certified parts wait for a page count because a "whole" may actually be part 1 again.
            d.Certified = certified;
            pending.Add((d, [.. wholes.Keys], longRuns));
        }

        foreach (var (d, realWholes, longRuns) in pending)
        {
            var votes = realWholes
                .SelectMany(w => longRuns.Keys.Select(p => (w, p)))
                .Where(pairVotes.ContainsKey)
                .Select(k => pairVotes[k])
                .ToList();
            if (votes.Sum(v => v[0]) >= PairFloors && votes.Sum(v => v[1]) == 0)
                Settle(d, FoldState.Merged, "pairVerified", fold: true);
            else
                Settle(d, FoldState.Pending, d.Certified is null ? "needsPageCount" : $"needsPageCount+{d.Certified}");

            d.Wholes.AddRange(realWholes);
            AddParts(d, longRuns, int.MaxValue);
        }

        return decisions;
    }

    public static IReadOnlyList<(string Mapping, decimal Number)> MissingCounts(
        FloorDecision decision, IReadOnlyList<ReconcileListing> listings)
    {
        if (decision.State != FoldState.Pending || decision.Nominated is not null) return [];

        var entries = listings.ToDictionary(l => l.Mapping, l => l.Entries);
        return [.. decision.Wholes.Select(m => (m, decision.Floor))
            .Concat(decision.Parts.SelectMany(p => p.Value.Select(n => (p.Key, n))))
            .Concat(decision.Calibration)
            .Distinct()
            .Where(w => entries.TryGetValue(w.Item1, out var list) &&
                        list.FirstOrDefault(e => e.Number == w.Item2) is { } entry && Pages(entry) is null)];
    }

    // Verifies nominated merges against page/strip hashes, asking for at most one unhashed whole at a time.
    public static void CheckPages(FloorDecision d, Func<string, decimal, PageEvidence?> hashesOf)
    {
        if (d.State != FoldState.Merged) return;

        d.Nominated = d.Reason;
        var waiting = new List<string>();
        var folds = 0;
        foreach (var (mapping, numbers) in d.Parts.ToList())
        {
            var parts = numbers.Select(n => hashesOf(mapping, n)).ToList();
            if (parts.Any(p => p is null))
            {
                d.MissingPages.AddRange(numbers.Where((_, i) => parts[i] is null).Select(n => (mapping, n)));
                if (d.Wholes.FirstOrDefault(w => hashesOf(w, d.Floor) is null) is { } whole &&
                    d.Wholes.All(w => hashesOf(w, d.Floor) is null))
                    d.MissingPages.Add((whole, d.Floor));
                waiting.Add(mapping);
                continue;
            }

            var matched = false;
            var unhashed = false;
            void Want(string whole)
            {
                if (!unhashed) d.MissingPages.Add((whole, d.Floor));
                unhashed = true;
            }

            foreach (var whole in d.Wholes)
            {
                if (hashesOf(whole, d.Floor) is not { } wholeEvidence) { Want(whole); continue; }

                var result = ChapterPageMatch.Compare(wholeEvidence.Pages, [.. parts.Select(p => p!.Pages)]);
                d.PageChecks.Add(Check(whole, mapping, result, "pages"));
                if (result.Verdict == PageMatchVerdict.Match) { matched = true; break; }

                if (wholeEvidence.Strip is null || parts.Any(p => p!.Strip is null))
                {
                    if (wholeEvidence.Strip is null) Want(whole);
                    d.MissingPages.AddRange(numbers.Where((_, i) => parts[i]!.Strip is null).Select(n => (mapping, n)));
                    unhashed = true;
                    continue;
                }

                var strips = ChapterPageMatch.CompareStrips(wholeEvidence.Strip, [.. parts.Select(p => p!.Strip!)]);
                d.PageChecks.Add(Check(whole, mapping, strips, "strip"));
                if (strips.Verdict == PageMatchVerdict.Match) { matched = true; break; }
            }

            if (matched) folds++;
            else if (unhashed) waiting.Add(mapping);
            else { d.Held[mapping] = numbers; d.Parts.Remove(mapping); }
        }

        var missing = d.MissingPages.Distinct().ToList();
        d.MissingPages.Clear();
        d.MissingPages.AddRange(missing);
        if (folds > 0)
        {
            foreach (var mapping in waiting)
            {
                d.Waiting[mapping] = d.Parts[mapping];
                d.Parts.Remove(mapping);
            }

            Settle(d, FoldState.Merged, "pagesMatch");
        }
        else if (waiting.Count > 0)
            Settle(d, FoldState.Pending, "needsPageCheck", fold: false);
        else
            Settle(d, FoldState.Keep, d.PageChecks.All(c => c.Verdict == nameof(PageMatchVerdict.Unsure)) ? "pagesUnsure" : "pagesDiffer", fold: false);
    }

    private static PageCheck Check(string whole, string mapping, PageMatchResult result, string method) =>
        new(whole, mapping, result.Verdict.ToString(), [.. result.Shares.Select(s => Math.Round(s, 2))], Math.Round(result.Cover, 2), method);

    private static void Settle(FloorDecision d, FoldState state, string reason, bool? fold = null)
    {
        d.State = state;
        d.Reason = reason;
        if (fold is { } f) d.Fold = f;
    }

    private static void AddParts(FloorDecision d, OrderedDictionary<string, List<ReconcileEntry>> runs, int k)
    {
        foreach (var (mapping, run) in runs) d.Parts[mapping] = [.. run.Take(k).Select(e => e.Number)];
    }

    private static int[] Votes(Dictionary<(string, string), int[]> votes, string whole, string parts) =>
        votes.TryGetValue((whole, parts), out var counts) ? counts : votes[(whole, parts)] = new int[2];

    private enum Verdict { Unknown, Junk, Merged, Alias, Mismatch, Unscaled }

    private static (Verdict Verdict, int K, double? Ratio) Verify(
        ReconcileEntry whole, List<ReconcileEntry> run, double high, double factor)
    {
        if (Pages(whole) is not { } counted || run.Count < 2 || run.Any(e => Pages(e) is null))
            return (Verdict.Unknown, run.Count, null);

        var pages = run.Select(e => Pages(e)!.Value).ToList();
        var wholePages = counted / factor;
        var ratio = wholePages / pages.Sum();
        if (pages.Count >= 3 && pages.Distinct().Count() == 1) return (Verdict.Junk, run.Count, ratio);
        // Whole run or nothing; prefix-matching previously folded epilogues onto a finale.
        if (ratio >= Low && ratio <= high && wholePages >= WholeOverPart * pages.Max())
            return (Verdict.Merged, run.Count, ratio);
        if (ratio < Low && Math.Abs(wholePages - pages[0]) <= Math.Max(AliasPages, 0.12 * pages[0]))
            return (Verdict.Alias, run.Count, ratio);
        return (Verdict.Mismatch, run.Count, ratio);
    }

    private static int? Pages(ReconcileEntry entry) => entry.Pages is > 0 ? entry.Pages : null;

    private enum ScaleState { Same, Assumed, Known, Pending, Unstable }
    private sealed record Scale(ScaleState State, double Factor, IReadOnlyList<(string Mapping, decimal Number)> Needed);

    // Learns per-pair page-count ratio on shared plain chapters (accounts for strip-slicing / doubled uploads).
    private sealed class Scales(IReadOnlyList<ReconcileListing> listings, decimal lastFloor)
    {
        private readonly Dictionary<string, Dictionary<decimal, ReconcileEntry>> _plain = listings.ToDictionary(
            l => l.Mapping,
            l => l.Entries.GroupBy(e => decimal.Floor(e.Number))
                .Where(g => g.Count() == 1 && g.Single().Number == g.Key)
                .ToDictionary(g => g.Key, g => g.Single()));

        private readonly Dictionary<(string, string), Scale> _learnt = [];

        public Scale Of(string a, string b)
        {
            if (a == b) return new Scale(ScaleState.Same, 1, []);
            if (string.CompareOrdinal(a, b) > 0)
            {
                var other = Of(b, a);
                return other with { Factor = 1 / other.Factor };
            }

            return _learnt.TryGetValue((a, b), out var scale) ? scale : _learnt[(a, b)] = Learn(a, b);
        }

        private Scale Learn(string a, string b)
        {
            var (pa, pb) = (_plain[a], _plain[b]);
            var shared = pa.Keys.Where(f => pb.ContainsKey(f) && f != lastFloor).OrderDescending().ToList();
            if (shared.Count < ScaleFloors) return new Scale(ScaleState.Assumed, 1, []);

            var counted = shared.Where(f => Pages(pa[f]) is not null && Pages(pb[f]) is not null).Take(ScaleFloorsMax).ToList();
            var ratios = counted.Select(f => (double)Pages(pa[f])!.Value / Pages(pb[f])!.Value).ToList();
            var want = ScaleFloors;
            if (ratios.Count >= ScaleFloors)
            {
                var middle = Median(ratios);
                var agree = ratios.Where(r => r >= middle / ScaleSpread && r <= middle * ScaleSpread).ToList();
                if (agree.Count >= ScaleFloors && 2 * agree.Count >= ratios.Count)
                {
                    var factor = Median(agree);
                    return new Scale(ScaleState.Known, factor >= 1 / ScaleSame && factor <= ScaleSame ? 1 : factor, []);
                }

                if (ratios.Count >= Math.Min(ScaleFloorsMax, shared.Count))
                    return new Scale(ScaleState.Unstable, 1, []);
                want = Math.Min(ScaleFloorsMax, ratios.Count + ScaleFloors);
            }

            var needed = new List<(string, decimal)>();
            foreach (var f in shared.Where(f => !counted.Contains(f))
                         .OrderByDescending(f => (Pages(pa[f]) is null ? 0 : 1) + (Pages(pb[f]) is null ? 0 : 1))
                         .ThenByDescending(f => f)
                         .Take(want - ratios.Count))
            {
                if (Pages(pa[f]) is null) needed.Add((a, f));
                if (Pages(pb[f]) is null) needed.Add((b, f));
            }

            return new Scale(ScaleState.Pending, 1, needed);
        }

        private static double Median(List<double> values)
        {
            var sorted = values.Order().ToList();
            var half = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[half] : (sorted[half - 1] + sorted[half]) / 2;
        }
    }

    private static HashSet<decimal> ExtraNumbers(IReadOnlyList<ReconcileListing> listings)
    {
        var extras = listings.SelectMany(l => l.Entries).Where(e => IsExtraTitle(e.Title))
            .Select(e => Key(e.Number)).ToHashSet();

        foreach (var listing in listings)
        {
            foreach (var floor in listing.Entries.Select(e => decimal.Floor(e.Number)).Distinct())
            {
                var (_, run, _) = RunOf(listing.Entries, floor, extras, keepTail: true);
                var sized = new List<int>();
                for (var i = 0; i < run.Count; i++)
                {
                    if (Pages(run[i]) is not { } pages) break;
                    if (i >= 2 && pages <= TinyTail * Middle(sized)) { extras.Add(Key(run[i].Number)); break; }
                    sized.Add(pages);
                }
            }
        }

        return extras;
    }

    private static int Middle(List<int> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    private static (ReconcileEntry? Whole, List<ReconcileEntry> Run, List<ReconcileEntry> FirstRun) RunOf(
        IReadOnlyList<ReconcileEntry> entries, decimal floor, HashSet<decimal> extras, bool keepTail)
    {
        var byTenth = new Dictionary<int, ReconcileEntry>();
        ReconcileEntry? whole = null;
        foreach (var e in entries)
        {
            if (decimal.Floor(e.Number) != floor) continue;
            if (e.Number == floor) whole = e;
            else if (Tenth(e.Number) is { } tenth && !extras.Contains(Key(e.Number))) byTenth[tenth] = e;
        }

        List<ReconcileEntry> Consecutive(int start, IEnumerable<ReconcileEntry> head)
        {
            var run = head.ToList();
            for (var i = start; i < 10; i++)
            {
                if (!byTenth.TryGetValue(i, out var e)) break;
                var sized = run.Select(Pages).OfType<int>().ToList();
                if (!keepTail && run.Count >= 2 && Pages(e) is { } pages && sized.Count == run.Count &&
                    pages <= TinyTail * Middle(sized))
                    break;
                run.Add(e);
            }

            return run;
        }

        var firstRun = whole is not null && !byTenth.ContainsKey(1) && byTenth.ContainsKey(2)
            ? Consecutive(2, [whole]) : [];
        return (whole, Consecutive(1, []), firstRun);
    }

    private static int? Tenth(decimal number)
    {
        var hundredths = (int)decimal.Round((number - decimal.Floor(number)) * 100, MidpointRounding.ToEven);
        return hundredths % 10 == 0 && hundredths > 0 ? hundredths / 10 : null;
    }

    private static decimal Key(decimal number) => decimal.Round(number, 2, MidpointRounding.ToEven);

    private static string? Certified(Dictionary<decimal, int> publisher, decimal floor, OrderedDictionary<string, List<ReconcileEntry>> runs)
    {
        if (publisher.GetValueOrDefault(floor) >= 2) return "publisherNumbering";
        foreach (var (_, run) in runs)
        {
            if (run.Count < 2) continue;
            var titles = run.Select(e => CleanTitle(e.Title)).ToList();
            if (titles.Count(IsPartMarker) >= 2) return "partTitles";
            var stems = titles.OfType<string>().Select(TitleStem).ToHashSet(StringComparer.Ordinal);
            if (titles.All(t => t is not null) && stems.Count == 1 && !stems.Contains(string.Empty))
                return "sharedTitle";
        }

        return null;
    }

    private static bool IsExtraTitle(string? title) => !string.IsNullOrEmpty(title) && ExtraTitle().IsMatch(title);
    private static bool IsPartMarker(string? title) => !string.IsNullOrEmpty(title) && PartMarker().IsMatch(title);

    private static string? CleanTitle(string? title)
    {
        if (string.IsNullOrEmpty(title)) return null;
        var cleaned = ChapterLabel().Replace(title, string.Empty, 1).Trim();
        return cleaned.Length == 0 || BracketTag().IsMatch(cleaned) ? null : cleaned;
    }

    private static string TitleStem(string title) =>
        PartMarker().Replace(CleanTitle(title) ?? string.Empty, string.Empty).Trim(StemTrim).ToLowerInvariant();
}
