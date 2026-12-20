namespace Maki.Metadata.Tests;
public class FranchiseGraphTests : IDisposable {
    private readonly DumpDbBuilder _dump = new();
    public void Dispose() { _dump.Dispose(); GC.SuppressFinalize(this); }
    [Fact] public void JoinsSequelsIntoOneComponent() { _dump.AddSeries(1, "Volume One", relationshipsV2: Relation("sequel", 2)); _dump.AddSeries(2, "Volume Two"); _dump.AddSeries(3, "Something Else"); var components = Build(); Equal(components[1], components[2]); False(components.ContainsKey(3)); }
    [Fact] public void JoinsTransitively_ThroughASeriesTheIndexNeverCarries() { _dump.AddSeries(1, "First", relationshipsV2: Relation("sequel", 2)); _dump.AddSeries(2, "Middle", relationshipsV2: Relation("sequel", 3)); _dump.AddSeries(3, "Last"); var components = Build(); Equal(components[1], components[3]); }
    [Fact] public void ReadsTheLegacyFlatColumnsToo() { _dump.AddSeries(1, "First", sequels: "[2]"); _dump.AddSeries(2, "Second"); var components = Build(); Equal(components[1], components[2]); }
    [Theory] [InlineData("adaptation")]
    [InlineData("source")]
    [InlineData("parody")]
    [InlineData("alternative")]
    public void IgnoresRelationsThatAreADifferentReadingExperience(string relation) { _dump.AddSeries(1, "The Novel", relationshipsV2: Relation(relation, 2)); _dump.AddSeries(2, "The Manga"); Empty(Build()); }
    [Fact] public void ComponentIdsAreStableAcrossBuilds() { _dump.AddSeries(1, "A", relationshipsV2: Relation("sequel", 2)); _dump.AddSeries(2, "B"); _dump.AddSeries(3, "C", relationshipsV2: Relation("prequel", 4)); _dump.AddSeries(4, "D"); Equal(Build(), Build()); }
    [Fact] public void SurvivesAMalformedBlob() {
        _dump.AddSeries(1, "Broken", relationshipsV2: "{not json");
        _dump.AddSeries(2, "Fine", relationshipsV2: Relation("sequel", 3));
        _dump.AddSeries(3, "Also Fine");
        var components = Build();
        Equal(components[2], components[3]);
        False(components.ContainsKey(1));
    }
    [Fact] public void StreamedWriteMatchesComponentsDictionaryExactly() {
        _dump.AddSeries(500_001, "Chain A1", relationshipsV2: Relation("sequel", 500_002));
        _dump.AddSeries(500_002, "Chain A2", sequels: "[500003]");
        _dump.AddSeries(500_003, "Chain A3");
        _dump.AddSeries(100_010, "Chain B1", relationshipsV2: Relation("spin_off", 100_005));
        _dump.AddSeries(100_005, "Chain B2", sequels: "[500002]");
        _dump.AddSeries(900_001, "Solo C1", relationshipsV2: Relation("prequel", 900_002));
        _dump.AddSeries(900_002, "Solo C2");
        _dump.AddSeries(777, "Unrelated");
        using var conn = new SqliteConnection($"Data Source={_dump.Path};Pooling=False");
        conn.Open();
        var builder = new FranchiseGraph.Builder();
        using (var cmd = conn.CreateCommand()) { cmd.CommandText = FranchiseGraph.EdgeQuery("series", ranged: false); builder.Add(cmd); }
        var expected = builder.Components();
        using (var tx = conn.BeginTransaction()) { FranchiseGraph.Write(conn, tx, builder); tx.Commit(); }
        var stored = FranchiseGraph.Read(conn);
        NotNull(stored);
        Equal(expected.OrderBy(kv => kv.Key), stored.OrderBy(kv => kv.Key));
        Equal(expected[500_001], expected[100_005]);
        NotEqual(expected[500_001], expected[900_001]);
        False(expected.ContainsKey(777));
    }
    [Fact] public void ShardedUnionFindHandlesThousandsOfSparseIdsDeterministically() {
        using (_dump.BeginBatch()) {
            for (var c = 0; c < 1500; c++) {
                var baseId = 1_000_000L + (c * 17L);
                _dump.AddSeries(baseId, $"S{c}-0", relationshipsV2: Relation("sequel", baseId + 1));
                _dump.AddSeries(baseId + 1, $"S{c}-1", relationshipsV2: Relation("sequel", baseId + 2));
                _dump.AddSeries(baseId + 2, $"S{c}-2", sequels: $"[{baseId + 3}]");
                _dump.AddSeries(baseId + 3, $"S{c}-3");
            }
        }
        var first = Build();
        var second = Build();
        Equal(6000, first.Count);
        Equal(first, second);
        Equal(1500, first.Values.Distinct().Count());
        for (var c = 0; c < 1500; c++) { var baseId = 1_000_000L + (c * 17L); Equal(first[baseId], first[baseId + 3]); }
    }
    private Dictionary<long, int> Build() {
        using var conn = new SqliteConnection($"Data Source={_dump.Path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return FranchiseGraph.Build(conn);
    }
    private static string Relation(string type, long to) => $$"""[{"relation_type": "{{type}}", "to_series_id": {{to}}}]""";
}
