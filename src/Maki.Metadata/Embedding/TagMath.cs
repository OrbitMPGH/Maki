using System.Buffers.Binary;

namespace Maki.Metadata.Embedding;

public static class TagMath
{
    // Weight classes are stored raw (not as numeric weights) so the numeric mapping can be
    // retuned without re-indexing.
    public const byte Unweighted = 0;
    public const byte Incidental = 1;
    public const byte Recurrent = 2;
    public const byte Defining = 3;
    public const byte Core = 4;

    internal const int EntrySize = 5; // int32 id + byte class

    public static byte ClassOf(string? weight) => weight switch
    {
        "core" => Core,
        "defining" => Defining,
        "recurrent" => Recurrent,
        "incidental" => Incidental,
        _ => Unweighted,
    };

    private static readonly HashSet<string> StoryCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Themes", "Settings", "Relationship", "Activities", "Occupations",
    };

    public static bool IsStoryCategory(string? category) =>
        category is { Length: > 0 } && StoryCategories.Contains(category);

    private static readonly HashSet<string> FormatCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Work Info", "Audience Demographics",
    };

    public static double CategoryWeight(string? category, double storyBoost, double formatBoost = 1.0)
    {
        if (category is not { Length: > 0 }) return 1.0;
        if (storyBoost != 1.0 && StoryCategories.Contains(category)) return storyBoost;

        // The two sets are disjoint by construction, so the order of these tests does not decide
        // anything - but a tag can only ever take one boost, which is why this is not a product.
        return formatBoost != 1.0 && FormatCategories.Contains(category) ? formatBoost : 1.0;
    }

    public static double ClassWeight(byte cls) => cls switch
    {
        Core => 1.0,
        Defining => 0.7,
        Recurrent => 0.4,
        Incidental => 0.15,
        _ => 0.35, // unweighted: the tagger hasn't rated it — assume mildly relevant
    };

    public static byte[] Pack(IReadOnlyList<(int Id, byte Class)> tags)
    {
        var blob = new byte[tags.Count * EntrySize];
        for (var i = 0; i < tags.Count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(i * EntrySize), tags[i].Id);
            blob[(i * EntrySize) + 4] = tags[i].Class;
        }

        return blob;
    }

    public static IReadOnlyList<(int Id, byte Class)> Unpack(ReadOnlySpan<byte> blob)
    {
        if (blob.Length == 0 || blob.Length % EntrySize != 0) return [];
        var tags = new List<(int, byte)>(blob.Length / EntrySize);
        for (var i = 0; i < blob.Length; i += EntrySize)
        {
            tags.Add((BinaryPrimitives.ReadInt32LittleEndian(blob[i..]), blob[i + 4]));
        }

        return tags;
    }

    public static bool ContainsAll(ReadOnlySpan<byte> blob, IReadOnlyList<int[]> idGroups)
    {
        if (blob.Length == 0 || blob.Length % EntrySize != 0) return false;
        foreach (var group in idGroups)
        {
            var found = false;
            for (var i = 0; i + EntrySize <= blob.Length && !found; i += EntrySize)
            {
                var id = BinaryPrimitives.ReadInt32LittleEndian(blob[i..]);
                for (var g = 0; g < group.Length; g++)
                {
                    if (group[g] == id)
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (!found) return false;
        }

        return true;
    }

    public static int MaxClassOf(ReadOnlySpan<byte> blob, int[] sortedIds)
    {
        if (blob.Length % EntrySize != 0) return -1;
        var best = -1;
        for (var i = 0; i + EntrySize <= blob.Length; i += EntrySize)
        {
            if (blob[i + 4] > best && Array.BinarySearch(sortedIds, BinaryPrimitives.ReadInt32LittleEndian(blob[i..])) >= 0)
                best = blob[i + 4];
        }

        return best;
    }

    public static bool ContainsAny(ReadOnlySpan<byte> blob, int[] sortedIds, byte minClass)
    {
        if (blob.Length % EntrySize != 0) return false;
        for (var i = 0; i + EntrySize <= blob.Length; i += EntrySize)
        {
            if (blob[i + 4] >= minClass && Array.BinarySearch(sortedIds, BinaryPrimitives.ReadInt32LittleEndian(blob[i..])) >= 0)
                return true;
        }

        return false;
    }

    public sealed class TagTree
    {
        private static readonly Ancestor[] None = [];
        private readonly Dictionary<int, Ancestor[]> _ancestors;
        private TagTree(Dictionary<int, Ancestor[]> ancestors) => _ancestors = ancestors;
        public static readonly TagTree Empty = new([]);
        public bool IsEmpty => _ancestors.Count == 0;

        public Ancestor[] AncestorsOf(int tagId) =>
            _ancestors.TryGetValue(tagId, out var found) ? found : None;

        public readonly record struct Ancestor(int Id, double Decay, double Idf);

        public static TagTree Build(
            IEnumerable<KeyValuePair<int, TagInfo>> vocab, double decay, bool includeSelf,
            long activeCount)
        {
            if (decay <= 0) return Empty;
            var paths = new List<(int Id, string[] Parts)>();
            var descendantCount = new Dictionary<string, long>(StringComparer.Ordinal);
            var exactCount = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (id, info) in vocab)
            {
                if (info.NamePath is not { Length: > 0 } path) continue;
                var parts = path.Split(" > ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                // A prefix that is itself a tag knows exactly how many series carry it.
                exactCount[string.Join(" > ", parts)] = info.SeriesCount;

                if (parts.Length >= 2 || includeSelf)
                {
                    paths.Add((id, parts));
                }

                var last = includeSelf ? parts.Length : parts.Length - 1;
                for (var d = 1; d <= last; d++)
                {
                    var prefix = string.Join(" > ", parts, 0, d);
                    descendantCount[prefix] = descendantCount.GetValueOrDefault(prefix) + info.SeriesCount;
                }
            }

            // Ids are assigned in sorted order. They never leave the process, but a stable
            // assignment means two eval runs over the same vocabulary produce identical scores
            // rather than merely equivalent ones.
            var prefixId = new Dictionary<string, int>(descendantCount.Count, StringComparer.Ordinal);
            var prefixIdf = new Dictionary<string, double>(descendantCount.Count, StringComparer.Ordinal);
            var corpus = Math.Max(2, activeCount);
            foreach (var prefix in descendantCount.Keys.Order(StringComparer.Ordinal))
            {
                prefixId[prefix] = -(prefixId.Count + 1);
                var df = exactCount.TryGetValue(prefix, out var exact) && exact > 0
                    ? exact
                    : descendantCount[prefix];
                prefixIdf[prefix] = Math.Log((double)corpus / Math.Clamp(df, 1, corpus - 1));
            }

            var ancestors = new Dictionary<int, Ancestor[]>(paths.Count);
            foreach (var (id, parts) in paths)
            {
                var last = includeSelf ? parts.Length : parts.Length - 1;
                var entries = new Ancestor[last];
                for (var d = 1; d <= last; d++)
                {
                    var prefix = string.Join(" > ", parts, 0, d);
                    entries[d - 1] = new Ancestor(
                        prefixId[prefix], Math.Pow(decay, parts.Length - d), prefixIdf[prefix]);
                }

                ancestors[id] = entries;
            }

            return new TagTree(ancestors);
        }
    }

    public sealed record Profile(IReadOnlyDictionary<int, double> IdfWeight, double Norm)
    {
        public bool IsEmpty => IdfWeight.Count == 0 || Norm <= 0;
        public static readonly Profile Empty = new(new Dictionary<int, double>(), 0);
    }

    public static Profile BuildProfile(IReadOnlyCollection<byte[]> seedBlobs, Func<int, double> idf) =>
        BuildProfile([.. seedBlobs.Select(blob => (blob, 1.0))], idf);

    public static Profile BuildProfile(
        IReadOnlyCollection<(byte[] Blob, double Weight)> seeds, Func<int, double> idf,
        double sharpening = 1.0, Func<int, double>? categoryWeight = null, double consensus = 1.0,
        TagTree? tree = null)
    {
        if (seeds.Count == 0) return Profile.Empty;
        var total = 0.0;
        foreach (var (_, weight) in seeds) total += Math.Max(0, weight);

        // Every seed weighted zero (or negative, which nothing produces but nothing forbids either)
        // leaves no profile to build; falling back to a flat mean would quietly ignore the caller.
        if (total <= 0) return Profile.Empty;
        var mean = new Dictionary<int, double>();
        // Ancestors are accumulated in their own pair of dictionaries rather than folded into
        // `mean`, because the idf applied below is looked up BY ID and an ancestor prefix has no id
        // in the vocabulary. `ancestorMass` is the same quantity `mean` holds (share-weighted class
        // weight, so consensus still means what it means); `ancestorIdf` carries the same mass again
        // multiplied by the idf and category weight of the CHILD tag that implied it. Their ratio is
        // the ancestor's effective idf, a mass-weighted average over whichever children fired.
        var ancestors = tree is { IsEmpty: false } ? tree : null;
        var ancestorMass = ancestors is null ? null : new Dictionary<int, double>();
        var ancestorIdf = ancestors is null ? null : new Dictionary<int, double>();

        foreach (var (blob, weight) in seeds)
        {
            var share = Math.Max(0, weight) / total;
            if (share <= 0) continue;
            foreach (var (id, cls) in Unpack(blob))
            {
                var mass = ClassWeight(cls) * share;
                mean[id] = mean.GetValueOrDefault(id) + mass;

                if (ancestors is null) continue;

                // The category weight is the child's, and correctly so: a category is the ROOT of
                // the path, so every ancestor of a tag shares the tag's own category by
                // construction. The IDF is the ancestor's, which is the part that must not be
                // inherited (see TagTree.Build's remarks).
                var category = categoryWeight?.Invoke(id) ?? 1.0;
                foreach (var ancestor in ancestors.AncestorsOf(id))
                {
                    var decayed = mass * ancestor.Decay;
                    ancestorMass![ancestor.Id] = ancestorMass.GetValueOrDefault(ancestor.Id) + decayed;
                    ancestorIdf![ancestor.Id] =
                        ancestorIdf.GetValueOrDefault(ancestor.Id) + (decayed * ancestor.Idf * category);
                }
            }
        }

        var idfWeight = new Dictionary<int, double>(mean.Count);
        var normSq = 0.0;
        foreach (var (id, w) in mean)
        {
            // consensus reweights how many seeds agreed on a tag, and nothing else. w is already
            // the share of seed weight carrying this tag times its class weight, so it lives in
            // (0, 1] and a power above 1 pushes the tags only one seed had toward zero while
            // leaving a tag every seed had at 1. Four seeds that are all childhood-friend romcoms
            // share Childhood Friends, Romance, Comedy, Slice of Life and Heterosexual; a candidate
            // carrying the whole set is nearer what they have in common than one carrying the first
            // alone, and a linear profile prices those far too close together.
            //
            // Deliberately NOT the same operation as sharpening, which exponentiates this product
            // AFTER idf and category are folded in and so rewards rarity as much as agreement -
            // that is the half that drove it onto thinly tagged obscurities.
            var agreed = consensus == 1.0 ? w : Math.Pow(w, consensus);
            var v = agreed * idf(id) * (categoryWeight?.Invoke(id) ?? 1.0);
            // Sharpening concentrates the profile on the tags the seeds actually agree about. It is
            // needed because Score is a cosine over the candidate's whole tag list, which rewards
            // matching MANY profile tags rather than the top ones - and a seed set with a specific
            // premise still carries a large tail of generic character tropes that most of the genre
            // shares. Measured on three cohabitation seeds, the profile ranked Cohabitation and
            // Arranged Marriage first and fourth by weight, yet a candidate with neither outscored
            // three that had both, purely by matching Love Triangle, Tsundere and Partial Nudity
            // further down the same profile. Raising the weights to a power leaves the ordering
            // alone and widens the gaps, so the agreed-on tags dominate the dot product.
            idfWeight[id] = sharpening == 1.0 ? v : Math.Pow(v, sharpening);
            normSq += idfWeight[id] * idfWeight[id];
        }

        if (ancestorMass is not null)
        {
            foreach (var (ancestorId, mass) in ancestorMass)
            {
                if (mass <= 0) continue;

                // Effective idf of the ancestor, and the reason the two dictionaries exist. At the
                // shipped consensus and sharpening of 1 the whole expression collapses to
                // `ancestorIdf[ancestorId]`, which is exactly the decayed sum that was measured.
                var effectiveIdf = ancestorIdf![ancestorId] / mass;
                var agreed = consensus == 1.0 ? mass : Math.Pow(mass, consensus);
                var v = agreed * effectiveIdf;
                var weighted = sharpening == 1.0 ? v : Math.Pow(v, sharpening);
                idfWeight[ancestorId] = weighted;
                normSq += weighted * weighted;
            }
        }

        return new Profile(idfWeight, Math.Sqrt(normSq));
    }

    public static Profile BuildContrastiveProfile(
        Profile positive, IReadOnlyCollection<(byte[] Blob, double Weight)> avoided,
        Func<int, double> idf, int minSupport, double margin,
        Func<int, double>? categoryWeight = null, TagTree? tree = null)
    {
        if (avoided.Count == 0) return Profile.Empty;
        var avoidedProfile = BuildProfile(avoided, idf, 1.0, categoryWeight, 1.0, tree);
        if (avoidedProfile.IsEmpty) return Profile.Empty;
        var ancestors = tree is { IsEmpty: false } ? tree : null;
        var carriers = new Dictionary<int, int>();
        var seen = new HashSet<int>();
        foreach (var (blob, _) in avoided)
        {
            seen.Clear();
            foreach (var (id, cls) in Unpack(blob))
            {
                if (cls < Defining) continue;
                if (seen.Add(id)) carriers[id] = carriers.GetValueOrDefault(id) + 1;

                if (ancestors is null) continue;
                foreach (var ancestor in ancestors.AncestorsOf(id))
                {
                    if (seen.Add(ancestor.Id)) carriers[ancestor.Id] = carriers.GetValueOrDefault(ancestor.Id) + 1;
                }
            }
        }

        var contrast = new Dictionary<int, double>();
        var normSq = 0.0;
        foreach (var (id, weight) in avoidedProfile.IdfWeight)
        {
            if (carriers.GetValueOrDefault(id) < minSupport) continue;
            var kept = weight - (margin * positive.IdfWeight.GetValueOrDefault(id));
            if (kept <= 0) continue;
            contrast[id] = kept;
            normSq += kept * kept;
        }

        return contrast.Count == 0 ? Profile.Empty : new Profile(contrast, Math.Sqrt(normSq));
    }

    public static double Score(
        ReadOnlySpan<byte> candidateBlob, Profile profile, Func<int, double> idf,
        List<(int Id, double Contribution)>? matched = null, double candidateNormPower = 1.0,
        Func<int, double>? categoryWeight = null, TagTree? tree = null)
    {
        if (candidateBlob.Length % EntrySize != 0 || profile.IsEmpty) return 0;
        if (tree is { IsEmpty: false } ancestors)
        {
            return ScoreExpanded(
                candidateBlob, profile, idf, matched, candidateNormPower, categoryWeight, ancestors);
        }

        var dot = 0.0;
        var candNormSq = 0.0;
        for (var i = 0; i + EntrySize <= candidateBlob.Length; i += EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            // Applied to both sides, so this stays a cosine in a consistently reweighted space. On
            // the profile alone it would tilt the numerator while leaving candidate norms in the old
            // space, which is the asymmetry that made profile sharpening reward sparse candidates.
            var v = ClassWeight(candidateBlob[i + 4]) * idf(id) * (categoryWeight?.Invoke(id) ?? 1.0);
            candNormSq += v * v;
            if (profile.IdfWeight.TryGetValue(id, out var seedV))
            {
                var c = seedV * v;
                dot += c;
                matched?.Add((id, c));
            }
        }

        if (dot <= 0 || candNormSq <= 0) return 0;

        // candidateNormPower damps the candidate-side normalization. At 1 this is a plain cosine,
        // which makes a well-tagged series pay for every tag the seeds did not ask about: the norm
        // grows with the full list while the dot product only grows with the overlap. That is the
        // trade behind two separate complaints - a thinly tagged niche title beating a known one on
        // the same premise, and a candidate matching many middling profile tags beating one matching
        // the few that matter. Below 1 the penalty softens; at 0 the score is a raw dot product and
        // a series carrying every tag in the vocabulary would win everything.
        //
        // Not bounded by 1 any more once this drops below 1, so Weights.Tag is calibrated against a
        // different scale and has to be re-swept beside it rather than carried over.
        var candNorm = Math.Sqrt(candNormSq);
        return dot / (profile.Norm * (candidateNormPower == 1.0 ? candNorm : Math.Pow(candNorm, candidateNormPower)));
    }

    internal sealed class TagScoreLookup
    {
        private const int MaxFlatId = 65_536;
        private readonly double[] _idf;
        private readonly double[]? _category;
        private readonly Dictionary<int, (double Idf, double Category)>? _overflow;
        private readonly bool _hasCategory;

        private TagScoreLookup(
            double[] idf,
            double[]? category,
            Dictionary<int, (double Idf, double Category)>? overflow,
            bool hasCategory)
        {
            _idf = idf;
            _category = category;
            _overflow = overflow;
            _hasCategory = hasCategory;
        }

        public static TagScoreLookup Build(
            IReadOnlyDictionary<int, TagInfo> vocab,
            long activeCount,
            double storyBoost,
            double formatBoost)
        {
            var hasCategory = storyBoost != 1.0 || formatBoost != 1.0;
            var maxId = -1;
            foreach (var id in vocab.Keys)
            {
                if (id >= 0 && id < MaxFlatId && id > maxId) maxId = id;
            }

            var len = maxId + 1;
            var idf = new double[len];
            Array.Fill(idf, 1.0);
            double[]? category = hasCategory ? new double[len] : null;
            if (category is not null) Array.Fill(category, 1.0);

            Dictionary<int, (double Idf, double Category)>? overflow = null;
            foreach (var (id, info) in vocab)
            {
                var idfVal = info.SeriesCount > 0
                    ? Math.Log((double)activeCount / info.SeriesCount)
                    : 1.0;
                var catVal = hasCategory
                    ? CategoryWeight(info.Category, storyBoost, formatBoost)
                    : 1.0;

                if ((uint)id < (uint)len)
                {
                    idf[id] = idfVal;
                    if (category is not null) category[id] = catVal;
                }
                else
                {
                    (overflow ??= [])[id] = (idfVal, catVal);
                }
            }

            return new TagScoreLookup(idf, category, overflow, hasCategory);
        }

        public double Idf(int id)
        {
            if ((uint)id < (uint)_idf.Length) return _idf[id];
            return _overflow is not null && _overflow.TryGetValue(id, out var entry) ? entry.Idf : 1.0;
        }

        public double Category(int id)
        {
            if (!_hasCategory) return 1.0;
            if ((uint)id < (uint)_category!.Length) return _category[id];
            return _overflow is not null && _overflow.TryGetValue(id, out var entry) ? entry.Category : 1.0;
        }

        public PreparedProfile Prepare(Profile profile)
        {
            if (profile.IsEmpty) return PreparedProfile.Empty;
            var maxId = -1;
            var hasOverflow = false;
            foreach (var id in profile.IdfWeight.Keys)
            {
                if (id >= 0 && id < MaxFlatId)
                {
                    if (id > maxId) maxId = id;
                }
                else hasOverflow = true;
            }

            double[]? flat = maxId >= 0 ? new double[maxId + 1] : null;
            if (flat is not null) Array.Fill(flat, double.NaN);

            Dictionary<int, double>? overflow = hasOverflow ? new Dictionary<int, double>() : null;
            foreach (var (id, weight) in profile.IdfWeight)
            {
                if (flat is not null && (uint)id < (uint)flat.Length) flat[id] = weight;
                else
                {
                    overflow![id] = weight;
                }
            }

            return new PreparedProfile(profile, flat, overflow);
        }
    }

    internal sealed class PreparedProfile(
        Profile profile,
        double[]? flatWeights,
        Dictionary<int, double>? overflowWeights)
    {
        public static readonly PreparedProfile Empty = new(Profile.Empty, null, null);
        public Profile Raw => profile;
        public bool IsEmpty => profile.IsEmpty;
        public double Norm => profile.Norm;
        public double[]? FlatWeights => flatWeights;
        public Dictionary<int, double>? OverflowWeights => overflowWeights;
    }

    internal static double Score(
        ReadOnlySpan<byte> candidateBlob,
        PreparedProfile profile,
        TagScoreLookup lookup,
        List<(int Id, double Contribution)>? matched = null,
        double candidateNormPower = 1.0,
        TagTree? tree = null)
    {
        if (candidateBlob.Length % EntrySize != 0 || profile.IsEmpty) return 0;
        if (tree is { IsEmpty: false } ancestors)
        {
            return ScoreExpanded(
                candidateBlob, profile.Raw, lookup.Idf, matched, candidateNormPower, lookup.Category, ancestors);
        }

        var flat = profile.FlatWeights;
        var flatLen = flat?.Length ?? 0;
        var overflow = profile.OverflowWeights;
        var dot = 0.0;
        var candNormSq = 0.0;

        for (var i = 0; i + EntrySize <= candidateBlob.Length; i += EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            var v = ClassWeight(candidateBlob[i + 4]) * lookup.Idf(id) * lookup.Category(id);
            candNormSq += v * v;

            double seedV;
            if ((uint)id < (uint)flatLen)
            {
                seedV = flat![id];
                if (double.IsNaN(seedV)) continue;
            }
            else if (overflow is null || !overflow.TryGetValue(id, out seedV)) continue;

            var c = seedV * v;
            dot += c;
            matched?.Add((id, c));
        }

        if (dot <= 0 || candNormSq <= 0) return 0;
        var candNorm = Math.Sqrt(candNormSq);
        return dot / (profile.Norm * (candidateNormPower == 1.0 ? candNorm : Math.Pow(candNorm, candidateNormPower)));
    }

    private static double ScoreExpanded(
        ReadOnlySpan<byte> candidateBlob, Profile profile, Func<int, double> idf,
        List<(int Id, double Contribution)>? matched, double candidateNormPower,
        Func<int, double>? categoryWeight, TagTree tree)
    {
        var expanded = new Dictionary<int, double>((candidateBlob.Length / EntrySize) * 4);
        for (var i = 0; i + EntrySize <= candidateBlob.Length; i += EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            var mass = ClassWeight(candidateBlob[i + 4]);
            var category = categoryWeight?.Invoke(id) ?? 1.0;
            expanded[id] = expanded.GetValueOrDefault(id) + (mass * idf(id) * category);
            foreach (var ancestor in tree.AncestorsOf(id))
            {
                // The ancestor's own IDF, not a decayed copy of the tag's. A prefix on nearly every
                // series contributes nearly nothing however rare the tag that implied it.
                expanded[ancestor.Id] =
                    expanded.GetValueOrDefault(ancestor.Id) + (mass * ancestor.Idf * category * ancestor.Decay);
            }
        }

        var dot = 0.0;
        var candNormSq = 0.0;
        foreach (var (id, v) in expanded)
        {
            candNormSq += v * v;
            if (profile.IdfWeight.TryGetValue(id, out var seedV))
            {
                var c = seedV * v;
                dot += c;
                // Ancestor ids are negative and name nothing in the vocabulary. The caller building
                // the UI's matched-tag list looks every id up and drops what it cannot name, so they
                // are filtered there rather than here, where they still order the real tags right.
                matched?.Add((id, c));
            }
        }

        if (dot <= 0 || candNormSq <= 0) return 0;
        var norm = Math.Sqrt(candNormSq);
        return dot / (profile.Norm * (candidateNormPower == 1.0 ? norm : Math.Pow(norm, candidateNormPower)));
    }
}
