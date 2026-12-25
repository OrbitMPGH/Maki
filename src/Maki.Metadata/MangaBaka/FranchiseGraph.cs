using System.Text.Json;
using Maki.Metadata.Catalogue;
using Microsoft.Data.Sqlite;

namespace Maki.Metadata.MangaBaka;

/// <summary>
/// Which series are the same work. Connected components over the dump's relation edges, so a
/// recommender can stop offering somebody volume two of what they are already reading.
///
/// <para>
/// Measured before it existed: on held-out reading lists, <b>one pick in five</b> sat in a seed's
/// own franchise. Deduplication was an exact normalized-title match, which catches "Berserk" against
/// "BERSERK" and nothing else, and <c>relationships_v2</c> (149,319 typed edges over 22 relation
/// types) had no readers at all. <c>MangaBakaLocalStore.GetRelatedAsync</c> reads five of the eight
/// legacy flat columns, which is a different job: it BUILDS the "Related" list rather than keeping
/// things out of the "Similar" one, and it only looks one hop.
/// </para>
///
/// <para>
/// One definition, deliberately, shared by the ranker and by the eval's franchise metric. Two copies
/// would let the number that measures the problem disagree with the code that fixes it.
/// </para>
/// </summary>
public static class FranchiseGraph
{
    /// <summary>
    /// The relation types that mean "part of the same work".
    ///
    /// <para>
    /// <c>adaptation</c>, <c>source</c> and <c>parody</c> are deliberately OUT. A manga adapted from
    /// the same novel is a legitimately different reading experience, and suppressing it would make
    /// the recommender worse rather than tidier. So is <c>alternative</c>: an alternate version is
    /// often a different serialization somebody may well want.
    /// </para>
    /// </summary>
    private static readonly HashSet<string> SameWork = new(StringComparer.OrdinalIgnoreCase)
    {
        "sequel", "prequel", "side_story", "main", "parent", "contains", "compilation", "spin_off",
    };

    /// <summary>The legacy flat columns, which cover rows <c>relationships_v2</c> does not.</summary>
    private static readonly string[] FlatColumns =
    [
        "relationships_sequel", "relationships_prequel", "relationships_spin_off",
        "relationships_side_story", "relationships_main_story",
    ];

    /// <summary>
    /// Series id to component id, for every series that has at least one same-work edge. A series
    /// missing from the result is in no franchise, which is the common case and must never be
    /// confused with being in component 0.
    ///
    /// <para>
    /// Unions run over every id the dump mentions, indexed or not: a franchise linked through a
    /// volume that was never embedded still has to resolve to one component, or the collapse leaks
    /// exactly the rows it exists to catch.
    /// </para>
    /// </summary>
    public static Dictionary<long, int> Build(SqliteConnection conn, string seriesTable = "series")
    {
        var builder = new Builder();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = EdgeQuery(seriesTable, ranged: false);
        cmd.CommandTimeout = 600;
        builder.Add(cmd);
        return builder.Components();
    }

    /// <summary>
    /// The rows carrying an edge, optionally limited to <c>rowid BETWEEN $lo AND $hi</c> for a caller
    /// walking the table in ranges. Ranges in ascending order feed the same edges in the same order
    /// as one full read, so they produce the same components and the same component ids.
    /// </summary>
    public static string EdgeQuery(string seriesTable, bool ranged)
    {
        var anyRelation = string.Join(" OR ", FlatColumns.Select(c => $"{c} IS NOT NULL"));
        return $"SELECT id, relationships_v2, {string.Join(", ", FlatColumns)} FROM {seriesTable} " +
               $"WHERE (relationships_v2 IS NOT NULL OR {anyRelation})" +
               (ranged ? " AND rowid BETWEEN $lo AND $hi" : string.Empty);
    }

    /// <summary>Whether a table has every column <see cref="EdgeQuery"/> reads.</summary>
    public static bool HasEdgeColumns(IReadOnlySet<string> columns) =>
        columns.Contains("relationships_v2") && FlatColumns.All(columns.Contains);

    /// <summary>
    /// The persisted result of <see cref="Build"/>, written once when a dump is installed, so a load
    /// reads ~150k pairs instead of parsing every relation blob in the 3.5 GB file. Null when the
    /// dump has no such table yet.
    /// </summary>
    public const string TableName = "maki_franchise";

    /// <summary>
    /// Every <c>alternative</c> relation as a pair of ids, stored both ways round whichever row names it.
    /// Written with <see cref="TableName"/>, so <see cref="MangaBakaLocalStore.GetOwnedEditionIdsAsync"/>
    /// reads the few related rows instead of all of them. An installed dump that lacks only this one is
    /// not rewritten for it; the next dump brings it.
    /// </summary>
    public const string AlternativeTableName = "maki_alternative";

    /// <summary>
    /// The pairs of <see cref="AlternativeTableName"/> between <paramref name="from"/> and
    /// <paramref name="to"/>, as the ids on both sides, or null when the dump has no such table.
    /// </summary>
    internal static (HashSet<long> From, HashSet<long> To)? AlternativesBetween(
        SqliteConnection conn, IEnumerable<long> from, IReadOnlySet<long> to)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '{AlternativeTableName}'";
        if (cmd.ExecuteScalar() is null)
        {
            return null;
        }

        var linked = (From: new HashSet<long>(), To: new HashSet<long>());
        cmd.CommandText = $"SELECT id, other FROM {AlternativeTableName} WHERE id IN ({string.Join(",", from)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (to.Contains(reader.GetInt64(1)))
            {
                linked.From.Add(reader.GetInt64(0));
                linked.To.Add(reader.GetInt64(1));
            }
        }

        return linked;
    }

    public static Dictionary<long, int>? Read(SqliteConnection conn, string schema = "main")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type = 'table' AND name = '{TableName}'";
        if (cmd.ExecuteScalar() is null)
        {
            return null;
        }

        cmd.CommandText = $"SELECT id, component FROM {schema}.{TableName}";
        var componentOf = new Dictionary<long, int>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            componentOf[reader.GetInt64(0)] = reader.GetInt32(1);
        }

        return componentOf;
    }

    /// <summary>Replaces <see cref="TableName"/> with <paramref name="componentOf"/>.</summary>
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

    /// <summary>
    /// Streams <paramref name="builder"/>'s components straight into <see cref="TableName"/> without
    /// materializing the full <see cref="Dictionary{TKey, TValue}"/> of series ids or roots on LOH, and
    /// its alternatives into <see cref="AlternativeTableName"/>.
    /// </summary>
    public static void Write(SqliteConnection conn, SqliteTransaction tx, Builder builder)
    {
        using var cmd = PrepareWriteCommand(conn, tx, out var id, out var component);
        builder.WriteTo(cmd, id, component);

        using var pairs = conn.CreateCommand();
        pairs.Transaction = tx;
        pairs.CommandText = $"DROP TABLE IF EXISTS {AlternativeTableName}";
        pairs.ExecuteNonQuery();
        pairs.CommandText = $"CREATE TABLE {AlternativeTableName} (id INTEGER NOT NULL, other INTEGER NOT NULL, PRIMARY KEY (id, other)) WITHOUT ROWID";
        pairs.ExecuteNonQuery();
        pairs.CommandText = $"INSERT OR IGNORE INTO {AlternativeTableName} (id, other) VALUES ($id, $other), ($other, $id)";
        var one = pairs.Parameters.Add("$id", SqliteType.Integer);
        var other = pairs.Parameters.Add("$other", SqliteType.Integer);
        foreach (var (from, to) in builder.Alternatives)
        {
            one.Value = from;
            other.Value = to;
            pairs.ExecuteNonQuery();
        }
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

    /// <summary>Accumulates edges from one or more reads of <see cref="EdgeQuery"/>.</summary>
    public sealed class Builder
    {
        private readonly UnionFind _union = new();
        private readonly PagedList<(long From, long To)> _alternatives = new();

        internal PagedList<(long From, long To)> Alternatives => _alternatives;

        public void Add(SqliteCommand edges)
        {
            using var reader = edges.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (!reader.IsDBNull(1))
                {
                    var typed = reader.GetString(1);
                    AddTyped(typed, id, _union);
                    foreach (var target in AlternativeTargets(typed))
                    {
                        _alternatives.Add((id, target));
                    }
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

        /// <summary>
        /// Component ids are assigned densely from the roots, so they are small ints an index
        /// column can hold rather than sparse series ids.
        /// </summary>
        public Dictionary<long, int> Components()
        {
            var count = _union.Count;
            var componentOf = new Dictionary<long, int>(count);
            if (count == 0)
            {
                return componentOf;
            }

            using var rootMapBuf = NativeBuffer.Alloc((long)count * sizeof(int));
            var componentByRoot = rootMapBuf.AsSpan<int>(count);
            componentByRoot.Fill(-1);
            var nextComponent = 0;

            for (var i = 0; i < count; i++)
            {
                var root = _union.FindIndex(i);
                var component = componentByRoot[root];
                if (component < 0)
                {
                    componentByRoot[root] = component = nextComponent++;
                }

                componentOf[_union.KeyAt(i)] = component;
            }

            return componentOf;
        }

        internal void WriteTo(SqliteCommand cmd, SqliteParameter id, SqliteParameter component)
        {
            var count = _union.Count;
            if (count == 0)
            {
                return;
            }

            using var rootMapBuf = NativeBuffer.Alloc((long)count * sizeof(int));
            var componentByRoot = rootMapBuf.AsSpan<int>(count);
            componentByRoot.Fill(-1);
            var nextComponent = 0;

            for (var i = 0; i < count; i++)
            {
                var root = _union.FindIndex(i);
                var comp = componentByRoot[root];
                if (comp < 0)
                {
                    componentByRoot[root] = comp = nextComponent++;
                }

                id.Value = _union.KeyAt(i);
                component.Value = comp;
                cmd.ExecuteNonQuery();
            }
        }
    }

    /// <summary>The flat relation columns that mean the same work, for a caller reading one row.</summary>
    public static IReadOnlyList<string> SameWorkColumns => FlatColumns;

    /// <summary>
    /// The same-work ids one row points at, off its typed blob plus its flat columns, so a caller
    /// walking the dump a few rows at a time uses the same relation-type set the components do.
    /// </summary>
    public static IEnumerable<long> SameWorkTargets(string? typed, IEnumerable<string?> flat) =>
        Targets(typed, flat, SameWork.Contains);

    /// <summary>The ids one row's typed blob names as an <c>alternative</c> version of it.</summary>
    public static IReadOnlyList<long> AlternativeTargets(string? typed) =>
        typed is null || (typed.IndexOf("alternative", StringComparison.OrdinalIgnoreCase) < 0 && typed.IndexOf('\\') < 0)
            ? []
            : TypedTargets(typed, kind => string.Equals(kind, "alternative", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every id one row points at, whatever the relation type. A parody, an adaptation or an
    /// alternative edition is not the same work, but a release title can still name it, which is
    /// what the torrent title matcher asks this for.
    /// </summary>
    public static IEnumerable<long> RelatedTargets(string? typed, IEnumerable<string?> flat) =>
        Targets(typed, flat, _ => true);

    private static IEnumerable<long> Targets(string? typed, IEnumerable<string?> flat, Func<string, bool> relation)
    {
        if (typed is not null)
        {
            foreach (var id in TypedTargets(typed, relation))
            {
                yield return id;
            }
        }

        foreach (var json in flat)
        {
            if (json is null)
            {
                continue;
            }

            foreach (var id in BareTargets(json))
            {
                yield return id;
            }
        }
    }

    private static void AddTyped(string json, long from, UnionFind union)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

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
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var target in doc.RootElement.EnumerateArray())
            {
                if (target.TryGetInt64(out var id))
                {
                    union.Union(from, id);
                }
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
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return targets;
            }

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
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return targets;
            }

            foreach (var target in doc.RootElement.EnumerateArray())
            {
                if (target.TryGetInt64(out var id))
                {
                    targets.Add(id);
                }
            }
        }
        catch (JsonException)
        {
            // Same reason.
        }

        return targets;
    }

    /// <summary>
    /// Sharded union-find over sparse MangaBaka ids backed by SOH chunks (<see cref="ShardedLongMap{TValue}"/>
    /// + <see cref="PagedList{T}"/>), avoiding LOH dictionaries during dump builds.
    /// </summary>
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
                if (next == root)
                {
                    break;
                }

                root = next;
            }

            while (true)
            {
                var next = _parent[x];
                if (next == root)
                {
                    break;
                }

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
            if (ra == rb)
            {
                return;
            }

            // Smaller id wins, so a component's representative does not depend on insertion order
            // and two builds over the same dump produce the same components.
            if (_keys[ra] < _keys[rb])
            {
                _parent[rb] = ra;
            }
            else
            {
                _parent[ra] = rb;
            }
        }
    }
}
