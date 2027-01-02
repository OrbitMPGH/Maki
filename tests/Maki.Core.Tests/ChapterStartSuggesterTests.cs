using Maki.Core.Images;
using Maki.Core.Parsing;

namespace Maki.Core.Tests;

public class ChapterStartSuggesterTests
{
    private static TextLine Line(string text, double x, double y, double width = 60) => new(text, x, y, x + width, y + 20);

    private static Task<ChapterStartSuggester.Suggestion> Suggest(
        IReadOnlyList<string> names, decimal[] chapters, Dictionary<int, TextLine[]> pages, List<int>? read = null) =>
        ChapterStartSuggester.SuggestAsync(names, chapters, (page, _) =>
        {
            read?.Add(page);
            return Task.FromResult<IReadOnlyList<TextLine>?>(pages.GetValueOrDefault(page, []));
        }, CancellationToken.None);

    /// <summary>"0000a", "0001" and on, with the numbers printed on the pages.</summary>
    private static string[] Printed(int count) => [.. Enumerable.Range(0, count).Select(i => $"{i:0000}.jpg")];

    private static TextLine[] Contents(params (int Chapter, int Page)[] rows) =>
        [Line("CONTENTS", 400, 40), .. rows.SelectMany((r, i) => new[]
        {
            Line($"Chapter {r.Chapter}", 100, 120 + (i * 60), 120), Line($"{r.Page:000}", 700, 120 + (i * 60))
        })];

    [Fact]
    public async Task The_contents_page_gives_the_starts_and_the_opening_pages_confirm_them()
    {
        var pages = new Dictionary<int, TextLine[]>
        {
            [3] = Contents((11, 5), (12, 25), (13, 41)),
            [5] = [Line("Chapter 11", 300, 800, 120)],
            // The title comes a page in; the start stays where the contents page has it.
            [26] = [Line("Chapter 12", 300, 800, 120)]
        };

        var found = await Suggest(Printed(60), [11, 12, 13], pages);

        Assert.Equal(ChapterStartSuggester.Evidence.ContentsPage, found.From);
        Assert.Equal(3, found.ContentsPage);
        Assert.Equal([new(11, 5, true), new(12, 25, true), new(13, 41, false)], found.Starts);
    }

    [Fact]
    public async Task Printed_numbers_are_looked_up_in_the_page_names()
    {
        // Two covers in front and a double page: position and printed number drift apart.
        string[] names = ["v02 p000a.jpg", "v02 p000b.jpg", "v02 p001.jpg", "v02 p002-p003.jpg",
            .. Enumerable.Range(4, 40).Select(i => $"v02 p{i:000}.jpg")];

        var found = await Suggest(names, [1, 2], new() { [2] = Contents((1, 5), (2, 20)) });

        Assert.Equal(["v02 p005.jpg", "v02 p020.jpg"], found.Starts.Select(s => names[s.Page]));
    }

    [Fact]
    public async Task Without_printed_numbers_the_shift_found_on_one_opening_is_used_for_the_next()
    {
        // Every folder counts from 1, so the names give no printed number: only the openings do.
        string[] names = [.. Enumerable.Range(0, 30).Select(i => $"a/{i % 10}.jpg")];
        var pages = new Dictionary<int, TextLine[]>
        {
            [1] = Contents((1, 5), (2, 15), (3, 25)),
            [7] = [Line("Chapter 1", 300, 800, 120)]
        };

        var found = await Suggest(names, [1, 2, 3], pages);

        Assert.Equal([new(1, 7, true), new(2, 17, false), new(3, 27, false)], found.Starts);
    }

    [Fact]
    public async Task A_folder_for_each_chapter_needs_no_page_read()
    {
        string[] names =
        [
            "Freezing v09/000.jpg", "Freezing v09/Freezing 060 Doubt/001.jpg", "Freezing v09/Freezing 060 Doubt/002.jpg",
            "Freezing v09/Freezing 061 Trust/001.jpg"
        ];
        var read = new List<int>();

        var found = await Suggest(names, [60, 61, 62], [], read);

        Assert.Equal(ChapterStartSuggester.Evidence.Folders, found.From);
        Assert.Equal([new(60, 1, true), new(61, 3, true)], found.Starts);
        Assert.Empty(read);
    }

    [Fact]
    public async Task Only_the_first_pages_are_read_when_there_is_no_contents_page()
    {
        var read = new List<int>();

        var found = await Suggest(Printed(200), [11, 12], [], read);

        Assert.Equal(ChapterStartSuggester.Evidence.None, found.From);
        Assert.Empty(found.Starts);
        Assert.Equal(Enumerable.Range(0, ChapterStartSuggester.ContentsWithin), read);
    }

    [Fact]
    public async Task A_first_chapter_the_contents_page_was_not_read_for_starts_after_it_unconfirmed()
    {
        var pages = new Dictionary<int, TextLine[]> { [3] = Contents((12, 25), (13, 41)) };

        var found = await Suggest(Printed(60), [11, 12, 13], pages);

        Assert.Equal([new(11, 4, false), new(12, 25, false), new(13, 41, false)], found.Starts);
    }

    [Fact]
    public async Task Story_text_full_of_numbers_is_not_a_contents_page()
    {
        var pages = new Dictionary<int, TextLine[]>
        {
            [4] = [Line("We were 11 that summer", 100, 200, 300), Line("and it was 25 years ago", 500, 700, 300)]
        };

        Assert.Same(ChapterStartSuggester.Suggestion.Nothing, await Suggest(Printed(60), [11, 12, 13], pages));
    }

    [Theory]
    [InlineData("0000a.jxl", "0000b.jxl", "0005.avif", true)]
    [InlineData("Series v01 p000.jpg", "Series v01 p001-002.jpg", "Series v01 p003.jpg", true)]
    [InlineData("a/001.jpg", "a/002.jpg", "b/001.jpg", false)]
    [InlineData("cover.jpg", "001.jpg", "002.jpg", false)]
    public void Page_names_count_only_when_they_never_go_back(string first, string second, string third, bool counts) =>
        Assert.Equal(counts, PageLabels.Of([first, second, third]) is not null);
}
