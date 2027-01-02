namespace Maki.Core.Images.Watermarks;

/// <summary>
/// What the judge says of the hits other pages back up. A comic repeats things too: its logo on every chapter's
/// first page, a rule under every heading, one paper texture on all pages. The judge can be wrong about one copy,
/// so the middle one of the copies it saw decides for all of them.
/// </summary>
public sealed class WatermarkVotes
{
    /// <summary>
    /// The least the middle copy has to reach. Of the known sites' repeated marks the lowest reached 0.36, and nearly all
    /// of them 0.8; what official volumes repeat stays at 0.1.
    /// </summary>
    private const float Least = 0.2f;

    private readonly Dictionary<WatermarkHit, float> _sure = [];

    public void Add(WatermarkHit hit, float sure) => _sure[hit] = sure;

    /// <summary>The numbers of the marks that are part of the comic.</summary>
    public HashSet<int> Art() =>
        [.. _sure.Where(s => s.Key.Mark >= 0).GroupBy(s => s.Key.Mark, s => s.Value).Where(IsArt).Select(g => g.Key)];

    /// <summary>
    /// Whether a hit that is no copy of a known mark is part of the comic, by itself and the others in its place.
    /// Never where a known mark is.
    /// </summary>
    public bool IsArt(WatermarkHit hit, IReadOnlyCollection<WatermarkHit> named)
    {
        var place = WatermarkFilter.InPlaceOf(hit, named).Append(hit).ToList();
        return !place.Exists(h => h.Mark >= 0) && IsArt(place.Where(_sure.ContainsKey).Select(h => _sure[h]));
    }

    private static bool IsArt(IEnumerable<float> sure)
    {
        var all = sure.Order().ToList();
        return all.Count > 0 && all[all.Count / 2] < Least;
    }
}
