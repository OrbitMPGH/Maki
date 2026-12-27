using Maki.Core.Scrobbling;

namespace Maki.Core.Kavita;

/// <summary>
/// Which Kavita chapters stand for chapters read in Maki, and how far into each. Kavita has no chapter
/// number for a volume file (its one chapter is numbered -100000) or for a one-shot (a special), and the
/// same number can come back in every volume, so the number alone is not enough.
/// </summary>
public static class KavitaPushPlan
{
    /// <param name="FileVolume">The volumes the chapter's file is named after, when it is a volume file.</param>
    public sealed record LocalChapter(
        int Id, decimal? Number, int? Volume, string Language, bool IsOneShot, int? FileId, (int From, int To)? FileVolume, bool Completed);

    /// <param name="Page">How many of the chapter's pages are read.</param>
    /// <param name="Whole">Whether that is all of them.</param>
    public sealed record Target(int VolumeId, int ChapterId, int Page, bool Whole);

    /// <summary>
    /// The writes Kavita needs for <paramref name="read"/>. What Kavita already has as read, or further
    /// along, is left out, and so is a chapter that cannot be told apart from another one.
    /// </summary>
    /// <param name="local">Every chapter of the series.</param>
    public static List<Target> For(
        IReadOnlyList<KavitaProgress.KavitaVolumeDto> volumes, IReadOnlyList<LocalChapter> local,
        IReadOnlySet<int> read,
        IReadOnlyDictionary<int, VolumeChapterProgress.ChapterFileBoundaries>? boundariesByVolume = null)
    {
        var items = volumes
            .SelectMany(v => (v.Chapters ?? []).Select(c => new Item(v, c)))
            .Where(i => i.Chapter is { Id: > 0, Pages: > 0 })
            .ToList();
        var targets = new Dictionary<int, Target>();
        var repeated = KavitaProgress.RepeatedNumbers(local.Select(c => (c.Number, c.Volume, c.Language)));
        var byNumber = Numbers(items);
        var ranges = items.Where(IsRange).ToList();
        var byFile = local.Where(c => c.FileId is not null).ToLookup(c => c.FileId);

        foreach (var chapter in local.Where(c => read.Contains(c.Id)))
        {
            if (chapter.IsOneShot && local.Count == 1 && items.Count == 1)
            {
                Add(items[0], items[0].Chapter.Pages);
            }
            else if (chapter.FileVolume is { } volume)
            {
                if (VolumeFile(items, volume) is { } file)
                {
                    Add(file, PagesRead(file, volume, [.. byFile[chapter.FileId]]));
                }
            }
            else if (chapter.Number is { } number)
            {
                if (Numbered([.. byNumber[Math.Round(number, 3)]], chapter, repeated.Contains(number)) is { } numbered)
                {
                    Add(numbered, numbered.Chapter.Pages);
                }
                else if (!repeated.Contains(number) && ranges.Where(r => Holds(r, number)).Take(2).ToList() is [var range] &&
                         local.Where(c => c.Number is { } n && Holds(range, n)).All(Done))
                {
                    // "1-5" is one item in Kavita, and marking it marks all five.
                    Add(range, range.Chapter.Pages);
                }
            }
        }

        return [.. targets.Values];

        void Add(Item item, int page)
        {
            if (page > item.Chapter.PagesRead)
            {
                targets[item.Chapter.Id] = new Target(item.Volume.Id, item.Chapter.Id, page, page >= item.Chapter.Pages);
            }
        }

        // Only as far as every chapter before is read too: Kavita counts pages from the front, so more would
        // come back as reads of the chapters that were skipped.
        int PagesRead(Item file, (int From, int To) volume, List<LocalChapter> inFile)
        {
            if (inFile.All(Done))
            {
                return file.Chapter.Pages;
            }

            if (volume.From != volume.To || boundariesByVolume?.GetValueOrDefault(volume.From) is not { } inside)
            {
                return 0;
            }

            if (inside.Boundaries.Count == 0)
            {
                return 0;
            }

            var gap = inside.Boundaries.Where(b => !inFile.Any(c => c.Number == b.Chapter && Done(c))).Select(b => (int?)b.PageIndex).FirstOrDefault();
            // No gap leaves an extra without a chapter mark as the only unread part.
            return Math.Min(gap ?? int.MaxValue, file.Chapter.Pages - 1);
        }

        bool Done(LocalChapter c) => c.Completed || read.Contains(c.Id);
    }

    private sealed record Item(KavitaProgress.KavitaVolumeDto Volume, KavitaProgress.KavitaChapterDto Chapter);

    private static Item? VolumeFile(List<Item> items, (int From, int To) volume)
    {
        var files = items
            .Where(i => !i.Chapter.IsSpecial && !KavitaProgress.IsChapterNumber(i.Chapter, i.Volume) &&
                        i.Volume.Number == volume.From && (i.Volume.MaxNumber ?? i.Volume.Number) == volume.To)
            .Take(2)
            .ToList();
        return files.Count == 1 ? files[0] : null;
    }

    private static bool IsNumbered(Item i) =>
        !i.Chapter.IsSpecial && i.Chapter.Number is > -1 and < 1e6 && KavitaProgress.IsChapterNumber(i.Chapter, i.Volume);

    private static bool IsRange(Item i) => IsNumbered(i) && i.Chapter.MaxNumber > i.Chapter.Number;

    private static bool Holds(Item range, decimal number) =>
        range.Chapter.Number <= (double)number && (double)number <= range.Chapter.MaxNumber;

    private static ILookup<decimal, Item> Numbers(List<Item> items) => items
        .Where(i => IsNumbered(i) && !IsRange(i))
        .ToLookup(i => Math.Round((decimal)i.Chapter.Number!.Value, 3));

    private static Item? Numbered(List<Item> same, LocalChapter chapter, bool repeated)
    {
        var inVolume = same.Where(i => i.Volume.Number == chapter.Volume).Take(2).ToList();
        if (repeated)
        {
            return inVolume.Count == 1 ? inVolume[0] : null;
        }

        return same.Count == 1 ? same[0]
            : inVolume.Count == 1 ? inVolume[0]
            : same.Where(i => !KavitaProgress.IsVolumeNumber(i.Volume.Number)).Take(2).ToList() is [var loose] ? loose
            : null;
    }
}
