using System.Runtime.CompilerServices;
using Maki.Core.Recommendations;
using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Embedding;

/// <summary>
/// A <see cref="RecommendationFilters"/> set resolved against this index's vocabularies once per
/// search, so the per-row test is integer comparisons instead of string work.
/// <see cref="Impossible"/> means a requested name isn't in the vocabulary at all — no row can
/// match, same as the SQL clause's <c>IN ()</c> would give.
/// </summary>
public sealed record FilterPlan(
    int? YearMin,
    int? YearMax,
    double? MinRating,
    int? MinChapters,
    int? MaxChapters,
    byte[]? Types,
    byte[]? Statuses,
    int[]? Genres,
    int[][]? Tags,
    byte[]? ContentRatings,
    bool Impossible,
    bool[]? CreditMask = null,
    PlannedRule[]? Rules = null,
    PlannedRule? Hidden = null,
    bool[]? Exclude = null,
    int? MinStartDay = null)
{
    public static readonly FilterPlan None = new(null, null, null, null, null, null, null, null, null, null, false);

    public bool IsEmpty =>
        !Impossible && YearMin is null && YearMax is null && MinRating is null &&
        MinChapters is null && MaxChapters is null && Types is null && Statuses is null &&
        Genres is null && Tags is null && ContentRatings is null && CreditMask is null &&
        Rules is null && Hidden is null && Exclude is null && MinStartDay is null;

    /// <summary>Narrows <see cref="CreditMask"/> to rows <paramref name="mask"/> also allows.</summary>
    public FilterPlan RestrictTo(bool[] mask)
    {
        if (CreditMask is not { } current)
        {
            return this with { CreditMask = mask };
        }

        var both = new bool[mask.Length];
        for (var i = 0; i < both.Length; i++)
        {
            both[i] = mask[i] && current[i];
        }

        return this with { CreditMask = both };
    }
}

/// <summary>A <see cref="CatalogueRule"/> resolved to this index's ids.</summary>
public sealed record PlannedRule(string Mode, PlannedTerm[] Terms);

/// <summary>
/// One resolved term: a genre id, or a sorted set of tag ids (the name's casing variants, plus its
/// subtree when asked) that count only at <paramref name="MinClass"/> or above.
/// </summary>
public readonly record struct PlannedTerm(int GenreId, int[]? TagIds, byte MinClass);

/// <summary>Series counts for one tag term at each filter level; each count includes the next.</summary>
public sealed record TermLevelCounts(int Any, int Defining, int Core);

/// <summary>
/// The per-row dump columns the filters and the hybrid scorer need, each array parallel to the
/// index's vector rows. Grouped into a record so the index's constructor stays readable as columns
/// are added; nothing here is meaningful on its own.
/// </summary>
/// <param name="Authors">
/// Interned author ids. Present so the recommender's author-match term can be answered from RAM;
/// it is a set-intersection test, so the names themselves are never needed at scan time.
/// </param>
/// <param name="Franchise">
/// Which same-work component the row belongs to (<see cref="MangaBaka.FranchiseGraph"/>), or
/// <see cref="VectorIndex.Unknown"/> for the common case of a series in no franchise. Never confuse
/// the two: component 0 is a real franchise. May be empty when the index has a deferred loader;
/// consumers read through <see cref="VectorIndex.FranchiseAt"/> in either case.
/// </param>
/// <param name="Artists">
/// Interned artist ids, sharing <paramref name="Authors"/>' vocabulary so one person matches across
/// both roles. Its own column rather than pre-unioned, because whether the credit channel counts
/// artists is a tuning question and the index is shared across every variant of a sweep.
/// </param>
/// <param name="Popularity">
/// <c>popularity_global_current</c> — a global rank where 1 is the most popular, or
/// <see cref="VectorIndex.Unknown"/>. Feeds the obscurity term.
/// </param>
/// <param name="StartDays">
/// <c>published_start_date</c> as a <see cref="DateOnly.DayNumber"/>, or <see cref="VectorIndex.Unknown"/>.
/// Optional (empty) so fixtures built without it still sort, through
/// <see cref="VectorIndex.StartDayAt"/>'s year fallback.
/// </param>
public sealed record VectorIndexColumns(
    Column<int> Years,
    Column<float> Ratings,
    Column<int> Chapters,
    Column<byte> Types,
    Column<byte> Statuses,
    PackedGenres Genres,
    JaggedInts Authors,
    JaggedInts Artists,
    Column<int> Popularity,
    PackedTags Tags,
    Column<byte> ContentRatings,
    Column<int> Franchise,
    Column<int> StartDays = default);

/// <summary>
/// The interned vocabularies behind <see cref="VectorIndexColumns"/>, so a per-row filter test is
/// integer comparisons rather than string work. Lookups are case-insensitive; the SQL clause compares
/// type and status exactly, which agrees for the lowercase values the dump holds.
/// </summary>
/// <param name="Tags">
/// Tag name → every vocabulary id carrying that name. One name can have several ids because
/// casing variants are interned separately ("Childhood love" and "Childhood Love"), and carrying
/// any one of them satisfies the name.
/// </param>
public sealed record VectorIndexVocabularies(
    IReadOnlyDictionary<string, byte> Types,
    IReadOnlyDictionary<string, byte> Statuses,
    IReadOnlyDictionary<string, int> Genres,
    IReadOnlyDictionary<string, int> Authors,
    IReadOnlyDictionary<string, int[]> Tags,
    IReadOnlyDictionary<string, byte> ContentRatings,
    IReadOnlyDictionary<string, int[]>? TagSubtrees = null);

/// <summary>
/// The behavioural vectors, quantized and row-aligned to a <see cref="VectorIndex"/>. Its own type
/// rather than more columns on <see cref="VectorIndexColumns"/> because it arrives from a separate,
/// independently installed artifact and is usually absent: a row with no vector carries scale 0,
/// which every reader treats as "no behavioural evidence" and never as a similarity of zero.
///
/// <para>
/// Its dimensionality is deliberately NOT the text index's. The two spaces answer different
/// questions and are trained by different things, so they are quantized separately and never
/// concatenated.
/// </para>
///
/// <para>
/// Stores only the rows that have a vector (about half the index), with a slot per row pointing at
/// them; a full row-aligned array spent 8 MB on rows the artifact does not cover.
/// </para>
/// </summary>
public sealed class TasteLayer
{
    private readonly Column<int> _slots;
    private readonly Column<sbyte> _data;
    private readonly Column<float> _scales;
    private readonly int _covered;

    /// <param name="slots">Per index row, the slot holding its vector, or -1 for none.</param>
    /// <param name="data">The vectors, one per slot, <paramref name="dimensions"/> wide.</param>
    /// <param name="scales">One non-zero scale per slot.</param>
    /// <param name="covered">
    /// Covered index rows when <paramref name="data"/> is shared from a standalone durable layer
    /// holding rows outside this index; defaults to <c>scales.Length</c>.
    /// </param>
    public TasteLayer(Column<int> slots, Column<sbyte> data, Column<float> scales, int dimensions, int covered = -1)
    {
        _slots = slots;
        _data = data;
        _scales = scales;
        Dimensions = dimensions;
        _covered = covered >= 0 ? covered : scales.Length;
    }

    public int Dimensions { get; }

    /// <summary>
    /// How many rows actually carry a vector. Only useful for logging, but the number is the whole
    /// argument for the channel existing, so it is worth being able to print.
    /// </summary>
    public int Covered => _covered;

    internal Column<int> Slots => _slots;

    internal Column<sbyte> Data => _data;

    internal Column<float> Scales => _scales;

    public bool Has(int row) => _slots[row] >= 0;

    /// <summary>The row's vector. Check <see cref="Has"/> first.</summary>
    public ReadOnlySpan<sbyte> VectorAt(int row) => _data.AsSpan(_slots[row] * Dimensions, Dimensions);

    /// <summary>The row's scale. Check <see cref="Has"/> first.</summary>
    public float ScaleAt(int row) => _scales[_slots[row]];

    /// <summary>Builds a layer from row-aligned vectors, where a scale of 0 marks a row with none.</summary>
    public static TasteLayer FromRows(sbyte[] data, float[] scales, int dimensions)
    {
        var slots = new int[scales.Length];
        var covered = 0;
        for (var row = 0; row < scales.Length; row++)
        {
            slots[row] = scales[row] == 0 ? -1 : covered++;
        }

        var packed = new sbyte[covered * dimensions];
        var packedScales = new float[covered];
        for (var row = 0; row < scales.Length; row++)
        {
            if (slots[row] >= 0)
            {
                data.AsSpan(row * dimensions, dimensions).CopyTo(packed.AsSpan(slots[row] * dimensions));
                packedScales[slots[row]] = scales[row];
            }
        }

        return new TasteLayer(slots, packed, packedScales, dimensions);
    }
}

/// <summary>
/// An affine map from text cosines onto the feel scale: <c>Offset + Slope * text</c>, fitted so the
/// mapped values have the mean and spread the feel cosines have over the same sample. It keeps a
/// row with no feel vector rankable in a feel-space request: what carries over is how unusually
/// close the row is in text, which is what fusion, the cosine floor and the avoid floor read.
/// </summary>
public readonly record struct SpaceMap(float Offset, float Slope)
{
    /// <summary>Rows (or row pairs) a map is measured on.</summary>
    public const int SampleSize = 1024;

    /// <summary>Below this many measurements a map says nothing and the identity stands.</summary>
    public const int MinSample = 32;

    public static SpaceMap Identity => new(0, 1);

    public float Apply(float text) => Math.Clamp(Offset + (Slope * text), -1f, 1f);

    /// <summary>Running sums for one map.</summary>
    public sealed class Builder
    {
        private int _n;
        private double _text;
        private double _textSq;
        private double _feel;
        private double _feelSq;

        public void Add(float text, float feel)
        {
            _n++;
            _text += text;
            _textSq += (double)text * text;
            _feel += feel;
            _feelSq += (double)feel * feel;
        }

        public SpaceMap Build()
        {
            if (_n < MinSample)
            {
                return Identity;
            }

            var textMean = _text / _n;
            var feelMean = _feel / _n;
            var textSd = Math.Sqrt(Math.Max(0, (_textSq / _n) - (textMean * textMean)));
            var feelSd = Math.Sqrt(Math.Max(0, (_feelSq / _n) - (feelMean * feelMean)));
            if (textSd < 1e-6)
            {
                return new SpaceMap((float)feelMean, 0);
            }

            var slope = feelSd / textSd;
            return new SpaceMap((float)(feelMean - (slope * textMean)), (float)slope);
        }
    }
}

/// <summary>
/// The whole embedding index, in memory, laid out for a linear scan: every candidate's vector
/// int8-quantized into one flat array (<see cref="EmbeddingMath.Quantize"/>) plus the handful of
/// dump columns the filters and the hybrid scorer need. Both natural-language search and the
/// library recommender cosine a query against every row, so this has to be RAM-resident — reading
/// the same BLOBs back out of SQLite per query takes seconds.
///
/// Filter semantics deliberately mirror <see cref="RecommendationFilters.BuildClause"/> (unknown
/// year/chapter counts fall out of a bounded range; genre/type/status matching is
/// case-insensitive and every selected value must be present). The two are tested against each
/// other's behaviour rather than sharing code, since one is SQL and one is a row test.
///
/// Tags are handled here too, off the packed blobs the index already carries, and it matters that
/// they are: applied to the result page instead, a tag filter can only ever *remove* rows the
/// other channels happened to rank, so asking for a tag would narrow the page rather than search
/// within that tag. Every filter has to be a per-row test before top-K or the page silently
/// truncates to whatever survived.
/// </summary>
/// <param name="data">
/// Every row's vector, 4-bit levels packed two to a byte (<see cref="EmbeddingMath.PackQuantized"/>),
/// laid out row-major at <see cref="EmbeddingMath.PackedStride"/> bytes each. Build one with
/// <see cref="FromQuantized"/> rather than by hand; <paramref name="scales"/> must already carry the
/// packing step, which is what that does.
/// </param>
public sealed class VectorIndex(
    Column<long> ids,
    Column<byte> data,
    Column<float> scales,
    int dimensions,
    VectorIndexColumns columns,
    VectorIndexVocabularies vocabularies,
    TasteLayer? taste = null,
    Func<Column<int>>? franchiseLoader = null,
    TasteLayer? feel = null)
{
    /// <summary>Sentinel for a column the dump left null (or unparseable), used by years/chapters/popularity.</summary>
    public const int Unknown = -1;

    /// <summary>
    /// Builds an index from one int8 vector per row, packing as it goes and folding the packing
    /// step into each row's scale.
    ///
    /// <para>
    /// For callers that already hold the int8 form. <see cref="VectorIndexCache"/> deliberately does
    /// not use this: it packs each row as it reads it out of SQLite, so the int8 array — 93 MB at
    /// catalogue scale — never exists at all.
    /// </para>
    /// </summary>
    public static VectorIndex FromQuantized(
        long[] ids,
        sbyte[] data,
        float[] scales,
        int dimensions,
        VectorIndexColumns columns,
        VectorIndexVocabularies vocabularies,
        TasteLayer? taste = null,
        Func<Column<int>>? franchiseLoader = null,
        TasteLayer? feel = null)
    {
        var stride = EmbeddingMath.PackedStride(dimensions);
        var packed = new byte[(long)ids.Length * stride];
        var packedScales = new float[scales.Length];
        for (var row = 0; row < ids.Length; row++)
        {
            var step = EmbeddingMath.PackQuantized(
                data.AsSpan(row * dimensions, dimensions),
                packed.AsSpan(row * stride, stride));
            packedScales[row] = scales[row] * step;
        }

        return new VectorIndex(
            ids, packed, packedScales, dimensions, columns, vocabularies, taste, franchiseLoader, feel);
    }

    // Null when the ids are sorted, which is how the cache builds them: a binary search over the id
    // array then replaces a 128k-entry dictionary.
    private readonly Dictionary<long, int>? _rowById = IsSorted(ids) ? null : BuildRowMap(ids);
    private readonly Column<int> _preloadedFranchises = columns.Franchise.Length == ids.Length ? columns.Franchise : default;
    private readonly Lazy<Column<int>> _franchises = new(() => franchiseLoader?.Invoke() ?? columns.Franchise);

    public int Count => ids.Length;

    /// <summary>True when the vectors are read from a mapped snapshot.</summary>
    internal bool IsMapped => data.IsMapped;

    /// <summary>Dump file stamp this index was built against, or default for synthetic in-memory indices.</summary>
    internal (long Ticks, long Length) DumpStamp { get; set; }

    internal VectorIndexVocabularies Vocabularies => vocabularies;

    /// <summary>
    /// A heap copy whose text vectors, and the behavioural ones when <paramref name="includeTaste"/>,
    /// are rounded onto the grid a <paramref name="bits"/>-wide element would have, for
    /// distribution/eval-reco-labels.cs --quant: it prices a narrower stored vector without
    /// re-embedding. Rows wide enough to be packed are already 4-bit, so only narrower ones apply.
    ///
    /// <para>
    /// This is the exact loss packing at that width would cause, not an approximation of it. A
    /// packed element is a level index n, and scoring it means n times the step; writing n times the
    /// step back as int8 and leaving the row's scale alone gives the identical dot product, since the
    /// step factors out of the sum. The step is kept a whole number so the value is exactly
    /// representable, which costs one level of range (±126 rather than ±127 at four bits) and makes
    /// this very slightly pessimistic rather than optimistic.
    /// </para>
    /// </summary>
    internal VectorIndex Requantized(
        int bits, bool includeTaste, out (long Total, long Changed) text, out (long Total, long Changed) behavioural)
    {
        if (EmbeddingMath.ShouldPack(dimensions))
        {
            throw new InvalidOperationException($"{dimensions}-dim rows are already stored as 4-bit levels");
        }

        var rows = new sbyte[(long)Count * dimensions];
        for (var row = 0; row < Count; row++)
        {
            UnpackRow(row, rows.AsSpan(row * dimensions, dimensions));
        }

        text = Requantize(rows, bits);
        behavioural = (0, 0);
        var layer = taste;
        if (includeTaste && taste is not null)
        {
            var vectors = taste.Data.Span.ToArray();
            behavioural = Requantize(vectors, bits);
            layer = new TasteLayer(taste.Slots, vectors, taste.Scales, taste.Dimensions, taste.Covered);
        }

        return FromQuantized(
            ids.Span.ToArray(), rows, scales.Span.ToArray(), dimensions, columns, vocabularies, layer,
            SharedFranchises);
    }

    private static (long Total, long Changed) Requantize(sbyte[] values, int bits)
    {
        var levels = (1 << (bits - 1)) - 1;
        var step = 127 / levels;
        long changed = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var level = Math.Clamp((int)MathF.Round(values[i] / (float)step), -levels, levels);
            var rounded = (sbyte)(level * step);
            if (rounded != values[i])
            {
                changed++;
            }

            values[i] = rounded;
        }

        return (values.LongLength, changed);
    }

    /// <summary>True when the author name map is read from a mapped snapshot.</summary>
    internal bool AuthorsMapped => vocabularies.Authors is NameMap { IsMapped: true };

    /// <summary>True when the franchise column is read from a mapped snapshot.</summary>
    internal bool FranchisesMapped => _preloadedFranchises.IsMapped;

    /// <summary>
    /// This index's franchise components, for an index over the same rows: one load serves both,
    /// including one already in flight.
    /// </summary>
    internal Func<Column<int>> SharedFranchises
    {
        get
        {
            if (_preloadedFranchises.Length > 0)
            {
                var preloaded = _preloadedFranchises;
                return () => preloaded;
            }

            var franchises = _franchises;
            return () => franchises.Value;
        }
    }

    public int Dimensions => dimensions;

    public long IdAt(int row) => ids[row];

    public double RatingAt(int row) => columns.Ratings[row];

    /// <summary>The row's popularity rank (1 = most popular), or <see cref="Unknown"/>.</summary>
    public int PopularityAt(int row) => columns.Popularity[row];

    /// <summary>The row's release year, or <see cref="Unknown"/>. Feeds the browse orderings.</summary>
    public int YearAt(int row) => columns.Years[row];

    /// <summary>
    /// The row's first publication date as a <see cref="DateOnly.DayNumber"/>, falling back to
    /// January 1st of <see cref="YearAt"/> when the dump has no date, or <see cref="Unknown"/>.
    /// May be in the future: the dump lists announced titles.
    /// </summary>
    public int StartDayAt(int row)
    {
        if (columns.StartDays.Length > 0 && columns.StartDays[row] != Unknown)
        {
            return columns.StartDays[row];
        }

        var year = columns.Years[row];
        return year is >= 1 and <= 9999 ? new DateOnly(year, 1, 1).DayNumber : Unknown;
    }

    /// <summary>The row's interned type id (manga, manhwa, ...), from <see cref="TypeCount"/> values.</summary>
    public byte TypeAt(int row) => columns.Types[row];

    /// <summary>The row's interned publication status id (releasing, completed, ...).</summary>
    public byte StatusAt(int row) => columns.Statuses[row];

    /// <summary>The row's chapter count, or <see cref="Unknown"/> when absent.</summary>
    public int ChaptersAt(int row) => columns.Chapters[row];

    /// <summary>How many distinct types the index interns; type ids run below it.</summary>
    public int TypeCount => vocabularies.Types.Count == 0 ? 0 : vocabularies.Types.Values.Max() + 1;

    /// <summary>The row's interned genre ids; resolve names through <see cref="TryGetGenreId"/>.</summary>
    public GenreSlice GenresAt(int row) => columns.Genres[row];

    /// <summary>The row's interned author ids — resolve names through <see cref="TryGetAuthorId"/>.</summary>
    public ReadOnlySpan<int> AuthorsAt(int row) => columns.Authors[row];

    /// <summary>The row's interned artist ids, from the same vocabulary as its authors.</summary>
    public ReadOnlySpan<int> ArtistsAt(int row) => columns.Artists[row];

    /// <summary>The row's packed tags (<see cref="TagMath"/>), empty when it has none.</summary>
    public TagSlice TagsAt(int row) => columns.Tags[row];

    /// <summary>
    /// The row's same-work component, or <see cref="Unknown"/> when it is in no franchise. Shared by
    /// the ranker's collapse and the eval's franchise metric, so the number that measures the
    /// problem cannot drift from the code that fixes it. A deferred graph is built once on first
    /// access, including when multiple callers arrive together. Ordinary search never needs it, and
    /// neither does the ranker on its default settings, since both franchise-suppression knobs ship
    /// disabled; what does reach it is <c>RecommendationService</c>, which reads the component per
    /// pick to space a franchise out on the surfaces rather than to drop anything.
    /// </summary>
    public int FranchiseAt(int row) => _preloadedFranchises.Length > 0 ? _preloadedFranchises[row] : _franchises.Value[row];

    public bool TryGetRow(long id, out int row)
    {
        if (_rowById is not null)
        {
            return _rowById.TryGetValue(id, out row);
        }

        row = ids.Span.BinarySearch(id);
        return row >= 0;
    }

    public bool TryGetGenreId(string name, out int id) => vocabularies.Genres.TryGetValue(name, out id);

    public bool TryGetTypeId(string name, out byte id) => vocabularies.Types.TryGetValue(name, out id);

    public bool TryGetAuthorId(string name, out int id) => vocabularies.Authors.TryGetValue(name, out id);

    /// <summary>
    /// Every vocabulary id carrying this tag name. Several, because casing variants are interned
    /// separately; a row carrying any one of them carries the name.
    /// </summary>
    public bool TryGetTagIds(string name, out IReadOnlyList<int> ids)
    {
        var found = vocabularies.Tags.TryGetValue(name, out var tagIds);
        ids = tagIds ?? [];
        return found;
    }

    /// <summary>Every interned genre name with its id.</summary>
    public IReadOnlyDictionary<string, int> GenreVocabulary => vocabularies.Genres;

    /// <summary>Every interned tag name with the ids of its casing variants.</summary>
    public IReadOnlyDictionary<string, int[]> TagVocabulary => vocabularies.Tags;

    /// <summary>Every interned type name with its id.</summary>
    public IReadOnlyDictionary<string, byte> TypeVocabulary => vocabularies.Types;

    /// <summary>Every interned publication status name with its id.</summary>
    public IReadOnlyDictionary<string, byte> StatusVocabulary => vocabularies.Statuses;

    /// <summary>
    /// Cosine of one row against a query packed by <see cref="EmbeddingMath.QuantizeQuery"/>.
    /// Exposed so a caller that scores rows itself (the recommender's hybrid pass) can reuse the
    /// index's vectors without a second copy of the quantization details.
    /// </summary>
    public float CosineAt(int row, ReadOnlySpan<sbyte> query, float queryScale)
    {
        Span<sbyte> unpacked = stackalloc sbyte[dimensions];
        UnpackRow(row, unpacked);
        return EmbeddingMath.QuantizedDot(query, queryScale, unpacked, scales[row]);
    }

    /// <summary>
    /// This row's levels, expanded. For a caller dotting ONE row against several queries — which is
    /// what a multi-seed scan does — unpacking once here and calling
    /// <see cref="EmbeddingMath.QuantizedDot"/> per query is the difference between one expansion
    /// per row and one per row per query: at 48 seed queries over a 126k-row index, 126 thousand
    /// against six million.
    /// </summary>
    public void UnpackRow(int row, Span<sbyte> dest) =>
        EmbeddingMath.UnpackQuantized(PackedRow(row), dest);

    /// <summary>This row's quantization scale, for a caller that unpacked the row itself.</summary>
    public float ScaleAt(int row) => scales[row];

    /// <summary>
    /// Cosine between two indexed rows, straight off the packed bytes. This is the similarity MMR
    /// diversifies on; doing it here keeps the candidates quantized instead of materializing a
    /// float vector per pool entry.
    /// </summary>
    public float CosineBetween(int rowA, int rowB)
    {
        Span<sbyte> a = stackalloc sbyte[dimensions];
        Span<sbyte> b = stackalloc sbyte[dimensions];
        UnpackRow(rowA, a);
        UnpackRow(rowB, b);
        return EmbeddingMath.QuantizedDot(a, scales[rowA], b, scales[rowB]);
    }

    internal ReadOnlySpan<byte> PackedRow(int row) =>
        data.AsSpan(row * EmbeddingMath.PackedStride(dimensions), EmbeddingMath.PackedStride(dimensions));

    /// <summary>
    /// The behavioural vectors, row-aligned to this index, or null when no artifact is installed.
    /// Absent is the normal state and must cost a candidate nothing.
    /// </summary>
    public TasteLayer? Taste => taste;

    /// <summary>True when this row has a behavioural vector at all.</summary>
    public bool HasTasteAt(int row) => taste is not null && taste.Has(row);

    /// <summary>
    /// Cosine of one row's BEHAVIOURAL vector against a taste query, or 0 when either side has no
    /// vector. Zero means "no evidence", the same contract <c>RecoGraphScorer</c> has, and the
    /// scorer must not be able to tell it apart from a genuine zero similarity.
    /// </summary>
    public float TasteCosineAt(int row, ReadOnlySpan<sbyte> query, float queryScale)
    {
        if (taste is null || !taste.Has(row))
        {
            return 0;
        }

        return EmbeddingMath.QuantizedDot(query, queryScale, taste.VectorAt(row), taste.ScaleAt(row));
    }

    /// <summary>
    /// The row's TEXT vector as floats, dequantized. The counterpart to
    /// <see cref="TasteVectorAt"/> for the other space, and here for the same reason: a caller
    /// building a centroid to hand back to <see cref="Search"/> needs the vectors themselves, not
    /// just cosines against them.
    /// <para>
    /// Always present — every indexed row has a text vector, which is what put it in the index.
    /// </para>
    /// </summary>
    public float[] VectorAt(int row)
    {
        Span<sbyte> unpacked = stackalloc sbyte[dimensions];
        UnpackRow(row, unpacked);
        var vec = new float[dimensions];
        for (var d = 0; d < dimensions; d++)
        {
            vec[d] = unpacked[d] * scales[row];
        }

        return vec;
    }

    /// <summary>
    /// Cosine between two rows' BEHAVIOURAL vectors, or 0 when either lacks one. Zero is "no
    /// evidence", never a genuine dissimilarity — the same contract <see cref="TasteCosineAt"/>
    /// has, and callers must treat an absent channel as absent rather than as disagreement.
    /// </summary>
    public float TasteCosineBetween(int rowA, int rowB)
    {
        if (taste is null || !taste.Has(rowA) || !taste.Has(rowB))
        {
            return 0;
        }

        return EmbeddingMath.QuantizedDot(
            taste.VectorAt(rowA), taste.ScaleAt(rowA), taste.VectorAt(rowB), taste.ScaleAt(rowB));
    }

    /// <summary>The row's behavioural vector as floats, for building a seed centroid. Null if absent.</summary>
    public float[]? TasteVectorAt(int row)
    {
        if (taste is null || !taste.Has(row))
        {
            return null;
        }

        var vec = new float[taste.Dimensions];
        var levels = taste.VectorAt(row);
        var scale = taste.ScaleAt(row);
        for (var d = 0; d < taste.Dimensions; d++)
        {
            vec[d] = levels[d] * scale;
        }

        return vec;
    }

    /// <summary>
    /// Optional recommendation-only contrastive feel vectors, row-aligned to this index, or null when
    /// no feel-vectors.db artifact is installed. Search never reads this layer.
    /// </summary>
    public TasteLayer? Feel => feel;

    /// <summary>True when this row has a recommendation-only feel vector.</summary>
    public bool HasFeelAt(int row) => feel is not null && feel.Has(row);

    /// <summary>Cosine of one row's feel vector against a query, or 0 when absent.</summary>
    public float FeelCosineAt(int row, ReadOnlySpan<sbyte> query, float queryScale)
    {
        if (feel is null || !feel.Has(row))
        {
            return 0;
        }

        return EmbeddingMath.QuantizedDot(query, queryScale, feel.VectorAt(row), feel.ScaleAt(row));
    }

    /// <summary>
    /// Cosine between two rows in the feel space. When either row has no feel vector, their text
    /// cosine mapped onto the feel scale (<see cref="TextToFeelPairMap"/>), so one MMR pass never
    /// compares numbers from two spaces.
    /// </summary>
    public float FeelCosineBetween(int rowA, int rowB)
    {
        if (feel is null)
        {
            return CosineBetween(rowA, rowB);
        }

        if (!feel.Has(rowA) || !feel.Has(rowB))
        {
            return TextToFeelPairMap.Apply(CosineBetween(rowA, rowB));
        }

        return EmbeddingMath.QuantizedDot(
            feel.VectorAt(rowA), feel.ScaleAt(rowA), feel.VectorAt(rowB), feel.ScaleAt(rowB));
    }

    /// <summary>True when the feel layer is loaded and every row carries a vector.</summary>
    public bool FeelCoversEveryRow => feel is not null && feel.Covered >= ids.Length;

    // Boxed so a concurrent reader never sees a half-written struct; a race measures twice, harmlessly.
    private StrongBox<SpaceMap>? _textToFeelPairs;

    /// <summary>
    /// Maps a text cosine between two single titles onto the feel scale by matching mean and spread
    /// over a fixed sample of row pairs that have both vectors. Identity when the layer is absent or
    /// the sample is too small to say anything. Computed once per index.
    /// </summary>
    public SpaceMap TextToFeelPairMap =>
        LazyInitializer.EnsureInitialized(ref _textToFeelPairs, () => new StrongBox<SpaceMap>(MeasurePairMap())).Value;

    /// <summary>
    /// Up to <paramref name="max"/> rows that carry a feel vector, spread evenly over the index.
    /// Deterministic, so two requests on one index measure the same rows.
    /// </summary>
    public int[] FeelSampleRows(int max)
    {
        if (feel is null || max <= 0)
        {
            return [];
        }

        var step = Math.Max(1, ids.Length / max);
        var rows = new List<int>(Math.Min(max, ids.Length));
        for (var row = 0; row < ids.Length && rows.Count < max; row += step)
        {
            if (feel.Has(row))
            {
                rows.Add(row);
            }
        }

        return [.. rows];
    }

    private SpaceMap MeasurePairMap()
    {
        var sample = FeelSampleRows(SpaceMap.SampleSize);
        if (sample.Length < SpaceMap.MinSample)
        {
            return SpaceMap.Identity;
        }

        var stats = new SpaceMap.Builder();
        var half = sample.Length / 2;
        for (var i = 0; i < sample.Length; i++)
        {
            // Rows half the sample apart, so a pair is two unrelated titles rather than neighbours
            // in id order.
            var a = sample[i];
            var b = sample[(i + half) % sample.Length];
            if (a == b)
            {
                continue;
            }

            var feelCosine = EmbeddingMath.QuantizedDot(feel!.VectorAt(a), feel.ScaleAt(a), feel.VectorAt(b), feel.ScaleAt(b));
            stats.Add(CosineBetween(a, b), feelCosine);
        }

        return stats.Build();
    }

    /// <summary>The row's feel vector as floats, or null if absent.</summary>
    public float[]? FeelVectorAt(int row)
    {
        if (feel is null || !feel.Has(row))
        {
            return null;
        }

        var vec = new float[feel.Dimensions];
        var levels = feel.VectorAt(row);
        var scale = feel.ScaleAt(row);
        for (var d = 0; d < feel.Dimensions; d++)
        {
            vec[d] = levels[d] * scale;
        }

        return vec;
    }

    /// <summary>Resolves filter names to this index's ids. Cheap; call once per search.</summary>
    public FilterPlan Plan(RecommendationFilters? filters)
    {
        if (filters is null || ReferenceEquals(filters, RecommendationFilters.None))
        {
            return FilterPlan.None;
        }

        var impossible = false;

        byte[]? ResolveBytes(
            IReadOnlyList<string>? names, IReadOnlyDictionary<string, byte> vocab, bool emptyMatchesNothing = false)
        {
            if (names is null || (names.Count == 0 && !emptyMatchesNothing))
            {
                return null;
            }

            var resolved = names.Where(vocab.ContainsKey).Select(n => vocab[n]).Distinct().ToArray();
            // An IN-list of names none of which exist can still match nothing, but one that
            // resolves partially is fine — IN is a disjunction.
            impossible |= resolved.Length == 0;
            return resolved;
        }

        int[]? resolvedGenres = null;
        if (filters.Genres is { Count: > 0 } wanted)
        {
            resolvedGenres = new int[wanted.Count];
            for (var i = 0; i < wanted.Count; i++)
            {
                // Genres are ANDed, so a single unknown name means nothing can match.
                if (!vocabularies.Genres.TryGetValue(wanted[i], out var id))
                {
                    impossible = true;
                    break;
                }

                resolvedGenres[i] = id;
            }
        }

        List<PlannedRule>? rules = null;
        foreach (var rule in filters.Rules ?? [])
        {
            if (PlanRule(rule.Mode, rule.Terms, ref impossible) is { } planned)
            {
                (rules ??= []).Add(planned);
            }
        }

        var hidden = filters.Hidden is { Count: > 0 } hiddenTerms
            ? PlanRule(CatalogueRules.None, hiddenTerms, ref impossible)
            : null;

        int[][]? resolvedTags = null;
        if (filters.Tags is { Count: > 0 } wantedTags)
        {
            resolvedTags = new int[wantedTags.Count][];
            for (var i = 0; i < wantedTags.Count; i++)
            {
                // Tags are ANDed like genres, so an unknown name means nothing can match. Each
                // name resolves to the set of ids sharing it; carrying any one of them satisfies it.
                if (!vocabularies.Tags.TryGetValue(wantedTags[i], out var ids) || ids.Length == 0)
                {
                    impossible = true;
                    break;
                }

                resolvedTags[i] = ids;
            }
        }

        return new FilterPlan(
            filters.YearMin,
            filters.YearMax,
            filters.MinRating,
            filters.MinChapters,
            filters.MaxChapters,
            ResolveBytes(filters.Types, vocabularies.Types),
            ResolveBytes(filters.Statuses, vocabularies.Statuses),
            resolvedGenres,
            resolvedTags,
            // A ceiling-resolved rating list is never empty, so an empty one here means something
            // upstream dropped every rating; matching nothing is the only safe reading of that.
            ResolveBytes(
                ContentRating.CoversAll(filters.ContentRatings) ? null : filters.ContentRatings,
                vocabularies.ContentRatings, emptyMatchesNothing: true),
            impossible || filters.CreditIds is { Count: 0 },
            CreditMask: filters.CreditIds is { Count: > 0 } creditIds ? BuildRowMask(creditIds.ToArray()) : null,
            Rules: rules?.ToArray(),
            Hidden: hidden);
    }

    /// <summary>
    /// Resolves one rule. A name the index does not know cannot be carried by any row, so it sinks
    /// an "all" rule, drops out of "any" and "none", and an "any" left with nothing is impossible.
    /// Null means the rule constrains nothing.
    /// </summary>
    private PlannedRule? PlanRule(string mode, IReadOnlyList<CatalogueTerm> terms, ref bool impossible)
    {
        var planned = new List<PlannedTerm>(terms.Count);
        foreach (var term in terms)
        {
            if (ResolveTerm(term) is { } resolved)
            {
                planned.Add(resolved);
            }
            else if (mode == CatalogueRules.All)
            {
                impossible = true;
                return null;
            }
        }

        if (planned.Count == 0)
        {
            impossible |= mode == CatalogueRules.Any;
            return null;
        }

        return new PlannedRule(mode, planned.ToArray());
    }

    private PlannedTerm? ResolveTerm(CatalogueTerm term)
    {
        if (term.Kind == CatalogueRules.Genre)
        {
            return vocabularies.Genres.TryGetValue(term.Name, out var genre)
                ? new PlannedTerm(genre, null, 0)
                : null;
        }

        int[]? ids = null;
        if (term.Subtags && vocabularies.TagSubtrees?.TryGetValue(term.Name, out var subtree) == true)
        {
            ids = subtree;
        }
        else if (vocabularies.Tags.TryGetValue(term.Name, out var named))
        {
            ids = [.. named];
            Array.Sort(ids);
        }

        return ids is { Length: > 0 }
            ? new PlannedTerm(-1, ids, MinClassOf(term))
            : null;
    }

    /// <summary>The weight class a tag term needs on a row: its level, or any class at all.</summary>
    internal static byte MinClassOf(CatalogueTerm term) => CatalogueRules.LevelOf(term) switch
    {
        CatalogueRules.Core => TagMath.Core,
        CatalogueRules.Defining => TagMath.Defining,
        _ => TagMath.Unweighted,
    };

    /// <summary>
    /// How many indexed series carry a tag term at each level, for the filter's tag page: any
    /// mention (ungraded included), defining or core, and core. The term's own level is ignored;
    /// its subtags setting is not. <paramref name="within"/> limits the tally to rows a reader may
    /// see (content ceiling, never-show list). Null when the name is unknown here.
    /// </summary>
    public TermLevelCounts? LevelCounts(CatalogueTerm term, FilterPlan? within = null)
    {
        if (term.Kind != CatalogueRules.Tag || ResolveTerm(term with { Level = null, Central = false })?.TagIds is not { } ids)
        {
            return null;
        }

        int any = 0, defining = 0, core = 0;
        for (var row = 0; row < Count; row++)
        {
            var best = TagMath.MaxClassOf(columns.Tags[row], ids);
            if (best < 0 || (within is { } plan && !Matches(row, plan)))
            {
                continue;
            }

            any++;
            if (best >= TagMath.Defining)
            {
                defining++;
            }

            if (best >= TagMath.Core)
            {
                core++;
            }
        }

        return new TermLevelCounts(any, defining, core);
    }

    private bool Passes(int row, PlannedRule rule)
    {
        var genres = columns.Genres[row];
        var blob = columns.Tags[row];
        foreach (var term in rule.Terms)
        {
            var held = term.TagIds is { } tagIds
                ? TagMath.ContainsAny(blob, tagIds, term.MinClass)
                : genres.IndexOf(term.GenreId) >= 0;
            switch (rule.Mode)
            {
                case CatalogueRules.All when !held:
                case CatalogueRules.None when held:
                    return false;
                case CatalogueRules.Any when held:
                    return true;
            }
        }

        return rule.Mode != CatalogueRules.Any;
    }

    /// <summary>
    /// Whether a series this index does not hold carries a never-show term, judged on its own genres
    /// and tags from the dump. Terms resolve through this index's vocabularies, so a subtag or
    /// central-only term means what it means on a row; a tag name the index does not know still
    /// hides by name.
    /// </summary>
    public bool IsHidden(
        IReadOnlyList<CatalogueTerm> hidden, IReadOnlyCollection<string> genres,
        IReadOnlyList<(int Id, string Name, byte Class)> tags)
    {
        foreach (var term in hidden)
        {
            if (term.Kind == CatalogueRules.Genre)
            {
                if (genres.Contains(term.Name, StringComparer.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            var ids = ResolveTerm(term)?.TagIds;
            var minClass = MinClassOf(term);
            if (tags.Any(t => t.Class >= minClass &&
                    ((ids is not null && Array.BinarySearch(ids, t.Id) >= 0) ||
                     string.Equals(t.Name, term.Name, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds a per-row allow mask from a set of MangaBaka ids, for
    /// <see cref="FilterPlan.CreditMask"/>. Ids this index does not carry are simply absent from
    /// the mask, which is the right answer: an unrated or novel series is not searchable here
    /// whether or not its author matched.
    /// </summary>
    public bool[] BuildRowMask(ReadOnlySpan<long> ids)
    {
        var mask = new bool[Count];
        foreach (var id in ids)
        {
            if (TryGetRow(id, out var row))
            {
                mask[row] = true;
            }
        }

        return mask;
    }

    public bool Matches(int row, FilterPlan plan)
    {
        if (plan.Impossible)
        {
            return false;
        }

        // First, and an array index rather than a set probe: this runs inside the parallel scan
        // over every row, twice per search, so it is the one filter test worth making branch-cheap.
        if (plan.CreditMask is { } credits && !credits[row])
        {
            return false;
        }

        if (plan.Exclude is { } excluded && excluded[row])
        {
            return false;
        }

        if (plan.MinStartDay is int since && StartDayAt(row) is var day && (day == Unknown || day < since))
        {
            return false;
        }

        if (plan.YearMin is int ymin && (columns.Years[row] == Unknown || columns.Years[row] < ymin))
        {
            return false;
        }

        if (plan.YearMax is int ymax && (columns.Years[row] == Unknown || columns.Years[row] > ymax))
        {
            return false;
        }

        if (plan.MinRating is double mr && columns.Ratings[row] < mr)
        {
            return false;
        }

        if (plan.MinChapters is int cmin && (columns.Chapters[row] == Unknown || columns.Chapters[row] < cmin))
        {
            return false;
        }

        if (plan.MaxChapters is int cmax && (columns.Chapters[row] == Unknown || columns.Chapters[row] > cmax))
        {
            return false;
        }

        if (plan.Types is { } wantTypes && Array.IndexOf(wantTypes, columns.Types[row]) < 0)
        {
            return false;
        }

        if (plan.Statuses is { } wantStatuses && Array.IndexOf(wantStatuses, columns.Statuses[row]) < 0)
        {
            return false;
        }

        if (plan.Genres is { } wantGenres)
        {
            var rowGenres = columns.Genres[row];
            foreach (var g in wantGenres)
            {
                if (rowGenres.IndexOf(g) < 0)
                {
                    return false;
                }
            }
        }

        if (plan.Tags is { } wantTags && !TagMath.ContainsAll(columns.Tags[row], wantTags))
        {
            return false;
        }

        if (plan.ContentRatings is { } wantRatings && Array.IndexOf(wantRatings, columns.ContentRatings[row]) < 0)
        {
            return false;
        }

        if (plan.Rules is { } rules)
        {
            foreach (var rule in rules)
            {
                if (!Passes(row, rule))
                {
                    return false;
                }
            }
        }

        return plan.Hidden is not { } hidden || Passes(row, hidden);
    }

    /// <summary>
    /// The <paramref name="take"/> rows whose vectors are closest to <paramref name="query"/>
    /// (which must be unit-normalized), highest cosine first, skipping rows the plan rejects.
    /// </summary>
    public IReadOnlyList<(int Row, float Cosine)> Search(
        float[] query, FilterPlan plan, int take, CancellationToken ct = default)
    {
        if (Count == 0 || take <= 0 || query.Length != dimensions || plan.Impossible)
        {
            return [];
        }

        var packedQuery = EmbeddingMath.QuantizeQuery(query, out var queryScale);
        var wideQuery = new short[dimensions];
        EmbeddingMath.WidenSbytesToShorts(packedQuery, wideQuery);

        // Chunked SOH scan + bounded min-heap: keeps per-search working memory at 16 KB off the
        // LOH instead of three catalogue-sized (~1.5 MB) arrays per concurrent query.
        const int chunkRows = 4096;
        var heap = new TopRowHeap<float>(Math.Min(take, Count));
        var parallelOpts = new ParallelOptions { CancellationToken = ct };
        var chunk = SohPools.Floats.Rent(chunkRows);
        try
        {
            for (var chunkStart = 0; chunkStart < Count; chunkStart += chunkRows)
            {
                var chunkLen = Math.Min(chunkRows, Count - chunkStart);
                var blockCount = (chunkLen + 63) >> 6;
                Parallel.For(0, blockCount, parallelOpts, b =>
                {
                    var localStart = b << 6;
                    var blockLen = Math.Min(64, chunkLen - localStart);
                    Span<sbyte> unpacked = stackalloc sbyte[dimensions];
                    var wideSpan = wideQuery.AsSpan();
                    for (var i = 0; i < blockLen; i++)
                    {
                        var localRow = localStart + i;
                        var row = chunkStart + localRow;
                        if (Matches(row, plan))
                        {
                            UnpackRow(row, unpacked);
                            chunk[localRow] = EmbeddingMath.QuantizedDotShortSbyte(wideSpan, queryScale, unpacked, scales[row]);
                        }
                        else
                        {
                            chunk[localRow] = float.NegativeInfinity;
                        }
                    }
                });

                for (var localRow = 0; localRow < chunkLen; localRow++)
                {
                    var score = chunk[localRow];
                    if (!float.IsNegativeInfinity(score))
                    {
                        heap.Offer(score, chunkStart + localRow);
                    }
                }
            }

            return heap.DrainPairsDescending();
        }
        finally
        {
            SohPools.Floats.Return(chunk);
        }
    }

    internal static bool IsSorted(Column<long> ids) => IsSorted(ids.Span);

    internal static bool IsSorted(ReadOnlySpan<long> ids)
    {
        for (var i = 1; i < ids.Length; i++)
        {
            if (ids[i] <= ids[i - 1])
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<long, int> BuildRowMap(Column<long> ids)
    {
        var map = new Dictionary<long, int>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            map[ids[i]] = i;
        }

        return map;
    }
}
