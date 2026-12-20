namespace Maki.Core.Tests;
public class ChapterPageMatchTests {
    private static readonly Lazy<List<AuditCase>> Audit = new(() => { using var doc = JsonDocument.Parse(File.ReadAllText(Combine(AppContext.BaseDirectory, "Fixtures", "chapter-page-audit.json"))); return [.. doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => new AuditCase(c.GetProperty("series").GetInt32(),
            $"{c.GetProperty("title").GetString()} {c.GetProperty("floor").GetRawText()}",
            c.GetProperty("label").GetString() == "right",
            [.. c.GetProperty("parts").EnumerateArray().Select(p => ChapterPageMatch.Parse(p.GetString())!)],
            [.. c.GetProperty("wholes").EnumerateObject().Select(w => ChapterPageMatch.Parse(w.Value.GetString())!)]))];
    });
    private sealed record AuditCase(int Series, string Name, bool Right, List<IReadOnlyList<ulong>> Parts, List<IReadOnlyList<ulong>> Wholes) { public bool Matches => Wholes.Any(w => ChapterPageMatch.Compare(w, Parts).Verdict == PageMatchVerdict.Match); }
    [Fact] public void NoWrongMergeOfThePageAuditMatches() { Equal(11, Audit.Value.Count(c => !c.Right)); Empty(Audit.Value.Where(c => !c.Right && c.Matches).Select(c => c.Name)); }
    [Fact] public void MostRightMergesOfThePageAuditMatch() { var missed = Audit.Value.Where(c => c.Right && !c.Matches).Select(c => c.Name).ToList(); Equal(31, Audit.Value.Count(c => c.Right)); Equal(6, missed.Count); }
    [Fact] public void PartsNeverMatchAnotherSeriesWhole() {
        var accepted = (from parts in Audit.Value from other in Audit.Value where parts.Series != other.Series from whole in other.Wholes where ChapterPageMatch.Compare(whole, parts.Parts).Verdict == PageMatchVerdict.Match select $"{parts.Name} in {other.Name}").ToList();
        Empty(accepted);
    }
    private static ulong Page(int seed) {
        var random = new Random(seed);
        ulong hash;
        do { hash = (ulong)random.NextInt64(); }
        while (System.Numerics.BitOperations.PopCount(hash) is < 24 or > 40);
        return hash;
    }
    private static List<ulong> Pages(int from, int count) => [.. Enumerable.Range(from, count).Select(Page)];
    [Fact] public void PartsInOrderMatchTheirWhole() { var whole = Pages(0, 20); var result = ChapterPageMatch.Compare(whole, [whole[..10], whole[10..]]); Equal(PageMatchVerdict.Match, result.Verdict); Equal([1.0, 1.0], result.Shares); Equal(1.0, result.Cover); }
    [Fact] public void OneWholePageCannotVouchForSeveral() { var whole = Pages(0, 20); var repeated = Enumerable.Repeat(whole[5], 6).ToList(); NotEqual(PageMatchVerdict.Match, ChapterPageMatch.Compare(whole, [repeated, repeated]).Verdict); }
    [Fact] public void NearBlankPagesAreNoEvidence() {
        var blank = new List<ulong> { 0, 0x0000000000080808, 0, 0x10, 0 };
        Equal(PageMatchVerdict.Unsure, ChapterPageMatch.Compare(blank, [blank, blank]).Verdict);
    }
    [Fact] public void APartWithPagesTheWholeLacksDoesNotMatch() { var whole = Pages(0, 20); var second = whole[10..].Concat(Pages(100, 8)).ToList(); var result = ChapterPageMatch.Compare(whole, [whole[..10], second]); Equal(PageMatchVerdict.Differ, result.Verdict); True(result.Shares[1] >= ChapterPageMatch.MinShare); }
    [Fact] public void PartsOutOfOrderDoNotMatch() { var whole = Pages(0, 20); Equal(PageMatchVerdict.Differ, ChapterPageMatch.Compare(whole, [whole[10..], whole[..10]]).Verdict); }
    [Fact] public void HashesRoundTrip() { var hashes = Pages(0, 5); Equal(hashes, ChapterPageMatch.Parse(ChapterPageMatch.Format(hashes))); Null(ChapterPageMatch.Parse("abc")); Null(ChapterPageMatch.Parse(null)); }
}
