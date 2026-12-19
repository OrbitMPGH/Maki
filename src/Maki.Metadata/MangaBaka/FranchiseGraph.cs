using Maki.Metadata.Catalogue;

namespace Maki.Metadata.MangaBaka;

public static class FranchiseGraph
{
    private static readonly HashSet<string> SameWork = new(StringComparer.OrdinalIgnoreCase)
    {
        "sequel", "prequel", "side_story", "main", "parent", "contains", "compilation", "spin_off",
    };

    private static readonly string[] FlatColumns =
    [
        "relationships_sequel", "relationships_prequel", "relationships_spin_off",
        "relationships_side_story", "relationships_main_story",
    ];

    public static Dictionary<long, int> Build(SqliteConnection conn, string seriesTable = "series")
    {
        var builder = new Builder();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = EdgeQuery(seriesTable, ranged: false);
        cmd.CommandTimeout = 600;
        builder.Add(cmd);
        return builder.Components();
    }

    public static string EdgeQuery(string seriesTable, bool ranged)
    {
        var anyRelation = string.Join(" OR ", FlatColumns.Select(c => $"{c} IS NOT NULL"));
        return $"SELECT id, relationships_v2, {string.Join(", ", FlatColumns)} FROM {seriesTable} " +
               $"WHERE (relationships_v2 IS NOT NULL OR {anyRelation})" +
               (ranged ? " AND rowid BETWEEN $lo AND $hi" : string.Empty);
    }

    public static bool HasEdgeColumns(IReadOnlySet<string> columns) =>
        columns.Contains("relationships_v2") && FlatColumns.All(columns.Contains);

    public const string TableName = "maki_franchise";

    public static Dictionary<long, int>? Read(SqliteConnection conn, string schema = "main")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type = 'table' AND name = '{TableName}'";
        if (cmd.ExecuteScalar() is null) return null;
        cmd.CommandText = $"SELECT id, component FROM {schema}.{TableName}";
        var componentOf = new Dictionary<long, int>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            componentOf[reader.GetInt64(0)] = reader.GetInt32(1);
        }

        return componentOf;
    }

    public static void Write(SqliteConnection conn, SqliteTransaction tx, IReadOnlyDictionary<long, int> componentOf)
    {
        using var cmd = PrepareWriteCommand(conn, tx, out var id, out var component);
        foreach (var (member, of) in componentOf)
        {
            id.Value = member;
            component.Value = of;
            cmd.ExecuteNonQuery();
        }
    }

    public static void Write(SqliteConnection conn, SqliteTransaction tx, Builder builder)
    {
        using var cmd = PrepareWriteCommand(conn, tx, out var id, out var component);
        builder.WriteTo(cmd, id, component);
    }

    private static SqliteCommand PrepareWriteCommand(
        SqliteConnection conn, SqliteTransaction tx, out SqliteParameter id, out SqliteParameter component)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"DROP TABLE IF EXISTS {TableName}";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"CREATE TABLE {TableName} (id INTEGER PRIMARY KEY, component INTEGER NOT NULL)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = $"INSERT INTO {TableName} (id, component) VALUES ($id, $component)";
        id = cmd.Parameters.Add("$id", SqliteType.Integer);
        component = cmd.Parameters.Add("$component", SqliteType.Integer);
        return cmd;
    }

    public sealed class Builder
    {
        private readonly UnionFind _union = new();

        public void Add(SqliteCommand edges)
        {
            using var reader = edges.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (!reader.IsDBNull(1))
                {
                    AddTyped(reader.GetString(1), id, _union);
                }

                for (var ordinal = 2; ordinal < 2 + FlatColumns.Length; ordinal++)
                {
                    if (!reader.IsDBNull(ordinal))
                    {
                        AddBare(reader.GetString(ordinal), id, _union);
                    }
                }
            }
        }

        public Dictionary<long, int> Components()
        {
            var count = _union.Count;
            var componentOf = new Dictionary<long, int>(count);
            if (count == 0) return componentOf;
            using var rootMapBuf = NativeBuffer.Alloc((long)count * sizeof(int));
            var componentByRoot = rootMapBuf.AsSpan<int>(count);
            componentByRoot.Fill(-1);
            var nextComponent = 0;

            for (var i = 0; i < count; i++)
            {
                var root = _union.FindIndex(i);
                var component = componentByRoot[root];
                if (component < 0) componentByRoot[root] = component = nextComponent++;

                componentOf[_union.KeyAt(i)] = component;
            }

            return componentOf;
        }

        internal void WriteTo(SqliteCommand cmd, SqliteParameter id, SqliteParameter component)
        {
            var count = _union.Count;
            if (count == 0) return;
            using var rootMapBuf = NativeBuffer.Alloc((long)count * sizeof(int));
            var componentByRoot = rootMapBuf.AsSpan<int>(count);
            componentByRoot.Fill(-1);
            var nextComponent = 0;

            for (var i = 0; i < count; i++)
            {
                var root = _union.FindIndex(i);
                var comp = componentByRoot[root];
                if (comp < 0) componentByRoot[root] = comp = nextComponent++;

                id.Value = _union.KeyAt(i);
                component.Value = comp;
                cmd.ExecuteNonQuery();
            }
        }
    }

    public static IReadOnlyList<string> SameWorkColumns => FlatColumns;

    public static IEnumerable<long> SameWorkTargets(string? typed, IEnumerable<string?> flat) =>
        Targets(typed, flat, SameWork.Contains);

    public static IReadOnlyList<long> AlternativeTargets(string? typed) =>
        typed is null || (typed.IndexOf("alternative", StringComparison.OrdinalIgnoreCase) < 0 && typed.IndexOf('\\') < 0)
            ? []
            : TypedTargets(typed, kind => string.Equals(kind, "alternative", StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<long> RelatedTargets(string? typed, IEnumerable<string?> flat) =>
        Targets(typed, flat, _ => true);

    private static IEnumerable<long> Targets(string? typed, IEnumerable<string?> flat, Func<string, bool> relation)
    {
        if (typed is not null)
        {
            foreach (var id in TypedTargets(typed, relation)) yield return id;
        }

        foreach (var json in flat)
        {
            if (json is null) continue;
            foreach (var id in BareTargets(json)) yield return id;
        }
    }

    private static void AddTyped(string json, long from, UnionFind union)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var edge in doc.RootElement.EnumerateArray())
            {
                if (edge.ValueKind == JsonValueKind.Object
                    && edge.TryGetProperty("relation_type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.GetString() is { } kind
                    && SameWork.Contains(kind)
                    && edge.TryGetProperty("to_series_id", out var to)
                    && to.ValueKind == JsonValueKind.Number
                    && to.TryGetInt64(out var target))
                {
                    union.Union(from, target);
                }
            }
        }
        catch (JsonException)
        {
            // One malformed blob is a dump defect, not a reason to lose the graph.
        }
    }

    private static void AddBare(string json, long from, UnionFind union)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var target in doc.RootElement.EnumerateArray())
            {
                if (target.TryGetInt64(out var id)) union.Union(from, id);
            }
        }
        catch (JsonException)
        {
            // Same reason.
        }
    }

    private static List<long> TypedTargets(string json, Func<string, bool> relation)
    {
        var targets = new List<long>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return targets;
            foreach (var edge in doc.RootElement.EnumerateArray())
            {
                if (edge.ValueKind == JsonValueKind.Object
                    && edge.TryGetProperty("relation_type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.GetString() is { } kind
                    && relation(kind)
                    && edge.TryGetProperty("to_series_id", out var to)
                    && to.ValueKind == JsonValueKind.Number
                    && to.TryGetInt64(out var target))
                {
                    targets.Add(target);
                }
            }
        }
        catch (JsonException)
        {
            // One malformed blob is a dump defect, not a reason to lose the graph.
        }

        return targets;
    }

    private static List<long> BareTargets(string json)
    {
        var targets = new List<long>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return targets;
            foreach (var target in doc.RootElement.EnumerateArray())
            {
                if (target.TryGetInt64(out var id)) targets.Add(id);
            }
        }
        catch (JsonException)
        {
            // Same reason.
        }

        return targets;
    }

    private sealed class UnionFind
    {
        private readonly ShardedLongMap<int> _indexByKey = new(initialShardCapacity: 64);
        private readonly PagedList<long> _keys = new();
        private readonly PagedList<int> _parent = new();
        public int Count => _keys.Count;
        public long KeyAt(int index) => _keys[index];

        private int GetOrAdd(long key)
        {
            ref var slot = ref _indexByKey.GetValueRefOrAddDefault(key, out var exists);
            if (!exists)
            {
                slot = _keys.Count;
                _keys.Add(key);
                _parent.Add(slot);
            }

            return slot;
        }

        public int FindIndex(int x)
        {
            var root = x;
            while (true)
            {
                var next = _parent[root];
                if (next == root) break;
                root = next;
            }

            while (true)
            {
                var next = _parent[x];
                if (next == root) break;
                _parent[x] = root;
                x = next;
            }

            return root;
        }

        public void Union(long a, long b)
        {
            var ia = GetOrAdd(a);
            var ib = GetOrAdd(b);
            var ra = FindIndex(ia);
            var rb = FindIndex(ib);
            if (ra == rb) return;

            // Smaller id wins, so a component's representative does not depend on insertion order
            // and two builds over the same dump produce the same components.
            if (_keys[ra] < _keys[rb]) _parent[rb] = ra;
            else _parent[ra] = rb;
        }
    }
}
