using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Komga;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The Komga-compatible API: which credentials open it, that it serves only what the token's owner
/// can see, and that progress from a Komga client lands in Maki's own progress rows.
/// </summary>
public sealed class KomgaControllerTests : IDisposable
{
    private const int Pages = 4;
    private readonly TestDb _db = new();
    private readonly ReadingProgressGate _gate = new();
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-komga-tests", Guid.NewGuid().ToString("N"));
    private readonly string _configDir;
    private readonly AppPaths _paths;

    public KomgaControllerTests()
    {
        Directory.CreateDirectory(_root);
        _configDir = Path.Combine(_root, "config");
        _paths = new AppPaths(_configDir);
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Book_search_ignores_case_outside_plain_latin_too()
    {
        var bySeries = SeedSeries("Берсерк", 1m);
        var byChapter = SeedSeries("Vinland Saga", 1m, 2m);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == byChapter.Chapters[1]).Title = "Про берсерка";
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();
        var found = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).BooksList(
            Body("""{"fullTextSearch":"БЕРСЕРК"}"""), null, unpaged: true)));

        Assert.Equal(new[] { bySeries.Chapters[0].ToString(), byChapter.Chapters[1].ToString() }.Order(),
            found.Content.Select(b => b.Id).Order());
    }

    [Fact]
    public async Task An_upgraded_or_converted_file_tells_reading_apps_the_book_changed()
    {
        var seeded = SeedSeries("Berserk", 1, 2, 3);
        var added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var db = _db.NewContext())
        {
            var files = db.ChapterFiles.OrderBy(f => f.Id).ToList();
            files.ForEach(f => f.DateAdded = added);
            files[0].ReplacedAtUtc = added.AddDays(5);
            (files[1].OriginalImageFormat, files[1].ConversionCheckedAtUtc) = ("jpeg", added.AddDays(9));
            // Looked at by page conversion and left alone.
            files[2].ConversionCheckedAtUtc = added.AddDays(20);
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();
        async Task<KomgaBook> Book(int id) => Assert.IsType<KomgaBook>(Ok(await Controller(userId).Book(id.ToString(), default)));

        var upgraded = await Book(seeded.Chapters[0]);
        Assert.Equal((added, added.AddDays(5), added.AddDays(5)), (upgraded.Created, upgraded.LastModified, upgraded.FileLastModified));
        Assert.Equal(added.AddDays(9), (await Book(seeded.Chapters[1])).LastModified);
        Assert.Equal(added, (await Book(seeded.Chapters[2])).LastModified);
        var series = Assert.IsType<KomgaSeries>(Ok(await Controller(userId).OneSeries(seeded.SeriesId.ToString(), default)));
        Assert.Equal(added.AddDays(9), series.LastModified);

        // The order follows the date the app is shown.
        var newestFirst = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).BooksList(
            Body("{}"), ["lastModifiedDate,desc"], unpaged: true)));
        Assert.Equal(new[] { seeded.Chapters[1], seeded.Chapters[0], seeded.Chapters[2] }.Select(i => i.ToString()),
            newestFirst.Content.Select(b => b.Id));
        var older = SeedSeries("Akira", 1);
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.SeriesId == older.SeriesId).DateAdded = added.AddDays(6);
            db.SaveChanges();
        }

        var sorted = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(
            null, null, null, null, null, null, null, null, ["lastModifiedDate,desc"])));
        Assert.Equal([seeded.SeriesId.ToString(), older.SeriesId.ToString()], sorted.Content.Select(s => s.Id));

        // An upgrade before a conversion, and a conversion taken back, never move the date back.
        using (var db = _db.NewContext())
        {
            var files = db.ChapterFiles.Where(f => f.SeriesId == seeded.SeriesId).OrderBy(f => f.Id).ToList();
            files[0].OriginalImageFormat = "jpeg";
            files[1].OriginalImageFormat = null;
            files[1].CheckedWith = Maki.Core.Images.PlanAction.UndoneName;
            files[1].ConversionCheckedAtUtc = added.AddDays(10);
            db.SaveChanges();
        }

        Assert.Equal(added.AddDays(5), (await Book(seeded.Chapters[0])).LastModified);
        Assert.Equal(added.AddDays(10), (await Book(seeded.Chapters[1])).LastModified);
    }

    [Fact]
    public async Task A_book_search_takes_punctuation_as_it_is()
    {
        var series = SeedSeries("JoJo's 100% \\ Spice & Wolf", 1);
        SeedSeries("Berserk", 1);
        var (userId, _) = SeedReader();

        foreach (var text in new[] { "jojo's", "100%", "\\ spice & w" })
        {
            var found = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).BooksList(
                Body(System.Text.Json.JsonSerializer.Serialize(new { fullTextSearch = text })), null, unpaged: true)));
            Assert.Equal(series.Chapters[0].ToString(), Assert.Single(found.Content).Id);
        }
    }

    [Fact]
    public async Task The_opds_token_opens_the_api_as_an_api_key_header()
    {
        var (_, token) = SeedReader();

        var http = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = token);

        Assert.NotNull(await Authenticator().AuthenticateAsync(http, default));
        Assert.Contains(KomgaAuthenticator.CookieName, http.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task The_opds_token_opens_the_api_as_a_basic_password()
    {
        var (_, token) = SeedReader();

        var http = Request(r => r.Headers.Authorization =
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"anyone:{token}")));

        Assert.NotNull(await Authenticator().AuthenticateAsync(http, default));
    }

    [Fact]
    public async Task The_session_cookie_authenticates_an_apps_writes_but_never_a_browsers_post()
    {
        var (_, token) = SeedReader();
        var first = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = token);
        await Authenticator().AuthenticateAsync(first, default);
        var cookie = first.Response.Headers.SetCookie.ToString().Split(';')[0];

        Assert.NotNull(await Authenticator().AuthenticateAsync(Request(r => r.Headers.Cookie = cookie), default));
        Assert.NotNull(await Authenticator().AuthenticateAsync(
            Request(r => { r.Method = "PUT"; r.Headers.Cookie = cookie; }), default));
        Assert.NotNull(await Authenticator().AuthenticateAsync(
            Request(r => { r.Method = "POST"; r.Headers.Cookie = cookie; }), default));
        foreach (var (header, value) in new[] { ("Origin", "null"), ("Sec-Fetch-Site", "cross-site") })
        {
            Assert.Null(await Authenticator().AuthenticateAsync(
                Request(r => { r.Method = "POST"; r.Headers.Cookie = cookie; r.Headers[header] = value; }), default));
        }
    }

    /// <summary>
    /// The cookie authenticates a marked POST, so a forged cross-site request reaches it. Only list
    /// searches may carry the mark; review any action added here for side effects first.
    /// </summary>
    [Fact]
    public void Only_the_list_searches_let_the_cookie_authenticate_a_post()
    {
        var marked = typeof(KomgaController).GetMethods()
            .Where(m => m.GetCustomAttributes(typeof(KomgaReadOnlyPostAttribute), false).Length > 0)
            .Select(m => m.Name)
            .Order();

        Assert.Equal(["BooksList", "SeriesList"], marked);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Both_switches_have_to_be_on(bool opds, bool komga)
    {
        var (_, token) = SeedReader(opds, komga);

        var http = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = token);

        Assert.Null(await Authenticator().AuthenticateAsync(http, default));
    }

    [Fact]
    public async Task A_full_api_key_does_not_open_it()
    {
        var (userId, _) = SeedReader();
        var full = _db.SeedApiKey(userId);

        var http = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = full);

        Assert.Null(await Authenticator().AuthenticateAsync(http, default));
    }

    [Fact]
    public async Task Series_and_libraries_are_limited_to_the_granted_root_folders()
    {
        var granted = SeedSeries("Granted", 1m);
        var hidden = SeedSeries("Hidden", 1m);
        var (userId, _) = SeedReader(allRootFolders: false);
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder { UserId = userId, RootFolderId = RootFolderOf(granted.SeriesId) });
            db.SaveChanges();
        }

        var controller = Controller(userId, allRootFolders: false);

        var series = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.Series(
            null, null, null, null, null, null, null, null, null)));
        Assert.Equal([granted.SeriesId.ToString()], series.Content.Select(s => s.Id));
        foreach (var sort in new[] { "lastModifiedDate,desc", "booksCount,asc", "createdDate,desc" })
        {
            var sorted = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.Series(
                null, null, null, null, null, null, null, null, [sort])));
            Assert.Equal(1, sorted.TotalElements);
        }

        var libraries = Assert.IsType<List<KomgaLibrary>>(Ok(await controller.Libraries(default)));
        Assert.Equal([RootFolderOf(granted.SeriesId).ToString()], libraries.Select(l => l.Id));
        Assert.IsType<NotFoundResult>(await controller.OneSeries(hidden.SeriesId.ToString(), default));
        Assert.IsType<NotFoundResult>(await controller.Pages(hidden.Chapters[0].ToString(), default));
    }

    [Fact]
    public async Task An_archived_series_and_its_books_answer_404_everywhere()
    {
        var seeded = SeedSeries("Shelved", 1m, 2m);
        var kept = SeedSeries("Kept", 1m);
        var (userId, _) = SeedReader();
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seeded.SeriesId).ArchivedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        var controller = Controller(userId);
        var series = seeded.SeriesId.ToString();
        var book = seeded.Chapters[0].ToString();

        Assert.IsType<NotFoundResult>(await controller.OneSeries(series, default));
        Assert.IsType<NotFoundResult>(await controller.SeriesThumbnail(series, default));
        Assert.IsType<NotFoundResult>(await controller.SeriesBooks(series, null, null, unpaged: true));
        Assert.IsType<NotFoundResult>(await controller.MarkSeriesRead(series, default));
        Assert.IsType<NotFoundResult>(await controller.MarkSeriesUnread(series, default));
        Assert.IsType<NotFoundResult>(await controller.TachiyomiProgressV2(series, default));
        Assert.IsType<NotFoundResult>(await controller.SetTachiyomiProgressV2(
            series, new KomgaTachiyomiUpdateV2(1), default));
        Assert.IsType<NotFoundResult>(await controller.Book(book, default));
        Assert.IsType<NotFoundResult>(await controller.NextBook(book, default));
        Assert.IsType<NotFoundResult>(await controller.PreviousBook(seeded.Chapters[1].ToString(), default));
        Assert.IsType<NotFoundResult>(await controller.BookThumbnail(book, default));
        Assert.IsType<NotFoundResult>(await controller.Download(book, default));
        Assert.IsType<NotFoundResult>(await controller.Pages(book, default));
        Assert.IsType<NotFoundResult>(await controller.Page(book, 1, null, default));
        Assert.IsType<NotFoundResult>(await controller.SetBookProgress(book, new KomgaReadProgressUpdate(2, null), default));
        Assert.IsType<NotFoundResult>(await controller.ClearBookProgress(book, default));
        Assert.Null(Progress(seeded.Chapters[0]));
        Assert.IsAssignableFrom<FileResult>(await controller.Page(kept.Chapters[0].ToString(), 1, null, default));
    }

    [Fact]
    public async Task On_deck_leaves_an_archived_series_out_of_its_total()
    {
        var shelved = SeedSeries("Shelved", 1m, 2m);
        var kept = SeedSeries("Kept", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        await controller.SetBookProgress(shelved.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        await controller.SetBookProgress(kept.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == shelved.SeriesId).ArchivedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        var deck = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).OnDeck(unpaged: true)));

        Assert.Equal(1, deck.TotalElements);
        Assert.Equal(kept.Chapters[1].ToString(), Assert.Single(deck.Content).Id);
    }

    [Fact]
    public async Task A_page_number_far_past_the_end_is_an_empty_page()
    {
        var seeded = SeedSeries("Far", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);

        var series = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.Series(
            null, null, null, null, null, null, null, null, null, page: 2_200_000, size: 1000)));
        var books = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.Books(
            null, null, null, null, page: 2_200_000, size: 1000)));
        var seriesBooks = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.SeriesBooks(
            seeded.SeriesId.ToString(), null, null, page: 2_200_000, size: 1000)));

        Assert.Empty(series.Content);
        Assert.Empty(books.Content);
        Assert.Empty(seriesBooks.Content);
    }

    [Fact]
    public async Task Books_unpaged_returns_unpaged_result_ignoring_size()
    {
        SeedSeries("Unpaged", 1m, 2m, 3m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);

        var books = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.Books(
            null, null, null, null, page: 0, size: 1, unpaged: true)));
        var list = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(
            null, null, page: 0, size: 1, unpaged: true)));
        var latest = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.LatestBooks(
            null, page: 0, size: 1, unpaged: true)));

        Assert.Equal(3, books.Content.Count);
        Assert.True(books.Pageable.Unpaged);
        Assert.Equal(3, list.Content.Count);
        Assert.True(list.Pageable.Unpaged);
        Assert.Equal(3, latest.Content.Count);
        Assert.True(latest.Pageable.Unpaged);
    }

    [Fact]
    public async Task The_list_api_filters_by_library_and_searches_with_escaped_terms()
    {
        var plain = SeedSeries("Gamma", 1m);
        var dashed = SeedSeries("Delta-X", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);

        // The body the Mihon extension 1.6.76 sends: Lucene-escaped text, anyOf per field inside allOf.
        var search = Body($$$"""
            {"condition":{"allOf":[{"deleted":{"operator":"isFalse"}},
              {"anyOf":[{"libraryId":{"operator":"is","value":"{{{RootFolderOf(plain.SeriesId)}}}"}},
                        {"libraryId":{"operator":"is","value":"{{{RootFolderOf(dashed.SeriesId)}}}"}}]}]},
             "fullTextSearch":"delta\\-x"}
            """);
        var found = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(search, ["relevance,asc"])));
        Assert.Equal([dashed.SeriesId.ToString()], found.Content.Select(s => s.Id));

        var oneLibrary = Body($$$"""
            {"condition":{"allOf":[{"anyOf":[{"libraryId":{"operator":"is","value":"{{{RootFolderOf(plain.SeriesId)}}}"}}]}]}}
            """);
        var series = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(oneLibrary, null)));
        Assert.Equal([plain.SeriesId.ToString()], series.Content.Select(s => s.Id));
        var books = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(oneLibrary, ["metadata.title,asc"])));
        Assert.Equal([plain.Chapters[0].ToString()], books.Content.Select(b => b.Id));

        var everything = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(null, ["metadata.titleSort,asc"])));
        Assert.Equal(2, everything.TotalElements);
        var deleted = Body("""{"condition":{"deleted":{"operator":"isTrue"}}}""");
        Assert.Empty(Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(deleted, null))).Content);
    }

    [Fact]
    public async Task The_book_list_filters_by_series_and_all_of_needs_every_term()
    {
        var first = SeedSeries("Epsilon", 1m, 2m);
        var second = SeedSeries("Zeta", 1m);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == first.SeriesId).Tags = ["Fantasy", "Adventure"];
            db.Series.Single(s => s.Id == second.SeriesId).Tags = ["Fantasy"];
            db.SaveChanges();
        }

        var controller = Controller(SeedReader().UserId);

        var oneSeries = Body($$$"""
            {"condition":{"allOf":[{"seriesId":{"operator":"is","value":"{{{second.SeriesId}}}"}}]}}
            """);
        var books = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(oneSeries, null)));
        Assert.Equal([second.Chapters[0].ToString()], books.Content.Select(b => b.Id));

        var unknown = Body("""{"condition":{"seriesId":{"operator":"is","value":"nope"}}}""");
        Assert.Empty(Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(unknown, null))).Content);

        var bothSeries = Body($$$"""
            {"condition":{"allOf":[{"seriesId":{"operator":"is","value":"{{{first.SeriesId}}}"}},
                                   {"seriesId":{"operator":"is","value":"{{{second.SeriesId}}}"}}]}}
            """);
        Assert.Empty(Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(bothSeries, null))).Content);

        var bothTags = Body("""
            {"condition":{"allOf":[{"tag":{"operator":"is","value":"Fantasy"}},{"tag":{"operator":"is","value":"Adventure"}}]}}
            """);
        var tagged = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(bothTags, null)));
        Assert.Equal([first.SeriesId.ToString()], tagged.Content.Select(s => s.Id));

        var eitherTag = Body("""
            {"condition":{"anyOf":[{"tag":{"operator":"is","value":"Fantasy"}},{"tag":{"operator":"is","value":"Adventure"}}]}}
            """);
        Assert.Equal(2, Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(eitherTag, null))).TotalElements);
    }

    private static string[] Titles(IActionResult result) =>
        Assert.IsType<KomgaPage<KomgaSeries>>(Ok(result)).Content.Select(s => s.Metadata.Title).Order().ToArray();

    [Theory]
    [InlineData("""{"genre":{"operator":"isNot","value":"action"}}""", "Beta", "Gamma")]
    [InlineData("""{"allOf":[{"genre":{"operator":"is","value":"Action"}},{"tag":{"operator":"isNot","value":"Gore"}}]}""", "Alpha")]
    [InlineData("""{"anyOf":[{"genre":{"operator":"is","value":"Comedy"}},{"tag":{"operator":"is","value":"Gore"}}]}""", "Beta", "Delta")]
    [InlineData("""{"readStatus":{"operator":"IS_NOT","value":"UNREAD"}}""", "Beta")]
    [InlineData("""{"language":{"operator":"is","value":"es"}}""", "Gamma")]
    [InlineData("""{"ageRating":{"operator":"isNot","value":18}}""", "Alpha", "Beta", "Delta", "Gamma")]
    [InlineData("""{"ageRating":{"operator":"is","value":18}}""")]
    [InlineData("""{"oneShot":{"operator":"isFalse"}}""", "Alpha", "Beta", "Delta", "Gamma")]
    [InlineData("""{"oneShot":{"operator":"IS_TRUE"}}""")]
    [InlineData("""{"releaseDate":{"operator":"after","dateTime":"1999-12-31T00:00:00Z"}}""", "Beta")]
    [InlineData("""{"releaseDate":{"operator":"isNull"}}""", "Delta", "Gamma")]
    [InlineData("""{"anyOf":[{"genre":{"operator":"is","value":"Comedy"}},{"poster":{"operator":"is","value":{}}}]}""", "Alpha", "Beta", "Delta", "Gamma")]
    public async Task A_condition_an_app_can_build_is_applied(string condition, params string[] expected)
    {
        var alpha = SeedSeries("Alpha", 1m);
        var beta = SeedSeries("Beta", 1m, 2m);
        var gamma = SeedSeries("Gamma", ["en", "es"], 1m);
        var delta = SeedSeries("Delta", 1m);
        using (var db = _db.NewContext())
        {
            (db.Series.Single(s => s.Id == alpha.SeriesId).Genres, db.Series.Single(s => s.Id == alpha.SeriesId).Year) = (["Action"], 1990);
            (db.Series.Single(s => s.Id == beta.SeriesId).Genres, db.Series.Single(s => s.Id == beta.SeriesId).Year) = (["Comedy"], 2001);
            (db.Series.Single(s => s.Id == delta.SeriesId).Genres, db.Series.Single(s => s.Id == delta.SeriesId).Tags) = (["Action"], ["Gore"]);
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();
        await Controller(userId).SetBookProgress(beta.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);

        Assert.Equal(expected, Titles(await Controller(userId).SeriesList(Body($$"""{"condition":{{condition}}}"""), null, unpaged: true)));
        Assert.Equal(4, gamma.Chapters.Count + beta.Chapters.Count);
    }

    [Theory]
    [InlineData("""{"readStatus":{"operator":"isNot","value":"READ"}}""", "Alpha 2", "Beta 1")]
    [InlineData("""{"anyOf":[{"readStatus":{"operator":"is","value":"READ"}},{"tag":{"operator":"is","value":"Gore"}}]}""", "Alpha 1", "Beta 1")]
    [InlineData("""{"tag":{"operator":"isNot","value":"Gore"}}""", "Alpha 1", "Alpha 2")]
    [InlineData("""{"author":{"operator":"is","value":{"name":"Miura","role":"writer"}}}""", "Beta 1")]
    [InlineData("""{"readDate":{"operator":"isInTheLast","duration":"P7D"}}""", "Alpha 1")]
    [InlineData("""{"readDate":{"operator":"isNull"}}""", "Alpha 2", "Beta 1")]
    [InlineData("""{"oneShot":{"operator":"isTrue"}}""")]
    public async Task A_book_condition_an_app_can_build_is_applied(string condition, params string[] expected)
    {
        var alpha = SeedSeries("Alpha", 1m, 2m);
        var beta = SeedSeries("Beta", 1m);
        using (var db = _db.NewContext())
        {
            var series = db.Series.Single(s => s.Id == beta.SeriesId);
            (series.Tags, series.AuthorStory) = (["Gore"], "Miura");
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();
        await Controller(userId).SetBookProgress(alpha.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);

        var books = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).BooksList(
            Body($$"""{"condition":{{condition}}}"""), null, unpaged: true)));
        Assert.Equal(expected, books.Content.Select(b => $"{b.SeriesTitle} {b.Metadata.Number}").Order());
    }

    [Theory]
    [InlineData("(gore) OR tag:(gore)", "Beta", "Goreville")]
    [InlineData("author:(Miura)", "Beta")]
    [InlineData("title:\"Goreville\"", "Goreville")]
    [InlineData("Re\\:Zero", "Re:Zero")]
    [InlineData("Re:Zero", "Re:Zero")]
    [InlineData("this OR that", "This or that")]
    public async Task A_search_reads_the_syntax_apps_write_and_takes_the_rest_as_text(string text, params string[] expected)
    {
        var beta = SeedSeries("Beta", 1m);
        SeedSeries("Goreville", 1m);
        var zero = SeedSeries("Re Zero", 1m);
        SeedSeries("This or that", 1m);
        using (var db = _db.NewContext())
        {
            var series = db.Series.Single(s => s.Id == beta.SeriesId);
            (series.Tags, series.AuthorStory) = (["Gore"], "Kentaro Miura");
            db.Series.Single(s => s.Id == zero.SeriesId).Title = "Re:Zero";
            db.SaveChanges();
        }

        Assert.Equal(expected, Titles(await Controller(SeedReader().UserId).SeriesList(
            Body(JsonSerializer.Serialize(new { fullTextSearch = text })), null, unpaged: true)));
    }

    [Fact]
    public async Task Books_sort_by_when_they_were_read_and_a_book_is_found_by_its_file_name()
    {
        var seeded = SeedSeries("Sorted", 1m, 2m, 3m);
        var (userId, _) = SeedReader();
        foreach (var (chapter, minutes) in new[] { (0, 1), (2, 5), (1, 3) })
        {
            await Controller(userId).SetBookProgress(seeded.Chapters[chapter].ToString(), new KomgaReadProgressUpdate(null, true), default);
            using var db = _db.NewContext();
            db.ChapterProgress.IgnoreQueryFilters().Single(p => p.ChapterId == seeded.Chapters[chapter]).UpdatedAt =
                new DateTime(2026, 1, 1, 0, minutes, 0, DateTimeKind.Utc);
            db.SaveChanges();
        }

        var read = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).BooksList(null, ["readProgress.readDate,desc"])));
        Assert.Equal([3d, 2d, 1d], read.Content.Select(b => b.Metadata.NumberSort));

        var named = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).BooksList(Body("""{"fullTextSearch":"2-en"}"""), null)));
        Assert.Equal(seeded.Chapters[1].ToString(), Assert.Single(named.Content).Id);
    }

    [Fact]
    public async Task The_first_page_counts_as_started_and_marking_unread_takes_it_back()
    {
        var seeded = SeedSeries("Begun", 1m);
        var (userId, _) = SeedReader();
        var id = seeded.Chapters[0].ToString();
        async Task<KomgaReadProgress?> Now() => Assert.IsType<KomgaBook>(Ok(await Controller(userId).Book(id, default))).ReadProgress;

        await Controller(userId).SetBookProgress(id, new KomgaReadProgressUpdate(1, null), default);
        Assert.Equal((1, false), ((await Now())!.Page, (await Now())!.Completed));
        Assert.Equal(1, Assert.IsType<KomgaSeries>(Ok(await Controller(userId).OneSeries(seeded.SeriesId.ToString(), default))).BooksInProgressCount);

        await Controller(userId).ClearBookProgress(id, default);
        Assert.Null(await Now());
    }

    [Fact]
    public async Task A_read_book_opened_again_reports_the_page_it_is_on()
    {
        var seeded = SeedSeries("Again", 1m);
        var (userId, _) = SeedReader();
        var id = seeded.Chapters[0].ToString();
        await Controller(userId).SetBookProgress(id, new KomgaReadProgressUpdate(null, true), default);
        await Controller(userId).SetBookProgress(id, new KomgaReadProgressUpdate(2, null), default);

        var progress = Assert.IsType<KomgaBook>(Ok(await Controller(userId).Book(id, default))).ReadProgress!;

        Assert.Equal((2, true), (progress.Page, progress.Completed));
    }

    [Fact]
    public async Task The_next_book_stays_in_the_language_of_this_one()
    {
        var seeded = SeedSeries("Bilingual", ["en", "es"], 1m, 2m);
        var (userId, _) = SeedReader();

        var next = Assert.IsType<KomgaBook>(Ok(await Controller(userId).NextBook(seeded.Chapters[0].ToString(), default)));
        Assert.Equal(seeded.Chapters[1].ToString(), next.Id);
        var previous = Assert.IsType<KomgaBook>(Ok(await Controller(userId).PreviousBook(seeded.Chapters[3].ToString(), default)));
        Assert.Equal(seeded.Chapters[2].ToString(), previous.Id);
    }

    [Fact]
    public async Task On_deck_keeps_to_the_library_asked_for_and_a_page_can_count_from_zero()
    {
        var one = SeedSeries("One", 1m, 2m);
        var two = SeedSeries("Two", 1m, 2m);
        var (userId, _) = SeedReader();
        foreach (var id in new[] { one.Chapters[0], two.Chapters[0] })
        {
            await Controller(userId).SetBookProgress(id.ToString(), new KomgaReadProgressUpdate(null, true), default);
        }

        var deck = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).OnDeck(
            libraryId: [RootFolderOf(two.SeriesId).ToString()])));
        Assert.Equal(two.Chapters[1].ToString(), Assert.Single(deck.Content).Id);

        Assert.IsType<NotFoundResult>(await Controller(userId).Page(one.Chapters[0].ToString(), 0));
        Assert.IsAssignableFrom<FileResult>(await Controller(userId).Page(one.Chapters[0].ToString(), 0, zeroBased: true));
    }

    private static KomgaSearch Body(string json) =>
        JsonSerializer.Deserialize<KomgaSearch>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public async Task Books_come_in_reading_order_with_their_number_and_page_count()
    {
        var seeded = SeedSeries("Ordered", 2m, 1m, 1.5m);
        var (userId, _) = SeedReader();

        var page = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).SeriesBooks(
            seeded.SeriesId.ToString(), null, null, unpaged: true)));

        Assert.Equal([1d, 1.5d, 2d], page.Content.Select(b => b.Metadata.NumberSort));
        Assert.Equal([1, 2, 3], page.Content.Select(b => b.Number));
        Assert.All(page.Content, b => Assert.Equal(Pages, b.Media.PagesCount));
        Assert.True(page.Last);
    }

    [Fact]
    public async Task A_book_fetched_on_its_own_is_placed_as_in_its_series_list()
    {
        var seeded = SeedSeries("Placed", ["en", "es"], 3m, 1m, 2m, 2.5m);
        var other = SeedSeries("Other", 7m, 8m);
        var (userId, _) = SeedReader();

        var listed = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).SeriesBooks(
            seeded.SeriesId.ToString(), null, null, unpaged: true))).Content;
        var latest = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).LatestBooks(null, unpaged: true))).Content;

        foreach (var book in listed)
        {
            var alone = Assert.IsType<KomgaBook>(Ok(await Controller(userId).Book(book.Id, default)));
            Assert.Equal((book.Number, book.Metadata.NumberSort, book.Name, book.Media.PagesCount),
                (alone.Number, alone.Metadata.NumberSort, alone.Name, alone.Media.PagesCount));
            var inLatest = Assert.Single(latest, b => b.Id == book.Id);
            Assert.Equal((book.Number, book.Metadata.NumberSort, book.Name), (inLatest.Number, inLatest.Metadata.NumberSort, inLatest.Name));
        }

        Assert.Equal(listed.Count + other.Chapters.Count, latest.Count);
    }

    [Fact]
    public async Task The_status_filter_pages_with_the_right_total()
    {
        var ended = Enumerable.Range(0, 3).Select(i => SeedSeries($"Ended {i}", 1m)).ToList();
        var ongoing = Enumerable.Range(0, 2).Select(i => SeedSeries($"Ongoing {i}", 1m)).ToList();
        using (var db = _db.NewContext())
        {
            foreach (var series in db.Series.Where(s => s.Title.StartsWith("Ended")))
            {
                series.Status = SeriesStatus.Completed;
            }

            db.SaveChanges();
        }

        var (userId, _) = SeedReader();

        var first = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(
            null, null, null, ["ended"], null, null, null, null, ["metadata.titleSort,asc"], page: 0, size: 2)));
        var second = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(
            null, null, null, ["ENDED"], null, null, null, null, ["metadata.titleSort,asc"], page: 1, size: 2)));
        var withLibrary = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(
            null, [RootFolderOf(ongoing[0].SeriesId).ToString()], null, ["ONGOING"], null, null, null, null, null)));

        Assert.Equal(3, first.TotalElements);
        Assert.Equal(ended.Select(e => e.SeriesId.ToString()),
            first.Content.Concat(second.Content).Select(s => s.Id));
        Assert.All(first.Content.Concat(second.Content), s => Assert.Equal("ENDED", s.Metadata.Status));
        Assert.Equal([ongoing[0].SeriesId.ToString()], withLibrary.Content.Select(s => s.Id));
    }

    [Fact]
    public async Task A_memory_filter_still_sends_each_series_summary()
    {
        var tagged = SeedSeries("Summarised", 1m);
        using (var db = _db.NewContext())
        {
            var series = db.Series.Single(s => s.Id == tagged.SeriesId);
            series.Overview = "What happens";
            series.Tags = ["Drama"];
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();

        var page = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(
            null, null, null, null, null, ["Drama"], null, null, null)));

        Assert.Equal("What happens", Assert.Single(page.Content).Metadata.Summary);
    }

    private async Task<List<double>> Numbers(KomgaController controller, int seriesId, string sort, string conditions, int? size = null) =>
        Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(Body(
            $$$"""{"condition":{"allOf":[{"seriesId":{"operator":"is","value":"{{{seriesId}}}"}}{{{conditions}}}]}}"""), [sort], size: size)))
        .Content.Select(b => b.Metadata.NumberSort).ToList();

    [Fact]
    public async Task The_last_book_up_to_a_number_is_not_the_newest_one()
    {
        var seeded = SeedSeries("Synced", 1m, 2m, 3m, 4m, 5m, 6m);
        SeedSeries("Other", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);

        // What Paperback's Komga extension asks before it marks everything up to the answer read.
        Assert.Equal([2], await Numbers(controller, seeded.SeriesId, "metadata.numberSort,desc",
            """,{"anyOf":[{"numberSort":{"operator":"is","value":2.0}},{"numberSort":{"operator":"lessThan","value":2.0}}]}""", 1));
        Assert.Equal([5, 6], await Numbers(controller, seeded.SeriesId, "metadata.numberSort,asc",
            """,{"numberSort":{"operator":"greaterThan","value":4}}"""));
        Assert.Equal([3], (await Numbers(controller, seeded.SeriesId, "createdDate,desc",
            """,{"numberSort":{"operator":"greaterThan","value":2}},{"numberSort":{"operator":"lessThan","value":4}}""")).Order());
        Assert.Empty(await Numbers(controller, seeded.SeriesId, "metadata.numberSort,asc",
            """,{"numberSort":{"operator":"is","value":2.5}}"""));
        await controller.SetBookProgress(seeded.Chapters[4].ToString(), new KomgaReadProgressUpdate(null, true), default);
        Assert.Equal([1, 2, 5], await Numbers(controller, seeded.SeriesId, "metadata.numberSort,asc",
            """,{"anyOf":[{"numberSort":{"operator":"lessThan","value":3}},{"readStatus":{"operator":"is","value":"READ"}}]}"""));
    }

    [Fact]
    public async Task The_series_search_keeps_to_the_series_it_names_and_an_unread_one_is_not_read_lately()
    {
        var one = SeedSeries("One", 1m);
        var two = SeedSeries("Two", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var named = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(
            Body($$$"""{"condition": {"seriesId": {"operator": "is", "value": "{{{one.SeriesId}}}" } } }"""), null)));
        Assert.Equal(one.SeriesId.ToString(), Assert.Single(named.Content).Id);

        await controller.SetBookProgress(two.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        await controller.SetBookProgress(one.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        await controller.ClearBookProgress(one.Chapters[0].ToString(), default);
        var latest = Assert.IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(Body("{}"), ["readDate,desc"])));
        Assert.Equal(two.SeriesId.ToString(), latest.Content[0].Id);
    }

    [Fact]
    public async Task Where_the_numbers_start_over_a_tracker_update_stays_in_its_volume()
    {
        var seeded = SeedSeries("Restarts", 1m, 2m, 3m, 4m);
        using (var db = _db.NewContext())
        {
            foreach (var (id, i) in seeded.Chapters.Select((id, i) => (id, i)))
            {
                var chapter = db.Chapters.Single(c => c.Id == id);
                (chapter.Volume, chapter.Number) = ((i / 2) + 1, (i % 2) + 1);
            }

            // Known but not downloaded, and still counted before volume 2.
            db.Chapters.Add(new Chapter { SeriesId = seeded.SeriesId, Volume = 1, Number = 3, Language = "en" });
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var books = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.SeriesBooks(
            seeded.SeriesId.ToString(), null, null))).Content;
        Assert.Equal(seeded.Chapters.Select(id => id.ToString()), books.Select(b => b.Id));
        Assert.Equal([1, 2, 4, 5], books.Select(b => b.Metadata.NumberSort));

        await controller.SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(4), default);
        using var read = _db.NewContext();
        Assert.Equal(seeded.Chapters.Take(3), read.ChapterProgress.Where(p => p.Completed).Select(p => p.ChapterId).Order());
    }

    [Fact]
    public async Task One_series_books_come_in_reading_order_from_the_list_api_as_well()
    {
        var seeded = SeedSeries("Specials", 1m, 2m, 3m);
        using (var db = _db.NewContext())
        {
            var last = db.Chapters.Single(c => c.Id == seeded.Chapters[2]);
            last.Number = null;
            last.IsOneShot = true;
            db.SaveChanges();
        }

        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var inOrder = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await controller.SeriesBooks(
            seeded.SeriesId.ToString(), null, null))).Content.Select(b => b.Metadata.NumberSort).ToList();

        Assert.Equal([1, 2, 3], inOrder);
        Assert.Equal(inOrder, await Numbers(controller, seeded.SeriesId, "metadata.numberSort,asc", ""));
        Assert.Equal(inOrder.AsEnumerable().Reverse(), await Numbers(controller, seeded.SeriesId, "metadata.numberSort,desc", ""));
    }

    [Fact]
    public async Task Progress_is_not_refused_for_good_while_the_library_is_offline()
    {
        var seeded = SeedSeries("Offline", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var chapter = seeded.Chapters[0].ToString();
        var folder = Path.Combine(_root, "Offline");
        var away = folder + "-away";

        Directory.Move(folder, away);
        Assert.Equal(503, Assert.IsType<StatusCodeResult>(
            await controller.SetBookProgress(chapter, new KomgaReadProgressUpdate(2, false), default)).StatusCode);
        Assert.Equal(503, Assert.IsType<StatusCodeResult>(await controller.Book(chapter, default)).StatusCode);

        // The mount point of a share that dropped off is still a folder, only an empty one.
        Directory.CreateDirectory(folder);
        Assert.Equal(503, Assert.IsType<StatusCodeResult>(
            await controller.SetBookProgress(chapter, new KomgaReadProgressUpdate(2, false), default)).StatusCode);
        Directory.Delete(folder);
        Directory.Move(away, folder);

        // A file that is gone from a folder that is there stays a 404, or apps would retry for ever.
        File.Delete(Path.Combine(folder, "1-en.cbz"));
        Assert.IsType<NotFoundResult>(
            await controller.SetBookProgress(chapter, new KomgaReadProgressUpdate(2, false), default));
        Assert.IsType<NotFoundResult>(await controller.Book("999999", default));
    }

    [Fact]
    public async Task A_downloaded_archive_is_described_as_apps_check_it()
    {
        var jpeg = new Maki.Core.Images.Raster(8, 8, bands: 3).EncodeJpeg(80);
        var seeded = SeedImageSeries("Foldered", ("Chapter 1/001.jpg", jpeg), ("Chapter 1/002.jpg", jpeg));
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.ChapterId.ToString();

        var pages = Assert.IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(book, default)));
        Assert.Equal(["Chapter 1/001.jpg", "Chapter 1/002.jpg"], pages.Select(p => p.FileName));
        Assert.All(pages, p => Assert.NotNull(p.Size));
        Assert.Equal("application/zip", Assert.IsType<KomgaBook>(Ok(await controller.Book(book, default))).Media.MediaType);

        Assert.Empty(Assert.IsType<object[]>(Ok(await controller.BookThumbnails(book, default))));
        Assert.Empty(Assert.IsType<object[]>(Ok(await controller.SeriesThumbnails(seeded.SeriesId.ToString(), default))));
        Assert.IsType<NotFoundResult>(await controller.BookThumbnails("999999", default));
        Assert.IsType<NotFoundResult>(await controller.SeriesThumbnails("999999", default));
    }

    [Fact]
    public async Task Pages_are_one_based_and_fetching_one_records_nothing()
    {
        var seeded = SeedSeries("Paged", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var chapter = seeded.Chapters[0].ToString();

        var pages = Assert.IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(chapter, default)));
        Assert.Equal([1, 2, 3, 4], pages.Select(p => p.Number));
        Assert.IsAssignableFrom<FileResult>(await controller.Page(chapter, Pages, default));
        Assert.IsType<NotFoundResult>(await controller.Page(chapter, 0, default));
        Assert.Null(Progress(seeded.Chapters[0]));
    }

    private static byte[] Avif() => Solid().HeifsaveBuffer(q: 60, compression: NetVips.Enums.ForeignHeifCompression.Av1);

    private static byte[] Webp() => Solid().WebpsaveBuffer(q: 80);

    private static NetVips.Image Solid() => (NetVips.Image.Black(64, 48, bands: 3) + new[] { 40.0, 120.0, 200.0 }).Cast(NetVips.Enums.BandFormat.Uchar);

    private static (int Width, int Height, Maki.Core.Images.ImageFormat? Format) Header(byte[] bytes)
    {
        var header = Maki.Core.Images.ImageCodec.Identify(bytes);
        return (header.Width, header.Height, header.Format);
    }

    [Fact]
    public async Task A_page_a_client_cannot_decode_is_converted_on_request()
    {
        var jpeg = new Maki.Core.Images.Raster(64, 48, bands: 3).EncodeJpeg(80);
        var seeded = SeedImageSeries("Converted", ("001.avif", Avif()), ("002.webp", Webp()), ("003.jpg", jpeg));
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.ChapterId.ToString();

        var pages = Assert.IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(book, default)));
        Assert.Equal(["image/avif", "image/webp", "image/jpeg"], pages.Select(p => p.MediaType));

        var asIs = Assert.IsType<FileStreamResult>(await controller.Page(book, 1, null, default));
        Assert.Equal("image/avif", asIs.ContentType);

        var avifAsJpeg = Assert.IsType<FileContentResult>(await controller.Page(book, 1, "jpeg", default));
        Assert.Equal("image/jpeg", avifAsJpeg.ContentType);
        Assert.Equal((64, 48, Maki.Core.Images.ImageFormat.Jpeg), Header(avifAsJpeg.FileContents));
        Assert.EndsWith("-jpeg\"", avifAsJpeg.EntityTag!.Tag.ToString());

        var webpAsPng = Assert.IsType<FileContentResult>(await controller.Page(book, 2, "PNG", default));
        Assert.Equal("image/png", webpAsPng.ContentType);
        Assert.Equal((64, 48, Maki.Core.Images.ImageFormat.Png), Header(webpAsPng.FileContents));

        var jpegAsJpeg = Assert.IsType<FileStreamResult>(await controller.Page(book, 3, "jpeg", default));
        await using (var s = jpegAsJpeg.FileStream)
        {
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            Assert.Equal(jpeg, ms.ToArray());
        }
    }

    [Fact]
    public async Task Page_thumbnails_are_the_strip_thumbnails_not_the_pages()
    {
        var big = new Maki.Core.Images.Raster(1200, 1800, new Maki.Core.Images.Rgba(80, 40, 160), bands: 3).EncodeJpeg(90);
        var seeded = SeedImageSeries("Thumbs", ("001.jpg", big), ("002.png", new Maki.Core.Images.Raster(1000, 1500, bands: 3).EncodePng()));
        var (userId, _) = SeedReader();
        var book = seeded.ChapterId.ToString();

        foreach (var number in new[] { 1, 2 })
        {
            var thumbnail = Assert.IsType<PhysicalFileResult>(await Controller(userId).PageThumbnail(book, number, default));
            Assert.Equal("image/jpeg", thumbnail.ContentType);
            Assert.Equal((200, 300, Maki.Core.Images.ImageFormat.Jpeg), Header(System.IO.File.ReadAllBytes(thumbnail.FileName)));
            Assert.EndsWith("-thumb\"", thumbnail.EntityTag!.Tag.ToString());
        }

        var cover = Assert.IsType<PhysicalFileResult>(await Controller(userId).BookThumbnail(book, default));
        Assert.Equal((200, 300, Maki.Core.Images.ImageFormat.Jpeg), Header(System.IO.File.ReadAllBytes(cover.FileName)));
        Assert.IsType<NotFoundResult>(await Controller(userId).PageThumbnail(book, 3, default));

        var cached = Controller(userId);
        cached.HttpContext.Request.Headers.IfNoneMatch =
            Assert.IsType<PhysicalFileResult>(await Controller(userId).PageThumbnail(book, 1, default)).EntityTag!.Tag.ToString();
        Assert.Equal(StatusCodes.Status304NotModified,
            Assert.IsType<StatusCodeResult>(await cached.PageThumbnail(book, 1, default)).StatusCode);
    }

    [Fact]
    public async Task A_page_with_no_thumbnail_goes_out_as_it_is()
    {
        var bmp = new byte[] { 0x42, 0x4D, 1, 2, 3, 4 };
        var seeded = SeedImageSeries("Odd", ("001.bmp", bmp));
        var (userId, _) = SeedReader();

        var page = Assert.IsType<FileStreamResult>(await Controller(userId).PageThumbnail(seeded.ChapterId.ToString(), 1, default));

        using var copy = new MemoryStream();
        await page.FileStream.CopyToAsync(copy);
        Assert.Equal(bmp, copy.ToArray());
    }

    [Fact]
    public async Task A_jpeg_xl_page_is_listed_and_served_as_webp()
    {
        if (!Maki.Core.Images.JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1")
        {
            return;
        }

        var seeded = SeedImageSeries("Jxl", ("001.jxl", ReaderPageFormatTests.JxlPage(64, 48)));
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.ChapterId.ToString();

        var pages = Assert.IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(book, default)));
        Assert.Equal("image/webp", Assert.Single(pages).MediaType);

        var page = Assert.IsType<FileContentResult>(await controller.Page(book, 1, null, default));
        Assert.Equal("image/webp", page.ContentType);
        Assert.Equal((64, 48, Maki.Core.Images.ImageFormat.Webp), Header(page.FileContents));
        Assert.EndsWith("-webp\"", page.EntityTag!.Tag.ToString());

        var jpeg = Assert.IsType<FileContentResult>(await controller.Page(book, 1, "jpeg", default));
        Assert.Equal((64, 48, Maki.Core.Images.ImageFormat.Jpeg), Header(jpeg.FileContents));
        Assert.EndsWith("-jpeg\"", jpeg.EntityTag!.Tag.ToString());
    }

    [Fact]
    public async Task An_unknown_conversion_is_refused_and_one_maki_cannot_decode_is_a_415()
    {
        var seeded = SeedSeries("Unconvertible", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.Chapters[0].ToString();

        Assert.IsType<BadRequestResult>(await controller.Page(book, 1, "gif", default));
        var refused = Assert.IsType<StatusCodeResult>(await controller.Page(book, 1, "png", default));
        Assert.Equal(StatusCodes.Status415UnsupportedMediaType, refused.StatusCode);
    }

    [Fact]
    public async Task A_book_progress_patch_is_saved_through_the_reader()
    {
        var seeded = SeedSeries("Patched", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);

        await controller.SetBookProgress(seeded.Chapters[0].ToString(), new KomgaReadProgressUpdate(2, null), default);
        await controller.SetBookProgress(seeded.Chapters[1].ToString(), new KomgaReadProgressUpdate(null, true), default);

        Assert.Equal(1, Progress(seeded.Chapters[0])!.PageIndex);
        Assert.False(Progress(seeded.Chapters[0])!.Completed);
        Assert.True(Progress(seeded.Chapters[1])!.Completed);
        var book = Assert.IsType<KomgaBook>(Ok(await Controller(userId).Book(seeded.Chapters[0].ToString(), default)));
        Assert.Equal(2, book.ReadProgress!.Page);

        await Controller(userId).ClearBookProgress(seeded.Chapters[1].ToString(), default);
        Assert.False(Progress(seeded.Chapters[1])!.Completed);
    }

    [Fact]
    public async Task One_step_from_the_tracker_is_a_read_and_a_jump_is_a_silent_mark()
    {
        var seeded = SeedSeries("Tracked", 1m, 2m, 3m, 4m);
        var (userId, _) = SeedReader();

        await Controller(userId).SetTachiyomiProgressV2(
            seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(1), default);
        Assert.True(Progress(seeded.Chapters[0])!.Completed);
        Assert.False(Progress(seeded.Chapters[0])!.BulkMarked);

        await Controller(userId).SetTachiyomiProgressV2(
            seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(3), default);
        Assert.True(Progress(seeded.Chapters[2])!.Completed);
        Assert.True(Progress(seeded.Chapters[2])!.BulkMarked);
        Assert.Null(Progress(seeded.Chapters[3]));

        var progress = Assert.IsType<KomgaTachiyomiProgressV2>(Ok(await Controller(userId).TachiyomiProgressV2(
            seeded.SeriesId.ToString(), default)));
        Assert.Equal(3, progress.LastReadContinuousNumberSort);
        Assert.Equal(4, progress.MaxNumberSort);
        Assert.Equal(3, progress.BooksReadCount);
        Assert.Equal(1, progress.BooksUnreadCount);
    }

    [Fact]
    public async Task A_v1_tracker_update_counts_books_from_the_start()
    {
        var seeded = SeedSeries("Counted", 1m, 2m, 3m);
        var (userId, _) = SeedReader();

        await Controller(userId).SetTachiyomiProgress(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdate(2), default);

        Assert.True(Progress(seeded.Chapters[1])!.Completed);
        Assert.Null(Progress(seeded.Chapters[2]));
        var progress = Assert.IsType<KomgaTachiyomiProgress>(Ok(await Controller(userId).TachiyomiProgress(
            seeded.SeriesId.ToString(), default)));
        Assert.Equal(2, progress.LastReadContinuousIndex);
    }

    [Fact]
    public async Task The_tracker_counts_a_chapter_read_in_one_language_as_read()
    {
        var seeded = SeedSeries("Bilingual", ["en", "es"], 1m, 2m, 3m, 4m);
        var (userId, _) = SeedReader();

        await Controller(userId).SetTachiyomiProgress(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdate(4), default);

        // en copies are the first four ids; lastBookRead counts chapters, not language copies.
        Assert.True(Progress(seeded.Chapters[3])!.Completed);
        var v1 = Assert.IsType<KomgaTachiyomiProgress>(Ok(await Controller(userId).TachiyomiProgress(
            seeded.SeriesId.ToString(), default)));
        Assert.Equal(4, v1.BooksCount);
        Assert.Equal(4, v1.BooksReadCount);
        Assert.Equal(4, v1.LastReadContinuousIndex);
    }

    private static object? Ok(IActionResult result) => Assert.IsType<OkObjectResult>(result).Value;

    private (int UserId, string Token) SeedReader(bool opds = true, bool komga = true, bool allRootFolders = true)
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseOpds, allRootFolders);
        _db.SetUserConfig(userId,
            (SettingKeys.OpdsEnabled, opds ? "true" : "false"),
            (SettingKeys.KomgaEnabled, komga ? "true" : "false"));
        return (userId, _db.SeedApiKey(userId, UserApiKeyScope.Opds));
    }

    private (int SeriesId, List<int> Chapters) SeedSeries(string title, params decimal[] numbers) =>
        SeedSeries(title, ["en"], numbers);

    /// <summary>A series with a copy of every chapter in each language; chapter ids come language by language.</summary>
    private (int SeriesId, List<int> Chapters) SeedSeries(string title, string[] languages, params decimal[] numbers)
    {
        var seriesId = _db.SeedSeries(title);
        var folder = Path.Combine(_root, title);
        Directory.CreateDirectory(folder);

        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId);
        series.RootFolder!.Path = folder;
        series.FolderName = "";
        var chapters = new List<int>();
        foreach (var (language, number) in languages.SelectMany(l => numbers.Select(n => (l, n))))
        {
            var path = Path.Combine(folder, $"{number}-{language}.cbz");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                for (var i = 1; i <= Pages; i++)
                {
                    using var stream = archive.CreateEntry($"{i:000}.jpg").Open();
                    stream.WriteByte(0xFF);
                }
            }

            var file = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = Path.GetFileName(path),
                Size = new FileInfo(path).Length,
                SourceName = "Test",
                DateAdded = DateTime.UtcNow,
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter { SeriesId = seriesId, Number = number, Language = language, ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            chapters.Add(chapter.Id);
        }

        return (seriesId, chapters);
    }

    /// <summary>One chapter whose archive holds exactly these pages.</summary>
    private (int SeriesId, int ChapterId) SeedImageSeries(string title, params (string Name, byte[] Bytes)[] pages)
    {
        var seriesId = _db.SeedSeries(title);
        var folder = Path.Combine(_root, title);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "1.cbz");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (name, bytes) in pages)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }

        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId);
        series.RootFolder!.Path = folder;
        series.FolderName = "";
        var file = new ChapterFile
        {
            SeriesId = seriesId, RelativePath = "1.cbz", Size = new FileInfo(path).Length, SourceName = "Test",
            DateAdded = DateTime.UtcNow,
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return (seriesId, chapter.Id);
    }

    private int RootFolderOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.Series.Single(s => s.Id == seriesId).RootFolderId;
    }

    private ChapterProgress? Progress(int chapterId)
    {
        using var db = _db.NewContext();
        return db.ChapterProgress.IgnoreQueryFilters().AsNoTracking().SingleOrDefault(p => p.ChapterId == chapterId);
    }

    private static DefaultHttpContext Request(Action<HttpRequest> configure)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        configure(http.Request);
        return http;
    }

    private KomgaAuthenticator Authenticator()
    {
        var nobody = new DataScope();
        nobody.SetNobody();
        return new KomgaAuthenticator(new OpdsAccessService(new MakiDbContext(_db.Options, nobody), TimeProvider.System),
            _protection);
    }

    /// <summary>A controller as <see cref="KomgaAuthFilter"/> leaves it: the scope narrowed to the token's owner.</summary>
    private KomgaController Controller(int userId, bool allRootFolders = true)
    {
        var db = _db.NewContext(userId, allRootFolders);
        var reader = new ReaderService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new ReadingProgressService(db, _gate, NullLogger<ReadingProgressService>.Instance),
            InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(db), NullLogger<ReaderService>.Instance);
        var catalog = new KomgaCatalogService(db, reader, new ContinueReadingService(db));
        var http = new DefaultHttpContext();
        http.Items[typeof(OpdsAccess)] = new OpdsAccess(true, userId, allRootFolders, Komga: true);
        return new KomgaController(catalog, reader, db, _paths,
            new ReaderThumbnailCache(_paths, reader, NullLogger<ReaderThumbnailCache>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    [Fact]
    public async Task A_marked_file_with_one_chapter_left_lists_the_pages_that_chapter_opens()
    {
        var reader = SeedReader();
        var (_, chapters) = SeedSeries("Marked", 1m);
        using (var db = _db.NewContext())
        {
            var file = db.ChapterFiles.Single();
            (file.PageCount, file.ChapterMarks) = (Pages, $"{Pages}|1:0,2:1");
            db.SaveChanges();
        }

        var book = Assert.IsType<KomgaBook>(Ok(await Controller(reader.UserId).Book(chapters[0].ToString(), default)));

        Assert.Equal(1, book.Media.PagesCount);
    }

    // ---- marks that are not reading ----

    [Fact]
    public async Task Marking_unread_or_watched_does_not_put_a_series_on_top_of_on_deck()
    {
        var read = SeedSeries("Read", 1m, 2m);
        var unread = SeedSeries("Marked unread", 1m, 2m);
        var watched = SeedSeries("Watched", 1m, 2m);
        var (userId, _) = SeedReader();
        await Controller(userId).SetBookProgress(read.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        using (var db = _db.NewContext())
        {
            var later = DateTime.UtcNow.AddHours(1);
            db.ChapterProgress.AddRange(
                new ChapterProgress
                {
                    UserId = userId, SeriesId = unread.SeriesId, ChapterId = unread.Chapters[0],
                    StartedAt = later, UpdatedAt = later, UnreadAt = later,
                },
                new ChapterProgress
                {
                    UserId = userId, SeriesId = watched.SeriesId, ChapterId = watched.Chapters[0],
                    StartedAt = later, UpdatedAt = later, Completed = true, Watched = true,
                });
            db.SaveChanges();
        }

        var deck = Assert.IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).OnDeck(unpaged: true)));

        Assert.Equal(read.Chapters[1].ToString(), Assert.Single(deck.Content).Id);
    }

    [Fact]
    public async Task A_tracker_update_leaves_an_earlier_chapter_marked_unread_alone_and_counts_the_new_one()
    {
        var seeded = SeedSeries("Reread", 1m, 2m, 3m, 4m);
        var (userId, _) = SeedReader();
        await Controller(userId).SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(3), default);
        await Controller(userId).ClearBookProgress(seeded.Chapters[1].ToString(), default);

        await Controller(userId).SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(4), default);

        Assert.False(Progress(seeded.Chapters[1])!.Completed);
        Assert.NotNull(Progress(seeded.Chapters[1])!.UnreadAt);
        Assert.True(Progress(seeded.Chapters[3])!.Completed);
        Assert.False(Progress(seeded.Chapters[3])!.BulkMarked);
        using var db = _db.NewContext();
        Assert.Equal(1, db.StatsEvents.Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => e.Value));
    }

    [Fact]
    public async Task A_tracker_update_to_a_chapter_marked_unread_reads_it_again()
    {
        var seeded = SeedSeries("Again", 1m, 2m);
        var (userId, _) = SeedReader();
        await Controller(userId).SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(2), default);
        await Controller(userId).ClearBookProgress(seeded.Chapters[1].ToString(), default);

        await Controller(userId).SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(2), default);

        Assert.True(Progress(seeded.Chapters[1])!.Completed);
    }
}
