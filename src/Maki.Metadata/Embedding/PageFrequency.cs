namespace Maki.Metadata.Embedding;

public sealed class PageFrequency {
    readonly Dictionary<long, double> _share;
    PageFrequency(Dictionary<long, double> share, DateTime? generatedAt = null) {
        _share = share;
        GeneratedAt = generatedAt;
        MaxShare = share.Count == 0 ? 0 : share.Values.Max();
    }

    public int Count => _share.Count;
    public DateTime? GeneratedAt { get; }
    public double ShareOf(long id) => _share.GetValueOrDefault(id);
    public double MaxShare { get; }
    public static PageFrequency Load(string path) => IsSqlite(path) ? LoadDatabase(path) : LoadText(path);
    public static PageFrequency From(IReadOnlyDictionary<long, double> share) =>
        new(share.ToDictionary(kv => kv.Key, kv => Clamp(kv.Value, 0, 1)));
    static PageFrequency LoadText(string path) {
        Dictionary<long, double> share = [];
        foreach (var line in File.ReadLines(path)) {
            var cells = line.Split('\t');
            if (cells.Length >= 2
                && long.TryParse(cells[0], Integer, Inv, out var id)
                && double.TryParse(cells[1], Float, Inv, out var value))
                share[id] = Clamp(value, 0, 1);
        }
        return new PageFrequency(share);
    }

    static PageFrequency LoadDatabase(string path) {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        Dictionary<long, double> share = [];
        using (var cmd = conn.CreateCommand()) {
            cmd.CommandText = "SELECT series_id, share FROM share";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (!reader.IsDBNull(1) && reader.GetDouble(1) is var value && double.IsFinite(value))
                    share[reader.GetInt64(0)] = Clamp(value, 0, 1);
        }
        DateTime? generatedAt = null;
        using (var cmd = conn.CreateCommand()) {
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'generatedAt'";
            try {
                if (DateTime.TryParse(cmd.ExecuteScalar()?.ToString(), Inv, AdjustToUniversal | AssumeUniversal, out var at))
                    generatedAt = at;
            } catch (SqliteException) { }
        }
        return new PageFrequency(share, generatedAt);
    }

    static bool IsSqlite(string path) {
        Span<byte> header = stackalloc byte[16];
        using var file = File.OpenRead(path);
        return file.Read(header) == 16 && header.SequenceEqual("SQLite format 3\0"u8);
    }
}
