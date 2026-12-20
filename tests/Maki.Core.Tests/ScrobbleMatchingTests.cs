namespace Maki.Core.Tests;
public class ScrobbleMatchingTests {
    [Fact] public void ParsesWebLinks() { var ids = ScrobbleMatching.ParseWebLinks(["https://anilist.co/manga/30013", "https://myanimelist.net/manga/13", "https://mangabaka.org/8215",]); Assert.Equal("30013", ids["anilist"]); Assert.Equal("13", ids["mal"]); Assert.Equal("8215", ids["mangabaka"]); }
    [Theory] [InlineData("https://mangabaka.org/8215", "8215")]
    [InlineData("https://mangabaka.dev/8215", "8215")]
    [InlineData("https://mangabaka.org/manga/12033/Biomega", "12033")]
    [InlineData("https://mangabaka.org/manga/12033?ref=search", "12033")]
    public void ParsesMangaBakaLinkVariants(string url, string expected) { Assert.Equal(expected, ScrobbleMatching.ParseWebLinks([url])["mangabaka"]); }
    [Fact] public void FirstLinkPerServiceWins() { var ids = ScrobbleMatching.ParseWebLinks(["https://anilist.co/manga/1", "https://anilist.co/manga/2",]); Assert.Equal("1", ids["anilist"]); }
    [Fact] public void IgnoresUnrelatedLinks() { Assert.Empty(ScrobbleMatching.ParseWebLinks(["https://mangadex.org/title/abc", "not a url"])); }
    [Fact] public void AcceptsASchemelessHostByRetryingWithHttps() { var ids = ScrobbleMatching.ParseWebLinks(["anilist.co/manga/123"]); Assert.Equal("123", ids["anilist"]); }
    [Theory] [InlineData("https://anilist.co.evil.example/manga/30013")]
    [InlineData("https://evil.example/anilist.co/manga/30013")]
    [InlineData("https://notmyanimelist.net/manga/13")]
    [InlineData("https://mangabaka.org.evil.example/8215")]
    [InlineData("https://mangaupdates.com.evil.example/series/pb8uwds")]
    [InlineData("https://www.mangaupdates.com/series.html?id=12345")]
    public void RejectsForeignHostsWithAMatchingPath(string url) { Assert.Empty(ScrobbleMatching.ParseWebLinks([url])); }
    [Theory] [InlineData("https://anilist.co/manga/30013", "anilist", "30013")]
    [InlineData("https://www.anilist.co/manga/30013", "anilist", "30013")]
    [InlineData("https://myanimelist.net/manga/13", "mal", "13")]
    [InlineData("https://www.myanimelist.net/manga/13", "mal", "13")]
    [InlineData("https://mangabaka.org/8215", "mangabaka", "8215")]
    [InlineData("https://www.mangabaka.org/series/8215", "mangabaka", "8215")]
    [InlineData("https://mangabaka.dev/8215", "mangabaka", "8215")]
    [InlineData("https://www.mangaupdates.com/series/pb8uwds/one-piece", "mangaupdates", "pb8uwds")]
    [InlineData("https://mangaupdates.com/series/PB8UWDS", "mangaupdates", "pb8uwds")]
    [InlineData("https://www.mangaupdates.com/series/6028577/some-title", "mangaupdates", "6028577")]
    public void AcceptsRealHosts(string url, string service, string expectedId) { var ids = ScrobbleMatching.ParseWebLinks([url]); Assert.Equal(expectedId, ids[service]); }
    [Theory] [InlineData("Hajime no Ippo: Fighting Spirit!", "hajime no ippo fighting spirit")]
    [InlineData("  Frieren – Beyond   Journey's End ", "frieren beyond journey s end")]
    public void NormalizesTitles(string input, string expected) { Assert.Equal(expected, ScrobbleMatching.NormalizeTitle(input)); }
    [Theory] [InlineData("T\u014dky\u014d Revengers", "tokyo revengers")]
    [InlineData("Pok\u00e9mon", "pokemon")]
    [InlineData("\u30d0\u30ab", "\u30d0\u30ab")]
    public void NormalizeTitleDropsLatinAccentsOnly(string input, string expected) { Assert.Equal(expected, ScrobbleMatching.NormalizeTitle(input)); }
    [Fact] public void IdenticalTitlesScoreOne() { Assert.Equal(1.0, ScrobbleMatching.TitleSimilarity("Hajime no Ippo!", "hajime no ippo")); }
    [Fact] public void SimilarTitlesScoreHigh() { Assert.True(ScrobbleMatching.TitleSimilarity("Sono Bisque Doll wa Koi wo Suru", "Sono Bisque Doll ha Koi wo Suru") > 0.93); }
    [Fact] public void DifferentTitlesScoreLow() { Assert.True(ScrobbleMatching.TitleSimilarity("One Piece", "Berserk") < 0.5); }
    [Fact] public void BestCandidateAcceptsCloseMatch() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Some Other Manga", [], ""), new("2", "Hajime no Ippo", ["Fighting Spirit"], ""), };
        var best = ScrobbleMatching.BestCandidate("Hajime no Ippo", null, candidates); Assert.Equal("2", best?.Id);
    }
    [Fact] public void BestCandidatePrefersTheMangaOverANovelOfTheSameTitle() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Overlord", [], "u1", Novel: true), new("2", "Overlord", [], "u2"), };
        Assert.Equal("2", ScrobbleMatching.BestCandidate("Overlord", null, candidates)?.Id);
    }
    [Fact] public void BestCandidateMatchesOnAltTitles() {
        var candidates = new List<ScrobbleCandidate> { new("7", "その着せ替え人形は恋をする", ["My Dress-Up Darling"], ""), };
        var best = ScrobbleMatching.BestCandidate("My Dress-Up Darling", null, candidates); Assert.Equal("7", best?.Id);
    }
    [Fact] public void BestCandidateMatchesOnQueryAltTitle() {
        var candidates = new List<ScrobbleCandidate> { new("9", "Sousou no Frieren", [], ""), };
        var best = ScrobbleMatching.BestCandidate("Frieren: Beyond Journey's End", "Sousou no Frieren", candidates); Assert.Equal("9", best?.Id);
    }
    [Fact] public void BestCandidateRejectsBelowThreshold() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Hajime no Ippo Gaiden", [], ""), };
        Assert.Null(ScrobbleMatching.BestCandidate("Hajime no Ippo", null, candidates));
    }
    [Theory] [InlineData("She's Adopted a High School Boy!")]
    [InlineData("Magic, High School, and a Boy")]
    public void BestCandidateRejectsATitleItIsOnlyAFragmentOf(string candidateTitle) {
        var candidates = new List<ScrobbleCandidate> { new("1", candidateTitle, [], "") };
        Assert.Null(ScrobbleMatching.BestCandidate("High School Boy", null, candidates, 0.6));
    }
    [Fact] public void BestCandidateStillAcceptsAnAppendedSubtitle() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Hajime no Ippo: Fighting Spirit!", [], ""), };
        Assert.Equal("1", ScrobbleMatching.BestCandidate("Hajime no Ippo", null, candidates, 0.6)?.Id);
    }
    [Fact] public void BestCandidateAcceptsTheShorterFormToo() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Hajime no Ippo", [], "") };
        Assert.Equal("1", ScrobbleMatching.BestCandidate("Hajime no Ippo: Fighting Spirit!", null, candidates, 0.6)?.Id);
    }
    [Fact] public void BestCandidateStillRejectsATitleExtendedTooFar() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Naruto Gaiden: The Seventh Hokage", [], ""), };
        Assert.Null(ScrobbleMatching.BestCandidate("Naruto", null, candidates, 0.6));
    }
    [Fact] public void BestCandidateAcceptsAStrongMatchThatIsNotAnExtension() {
        var spyFamily = new List<ScrobbleCandidate> { new("1", "Spy Family", [], "") };
        var shieldHero = new List<ScrobbleCandidate> { new("2", "Rising of the Shield Hero", [], "") };
        Assert.Equal("1", ScrobbleMatching.BestCandidate("Spy x Family", null, spyFamily, 0.6)?.Id); Assert.Equal("2", ScrobbleMatching.BestCandidate("The Rising of the Shield Hero", null, shieldHero, 0.6)?.Id);
    }
    [Fact] public void BestCandidateWordBoundaryStopsAnExtensionMidWord() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Blue Locker", [], "") };
        Assert.Null(ScrobbleMatching.BestCandidate("Blue Lock", null, candidates, 0.6));
    }
    [Fact] public void BestCandidateLeavesAStricterCallerAlone() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Spy Family", [], "") };
        Assert.Null(ScrobbleMatching.BestCandidate("Spy x Family", null, candidates));
    }
    [Fact] public void BestCandidateHandlesEmptyList() { Assert.Null(ScrobbleMatching.BestCandidate("Anything", null, [])); }
    [Fact] public void BestCandidateRejectsSharedPrefixWithSwappedWord() {
        var candidates = new List<ScrobbleCandidate> { new("1", "Boy Meets Girl (Wone)", [], ""), };
        Assert.Null(ScrobbleMatching.BestCandidate("Boy Meets Maria", null, candidates, threshold: 0.6));
    }
    [Fact] public void MatchScore_is_zero_when_a_gate_fails() {
        Assert.Equal(0, ScrobbleMatching.MatchScore(["High School Boy"], "Magic, High School, and a Boy", 0.6)); Assert.Equal(0, ScrobbleMatching.MatchScore(["Boy Meets Girl"], "Boy Meets Maria", 0.6));
        Assert.InRange(ScrobbleMatching.MatchScore(["Hajime no Ippo"], "Hajime no Ippo: Fighting Spirit!", 0.6), 0.6, 0.85); Assert.Equal(1, ScrobbleMatching.MatchScore(["Nothing", "Blue Lock"], "BLUE LOCK", 0.6));
    }
}
