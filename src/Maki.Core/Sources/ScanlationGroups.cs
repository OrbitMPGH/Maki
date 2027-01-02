namespace Maki.Core.Sources;

/// <summary>
/// A source that lists the same chapter once per scanlation group's upload (MangaDex). It hands over
/// every upload, and <see cref="ScanlationGroupChoice"/> picks one per chapter under the user's
/// preferred and blocked groups, so the choice works the same for any such source.
/// <see cref="ISource.ListChaptersAsync"/> stays the pick with no preference.
/// </summary>
public interface IScanlationGroupSource : ISource
{
    /// <summary>Every upload, one entry per group's copy, not deduplicated.</summary>
    Task<IReadOnlyList<SourceChapter>> ListUploadsAsync(
        string sourceSeriesId, string? languageFilter, CancellationToken ct = default);
}

/// <summary>
/// Preferred groups, in order, and blocked groups. Names compare case-insensitively and match a
/// member of a joint upload ("A, B") as well as the whole credit.
/// </summary>
public sealed record ScanlationGroupPreference(IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked)
{
    public const int MaxNames = 50;
    public const int MaxNameLength = 100;

    public static readonly ScanlationGroupPreference None = new([], []);

    public bool IsEmpty => Preferred.Count == 0 && Blocked.Count == 0;

    /// <summary>
    /// Stable text for a cache key; empty for <see cref="None"/>. Every name is length-prefixed, so no
    /// name can pass for a separator ("A|B" and "A", "B" differ).
    /// </summary>
    public string Key => IsEmpty
        ? string.Empty
        : $"p{KeyOf(Preferred.Select(Fold))}b{KeyOf(Blocked.Select(Fold).Order(StringComparer.Ordinal))}";

    /// <summary>Names joined so that no two different lists give the same text.</summary>
    public static string KeyOf(IEnumerable<string> names) =>
        string.Concat(names.Select(n => $"{n.Length}:{n}"));

    /// <summary>Trimmed, blanks dropped, duplicates dropped (first kept), capped.</summary>
    public static ScanlationGroupPreference Of(IEnumerable<string?>? preferred, IEnumerable<string?>? blocked) =>
        new(Clean(preferred), Clean(blocked));

    /// <summary>
    /// What applies to one series: its own preferred list replaces the global one when it has any,
    /// blocked lists add up, and on a conflict the series wins (a name it prefers is never blocked by
    /// the global list, and a name it blocks is dropped from an inherited preferred list).
    /// </summary>
    public static ScanlationGroupPreference Combine(ScanlationGroupPreference global, ScanlationGroupPreference series)
    {
        var preferred = series.Preferred.Count > 0
            ? series.Preferred.ToList()
            : global.Preferred.Where(name => !Contains(series.Blocked, name)).ToList();
        var blocked = global.Blocked.Where(name => !Contains(series.Preferred, name))
            .Concat(series.Blocked)
            .DistinctBy(Fold)
            .ToList();
        return new ScanlationGroupPreference(preferred, blocked);
    }

    /// <summary>The members of a group credit: "A, B" for a joint release is two groups.</summary>
    public static IEnumerable<string> Members(string? credit) =>
        string.IsNullOrWhiteSpace(credit)
            ? []
            : credit.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool IsBlocked(string? credit) =>
        Blocked.Count > 0 && credit is not null &&
        (Contains(Blocked, credit) || Members(credit).Any(m => Contains(Blocked, m)));

    /// <summary>Index of the first preferred group the credit names, or null when it names none.</summary>
    public int? Rank(string? credit)
    {
        if (credit is null)
        {
            return null;
        }

        for (var i = 0; i < Preferred.Count; i++)
        {
            if (Same(Preferred[i], credit) || Members(credit).Any(m => Same(Preferred[i], m)))
            {
                return i;
            }
        }

        return null;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Contains(IEnumerable<string> names, string name) => names.Any(n => Same(n, name));

    private static string Fold(string name) => name.Trim().ToUpperInvariant();

    private static List<string> Clean(IEnumerable<string?>? names) =>
        (names ?? [])
            .Select(n => n?.Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!.Length > MaxNameLength ? n[..MaxNameLength] : n)
            .DistinctBy(Fold)
            .Take(MaxNames)
            .ToList();
}

/// <summary>Why an upload was taken over the other uploads of its chapter: the first rule that told them apart.</summary>
public enum UploadPickReason
{
    /// <summary>No other upload of the chapter was left to choose from.</summary>
    Only,
    Preferred,
    /// <summary>The chapter has a file (or is folded), and the upload its link names stays.</summary>
    Kept,
    /// <summary>The others were incomplete stubs.</summary>
    Complete,
    /// <summary>The others were machine translations.</summary>
    HumanTranslation,
    /// <summary>Its group translated more of the series, by band.</summary>
    MainGroup,
    Earliest,
}

/// <param name="Upload">The upload taken, as <see cref="SourceChapterList"/> normalizes it.</param>
public sealed record UploadPick(SourceChapter Upload, UploadPickReason Reason);

/// <summary>Which upload of a chapter a source lists, given the uploads and a group preference.</summary>
public static class ScanlationGroupChoice
{
    /// <summary>A group's share of the series' chapters, banded so a near tie never decides. AIO's census bands.</summary>
    private static readonly (double Share, int Band)[] ShareBands = [(0.60, 3), (0.25, 2), (0.05, 1)];

    /// <summary>An upload under this share of the median of the chapter's other uploads is a stub.</summary>
    public const double StubRatio = 0.35;

    /// <summary>Below this median a short chapter cannot be told from a stub.</summary>
    public const int StubMinMedian = 8;

    public const int StubFloor = 3;

    /// <summary>
    /// A group short in at least half the chapters it can be judged in, and in this many at least,
    /// uploads tall strips rather than stubs (MangaDex's Heaven Official's Blessing: 4 pages of 6,000
    /// to 13,000 pixels against another group's 14 to 32).
    /// </summary>
    public const int StripMinChapters = 3;

    /// <summary>
    /// One upload per chapter. A chapter whose every upload is blocked is left out, so another source
    /// can supply it. Among the rest, in order: the first preferred group; the upload in
    /// <paramref name="kept"/> (see <see cref="Kept"/>); a complete upload over a stub; a human
    /// translation over a machine one; the group with the larger share of the series, banded; the
    /// earliest upload; the lowest id. The bands and the id keep the pick stable across refreshes.
    /// </summary>
    public static List<SourceChapter> Pick(
        IEnumerable<SourceChapter> uploads, ScanlationGroupPreference groups, IReadOnlySet<string>? kept = null) =>
        Decide(uploads, groups, kept).Select(p => p.Upload).ToList();

    /// <summary>
    /// As <see cref="Pick"/>, with the reason each upload was taken. Uploads are one chapter when they
    /// share number and language (title for an unnumbered one), as a Maki chapter does: an upload with
    /// no volume joins the uploads that tag one, and the one taken carries that volume. Only uploads
    /// tagging two different volumes stay apart (<see cref="Chapters"/>).
    /// </summary>
    public static List<UploadPick> Decide(
        IEnumerable<SourceChapter> uploads, ScanlationGroupPreference groups, IReadOnlySet<string>? kept = null)
    {
        var open = SourceChapterList.NumberRepeats([.. uploads]).Where(u => !groups.IsBlocked(u.Group)).Select(Prepared).ToList();
        var bands = Bands(open);
        var chapters = Chapters(open).ToList();
        var stubs = Stubs(chapters);
        var verdicts = new Dictionary<string, MachineTranslation>(StringComparer.Ordinal);
        var picks = new Dictionary<string, UploadPick>(StringComparer.Ordinal);

        foreach (var chapter in chapters)
        {
            var ranked = chapter.Select(u => Rank(u, groups, kept, bands, verdicts, stubs)).ToList();
            var order = Order(ranked, withKept: true);
            var plain = Order(ranked, withKept: false);
            var winner = order[0];
            var reason = ranked.Count == 1 ? UploadPickReason.Only
                : !ReferenceEquals(plain[0], winner) ? UploadPickReason.Kept
                : Reason(winner, plain[1]);
            var upload = winner.Upload.Volume is null &&
                         chapter.Select(u => u.Volume).OfType<int>().Distinct().ToList() is [var volume]
                ? winner.Upload with { Volume = volume }
                : winner.Upload;
            picks[upload.SourceChapterId] = new UploadPick(upload, reason);
        }

        return [.. SourceChapterList.Normalize(picks.Values.Select(p => p.Upload))
            .Select(c => picks[c.SourceChapterId] with { Upload = c })];
    }

    /// <summary>
    /// The uploads of each chapter, in listing order: those sharing <see cref="ChapterKey"/>, split by
    /// volume only when two of them tag different volumes (then the untagged ones are a chapter of their own).
    /// </summary>
    private static IEnumerable<List<SourceChapter>> Chapters(IEnumerable<SourceChapter> uploads)
    {
        foreach (var same in uploads.GroupBy(ChapterKey))
        {
            if (same.Select(u => u.Volume).OfType<int>().Distinct().Count() <= 1)
            {
                yield return [.. same];
                continue;
            }

            foreach (var byVolume in same.GroupBy(u => u.Volume))
            {
                yield return [.. byVolume];
            }
        }
    }

    private static SourceChapter Prepared(SourceChapter upload) =>
        ChapterIdentity.Labelled(upload) with { Language = SourceLanguages.Canonical(upload.Language) };

    /// <summary>A Maki chapter's identity: number and language, or the title of an unnumbered one; never the volume.</summary>
    private static (decimal? Number, string Language, string? Title) ChapterKey(SourceChapter c) =>
        (c.Number, SourceLanguages.Canonical(c.Language), c.Number is null ? c.Title?.ToUpperInvariant() : null);

    private sealed record Ranked(
        SourceChapter Upload, int Preferred, bool Kept, bool Stub, MachineTranslation Machine, int Band);

    private static Ranked Rank(
        SourceChapter upload, ScanlationGroupPreference groups,
        IReadOnlySet<string>? kept, IReadOnlyDictionary<(string Language, string Member), int> bands,
        Dictionary<string, MachineTranslation> verdicts, IReadOnlySet<SourceChapter> stubs)
    {
        var credit = upload.Group ?? string.Empty;
        if (!verdicts.TryGetValue(credit, out var machine))
        {
            machine = verdicts[credit] = ScanlationGroupMachineTranslation.Of(upload.Group);
        }

        var language = SourceLanguages.Canonical(upload.Language);
        var band = ScanlationGroupPreference.Members(upload.Group)
            .Select(m => bands.GetValueOrDefault((language, Fold(m))))
            .DefaultIfEmpty(0)
            .Max();
        return new Ranked(upload, groups.Rank(upload.Group) ?? int.MaxValue,
            kept?.Contains(upload.SourceChapterId) == true, stubs.Contains(upload), machine, band);
    }

    private static List<Ranked> Order(List<Ranked> ranked, bool withKept) =>
        [.. ranked
            .OrderBy(r => r.Preferred)
            .ThenBy(r => withKept && r.Kept ? 0 : 1)
            .ThenBy(r => r.Stub ? 1 : 0)
            .ThenBy(r => r.Machine)
            .ThenByDescending(r => r.Band)
            .ThenBy(r => r.Upload.ReleaseDate ?? DateTime.MaxValue)
            .ThenBy(r => r.Upload.SourceChapterId, StringComparer.Ordinal)];

    private static UploadPickReason Reason(Ranked winner, Ranked next) =>
        winner.Preferred != next.Preferred ? UploadPickReason.Preferred
        : winner.Stub != next.Stub ? UploadPickReason.Complete
        : winner.Machine != next.Machine ? UploadPickReason.HumanTranslation
        : winner.Band != next.Band ? UploadPickReason.MainGroup
        : UploadPickReason.Earliest;

    /// <summary>
    /// Fewer pages than <see cref="StubRatio"/> of the median of the chapter's other uploads, when that
    /// median is at least <see cref="StubMinMedian"/>, and never under a floor of <see cref="StubFloor"/>.
    /// Page counts alone: <see cref="Decide"/> also lets off a group that uploads tall strips (<see cref="Stubs"/>).
    /// </summary>
    public static bool IsStub(SourceChapter upload, IReadOnlyList<SourceChapter> chapter) =>
        Judge(upload, chapter) == true;

    /// <summary><see cref="IsStub"/>, or null when the chapter's other uploads give nothing to judge by.</summary>
    private static bool? Judge(SourceChapter upload, IReadOnlyList<SourceChapter> chapter)
    {
        if (upload.PageCount is not { } pages || pages <= 0)
        {
            return null;
        }

        var others = chapter
            .Where(u => !ReferenceEquals(u, upload) && u.PageCount is > 0)
            .Select(u => (double)u.PageCount!.Value)
            .Order()
            .ToList();
        if (others.Count == 0)
        {
            return null;
        }

        var half = others.Count / 2;
        var median = others.Count % 2 == 1 ? others[half] : (others[half - 1] + others[half]) / 2;
        return median >= StubMinMedian ? pages < Math.Max(StubFloor, median * StubRatio) : null;
    }

    /// <summary>
    /// The series' stubs: every upload <see cref="IsStub"/> calls one, except those of a credit that is a
    /// stub in at least half the chapters it can be judged in and in <see cref="StripMinChapters"/> at
    /// least. Such a group cuts its chapters into a few tall strips, whole at a fraction of the others' pages.
    /// </summary>
    private static HashSet<SourceChapter> Stubs(IEnumerable<List<SourceChapter>> chapters)
    {
        var stubs = new HashSet<SourceChapter>(ReferenceEqualityComparer.Instance);
        var tally = new Dictionary<string, (int Judged, int Stubs)>(StringComparer.Ordinal);
        foreach (var chapter in chapters)
        {
            foreach (var upload in chapter)
            {
                if (Judge(upload, chapter) is not { } stub)
                {
                    continue;
                }

                var credit = Fold(upload.Group ?? string.Empty);
                var (judged, stubbed) = tally.GetValueOrDefault(credit);
                tally[credit] = (judged + 1, stubbed + (stub ? 1 : 0));
                if (stub)
                {
                    stubs.Add(upload);
                }
            }
        }

        stubs.RemoveWhere(u => tally[Fold(u.Group ?? string.Empty)] is var (judged, stubbed) &&
                               stubbed >= StripMinChapters && stubbed * 2 >= judged);
        return stubs;
    }

    /// <summary>
    /// Each group's share band per language: the chapters it has an upload of, over the chapters the
    /// series has in that language, counted by <see cref="ChapterKey"/> so volume tags never split a chapter.
    /// A joint credit counts for each member.
    /// </summary>
    private static Dictionary<(string Language, string Member), int> Bands(IReadOnlyCollection<SourceChapter> uploads)
    {
        var totals = uploads
            .GroupBy(u => SourceLanguages.Canonical(u.Language), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(ChapterKey).Distinct().Count(), StringComparer.Ordinal);
        return uploads
            .SelectMany(u => ScanlationGroupPreference.Members(u.Group)
                .Select(m => (Language: SourceLanguages.Canonical(u.Language), Member: Fold(m), Chapter: ChapterKey(u))))
            .GroupBy(x => (x.Language, x.Member))
            .ToDictionary(g => g.Key, g => BandOf(g.Select(x => x.Chapter).Distinct().Count(), totals[g.Key.Language]));
    }

    /// <summary>A group's share band in one language, 0 to 3.</summary>
    public static int BandOf(int chapters, int total)
    {
        if (total <= 0 || chapters <= 0)
        {
            return 0;
        }

        var share = (double)chapters / total;
        foreach (var (threshold, band) in ShareBands)
        {
            if (share >= threshold)
            {
                return band;
            }
        }

        return 0;
    }

    private static string Fold(string member) => member.Trim().ToUpperInvariant();

    /// <summary>
    /// The uploads a chapter keeps whatever the group share, stubs and machine translation say: while it
    /// has a file, the upload the file came from (<paramref name="fileUpload"/>, the file's
    /// <c>ChapterFile.SourceChapterId</c> when this mapping's source made it), else the one its link
    /// names; and every part of a folded chapter, since the fold was decided on those pages. Only a
    /// preferred group's upload or a block moves them.
    /// </summary>
    public static IEnumerable<string> Kept(string linkUpload, string? parts, bool hasFile, string? fileUpload = null)
    {
        var folded = Entities.ChapterFoldPart.Parse(parts).Select(p => p.SourceChapterId);
        var own = string.IsNullOrEmpty(fileUpload) ? linkUpload : fileUpload;
        return hasFile && !string.IsNullOrEmpty(own) ? folded.Append(own) : folded;
    }

    /// <summary>Chapters the source lists only through blocked groups, so <see cref="Pick"/> left them out.</summary>
    public static List<SourceChapter> Withheld(IReadOnlyCollection<SourceChapter> uploads, ScanlationGroupPreference groups)
    {
        if (groups.Blocked.Count == 0)
        {
            return [];
        }

        var listed = uploads.Where(u => !groups.IsBlocked(u.Group)).Select(u => ChapterKey(Prepared(u))).ToHashSet();
        return SourceChapterList.Normalize(uploads.Where(u => groups.IsBlocked(u.Group)))
            .Where(c => !listed.Contains(ChapterKey(c)))
            .ToList();
    }

    /// <summary>The group names a series' uploads carry, joint credits split, with how many chapters each one has.</summary>
    public static List<(string Name, int Chapters)> Seen(IEnumerable<SourceChapter> uploads) =>
        uploads
            .SelectMany(u => ScanlationGroupPreference.Members(u.Group).Select(name => (name, chapter: ChapterKey(Prepared(u)))))
            .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.First().name, g.Select(x => x.chapter).Distinct().Count()))
            .OrderByDescending(x => x.Item2)
            .ThenBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();

}
