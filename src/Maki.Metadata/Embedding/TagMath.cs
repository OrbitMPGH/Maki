namespace Maki.Metadata.Embedding;

public static class TagMath {

    public const byte Unweighted = 0;
    public const byte Incidental = 1;
    public const byte Recurrent = 2;
    public const byte Defining = 3;
    public const byte Core = 4;
    internal const int EntrySize = 5;
    public static byte ClassOf(string? weight) => weight switch {
        "core" => Core,
        "defining" => Defining,
        "recurrent" => Recurrent,
        "incidental" => Incidental,
        _ => Unweighted,
    };
    static readonly HashSet<string> StoryCategories = new(OrdIgnoreCase) { "Themes", "Settings", "Relationship", "Activities", "Occupations", };
    public static bool IsStoryCategory(string? category) => category is { Length: > 0 } && StoryCategories.Contains(category);
    static readonly HashSet<string> FormatCategories = new(OrdIgnoreCase) { "Work Info", "Audience Demographics", };
    public static double CategoryWeight(string? category, double storyBoost, double formatBoost = 1.0) {
        if (category is not { Length: > 0 }) return 1.0;
        if (storyBoost != 1.0 && StoryCategories.Contains(category)) return storyBoost;

        return formatBoost != 1.0 && FormatCategories.Contains(category) ? formatBoost : 1.0;
    }

    public static double ClassWeight(byte cls) => cls switch {
        Core => 1.0,
        Defining => 0.7,
        Recurrent => 0.4,
        Incidental => 0.15,
        _ => 0.35,
    };
    public static byte[] Pack(IReadOnlyList<(int Id, byte Class)> tags) {
        var blob = new byte[tags.Count * EntrySize];
        for (var i = 0; i < tags.Count; i++) {
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(i * EntrySize), tags[i].Id);
            blob[(i * EntrySize) + 4] = tags[i].Class;
        }
        return blob;
    }

    public static IReadOnlyList<(int Id, byte Class)> Unpack(ReadOnlySpan<byte> blob) {
        if (blob.Length == 0 || blob.Length % EntrySize != 0) return [];
        var tags = new List<(int, byte)>(blob.Length / EntrySize);
        for (var i = 0; i < blob.Length; i += EntrySize)
            tags.Add((BinaryPrimitives.ReadInt32LittleEndian(blob[i..]), blob[i + 4]));
        return tags;
    }

    public static bool ContainsAll(ReadOnlySpan<byte> blob, IReadOnlyList<int[]> idGroups) {
        if (blob.Length == 0 || blob.Length % EntrySize != 0) return false;
        foreach (var group in idGroups) {
            var found = false;
            for (var i = 0; i + EntrySize <= blob.Length && !found; i += EntrySize) {
                var id = BinaryPrimitives.ReadInt32LittleEndian(blob[i..]);
                for (var g = 0; g < group.Length; g++)
                    if (group[g] == id) {
                        found = true;
                        break;
                    }
            }
            if (!found) return false;
        }
        return true;
    }

    public static int MaxClassOf(ReadOnlySpan<byte> blob, int[] sortedIds) {
        if (blob.Length % EntrySize != 0) return -1;
        var best = -1;
        for (var i = 0; i + EntrySize <= blob.Length; i += EntrySize)
            if (blob[i + 4] > best && Array.BinarySearch(sortedIds, BinaryPrimitives.ReadInt32LittleEndian(blob[i..])) >= 0)
                best = blob[i + 4];
        return best;
    }

    public static bool ContainsAny(ReadOnlySpan<byte> blob, int[] sortedIds, byte minClass) {
        if (blob.Length % EntrySize != 0) return false;
        for (var i = 0; i + EntrySize <= blob.Length; i += EntrySize)
            if (blob[i + 4] >= minClass && Array.BinarySearch(sortedIds, BinaryPrimitives.ReadInt32LittleEndian(blob[i..])) >= 0)
                return true;
        return false;
    }

    public sealed class TagTree {
        static readonly Ancestor[] None = [];
        readonly Dictionary<int, Ancestor[]> _ancestors;
        TagTree(Dictionary<int, Ancestor[]> ancestors) => _ancestors = ancestors;
        public static readonly TagTree Empty = new([]);
        public bool IsEmpty => _ancestors.Count == 0;
        public Ancestor[] AncestorsOf(int tagId) => _ancestors.TryGetValue(tagId, out var found) ? found : None;
        public readonly record struct Ancestor(int Id, double Decay, double Idf);
        public static TagTree Build(IEnumerable<KeyValuePair<int, TagInfo>> vocab, double decay, bool includeSelf, long activeCount) {
            if (decay <= 0) return Empty;
            var paths = new List<(int Id, string[] Parts)>();
            var descendantCount = new Dictionary<string, long>(Ord);
            var exactCount = new Dictionary<string, long>(Ord);
            foreach (var (id, info) in vocab) {
                if (info.NamePath is not { Length: > 0 } path) continue;
                var parts = path.Split(" > ", TrimEntries | RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                exactCount[string.Join(" > ", parts)] = info.SeriesCount;
                if (parts.Length >= 2 || includeSelf) paths.Add((id, parts));
                var last = includeSelf ? parts.Length : parts.Length - 1;
                for (var d = 1; d <= last; d++) {
                    var prefix = string.Join(" > ", parts, 0, d);
                    descendantCount[prefix] = descendantCount.GetValueOrDefault(prefix) + info.SeriesCount;
                }
            }

            var prefixId = new Dictionary<string, int>(descendantCount.Count, Ord);
            var prefixIdf = new Dictionary<string, double>(descendantCount.Count, Ord);
            var corpus = Max(2, activeCount);
            foreach (var prefix in descendantCount.Keys.Order(Ord)) {
                prefixId[prefix] = -(prefixId.Count + 1);
                var df = exactCount.TryGetValue(prefix, out var exact) && exact > 0 ? exact : descendantCount[prefix];
                prefixIdf[prefix] = Log((double)corpus / Clamp(df, 1, corpus - 1));
            }
            var ancestors = new Dictionary<int, Ancestor[]>(paths.Count);
            foreach (var (id, parts) in paths) {
                var last = includeSelf ? parts.Length : parts.Length - 1;
                var entries = new Ancestor[last];
                for (var d = 1; d <= last; d++) {
                    var prefix = string.Join(" > ", parts, 0, d);
                    entries[d - 1] = new Ancestor(prefixId[prefix], Pow(decay, parts.Length - d), prefixIdf[prefix]);
                }
                ancestors[id] = entries;
            }
            return new TagTree(ancestors);
        }
    }

    public sealed record Profile(IReadOnlyDictionary<int, double> IdfWeight, double Norm) {
        public bool IsEmpty => IdfWeight.Count == 0 || Norm <= 0;
        public static readonly Profile Empty = new(new Dictionary<int, double>(), 0);
    }

    public static Profile BuildProfile(IReadOnlyCollection<byte[]> seedBlobs, Func<int, double> idf) =>
        BuildProfile([.. seedBlobs.Select(blob => (blob, 1.0))], idf);
    public static Profile BuildProfile(
        IReadOnlyCollection<(byte[] Blob, double Weight)> seeds, Func<int, double> idf, double sharpening = 1.0,
        Func<int, double>? categoryWeight = null, double consensus = 1.0, TagTree? tree = null) {
        if (seeds.Count == 0) return Profile.Empty;
        var total = 0.0;
        foreach (var (_, weight) in seeds) total += Max(0, weight);

        if (total <= 0) return Profile.Empty;
        Dictionary<int, double> mean = [];

        var ancestors = tree is { IsEmpty: false } ? tree : null;
        var ancestorMass = ancestors is null ? null : new Dictionary<int, double>();
        var ancestorIdf = ancestors is null ? null : new Dictionary<int, double>();
        foreach (var (blob, weight) in seeds) {
            var share = Max(0, weight) / total;
            if (share <= 0) continue;
            foreach (var (id, cls) in Unpack(blob)) {
                var mass = ClassWeight(cls) * share;
                mean[id] = mean.GetValueOrDefault(id) + mass;
                if (ancestors is null) continue;

                var category = categoryWeight?.Invoke(id) ?? 1.0;
                foreach (var ancestor in ancestors.AncestorsOf(id)) {
                    var decayed = mass * ancestor.Decay;
                    ancestorMass![ancestor.Id] = ancestorMass.GetValueOrDefault(ancestor.Id) + decayed;
                    ancestorIdf![ancestor.Id] = ancestorIdf.GetValueOrDefault(ancestor.Id) + (decayed * ancestor.Idf * category);
                }
            }
        }
        var idfWeight = new Dictionary<int, double>(mean.Count);
        var normSq = 0.0;
        foreach (var (id, w) in mean) {

            var agreed = consensus == 1.0 ? w : Pow(w, consensus);
            var v = agreed * idf(id) * (categoryWeight?.Invoke(id) ?? 1.0);

            idfWeight[id] = sharpening == 1.0 ? v : Pow(v, sharpening);
            normSq += idfWeight[id] * idfWeight[id];
        }
        if (ancestorMass is not null)
            foreach (var (ancestorId, mass) in ancestorMass) {
                if (mass <= 0) continue;

                var effectiveIdf = ancestorIdf![ancestorId] / mass;
                var agreed = consensus == 1.0 ? mass : Pow(mass, consensus);
                var v = agreed * effectiveIdf;
                var weighted = sharpening == 1.0 ? v : Pow(v, sharpening);
                idfWeight[ancestorId] = weighted;
                normSq += weighted * weighted;
            }
        return new Profile(idfWeight, Sqrt(normSq));
    }

    public static Profile BuildContrastiveProfile(
        Profile positive, IReadOnlyCollection<(byte[] Blob, double Weight)> avoided, Func<int, double> idf, int minSupport,
        double margin, Func<int, double>? categoryWeight = null, TagTree? tree = null) {
        if (avoided.Count == 0) return Profile.Empty;
        var avoidedProfile = BuildProfile(avoided, idf, 1.0, categoryWeight, 1.0, tree);
        if (avoidedProfile.IsEmpty) return Profile.Empty;
        var ancestors = tree is { IsEmpty: false } ? tree : null;
        Dictionary<int, int> carriers = [];
        HashSet<int> seen = [];
        foreach (var (blob, _) in avoided) {
            seen.Clear();
            foreach (var (id, cls) in Unpack(blob)) {
                if (cls < Defining) continue;
                if (seen.Add(id)) carriers[id] = carriers.GetValueOrDefault(id) + 1;
                if (ancestors is null) continue;
                foreach (var ancestor in ancestors.AncestorsOf(id))
                    if (seen.Add(ancestor.Id)) carriers[ancestor.Id] = carriers.GetValueOrDefault(ancestor.Id) + 1;
            }
        }
        Dictionary<int, double> contrast = [];
        var normSq = 0.0;
        foreach (var (id, weight) in avoidedProfile.IdfWeight) {
            if (carriers.GetValueOrDefault(id) < minSupport) continue;
            var kept = weight - (margin * positive.IdfWeight.GetValueOrDefault(id));
            if (kept <= 0) continue;
            contrast[id] = kept;
            normSq += kept * kept;
        }
        return contrast.Count == 0 ? Profile.Empty : new Profile(contrast, Sqrt(normSq));
    }

    public static double Score(
        ReadOnlySpan<byte> candidateBlob, Profile profile, Func<int, double> idf,
        List<(int Id, double Contribution)>? matched = null, double candidateNormPower = 1.0,
        Func<int, double>? categoryWeight = null, TagTree? tree = null) {
        if (candidateBlob.Length % EntrySize != 0 || profile.IsEmpty) return 0;
        if (tree is { IsEmpty: false } ancestors)
            return ScoreExpanded(candidateBlob, profile, idf, matched, candidateNormPower, categoryWeight, ancestors);
        var dot = 0.0;
        var candNormSq = 0.0;
        for (var i = 0; i + EntrySize <= candidateBlob.Length; i += EntrySize) {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);

            var v = ClassWeight(candidateBlob[i + 4]) * idf(id) * (categoryWeight?.Invoke(id) ?? 1.0);
            candNormSq += v * v;
            if (profile.IdfWeight.TryGetValue(id, out var seedV)) {
                var c = seedV * v;
                dot += c;
                matched?.Add((id, c));
            }
        }
        if (dot <= 0 || candNormSq <= 0) return 0;

        var candNorm = Sqrt(candNormSq);
        return dot / (profile.Norm * (candidateNormPower == 1.0 ? candNorm : Pow(candNorm, candidateNormPower)));
    }

    internal class TagScoreLookup {
        const int MaxFlatId = 65_536;
        readonly double[] _idf;
        readonly double[]? _category;
        readonly Dictionary<int, (double Idf, double Category)>? _overflow;
        readonly bool _hasCategory;
        TagScoreLookup(double[] idf, double[]? category, Dictionary<int, (double Idf, double Category)>? overflow, bool hasCategory) {
            _idf = idf;
            _category = category;
            _overflow = overflow;
            _hasCategory = hasCategory;
        }
        public static TagScoreLookup Build(IReadOnlyDictionary<int, TagInfo> vocab, long activeCount, double storyBoost, double formatBoost) {
            var hasCategory = storyBoost != 1.0 || formatBoost != 1.0;
            var maxId = -1;
            foreach (var id in vocab.Keys)
                if (id >= 0 && id < MaxFlatId && id > maxId) maxId = id;
            var len = maxId + 1;
            var idf = new double[len];
            Array.Fill(idf, 1.0);
            double[]? category = hasCategory ? new double[len] : null;
            if (category is not null) Array.Fill(category, 1.0);
            Dictionary<int, (double Idf, double Category)>? overflow = null;
            foreach (var (id, info) in vocab) {
                var idfVal = info.SeriesCount > 0 ? Log((double)activeCount / info.SeriesCount) : 1.0;
                var catVal = hasCategory ? CategoryWeight(info.Category, storyBoost, formatBoost) : 1.0;
                if ((uint)id < (uint)len) {
                    idf[id] = idfVal;
                    if (category is not null) category[id] = catVal;
                } else (overflow ??= [])[id] = (idfVal, catVal);
            }
            return new TagScoreLookup(idf, category, overflow, hasCategory);
        }
        public double Idf(int id) {
            if ((uint)id < (uint)_idf.Length) return _idf[id];
            return _overflow is not null && _overflow.TryGetValue(id, out var entry) ? entry.Idf : 1.0;
        }
        public double Category(int id) {
            if (!_hasCategory) return 1.0;
            if ((uint)id < (uint)_category!.Length) return _category[id];
            return _overflow is not null && _overflow.TryGetValue(id, out var entry) ? entry.Category : 1.0;
        }
        public PreparedProfile Prepare(Profile profile) {
            if (profile.IsEmpty) return PreparedProfile.Empty;
            var maxId = -1;
            var hasOverflow = false;
            foreach (var id in profile.IdfWeight.Keys)
                if (id >= 0 && id < MaxFlatId) {
                    if (id > maxId) maxId = id;
                } else hasOverflow = true;
            double[]? flat = maxId >= 0 ? new double[maxId + 1] : null;
            if (flat is not null) Array.Fill(flat, double.NaN);
            Dictionary<int, double>? overflow = hasOverflow ? new Dictionary<int, double>() : null;
            foreach (var (id, weight) in profile.IdfWeight)
                if (flat is not null && (uint)id < (uint)flat.Length) flat[id] = weight;
                else overflow![id] = weight;
            return new PreparedProfile(profile, flat, overflow);
        }
    }

    internal class PreparedProfile(Profile profile, double[]? flatWeights, Dictionary<int, double>? overflowWeights) {
        public static readonly PreparedProfile Empty = new(Profile.Empty, null, null);
        public Profile Raw => profile;
        public bool IsEmpty => profile.IsEmpty;
        public double Norm => profile.Norm;
        public double[]? FlatWeights => flatWeights;
        public Dictionary<int, double>? OverflowWeights => overflowWeights;
    }

    internal static double Score(
        ReadOnlySpan<byte> candidateBlob, PreparedProfile profile, TagScoreLookup lookup,
        List<(int Id, double Contribution)>? matched = null, double candidateNormPower = 1.0, TagTree? tree = null) {
        if (candidateBlob.Length % EntrySize != 0 || profile.IsEmpty) return 0;
        if (tree is { IsEmpty: false } ancestors)
            return ScoreExpanded(candidateBlob, profile.Raw, lookup.Idf, matched, candidateNormPower, lookup.Category, ancestors);
        var flat = profile.FlatWeights;
        var flatLen = flat?.Length ?? 0;
        var overflow = profile.OverflowWeights;
        var dot = 0.0;
        var candNormSq = 0.0;
        for (var i = 0; i + EntrySize <= candidateBlob.Length; i += EntrySize) {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            var v = ClassWeight(candidateBlob[i + 4]) * lookup.Idf(id) * lookup.Category(id);
            candNormSq += v * v;
            double seedV;
            if ((uint)id < (uint)flatLen) {
                seedV = flat![id];
                if (double.IsNaN(seedV)) continue;
            } else if (overflow is null || !overflow.TryGetValue(id, out seedV)) continue;
            var c = seedV * v;
            dot += c;
            matched?.Add((id, c));
        }
        if (dot <= 0 || candNormSq <= 0) return 0;
        var candNorm = Sqrt(candNormSq);
        return dot / (profile.Norm * (candidateNormPower == 1.0 ? candNorm : Pow(candNorm, candidateNormPower)));
    }

    static double ScoreExpanded(
        ReadOnlySpan<byte> candidateBlob, Profile profile, Func<int, double> idf, List<(int Id, double Contribution)>? matched,
        double candidateNormPower, Func<int, double>? categoryWeight, TagTree tree) {
        var expanded = new Dictionary<int, double>((candidateBlob.Length / EntrySize) * 4);
        for (var i = 0; i + EntrySize <= candidateBlob.Length; i += EntrySize) {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            var mass = ClassWeight(candidateBlob[i + 4]);
            var category = categoryWeight?.Invoke(id) ?? 1.0;
            expanded[id] = expanded.GetValueOrDefault(id) + (mass * idf(id) * category);
            foreach (var ancestor in tree.AncestorsOf(id)) {

                expanded[ancestor.Id] =
                    expanded.GetValueOrDefault(ancestor.Id) + (mass * ancestor.Idf * category * ancestor.Decay);
            }
        }
        var dot = 0.0;
        var candNormSq = 0.0;
        foreach (var (id, v) in expanded) {
            candNormSq += v * v;
            if (profile.IdfWeight.TryGetValue(id, out var seedV)) {
                var c = seedV * v;
                dot += c;

                matched?.Add((id, c));
            }
        }
        if (dot <= 0 || candNormSq <= 0) return 0;
        var norm = Sqrt(candNormSq);
        return dot / (profile.Norm * (candidateNormPower == 1.0 ? norm : Pow(norm, candidateNormPower)));
    }
}
