namespace Maki.Core.Tests;
public class ChapterReconcilerTests {
    private static ReconcileListing Listing(string mapping, params (decimal N, int? Pages, string? Title)[] entries) => new(mapping, [.. entries.Select(e => new ReconcileEntry(e.N, e.Title, e.Pages))]);
    private static (decimal, int?, string?) C(decimal n, int? pages = null, string? title = null) => (n, pages, title);
    [Fact] public void PartsThatAddUpToAnotherSourcesWholeFold() {
        var decisions = ChapterReconciler.Decide([Listing("mangadex", C(1.1m, 27), C(1.2m, 23), C(2.1m, 14), C(2.2m, 16)), Listing("weebcentral", C(1, 43), C(2, 48), C(3, 34)),]);
        var one = decisions[1];
        Equal(FoldState.Merged, one.State);
        True(one.Fold);
        Equal(["weebcentral"], one.Wholes);
        Equal([1.1m, 1.2m], one.Parts["mangadex"]);
    }
    [Fact] public void ExtrasByTitleNeverFold() { var decisions = ChapterReconciler.Decide([Listing("mangadex", C(4, 20), C(4.1m, 3, "Twitter Extra"), C(5, 20)),]); Equal(FoldState.Plain, decisions[4].State); False(decisions[4].Fold); }
    [Fact] public void RepeatsOfOneUploadAreNotParts() { var decisions = ChapterReconciler.Decide([Listing("atsumaru", C(1, 29), C(1.1m, 29), C(1.2m, 29), C(1.3m, 29), C(2, 30)),]); False(decisions[1].Fold); }
    [Fact] public void ChapterZeroDecimalsArePrologueNumbering() { var decisions = ChapterReconciler.Decide([Listing("mangadex", C(0.01m, 20), C(0.02m, 20), C(1, 40)), Listing("topmanhua", C(0, 40), C(1, 40)),]); False(decisions[0].Fold); }
    [Fact] public void DecimalsAfterTheLastChapterStayUnlessCertified() {
        var listings = new[] { Listing("a", C(199, 20), C(200, 40), C(200.1m, 20), C(200.2m, 20)), };
        Equal("lastChapter", ChapterReconciler.Decide(listings)[200].Reason);
        Equal(FoldState.Merged, ChapterReconciler.Decide(listings, publisherNumbers: [200.1m, 200.2m])[200].State);
    }
    [Fact] public void PartsNoSourceListsWholeAreAnAgreedSplit() {
        var decisions = ChapterReconciler.Decide([Listing("mangadex", C(6.1m, 15), C(6.2m, 16), C(7.1m, 15), C(7.2m, 17)), Listing("mangakakalot", C(6.1m), C(6.2m), C(7.1m), C(7.2m)),]);
        Equal(FoldState.AgreedSplit, decisions[6].State);
        True(decisions[6].Fold);
        Equal(FoldState.AgreedSplit, decisions[7].State);
        False(decisions[7].Fold);
    }
    [Fact] public void AWholeWithoutPageCountsWaits() { var decisions = ChapterReconciler.Decide([Listing("mangadex", C(3.1m, 13), C(3.2m, 26), C(4, 50)), Listing("weebcentral", C(3), C(4)),]); Equal(FoldState.Pending, decisions[3].State); }
    [Fact] public void AWholeBesideItsPointTwoWaitsWhenTheOtherWholeHasNoCount() {
        var listings = new[] { Listing("mangadex", C(8, 24), C(8.2m, 20), C(9, 30)), Listing("weebcentral", C(8), C(9)), };
        var waiting = ChapterReconciler.Decide(listings)[8];
        Equal(FoldState.Pending, waiting.State);
        Equal(["weebcentral"], waiting.Wholes);
        Equal([8m, 8.2m], waiting.Parts["mangadex"]);
        Equal([("weebcentral", 8m)], ChapterReconciler.MissingCounts(waiting, listings));
        var counted = ChapterReconciler.Decide([listings[0], Listing("weebcentral", C(8, 42), C(9, 30))])[8];
        Equal(FoldState.Merged, counted.State);
        Equal(["weebcentral"], counted.Wholes);
    }
    [Fact] public void MissingCountsNamesEveryUncountedCandidate() {
        var listings = new[] { Listing("mangadex", C(3.1m), C(3.2m, 26), C(4, 50)), Listing("weebcentral", C(3), C(4)), };
        var waiting = ChapterReconciler.Decide(listings)[3];
        Equal(FoldState.Pending, waiting.State);
        Equal([("weebcentral", 3m), ("mangadex", 3.1m)], ChapterReconciler.MissingCounts(waiting, listings));
        Empty(ChapterReconciler.MissingCounts(ChapterReconciler.Decide(listings)[4], listings));
    }
    private static (decimal, int?, string?)[] Plain(int from, int to, int? pages) => [.. Enumerable.Range(from, to - from + 1).Select(n => C(n, pages))];
    [Fact] public void ASourceAtTwiceTheScaleIsComparedAfterDividingByIt() {
        var decisions = ChapterReconciler.Decide([Listing("parts", [.. Plain(1, 5, 20), C(6.1m, 10), C(6.2m, 11), C(7, 20)]), Listing("double", [.. Plain(1, 5, 40), C(6, 40), C(7, 40)]),]);
        var six = decisions[6];
        Equal(FoldState.Merged, six.State);
        Equal(2, Single(six.Ratios).Scale);
    }
    [Fact] public void AScaleWaitsForThePlainChaptersToBeCounted() {
        var listings = new[] { Listing("parts", [.. Plain(1, 5, 20), C(6.1m, 10), C(6.2m, 11), C(7, 20)]), Listing("double", [.. Plain(1, 5, null), C(6, 40), C(7, 40)]), };
        var six = ChapterReconciler.Decide(listings)[6];
        Equal(FoldState.Pending, six.State);
        Equal([("double", 5m), ("double", 4m), ("double", 3m)], ChapterReconciler.MissingCounts(six, listings));
    }
    [Fact] public void SourcesWithoutASteadyScaleSayNothing() {
        var decisions = ChapterReconciler.Decide([Listing("parts", C(1, 20), C(2, 20), C(3, 20), C(4, 20), C(5, 20), C(6.1m, 10), C(6.2m, 11), C(7, 20)), Listing("other", C(1, 10), C(2, 45), C(3, 20), C(4, 60), C(5, 8), C(6, 21), C(7, 20)),]);
        Equal(FoldState.Keep, decisions[6].State);
        Equal("pageScalesDisagree", decisions[6].Reason);
    }
    [Fact]
    public void AMergeMostOtherSourcesCallPartOneStays() { var decisions = ChapterReconciler.Decide([Listing("topmanhua", C(49, 35), C(49.1m, 20), C(49.2m, 15), C(50, 30)), Listing("a", C(49, 20), C(50, 30)), Listing("b", C(49, 20), C(50, 30)),]); Equal(FoldState.Keep, decisions[49].State); Equal("wholesDisagree", decisions[49].Reason); }
    [Fact] public void PublisherNumbersRoundTrip() { var stored = PublisherNumbering.Format([10.4m, 2.1m, 10.1m, 2.1m]); Equal("2.1;10.1;10.4", stored); Equal([2.1m, 10.1m, 10.4m], PublisherNumbering.Parse(stored)); Null(PublisherNumbering.Format([])); Empty(PublisherNumbering.Parse(null)); }
    private static readonly Lazy<JsonElement> Corpus = new(() => JsonDocument.Parse(File.ReadAllText(Combine(AppContext.BaseDirectory, "Fixtures", "chapter-reconciliation-corpus.json"))).RootElement.GetProperty("cases").Clone());
    public static TheoryData<string> CaseNames() {
        var data = new TheoryData<string>();
        foreach (var c in Corpus.Value.EnumerateArray()) { data.Add(c.GetProperty("name").GetString()!); }
        return data;
    }
    private static JsonElement Case(string name) => Corpus.Value.EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
    private static IReadOnlyDictionary<decimal, FloorDecision> DecideCase(JsonElement c) =>
        ChapterReconciler.Decide([.. c.GetProperty("mappings").EnumerateArray().Select(m => new ReconcileListing(m.GetProperty("name").GetString()!, [.. m.GetProperty("entries").EnumerateArray().Select(e => new ReconcileEntry(e.GetProperty("n").GetDecimal(), e.GetProperty("title").ValueKind == JsonValueKind.String ? e.GetProperty("title").GetString() : null,
                    e.GetProperty("pages").ValueKind == JsonValueKind.Number ? e.GetProperty("pages").GetInt32() : null))]))],
            [.. c.GetProperty("publisher").EnumerateArray().Select(n => n.GetDecimal())]);
    private static FoldState StateOf(string python) => python switch { "plain" => FoldState.Plain, "keep" => FoldState.Keep, "agreed-split" => FoldState.AgreedSplit, "merged" => FoldState.Merged, "pending" => FoldState.Pending, _ => throw new ArgumentOutOfRangeException(nameof(python), python, null), };
    [Theory] [MemberData(nameof(CaseNames))]
    public void MatchesThePrototypeOnEveryFloor(string name) {
        var c = Case(name);
        var decisions = DecideCase(c);
        var expected = c.GetProperty("expected");
        foreach (var floor in expected.EnumerateObject()) {
            var want = floor.Value;
            var got = decisions[decimal.Parse(floor.Name, System.Globalization.CultureInfo.InvariantCulture)];
            var at = $"{name}, floor {floor.Name}";
            True(StateOf(want.GetProperty("state").GetString()!) == got.State, $"{at}: {got.State} {got.Reason}");
            True(want.GetProperty("fold").GetBoolean() == got.Fold, at);
            Equal(want.GetProperty("parts").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(n => n.GetDecimal()).ToList()), got.Parts.ToDictionary(p => p.Key, p => p.Value.ToList()));
            Equal(want.GetProperty("wholes").EnumerateArray().Select(w => w.GetString()!), got.Wholes);
            Equal(want.GetProperty("aliases").EnumerateObject().Select(a => a.Name).Order(), got.Aliases.Keys.Order());
            Equal(want.GetProperty("calibration").EnumerateArray().Select(n => (n[0].GetString()!, n[1].GetDecimal())), got.Calibration);
        }
        var decided = expected.EnumerateObject().Select(f => decimal.Parse(f.Name, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
        All(decisions.Values.Where(d => !decided.Contains(d.Floor)), d => Equal(FoldState.Plain, d.State));
    }
    [Fact] public void NoWrongMergesOnTheLabelledCorpus() {
        var folded = 0;
        var waiting = 0;
        var problems = new List<string>();
        foreach (var c in Corpus.Value.EnumerateArray()) {
            var name = c.GetProperty("name").GetString();
            var decisions = DecideCase(c);
            foreach (var label in c.GetProperty("labels").EnumerateObject()) {
                var d = decisions.GetValueOrDefault(decimal.Parse(label.Name, System.Globalization.CultureInfo.InvariantCulture));
                var mergedFold = d is { Fold: true, State: FoldState.Merged };
                switch (label.Value.GetString()) {
                    case "merge" when mergedFold:
                        folded++;
                        break;
                    case "merge" when d?.State == FoldState.Pending:
                        waiting++;
                        break;
                    case "merge":
                        problems.Add($"{name} {label.Name}: merge missed ({d?.State})");
                        break;
                    case "keep" when d?.Fold == true:
                        problems.Add($"{name} {label.Name}: wrong merge");
                        break;
                    case "split" when d?.State != FoldState.AgreedSplit:
                        problems.Add($"{name} {label.Name}: split not recognised ({d?.State})");
                        break;
                }
            }
            var glued = decisions.Values.SelectMany(d => d.Parts.Values).SelectMany(n => n).ToHashSet();
            foreach (var extra in c.GetProperty("extras").EnumerateArray().Select(n => n.GetDecimal()).Where(glued.Contains)) {
                problems.Add($"{name}: extra {extra} glued into a fold");
            }
        }
        Empty(problems);
        Equal(40, folded);
        Equal(5, waiting);
    }
    private static List<ulong> Hashes(int from, int count) => [.. Enumerable.Range(from, count).Select(seed => { var random = new Random(seed); ulong hash; do { hash = (ulong)random.NextInt64(); } while (System.Numerics.BitOperations.PopCount(hash) is < 24 or > 40); return hash; })];
    private static PageEvidence? Evidence(List<ulong>? pages) => pages is null ? null : new PageEvidence(pages, pages);
    private static FloorDecision MergedByCounts(params ReconcileListing[] extra) { var decision = ChapterReconciler.Decide([Listing("mangadex", C(1.1m, 27), C(1.2m, 23), C(2, 40)), Listing("weebcentral", C(1, 43), C(2, 40)),.. extra,])[1]; Equal(FoldState.Merged, decision.State); return decision; }
    [Fact] public void AMergeWaitsForThePagesOfItsPartsAndOneWhole() {
        var d = MergedByCounts();
        ChapterReconciler.CheckPages(d, (_, _) => null);
        Equal(FoldState.Pending, d.State);
        Equal("needsPageCheck", d.Reason);
        Equal("pageCounts", d.Nominated);
        False(d.Fold);
        Equal([("mangadex", 1.1m), ("mangadex", 1.2m), ("weebcentral", 1m)], d.MissingPages);
        Empty(ChapterReconciler.MissingCounts(d, []));
    }
    [Fact] public void AMergeTheWholesPagesHoldFolds() {
        var whole = Hashes(0, 40);
        var d = MergedByCounts();
        ChapterReconciler.CheckPages(d, (m, n) => Evidence((m, n) switch { ("weebcentral", 1) => whole, ("mangadex", 1.1m) => whole[..22], ("mangadex", 1.2m) => whole[22..], _ => null, }));
        Equal(FoldState.Merged, d.State);
        Equal("pagesMatch", d.Reason);
        True(d.Fold);
        Equal([1.1m, 1.2m], d.Parts["mangadex"]);
        Equal(nameof(PageMatchVerdict.Match), Single(d.PageChecks).Verdict);
    }
    [Fact] public void PartsCutDifferentlyFoldWhenTheirStripMatches() {
        var strip = Hashes(0, 120);
        var d = MergedByCounts();
        ChapterReconciler.CheckPages(d, (m, n) => (m, n) switch { ("weebcentral", 1) => new PageEvidence(Hashes(0, 40), strip), ("mangadex", 1.1m) => new PageEvidence(Hashes(300, 22), strip[..60]), ("mangadex", 1.2m) => new PageEvidence(Hashes(400, 18), strip[60..]), _ => null, });
        Equal(FoldState.Merged, d.State);
        Equal(["pages", "strip"], d.PageChecks.Select(c => c.Method));
    }
    [Fact] public void PagesThatDifferWaitForTheirStrips() {
        var d = MergedByCounts();
        ChapterReconciler.CheckPages(d, (m, n) => (m, n) switch { ("weebcentral", 1) => new PageEvidence(Hashes(0, 40), null), ("mangadex", 1.1m) => new PageEvidence(Hashes(300, 22), null), ("mangadex", 1.2m) => new PageEvidence(Hashes(400, 18), Hashes(400, 30)), _ => null, });
        Equal(FoldState.Pending, d.State);
        Equal([("weebcentral", 1m), ("mangadex", 1.1m)], d.MissingPages);
    }
    [Fact] public void PartsThatAddUpButHoldOtherPagesStay() {
        var d = MergedByCounts();
        ChapterReconciler.CheckPages(d, (m, n) => Evidence((m, n) switch { ("weebcentral", 1) => Hashes(0, 40), ("mangadex", 1.1m) => Hashes(500, 22), ("mangadex", 1.2m) => Hashes(22, 18), _ => null, }));
        Equal(FoldState.Keep, d.State);
        Equal("pagesDiffer", d.Reason);
        False(d.Fold);
        Empty(d.Parts);
        Equal([1.1m, 1.2m], d.Held["mangadex"]);
    }
    [Fact] public void OnlyThePartsAWholeHoldsFold() {
        var whole = Hashes(0, 40);
        var d = MergedByCounts(Listing("mangapill", C(1.1m, 20), C(1.2m, 23), C(2, 40)));
        Equal(["mangadex", "mangapill"], d.Parts.Keys.Order());
        ChapterReconciler.CheckPages(d, (m, n) => Evidence((m, n) switch { ("weebcentral", 1) => whole, ("mangadex", 1.1m) => whole[..22], ("mangadex", 1.2m) => whole[22..], ("mangapill", _) => Hashes(900 + (int)(n * 10), 20), _ => null, }));
        Equal(FoldState.Merged, d.State);
        Equal(["mangadex"], d.Parts.Keys);
        Equal([1.1m, 1.2m], d.Held["mangapill"]);
    }
    [Fact] public void PartsThatMatchFoldWhileAnotherSourcesPartsStillWait() {
        var whole = Hashes(0, 40);
        var d = MergedByCounts(Listing("mangapill", C(1.1m, 20), C(1.2m, 23), C(2, 40)));
        ChapterReconciler.CheckPages(d, (m, n) => Evidence((m, n) switch { ("weebcentral", 1) => whole, ("mangadex", 1.1m) => whole[..22], ("mangadex", 1.2m) => whole[22..], _ => null, }));
        Equal(FoldState.Merged, d.State);
        True(d.Fold);
        Equal(["mangadex"], d.Parts.Keys);
        Equal([1.1m, 1.2m], d.Waiting["mangapill"]);
        Equal([("mangapill", 1.1m), ("mangapill", 1.2m)], d.MissingPages);
    }
    [Fact] public void AWholeWithoutHashesDoesNotStopTheNextWholeBeingTried() {
        var whole = Hashes(0, 40);
        var d = MergedByCounts(Listing("mangafire", C(1, 41), C(2, 40)));
        Equal(2, d.Wholes.Count);
        var first = d.Wholes[0];
        ChapterReconciler.CheckPages(d, (m, n) => Evidence((m, n) switch { ("mangadex", 1.1m) => whole[..22], ("mangadex", 1.2m) => whole[22..], (_, 1) when m != first => whole, _ => null, }));
        Equal(FoldState.Merged, d.State);
        Equal(nameof(PageMatchVerdict.Match), Single(d.PageChecks).Verdict);
    }
    [Fact] public void AFloorNoMergeNominatedIsLeftAlone() { var d = ChapterReconciler.Decide([Listing("a", C(4.1m, 20), C(4.2m, 20)), Listing("b", C(4, 18), C(5, 20)),])[4]; ChapterReconciler.CheckPages(d, (_, _) => null); Equal(FoldState.Keep, d.State); Null(d.Nominated); Empty(d.MissingPages); }
}
