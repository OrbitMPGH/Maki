using System.Text;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Lightweight metadata read from the header of a durable <c>embeddings.mkemb</c> file without
/// copying its vector or tag payloads.
/// </summary>
internal sealed record DurableEmbeddingMeta(
    string ModelVersion,
    string ContentVersion,
    int Dimensions,
    int PackedStride,
    bool IsPacked4Bit,
    int RowCount);

/// <summary>
/// Standalone durable memory-mapped prebuilt embedding base (<c>embeddings.mkemb</c>). Holds the
/// immutable prebuilt series vectors (4-bit packed for 256+ dims, int8 otherwise), content hashes,
/// packed series tags, tag vocabulary, and tag-name vectors. Local incremental embeds and prunes
/// live in the small SQLite overlay (<c>embeddings.db</c>).
/// </summary>
internal sealed class DurableEmbeddingBase(
    string modelVersion,
    string contentVersion,
    int dimensions,
    int packedStride,
    bool isPacked4Bit,
    bool hashesAreSha1,
    Column<long> ids,
    Column<byte> sha1Hashes,
    string[]? stringHashes,
    Column<float> scales,
    Column<byte> vectorData,
    PackedTags tags,
    Dictionary<int, TagInfo> tagVocab,
    int tagVecDimensions,
    Column<int> tagVecIds,
    Column<float> tagVecScales,
    Column<sbyte> tagVecData)
{
    internal const ulong Magic = 0x313044424D454B4D; // "MKEMBD01"
    internal const int Sha1ByteLength = 20;

    public string ModelVersion => modelVersion;

    public string ContentVersion => contentVersion;

    public int Dimensions => dimensions;

    public int PackedStride => packedStride;

    public bool IsPacked4Bit => isPacked4Bit;

    public bool HashesAreSha1 => hashesAreSha1;

    public Column<long> Ids => ids;

    public Column<byte> Sha1Hashes => sha1Hashes;

    public string[]? StringHashes => stringHashes;

    public Column<float> Scales => scales;

    public Column<byte> VectorData => vectorData;

    public PackedTags Tags => tags;

    public Dictionary<int, TagInfo> TagVocab => tagVocab;

    public int TagVecDimensions => tagVecDimensions;

    public Column<int> TagVecIds => tagVecIds;

    public Column<float> TagVecScales => tagVecScales;

    public Column<sbyte> TagVecData => tagVecData;

    public int Count => ids.Length;

    public DurableEmbeddingMeta Meta =>
        new(modelVersion, contentVersion, dimensions, packedStride, isPacked4Bit, ids.Length);

    /// <summary>Opens and validates a durable embedding base file, or returns null if unusable.</summary>
    public static DurableEmbeddingBase? TryRead(string path) =>
        SnapshotFile.Load(path, Magic, CompactGraphWire.DurableSnapshotKey, ReadFrom);

    internal static DurableEmbeddingBase? ReadFrom(BinaryReader reader)
    {
        var mv = reader.ReadString();
        var cv = reader.ReadString();
        var dims = reader.ReadInt32();
        var stride = reader.ReadInt32();
        var packed4Bit = reader.ReadBoolean();
        var sha1Mode = reader.ReadBoolean();

        if (dims <= 0 || stride <= 0
            || packed4Bit != EmbeddingMath.ShouldPack(dims)
            || stride != EmbeddingMath.PackedStride(dims))
        {
            return null;
        }

        var loadedIds = SnapshotFile.ReadArray<long>(reader);
        var n = loadedIds.Length;
        if (!IsStrictlyAscending(loadedIds.Span))
        {
            return null;
        }

        Column<byte> loadedSha1 = default;
        string[]? loadedStringHashes = null;
        if (sha1Mode)
        {
            loadedSha1 = SnapshotFile.ReadArray<byte>(reader);
            if (loadedSha1.Length != (long)n * Sha1ByteLength)
            {
                return null;
            }
        }
        else
        {
            var hashCount = SnapshotFile.ReadCount(reader);
            if (hashCount != n)
            {
                return null;
            }

            loadedStringHashes = new string[n];
            for (var i = 0; i < n; i++)
            {
                loadedStringHashes[i] = reader.ReadString();
            }
        }

        var loadedScales = SnapshotFile.ReadArray<float>(reader);
        var loadedVectors = SnapshotFile.ReadArray<byte>(reader);
        if (loadedScales.Length != n || loadedVectors.Length != (long)n * stride)
        {
            return null;
        }

        var tagsAreNarrow = reader.ReadBoolean();
        PackedTags loadedTags;
        if (tagsAreNarrow)
        {
            var narrow = SnapshotFile.ReadArray<ushort>(reader);
            var offsets = SnapshotFile.ReadArray<int>(reader);
            loadedTags = PackedTags.FromNarrow(narrow, offsets);
        }
        else
        {
            var wide = SnapshotFile.ReadArray<byte>(reader);
            var offsets = SnapshotFile.ReadArray<int>(reader);
            loadedTags = PackedTags.FromWide(wide, offsets);
        }

        if (loadedTags.Count != n || !loadedTags.IsValid)
        {
            return null;
        }

        var vocabCount = SnapshotFile.ReadCount(reader);
        var payloadEnd = reader.BaseStream.Length - sizeof(ulong);
        if (vocabCount < 0 || vocabCount > payloadEnd)
        {
            return null;
        }

        var vocab = new Dictionary<int, TagInfo>(vocabCount);
        for (var i = 0; i < vocabCount; i++)
        {
            var id = reader.ReadInt32();
            var seriesCount = reader.ReadInt64();
            var isSpoiler = reader.ReadBoolean();
            var name = reader.ReadString();
            var category = reader.ReadString();
            var namePath = reader.ReadString();
            vocab[id] = new TagInfo(name, seriesCount, isSpoiler, category, namePath);
        }

        var tvDims = reader.ReadInt32();
        var tvIds = SnapshotFile.ReadArray<int>(reader);
        var tvScales = SnapshotFile.ReadArray<float>(reader);
        var tvData = SnapshotFile.ReadArray<sbyte>(reader);
        if (tvDims < 0 || tvIds.Length != tvScales.Length
            || (tvIds.Length > 0 && (tvDims <= 0 || tvData.Length != (long)tvIds.Length * tvDims))
            || (tvIds.Length == 0 && tvData.Length != 0))
        {
            return null;
        }

        return new DurableEmbeddingBase(
            mv, cv, dims, stride, packed4Bit, sha1Mode,
            loadedIds, loadedSha1, loadedStringHashes,
            loadedScales, loadedVectors, loadedTags,
            vocab, tvDims, tvIds, tvScales, tvData);
    }

    /// <summary>Reads only the small header metadata of a durable embedding base file.</summary>
    public static DurableEmbeddingMeta? TryReadMeta(string path)
    {
        if (!BitConverter.IsLittleEndian || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096);
            if (stream.Length < 32)
            {
                return null;
            }

            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt64() != Magic || reader.ReadString() != CompactGraphWire.DurableSnapshotKey)
            {
                return null;
            }

            var mv = reader.ReadString();
            var cv = reader.ReadString();
            var dims = reader.ReadInt32();
            var stride = reader.ReadInt32();
            var packed4Bit = reader.ReadBoolean();
            _ = reader.ReadBoolean(); // hashesAreSha1
            var count = SnapshotFile.ReadCount(reader);
            if (dims <= 0 || stride <= 0 || count < 0
                || packed4Bit != EmbeddingMath.ShouldPack(dims)
                || stride != EmbeddingMath.PackedStride(dims))
            {
                return null;
            }

            stream.Position = stream.Length - sizeof(ulong);
            if (reader.ReadUInt64() != SnapshotFile.Trailer)
            {
                return null;
            }

            return new DurableEmbeddingMeta(mv, cv, dims, stride, packed4Bit, count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException
                                   or InvalidDataException or FormatException or OverflowException)
        {
            return null;
        }
    }

    public bool TryGetRow(long id, out int row)
    {
        row = ids.Span.BinarySearch(id);
        return row >= 0;
    }

    public ReadOnlySpan<byte> PackedVectorSpan(int row) =>
        vectorData.AsSpan(row * packedStride, packedStride);

    public float[] DequantizeVectorAt(int row)
    {
        var vec = new float[dimensions];
        var scale = scales[row];
        var rawRow = PackedVectorSpan(row);
        if (isPacked4Bit)
        {
            Span<sbyte> unpacked = dimensions <= 1024 ? stackalloc sbyte[dimensions] : new sbyte[dimensions];
            EmbeddingMath.UnpackQuantized(rawRow, unpacked);
            for (var d = 0; d < dimensions; d++)
            {
                vec[d] = unpacked[d] * scale;
            }
        }
        else
        {
            for (var d = 0; d < dimensions; d++)
            {
                vec[d] = (sbyte)rawRow[d] * scale;
            }
        }

        return vec;
    }

    public string HashAt(int row) =>
        hashesAreSha1
            ? Convert.ToHexStringLower(sha1Hashes.AsSpan(row * Sha1ByteLength, Sha1ByteLength))
            : stringHashes![row];

    public TagSlice TagsAt(int row) => tags[row];

    public bool HasTagsAt(int row) => tags[row].Count > 0;

    public (IReadOnlyDictionary<string, int[]> Tags, IReadOnlyDictionary<string, int[]> Subtrees) BuildTagVocabLookup()
    {
        var entries = new List<(int Id, string Name, string Path)>(tagVocab.Count);
        foreach (var (id, info) in tagVocab)
        {
            if (!string.IsNullOrWhiteSpace(info.Name))
            {
                entries.Add((id, info.Name, info.NamePath));
            }
        }

        return (
            entries.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(e => e.Id).ToArray(), StringComparer.OrdinalIgnoreCase),
            TagSubtrees.Build(entries));
    }

    private static bool IsStrictlyAscending(ReadOnlySpan<long> values)
    {
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i] <= values[i - 1])
            {
                return false;
            }
        }

        return true;
    }
}
