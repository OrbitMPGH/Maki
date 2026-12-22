using Maki.Core.Entities;
using Maki.Core.Parsing;

namespace Maki.Core.Sources;

public enum ReleaseVerdict
{
    /// <summary>Not read yet, or the last try failed.</summary>
    Unread,

    /// <summary>Read, and nothing in it names a chapter.</summary>
    NoMarkers,

    /// <summary>It names chapters, and nothing shows they follow the series' numbering.</summary>
    Unconfirmed,

    /// <summary>Its numbers contradict the series' numbering, or another volume of the same group.</summary>
    Ambiguous,

    /// <summary>The numbers are the series' own, so the release holds exactly those chapters.</summary>
    Confirmed,
}

/// <param name="Volume">The volume a source other than the release's own files it under, when one says.</param>
public sealed record KnownChapter(decimal Number, string Language, int? Volume = null);

/// <summary>
/// Decides whether the chapter numbers inside a release (<see cref="SourceRelease.Markers"/>) are the series'
/// chapter numbers. Some groups number each volume from 1, and "v02 c01" would then pass for chapter 1.
/// Nothing is stored: the answer changes as chapters and other releases are listed.
/// </summary>
public static class ReleaseContents
{
    /// <summary>One shared number is a coincidence, two are not.</summary>
    private const int MinMatches = 2;

    public static IReadOnlyDictionary<SourceRelease, ReleaseVerdict> Judge(
        IReadOnlyCollection<SourceRelease> releases, IReadOnlyCollection<KnownChapter> chapters)
    {
        var verdicts = new Dictionary<SourceRelease, ReleaseVerdict>(ReferenceEqualityComparer.Instance);
        foreach (var language in releases.GroupBy(r => SourceLanguages.Canonical(r.Language), StringComparer.OrdinalIgnoreCase))
        {
            var numbered = new List<Numbered>();
            foreach (var release in language)
            {
                var markers = release.Markers;
                if (markers.Count > 0 && release.VolumeStart is { } start)
                {
                    numbered.Add(new Numbered(release, start, release.VolumeEnd ?? start, markers.ToHashSet(),
                        ReleaseTags.Group(ReleaseNameParser.ParseFileName(release.FileName).Tags)));
                    continue;
                }

                verdicts[release] = markers.Count > 0 ? ReleaseVerdict.Unconfirmed
                    : release.Contents is ReleaseContentState.NoMarkers or ReleaseContentState.Unsupported ? ReleaseVerdict.NoMarkers
                    : ReleaseVerdict.Unread;
            }

            var known = chapters.Where(c => SourceLanguages.Same(c.Language, language.Key)).ToList();
            JudgeNumbered(numbered, known, verdicts);
        }

        return verdicts;
    }

    private sealed record Numbered(SourceRelease Release, int First, int Last, HashSet<decimal> Markers, string? Group)
    {
        public decimal Min { get; } = Markers.Min();
        public decimal Max { get; } = Markers.Max();
        public bool SharesVolumeWith(Numbered other) => First <= other.Last && other.First <= Last;
    }

    private static void JudgeNumbered(
        List<Numbered> releases, List<KnownChapter> known, Dictionary<SourceRelease, ReleaseVerdict> verdicts)
    {
        var numbers = known.Select(c => c.Number).ToHashSet();
        var volumes = known.Where(c => c.Volume is not null).ToLookup(c => c.Number, c => c.Volume!.Value);
        (int Placed, int Agreeing) Placement(Numbered r)
        {
            var placed = r.Markers.Where(volumes.Contains).ToList();
            return (placed.Count, placed.Count(n => volumes[n].Any(v => v >= r.First && v <= r.Last)));
        }

        bool Restarts(Numbered r) => r.First > 1 && r.Min <= 1;
        bool FiledElsewhere(Numbered r) => Placement(r) is var (placed, agreeing) && agreeing * 2 < placed;

        var usable = releases.Where(r => !Restarts(r) && !FiledElsewhere(r)).ToList();
        var ambiguous = releases.Except(usable).ToHashSet<Numbered>(ReferenceEqualityComparer.Instance);
        foreach (var edition in usable.GroupBy(r => r.Group, StringComparer.OrdinalIgnoreCase))
        {
            var volumesOf = edition.ToList();
            for (var i = 0; i < volumesOf.Count; i++)
            {
                for (var j = i + 1; j < volumesOf.Count; j++)
                {
                    if (!volumesOf[i].SharesVolumeWith(volumesOf[j]) && volumesOf[i].Markers.Overlaps(volumesOf[j].Markers))
                    {
                        ambiguous.Add(volumesOf[i]);
                        ambiguous.Add(volumesOf[j]);
                    }
                }
            }
        }

        var confirmed = new List<Numbered>();
        foreach (var release in releases.OrderBy(r => r.First))
        {
            if (ambiguous.Contains(release))
            {
                verdicts[release.Release] = ReleaseVerdict.Ambiguous;
                continue;
            }

            if (StartsTheSeries(release, numbers) || FiledUnderItsVolume(release, Placement(release)) ||
                confirmed.Any(before => Continues(before, release)))
            {
                confirmed.Add(release);
                verdicts[release.Release] = ReleaseVerdict.Confirmed;
            }
            else
            {
                verdicts[release.Release] = ReleaseVerdict.Unconfirmed;
            }
        }
    }

    private static bool StartsTheSeries(Numbered release, HashSet<decimal> numbers) =>
        release.First == 1 && release.Min <= 1 &&
        release.Markers.Count(numbers.Contains) is var matches && matches >= MinMatches && matches * 2 >= release.Markers.Count;

    private static bool FiledUnderItsVolume(Numbered release, (int Placed, int Agreeing) placement) =>
        placement.Agreeing >= Math.Min(MinMatches, release.Markers.Count);

    /// <summary>
    /// The next volume, picking up where a confirmed one stopped. Whoever made it: groups take over from each
    /// other in the middle of a series.
    /// </summary>
    private static bool Continues(Numbered before, Numbered release) =>
        before.Last == release.First - 1 && release.Min > before.Max && release.Min - before.Max < 2;
}
