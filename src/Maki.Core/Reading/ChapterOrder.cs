using System.Runtime.InteropServices;
using Maki.Core.Parsing;

namespace Maki.Core.Reading;

/// <summary>
/// Reading order for a series' chapters: by number, one-shots last.
/// <para>
/// Where the numbers start over in each volume (<see cref="VolumeNumbering"/>) the volume
/// comes first, or volume 2's chapter 1 would sit beside volume 1's. A chapter without a volume then
/// comes after the volumes, a prologue before them, and a whole volume opens its own. The rest of this is for every other series.
/// </para>
/// <para>
/// A chapter 0 that belongs to a volume other than the one chapter 1 is in is a volume-level
/// entry, not a prologue. MangaFire lists whole-volume uploads as "Ch. 0" titled "Volume 9", and
/// sorting by number alone put that at the very top of the series. Such a chapter sorts at the
/// start of its own volume instead.
/// </para>
/// <para>
/// When no numbered chapter carries that volume, its start is estimated: between the starts of the
/// nearest known volumes on either side (volume 1 starting the series when there is none below),
/// after the last chapter of the highest known volume when it lies beyond them, and after every
/// numbered chapter when the series has no volumes at all. Anywhere is closer than first: a
/// "Volume 10" upload on a series with nothing read was offered as the place to start.
/// </para>
/// <para>
/// A whole volume without a number (<see cref="Maki.Core.Entities.Chapter.IsVolumeEntry"/>) sorts the
/// same way, so volume 11 leads on to the chapters after it. Beside chapters that name no volume it
/// comes first when they start past chapter 1 (volumes 1 to 10, then loose chapters from 81).
/// </para>
/// </summary>
public static class ChapterOrder
{
    /// <param name="byVolume">
    /// Whether the numbers of the series start over in each volume. Asked of the caller, since the chapters
    /// passed are often only some of the series and cannot show it.
    /// </param>
    public static List<T> Sort<T>(
        IEnumerable<T> chapters, Func<T, decimal?> number, Func<T, int?> volume, Func<T, bool> oneShot, Func<T, int> id,
        bool byVolume)
    {
        List<T> list = [.. chapters];
        Dictionary<int, (decimal Start, decimal End)>? volumes = null;
        decimal? highest = null;
        decimal? lowest = null;
        bool VolumeEntry(T c) => number(c) is null && volume(c) is not null && !oneShot(c);

        // The number a chapter sorts at, and whether it goes before (-1) or after (1) a chapter
        // with that same number.
        (decimal Key, int Side) Position(T c)
        {
            var entry = VolumeEntry(c);
            var n = number(c) ?? 0;
            if (n != 0)
            {
                return (n, 0);
            }

            if (volume(c) is not { } v || (v <= 1 && !entry))
            {
                return (0, -1);
            }

            var volumeStart = volumes ??= Volumes();
            if (entry && volumeStart.Count == 0)
            {
                return lowest is { } from && from <= 1 ? (highest!.Value, 1) : (0, -1);
            }

            if (v <= 1)
            {
                return (0, -1);
            }

            if (volumeStart.TryGetValue(v, out var own))
            {
                return (own.Start, -1);
            }

            var below = volumeStart.Keys.Where(k => k < v).DefaultIfEmpty(0).Max();
            var above = volumeStart.Keys.Where(k => k > v).DefaultIfEmpty(0).Min();
            if (above > 0)
            {
                var (fromVolume, fromNumber) = below > 0 ? (below, volumeStart[below].Start) : (1, 0m);
                var to = volumeStart[above].Start;
                return (fromNumber + (to - fromNumber) * (v - fromVolume) / (above - fromVolume), -1);
            }

            if (below > 0)
            {
                return (volumeStart[below].End, 1);
            }

            return highest is { } last ? (last, 1) : (0, -1);
        }

        // Only a volume-level entry asks, which most series have none of.
        Dictionary<int, (decimal Start, decimal End)> Volumes()
        {
            var found = new Dictionary<int, (decimal Start, decimal End)>();
            foreach (var c in list)
            {
                if (number(c) is not { } n || n <= 0)
                {
                    continue;
                }

                highest = highest is { } h ? Math.Max(h, n) : n;
                lowest = lowest is { } l ? Math.Min(l, n) : n;
                if (volume(c) is { } v)
                {
                    found[v] = found.TryGetValue(v, out var known)
                        ? (Math.Min(known.Start, n), Math.Max(known.End, n))
                        : (n, n);
                }
            }

            return found;
        }

        // The rails sort every chapter of a hundred series per request, so each key is worked out once.
        var keys = new SortKey[list.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            var c = list[i];
            var unnumbered = number(c) is null && !VolumeEntry(c);
            var (key, side) = unnumbered ? (0m, 0)
                : !byVolume ? Position(c)
                : number(c) is { } n ? (n, 0) : (decimal.MinValue, 0);
            keys[i] = new SortKey(unnumbered, VolumeNumbering.PartOf(number(c), volume(c), byVolume), key, side, volume(c), id(c), i);
        }

        keys.AsSpan().Sort(CollectionsMarshal.AsSpan(list));
        return list;
    }

    private readonly record struct SortKey(bool Unnumbered, int Part, decimal Key, int Side, int? Volume, int Id, int Index)
        : IComparable<SortKey>
    {
        public int CompareTo(SortKey other)
        {
            var order = Unnumbered.CompareTo(other.Unnumbered);
            if (order == 0) order = Part.CompareTo(other.Part);
            if (order == 0) order = Key.CompareTo(other.Key);
            if (order == 0) order = Side.CompareTo(other.Side);
            if (order == 0) order = Nullable.Compare(Volume, other.Volume);
            if (order == 0) order = Id.CompareTo(other.Id);
            return order == 0 ? Index.CompareTo(other.Index) : order;
        }
    }
}
