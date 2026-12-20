namespace Maki.Core.Entities;

public class Chapter {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public decimal? Number { get; set; }
    public string? NumberRaw { get; set; }
    public int? Volume { get; set; }
    public string? Title { get; set; }
    public bool IsOneShot { get; set; }
    public string Language { get; set; } = "en";
    public DateTime? ReleaseDate { get; set; }
    public bool Wanted { get; set; } = true;
    public int? ChapterFileId { get; set; }
    public ChapterFile? ChapterFile { get; set; }
    public DateTime? FileRemovedAt { get; set; }
    public bool FileAutoRemoved { get; set; }
    public DateTime? DelistedAt { get; set; }
    public DateTime? EditedAt { get; set; }
    [JsonIgnore]
    public List<ChapterSourceLink> SourceLinks { get; set; } = [];
    public static bool IsMissing(Chapter c) => c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null;
    public static bool IsRemoved(Chapter c) => c.ChapterFileId == null && c.FileRemovedAt != null;
    public static bool IsVolumeEntry(Chapter c) => c.Number is null && !c.IsOneShot && c.Volume is not null;
    public static bool IsSpecial(decimal? number) => number is { } n && n % 1 != 0;
    public static bool WantedUnder(NewChapterMonitorMode mode, decimal? number, bool skipSpecials, bool skipChapterZero = false) =>
        !(skipChapterZero && number == 0) && mode switch {
            NewChapterMonitorMode.All => true,
            NewChapterMonitorMode.MainOnly => !IsSpecial(number),
            NewChapterMonitorMode.Smart => !skipSpecials || !IsSpecial(number),
            _ => false // None
        };
    public static List<int> NextWanted(IEnumerable<Chapter> chapters, int count, IReadOnlySet<int>? skip = null) =>
        chapters.Where(c => IsMissing(c) && (skip is null || !skip.Contains(c.Id)))
            .OrderBy(c => c.Number ?? decimal.MaxValue)
            .ThenBy(c => c.Id)
            .Take(count)
            .Select(c => c.Id)
            .ToList();
}
