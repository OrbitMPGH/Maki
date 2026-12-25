using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata.Ease;

/// <summary>The settings a factor model was trained with, which the fold-in has to repeat.</summary>
/// <param name="Dimensions">Values per title.</param>
/// <param name="Unobserved">Weight of a title the reader does not have (a0).</param>
/// <param name="Ridge">Ridge strength (lambda), scaled per shelf by what is on it.</param>
/// <param name="TrainItems">Titles the model was trained on, which the ridge scales with.</param>
/// <param name="SeedScale">Multiplier on the app's seed weights.</param>
internal readonly record struct EaseFactorSettings(
    int Dimensions, double Unobserved, double Ridge, int TrainItems, double SeedScale)
{
    public const int MaxDimensions = 1024;

    public bool IsValid =>
        Dimensions is > 0 and <= MaxDimensions
        && double.IsFinite(Unobserved) && Unobserved >= 0
        && double.IsFinite(Ridge) && Ridge > 0
        && TrainItems > 0
        && double.IsFinite(SeedScale) && SeedScale > 0;

    public void WriteTo(BinaryWriter writer)
    {
        writer.Write(Dimensions);
        writer.Write(Unobserved);
        writer.Write(Ridge);
        writer.Write(TrainItems);
        writer.Write(SeedScale);
    }

    public static EaseFactorSettings ReadFrom(BinaryReader reader) =>
        new(reader.ReadInt32(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadInt32(), reader.ReadDouble());
}

/// <summary>
/// The <c>factor</c> table of an <c>ease-table.db</c> as read, in native memory until it is written to a
/// snapshot or copied into a table. Everything in it has been checked.
/// </summary>
internal sealed class EaseFactorRows : IDisposable
{
    private readonly NativeList<long> _ids;
    private readonly NativeList<float> _gains;
    private readonly NativeList<Half> _vectors;

    public EaseFactorRows(EaseFactorSettings settings, int expectedRows = 0)
    {
        if (!settings.IsValid)
        {
            throw new InvalidDataException($"factor settings are missing or out of range ({settings})");
        }

        Settings = settings;
        _ids = new NativeList<long>(16_384);
        _gains = new NativeList<float>(16_384);
        _vectors = new NativeList<Half>(Math.Clamp(expectedRows, 256, 100_000) * settings.Dimensions);
    }

    public EaseFactorSettings Settings { get; }

    public int Count => _ids.Count;

    public ReadOnlySpan<long> Ids => _ids.AsSpan();

    public ReadOnlySpan<float> Gains => _gains.AsSpan();

    public ReadOnlySpan<Half> Vectors => _vectors.AsSpan();

    /// <summary>Appends one title. Ids have to arrive in ascending order.</summary>
    public void Add(long id, double gain, ReadOnlySpan<Half> vector)
    {
        if (_ids.Count > 0 && id <= _ids.AsSpan()[^1])
        {
            throw new InvalidDataException($"factor row {id} is out of order");
        }

        if (!float.IsFinite((float)gain) || !((float)gain > 0))
        {
            throw new InvalidDataException($"factor row {id} has a missing, non-positive or non-finite gain");
        }

        if (vector.Length != Settings.Dimensions)
        {
            throw new InvalidDataException($"factor row {id} holds {vector.Length} values, not {Settings.Dimensions}");
        }

        foreach (var value in vector)
        {
            if (!Half.IsFinite(value))
            {
                throw new InvalidDataException($"factor row {id} holds a non-finite value");
            }
        }

        _ids.Add(id);
        _gains.Add((float)gain);
        _vectors.AddRange(vector);
    }

    /// <summary>
    /// Refuses a set with fewer titles than the model was trained on: the export writes a row for each
    /// of them, so a shorter one lost rows on the way. It may hold more.
    /// </summary>
    public void RequireComplete()
    {
        if (Count < Settings.TrainItems)
        {
            throw new InvalidDataException($"the factor table holds {Count} titles, but the model was trained on {Settings.TrainItems}");
        }
    }

    /// <summary>The file's factor rows, or null when it has none. Throws <see cref="InvalidDataException"/> on a damaged one.</summary>
    public static EaseFactorRows? Read(SqliteConnection conn)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'factor'";
            if (cmd.ExecuteScalar() is not long found || found == 0)
            {
                return null;
            }
        }

        EaseFactorRows? rows = null;
        try
        {
            rows = new EaseFactorRows(ReadSettings(conn));
            var dims = rows.Settings.Dimensions;
            Span<Half> vector = stackalloc Half[dims];
            using var query = RawSql.Prepare(conn.Handle, "SELECT item_id, gain, vec FROM factor ORDER BY item_id");
            var stmt = query.Handle;
            while (query.Step())
            {
                var id = raw.sqlite3_column_int64(stmt, 0);
                var gain = raw.sqlite3_column_type(stmt, 1) == raw.SQLITE_NULL ? double.NaN : raw.sqlite3_column_double(stmt, 1);
                var blob = raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_BLOB ? raw.sqlite3_column_blob(stmt, 2) : default;
                if (blob.Length != dims * sizeof(short))
                {
                    throw new InvalidDataException($"factor row {id} holds {blob.Length} bytes, not {dims * sizeof(short)}");
                }

                for (var i = 0; i < dims; i++)
                {
                    vector[i] = BinaryPrimitives.ReadHalfLittleEndian(blob[(i * sizeof(short))..]);
                }

                rows.Add(id, gain, vector);
            }

            rows.RequireComplete();
            return rows;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_ERROR)
        {
            // A column or the meta table is missing, which is a damaged file and not a failed read.
            rows?.Dispose();
            throw new InvalidDataException($"the factor table cannot be read ({ex.Message})", ex);
        }
        catch
        {
            rows?.Dispose();
            throw;
        }
    }

    private static EaseFactorSettings ReadSettings(SqliteConnection conn)
    {
        var meta = new Dictionary<string, string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta WHERE key LIKE 'factor%' AND value IS NOT NULL";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            meta[reader.GetString(0)] = reader.GetString(1);
        }

        double Number(string key) =>
            meta.TryGetValue(key, out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;

        int Whole(string key) =>
            meta.TryGetValue(key, out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

        return new EaseFactorSettings(
            Whole("factorDims"), Number("factorUnobserved"), Number("factorRidge"), Whole("factorTrainItems"), Number("factorSeedScale"));
    }

    /// <summary>Writes the snapshot section <see cref="EaseFactors.ReadFrom"/> reads, against the table's sorted item ids.</summary>
    public void WriteTo(BinaryWriter writer, ReadOnlySpan<long> items)
    {
        using var itemBuf = NativeBuffer.Alloc((long)Count * sizeof(int));
        var itemIndexes = itemBuf.AsSpan<int>(Count);
        IndexItems(items, itemIndexes);
        using var scaleBuf = NativeBuffer.Alloc((long)Count * sizeof(float));
        var scales = scaleBuf.AsSpan<float>(Count);
        using var vectorBuf = NativeBuffer.Alloc(Vectors.Length);
        var vectors = vectorBuf.AsSpan<sbyte>(Vectors.Length);
        Round(scales, vectors);
        var dims = Settings.Dimensions;
        using var gramBuf = NativeBuffer.Alloc((long)dims * dims * sizeof(double));
        var gram = gramBuf.AsSpan<double>(dims * dims);
        EaseFactors.Gram(scales, vectors, dims, gram);
        EaseFactors.WriteSection(writer, Settings, itemIndexes, Gains, scales, vectors, gram);
    }

    /// <summary>The same rows on the heap, against the table's sorted item ids.</summary>
    public EaseFactors ToFactors(ReadOnlySpan<long> items)
    {
        var itemIndexes = new int[Count];
        IndexItems(items, itemIndexes);
        var scales = new float[Count];
        var vectors = new sbyte[Vectors.Length];
        Round(scales, vectors);
        var dims = Settings.Dimensions;
        var gram = new double[dims * dims];
        EaseFactors.Gram(scales, vectors, dims, gram);
        return new EaseFactors(Settings, itemIndexes, Gains.ToArray(), scales, vectors, gram);
    }

    /// <summary>The vectors as int8, each with its own scale.</summary>
    private void Round(Span<float> scales, Span<sbyte> vectors)
    {
        var dims = Settings.Dimensions;
        Span<float> wide = stackalloc float[dims];
        for (var row = 0; row < scales.Length; row++)
        {
            TensorPrimitives.ConvertToSingle(Vectors.Slice(row * dims, dims), wide);
            scales[row] = EmbeddingMath.Quantize(wide, vectors.Slice(row * dims, dims));
        }
    }

    private void IndexItems(ReadOnlySpan<long> items, Span<int> indexes)
    {
        var ids = Ids;
        for (var i = 0; i < ids.Length; i++)
        {
            var at = items.BinarySearch(ids[i]);
            indexes[i] = at >= 0 ? at : throw new InvalidOperationException($"factor title {ids[i]} is missing from the table's items");
        }
    }

    public void Dispose()
    {
        _ids.Dispose();
        _gains.Dispose();
        _vectors.Dispose();
    }
}

/// <summary>
/// The matrix-factorisation half of the reader table: one vector a title from implicit least squares
/// on the same reading lists the weights were fitted on (<c>distribution/history/v25-factor-model.md</c>).
/// <see cref="TryFold"/> solves for the shelf's own vector at request time and <see cref="Score"/>
/// compares it with every title. Immutable; columns are heap arrays or slices of the mapped snapshot,
/// as in <see cref="EaseTable"/>. The file holds float16 vectors. Here they are int8 with a scale a
/// title, half the size, and pages score the same (<c>distribution/history/v29-factor-int8.md</c>).
/// </summary>
internal sealed class EaseFactors(
    EaseFactorSettings settings,
    Column<int> items,
    Column<float> gains,
    Column<float> scales,
    Column<sbyte> vectors,
    Column<double> gram)
{
    public EaseFactorSettings Settings { get; } = settings;

    /// <summary>Titles that have a vector.</summary>
    public int Count => items.Length;

    public int Dimensions => Settings.Dimensions;

    /// <summary>The table item index of a title, ascending in <paramref name="row"/>.</summary>
    public int ItemAt(int row) => items[row];

    public bool TryGetRow(int item, out int row)
    {
        row = items.Span.BinarySearch(item);
        return row >= 0;
    }

    /// <summary>Seeds folded in at a time.</summary>
    private const int FoldBlock = 4;

    /// <summary>
    /// The shelf's vector: <c>(a0·V'V + Σ w·v·v' + λ(Σ w + a0·n)·I)⁻¹ Σ w·v</c> over the seeds that
    /// have one. False when none does or the solve breaks down.
    /// </summary>
    public bool TryFold(IEnumerable<(int Row, double Weight)> seeds, Span<float> shelf, CancellationToken ct = default)
    {
        var dims = Dimensions;
        using var buffer = NativeBuffer.Alloc(((long)dims * dims + dims + ((long)FoldBlock * dims)) * sizeof(double));
        var all = buffer.AsSpan<double>((dims * dims) + dims + (FoldBlock * dims));
        var a = all[..(dims * dims)];
        var b = all.Slice(dims * dims, dims);
        var vs = all[((dims * dims) + dims)..];
        Span<double> ws = stackalloc double[FoldBlock];
        b.Clear();
        TensorPrimitives.Multiply(gram.Span, Settings.Unobserved, a);

        var total = 0.0;
        var held = 0;
        var stored = vectors.Span;
        foreach (var (row, weight) in seeds)
        {
            ct.ThrowIfCancellationRequested();
            var w = weight * Settings.SeedScale;
            if (!(w > 0) || !double.IsFinite(w))
            {
                continue;
            }

            var v = vs.Slice(held * dims, dims);
            Widen(stored.Slice(row * dims, dims), scales[row], v);
            total += w;
            TensorPrimitives.MultiplyAdd(v, w, b, b);
            ws[held++] = w;
            if (held == FoldBlock)
            {
                AddOuterProducts(vs, ws, dims, a);
                held = 0;
            }
        }

        if (held > 0)
        {
            vs[(held * dims)..].Clear();
            ws[held..].Clear();
            AddOuterProducts(vs, ws, dims, a);
        }

        if (total <= 0)
        {
            return false;
        }

        var ridge = Settings.Ridge * (total + (Settings.Unobserved * Settings.TrainItems));
        for (var i = 0; i < dims; i++)
        {
            a[(i * dims) + i] += ridge;
        }

        if (!CholeskySolve(a, b, dims))
        {
            return false;
        }

        for (var i = 0; i < dims; i++)
        {
            shelf[i] = (float)b[i];
            if (!float.IsFinite(shelf[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// <c>gain · (shelf · v)</c> for the titles from row <paramref name="first"/> on, one per slot of
    /// <paramref name="scores"/>.
    /// </summary>
    public void Score(ReadOnlySpan<float> shelf, int first, Span<float> scores)
    {
        var dims = Dimensions;
        shelf = shelf[..dims];
        // Whole numbers throughout, so the shelf is rounded as finely as a sum of all products allows.
        var unit = MathF.Abs(TensorPrimitives.MaxMagnitude(shelf)) / Math.Min(short.MaxValue, int.MaxValue / (128 * dims));
        // Below the smallest normal float the unit is too coarse, and a rounded value could wrap around.
        if (!(unit >= 1.17549435e-38f))
        {
            scores.Clear();
            return;
        }

        Span<short> query = stackalloc short[dims];
        for (var i = 0; i < dims; i++)
        {
            query[i] = (short)MathF.Round(shelf[i] / unit);
        }

        var stored = vectors.Span[(first * dims)..];
        var gain = gains.Span[first..];
        var scale = scales.Span[first..];
        for (var row = 0; row < scores.Length; row++)
        {
            scores[row] = gain[row] * EmbeddingMath.QuantizedDotShortSbyte(query, unit, stored.Slice(row * dims, dims), scale[row]);
        }
    }

    /// <summary>
    /// Adds <c>Σ w·v·v'</c> of <see cref="FoldBlock"/> vectors to the lower triangle of <paramref name="a"/>,
    /// which is all the factorisation reads. Together, so each value of the triangle is loaded and
    /// stored once for all of them.
    /// </summary>
    private static void AddOuterProducts(ReadOnlySpan<double> vs, ReadOnlySpan<double> ws, int dims, Span<double> a)
    {
        ref var v0 = ref MemoryMarshal.GetReference(vs[..dims]);
        ref var v1 = ref MemoryMarshal.GetReference(vs.Slice(dims, dims));
        ref var v2 = ref MemoryMarshal.GetReference(vs.Slice(2 * dims, dims));
        ref var v3 = ref MemoryMarshal.GetReference(vs.Slice(3 * dims, dims));
        for (var i = 0; i < dims; i++)
        {
            var (s0, s1, s2, s3) = (
                ws[0] * vs[i], ws[1] * vs[dims + i], ws[2] * vs[(2 * dims) + i], ws[3] * vs[(3 * dims) + i]);
            var row = a.Slice(i * dims, i + 1);
            ref var into = ref MemoryMarshal.GetReference(row);
            var at = 0;
            for (; at <= row.Length - Vector<double>.Count; at += Vector<double>.Count)
            {
                var j = (nuint)at;
                var sum = Vector.LoadUnsafe(ref into, j)
                    + (Vector.LoadUnsafe(ref v0, j) * s0) + (Vector.LoadUnsafe(ref v1, j) * s1)
                    + (Vector.LoadUnsafe(ref v2, j) * s2) + (Vector.LoadUnsafe(ref v3, j) * s3);
                sum.StoreUnsafe(ref into, j);
            }

            for (; at < row.Length; at++)
            {
                row[at] += (vs[at] * s0) + (vs[dims + at] * s1) + (vs[(2 * dims) + at] * s2) + (vs[(3 * dims) + at] * s3);
            }
        }
    }

    private static void Widen(ReadOnlySpan<sbyte> from, double scale, Span<double> to)
    {
        for (var i = 0; i < from.Length; i++)
        {
            to[i] = from[i] * scale;
        }
    }

    /// <summary><c>V'V</c>, the full square.</summary>
    internal static void Gram(ReadOnlySpan<float> scales, ReadOnlySpan<sbyte> vectors, int dims, Span<double> gram)
    {
        gram.Clear();
        Span<double> v = stackalloc double[dims];
        for (var row = 0; row < scales.Length; row++)
        {
            Widen(vectors.Slice(row * dims, dims), scales[row], v);
            for (var i = 0; i < dims; i++)
            {
                var into = gram.Slice(i * dims, i + 1);
                TensorPrimitives.MultiplyAdd(v[..(i + 1)], v[i], into, into);
            }
        }

        for (var i = 0; i < dims; i++)
        {
            for (var j = 0; j < i; j++)
            {
                gram[(j * dims) + i] = gram[(i * dims) + j];
            }
        }
    }

    /// <summary>Solves <c>A x = b</c> in place from the lower triangle of a symmetric positive definite <c>A</c>.</summary>
    internal static bool CholeskySolve(Span<double> a, Span<double> b, int n)
    {
        for (var i = 0; i < n; i++)
        {
            var row = a.Slice(i * n, n);
            for (var j = 0; j < i; j++)
            {
                var other = a.Slice(j * n, n);
                row[j] = (row[j] - TensorPrimitives.Dot<double>(row[..j], other[..j])) / other[j];
            }

            var d = row[i] - TensorPrimitives.Dot<double>(row[..i], row[..i]);
            if (!(d > 0))
            {
                return false;
            }

            row[i] = Math.Sqrt(d);
        }

        for (var i = 0; i < n; i++)
        {
            var row = a.Slice(i * n, n);
            b[i] = (b[i] - TensorPrimitives.Dot<double>(row[..i], b[..i])) / row[i];
        }

        for (var i = n - 1; i >= 0; i--)
        {
            var row = a.Slice(i * n, n);
            b[i] /= row[i];
            TensorPrimitives.MultiplyAdd(row[..i], -b[i], b[..i], b[..i]);
        }

        return true;
    }

    public void WriteTo(BinaryWriter writer) =>
        WriteSection(writer, Settings, items.Span, gains.Span, scales.Span, vectors.Span, gram.Span);

    internal static void WriteSection(
        BinaryWriter writer, EaseFactorSettings settings, ReadOnlySpan<int> items, ReadOnlySpan<float> gains,
        ReadOnlySpan<float> scales, ReadOnlySpan<sbyte> vectors, ReadOnlySpan<double> gram)
    {
        settings.WriteTo(writer);
        SnapshotFile.WriteArray(writer, items);
        SnapshotFile.WriteArray(writer, gains);
        SnapshotFile.WriteArray(writer, scales);
        SnapshotFile.WriteArray(writer, vectors);
        SnapshotFile.WriteArray(writer, gram);
    }

    /// <summary>The section back, or null when it does not check out against a table of <paramref name="itemCount"/> items.</summary>
    public static EaseFactors? ReadFrom(BinaryReader reader, int itemCount)
    {
        var settings = EaseFactorSettings.ReadFrom(reader);
        var items = SnapshotFile.ReadArray<int>(reader);
        var gains = SnapshotFile.ReadArray<float>(reader);
        var scales = SnapshotFile.ReadArray<float>(reader);
        var vectors = SnapshotFile.ReadArray<sbyte>(reader);
        var gram = SnapshotFile.ReadArray<double>(reader);
        if (!settings.IsValid
            || items.Length == 0
            || gains.Length != items.Length
            || scales.Length != items.Length
            || vectors.Length != (long)items.Length * settings.Dimensions
            || gram.Length != settings.Dimensions * settings.Dimensions
            || !AllFinite(gains.Span)
            || !AllFinite(gram.Span)
            || !AllFinite(scales.Span))
        {
            return null;
        }

        var previous = -1;
        foreach (var item in items.Span)
        {
            if (item <= previous || item >= itemCount)
            {
                return null;
            }

            previous = item;
        }

        return new EaseFactors(settings, items, gains, scales, vectors, gram);
    }

    private static bool AllFinite<T>(ReadOnlySpan<T> values) where T : INumberBase<T>
    {
        foreach (var value in values)
        {
            if (!T.IsFinite(value))
            {
                return false;
            }
        }

        return true;
    }
}
