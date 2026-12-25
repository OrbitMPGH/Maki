using static Maki.Metadata.SnapshotFile;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Everything a <see cref="VectorIndex"/> is built from except what is cheap to read live (the tag
/// vocabulary and, when the dump has no prebuilt <c>maki_franchise</c> table, the franchise
/// components), as <see cref="VectorIndexCache"/> either scans it or reads it back from a snapshot.
/// </summary>
internal sealed record VectorIndexParts(
    Column<long> Ids,
    Column<byte> Data,
    Column<float> Scales,
    int Dimensions,
    VectorIndexColumns Columns,
    Dictionary<string, byte> Types,
    Dictionary<string, byte> Statuses,
    Dictionary<string, int> Genres,
    NameMap Authors,
    Dictionary<string, byte> ContentRatings,
    TasteLayer? Taste = null,
    TasteLayer? Feel = null,
    IReadOnlyDictionary<string, int[]>? TagVocab = null,
    IReadOnlyDictionary<string, int[]>? TagSubtrees = null);

/// <summary>
/// The built search vector index on disk (<see cref="SnapshotFile"/>), so a reload after an idle
/// unload skips joining ~128k vector rows to the dump and parsing their JSON. The key
/// <see cref="VectorIndexCache"/> writes it under covers the dump file, the vector database's
/// content version, the model and <see cref="SnapshotFormats.Vectors"/>.
/// </summary>
internal static class VectorIndexSnapshot
{
    internal const ulong SnapshotMagic = 0x3458444E4B49414D; // "MAKINDX4"

    public static void Write(string path, string key, VectorIndexParts parts) =>
        Save(path, SnapshotMagic, key, writer => WriteBody(writer, parts));

    internal static void WriteBody(BinaryWriter writer, VectorIndexParts parts)
    {
        var rows = parts.Ids.Length;
        var columns = parts.Columns;

        writer.Write(rows);
        writer.Write(parts.Dimensions);
        WriteArray(writer, parts.Ids.AsSpan());
        WriteArray(writer, parts.Data.AsSpan(0, rows * EmbeddingMath.PackedStride(parts.Dimensions)));
        WriteArray(writer, parts.Scales.AsSpan());
        WriteArray(writer, columns.Years.AsSpan());
        WriteArray(writer, columns.Ratings.AsSpan());
        WriteArray(writer, columns.Chapters.AsSpan());
        WriteArray(writer, columns.Types.AsSpan());
        WriteArray(writer, columns.Statuses.AsSpan());
        WriteGenres(writer, columns.Genres);
        Jagged(writer, columns.Authors);
        Jagged(writer, columns.Artists);
        WriteArray(writer, columns.Popularity.AsSpan());
        WriteTags(writer, columns.Tags);
        WriteArray(writer, columns.ContentRatings.AsSpan());
        WriteArray(writer, columns.StartDays.Span);

        Vocabulary(writer, parts.Types, (w, v) => w.Write(v));
        Vocabulary(writer, parts.Statuses, (w, v) => w.Write(v));
        Vocabulary(writer, parts.Genres, (w, v) => w.Write(v));
        parts.Authors.WriteTo(writer);

        Vocabulary(writer, parts.ContentRatings, (w, v) => w.Write(v));

        writer.Write(parts.Taste is not null);
        if (parts.Taste is { } taste)
        {
            writer.Write(taste.Dimensions);
            WriteArray(writer, taste.Slots.Span);
            WriteArray(writer, taste.Data.Span);
            WriteArray(writer, taste.Scales.Span);
        }

        writer.Write(parts.Feel is not null);
        if (parts.Feel is { } feel)
        {
            writer.Write(feel.Dimensions);
            WriteArray(writer, feel.Slots.Span);
            WriteArray(writer, feel.Data.Span);
            WriteArray(writer, feel.Scales.Span);
        }

        var hasFranchise = columns.Franchise.Length == rows;
        writer.Write(hasFranchise);
        if (hasFranchise)
        {
            WriteArray(writer, columns.Franchise.AsSpan());
        }

        if ((parts.TagVocab is { Count: > 0 }) || (parts.TagSubtrees is { Count: > 0 }))
        {
            WriteTagVocab(writer, parts.TagVocab, parts.TagSubtrees);
        }
    }

    internal static void WriteTagVocab(
        BinaryWriter writer,
        IReadOnlyDictionary<string, int[]>? tags,
        IReadOnlyDictionary<string, int[]>? subtrees)
    {
        WriteIntArrayMap(writer, tags);
        WriteIntArrayMap(writer, subtrees);
    }

    private static void WriteIntArrayMap(BinaryWriter writer, IReadOnlyDictionary<string, int[]>? map)
    {
        writer.Write(map?.Count ?? 0);
        if (map is null)
        {
            return;
        }

        foreach (var (name, ids) in map)
        {
            writer.Write(name);
            writer.Write(ids.Length);
            for (var i = 0; i < ids.Length; i++)
            {
                writer.Write(ids[i]);
            }
        }
    }

    private static Dictionary<string, int[]>? ReadIntArrayMap(BinaryReader reader)
    {
        var payloadEnd = reader.BaseStream.Length - sizeof(ulong);
        var count = ReadCount(reader);
        var remaining = payloadEnd - reader.BaseStream.Position;
        if (count < 0 || remaining < 0 || count > remaining / (1 + sizeof(int)))
        {
            return null;
        }

        var map = new Dictionary<string, int[]>(count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            if (reader.BaseStream.Position >= payloadEnd)
            {
                return null;
            }

            var name = reader.ReadString();
            if (reader.BaseStream.Position + sizeof(int) > payloadEnd)
            {
                return null;
            }

            var len = ReadCount(reader);
            remaining = payloadEnd - reader.BaseStream.Position;
            if (len < 0 || remaining < 0 || (long)len * sizeof(int) > remaining)
            {
                return null;
            }

            var ids = new int[len];
            for (var j = 0; j < len; j++)
            {
                ids[j] = reader.ReadInt32();
            }

            map[name] = ids;
        }

        return map;
    }

    /// <summary>The parts stored under <paramref name="key"/>, or null when there are none.</summary>
    public static VectorIndexParts? TryRead(string path, string key) => Load(path, SnapshotMagic, key, reader =>
    {
        var rows = reader.ReadInt32();
        var dimensions = reader.ReadInt32();
        var ids = ReadArray<long>(reader);
        var data = ReadArray<byte>(reader);
        var scales = ReadArray<float>(reader);
        var years = ReadArray<int>(reader);
        var ratings = ReadArray<float>(reader);
        var chapters = ReadArray<int>(reader);
        var types = ReadArray<byte>(reader);
        var statuses = ReadArray<byte>(reader);
        var genres = ReadGenres(reader);
        var authors = Jagged(reader);
        var artists = Jagged(reader);
        var popularity = ReadArray<int>(reader);
        var tags = ReadTags(reader);
        var contentRatings = ReadArray<byte>(reader);
        var startDays = ReadArray<int>(reader);

        var typeIds = Vocabulary(reader, r => r.ReadByte());
        var statusIds = Vocabulary(reader, r => r.ReadByte());
        var genreIds = Vocabulary(reader, r => r.ReadInt32());
        var authorsMap = NameMap.ReadFrom(reader);
        if (authorsMap is null)
        {
            return null;
        }

        var contentRatingIds = Vocabulary(reader, r => r.ReadByte());
        TasteLayer? taste = null;
        if (reader.ReadBoolean())
        {
            var tasteDimensions = reader.ReadInt32();
            var slots = ReadArray<int>(reader);
            var tasteData = ReadArray<sbyte>(reader);
            var tasteScales = ReadArray<float>(reader);
            if (tasteDimensions <= 0 || slots.Length != rows || tasteData.Length != (long)tasteScales.Length * tasteDimensions)
            {
                return null;
            }

            taste = new TasteLayer(slots, tasteData, tasteScales, tasteDimensions);
        }

        TasteLayer? feel = null;
        if (reader.ReadBoolean())
        {
            var feelDimensions = reader.ReadInt32();
            var slots = ReadArray<int>(reader);
            var feelData = ReadArray<sbyte>(reader);
            var feelScales = ReadArray<float>(reader);
            if (feelDimensions <= 0 || slots.Length != rows || feelData.Length != (long)feelScales.Length * feelDimensions)
            {
                return null;
            }

            feel = new TasteLayer(slots, feelData, feelScales, feelDimensions);
        }

        Column<int> franchise = default;
        if (reader.ReadBoolean())
        {
            franchise = ReadArray<int>(reader);
            if (franchise.Length != rows)
            {
                return null;
            }
        }

        IReadOnlyDictionary<string, int[]>? tagVocab = null;
        IReadOnlyDictionary<string, int[]>? tagSubtrees = null;
        if (reader.BaseStream.Position < reader.BaseStream.Length - sizeof(ulong))
        {
            tagVocab = ReadIntArrayMap(reader);
            if (tagVocab is null)
            {
                return null;
            }

            tagSubtrees = ReadIntArrayMap(reader);
            if (tagSubtrees is null)
            {
                return null;
            }
        }

        if (ids.Length != rows || scales.Length != rows || years.Length != rows || ratings.Length != rows
            || chapters.Length != rows || types.Length != rows || statuses.Length != rows
            || popularity.Length != rows || contentRatings.Length != rows
            || data.Length != (long)rows * EmbeddingMath.PackedStride(dimensions)
            || genres.Count != rows || !genres.IsValid || authors.Count != rows || artists.Count != rows
            || tags.Count != rows || !tags.IsValid
            || (startDays.Length != 0 && startDays.Length != rows))
        {
            return null;
        }

        return new VectorIndexParts(
            ids, data, scales, dimensions,
            new VectorIndexColumns(
                years, ratings, chapters, types, statuses, genres, authors, artists, popularity, tags,
                contentRatings, franchise, startDays),
            typeIds, statusIds, genreIds, authorsMap, contentRatingIds, taste, feel, tagVocab, tagSubtrees);
    });

    private static void WriteGenres(BinaryWriter writer, PackedGenres genres)
    {
        writer.Write(genres.IsNarrow);
        if (genres.IsNarrow)
        {
            WriteArray(writer, genres.NarrowValues.AsSpan());
        }
        else
        {
            WriteArray(writer, genres.WideValues.AsSpan());
        }

        WriteArray(writer, genres.Offsets.AsSpan());
    }

    private static PackedGenres ReadGenres(BinaryReader reader) =>
        reader.ReadBoolean()
            ? PackedGenres.FromNarrowParts(ReadArray<byte>(reader), ReadArray<int>(reader))
            : PackedGenres.FromWideParts(ReadArray<int>(reader), ReadArray<int>(reader));

    private static void WriteTags(BinaryWriter writer, PackedTags tags)
    {
        writer.Write(tags.IsNarrow);
        if (tags.IsNarrow)
        {
            WriteArray(writer, tags.NarrowData.AsSpan(0, tags.Offsets[^1]));
        }
        else
        {
            WriteArray(writer, tags.WideData.AsSpan(0, tags.Offsets[^1]));
        }

        WriteArray(writer, tags.Offsets.AsSpan());
    }

    private static PackedTags ReadTags(BinaryReader reader) =>
        reader.ReadBoolean()
            ? PackedTags.FromNarrow(ReadArray<ushort>(reader), ReadArray<int>(reader))
            : PackedTags.FromWide(ReadArray<byte>(reader), ReadArray<int>(reader));

    private static void Jagged(BinaryWriter writer, JaggedInts column)
    {
        WriteArray(writer, column.Values.AsSpan());
        WriteArray(writer, column.Offsets.AsSpan());
    }

    private static JaggedInts Jagged(BinaryReader reader) =>
        JaggedInts.FromParts(ReadArray<int>(reader), ReadArray<int>(reader));

    /// <summary>In the dictionary's own order, so a reloaded vocabulary enumerates as the built one did.</summary>
    internal static void Vocabulary<T>(BinaryWriter writer, Dictionary<string, T> vocabulary, Action<BinaryWriter, T> write)
    {
        writer.Write(vocabulary.Count);
        foreach (var (name, id) in vocabulary)
        {
            writer.Write(name);
            write(writer, id);
        }
    }

    private static Dictionary<string, T> Vocabulary<T>(BinaryReader reader, Func<BinaryReader, T> read)
    {
        var count = ReadCount(reader);
        var vocabulary = new Dictionary<string, T>(count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadString();
            vocabulary[name] = read(reader);
        }

        return vocabulary;
    }
}
