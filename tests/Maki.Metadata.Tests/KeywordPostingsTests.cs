using Maki.Metadata.SearchProfiles;
using Microsoft.Data.Sqlite;

namespace Maki.Metadata.Tests;

public sealed class KeywordPostingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-postings-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Search_RanksAndScoresExactlyLikeFts5()
    {
        string[] words = ["hunter", "hunting", "hunts", "guild", "sword", "café", "cafe", "jazz", "school", "the", "ghosts", "ghost", "2nd"];
        var random = new Random(7);
        string Text(int most) => string.Join(' ', Enumerable.Range(0, random.Next(most + 1)).Select(_ => words[random.Next(words.Length)]));

        using var source = new SqliteConnection($"Data Source={Path.Combine(_dir, "fts.db")};Pooling=False");
        source.Open();
        Execute(source, "CREATE VIRTUAL TABLE t USING fts5(id UNINDEXED, a, b, tokenize='porter unicode61')");
        for (var i = 1; i <= 600; i++)
        {
            // Long documents need a size of more than one byte, and gaps in the rowids are normal.
            Execute(source, $"INSERT INTO t (rowid, id, a, b) VALUES ({i * 3}, {10_000 - i}, '{Text(i % 50 == 0 ? 400 : 12)}', '{Text(4)}')");
        }

        var path = Path.Combine(_dir, "t.keywords");
        KeywordPostings.Build(
            source, "t", "SELECT id, c0 FROM t_content ORDER BY id", new Dictionary<string, double> { ["a"] = 2.0, ["b"] = 1.5 }, path, "stamp");
        Assert.Equal("stamp", KeywordPostings.ReadStamp(path));

        foreach (var (terms, limit) in new (string[], int)[]
                 {
                     (["jazz"], 10), (["Hunted", "hunter", "GUILD"], 40), (["cafe", "sword", "2nd", "missing"], 600), (["the", "ghosts", "schools"], 5), (["missing"], 5),
                 })
        {
            var expected = new List<(long, double)>();
            using var cmd = source.CreateCommand();
            cmd.CommandText = "SELECT id, bm25(t, 0.0, 2.0, 1.5) FROM t WHERE t MATCH $q ORDER BY bm25(t, 0.0, 2.0, 1.5) LIMIT $l";
            cmd.Parameters.AddWithValue("$q", string.Join(" OR ", terms.Select(t => $"\"{t}\"")));
            cmd.Parameters.AddWithValue("$l", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                expected.Add((reader.GetInt64(0), -reader.GetDouble(1)));
            }

            var found = KeywordPostings.Search(path, terms, limit);
            Assert.Equal(expected.Select(e => e.Item1), found.Select(f => f.Id));
            Assert.All(expected.Zip(found), pair => Assert.Equal(pair.First.Item2, pair.Second.Score, 1e-12));
        }
    }

    /// <summary>Only Windows refuses the move, and then the whole build used to be thrown away.</summary>
    [Fact]
    public async Task Build_ReplacesAFileThatIsBeingRead()
    {
        using var source = new SqliteConnection($"Data Source={Path.Combine(_dir, "fts.db")};Pooling=False");
        source.Open();
        Execute(source, "CREATE VIRTUAL TABLE t USING fts5(id UNINDEXED, a, tokenize='porter unicode61')");
        Execute(source, "INSERT INTO t (rowid, id, a) VALUES (1, 7, 'jazz')");
        var path = Path.Combine(_dir, "t.keywords");
        void Build(string stamp) =>
            KeywordPostings.Build(source, "t", "SELECT id, c0 FROM t_content ORDER BY id", new Dictionary<string, double> { ["a"] = 1.0 }, path, stamp);
        Build("old");
        Execute(source, "DROP TABLE temp.terms; DROP TABLE temp.instances;");

        Task build;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            build = Task.Run(() => Build("new"));
            await Task.WhenAny(build, Task.Delay(700));
        }

        await build;
        Assert.Equal("new", KeywordPostings.ReadStamp(path));
        Assert.Equal(7L, Assert.Single(KeywordPostings.Search(path, ["jazz"], 5)).Id);
    }

    [Fact]
    public void Discard_DeletesADamagedFileAndKeepsABusyOne()
    {
        var path = Path.Combine(_dir, "bad.keywords");
        File.WriteAllText(path, new string('x', 4096));
        Assert.Null(KeywordPostings.ReadStamp(path));

        KeywordPostings.Discard(path, new SqliteException("busy", 5));
        Assert.True(File.Exists(path));

        var failure = Assert.ThrowsAny<Exception>(() => KeywordPostings.Search(path, ["jazz"], 5));
        Assert.True(KeywordPostings.IsReadFailure(failure));
        KeywordPostings.Discard(path, failure);
        Assert.False(File.Exists(path));
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
