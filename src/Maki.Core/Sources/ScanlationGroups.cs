namespace Maki.Core.Sources;

// Source that exposes all per-group uploads so ScanlationGroupChoice can pick one per chapter.
public interface IScanlationGroupSource : ISource
{
    Task<IReadOnlyList<SourceChapter>> ListUploadsAsync(
        string sourceSeriesId, string? languageFilter, CancellationToken ct = default);
}

public sealed record ScanlationGroupPreference(IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked)
{
    public const int MaxNames = 50;
    public const int MaxNameLength = 100;
    public static readonly ScanlationGroupPreference None = new([], []);

    public bool IsEmpty => Preferred.Count == 0 && Blocked.Count == 0;

    // Length-prefixed cache key so names containing separators cannot collide.
    public string Key => IsEmpty
        ? string.Empty
        : $"p{KeyOf(Preferred.Select(Fold))}b{KeyOf(Blocked.Select(Fold).Order(StringComparer.Ordinal))}";

    public static string KeyOf(IEnumerable<string> names) => string.Concat(names.Select(n => $"{n.Length}:{n}"));

    public static ScanlationGroupPreference Of(IEnumerable<string?>? preferred, IEnumerable<string?>? blocked) =>
        new(Clean(preferred), Clean(blocked));

    // Series preferred replaces global; blocked lists combine; series overrides global on conflicts.
    public static ScanlationGroupPreference Combine(ScanlationGroupPreference global, ScanlationGroupPreference series)
    {
        var preferred = series.Preferred.Count > 0
            ? series.Preferred.ToList()
            : global.Preferred.Where(name => !Contains(series.Blocked, name)).ToList();
        var blocked = global.Blocked.Where(name => !Contains(series.Preferred, name))
            .Concat(series.Blocked).DistinctBy(Fold).ToList();
        return new ScanlationGroupPreference(preferred, blocked);
    }

    public static IEnumerable<string> Members(string? credit) =>
        string.IsNullOrWhiteSpace(credit)
            ? []
            : credit.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool IsBlocked(string? credit) =>
        Blocked.Count > 0 && credit is not null &&
        (Contains(Blocked, credit) || Members(credit).Any(m => Contains(Blocked, m)));

    public int? Rank(string? credit)
    {
        if (credit is null) return null;
        for (var i = 0; i < Preferred.Count; i++)
            if (Same(Preferred[i], credit) || Members(credit).Any(m => Same(Preferred[i], m)))
                return i;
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

public enum UploadPickReason { Only, Preferred, Kept, Complete, HumanTranslation, MainGroup, Earliest }

public sealed record UploadPick(SourceChapter Upload, UploadPickReason Reason);

public static class ScanlationGroupChoice
{
    public const double StubRatio = 0.35;
    public const int StubMinMedian = 8;
    public const int StubFloor = 3;
    public const int StripMinChapters = 3;

    public static List<SourceChapter> Pick(
        IEnumerable<SourceChapter> uploads, ScanlationGroupPreference groups, IReadOnlySet<string>? kept = null) =>
        Decide(uploads, groups, kept).Select(p => p.Upload).ToList();

    public static List<UploadPick> Decide(
        IEnumerable<SourceChapter> uploads, ScanlationGroupPreference groups, IReadOnlySet<string>? kept = null)
    {
        var open = uploads.Where(u => !groups.IsBlocked(u.Group)).Select(Prepared).ToList();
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

    // Group by chapter identity; split by volume only when uploads disagree on volume.
    private static IEnumerable<List<SourceChapter>> Chapters(IEnumerable<SourceChapter> uploads)
    {
        foreach (var same in uploads.GroupBy(ChapterKey))
        {
            if (same.Select(u => u.Volume).OfType<int>().Distinct().Count() <= 1)
                yield return [.. same];
            else
                foreach (var byVolume in same.GroupBy(u => u.Volume))
                    yield return [.. byVolume];
        }
    }

    private static SourceChapter Prepared(SourceChapter upload) =>
        ChapterIdentity.Labelled(upload) with { Language = SourceLanguages.Canonical(upload.Language) };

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
            machine = verdicts[credit] = ScanlationGroupMachineTranslation.Of(upload.Group);

        var language = SourceLanguages.Canonical(upload.Language);
        var band = ScanlationGroupPreference.Members(upload.Group)
            .Select(m => bands.GetValueOrDefault((language, Fold(m))))
            .DefaultIfEmpty(0).Max();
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

    public static bool IsStub(SourceChapter upload, IReadOnlyList<SourceChapter> chapter) =>
        Judge(upload, chapter) == true;

    private static bool? Judge(SourceChapter upload, IReadOnlyList<SourceChapter> chapter)
    {
        if (upload.PageCount is not { } pages || pages <= 0) return null;
        var others = chapter
            .Where(u => !ReferenceEquals(u, upload) && u.PageCount is > 0)
            .Select(u => (double)u.PageCount!.Value)
            .Order().ToList();
        if (others.Count == 0) return null;

        var half = others.Count / 2;
        var median = others.Count % 2 == 1 ? others[half] : (others[half - 1] + others[half]) / 2;
        return median >= StubMinMedian ? pages < Math.Max(StubFloor, median * StubRatio) : null;
    }

    // Exempts tall-strip groups (short in >= StripMinChapters and >= 50% of judged chapters).
    private static HashSet<SourceChapter> Stubs(IEnumerable<List<SourceChapter>> chapters)
    {
        var stubs = new HashSet<SourceChapter>(ReferenceEqualityComparer.Instance);
        var tally = new Dictionary<string, (int Judged, int Stubs)>(StringComparer.Ordinal);
        foreach (var chapter in chapters)
        {
            foreach (var upload in chapter)
            {
                if (Judge(upload, chapter) is not { } stub) continue;
                var credit = Fold(upload.Group ?? string.Empty);
                var (judged, stubbed) = tally.GetValueOrDefault(credit);
                tally[credit] = (judged + 1, stubbed + (stub ? 1 : 0));
                if (stub) stubs.Add(upload);
            }
        }

        stubs.RemoveWhere(u => tally[Fold(u.Group ?? string.Empty)] is var (judged, stubbed) &&
                               stubbed >= StripMinChapters && stubbed * 2 >= judged);
        return stubs;
    }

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

    public static int BandOf(int chapters, int total) => total <= 0 || chapters <= 0 ? 0
        : ((double)chapters / total) switch { >= 0.60 => 3, >= 0.25 => 2, >= 0.05 => 1, _ => 0 };

    private static string Fold(string member) => member.Trim().ToUpperInvariant();

    public static IEnumerable<string> Kept(string linkUpload, string? parts, bool hasFile, string? fileUpload = null)
    {
        var folded = ChapterFoldPart.Parse(parts).Select(p => p.SourceChapterId);
        var own = string.IsNullOrEmpty(fileUpload) ? linkUpload : fileUpload;
        return hasFile && !string.IsNullOrEmpty(own) ? folded.Append(own) : folded;
    }

    public static List<SourceChapter> Withheld(IReadOnlyCollection<SourceChapter> uploads, ScanlationGroupPreference groups)
    {
        if (groups.Blocked.Count == 0) return [];
        var listed = uploads.Where(u => !groups.IsBlocked(u.Group)).Select(u => ChapterKey(Prepared(u))).ToHashSet();
        return SourceChapterList.Normalize(uploads.Where(u => groups.IsBlocked(u.Group)))
            .Where(c => !listed.Contains(ChapterKey(c))).ToList();
    }

    public static List<(string Name, int Chapters)> Seen(IEnumerable<SourceChapter> uploads) =>
        uploads
            .SelectMany(u => ScanlationGroupPreference.Members(u.Group).Select(name => (name, chapter: ChapterKey(Prepared(u)))))
            .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.First().name, g.Select(x => x.chapter).Distinct().Count()))
            .OrderByDescending(x => x.Item2)
            .ThenBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
