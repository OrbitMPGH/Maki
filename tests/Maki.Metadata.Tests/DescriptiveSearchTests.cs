using System.Globalization;
using System.Runtime.InteropServices;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.SearchProfiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

public class DescriptiveSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "maki-desc-search-" + Guid.NewGuid().ToString("N"));

    public DescriptiveSearchTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Ignore temp cleanup failure on Windows.
        }

        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("monster naoki urasawa", "Naoki Urasawa", true)]
    [InlineData("vagabond by takehiko inoue", "Takehiko Inoue", true)]
    [InlineData("tokyo rev", null, true)]
    [InlineData("boxing underdog story", null, false)]
    [InlineData("a timid bullied boy slowly learns street fighting", "Boy Street", false)]
    public void IsName_ReadsShortQueriesAndMostlyCreatorQueriesAsNames(string query, string? creator, bool expected)
    {
        var smart = new SemanticSearchOutcome(
            [], null, creator is null ? [] : [new Maki.Metadata.Catalogue.ResolvedCredit(creator, [], 5)]);

        Assert.Equal(expected, DescriptiveSearcher.IsName(query, smart));
        Assert.True(DescriptiveSearcher.IsName(query, smart with { Named = true }));
    }

    [Fact]
    public void ParseQuery_PreservesShortContentWordsLikeFitAndExtractsClauses()
    {
        var parsed = DescriptiveSearcher.ParseQuery(
            "an ordinary guy that works on himself and surprises everyone when he comes back and he's really fit");

        Assert.Empty(parsed.NegatedTerms);
        Assert.Contains(parsed.Clauses, c => c.Contains("fit", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.Clauses, c => c.Contains("comes back", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(parsed.Clauses.Count, 3, 6);
    }

    [Fact]
    public void ParseQuery_ExtractsCompoundNegationsAndRemovesThemFromPositiveText()
    {
        var parsed = DescriptiveSearcher.ParseQuery(
            "a depressed loser who quietly gets his life together through boxing training, no fantasy or superpowers");

        Assert.Contains("fantasy", parsed.NegatedTerms, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("superpowers", parsed.NegatedTerms, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("fantasy", parsed.PositiveText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("superpowers", parsed.PositiveText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("boxing", parsed.Keywords, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_ExtractsRatherThanAndWithoutNegations()
    {
        var parsed = DescriptiveSearcher.ParseQuery(
            "slow-burn romance between working adults without high school drama, rather than harem");

        Assert.Contains(parsed.NegatedTerms, n => n.Contains("high school", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.NegatedTerms, n => n.Contains("harem", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseQuery_LeavesALongPhraseAfterNoInTheDescription()
    {
        var parsed = DescriptiveSearcher.ParseQuery(
            "a man with a lizard head and no memory hunts sorcerers in a grimy city with a friend who runs a dumpling restaurant");

        Assert.Empty(parsed.NegatedTerms);
        Assert.Contains("sorcerers", parsed.PositiveText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("a loner who has no friends and slowly opens up")]
    [InlineData("a girl who was not popular at school")]
    [InlineData("no one believes the detective")]
    [InlineData("boy with no magic in a magical world relies on brute strength")]
    [InlineData("a boy born without limbs hunts demons")]
    [InlineData("he keeps rushing to help without telling her")]
    [InlineData("he attends school in hell without anyone finding out")]
    [InlineData("a girl with glasses, I'm not sure about the title")]
    [InlineData("he wakes up with amnesia, not remembering who he is")]
    [InlineData("the dragon does not initially know him")]
    [InlineData("an expelled heir with no skills finds a dungeon")]
    [InlineData("someone else was summoned instead of him")]
    [InlineData("things go wrong that are not his fault")]
    [InlineData("a steady supply of food without any trouble")]
    public void ParseQuery_KeepsDescriptiveNegations(string query)
    {
        Assert.Empty(DescriptiveSearcher.ParseQuery(query).NegatedTerms);
    }

    [Fact]
    public void ParseQuery_StopsAnExclusionAtTheNextClause()
    {
        var parsed = DescriptiveSearcher.ParseQuery("a heist crew pulls one last job, no romance while they plan it");

        Assert.Equal(["romance"], parsed.NegatedTerms);
        Assert.Contains("plan it", parsed.PositiveText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("slow burn romance between adults, no high school stuff please", "high school")]
    [InlineData("a duke's daughter who is thrilled about it, no angst at all", "angst")]
    [InlineData("a thriller that keeps me guessing, without any supernatural explanation at the end", "supernatural")]
    [InlineData("post apocalypse survival, not zombies though", "zombies")]
    [InlineData("cosy farming instead of fighting", "fighting")]
    [InlineData("a smart lead who plans ahead, not someone who just gets handed cheat powers", "cheat powers")]
    public void ParseQuery_DropsFillerFromAnExclusion(string query, string expected)
    {
        Assert.Equal([expected], DescriptiveSearcher.ParseQuery(query).NegatedTerms);
    }

    // One long hyphenated "word" beside many short ones is padded into gigabytes of tensors.
    [Theory]
    [InlineData("no {0}")]
    [InlineData("not someone who just gets handed {0}")]
    public void ParseQuery_LimitsHowManyExclusionsThereAreAndHowLong(string first)
    {
        var parsed = DescriptiveSearcher.ParseQuery(
            string.Format(first, string.Join('-', Enumerable.Repeat("a", 280))) +
            string.Concat(Enumerable.Range(0, 170).Select(i => $", no q{i:000}")));

        Assert.Equal(12, parsed.NegatedTerms.Count);
        Assert.All(parsed.NegatedTerms, t => Assert.InRange(t.Length, 3, 60));
    }

    [Fact]
    public void ParseQuery_KeepsEveryExclusionInAList() =>
        Assert.Equal(
            ["harem", "video game menus"],
            DescriptiveSearcher.ParseQuery("dark fantasy, no harem and no video game menus popping up").NegatedTerms);

    [Theory]
    [InlineData("Dumbass Zombies!!!", "zombies", true)]
    [InlineData("Zombie Land", "zombies", true)]
    [InlineData("The Magic Emperor", "magic", true)]
    [InlineData("Magical Girl Site", "magic", false)]
    [InlineData("Dragon Head", "zombies", false)]
    public void TitleNamesExclusion_MatchesWholeWords(string title, string excluded, bool expected) =>
        Assert.Equal(expected, DescriptiveSearcher.TitleNamesExclusion(title, [excluded]));

    [Fact]
    public void ParseQuery_RemovesAnUnwantedClauseFromTheDescription()
    {
        const string query = "villainess story but not another one where every guy falls in love with her";
        var parsed = DescriptiveSearcher.ParseQuery(query);

        Assert.DoesNotContain("guy", parsed.PositiveText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(parsed.NegatedTerms);
    }

    [Fact]
    public void ReserveChannelLeaders_BringsASingleSignalLeaderIntoTheSlice()
    {
        int[] order = [0, 1, 2, 3, 4, 5];
        float[] synopsis = [0f, 0f, 0f, 0f, 0f, 1f];
        float[] excluded = [0f, 0f, 0f, 0f, 1f, 0f];

        DescriptiveSearcher.ReserveChannelLeaders(order, 3, [0f, 0f, 0f, 0f, 0.6f, 0f], synopsis, excluded);

        Assert.Equal([0, 1, 5, 2, 3, 4], order);
    }

    [Fact]
    public async Task SynopsisIndex_BuildsInTheBackgroundAndRebuildsForANewDump()
    {
        var dump = Path.Combine(_dir, "mangabaka.db");
        void WriteDump(string synopsis)
        {
            File.Delete(dump);
            using var conn = new SqliteConnection($"Data Source={dump};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE series (id INTEGER PRIMARY KEY, state TEXT, description TEXT);
                INSERT INTO series VALUES (1, 'active', $s), (2, 'active', 'A jazz bar'), (3, 'merged', 'An unlabeled jazz CD');
                """;
            cmd.Parameters.AddWithValue("$s", synopsis);
            cmd.ExecuteNonQuery();
        }

        WriteDump("He inherits an unlabeled CD of jazz");
        var index = new SynopsisIndex(new MangaBakaDumpOptions(dump, _dir), NullLogger<SynopsisIndex>.Instance);

        Assert.Empty(await index.SearchAsync(["unlabeled", "jazz"], 10, _ => true, 2));
        await index.Building;
        var hits = await index.SearchAsync(["unlabeled", "jazz"], 10, _ => true, 2);
        Assert.Equal([1L, 2L], hits.Select(h => h.Id));
        Assert.True(hits[0].Score > hits[1].Score);

        Assert.Equal([1L, 2L], await index.HoldingAsync(["jazz"], 5, _ => true, 2));
        Assert.Empty(await index.HoldingAsync(["jazz"], 1, _ => true, 2));
        Assert.Equal([1L], await index.HoldingAsync(["jazz", "unlabeled"], 5, _ => true, 2));
        Assert.Equal([2L], await index.HoldingAsync(["jazz bars"], 5, _ => true, 2));
        Assert.Empty(await index.HoldingAsync(["jazz cd"], 5, _ => true, 2));
        Assert.Empty(await index.HoldingAsync(["jazz", "missing"], 5, _ => true, 2));

        // A local embedding build finds more series over time, which the file has to follow.
        await index.SearchAsync(["jazz"], 10, _ => true, 2);
        Assert.True(index.Building.IsCompleted);
        await index.SearchAsync(["jazz"], 10, _ => true, 40);
        await index.Building;
        Assert.EndsWith("|40", KeywordPostings.ReadStamp(index.IndexPath));

        WriteDump("A chauffeur leaves his body");
        File.SetLastWriteTimeUtc(dump, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal([1L, 2L], (await index.SearchAsync(["unlabeled", "jazz"], 10, _ => true, 2)).Select(h => h.Id));
        await index.Building;
        Assert.Equal([1L], (await index.SearchAsync(["chauffeur"], 10, _ => true, 2)).Select(h => h.Id));
    }

    [Fact]
    public void ParseQuery_StripsTheOneWhereFiller()
    {
        var parsed = DescriptiveSearcher.ParseQuery("that one where the guy gets sent back in time to high school");

        Assert.StartsWith("the guy", parsed.PositiveText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Help me find a manhwa where the empress is executed", "the empress is executed")]
    [InlineData("Looking for a manga about a chef who cooks for ghosts", "a chef who cooks for ghosts")]
    [InlineData("What is the name of the isekai manga where he opens a bakery", "isekai he opens a bakery")]
    [InlineData("a boy finds a manga that predicts the future", "a boy finds a manga that predicts the future")]
    public void ParseQuery_StripsTheQuestionButKeepsTheGenreAndTheStory(string query, string expected) =>
        Assert.Equal(expected, DescriptiveSearcher.ParseQuery(query).PositiveText, ignoreCase: true);

    [Fact]
    public void ParseQuery_DoesNotSplitShortNounPairsOnAnd()
    {
        var parsed = DescriptiveSearcher.ParseQuery(
            "dark psychological thriller, morally grey, cat and mouse mind games");

        Assert.Contains(parsed.Clauses, c => c.Contains("cat and mouse", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(parsed.Clauses, c => c.Equals("cat", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateStaged_AcceptsValidSearchProfilesDatabase()
    {
        var path = CreateSearchProfilesDb(rows: 1050, dims: 256, modelVersion: EmbeddingModelProfile.Base.Version);
        var count = SearchProfileInstaller.ValidateStaged(path, EmbeddingModelProfile.Base.Version, 256);
        Assert.Equal(1050, count);
    }

    [Theory]
    [InlineData("user_entry")]
    [InlineData("user_state")]
    [InlineData("pending_user")]
    public void ValidateStaged_RefusesPerUserTables(string table)
    {
        var path = CreateSearchProfilesDb(rows: 1050, dims: 256, modelVersion: EmbeddingModelProfile.Base.Version,
            extraSql: $"CREATE TABLE {table} (user_id INTEGER)");
        var ex = Assert.Throws<InvalidOperationException>(
            () => SearchProfileInstaller.ValidateStaged(path, EmbeddingModelProfile.Base.Version, 256));
        Assert.Contains("per-user", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateStaged_RefusesUnexpectedTables()
    {
        var path = CreateSearchProfilesDb(rows: 1050, dims: 256, modelVersion: EmbeddingModelProfile.Base.Version,
            extraSql: "CREATE TABLE scratch_notes (x TEXT)");
        var ex = Assert.Throws<InvalidOperationException>(
            () => SearchProfileInstaller.ValidateStaged(path, EmbeddingModelProfile.Base.Version, 256));
        Assert.Contains("unexpected tables", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateStaged_RefusesModelVersionMismatch()
    {
        var path = CreateSearchProfilesDb(rows: 1050, dims: 256, modelVersion: "other-model-v1");
        var ex = Assert.Throws<InvalidOperationException>(
            () => SearchProfileInstaller.ValidateStaged(path, EmbeddingModelProfile.Base.Version, 256));
        Assert.Contains("other-model-v1", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Its own header and rows agree, so only the width this install uses can tell it apart.</summary>
    [Fact]
    public void ValidateStaged_RefusesAnotherWidth()
    {
        var path = CreateSearchProfilesDb(rows: 1050, dims: 16, modelVersion: EmbeddingModelProfile.Base.Version);
        var ex = Assert.Throws<InvalidOperationException>(
            () => SearchProfileInstaller.ValidateStaged(path, EmbeddingModelProfile.Base.Version, 256));
        Assert.Contains("256", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchProfileCache_SearchesWithoutThePostingsWhileTheFileIsMovedOrAnotherBuildRuns()
    {
        var path = CreateSearchProfilesDb(rows: 10, dims: 256, modelVersion: EmbeddingModelProfile.Base.Version);
        var embOptions = new EmbeddingOptions(_dir, Path.Combine(_dir, "embeddings.db"), _dir, EmbeddingModelProfile.Base);
        var missing = new SearchProfileCache(
            new SearchProfileOptions(Path.Combine(_dir, "moved.db"), _dir), embOptions, NullLogger<SearchProfileCache>.Instance);
        Assert.Null(missing.DatabaseStamp());

        var turn = new Turn();
        var free = false;
        var cache = new SearchProfileCache(new SearchProfileOptions(path, _dir), embOptions, NullLogger<SearchProfileCache>.Instance)
        {
            EnterBuild = () => free ? turn : null,
        };
        Assert.Contains(1L, await cache.SearchFtsAsync(["boxing"]));
        await cache.BuildingPostings;
        Assert.False(File.Exists(Path.ChangeExtension(path, ".keywords")));

        free = true;
        await cache.SearchFtsAsync(["boxing"]);
        await cache.BuildingPostings;
        Assert.True(File.Exists(Path.ChangeExtension(path, ".keywords")));
        Assert.Equal(1, turn.Left);
    }

    [Fact]
    public async Task SynopsisIndex_WaitsForItsTurnAndGivesItBack()
    {
        var dump = Path.Combine(_dir, "mangabaka.db");
        using (var conn = new SqliteConnection($"Data Source={dump};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE series (id INTEGER PRIMARY KEY, state TEXT, description TEXT);
                INSERT INTO series VALUES (1, 'active', 'A jazz bar');
                """;
            cmd.ExecuteNonQuery();
        }

        var turn = new Turn();
        var free = false;
        var index = new SynopsisIndex(new MangaBakaDumpOptions(dump, _dir), NullLogger<SynopsisIndex>.Instance)
        {
            EnterBuild = () => free ? turn : null,
        };
        Assert.Empty(await index.SearchAsync(["jazz"], 5, _ => true, 1));
        await index.Building;
        Assert.False(File.Exists(index.IndexPath));

        free = true;
        await index.SearchAsync(["jazz"], 5, _ => true, 1);
        await index.Building;
        Assert.Equal(1L, Assert.Single(await index.SearchAsync(["jazz"], 5, _ => true, 1)).Id);
        Assert.Equal(1, turn.Left);
    }

    private sealed class Turn : IDisposable
    {
        public int Left { get; private set; }

        public void Dispose() => Left++;
    }

    [Fact]
    public async Task SearchProfileCache_LoadsVectorsAndRunsFts5Recall()
    {
        var path = CreateSearchProfilesDb(rows: 10, dims: 256, modelVersion: EmbeddingModelProfile.Base.Version);
        var embOptions = new EmbeddingOptions(_dir, Path.Combine(_dir, "embeddings.db"), _dir, EmbeddingModelProfile.Base);
        var cache = new SearchProfileCache(new SearchProfileOptions(path, _dir), embOptions, NullLogger<SearchProfileCache>.Instance);

        var loaded = await cache.GetAsync();
        Assert.NotNull(loaded);
        Assert.Equal(10, loaded.Count);
        Assert.Equal(256, loaded.Dimensions);
        Assert.True(loaded.TryGetSlot(1, out var slot));
        Assert.False(loaded.IsThinAt(slot));

        var ftsHits = await cache.SearchFtsAsync(["boxing", "underdog"], limit: 10);
        Assert.Contains(1L, ftsHits);
        await cache.BuildingPostings;
        Assert.True(File.Exists(Path.ChangeExtension(path, ".keywords")));
        Assert.Equal(ftsHits, await cache.SearchFtsAsync(["boxing", "underdog"], limit: 10));
        Assert.Equal(await cache.SearchFtsAsync(["series"], limit: 5), [2L, 3L, 4L, 5L, 6L]);

        var texts = await cache.GetProfileTextsAsync([1L, 2L, 999L]);
        Assert.Equal(2, texts.Count);
        Assert.Equal(
            new ProfileText(
                "A bullied underdog rebuilds his life through boxing training.",
                "earnest, uplifting",
                "timid boy trains with gymmates"),
            texts[1L]);

        Assert.True(cache.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(cache.IsLoaded);
    }

    [Fact]
    public async Task ProfileTexts_AreFoundWhenTheTextRowsAreNotInVectorOrder()
    {
        var path = CreateSearchProfilesDb(rows: 10, dims: 256, modelVersion: EmbeddingModelProfile.Base.Version,
            extraSql: "INSERT INTO profile_fts VALUES (3, 'moved', '', '', ''); DELETE FROM profile_fts WHERE rowid = 1; INSERT INTO profile_fts (rowid, id) VALUES (7, 500)");
        var embOptions = new EmbeddingOptions(_dir, Path.Combine(_dir, "embeddings.db"), _dir, EmbeddingModelProfile.Base);
        var cache = new SearchProfileCache(new SearchProfileOptions(path, _dir), embOptions, NullLogger<SearchProfileCache>.Instance);

        var unloaded = await cache.GetProfileTextsAsync([2L, 5L]);
        await cache.GetAsync();
        var texts = await cache.GetProfileTextsAsync([2L, 5L]);

        Assert.Equal("Series premise 2", texts[2L].Premise);
        Assert.Equal("Series premise 5", texts[5L].Premise);
        Assert.Equal(unloaded, texts);
    }

    [Fact]
    public void CrossEncoderReranker_BuildPairAddsTheSeparatorsTheModelExpects() =>
        Assert.Equal(
            [0L, 1000L, 2000L, 2L, 2L, 3000L, 4000L, 5000L, 2L],
            CrossEncoderReranker.BuildPair([1000, 2000], [3000, 4000, 5000], maxTokens: 32, maxQueryTokens: 10));

    [Fact]
    public void CrossEncoderReranker_BuildPairRespectsMaxQueryAndTotalBudgets()
    {
        var ids = CrossEncoderReranker.BuildPair(
            Enumerable.Range(1000, 120).ToArray(), Enumerable.Range(5000, 400).ToArray(), maxTokens: 320, maxQueryTokens: 80);

        Assert.Equal(320, ids.Length);
        Assert.Equal([1079L, 2L, 2L, 5000L], ids[80..84]);
        Assert.Equal(2L, ids[^1]);
    }

    [Fact]
    public void CrossEncoderReranker_TokenizesLowerCasedCharactersAndKeepsUnknownsApart()
    {
        var vocab = Path.Combine(_dir, "vocab.json");
        var merges = Path.Combine(_dir, "merges.txt");
        File.WriteAllText(vocab, """{"<s>":0,"<pad>":1,"</s>":2,"<unk>":3,"a":4,"b":5,"\u00e9":6,"!":7,"ab":8}""");
        File.WriteAllText(merges, "#version: 0.2\na b\n");
        var tokenizer = CrossEncoderReranker.CreateTokenizer(vocab, merges);

        // A decomposed accent is composed first, and a character the model lacks does not swallow its neighbours.
        Assert.Equal([8, 6, 7, 3, 8], CrossEncoderReranker.Encode(tokenizer, "AB e\u0301! \u732b ab"));
        Assert.Equal([8], CrossEncoderReranker.Encode(tokenizer, "ab\ud83d").Take(1));
    }

    [Fact]
    public void RerankTopSlice_PromotesStrongCrossEncoderMatchWhileRespectingNegationPenalty()
    {
        int[] topSlice = [0, 1, 2];
        // Candidate 2 had the lowest Stage-1 score, highest logit, no negation penalty
        // Candidate 1 had a high logit too, but a heavy explicit negation penalty
        float[] logits = [-1.0f, 5.0f, 5.0f];
        float[] stage1Totals = [1.0f, 0.8f, 0.5f];
        float[] popPriors = [0.6f, 0.6f, 0.6f];
        float[] negPenalties = [0.0f, 0.9f, 0.0f];

        var reranked = DescriptiveSearcher.RerankTopSlice(
            topSlice, logits, stage1Totals, popPriors, negPenalties, _ => 8.0);

        Assert.Equal(2, reranked[0]);
        Assert.Equal(1, reranked[^1]);
    }

    [Fact]
    public void BuildCandidateCardText_PrioritizesProfileForNonThinAndSynopsisForThin()
    {
        var longSynopsis = string.Join(" ", Enumerable.Repeat("training", 120));
        var nonThin = DescriptiveSearcher.BuildCandidateCardText(
            "Hajime no Ippo",
            "Sports, Drama",
            ["Boxing", "Underdog"],
            new ProfileText("Bullied boy discovers boxing.", "Gritty.", ""),
            longSynopsis,
            isThinProfile: false);
        var thin = DescriptiveSearcher.BuildCandidateCardText(
            "Thin Title",
            "Romance",
            [],
            new ProfileText("Sparse profile.", "", ""),
            longSynopsis,
            isThinProfile: true);

        Assert.True(
            nonThin.IndexOf("Premise:", StringComparison.Ordinal) < nonThin.IndexOf("Synopsis:", StringComparison.Ordinal));
        Assert.True(
            nonThin.IndexOf("Synopsis:", StringComparison.Ordinal) < nonThin.IndexOf("Tone:", StringComparison.Ordinal));
        Assert.DoesNotContain("Characters:", nonThin);
        Assert.True(
            thin.IndexOf("Synopsis:", StringComparison.Ordinal) < thin.IndexOf("Premise:", StringComparison.Ordinal));
    }

    [Fact]
    public void SearchProfileIndex_AlignedScoresKeepUnprofiledRowsComparableAndPenalizeThinRows()
    {
        const int dim = 256;
        const int n = 150;
        var ids = Enumerable.Range(1, n).Select(i => (long)i).ToArray();
        var synVecs = new sbyte[n * dim];
        var synScales = new float[n];
        var rng = new Random(42);
        var query = new float[dim];
        query[0] = 1f;

        // Build 150 synopsis vectors with moderate cosines around 0.20, except row 0 (unprofiled) at 0.85
        for (var r = 0; r < n; r++)
        {
            var vec = new float[dim];
            for (var d = 0; d < dim; d++)
            {
                vec[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            vec[0] = r == 0 ? 12f : (r == 1 ? 2f : 1.5f);
            EmbeddingMath.NormalizeInPlace(vec);
            synScales[r] = EmbeddingMath.Quantize(vec, synVecs.AsSpan(r * dim, dim));
        }

        var emptyJagged = JaggedInts.From(Enumerable.Repeat(Array.Empty<int>(), n).ToArray());
        var columns = new VectorIndexColumns(
            new int[n],
            new float[n],
            new int[n],
            new byte[n],
            new byte[n],
            emptyJagged,
            emptyJagged,
            emptyJagged,
            Enumerable.Range(1, n).ToArray(),
            new PackedTags([], new int[n + 1]),
            new byte[n],
            Enumerable.Repeat(VectorIndex.Unknown, n).ToArray());
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte>(),
            new Dictionary<string, byte>(),
            new Dictionary<string, int>(),
            new NameMap([]),
            new Dictionary<string, int[]>(),
            new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, synVecs, synScales, dim, columns, vocab);

        // Profile vectors for rows 1..149 (row 0 is unprofiled, row 2 is thin) with inflated baseline cosine
        var stride = EmbeddingMath.PackedStride(dim);
        var pCount = n - 1;
        var pIds = new long[pCount];
        var pPacked = new byte[pCount * stride];
        var pScales = new float[pCount];
        var pThin = new bool[pCount];
        Span<sbyte> q = stackalloc sbyte[dim];

        for (var i = 0; i < pCount; i++)
        {
            var r = i + 1;
            pIds[i] = ids[r];
            pThin[i] = r == 2;
            var vec = new float[dim];
            for (var d = 0; d < dim; d++)
            {
                vec[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            // Inflated baseline cosine (~0.55) across profiled rows so raw max would beat unprofiled rows
            vec[0] = r == 1 || r == 2 ? 7f : 6.5f;
            EmbeddingMath.NormalizeInPlace(vec);
            var scale = EmbeddingMath.Quantize(vec, q);
            var mult = EmbeddingMath.PackQuantized(q, pPacked.AsSpan(i * stride, stride));
            pScales[i] = scale * mult;
        }

        var profileIndex = new SearchProfileIndex(pIds, pPacked, pScales, pThin, dim, EmbeddingModelProfile.Base.Version);
        var aligned = profileIndex.ComputeAlignedDenseScores(index, FilterPlan.None, [query], thinPenalty: 0.05f)[0];

        // Unprofiled row 0 (true strong synopsis hit) still beats average profiled rows after alignment
        Assert.True(aligned[0] > aligned[10], $"Expected unprofiled hit ({aligned[0]:F3}) > average profiled ({aligned[10]:F3})");
        // Identical non-thin row 1 beats thin row 2
        Assert.True(aligned[1] > aligned[2], $"Expected non-thin ({aligned[1]:F3}) > thin ({aligned[2]:F3})");
    }

    private string CreateSearchProfilesDb(int rows, int dims, string modelVersion, string? extraSql = null)
    {
        var path = Path.Combine(_dir, $"search-profiles-{Guid.NewGuid():N}.db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE profile_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL, thin INTEGER NOT NULL);
            CREATE VIRTUAL TABLE profile_fts USING fts5(id UNINDEXED, premise, tone, dynamics, appeal, tokenize='porter unicode61');
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();

        if (!string.IsNullOrEmpty(extraSql))
        {
            using var extra = conn.CreateCommand();
            extra.CommandText = extraSql;
            extra.ExecuteNonQuery();
        }

        var vec = new float[dims];
        vec[0] = 1f;
        var q = new sbyte[dims];
        var scale = EmbeddingMath.Quantize(vec, q);
        var blob = MemoryMarshal.AsBytes(q.AsSpan()).ToArray();

        using var tx = conn.BeginTransaction();
        using var insVec = conn.CreateCommand();
        insVec.CommandText = "INSERT INTO profile_vectors VALUES ($id, $scale, $vec, $thin)";
        var pId = insVec.Parameters.Add("$id", SqliteType.Integer);
        insVec.Parameters.AddWithValue("$scale", (double)scale);
        insVec.Parameters.AddWithValue("$vec", blob);
        var pThin = insVec.Parameters.Add("$thin", SqliteType.Integer);

        using var insFts = conn.CreateCommand();
        insFts.CommandText = "INSERT INTO profile_fts VALUES ($id, $p, $t, $d, $a)";
        var fId = insFts.Parameters.Add("$id", SqliteType.Integer);
        var fP = insFts.Parameters.Add("$p", SqliteType.Text);
        var fT = insFts.Parameters.Add("$t", SqliteType.Text);
        var fD = insFts.Parameters.Add("$d", SqliteType.Text);
        var fA = insFts.Parameters.Add("$a", SqliteType.Text);

        for (var i = 1; i <= rows; i++)
        {
            pId.Value = i;
            pThin.Value = i % 4 == 0 ? 1 : 0;
            insVec.ExecuteNonQuery();

            fId.Value = i;
            fP.Value = i == 1 ? "A bullied underdog rebuilds his life through boxing training." : $"Series premise {i}";
            fT.Value = i == 1 ? "earnest, uplifting" : "dramatic";
            fD.Value = i == 1 ? "timid boy trains with gymmates" : "ensemble cast";
            fA.Value = i == 1 ? "satisfying underdog growth" : "general appeal";
            insFts.ExecuteNonQuery();
        }

        using var insMeta = conn.CreateCommand();
        insMeta.CommandText = """
            INSERT INTO meta VALUES
              ('schemaVersion', '1'),
              ('generatedAt', '2026-12-07T00:00:00Z'),
              ('modelVersion', $mv),
              ('dimensions', $dims),
              ('itemCount', $rows);
            """;
        insMeta.Parameters.AddWithValue("$mv", modelVersion);
        insMeta.Parameters.AddWithValue("$dims", dims.ToString(CultureInfo.InvariantCulture));
        insMeta.Parameters.AddWithValue("$rows", rows.ToString(CultureInfo.InvariantCulture));
        insMeta.ExecuteNonQuery();

        tx.Commit();
        return path;
    }
}
