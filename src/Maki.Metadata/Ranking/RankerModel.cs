using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;

namespace Maki.Metadata.Ranking;

/// <summary>
/// Canonical feature vector (schema v1, 28 float32 inputs) for the second-stage personal-shelf
/// ranker. Strictly excludes series ids, popularity ranks, percentiles, retrieval routes, and
/// external penalties (avoid, demote, page-share) so those controls stay orthogonal.
/// </summary>
public static class RankerFeatureSchema
{
    public const string Version = "v1";
    public const int FeatureCount = 28;

    public const int Semantic = 0;
    public const int Genre = 1;
    public const int Tag = 2;
    public const int Author = 3;
    public const int Graph = 4;
    public const int CoRead = 5;
    public const int Taste = 6;
    public const int EasePos = 7;
    public const int EaseNeg = 8;
    public const int Distinct = 9;
    public const int LogShelf = 10;
    public const int SeedTasteCov = 11;
    public const int SeedEaseCov = 12;
    public const int SameTypeShare = 13;
    public const int YearAbsDiff = 14;
    public const int SemXNoTaste = 15;
    public const int SemXNoEase = 16;
    public const int TagXNoTaste = 17;
    public const int TagXNoEase = 18;
    public const int TasteXSeedTaste = 19;
    public const int EasePosXSeedEase = 20;
    public const int SemXNoSeedEase = 21;
    public const int EasePosXLogShelf = 22;
    public const int TasteXLogShelf = 23;
    public const int SemXLogShelf = 24;
    public const int EasePosXSameType = 25;
    public const int SemXSameType = 26;
    public const int TasteXSameType = 27;

    public static readonly string[] Names =
    [
        "semantic", "genre", "tag", "author", "graph", "coread", "taste", "ease_pos", "ease_neg", "distinct",
        "log_shelf", "seed_taste_cov", "seed_ease_cov", "same_type_share", "year_abs_diff",
        "sem_x_notaste", "sem_x_noease", "tag_x_notaste", "tag_x_noease",
        "taste_x_seedtaste", "easepos_x_seedease", "sem_x_noseedease",
        "easepos_x_logshelf", "taste_x_logshelf", "sem_x_logshelf",
        "easepos_x_sametype", "sem_x_sametype", "taste_x_sametype",
    ];
}

/// <summary>
/// Per-request shelf-context summary computed once before scoring the candidate pool.
/// </summary>
public readonly struct RankerRequestContext
{
    public float LogShelf { get; }
    public float SeedTasteCov { get; }
    public float SeedEaseCov { get; }
    public int SeedMedianYear { get; }
    public byte MangaType { get; }
    public byte ManhwaType { get; }
    public byte ManhuaType { get; }
    public bool HasMangaType { get; }
    public bool HasManhwaType { get; }
    public bool HasManhuaType { get; }
    public float SeedMangaShare { get; }
    public float SeedManhwaShare { get; }
    public float SeedManhuaShare { get; }

    private RankerRequestContext(
        float logShelf, float seedTasteCov, float seedEaseCov, int seedMedianYear,
        byte mangaType, bool hasMangaType, float seedMangaShare,
        byte manhwaType, bool hasManhwaType, float seedManhwaShare,
        byte manhuaType, bool hasManhuaType, float seedManhuaShare)
    {
        LogShelf = logShelf;
        SeedTasteCov = seedTasteCov;
        SeedEaseCov = seedEaseCov;
        SeedMedianYear = seedMedianYear;
        MangaType = mangaType;
        HasMangaType = hasMangaType;
        SeedMangaShare = seedMangaShare;
        ManhwaType = manhwaType;
        HasManhwaType = hasManhwaType;
        SeedManhwaShare = seedManhwaShare;
        ManhuaType = manhuaType;
        HasManhuaType = hasManhuaType;
        SeedManhuaShare = seedManhuaShare;
    }

    public static RankerRequestContext Build(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTable? easeTable)
    {
        var hasManga = index.TryGetTypeId("manga", out var mangaType);
        var hasManhwa = index.TryGetTypeId("manhwa", out var manhwaType);
        var hasManhua = index.TryGetTypeId("manhua", out var manhuaType);

        double totalW = 0, tasteW = 0, easeW = 0, mangaW = 0, manhwaW = 0, manhuaW = 0;
        var years = new List<int>(seedIds.Count);
        foreach (var sid in seedIds)
        {
            var w = seedWeights?.GetValueOrDefault(sid, 1.0) ?? 1.0;
            if (w <= 0)
            {
                continue;
            }

            totalW += w;
            if (easeTable is not null && easeTable.TryGetSeed(sid, out _))
            {
                easeW += w;
            }

            if (index.TryGetRow(sid, out var row))
            {
                if (index.HasTasteAt(row))
                {
                    tasteW += w;
                }

                var ty = index.TypeAt(row);
                if (hasManga && ty == mangaType) mangaW += w;
                if (hasManhwa && ty == manhwaType) manhwaW += w;
                if (hasManhua && ty == manhuaType) manhuaW += w;
                var y = index.YearAt(row);
                if (y > 0)
                {
                    years.Add(y);
                }
            }
        }

        var denom = totalW > 0 ? totalW : 1.0;
        var medYear = 0;
        if (years.Count > 0)
        {
            years.Sort();
            medYear = years[years.Count / 2];
        }

        var logShelf = (float)(Math.Log(1.0 + seedIds.Count) / Math.Log(301.0));
        return new RankerRequestContext(
            logShelf,
            (float)(tasteW / denom),
            (float)(easeW / denom),
            medYear,
            mangaType, hasManga, (float)(mangaW / denom),
            manhwaType, hasManhwa, (float)(manhwaW / denom),
            manhuaType, hasManhua, (float)(manhuaW / denom));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SameTypeShare(byte candidateType)
    {
        if (HasMangaType && candidateType == MangaType) return SeedMangaShare;
        if (HasManhwaType && candidateType == ManhwaType) return SeedManhwaShare;
        if (HasManhuaType && candidateType == ManhuaType) return SeedManhuaShare;
        return 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float YearAbsDiff(int candidateYear)
    {
        if (candidateYear <= 0 || SeedMedianYear <= 0)
        {
            return 0f;
        }

        var diff = Math.Clamp((candidateYear - SeedMedianYear) / 20f, -1.5f, 1.5f);
        return MathF.Abs(diff);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FillFeatures(
        Span<float> dst,
        double semantic, double genre, double tag, bool authorMatch,
        double graph, double coRead, double taste, double ease, double distinct,
        bool hasTaste, bool hasEase, byte candidateType, int candidateYear)
    {
        var sem = (float)semantic;
        var tg = (float)tag;
        var tst = (float)taste;
        var ePos = ease > 0 ? (float)ease : 0f;
        var eNeg = ease < 0 ? (float)ease : 0f;
        var sameType = SameTypeShare(candidateType);
        var noTaste = hasTaste ? 0f : 1f;
        var noEase = hasEase ? 0f : 1f;

        dst[RankerFeatureSchema.Semantic] = sem;
        dst[RankerFeatureSchema.Genre] = (float)genre;
        dst[RankerFeatureSchema.Tag] = tg;
        dst[RankerFeatureSchema.Author] = authorMatch ? 1f : 0f;
        dst[RankerFeatureSchema.Graph] = (float)graph;
        dst[RankerFeatureSchema.CoRead] = (float)coRead;
        dst[RankerFeatureSchema.Taste] = tst;
        dst[RankerFeatureSchema.EasePos] = ePos;
        dst[RankerFeatureSchema.EaseNeg] = eNeg;
        dst[RankerFeatureSchema.Distinct] = (float)distinct;
        dst[RankerFeatureSchema.LogShelf] = LogShelf;
        dst[RankerFeatureSchema.SeedTasteCov] = SeedTasteCov;
        dst[RankerFeatureSchema.SeedEaseCov] = SeedEaseCov;
        dst[RankerFeatureSchema.SameTypeShare] = sameType;
        dst[RankerFeatureSchema.YearAbsDiff] = YearAbsDiff(candidateYear);
        dst[RankerFeatureSchema.SemXNoTaste] = sem * noTaste;
        dst[RankerFeatureSchema.SemXNoEase] = sem * noEase;
        dst[RankerFeatureSchema.TagXNoTaste] = tg * noTaste;
        dst[RankerFeatureSchema.TagXNoEase] = tg * noEase;
        dst[RankerFeatureSchema.TasteXSeedTaste] = tst * SeedTasteCov;
        dst[RankerFeatureSchema.EasePosXSeedEase] = ePos * SeedEaseCov;
        dst[RankerFeatureSchema.SemXNoSeedEase] = sem * (1f - SeedEaseCov);
        dst[RankerFeatureSchema.EasePosXLogShelf] = ePos * LogShelf;
        dst[RankerFeatureSchema.TasteXLogShelf] = tst * LogShelf;
        dst[RankerFeatureSchema.SemXLogShelf] = sem * LogShelf;
        dst[RankerFeatureSchema.EasePosXSameType] = ePos * sameType;
        dst[RankerFeatureSchema.SemXSameType] = sem * sameType;
        dst[RankerFeatureSchema.TasteXSameType] = tst * sameType;
    }
}

/// <summary>
/// Compact immutable second-stage personal-shelf ranker: a linear base term plus zero or more
/// shallow decision trees (GBDT) stored in flat parallel arrays for zero-allocation evaluation.
/// </summary>
public sealed class RankerModel
{
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    private static readonly byte[] Magic = "MKRNK1\0\0"u8.ToArray();

    private readonly float _linearBias;
    private readonly float _outputScale;
    private readonly float _outputIntercept;
    private readonly int[] _linearFeatures;
    private readonly float[] _linearWeights;
    private readonly int[] _treeRoots;
    private readonly int[] _nodeFeature;
    private readonly float[] _nodeValue;
    private readonly int[] _nodeLeft;
    private readonly int[] _nodeRight;

    private RankerModel(
        float linearBias,
        float outputScale,
        float outputIntercept,
        int[] linearFeatures,
        float[] linearWeights,
        int[] treeRoots,
        int[] nodeFeature,
        float[] nodeValue,
        int[] nodeLeft,
        int[] nodeRight,
        string? modelKind,
        DateTime? generatedAt,
        bool requiresMixedEase)
    {
        _linearBias = linearBias;
        _outputScale = outputScale;
        _outputIntercept = outputIntercept;
        _linearFeatures = linearFeatures;
        _linearWeights = linearWeights;
        _treeRoots = treeRoots;
        _nodeFeature = nodeFeature;
        _nodeValue = nodeValue;
        _nodeLeft = nodeLeft;
        _nodeRight = nodeRight;
        ModelKind = modelKind ?? (_treeRoots.Length > 0 ? "gbdt" : "linear");
        GeneratedAt = generatedAt;
        RequiresMixedEase = requiresMixedEase;
    }

    public int TreeCount => _treeRoots.Length;
    public int NodeCount => _nodeFeature.Length;
    public int LinearTermCount => _linearFeatures.Length;
    public string ModelKind { get; }
    public DateTime? GeneratedAt { get; }

    /// <summary>
    /// Trained on an EASE table that includes reading-in-progress rows (meta <c>requiresMixedEase</c>).
    /// Scores from a completion-only table come from another distribution, so the recommender keeps
    /// the blend when one is installed.
    /// </summary>
    public bool RequiresMixedEase { get; }

    /// <summary>
    /// Evaluates the calibrated positive relevance score for one candidate row.
    /// Tree splits use strict <c>&lt;</c> matching Python's <c>searchsorted(side='right')</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Score(ReadOnlySpan<float> features)
    {
        double acc = _linearBias;
        var linFeat = _linearFeatures;
        var linW = _linearWeights;
        for (var i = 0; i < linFeat.Length; i++)
        {
            acc += linW[i] * features[linFeat[i]];
        }

        var roots = _treeRoots;
        var nodeFeat = _nodeFeature;
        var nodeVal = _nodeValue;
        var nodeL = _nodeLeft;
        var nodeR = _nodeRight;
        for (var t = 0; t < roots.Length; t++)
        {
            var node = roots[t];
            while (true)
            {
                var feat = nodeFeat[node];
                if (feat < 0)
                {
                    acc += nodeVal[node];
                    break;
                }

                node = features[feat] < nodeVal[node] ? nodeL[node] : nodeR[node];
            }
        }

        return (acc * _outputScale) + _outputIntercept;
    }

    public static RankerModel LoadFromSqlite(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();

        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "ranker");

        var meta = ReadMeta(conn);
        if (meta.TryGetValue("schemaVersion", out var sv) &&
            (!int.TryParse(sv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var schemaV)
                || schemaV < 1 || schemaV > SupportedSchemaVersion))
        {
            throw new InvalidDataException(
                $"Ranker artifact {dbPath}: unsupported schemaVersion '{sv}' (max {SupportedSchemaVersion}).");
        }
        if (meta.TryGetValue("featureSchema", out var fs) &&
            !string.Equals(fs, RankerFeatureSchema.Version, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Ranker artifact {dbPath}: unsupported featureSchema '{fs}' (expected '{RankerFeatureSchema.Version}').");
        }

        DateTime? generatedAt = null;
        if (meta.TryGetValue("generatedAt", out var genText) &&
            DateTime.TryParse(genText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt))
        {
            generatedAt = dt;
        }

        meta.TryGetValue("modelKind", out var modelKind);
        var requiresMixedEase = meta.TryGetValue("requiresMixedEase", out var mixed)
            && string.Equals(mixed, "true", StringComparison.OrdinalIgnoreCase);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM model WHERE id = 1";
        var blob = cmd.ExecuteScalar() as byte[]
            ?? throw new InvalidDataException($"Ranker artifact {dbPath}: missing model payload row.");

        return LoadFromBytes(blob, modelKind, generatedAt, requiresMixedEase);
    }

    public static RankerModel LoadFromBytes(
        ReadOnlySpan<byte> payload, string? modelKind = null, DateTime? generatedAt = null, bool requiresMixedEase = false)
    {
        if (payload.Length < 32 || !payload[..8].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Invalid ranker binary magic.");
        }

        var pos = 8;
        var version = ReadInt32(payload, ref pos);
        if (version != 1)
        {
            throw new InvalidDataException($"Unsupported ranker payload version {version}.");
        }

        var featureCount = ReadInt32(payload, ref pos);
        if (featureCount != RankerFeatureSchema.FeatureCount)
        {
            throw new InvalidDataException(
                $"Ranker featureCount {featureCount} does not match expected {RankerFeatureSchema.FeatureCount}.");
        }

        var linearBias = ReadFiniteFloat(payload, ref pos, "linearBias");
        var outputScale = ReadFiniteFloat(payload, ref pos, "outputScale");
        var outputIntercept = ReadFiniteFloat(payload, ref pos, "outputIntercept");
        if (outputScale <= 0f)
        {
            throw new InvalidDataException($"Ranker outputScale must be positive (got {outputScale}).");
        }

        var linearTermCount = ReadInt32(payload, ref pos);
        if (linearTermCount < 0 || linearTermCount > RankerFeatureSchema.FeatureCount)
        {
            throw new InvalidDataException($"Invalid linearTermCount {linearTermCount}.");
        }

        var linearFeatures = new int[linearTermCount];
        var linearWeights = new float[linearTermCount];
        for (var i = 0; i < linearTermCount; i++)
        {
            var fi = ReadInt32(payload, ref pos);
            if (fi < 0 || fi >= featureCount)
            {
                throw new InvalidDataException($"Linear feature index {fi} out of range [0, {featureCount}).");
            }

            linearFeatures[i] = fi;
            linearWeights[i] = ReadFiniteFloat(payload, ref pos, "linearWeight");
        }

        var treeCount = ReadInt32(payload, ref pos);
        if (treeCount < 0 || treeCount > 512)
        {
            throw new InvalidDataException($"Invalid treeCount {treeCount}.");
        }

        var treeRoots = new int[treeCount];
        var nodeFeature = new List<int>();
        var nodeValue = new List<float>();
        var nodeLeft = new List<int>();
        var nodeRight = new List<int>();

        for (var t = 0; t < treeCount; t++)
        {
            var nodeCount = ReadInt32(payload, ref pos);
            if (nodeCount <= 0 || nodeCount > 4096)
            {
                throw new InvalidDataException($"Tree {t} has invalid nodeCount {nodeCount}.");
            }

            var rootBase = nodeFeature.Count;
            treeRoots[t] = rootBase;
            for (var n = 0; n < nodeCount; n++)
            {
                var feat = ReadInt32(payload, ref pos);
                var val = ReadFiniteFloat(payload, ref pos, "nodeValue");
                var left = ReadInt32(payload, ref pos);
                var right = ReadInt32(payload, ref pos);

                if (feat == -1)
                {
                    nodeFeature.Add(-1);
                    nodeValue.Add(val);
                    nodeLeft.Add(-1);
                    nodeRight.Add(-1);
                }
                else
                {
                    if (feat < 0 || feat >= featureCount)
                    {
                        throw new InvalidDataException($"Tree {t} node {n} feature {feat} out of range.");
                    }

                    // Strict forward DAG invariant prevents infinite loops on malformed artifacts.
                    if (left <= n || left >= nodeCount || right <= n || right >= nodeCount)
                    {
                        throw new InvalidDataException(
                            $"Tree {t} node {n} has invalid children ({left}, {right}) for nodeCount {nodeCount}.");
                    }

                    nodeFeature.Add(feat);
                    nodeValue.Add(val);
                    nodeLeft.Add(rootBase + left);
                    nodeRight.Add(rootBase + right);
                }
            }
        }

        if (pos != payload.Length)
        {
            throw new InvalidDataException($"Trailing bytes in ranker payload: {payload.Length - pos}.");
        }

        return new RankerModel(
            linearBias,
            outputScale,
            outputIntercept,
            linearFeatures,
            linearWeights,
            treeRoots,
            [.. nodeFeature],
            [.. nodeValue],
            [.. nodeLeft],
            [.. nodeRight],
            modelKind,
            generatedAt,
            requiresMixedEase);
    }

    private static Dictionary<string, string> ReadMeta(SqliteConnection conn)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            meta[reader.GetString(0)] = reader.GetString(1);
        }

        return meta;
    }

    private static int ReadInt32(ReadOnlySpan<byte> buf, ref int pos)
    {
        if (pos + 4 > buf.Length)
        {
            throw new InvalidDataException("Unexpected end of ranker payload.");
        }

        var v = BinaryPrimitives.ReadInt32LittleEndian(buf[pos..]);
        pos += 4;
        return v;
    }

    private static float ReadFiniteFloat(ReadOnlySpan<byte> buf, ref int pos, string name)
    {
        if (pos + 4 > buf.Length)
        {
            throw new InvalidDataException("Unexpected end of ranker payload.");
        }

        var v = BinaryPrimitives.ReadSingleLittleEndian(buf[pos..]);
        pos += 4;
        if (!float.IsFinite(v))
        {
            throw new InvalidDataException($"Non-finite {name} in ranker payload.");
        }

        return v;
    }
}
