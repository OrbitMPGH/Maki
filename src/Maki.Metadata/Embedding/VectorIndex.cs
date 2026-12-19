using System.Runtime.CompilerServices;
using Maki.Core.Recommendations;
using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Embedding;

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

    public FilterPlan RestrictTo(bool[] mask)
    {
        if (CreditMask is not { } current)
        {
            return this with { CreditMask = mask };
        }

        var both = new bool[mask.Length];
        for (var i = 0; i < both.Length; i++) both[i] = mask[i] && current[i];

        return this with { CreditMask = both };
    }
}

public sealed record PlannedRule(string Mode, PlannedTerm[] Terms);
public readonly record struct PlannedTerm(int GenreId, int[]? TagIds, byte MinClass);
public sealed record TermLevelCounts(int Any, int Defining, int Core);

public sealed record VectorIndexColumns(
    Column<int> Years,
    Column<float> Ratings,
    Column<int> Chapters,
    Column<byte> Types,
    Column<byte> Statuses,
    JaggedInts Genres,
    JaggedInts Authors,
    JaggedInts Artists,
    Column<int> Popularity,
    PackedTags Tags,
    Column<byte> ContentRatings,
    Column<int> Franchise,
    Column<int> StartDays = default);

public sealed record VectorIndexVocabularies(
    IReadOnlyDictionary<string, byte> Types,
    IReadOnlyDictionary<string, byte> Statuses,
    IReadOnlyDictionary<string, int> Genres,
    IReadOnlyDictionary<string, int> Authors,
    IReadOnlyDictionary<string, int[]> Tags,
    IReadOnlyDictionary<string, byte> ContentRatings,
    IReadOnlyDictionary<string, int[]>? TagSubtrees = null);

public sealed class TasteLayer
{
    private readonly Column<int> _slots;
    private readonly Column<sbyte> _data;
    private readonly Column<float> _scales;

    public TasteLayer(Column<int> slots, Column<sbyte> data, Column<float> scales, int dimensions)
    {
        _slots = slots;
        _data = data;
        _scales = scales;
        Dimensions = dimensions;
    }

    public int Dimensions { get; }
    public int Covered => _scales.Length;
    internal Column<int> Slots => _slots;
    internal Column<sbyte> Data => _data;
    internal Column<float> Scales => _scales;
    public bool Has(int row) => _slots[row] >= 0;
    public ReadOnlySpan<sbyte> VectorAt(int row) => _data.AsSpan(_slots[row] * Dimensions, Dimensions);
    public float ScaleAt(int row) => _scales[_slots[row]];

    public static TasteLayer FromRows(sbyte[] data, float[] scales, int dimensions)
    {
        var slots = new int[scales.Length];
        var covered = 0;
        for (var row = 0; row < scales.Length; row++) slots[row] = scales[row] == 0 ? -1 : covered++;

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

public readonly record struct SpaceMap(float Offset, float Slope)
{
    public const int SampleSize = 1024;
    public const int MinSample = 32;
    public static SpaceMap Identity => new(0, 1);
    public float Apply(float text) => Math.Clamp(Offset + (Slope * text), -1f, 1f);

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
            if (_n < MinSample) return Identity;
            var textMean = _text / _n;
            var feelMean = _feel / _n;
            var textSd = Math.Sqrt(Math.Max(0, (_textSq / _n) - (textMean * textMean)));
            var feelSd = Math.Sqrt(Math.Max(0, (_feelSq / _n) - (feelMean * feelMean)));
            if (textSd < 1e-6) return new SpaceMap((float)feelMean, 0);
            var slope = feelSd / textSd;
            return new SpaceMap((float)(feelMean - (slope * textMean)), (float)slope);
        }
    }
}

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
    public const int Unknown = -1;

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
    internal bool IsMapped => data.IsMapped;
    internal (long Ticks, long Length) DumpStamp { get; set; }
    internal VectorIndexVocabularies Vocabularies => vocabularies;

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
            layer = new TasteLayer(taste.Slots, vectors, taste.Scales, taste.Dimensions);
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
            if (rounded != values[i]) changed++;

            values[i] = rounded;
        }

        return (values.LongLength, changed);
    }

    internal bool AuthorsMapped => vocabularies.Authors is NameMap { IsMapped: true };
    internal bool FranchisesMapped => _preloadedFranchises.IsMapped;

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
    public int PopularityAt(int row) => columns.Popularity[row];
    public int YearAt(int row) => columns.Years[row];

    public int StartDayAt(int row)
    {
        if (columns.StartDays.Length > 0 && columns.StartDays[row] != Unknown) return columns.StartDays[row];
        var year = columns.Years[row];
        return year is >= 1 and <= 9999 ? new DateOnly(year, 1, 1).DayNumber : Unknown;
    }

    public byte TypeAt(int row) => columns.Types[row];
    public int TypeCount => vocabularies.Types.Count == 0 ? 0 : vocabularies.Types.Values.Max() + 1;
    public ReadOnlySpan<int> GenresAt(int row) => columns.Genres[row];
    public ReadOnlySpan<int> AuthorsAt(int row) => columns.Authors[row];
    public ReadOnlySpan<int> ArtistsAt(int row) => columns.Artists[row];
    public ReadOnlySpan<byte> TagsAt(int row) => columns.Tags[row];
    public int FranchiseAt(int row) => _preloadedFranchises.Length > 0 ? _preloadedFranchises[row] : _franchises.Value[row];

    public bool TryGetRow(long id, out int row)
    {
        if (_rowById is not null) return _rowById.TryGetValue(id, out row);
        row = ids.Span.BinarySearch(id);
        return row >= 0;
    }

    public bool TryGetGenreId(string name, out int id) => vocabularies.Genres.TryGetValue(name, out id);
    public bool TryGetTypeId(string name, out byte id) => vocabularies.Types.TryGetValue(name, out id);
    public bool TryGetAuthorId(string name, out int id) => vocabularies.Authors.TryGetValue(name, out id);

    public bool TryGetTagIds(string name, out IReadOnlyList<int> ids)
    {
        var found = vocabularies.Tags.TryGetValue(name, out var tagIds);
        ids = tagIds ?? [];
        return found;
    }

    public IReadOnlyDictionary<string, int> GenreVocabulary => vocabularies.Genres;
    public IReadOnlyDictionary<string, int[]> TagVocabulary => vocabularies.Tags;

    public float CosineAt(int row, ReadOnlySpan<sbyte> query, float queryScale)
    {
        Span<sbyte> unpacked = stackalloc sbyte[dimensions];
        UnpackRow(row, unpacked);
        return EmbeddingMath.QuantizedDot(query, queryScale, unpacked, scales[row]);
    }

    public void UnpackRow(int row, Span<sbyte> dest) =>
        EmbeddingMath.UnpackQuantized(PackedRow(row), dest);

    public float ScaleAt(int row) => scales[row];

    public float CosineBetween(int rowA, int rowB)
    {
        Span<sbyte> a = stackalloc sbyte[dimensions];
        Span<sbyte> b = stackalloc sbyte[dimensions];
        UnpackRow(rowA, a);
        UnpackRow(rowB, b);
        return EmbeddingMath.QuantizedDot(a, scales[rowA], b, scales[rowB]);
    }

    private ReadOnlySpan<byte> PackedRow(int row) =>
        data.AsSpan(row * EmbeddingMath.PackedStride(dimensions), EmbeddingMath.PackedStride(dimensions));

    public TasteLayer? Taste => taste;
    public bool HasTasteAt(int row) => taste is not null && taste.Has(row);

    public float TasteCosineAt(int row, ReadOnlySpan<sbyte> query, float queryScale)
    {
        if (taste is null || !taste.Has(row)) return 0;
        return EmbeddingMath.QuantizedDot(query, queryScale, taste.VectorAt(row), taste.ScaleAt(row));
    }

    public float[] VectorAt(int row)
    {
        Span<sbyte> unpacked = stackalloc sbyte[dimensions];
        UnpackRow(row, unpacked);
        var vec = new float[dimensions];
        for (var d = 0; d < dimensions; d++) vec[d] = unpacked[d] * scales[row];

        return vec;
    }

    public float TasteCosineBetween(int rowA, int rowB)
    {
        if (taste is null || !taste.Has(rowA) || !taste.Has(rowB)) return 0;
        return EmbeddingMath.QuantizedDot(
            taste.VectorAt(rowA), taste.ScaleAt(rowA), taste.VectorAt(rowB), taste.ScaleAt(rowB));
    }

    public float[]? TasteVectorAt(int row)
    {
        if (taste is null || !taste.Has(row)) return null;
        var vec = new float[taste.Dimensions];
        var levels = taste.VectorAt(row);
        var scale = taste.ScaleAt(row);
        for (var d = 0; d < taste.Dimensions; d++) vec[d] = levels[d] * scale;

        return vec;
    }

    public TasteLayer? Feel => feel;
    public bool HasFeelAt(int row) => feel is not null && feel.Has(row);

    public float FeelCosineAt(int row, ReadOnlySpan<sbyte> query, float queryScale)
    {
        if (feel is null || !feel.Has(row)) return 0;
        return EmbeddingMath.QuantizedDot(query, queryScale, feel.VectorAt(row), feel.ScaleAt(row));
    }

    public float FeelCosineBetween(int rowA, int rowB)
    {
        if (feel is null) return CosineBetween(rowA, rowB);
        if (!feel.Has(rowA) || !feel.Has(rowB)) return TextToFeelPairMap.Apply(CosineBetween(rowA, rowB));
        return EmbeddingMath.QuantizedDot(
            feel.VectorAt(rowA), feel.ScaleAt(rowA), feel.VectorAt(rowB), feel.ScaleAt(rowB));
    }

    public bool FeelCoversEveryRow => feel is not null && feel.Covered >= ids.Length;

    // Boxed so a concurrent reader never sees a half-written struct; a race measures twice, harmlessly.
    private StrongBox<SpaceMap>? _textToFeelPairs;
    public SpaceMap TextToFeelPairMap =>
        LazyInitializer.EnsureInitialized(ref _textToFeelPairs, () => new StrongBox<SpaceMap>(MeasurePairMap())).Value;

    public int[] FeelSampleRows(int max)
    {
        if (feel is null || max <= 0) return [];
        var step = Math.Max(1, ids.Length / max);
        var rows = new List<int>(Math.Min(max, ids.Length));
        for (var row = 0; row < ids.Length && rows.Count < max; row += step)
        {
            if (feel.Has(row)) rows.Add(row);
        }

        return [.. rows];
    }

    private SpaceMap MeasurePairMap()
    {
        var sample = FeelSampleRows(SpaceMap.SampleSize);
        if (sample.Length < SpaceMap.MinSample) return SpaceMap.Identity;
        var stats = new SpaceMap.Builder();
        var half = sample.Length / 2;
        for (var i = 0; i < sample.Length; i++)
        {
            // Rows half the sample apart, so a pair is two unrelated titles rather than neighbours
            // in id order.
            var a = sample[i];
            var b = sample[(i + half) % sample.Length];
            if (a == b) continue;
            var feelCosine = EmbeddingMath.QuantizedDot(feel!.VectorAt(a), feel.ScaleAt(a), feel.VectorAt(b), feel.ScaleAt(b));
            stats.Add(CosineBetween(a, b), feelCosine);
        }

        return stats.Build();
    }

    public float[]? FeelVectorAt(int row)
    {
        if (feel is null || !feel.Has(row)) return null;
        var vec = new float[feel.Dimensions];
        var levels = feel.VectorAt(row);
        var scale = feel.ScaleAt(row);
        for (var d = 0; d < feel.Dimensions; d++) vec[d] = levels[d] * scale;

        return vec;
    }

    public FilterPlan Plan(RecommendationFilters? filters)
    {
        if (filters is null || ReferenceEquals(filters, RecommendationFilters.None)) return FilterPlan.None;
        var impossible = false;

        byte[]? ResolveBytes(
            IReadOnlyList<string>? names, IReadOnlyDictionary<string, byte> vocab, bool emptyMatchesNothing = false)
        {
            if (names is null || (names.Count == 0 && !emptyMatchesNothing)) return null;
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

    private PlannedRule? PlanRule(string mode, IReadOnlyList<CatalogueTerm> terms, ref bool impossible)
    {
        var planned = new List<PlannedTerm>(terms.Count);
        foreach (var term in terms)
        {
            if (ResolveTerm(term) is { } resolved) planned.Add(resolved);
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
        if (term.Subtags && vocabularies.TagSubtrees?.TryGetValue(term.Name, out var subtree) == true) ids = subtree;
        else if (vocabularies.Tags.TryGetValue(term.Name, out var named))
        {
            ids = [.. named];
            Array.Sort(ids);
        }

        return ids is { Length: > 0 }
            ? new PlannedTerm(-1, ids, MinClassOf(term))
            : null;
    }

    internal static byte MinClassOf(CatalogueTerm term) => CatalogueRules.LevelOf(term) switch
    {
        CatalogueRules.Core => TagMath.Core,
        CatalogueRules.Defining => TagMath.Defining,
        _ => TagMath.Unweighted,
    };

    public TermLevelCounts? LevelCounts(CatalogueTerm term, FilterPlan? within = null)
    {
        if (term.Kind != CatalogueRules.Tag || ResolveTerm(term with { Level = null, Central = false })?.TagIds is not { } ids)
            return null;

        int any = 0, defining = 0, core = 0;
        for (var row = 0; row < Count; row++)
        {
            var best = TagMath.MaxClassOf(columns.Tags[row], ids);
            if (best < 0 || (within is { } plan && !Matches(row, plan))) continue;
            any++;
            if (best >= TagMath.Defining) defining++;

            if (best >= TagMath.Core) core++;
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

    public bool IsHidden(
        IReadOnlyList<CatalogueTerm> hidden, IReadOnlyCollection<string> genres,
        IReadOnlyList<(int Id, string Name, byte Class)> tags)
    {
        foreach (var term in hidden)
        {
            if (term.Kind == CatalogueRules.Genre)
            {
                if (genres.Contains(term.Name, StringComparer.OrdinalIgnoreCase)) return true;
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

    public bool[] BuildRowMask(ReadOnlySpan<long> ids)
    {
        var mask = new bool[Count];
        foreach (var id in ids)
        {
            if (TryGetRow(id, out var row)) mask[row] = true;
        }

        return mask;
    }

    public bool Matches(int row, FilterPlan plan)
    {
        if (plan.Impossible) return false;

        // First, and an array index rather than a set probe: this runs inside the parallel scan
        // over every row, twice per search, so it is the one filter test worth making branch-cheap.
        if (plan.CreditMask is { } credits && !credits[row]) return false;
        if (plan.Exclude is { } excluded && excluded[row]) return false;
        if (plan.MinStartDay is int since && StartDayAt(row) is var day && (day == Unknown || day < since)) return false;
        if (plan.YearMin is int ymin && (columns.Years[row] == Unknown || columns.Years[row] < ymin)) return false;
        if (plan.YearMax is int ymax && (columns.Years[row] == Unknown || columns.Years[row] > ymax)) return false;
        if (plan.MinRating is double mr && columns.Ratings[row] < mr) return false;
        if (plan.MinChapters is int cmin && (columns.Chapters[row] == Unknown || columns.Chapters[row] < cmin)) return false;
        if (plan.MaxChapters is int cmax && (columns.Chapters[row] == Unknown || columns.Chapters[row] > cmax)) return false;
        if (plan.Types is { } wantTypes && Array.IndexOf(wantTypes, columns.Types[row]) < 0) return false;
        if (plan.Statuses is { } wantStatuses && Array.IndexOf(wantStatuses, columns.Statuses[row]) < 0) return false;
        if (plan.Genres is { } wantGenres)
        {
            var rowGenres = columns.Genres[row];
            foreach (var g in wantGenres)
            {
                if (rowGenres.IndexOf(g) < 0) return false;
            }
        }

        if (plan.Tags is { } wantTags && !TagMath.ContainsAll(columns.Tags[row], wantTags)) return false;
        if (plan.ContentRatings is { } wantRatings && Array.IndexOf(wantRatings, columns.ContentRatings[row]) < 0) return false;
        if (plan.Rules is { } rules)
        {
            foreach (var rule in rules)
            {
                if (!Passes(row, rule)) return false;
            }
        }

        return plan.Hidden is not { } hidden || Passes(row, hidden);
    }

    public IReadOnlyList<(int Row, float Cosine)> Search(
        float[] query, FilterPlan plan, int take, CancellationToken ct = default)
    {
        if (Count == 0 || take <= 0 || query.Length != dimensions || plan.Impossible) return [];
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
                        else chunk[localRow] = float.NegativeInfinity;
                    }
                });

                for (var localRow = 0; localRow < chunkLen; localRow++)
                {
                    var score = chunk[localRow];
                    if (!float.IsNegativeInfinity(score)) heap.Offer(score, chunkStart + localRow);
                }
            }

            return heap.DrainPairsDescending();
        }
        finally { SohPools.Floats.Return(chunk); }
    }

    internal static bool IsSorted(Column<long> ids) => IsSorted(ids.Span);

    internal static bool IsSorted(ReadOnlySpan<long> ids)
    {
        for (var i = 1; i < ids.Length; i++)
        {
            if (ids[i] <= ids[i - 1]) return false;
        }

        return true;
    }

    private static Dictionary<long, int> BuildRowMap(Column<long> ids)
    {
        var map = new Dictionary<long, int>(ids.Length);
        for (var i = 0; i < ids.Length; i++) map[ids[i]] = i;

        return map;
    }
}
