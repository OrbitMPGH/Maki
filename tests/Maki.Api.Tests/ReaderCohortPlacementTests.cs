using Maki.Metadata.ReaderCohorts; using static System.FormattableString;
namespace Maki.Api.Tests;
public class ReaderCohortPlacementTests {
    [Fact] public void AReaderIsPlacedByWhatTheyFinished() {
        var index = Index(cohortReaders: [100, 300], global: [(1L, 40), (2L, 40), (3L, 40), (4L, 40)], cells: [(1L, 0, 60), (2L, 0, 55), (3L, 1, 180), (4L, 1, 165),]); var romcom = ReaderCohortService.Place(index, [1L, 2L], topCohorts: 2);
        var action = ReaderCohortService.Place(index, [3L, 4L], topCohorts: 2); Assert.True(romcom[0] > romcom.GetValueOrDefault(1)); Assert.True(action[1] > action.GetValueOrDefault(0));
    }
    [Fact] public void AnInstalledArtifactChangesThePlacementKey() {
        var before = ReaderCohortService.PlacementKey(false, [1, 2], new DateTime(2026, 1, 1), [10L, 20L]); var after = ReaderCohortService.PlacementKey(false, [2, 1], new DateTime(2026, 2, 1), [20L, 10L]); Assert.NotEqual(before, after);
        Assert.Equal(before, ReaderCohortService.PlacementKey(false, [2, 1], new DateTime(2026, 1, 1), [20L, 10L]));
    }
    [Fact] public void AnUnplaceableReaderGetsNoCohorts() { var index = Index(cohortReaders: [100], global: [(1L, 40)], cells: [(1L, 0, 60)]); Assert.Empty(ReaderCohortService.Place(index, [999L], topCohorts: 5)); }
    [Fact] public void WeightsAreTheCohortAffinitiesInProportion() { var index = Index(cohortReaders: [100, 100], global: [(1L, 40)], cells: [(1L, 0, 60), (1L, 1, 30)]); var weights = ReaderCohortService.Place(index, [1L], topCohorts: 2); Assert.Equal(2.0, weights[0] / weights[1], 6); }
    [Fact] public void WeightsAreAMixThatSumsToOne() { var index = Index(cohortReaders: [100, 100, 100], global: [(1L, 40), (2L, 40)], cells: [(1L, 0, 60), (1L, 1, 30), (2L, 2, 20)]); var weights = ReaderCohortService.Place(index, [1L, 2L], topCohorts: 3); Assert.Equal(1.0, weights.Values.Sum(), 6); }
    [Fact] public void NoMoreCohortsAreKeptThanAsked() { var index = Index(cohortReaders: [100, 100, 100, 100], global: [(1L, 40)], cells: [(1L, 0, 60), (1L, 1, 50), (1L, 2, 40), (1L, 3, 30)]); Assert.Equal(2, ReaderCohortService.Place(index, [1L], topCohorts: 2).Count); }
    [Fact] public void ARareTitleMovesPlacementMoreThanAUniversalOne() { var index = Index(cohortReaders: [100, 100], global: [(1L, 40), (2L, 198)], cells: [(1L, 0, 40), (2L, 1, 99), (2L, 0, 99)]); var weights = ReaderCohortService.Place(index, [1L, 2L], topCohorts: 2); Assert.True(weights[0] > weights.GetValueOrDefault(1)); }
    [Fact] public void DampingDemotesWhatEveryCohortFinished() {
        var index = Index(cohortReaders: [100, 100, 100, 100, 100, 100, 100, 100, 100, 100], global: [(1L, 30), (2L, 500)], cells: [(1L, 0, 30), (2L, 0, 50)]);
        var weights = new Dictionary<int, double> { [0] = 1.0 };
        var owned = new HashSet<long>(); var undamped = ReaderCohortService.Rank(index, weights, owned, null, 10, damping: 0); var damped = ReaderCohortService.Rank(index, weights, owned, null, 10, damping: 0.5);
        Assert.Equal(2L, undamped[0]); Assert.Equal(1L, damped[0]);
    }
    [Fact] public void ACohortsOwnFavouriteSurvivesDamping() {
        var index = Index(cohortReaders: [100, 100, 100, 100, 100, 100, 100, 100, 100, 100], global: [(1L, 200), (2L, 60)], cells: [(1L, 0, 80), (2L, 0, 12)]);
        var damped = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 1.0 }, new HashSet<long>(), null, 10, 0.5);
        Assert.Equal(1L, damped[0]);
    }
    [Fact] public void OwnedSeriesNeverReachTheRail() {
        var index = Index(cohortReaders: [100], global: [(1L, 40), (2L, 40)], cells: [(1L, 0, 35), (2L, 0, 30)]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 1.0 }, new HashSet<long> { 1L }, null, 10, 0.5);
        Assert.Equal([2L], ranked);
    }
    [Fact] public void AFilterNarrowsTheRankingRatherThanThePage() {
        var index = Index(cohortReaders: [100], global: [(1L, 40), (2L, 40), (3L, 40)], cells: [(1L, 0, 35), (2L, 0, 30), (3L, 0, 25)]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 1.0 }, new HashSet<long>(), accept: id => id != 1L, limit: 2, damping: 0.5);
        Assert.Equal([2L, 3L], ranked);
    }
    [Fact] public void ACandidateWithNoGlobalRowIsSkipped() {
        var index = Index(cohortReaders: [100], global: [(1L, 40)], cells: [(1L, 0, 35), (2L, 0, 90)]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 1.0 }, new HashSet<long>(), null, 10, 0.5);
        Assert.Equal([1L], ranked);
    }
    [Fact] public void ABroadCohortStillReachesTheRailBesideATightOne() {
        var index = Index(cohortReaders: [100, 1000], global: [(1L, 60), (2L, 60), (3L, 60), (11L, 80), (12L, 80), (13L, 80)], cells: [(1L, 0, 40), (2L, 0, 38), (3L, 0, 36), (11L, 1, 50), (12L, 1, 48), (13L, 1, 46),]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 0.6, [1] = 0.4 }, new HashSet<long>(), accept: null, limit: 5, damping: 0.5);
        Assert.Equal([1L, 11L, 2L, 12L, 3L], ranked);
    }
    [Fact] public void SlotsAreSharedInProportionToTheMix() {
        var index = Index(cohortReaders: [100, 100], global: [.. Enumerable.Range(0, 8).SelectMany(i => new[] { (1L + i, 40), (11L + i, 40) })], cells: [.. Enumerable.Range(0, 8).Select(i => (1L + i, 0, 60 - i)),.. Enumerable.Range(0, 8).Select(i => (11L + i, 1, 60 - i)),]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 0.75, [1] = 0.25 }, new HashSet<long>(), accept: null, limit: 8, damping: 0.5);
        Assert.Equal(6, ranked.Count(id => id < 10)); Assert.Equal(2, ranked.Count(id => id >= 10));
    }
    [Fact] public void AnExhaustedCohortDoesNotStallTheRail() {
        var index = Index(cohortReaders: [100, 100], global: [(1L, 40), (2L, 40), (3L, 40), (4L, 40), (11L, 40)], cells: [(1L, 0, 60), (2L, 0, 55), (3L, 0, 50), (4L, 0, 45), (11L, 1, 60),]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 0.5, [1] = 0.5 }, new HashSet<long>(), accept: null, limit: 5, damping: 0.5);
        Assert.Equal(5, ranked.Count); Assert.Single(ranked, id => id == 11L);
    }
    [Fact] public void ASeriesTwoCohortsWantTakesOneSlot() {
        var index = Index(cohortReaders: [100, 100], global: [(1L, 40), (2L, 40), (3L, 40)], cells: [(1L, 0, 60), (2L, 0, 50), (1L, 1, 60), (3L, 1, 50),]);
        var ranked = ReaderCohortService.Rank(index, new Dictionary<int, double> { [0] = 0.5, [1] = 0.5 }, new HashSet<long>(), accept: null, limit: 3, damping: 0.5);
        Assert.Equal([1L, 3L, 2L], ranked);
    }
    [Fact] public void EachFinishedSeriesBacksOneGroup() {
        var index = Index(cohortReaders: [100, 300], global: [(1L, 40), (2L, 40), (3L, 40), (4L, 40)], cells: [(1L, 0, 60), (2L, 0, 55), (2L, 1, 20), (3L, 1, 180), (4L, 1, 165),]);
        var weights = ReaderCohortService.Place(index, [1L, 2L, 3L], topCohorts: 2); var groups = ReaderCohortService.Groups(index, [1L, 2L, 3L], weights); var romcom = Assert.Single(groups, g => g.Cohort == 0);
        var action = Assert.Single(groups, g => g.Cohort == 1); Assert.Equal([1L, 2L], romcom.Shared); Assert.Equal([3L], action.Shared);
    }
    [Fact] public void PlacementGroupsAndTheDrawAnswerAsRecorded() {
        long GlobalId(int i) => (i * 7919L) % 100_003 + 1; var global = new List<(long Id, int Completions, int Raters, float? Mean)>();
        for (var i = 0; i < 500; i++) { global.Add((GlobalId(i), i % 37, i % 11, i % 5 == 0 ? null : 1 + (i * 13 % 99))); }
        global.Add((GlobalId(17), 33, 9, 71.5f)); var cells = new List<(long Id, int Cohort, int Completions, int Raters, float? Mean)>();
        for (var i = 0; i < 1000; i++) { var id = i < 800 ? GlobalId(i % 500) : 200_000 + ((i * 37) % 997); cells.Add((id, i % 53 == 0 ? -1 : i % 7, i % 23, i % 9, i % 4 == 0 ? null : (i * 7 % 100))); }
        var index = ReaderCohortIndexBuilder.Build(global, cells, [100, 250, 0, 400, 50, 300], 36, null); var read = Enumerable.Range(0, 120).Select(i => GlobalId(i * 3)).Append(200_000 + 37L).Append(-4L).ToList();
        var lines = new List<string>();
        foreach (var top in new[] { 1, 3, 6 }) {
            var weights = ReaderCohortService.Place(index, read, top);
            lines.Add(string.Join(',', weights.OrderBy(kv => kv.Key).Select(kv => Invariant($"{kv.Key}={kv.Value:R}"))));
            foreach (var group in ReaderCohortService.Groups(index, read, weights)) {
                lines.Add(Invariant($"{group.Cohort}:{group.Weight:R}:{string.Join(',', group.Shared)}"));
            }
            foreach (var damping in new[] { 0.0, 0.5, 1.0 }) {
                var owned = new HashSet<long>(read.Take(40));
                foreach (var accept in new Func<long, bool>?[] { null, id => id % 3 != 0 }) {
                    lines.Add(string.Join(',', ReaderCohortService.RankPicks(index, weights, owned, accept, 40, damping).Select(p => Invariant($"{p.Id}/{p.Cohort}/{p.Share:R}"))));
                }
            }
        }
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("|", lines)))); Assert.Equal("4DDD281273BB36B69B7D34394E7BF11863B7275F8591454FF9EB264FCB423ACA", hash);
    }
    private static ReaderCohortIndex Index(int[] cohortReaders, (long Id, int Completions)[] global, (long Id, int Cohort, int Completions)[] cells) =>
        ReaderCohortIndexBuilder.Build(globalRows: [.. global.Select(g => (g.Id, g.Completions, 0, (float?)null))], cohortRows: [.. cells.Select(c => (c.Id, c.Cohort, c.Completions, 0, (float?)null))], cohortReaders: cohortReaders, completionP99: 100, generatedAt: null);
}
