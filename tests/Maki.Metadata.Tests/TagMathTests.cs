namespace Maki.Metadata.Tests;
public class TagMathTests {
    private static double FlatIdf(int _) => 1.0;
    [Fact] public void ClassOf_MapsAllWeightStrings() {
        Assert.Equal(TagMath.Core, TagMath.ClassOf("core")); Assert.Equal(TagMath.Defining, TagMath.ClassOf("defining")); Assert.Equal(TagMath.Recurrent, TagMath.ClassOf("recurrent"));
        Assert.Equal(TagMath.Incidental, TagMath.ClassOf("incidental")); Assert.Equal(TagMath.Unweighted, TagMath.ClassOf("unweighted")); Assert.Equal(TagMath.Unweighted, TagMath.ClassOf(null));
        Assert.Equal(TagMath.Unweighted, TagMath.ClassOf("garbage"));
    }
    [Fact] public void ClassWeight_OrdersByStrength() {
        Assert.True(TagMath.ClassWeight(TagMath.Core) > TagMath.ClassWeight(TagMath.Defining)); Assert.True(TagMath.ClassWeight(TagMath.Defining) > TagMath.ClassWeight(TagMath.Recurrent));
        Assert.True(TagMath.ClassWeight(TagMath.Recurrent) > TagMath.ClassWeight(TagMath.Incidental)); Assert.True(TagMath.ClassWeight(TagMath.Unweighted) > TagMath.ClassWeight(TagMath.Incidental));
    }
    [Fact] public void PackUnpack_RoundTrips() {
        var tags = new List<(int, byte)> { (1, TagMath.Core), (70000, TagMath.Incidental), (42, TagMath.Unweighted) };
        Assert.Equal(tags, TagMath.Unpack(TagMath.Pack(tags)));
    }
    [Fact] public void Unpack_BadInput_IsEmpty() { Assert.Empty(TagMath.Unpack(null)); Assert.Empty(TagMath.Unpack([])); Assert.Empty(TagMath.Unpack([1, 2, 3])); }
    [Fact] public void Score_IdenticalTags_IsOne() { var blob = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Defining)]); var profile = TagMath.BuildProfile([blob], FlatIdf); Assert.Equal(1.0, TagMath.Score(blob, profile, FlatIdf), 6); }
    [Fact] public void Score_EmptyProfileOrNullCandidate_IsZero() { var blob = TagMath.Pack([(1, TagMath.Core)]); Assert.Equal(0.0, TagMath.Score(blob, TagMath.Profile.Empty, FlatIdf)); Assert.Equal(0.0, TagMath.Score(null, TagMath.BuildProfile([blob], FlatIdf), FlatIdf)); }
    [Fact] public void Score_CoreMatchBeatsIncidentalMatch() {
        var profile = TagMath.BuildProfile([TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])], FlatIdf); var strong = TagMath.Score(TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core), (3, TagMath.Core)]), profile, FlatIdf);
        var weak = TagMath.Score(TagMath.Pack([(1, TagMath.Incidental), (2, TagMath.Incidental), (3, TagMath.Core)]), profile, FlatIdf); Assert.True(strong > weak);
    }
    [Fact] public void Score_RareSharedTagBeatsCommonOne() {
        double Idf(int id) => id == 1 ? 5.0 : 0.5; var profile = TagMath.BuildProfile([TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])], Idf);
        var rare = TagMath.Score(TagMath.Pack([(1, TagMath.Core), (9, TagMath.Core)]), profile, Idf); var common = TagMath.Score(TagMath.Pack([(2, TagMath.Core), (9, TagMath.Core)]), profile, Idf); Assert.True(rare > common);
    }
    [Fact] public void BuildProfile_AveragesAcrossSeeds() { var profile = TagMath.BuildProfile([TagMath.Pack([(1, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])], FlatIdf); Assert.Equal(2.0, profile.IdfWeight[1] / profile.IdfWeight[2], 6); }
    [Fact] public void BuildProfile_WeightsSeedsWhenTheCallerSaysTo() { var profile = TagMath.BuildProfile([(TagMath.Pack([(1, TagMath.Core)]), 3.0), (TagMath.Pack([(2, TagMath.Core)]), 1.0)], FlatIdf); Assert.Equal(3.0, profile.IdfWeight[1] / profile.IdfWeight[2], 6); }
    [Fact] public void BuildProfile_IsUnchangedByScalingEveryWeightTogether() {
        var small = TagMath.BuildProfile([(TagMath.Pack([(1, TagMath.Core)]), 0.4), (TagMath.Pack([(2, TagMath.Core)]), 1.8)], FlatIdf);
        var large = TagMath.BuildProfile([(TagMath.Pack([(1, TagMath.Core)]), 40.0), (TagMath.Pack([(2, TagMath.Core)]), 180.0)], FlatIdf); Assert.Equal(small.IdfWeight[1], large.IdfWeight[1], 9);
        Assert.Equal(small.IdfWeight[2], large.IdfWeight[2], 9);
    }
    [Fact] public void BuildProfile_TreatsEveryWeightZeroAsNoProfile() { Assert.True(TagMath.BuildProfile([(TagMath.Pack([(1, TagMath.Core)]), 0.0), (TagMath.Pack([(2, TagMath.Core)]), 0.0)], FlatIdf).IsEmpty); }
    [Fact] public void Score_ReportsMatchedContributions() {
        var profile = TagMath.BuildProfile([TagMath.Pack([(1, TagMath.Core), (2, TagMath.Incidental)])], FlatIdf); var matched = new List<(int Id, double Contribution)>();
        TagMath.Score(TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core), (3, TagMath.Core)]), profile, FlatIdf, matched); Assert.Equal(2, matched.Count); var byId = matched.ToDictionary(m => m.Id, m => m.Contribution);
        Assert.True(byId[1] > byId[2]);
    }
    [Fact] public void Score_PenalisesHeavilyTaggedSeries() {
        var profile = TagMath.BuildProfile([TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])], FlatIdf); var sparse = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        var rich = TagMath.Pack(Enumerable.Range(1, 60).Select(id => (id, id <= 2 ? TagMath.Core : TagMath.Recurrent)).ToList()); Assert.True(TagMath.Score(sparse, profile, FlatIdf) > TagMath.Score(rich, profile, FlatIdf) * 2);
    }
    [Fact] public void SearchScorer_IsIndifferentToHowElseATagIsTagged() {
        var profile = TagMath.BuildProfile([TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])], FlatIdf); var sparse = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        var rich = TagMath.Pack(Enumerable.Range(1, 60).Select(id => (id, id <= 2 ? TagMath.Core : TagMath.Recurrent)).ToList()); Assert.Equal(SearchScore(sparse, profile), SearchScore(rich, profile), 6);
    }
    private static double SearchScore(byte[] blob, TagMath.Profile profile) => SemanticSearcher.ScoreAgainstQueryTags(blob, profile, FlatIdf);
    [Fact] public void Sharpening_ConcentratesTheProfileOnWhatTheSeedsAgreeAbout() {
        var shared = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core), (3, TagMath.Core)]); var noisy = TagMath.Pack([(1, TagMath.Core), (4, TagMath.Core), (5, TagMath.Core), (6, TagMath.Core)]);
        var seeds = new[] { TagMath.Pack([(1, TagMath.Core), (4, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (5, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (6, TagMath.Core)]) };
        var flat = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], FlatIdf); var sharp = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], FlatIdf, sharpening: 3.0); Assert.True(flat.IdfWeight[1] > flat.IdfWeight[4]);
        Assert.True(sharp.IdfWeight[1] / sharp.IdfWeight[4] > flat.IdfWeight[1] / flat.IdfWeight[4], "sharpening should widen the ratio between an agreed tag and a one-seed tag");
        Assert.True(TagMath.Score(noisy, flat, FlatIdf) > TagMath.Score(shared, flat, FlatIdf)); Assert.True(TagMath.Score(shared, sharp, FlatIdf) > TagMath.Score(noisy, sharp, FlatIdf));
    }
    [Fact] public void Sharpening_OfOne_IsTheProfileUnchanged() {
        var seeds = new[] { TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]), TagMath.Pack([(2, TagMath.Core), (3, TagMath.Core)]) };
        static double Idf(int id) => 1.0 + id;
        var implicitOne = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Idf); var explicitOne = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Idf, sharpening: 1.0); Assert.Equal(implicitOne.Norm, explicitOne.Norm);
        Assert.Equal(implicitOne.IdfWeight, explicitOne.IdfWeight);
    }
    [Fact] public void CategoryWeight_LiftsStoryTagsOnly_AndTreatsAnUncategorisedTagAsNeutral() {
        Assert.Equal(3.0, TagMath.CategoryWeight("Themes", 3.0)); Assert.Equal(3.0, TagMath.CategoryWeight("Relationship", 3.0)); Assert.Equal(1.0, TagMath.CategoryWeight("Character Traits", 3.0));
        Assert.Equal(1.0, TagMath.CategoryWeight("Sexual Content", 3.0)); Assert.Equal(1.0, TagMath.CategoryWeight("Narrative Tropes", 3.0)); Assert.Equal(1.0, TagMath.CategoryWeight("Locations", 3.0));
        Assert.Equal(1.0, TagMath.CategoryWeight("", 3.0)); Assert.Equal(1.0, TagMath.CategoryWeight(null, 3.0)); Assert.Equal(1.0, TagMath.CategoryWeight("Themes", 1.0));
    }
    [Fact] public void CategoryWeight_PrefersTheSharedPremise_OverTheSharedGenreTropes() {
        var premise = TagMath.Pack([(1, TagMath.Core)]); var tropes = TagMath.Pack([(4, TagMath.Core), (5, TagMath.Core), (6, TagMath.Core)]);
        var seeds = new[] { TagMath.Pack([(1, TagMath.Core), (4, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (5, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (6, TagMath.Core)]), };
        static double Idf(int id) => id == 1 ? 1.0 : 2.0;
        static double Category(int id) => id == 1 ? 4.0 : 1.0;
        var flat = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Idf); var weighted = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Idf, categoryWeight: Category);
        Assert.True(TagMath.Score(tropes, flat, Idf) > TagMath.Score(premise, flat, Idf), "without categories the trope-matcher should win, which is the bug");
        Assert.True(TagMath.Score(premise, weighted, Idf, categoryWeight: Category) > TagMath.Score(tropes, weighted, Idf, categoryWeight: Category), "weighting the story category should hand it to the premise-matcher");
    }
    [Fact] public void CategoryWeight_OfOne_LeavesScoringExactlyWhereItWas() {
        var seeds = new[] { TagMath.Pack([(1, TagMath.Core), (2, TagMath.Defining)]), TagMath.Pack([(2, TagMath.Core), (3, TagMath.Core)]), };
        var candidate = TagMath.Pack([(2, TagMath.Core), (3, TagMath.Incidental)]);
        static double Idf(int id) => 1.0 + id;
        static double Off(int id) => TagMath.CategoryWeight("Themes", 1.0);
        var plain = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Idf); var offKnob = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Idf, categoryWeight: Off); Assert.Equal(plain.IdfWeight, offKnob.IdfWeight);
        Assert.Equal(plain.Norm, offKnob.Norm); Assert.Equal(TagMath.Score(candidate, plain, Idf), TagMath.Score(candidate, offKnob, Idf, categoryWeight: Off));
    }
    [Fact] public void Consensus_WidensTheGapBetweenAnAgreedTagAndAHalfAgreedOne() {
        var seeds = new[] { TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core)]), };
        var linear = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], FlatIdf); var squared = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], FlatIdf, consensus: 2.0);
        var cubed = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], FlatIdf, consensus: 3.0); double Ratio(TagMath.Profile p) => p.IdfWeight[1] / p.IdfWeight[2]; Assert.Equal(2.0, Ratio(linear), 6);
        Assert.Equal(4.0, Ratio(squared), 6); Assert.Equal(8.0, Ratio(cubed), 6); Assert.Equal(linear.IdfWeight[1], cubed.IdfWeight[1], 6);
    }
    [Fact] public void Consensus_CarriesNoRarity_WhichIsWhatSeparatesItFromSharpening() {
        var seeds = new[] { TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]), };
        static double Lopsided(int id) => id == 1 ? 0.5 : 8.0;
        var linear = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Lopsided); var consensus = TagMath.BuildProfile([.. seeds.Select(b => (b, 1.0))], Lopsided, consensus: 4.0);
        Assert.Equal(linear.IdfWeight[2] / linear.IdfWeight[1], consensus.IdfWeight[2] / consensus.IdfWeight[1], 6);
    }
    private static Dictionary<int, TagInfo> TreeVocab() => new() {
        [1] = new TagInfo("Swordplay", 200, false, "Activities", "Activities > Physical > Swordplay"),
        [2] = new TagInfo("Martial Arts", 300, false, "Activities", "Activities > Physical > Martial Arts"),
        [3] = new TagInfo("Physical", 9000, false, "Activities", "Activities > Physical"),
        [4] = new TagInfo("Cooking", 250, false, "Themes", "Themes > Food > Cooking"),
    };
    [Fact] public void TagTree_IsEmptyAtZeroDecay_SoTheChannelScoresExactlyAsBefore() {
        var off = TagMath.TagTree.Build(TreeVocab(), decay: 0, includeSelf: false, activeCount: 10_000); Assert.True(off.IsEmpty); var blob = TagMath.Pack([(1, TagMath.Core)]);
        var profile = TagMath.BuildProfile([(blob, 1.0)], Idf, tree: off); var withoutTree = TagMath.BuildProfile([(blob, 1.0)], Idf); Assert.Equal(withoutTree.Norm, profile.Norm, 12);
        Assert.Equal(TagMath.Score(blob, withoutTree, Idf), TagMath.Score(blob, profile, Idf, tree: off), 12);
        static double Idf(int id) => 2.0;
    }
    [Fact] public void TagTree_LetsSiblingsMatchThroughTheirSharedParent() {
        var vocab = TreeVocab(); double Idf(int id) => vocab.TryGetValue(id, out var t) ? Math.Log(10_000.0 / t.SeriesCount) : 1.0; var tree = TagMath.TagTree.Build(vocab, decay: 0.5, includeSelf: false, activeCount: 10_000);
        var seed = TagMath.Pack([(1, TagMath.Core)]); var sibling = TagMath.Pack([(2, TagMath.Core)]); var stranger = TagMath.Pack([(4, TagMath.Core)]); var profile = TagMath.BuildProfile([(seed, 1.0)], Idf, tree: tree);
        Assert.Equal(0, TagMath.Score(sibling, TagMath.BuildProfile([(seed, 1.0)], Idf), Idf)); var siblingScore = TagMath.Score(sibling, profile, Idf, tree: tree); var strangerScore = TagMath.Score(stranger, profile, Idf, tree: tree);
        Assert.True(siblingScore > 0, "a sibling should match through the shared parent"); Assert.Equal(0, strangerScore);
    }
    [Fact] public void TagTree_PricesAnAncestorByItsOwnRarity_NotByTheTagThatImpliedIt() {
        var vocab = TreeVocab(); var tree = TagMath.TagTree.Build(vocab, decay: 0.5, includeSelf: false, activeCount: 10_000); var parent = Assert.Single(tree.AncestorsOf(1), a => a.Decay == 0.5);
        Assert.True(parent.Id < 0, "ancestor ids are negative so they cannot collide with tag ids"); var parentIdf = Math.Log(10_000.0 / 9_000.0); Assert.Equal(parentIdf, parent.Idf, 6);
        Assert.True(Math.Log(10_000.0 / 200.0) > parent.Idf * 10);
    }
    [Fact] public void TagTree_DecaysPerLevel() { var tree = TagMath.TagTree.Build(TreeVocab(), decay: 0.5, includeSelf: false, activeCount: 10_000); var ancestors = tree.AncestorsOf(1).OrderBy(a => a.Decay).ToList(); Assert.Equal(2, ancestors.Count); Assert.Equal(0.25, ancestors[0].Decay, 6); Assert.Equal(0.5, ancestors[1].Decay, 6); }
    [Fact] public void TagTree_IncludesSelfOnlyWhenAsked() {
        var without = TagMath.TagTree.Build(TreeVocab(), 0.5, includeSelf: false, activeCount: 10_000); var with = TagMath.TagTree.Build(TreeVocab(), 0.5, includeSelf: true, activeCount: 10_000);
        Assert.Equal(2, without.AncestorsOf(1).Length); Assert.Equal(3, with.AncestorsOf(1).Length); Assert.Contains(with.AncestorsOf(1), a => a.Decay == 1.0);
    }
    [Fact] public void TagTree_GivesAncestorsNegativeIds_SoTheUiCanNeverNameThem() {
        var vocab = TreeVocab(); var tree = TagMath.TagTree.Build(vocab, 0.5, includeSelf: true, activeCount: 10_000);
        foreach (var ancestor in tree.AncestorsOf(1)) { Assert.True(ancestor.Id < 0); Assert.False(vocab.ContainsKey(ancestor.Id)); }
    }
    [Fact] public void TagTree_IgnoresAVocabularyWithNoPaths_SoAStaleIndexDegradesCleanly() {
        var stale = new Dictionary<int, TagInfo> { [1] = new TagInfo("Swordplay", 200, false, "Activities"), [2] = new TagInfo("Martial Arts", 300, false, "Activities"), };
        var tree = TagMath.TagTree.Build(stale, decay: 0.5, includeSelf: false, activeCount: 10_000); Assert.True(tree.IsEmpty);
    }
    private static (TagMath.Profile Positive, (byte[] Blob, double Weight)[] Avoided) ContrastFixture() {
        var positive = TagMath.BuildProfile([(TagMath.Pack([(7, TagMath.Core)]), 78.0), (TagMath.Pack([(7, TagMath.Core), (9, TagMath.Core)]), 2.0), (TagMath.Pack([(99, TagMath.Core)]), 10.0),], FlatIdf);
        var shared = TagMath.Pack([(7, TagMath.Core), (9, TagMath.Core)]);
        (byte[], double)[] avoided =
        [(shared, 1.0), (shared, 1.0), (shared, 1.0), (shared, 1.0), (TagMath.Pack([(8, TagMath.Core)]), 1.0),];
        return (positive, avoided);
    }
    [Fact] public void ContrastiveProfile_DropsAFacetOnlyOneAvoidedTitleCarries() { var (positive, avoided) = ContrastFixture(); var contrast = TagMath.BuildContrastiveProfile(positive, avoided, FlatIdf, minSupport: 2, margin: 1.0); Assert.False(contrast.IdfWeight.ContainsKey(8)); }
    [Fact] public void ContrastiveProfile_DropsAFacetTheReadersOwnShelfIsFullOf() { var (positive, avoided) = ContrastFixture(); var contrast = TagMath.BuildContrastiveProfile(positive, avoided, FlatIdf, minSupport: 2, margin: 1.0); Assert.False(contrast.IdfWeight.ContainsKey(7)); }
    [Fact] public void ContrastiveProfile_KeepsAFacetTheAvoidedSetCarriesAndTheShelfDoesNot() {
        var (positive, avoided) = ContrastFixture(); var contrast = TagMath.BuildContrastiveProfile(positive, avoided, FlatIdf, minSupport: 2, margin: 1.0); Assert.Equal(0.8 - (2.0 / 90.0), contrast.IdfWeight[9], 6);
        Assert.Equal([9], contrast.IdfWeight.Keys.Order()); Assert.Equal(contrast.IdfWeight[9], contrast.Norm, 6);
    }
    [Fact] public void ContrastiveProfile_AtMarginZero_IsTheAvoidedProfileWithNothingSubtracted() {
        var (positive, avoided) = ContrastFixture(); var contrast = TagMath.BuildContrastiveProfile(positive, avoided, FlatIdf, minSupport: 2, margin: 0.0); Assert.Equal(0.8, contrast.IdfWeight[7], 6);
        Assert.Equal(0.8, contrast.IdfWeight[9], 6); Assert.False(contrast.IdfWeight.ContainsKey(8));
    }
    [Fact] public void ContrastiveProfile_IsEmptyForOneDislike() { var (positive, _) = ContrastFixture(); var contrast = TagMath.BuildContrastiveProfile(positive, [(TagMath.Pack([(9, TagMath.Core), (42, TagMath.Core)]), 1.0)], FlatIdf, minSupport: 2, margin: 1.0); Assert.True(contrast.IsEmpty); }
    [Fact] public void ContrastiveProfile_IsEmptyWithNothingAvoided() { var (positive, _) = ContrastFixture(); Assert.True(TagMath.BuildContrastiveProfile(positive, [], FlatIdf, minSupport: 2, margin: 1.0).IsEmpty); }
    [Fact]
    public void ContrastiveProfile_CountsSupportOnlyFromDefiningTagsAndAbove() { var incidental = TagMath.Pack([(9, TagMath.Incidental)]); var contrast = TagMath.BuildContrastiveProfile(TagMath.Profile.Empty, [(incidental, 1.0), (incidental, 1.0), (incidental, 1.0), (incidental, 1.0)], FlatIdf, minSupport: 2, margin: 1.0); Assert.True(contrast.IsEmpty); }
    [Theory] [InlineData(1.0, 1.0, 1.0)]
    [InlineData(0.75, 2.0, 1.5)]
    public void TagScoreLookup_MatchesDelegateScoreBitForBit(double candidateNormPower, double storyBoost, double formatBoost) {
        var vocab = new Dictionary<int, TagInfo> { [1] = new("Time Loop", 50, false, "Themes", "Themes > Time Loop"), [2] = new("Full Color", 500, false, "Work Info", "Work Info > Full Color"), [3] = new("School", 5000, false, "Locations", "Locations > School"), [70_000] = new("Overflow Tag", 25, false, "Themes", "Themes > Overflow Tag"), };
        const long activeCount = 100_000;
        double Idf(int id) => vocab.TryGetValue(id, out var info) && info.SeriesCount > 0 ? Math.Log((double)activeCount / info.SeriesCount) : 1.0;
        double Cat(int id) => TagMath.CategoryWeight(vocab.TryGetValue(id, out var info) ? info.Category : null, storyBoost, formatBoost); var seedBlob = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Defining), (70_000, TagMath.Recurrent)]);
        var candBlob = TagMath.Pack([(1, TagMath.Defining), (3, TagMath.Core), (70_000, TagMath.Core), (999, TagMath.Incidental)]); var profile = TagMath.BuildProfile([(seedBlob, 1.5)], Idf, sharpening: 1.5, categoryWeight: Cat);
        var lookup = TagMath.TagScoreLookup.Build(vocab, activeCount, storyBoost, formatBoost); var prepared = lookup.Prepare(profile); var expectedMatched = new List<(int Id, double Contribution)>();
        var actualMatched = new List<(int Id, double Contribution)>(); var expected = TagMath.Score(candBlob, profile, Idf, expectedMatched, candidateNormPower, Cat);
        var actual = TagMath.Score(candBlob, prepared, lookup, actualMatched, candidateNormPower); Assert.Equal(expected, actual); Assert.Equal(expectedMatched, actualMatched);
        var weightsWithZero = new Dictionary<int, double>(profile.IdfWeight) { [3] = 0.0 };
        var zeroProfile = new TagMath.Profile(weightsWithZero, profile.Norm); var preparedZero = lookup.Prepare(zeroProfile); expectedMatched.Clear(); actualMatched.Clear();
        var expectedZero = TagMath.Score(candBlob, zeroProfile, Idf, expectedMatched, candidateNormPower, Cat); var actualZero = TagMath.Score(candBlob, preparedZero, lookup, actualMatched, candidateNormPower);
        Assert.Equal(expectedZero, actualZero); Assert.Equal(expectedMatched, actualMatched); Assert.Contains(actualMatched, m => m.Id == 3 && m.Contribution == 0.0);
    }
}
