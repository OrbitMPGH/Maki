using System.IO.Compression;
using System.Xml.Linq;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Opds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The OPDS catalogue: which entries a feed holds, and the details reading apps actually key off —
/// the PSE streaming link's page count and placeholder, acquisition types, and paging links.
/// </summary>
public sealed class OpdsCatalogTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly ReadingProgressGate _gate = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-opds-tests", Guid.NewGuid().ToString("N"));
    private static readonly OpdsContext Ctx = new(string.Empty, "tok3n");

    public OpdsCatalogTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private OpdsCatalogService Catalog() => Catalog(_db.NewContext());

    private ReaderService Reader(Maki.Data.MakiDbContext context) =>
        new(context, _archives, new ReadingProgressService(context, _gate, NullLogger<ReadingProgressService>.Instance),
            InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(context), NullLogger<ReaderService>.Instance);

    private OpdsCatalogService Catalog(Maki.Data.MakiDbContext context)
    {
        var scopeFactory = _db.ScopeFactory();
        var pusher = InertKavitaPusher.For(scopeFactory);
        var reader = new ReaderService(context, _archives,
            new ReadingProgressService(context, _gate, NullLogger<ReadingProgressService>.Instance),
            pusher, new ReadingSessionService(context), NullLogger<ReaderService>.Instance);
        return new OpdsCatalogService(
            context, reader, new ContinueReadingService(context), new TestLocalizer());
    }

    // ---- feed shape ----

    [Fact]
    public async Task AnUpgradedFileMovesTheEntrysUpdatedDate()
    {
        var added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var (seriesId, _) = SeedSeriesWithChapters("Berserk", "one.cbz", ["1.jpg"], [1m], addedAt: added);
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single().ReplacedAtUtc = added.AddDays(3);
            db.SaveChanges();
        }

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Equal(added.AddDays(3), Assert.Single(feed!.Entries).Updated);
    }

    [Fact]
    public void RootIsANavigationFeedWithASearchDescriptionLink()
    {
        var xml = XDocument.Parse(OpdsXml.Render(Catalog().Root(Ctx)));
        var links = xml.Root!.Elements(OpdsXml.Atom + "link").ToList();

        Assert.Equal(
            OpdsXml.OpenSearchType,
            links.Single(l => (string)l.Attribute("rel")! == "search").Attribute("type")!.Value);
        Assert.Equal("/api/v1/opds/tok3n/search.xml",
            links.Single(l => (string)l.Attribute("rel")! == "search").Attribute("href")!.Value);
        Assert.Equal(3, xml.Root.Elements(OpdsXml.Atom + "entry").Count());
    }

    [Fact]
    public void RenderedFeedDeclaresUtf8()
    {
        // XmlWriter over a StringBuilder is a UTF-16 sink; letting it write the declaration would
        // claim utf-16 on a body served as UTF-8, and strict parsers reject that.
        var xml = OpdsXml.Render(Catalog().Root(Ctx));

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml);
    }

    [Fact]
    public async Task SeriesFeedSkipsSeriesWithNothingDownloaded()
    {
        SeedSeriesWithChapters("Downloaded", "a.cbz", ["001.jpg"], [1m]);
        _db.SeedSeries("Tracked Only");

        var feed = await Catalog().SeriesFeedAsync(Ctx, 0, CancellationToken.None);

        var entry = Assert.Single(feed.Entries);
        Assert.Equal("Downloaded", entry.Title);
        Assert.Equal(1, feed.TotalResults);
    }

    // ---- chapter entries ----

    [Fact]
    public async Task ChapterEntryCarriesAPseStreamAndACbzAcquisitionLink()
    {
        var (seriesId, _) = SeedSeriesWithChapters(
            "Streamed", "s.cbz", ["001.jpg", "002.jpg", "003.jpg"], [5m]);

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);
        var entry = Assert.Single(feed!.Entries);

        Assert.Equal(OpdsFeedKind.Acquisition, feed.Kind);
        // KOReader names the file it saves after the entry, so the series has to be in it here too.
        Assert.Equal("Streamed - Ch.5", entry.Title);
        Assert.Equal(3, entry.Stream!.Count);
        // Zero-based and left verbatim for the client to substitute.
        Assert.EndsWith("/page/{pageNumber}", entry.Stream.HrefTemplate);
        Assert.Null(entry.Stream.LastRead);

        var acquisition = entry.Links!.First(l => l.Rel == OpdsXml.AcquisitionRel);
        Assert.Equal(OpdsXml.ComicBookType, acquisition.Type);
        Assert.EndsWith("/file", acquisition.Href);
        // One link for one file: KOReader draws a button for each.
        Assert.Single(entry.Links!, l => l.Rel.Contains("acquisition"));
    }

    [Fact]
    public async Task ChapterEntryPointsItsImageLinksAtItsOwnFirstPage()
    {
        // Reading apps draw a chapter grid from the entry's image links. The series cover there
        // made every chapter look the same, and page/0 would record a read on every grid draw.
        var (seriesId, chapters) = SeedSeriesWithChapters("Pictured", "p.cbz", ["001.jpg", "002.jpg"], [1m]);

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);
        var entry = Assert.Single(feed!.Entries);

        var image = entry.Links!.Single(l => l.Rel == OpdsXml.ImageRel).Href;
        Assert.StartsWith($"{Ctx.Base}/chapter/{chapters[0]}/cover?v=", image);
        Assert.StartsWith($"{Ctx.Base}/chapter/{chapters[0]}/thumbnail?v=", entry.Links!.Single(l => l.Rel == OpdsXml.ThumbnailRel).Href);
        Assert.DoesNotContain(entry.Links!, l => l.Href.Contains("/page/0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMeasuredSingleChapterFileIsListedWithoutOpeningIt()
    {
        // A converted file whose strips were split: PageCount is the copy as acquired, SplitPageCount the archive.
        var (seriesId, chapters) = SeedSeriesWithChapters("Measured", "m.cbz",
            ["001.jpg", "002-01.jpg", "002-02.jpg", "003-01.jpg", "003-02.jpg"], [1m]);
        var (_, unmeasured) = SeedSeriesWithChapters("Unmeasured", "u.cbz", ["001.jpg", "002.jpg"], [1m]);
        var (_, resized) = SeedSeriesWithChapters("Resized", "r.cbz", ["001.jpg", "002.jpg"], [1m]);
        var (_, rewritten) = SeedSeriesWithChapters("Rewritten", "w.cbz", ["001.jpg", "002.jpg"], [1m]);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "w.cbz"), DateTime.UtcNow.AddMinutes(5));
        using (var db = _db.NewContext())
        {
            var file = db.ChapterFiles.Single(f => f.RelativePath == "m.cbz");
            file.PageCount = 3;
            file.SplitPageCount = 5;
            var other = db.ChapterFiles.Single(f => f.RelativePath == "r.cbz");
            other.PageCount = 9;
            other.Size += 1;
            var stale = db.ChapterFiles.Single(f => f.RelativePath == "w.cbz");
            stale.PageCount = 9;
            // A conversion check that skipped the file did not measure it.
            stale.ConversionCheckedAtUtc = DateTime.UtcNow.AddMinutes(10);
            db.SaveChanges();
        }

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        var entry = Assert.Single(feed!.Entries);
        Assert.Equal(5, entry.Stream!.Count);
        Assert.Equal(0, _archives.Loads);

        // A same-size file written after its row was recorded may hold other pages.
        var slices = await Reader(_db.NewContext()).FeedSlicesAsync(
            [chapters[0], unmeasured[0], resized[0], rewritten[0]], CancellationToken.None);
        Assert.Equal(2, slices[unmeasured[0]].PageCount);
        Assert.Equal(2, slices[resized[0]].PageCount);
        Assert.Equal(2, slices[rewritten[0]].PageCount);
        Assert.Equal(3, _archives.Loads);
    }

    [Fact]
    public async Task ChaptersSharingAVolumeAreSlicedFromTheArchiveEvenWhenMeasured()
    {
        var (seriesId, chapters) = SeedSeriesWithChapters(
            "Volume", "v.cbz", ["S - c001 - p001.png", "S - c001 - p002.png", "S - c002 - p001.png"], [1m, 2m]);
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.RelativePath == "v.cbz").PageCount = 3;
            db.SaveChanges();
        }

        var slices = await Reader(_db.NewContext()).FeedSlicesAsync(chapters, CancellationToken.None);

        Assert.Equal((0, 2), (slices[chapters[0]].StartPage, slices[chapters[0]].PageCount));
        Assert.Equal((2, 1), (slices[chapters[1]].StartPage, slices[chapters[1]].PageCount));
    }

    [Fact]
    public async Task AnArchivedSeriesHasNoChaptersFeed()
    {
        var (seriesId, _) = SeedSeriesWithChapters("Shelved", "shelved.cbz", ["001.jpg"], [1m]);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).ArchivedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        Assert.Null(await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None));
    }

    [Fact]
    public async Task PseCountIsTheChaptersSliceNotTheWholeVolume()
    {
        // One archive backing three chapters: a reader told the volume's page count would page
        // right past the end of the chapter it opened.
        var (seriesId, chapters) = SeedSeriesWithChapters("Volume", "v1.cbz",
            [
                "S - c001 - p001.png", "S - c001 - p002.png",
                "S - c002 - p001.png",
                "S - c003 - p001.png", "S - c003 - p002.png", "S - c003 - p003.png"
            ],
            [1m, 2m, 3m]);

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);
        var counts = feed!.Entries.ToDictionary(e => e.Title, e => e.Stream!.Count);

        Assert.Equal(2, counts["Volume - Ch.1"]);
        Assert.Equal(1, counts["Volume - Ch.2"]);
        Assert.Equal(3, counts["Volume - Ch.3"]);
        Assert.Equal(3, chapters.Count);
    }

    [Fact]
    public async Task ChapterWhoseFileIsGoneIsDroppedRatherThanListed()
    {
        var (seriesId, _) = SeedSeriesWithChapters("Missing", "gone.cbz", ["001.jpg"], [1m]);
        File.Delete(Path.Combine(_root, "gone.cbz"));

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Empty(feed!.Entries);
    }

    [Fact]
    public async Task OneShotsSortAfterNumberedChapters()
    {
        var (seriesId, _) = SeedSeriesWithChapters("Order", "o.cbz", ["001.jpg"], [2m, null, 1m]);

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Equal(["Order - Ch.1", "Order - Ch.2", "Order - One-shot"], feed!.Entries.Select(e => e.Title));
    }

    [Fact]
    public async Task LastReadReportsPagesReadNotThePageIndex()
    {
        // pse:lastRead is what a reader renders as "read N of M", so it is one-based.
        var (seriesId, chapters) = SeedSeriesWithChapters(
            "Progress", "p.cbz", ["001.jpg", "002.jpg", "003.jpg"], [1m]);
        await using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1,
                SeriesId = seriesId,
                ChapterId = chapters[0],
                PageIndex = 1,
                PageCount = 3,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Equal(2, Assert.Single(feed!.Entries).Stream!.LastRead);
    }

    [Fact]
    public async Task LastReadDateRidesAlongSoReadersCanResolveSyncConflicts()
    {
        var stamp = new DateTime(2026, 5, 4, 12, 0, 0, DateTimeKind.Utc);
        var (seriesId, chapters) = SeedSeriesWithChapters("Dated", "dt.cbz", ["001.jpg", "002.jpg"], [1m]);
        await using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1,
                SeriesId = seriesId,
                ChapterId = chapters[0],
                PageIndex = 0,
                PageCount = 2,
                StartedAt = stamp,
                UpdatedAt = stamp
            });
            await db.SaveChangesAsync();
        }

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Equal(stamp, Assert.Single(feed!.Entries).Stream!.LastReadDate);
    }

    // ---- multi-language ----

    [Fact]
    public async Task TheSameChapterInTwoLanguagesIsLabelledWithEach()
    {
        // Chapter identity is (Number, Language), and ChapterLabel renders only the number — two
        // entries both called "Bilingual - Ch.1" would be indistinguishable in a reader.
        var seriesId = SeedMultiLanguage("Bilingual", "bi.cbz", ["001.jpg"], [(1m, "en"), (1m, "es"), (2m, "en")]);

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Contains("Bilingual - Ch.1 [en]", feed!.Entries.Select(e => e.Title));
        Assert.Contains("Bilingual - Ch.1 [es]", feed.Entries.Select(e => e.Title));
        // Chapter 2 exists in one language only, so it stays clean.
        Assert.Contains("Bilingual - Ch.2", feed.Entries.Select(e => e.Title));
    }

    [Fact]
    public async Task ASeriesInTwoLanguagesListsOneAfterTheOtherAndTheOneBeingReadFirst()
    {
        // Meguru goes to the next entry after the last page, which was the same chapter in the other language.
        var seriesId = SeedMultiLanguage("Ordered", "or.cbz", ["001.jpg"], [(1m, "en"), (1m, "es"), (2m, "en"), (2m, "es"), (3m, "en")]);
        async Task<string[]> Labels() => (await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None))!
            .Entries.Select(e => e.Title.Replace("Ordered - ", "")).ToArray();

        Assert.Equal(["Ch.1 [en]", "Ch.2 [en]", "Ch.3", "Ch.1 [es]", "Ch.2 [es]"], await Labels());

        await using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = seriesId, ChapterId = db.Chapters.Single(c => c.Language == "es" && c.Number == 1).Id,
                PageCount = 1, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(["Ch.1 [es]", "Ch.2 [es]", "Ch.1 [en]", "Ch.2 [en]", "Ch.3"], await Labels());
    }

    [Theory]
    [InlineData(1, 2)]
    // Half read here and finished in Kavita: nothing was written after it.
    [InlineData(0, 3)]
    public async Task AChapterReadAgainReportsThePageItIsOn(int minutesAfter, int page)
    {
        var (seriesId, chapters) = SeedSeriesWithChapters("Again", "ag.cbz", ["001.jpg", "002.jpg", "003.jpg"], [1m]);
        await using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = seriesId, ChapterId = chapters[0], PageIndex = 1, PageCount = 3,
                Completed = true, StartedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow.Date, UpdatedAt = DateTime.UtcNow.Date.AddMinutes(minutesAfter)
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(page, Assert.Single((await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None))!.Entries).Stream!.LastRead);
    }

    [Fact]
    public async Task ACompletedChapterReportsEveryPageRead()
    {
        var (seriesId, chapters) = SeedSeriesWithChapters(
            "Done", "d.cbz", ["001.jpg", "002.jpg"], [1m]);
        await using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1,
                SeriesId = seriesId,
                ChapterId = chapters[0],
                PageIndex = 1,
                // Kavita-imported rows carry PageCount 0; the count must come off the slice.
                PageCount = 0,
                Completed = true,
                External = true,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, CancellationToken.None);

        Assert.Equal(2, Assert.Single(feed!.Entries).Stream!.LastRead);
    }

    // ---- paging ----

    [Fact]
    public async Task PagingLinksStopAtTheEndOfTheCatalogue()
    {
        for (var i = 0; i < OpdsCatalogService.SeriesPageSize + 1; i++)
        {
            SeedSeriesWithChapters($"Series {i:D3}", $"s{i}.cbz", ["001.jpg"], [1m]);
        }

        var catalog = Catalog();
        var first = await catalog.SeriesFeedAsync(Ctx, 0, CancellationToken.None);
        var second = await catalog.SeriesFeedAsync(Ctx, 1, CancellationToken.None);

        Assert.Contains(first.Links, l => l.Rel == "next");
        Assert.DoesNotContain(first.Links, l => l.Rel == "previous");
        Assert.DoesNotContain(second.Links, l => l.Rel == "next");
        Assert.Contains(second.Links, l => l.Rel == "previous");
        Assert.Single(second.Entries);
    }

    [Fact]
    public async Task SearchMatchesAlternateTitlesAndAuthors()
    {
        var (spy, _) = SeedSeriesWithChapters("Spy x Family", "s.cbz", ["001.jpg"], [1m]);
        var (other, _) = SeedSeriesWithChapters("Vagabond", "v.cbz", ["001.jpg"], [1m]);
        using (var db = _db.NewContext())
        {
            var series = db.Series.First(s => s.Id == spy);
            series.AltTitles = [new LocalizedTitle("SPY×FAMILY", "ja-Latn"), new LocalizedTitle("Familia Espia", "es")];
            db.Series.First(s => s.Id == other).AuthorArt = "Takehiko Inoue";
            db.SaveChanges();
        }

        var catalog = Catalog();
        var byAlt = await catalog.SearchFeedAsync(Ctx, "espia", 0, CancellationToken.None);
        var byAuthor = await catalog.SearchFeedAsync(Ctx, "INOUE", 0, CancellationToken.None);

        Assert.Equal("Spy x Family", Assert.Single(byAlt.Entries).Title);
        Assert.Equal("Vagabond", Assert.Single(byAuthor.Entries).Title);
    }

    [Fact]
    public async Task SearchFindsAlternateTitlesTheDatabaseStoresEscaped()
    {
        var (spy, _) = SeedSeriesWithChapters("Spy x Family", "s.cbz", ["001.jpg"], [1m]);
        var (kaguya, _) = SeedSeriesWithChapters("Love Is War", "k.cbz", ["001.jpg"], [1m]);
        SeedSeriesWithChapters("100% Pure_Love", "p.cbz", ["001.jpg"], [1m]);
        SeedSeriesWithChapters("100 Percent", "q.cbz", ["001.jpg"], [1m]);
        using (var db = _db.NewContext())
        {
            db.Series.First(s => s.Id == spy).AltTitles = [new LocalizedTitle("SPY×FAMILY", "ja-Latn")];
            db.Series.First(s => s.Id == kaguya).AltTitles = [new LocalizedTitle("Kaguya-sama's War", "en")];
            db.SaveChanges();
        }

        var catalog = Catalog();

        Assert.Equal("Spy x Family", Assert.Single((await catalog.SearchFeedAsync(Ctx, "y×f", 0, CancellationToken.None)).Entries).Title);
        Assert.Equal("Love Is War", Assert.Single((await catalog.SearchFeedAsync(Ctx, "sama's", 0, CancellationToken.None)).Entries).Title);
        Assert.Equal("100% Pure_Love", Assert.Single((await catalog.SearchFeedAsync(Ctx, "0% pure_", 0, CancellationToken.None)).Entries).Title);
    }

    [Fact]
    public async Task SearchPrefilteredInSqlStillFindsATitleOnlyAnAlternateCarries()
    {
        var (berserk, _) = SeedSeriesWithChapters("Berserk", "b.cbz", ["001.jpg"], [1m]);
        SeedSeriesWithChapters("Vagabond", "v.cbz", ["001.jpg"], [1m]);
        using (var db = _db.NewContext())
        {
            db.Series.First(s => s.Id == berserk).AltTitles = [new LocalizedTitle("Kenpuu Denki", "ja-Latn")];
            db.SaveChanges();
        }

        Assert.True(OpdsCatalogService.SqlPrefilterable("puu den"));
        var feed = await Catalog().SearchFeedAsync(Ctx, "puu den", 0, CancellationToken.None);

        Assert.Equal("Berserk", Assert.Single(feed.Entries).Title);
    }

    [Fact]
    public async Task SearchOnlyFindsSeriesInRootFoldersTheReaderMaySee()
    {
        var (granted, _) = SeedSeriesWithChapters("Granted Ippo", "g.cbz", ["001.jpg"], [1m]);
        var (hidden, _) = SeedSeriesWithChapters("Hidden", "h.cbz", ["001.jpg"], [1m]);
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        using (var db = _db.NewContext())
        {
            db.Series.First(s => s.Id == granted).AltTitles = [new LocalizedTitle("Granted Ippö", "de")];
            db.Series.First(s => s.Id == hidden).AltTitles =
                [new LocalizedTitle("Hidden Ippo", "en"), new LocalizedTitle("Hidden Ippö", "de")];
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder
            {
                UserId = reader, RootFolderId = db.Series.First(s => s.Id == granted).RootFolderId
            });
            db.SaveChanges();
        }

        var byPrefilter = await Catalog(_db.NewContext(reader, allRootFolders: false))
            .SearchFeedAsync(Ctx, "ippo", 0, CancellationToken.None);
        var byScan = await Catalog(_db.NewContext(reader, allRootFolders: false))
            .SearchFeedAsync(Ctx, "ippö", 0, CancellationToken.None);

        Assert.Equal("Granted Ippo", Assert.Single(byPrefilter.Entries).Title);
        Assert.Equal("Granted Ippo", Assert.Single(byScan.Entries).Title);
    }

    [Theory]
    [InlineData("100% pure_love!", true)]
    [InlineData("sama's", false)]
    [InlineData("ä", false)]
    public void OnlyNeedlesLikeAgreesOnArePrefilteredInSql(string needle, bool prefiltered) =>
        Assert.Equal(prefiltered, OpdsCatalogService.SqlPrefilterable(needle));

    [Fact]
    public async Task SearchPagesOverTheMatchesNotTheLibrary()
    {
        var total = OpdsCatalogService.SeriesPageSize + 1;
        for (var i = 0; i < total + 5; i++)
        {
            var (id, _) = SeedSeriesWithChapters($"Series {i:D3}", $"s{i}.cbz", ["001.jpg"], [1m]);
            if (i < total)
            {
                using var db = _db.NewContext();
                db.Series.First(s => s.Id == id).AltTitles = [new LocalizedTitle("Shared Alias", "en")];
                db.SaveChanges();
            }
        }

        var catalog = Catalog();
        var first = await catalog.SearchFeedAsync(Ctx, "shared alias", 0, CancellationToken.None);
        var second = await catalog.SearchFeedAsync(Ctx, "shared alias", 1, CancellationToken.None);

        Assert.Equal(OpdsCatalogService.SeriesPageSize, first.Entries.Count);
        Assert.Contains(first.Links, l => l.Rel == "next");
        Assert.Single(second.Entries);
        Assert.DoesNotContain(second.Links, l => l.Rel == "next");
    }

    // ---- shelves ----

    [Fact]
    public async Task OnDeckOffersTheNextUnreadChapterOfARecentlyReadSeries()
    {
        var (seriesId, chapters) = SeedSeriesWithChapters(
            "Deck", "deck.cbz", ["001.jpg"], [1m, 2m]);
        await using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1,
                SeriesId = seriesId,
                ChapterId = chapters[0],
                PageIndex = 0,
                PageCount = 1,
                Completed = true,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var feed = await Catalog().OnDeckFeedAsync(Ctx, CancellationToken.None);

        // Mixed-series shelves prefix the series title — one bare "Ch.2" among many is useless.
        Assert.Equal("Deck - Ch.2", Assert.Single(feed.Entries).Title);
    }

    [Fact]
    public async Task OnDeckIgnoresChaptersMarkedUnreadOrWatched()
    {
        var (unread, unreadChapters) = SeedSeriesWithChapters("Unread", "u.cbz", ["001.jpg"], [1m, 2m]);
        var (watched, watchedChapters) = SeedSeriesWithChapters("Watched", "w.cbz", ["001.jpg"], [1m, 2m]);
        await using (var db = _db.NewContext())
        {
            var now = DateTime.UtcNow;
            db.ChapterProgress.AddRange(
                new ChapterProgress
                {
                    UserId = 1, SeriesId = unread, ChapterId = unreadChapters[0], StartedAt = now, UpdatedAt = now, UnreadAt = now,
                },
                new ChapterProgress
                {
                    UserId = 1, SeriesId = watched, ChapterId = watchedChapters[0], StartedAt = now, UpdatedAt = now,
                    Completed = true, Watched = true,
                });
            await db.SaveChangesAsync();
        }

        Assert.Empty((await Catalog().OnDeckFeedAsync(Ctx, CancellationToken.None)).Entries);
    }

    [Fact]
    public async Task RecentlyAddedListsTheNewestFilesFirst()
    {
        SeedSeriesWithChapters("Old", "old.cbz", ["001.jpg"], [1m], addedAt: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        SeedSeriesWithChapters("New", "new.cbz", ["001.jpg"], [1m], addedAt: new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var feed = await Catalog().RecentFeedAsync(Ctx, CancellationToken.None);

        Assert.Equal(["New - Ch.1", "Old - Ch.1"], feed.Entries.Select(e => e.Title));
    }

    [Fact]
    public async Task RecentlyAddedLeavesOutRelinkedAndRedownloadedFiles()
    {
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var (relinked, _) = SeedSeriesWithChapters("Relinked", "r.cbz", ["001.jpg"], [1m], addedAt: at);
        var (redownloaded, _) = SeedSeriesWithChapters("Redownloaded", "d.cbz", ["001.jpg"], [1m], addedAt: at);
        SeedSeriesWithChapters("Fresh", "f.cbz", ["001.jpg"], [1m], addedAt: at.AddDays(-30));
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.SeriesId == relinked).SourceName = ChapterFile.RelinkSourceName;
            var file = db.ChapterFiles.Single(f => f.SeriesId == redownloaded);
            file.ReplacedAtUtc = file.DateAdded;
            db.SaveChanges();
        }

        var feed = await Catalog().RecentFeedAsync(Ctx, CancellationToken.None);

        Assert.Equal(["Fresh - Ch.1"], feed.Entries.Select(e => e.Title));
    }

    // ---- seeding ----

    private int SeedMultiLanguage(
        string title, string cbzName, string[] entries, (decimal? Number, string Language)[] chapters)
    {
        var (seriesId, _) = SeedSeriesWithChapters(title, cbzName, entries, [], languaged: chapters);
        return seriesId;
    }

    private (int SeriesId, List<int> ChapterIds) SeedSeriesWithChapters(
        string title, string cbzName, string[] entries, decimal?[] numbers, DateTime? addedAt = null,
        (decimal? Number, string Language)[]? languaged = null)
    {
        var seriesId = _db.SeedSeries(title);
        using var db = _db.NewContext();
        var series = db.Series.First(s => s.Id == seriesId);
        db.RootFolders.First(r => r.Id == series.RootFolderId).Path = _root;
        series.FolderName = "";
        db.SaveChanges();

        var path = Path.Combine(_root, cbzName);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var entry in entries)
            {
                using var stream = archive.CreateEntry(entry).Open();
                stream.WriteByte(0xFF);
            }
        }

        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = cbzName,
            Size = new FileInfo(path).Length,
            SourceName = "Test",
            DateAdded = addedAt ?? DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();

        var spec = languaged ?? numbers.Select(n => (Number: n, Language: "en")).ToArray();
        var rows = spec.Select(c => new Chapter
        {
            SeriesId = seriesId,
            Number = c.Number,
            IsOneShot = c.Number is null,
            Language = c.Language,
            ChapterFileId = file.Id
        }).ToList();
        db.Chapters.AddRange(rows);
        db.SaveChanges();

        return (seriesId, rows.Select(r => r.Id).ToList());
    }
}
