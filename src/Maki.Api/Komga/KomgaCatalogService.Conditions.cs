using System.Globalization;
using System.Linq.Expressions;
using System.Xml;
using Maki.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Maki.Api.Komga;

/// <summary>
/// The part of a list API search that has no flat form. A series is tested in memory, as its genres and
/// tags are JSON; a book in SQL, as there can be one for every chapter on disk. A field without a test
/// comes back as null and is left out, together with the <c>anyOf</c> it stands in.
/// </summary>
public partial class KomgaCatalogService
{
    private sealed record SeriesFacts(
        Dictionary<int, (int Read, int InProgress)> Counts, ILookup<int, string> Languages);

    private async Task<SeriesFacts> SeriesFactsAsync(IReadOnlyList<KomgaCondition> conditions, CancellationToken ct) => new(
        await ProgressCountsAsync(ct),
        (conditions.Any(c => Mentions(c, x => x.Language is not null))
            ? await db.Chapters.AsNoTracking().Where(c => c.ChapterFileId != null && c.Language != "")
                .Select(c => new { c.SeriesId, c.Language }).Distinct().ToListAsync(ct)
            : []).ToLookup(c => c.SeriesId, c => c.Language));

    private static bool Mentions(KomgaCondition condition, Func<KomgaCondition, bool> field) =>
        field(condition) || (condition.AllOf ?? []).Concat(condition.AnyOf ?? []).Any(c => Mentions(c, field));

    private static TTest? Test<TTest>(
        KomgaCondition condition, Func<KomgaCondition, TTest?> leaf, Func<TTest, TTest, TTest> and,
        Func<TTest, TTest, TTest> or) where TTest : class
    {
        var parts = (condition.AllOf ?? []).Select(c => Test(c, leaf, and, or)).ToList();
        if (condition.AnyOf is { Count: > 0 } alternatives)
        {
            var tests = alternatives.Select(c => Test(c, leaf, and, or)).ToList();
            parts.Add(tests.All(t => t is not null) ? tests.OfType<TTest>().Aggregate(or) : null);
        }

        parts.Add(leaf(condition));
        var known = parts.OfType<TTest>().ToList();
        return known.Count == 0 ? null : known.Aggregate(and);
    }

    private static Func<SeriesRow, bool>? SeriesTest(KomgaCondition condition, SeriesFacts facts) =>
        Test<Func<SeriesRow, bool>>(condition, c => SeriesLeaf(c, facts), (a, b) => s => a(s) && b(s), (a, b) => s => a(s) || b(s));

    private static Func<SeriesRow, bool>? SeriesLeaf(KomgaCondition c, SeriesFacts facts) =>
        Among(c.LibraryId, s => [Id(s.RootFolderId)]) ??
        Among(c.SeriesId, s => [Id(s.Id)]) ??
        Among(c.ReadStatus, s => [ReadStatusOf(s, facts.Counts)]) ??
        Among(c.SeriesStatus, s => [StatusOf(s.Status)]) ??
        Among(c.Publisher, s => s.Publisher is { Length: > 0 } p ? [p] : []) ??
        Among(c.Genre, s => s.Genres) ??
        Among(c.Tag, s => s.Tags) ??
        Among(c.Language, s => facts.Languages[s.Id]) ??
        Among(c.Author is { } a ? new KomgaOperator<string>(a.Operator, a.Value?.Name) : null, s => AuthorsOf(s).Select(x => x.Name)) ??
        Among(c.AgeRating is { } r ? new KomgaOperator<string>(r.Operator, r.Value?.ToString()) : null, _ => []) ??
        Among(c.SharingLabel, _ => []) ??
        Flag<SeriesRow>(c.OneShot, _ => false) ??
        Flag<SeriesRow>(c.Complete, s => s.TotalChapters is { } total && s.BooksCount >= total) ??
        (Range(c.ReleaseDate) is { } range ? s => range.Holds(FirstDay(s.Year)) : null);

    private static DateTime? FirstDay(int? year) => year is > 0 and < 10000 ? new DateTime(year.Value, 1, 1) : null;

    private static Func<SeriesRow, bool>? Among(KomgaOperator<string>? op, Func<SeriesRow, IEnumerable<string>> values) =>
        (op?.Name, op?.Value) switch
        {
            ("is", { } v) => s => values(s).Contains(v, StringComparer.OrdinalIgnoreCase),
            ("isnot", { } v) => s => !values(s).Contains(v, StringComparer.OrdinalIgnoreCase),
            ("isnull", _) => s => !values(s).Any(),
            ("isnotnull", _) => s => values(s).Any(),
            _ => null,
        };

    private static Func<T, bool>? Flag<T>(KomgaOperator<string>? op, Func<T, bool> value) => op?.Name switch
    {
        "istrue" => value,
        "isfalse" => t => !value(t),
        _ => null,
    };

    /// <summary>A date test as the open span it accepts, <paramref name="Null"/> alone for a missing date.</summary>
    private sealed record DateRange(DateTime? After = null, DateTime? Before = null, bool? Null = null, bool Outside = false)
    {
        public bool Holds(DateTime? date) => Null is { } wanted
            ? date is null == wanted
            : date is { } d && ((After is null || d > After) && (Before is null || d < Before)) != Outside;
    }

    private static DateRange? Range(KomgaDateOperator? op)
    {
        var moment = DateTime.TryParse(op?.DateTime, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTime?)null;
        return op?.Name switch
        {
            "after" when moment is not null => new DateRange(After: moment),
            "before" when moment is not null => new DateRange(Before: moment),
            "isinthelast" when Since(op.Duration) is { } since => new DateRange(After: since),
            "isnotinthelast" when Since(op.Duration) is { } since => new DateRange(After: since, Outside: true),
            "isnull" => new DateRange(Null: true),
            "isnotnull" => new DateRange(Null: false),
            _ => null,
        };
    }

    private static DateTime? Since(string? duration)
    {
        try
        {
            return string.IsNullOrEmpty(duration) ? null : DateTime.UtcNow - XmlConvert.ToTimeSpan(duration);
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Tests for books. Tag and author are the series', since Maki keeps neither for a chapter.</summary>
    private async Task<List<Expression<Func<Chapter, bool>>>> BookTestsAsync(
        IReadOnlyList<KomgaCondition> conditions, IReadOnlyCollection<int>? seriesIds, CancellationToken ct)
    {
        List<SeriesRow> rows = [];
        SeriesFacts? facts = null;
        if (conditions.Any(c => Mentions(c, x => x.Tag is not null || x.Author is not null)))
        {
            rows = await SeriesRowsAsync(ct, overview: false);
            facts = new SeriesFacts([], Array.Empty<int>().ToLookup(i => i, _ => string.Empty));
        }

        // A place in a series, so it means something for one series only.
        var placed = seriesIds is { Count: 1 } && conditions.Any(c => Mentions(c, x => x.NumberSort is not null))
            ? (await PlaceAsync(seriesIds, ct)).Values.SelectMany(p => p).ToList()
            : null;

        return conditions
            .Select(c => Test<Expression<Func<Chapter, bool>>>(c, Leaf, (a, b) => Join(a, b, Expression.AndAlso),
                (a, b) => Join(a, b, Expression.OrElse)))
            .OfType<Expression<Func<Chapter, bool>>>()
            .ToList();

        Expression<Func<Chapter, bool>>? Leaf(KomgaCondition c)
        {
            if (c.Tag is not null || c.Author is not null)
            {
                return SeriesLeaf(new KomgaCondition(Tag: c.Tag, Author: c.Author), facts!) is { } test
                    ? InSeries(rows.Where(test).Select(s => s.Id).ToList())
                    : null;
            }

            if (KomgaNumberTest.From(c.NumberSort) is { } number)
            {
                return placed is null ? null : WithId(placed.Where(p => number.Accepts(p.NumberSort)).Select(p => p.Row.Id).ToList());
            }

            return Is(c.LibraryId, v => int.TryParse(v, out var id) ? b => b.Series!.RootFolderId == id : b => false) ??
                   Is(c.SeriesId, v => int.TryParse(v, out var id) ? b => b.SeriesId == id : b => false) ??
                   Is(c.ReadStatus, v => HasStatus([v])) ??
                   OneShot(c.OneShot) ??
                   Dated(c.ReleaseDate, b => b.ReleaseDate) ??
                   Dated(c.ReadDate, ReadDate());
        }

        static Expression<Func<Chapter, bool>>? OneShot(KomgaOperator<string>? op) => op?.Name switch
        {
            "istrue" => b => b.IsOneShot,
            "isfalse" => b => !b.IsOneShot,
            _ => null,
        };

        static Expression<Func<Chapter, bool>>? Is(KomgaOperator<string>? op, Func<string, Expression<Func<Chapter, bool>>> equal) =>
            (op?.Name, op?.Value) switch
            {
                ("is", { } v) => equal(v),
                ("isnot", { } v) => Not(equal(v)),
                _ => null,
            };
    }

    private static Expression<Func<Chapter, bool>> WithId(List<int> ids) => c => EF.Parameter(ids).Contains(c.Id);

    private static Expression<Func<Chapter, bool>> InSeries(List<int> ids) => c => EF.Parameter(ids).Contains(c.SeriesId);

    private static Expression<Func<Chapter, bool>>? Dated(
        KomgaDateOperator? op, Expression<Func<Chapter, DateTime?>> date)
    {
        if (Range(op) is not { } range)
        {
            return null;
        }

        var (after, before) = (range.After ?? DateTime.MinValue, range.Before ?? DateTime.MaxValue);
        Expression<Func<DateTime?, bool>> holds = range switch
        {
            { Null: true } => d => d == null,
            { Null: false } => d => d != null,
            { Outside: true } => d => d != null && !(d > after && d < before),
            _ => d => d > after && d < before,
        };
        return Expression.Lambda<Func<Chapter, bool>>(
            ReplacingExpressionVisitor.Replace(holds.Parameters[0], date.Body, holds.Body), date.Parameters);
    }

    private static Expression<Func<Chapter, bool>> Not(Expression<Func<Chapter, bool>> test) =>
        Expression.Lambda<Func<Chapter, bool>>(Expression.Not(test.Body), test.Parameters);

    private static Expression<Func<Chapter, bool>> Join(Expression<Func<Chapter, bool>> left,
        Expression<Func<Chapter, bool>> right, Func<Expression, Expression, Expression> how) =>
        Expression.Lambda<Func<Chapter, bool>>(
            how(left.Body, ReplacingExpressionVisitor.Replace(right.Parameters[0], left.Parameters[0], right.Body)),
            left.Parameters);

    /// <summary>When the user last read the chapter; null while <see cref="BookStatus"/> says unread.</summary>
    private Expression<Func<Chapter, DateTime?>> ReadDate() => c => db.ChapterProgress
        .Where(p => p.ChapterId == c.Id && (p.Completed || p.PageIndex > 0 || p.UnreadAt == null))
        .Select(p => (DateTime?)p.UpdatedAt).FirstOrDefault();

    private Expression<Func<Chapter, bool>> HasStatus(IReadOnlyCollection<string> statuses)
    {
        var read = statuses.Contains(Read, StringComparer.OrdinalIgnoreCase);
        var inProgress = statuses.Contains(InProgress, StringComparer.OrdinalIgnoreCase);
        var unread = statuses.Contains(Unread, StringComparer.OrdinalIgnoreCase);
        return c =>
            (read && db.ChapterProgress.Any(p => p.ChapterId == c.Id && p.Completed)) ||
            (inProgress && db.ChapterProgress.Any(p => p.ChapterId == c.Id && !p.Completed && (p.PageIndex > 0 || p.UnreadAt == null))) ||
            (unread && !db.ChapterProgress.Any(p => p.ChapterId == c.Id && (p.Completed || p.PageIndex > 0 || p.UnreadAt == null)));
    }

    private static bool Matches(SeriesRow s, KomgaText text) => text.Field switch
    {
        "tag" => s.Tags.Any(t => Contains(t, text.Text)),
        "genre" => s.Genres.Any(g => Contains(g, text.Text)),
        "publisher" => Contains(s.Publisher, text.Text),
        "author" => MatchesAuthor(s, text.Text),
        "writer" => Contains(s.AuthorStory, text.Text),
        "penciller" => Contains(s.AuthorArt, text.Text),
        "title" => MatchesTitle(s, text.Text),
        _ => MatchesTitle(s, text.Text) || MatchesAuthor(s, text.Text),
    };

    private static bool MatchesTitle(SeriesRow s, string needle) =>
        Contains(s.Title, needle) || Contains(s.SortTitle, needle) || Contains(s.OriginalTitle, needle) ||
        s.AltTitles.Any(a => Contains(a.Title, needle));

    private static bool MatchesAuthor(SeriesRow s, string needle) =>
        Contains(s.AuthorStory, needle) || Contains(s.AuthorArt, needle);

    /// <summary>
    /// A book whose series or own title holds the text, or whose file name starts with it: Komga titles a book
    /// after its file, so Kokomga looks one up that way.
    /// </summary>
    private async Task<Expression<Func<Chapter, bool>>> TitledAsync(string needle, IQueryable<Chapter> source, CancellationToken ct)
    {
        if (needle.All(char.IsAscii))
        {
            var literal = needle.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
            var pattern = $"%{literal}%";
            var (atRoot, inFolder, inWindowsFolder) = ($"{literal}%", $"%/{literal}%", $@"%\\{literal}%");
            return c =>
                EF.Functions.Like(c.Series!.Title, pattern, @"\") || EF.Functions.Like(c.Title, pattern, @"\") ||
                EF.Functions.Like(c.ChapterFile!.RelativePath, atRoot, @"\") ||
                EF.Functions.Like(c.ChapterFile!.RelativePath, inFolder, @"\") ||
                EF.Functions.Like(c.ChapterFile!.RelativePath, inWindowsFolder, @"\");
        }

        // SQLite's LIKE only ignores case for plain Latin letters.
        var named = await db.Series.AsNoTracking().Select(s => new { s.Id, s.Title }).ToListAsync(ct);
        var inSeries = named.Where(s => Contains(s.Title, needle)).Select(s => s.Id).ToList();
        // Read one at a time: this is every chapter in the library.
        var chapters = new List<int>();
        await foreach (var c in source.Select(c => new { c.Id, c.Title, c.ChapterFile!.RelativePath }).AsAsyncEnumerable().WithCancellation(ct))
        {
            var file = c.RelativePath.AsSpan(c.RelativePath.LastIndexOfAny(['/', '\\']) + 1);
            if (Contains(c.Title, needle) || file.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
            {
                chapters.Add(c.Id);
            }
        }

        return c => EF.Parameter(inSeries).Contains(c.SeriesId) || EF.Parameter(chapters).Contains(c.Id);
    }
}
