using System.Xml.Linq;
using Maki.Core.Opds;
namespace Maki.Api.Tests;
public sealed class OpdsCatalogTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly ReadingProgressGate _gate = new();
    private readonly TempDir _root = new();
    private static readonly OpdsContext Ctx = new(string.Empty, "tok3n");
    public void Dispose() {
        _db.Dispose();
        _root.Dispose();}
    private OpdsCatalogService Catalog() => Catalog(_db.NewContext());
    private ReaderService Reader(MakiDbContext context) => new(context, _archives, new ReadingProgressService(context, _gate, NullLogger<ReadingProgressService>.Instance), InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(context), NullLogger<ReaderService>.Instance);
    private OpdsCatalogService Catalog(MakiDbContext context) {
        var scopeFactory = _db.ScopeFactory();
        var pusher = InertKavitaPusher.For(scopeFactory);
        var reader = new ReaderService(context, _archives, new ReadingProgressService(context, _gate, NullLogger<ReadingProgressService>.Instance), pusher, new ReadingSessionService(context), NullLogger<ReaderService>.Instance);
        return new OpdsCatalogService(context, reader, new ContinueReadingService(context), Loc);
    }
    [Fact] public void RootIsANavigationFeedWithASearchDescriptionLink() {
        var xml = XDocument.Parse(OpdsXml.Render(Catalog().Root(Ctx)));
        var links = xml.Root!.Elements(OpdsXml.Atom + "link").ToList();
        Equal(OpdsXml.OpenSearchType, links.Single(l => (string)l.Attribute("rel")! == "search").Attribute("type")!.Value);
        Equal("/api/v1/opds/tok3n/search.xml", links.Single(l => (string)l.Attribute("rel")! == "search").Attribute("href")!.Value);
        Equal(3, xml.Root.Elements(OpdsXml.Atom + "entry").Count());
    }
    [Fact] public void RenderedFeedDeclaresUtf8() { var xml = OpdsXml.Render(Catalog().Root(Ctx)); StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml); }
    [Fact] public async Task SeriesFeedSkipsSeriesWithNothingDownloaded() {
        SeedSeriesWithChapters("Downloaded", "a.cbz", ["001.jpg"], [1m]);
        _db.SeedSeries("Tracked Only");
        var feed = await Catalog().SeriesFeedAsync(Ctx, 0, default);
        var entry = Single(feed.Entries);
        Equal("Downloaded", entry.Title);
        Equal(1, feed.TotalResults);
    }
    [Fact] public async Task ChapterEntryCarriesAPseStreamAndACbzAcquisitionLink() {
        var (seriesId, _) = SeedSeriesWithChapters("Streamed", "s.cbz", ["001.jpg", "002.jpg", "003.jpg"], [5m]);
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        var entry = Single(feed!.Entries);
        Equal(OpdsFeedKind.Acquisition, feed.Kind);
        Equal("Ch.5", entry.Title);
        Equal(3, entry.Stream!.Count);
        EndsWith("/page/{pageNumber}", entry.Stream.HrefTemplate);
        Null(entry.Stream.LastRead);
        var acquisition = entry.Links!.First(l => l.Rel == OpdsXml.AcquisitionRel);
        Equal(OpdsXml.ComicBookType, acquisition.Type);
        EndsWith("/file", acquisition.Href);
        Contains(entry.Links!, l => l.Rel == OpdsXml.OpenAccessRel);
    }
    [Fact] public async Task ChapterEntryPointsBothImageLinksAtItsOwnThumbnail() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Pictured", "p.cbz", ["001.jpg", "002.jpg"], [1m]);
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        var entry = Single(feed!.Entries);
        var image = entry.Links!.Single(l => l.Rel == OpdsXml.ImageRel).Href;
        StartsWith($"{Ctx.Base}/chapter/{chapters[0]}/thumbnail?v=", image);
        Equal(image, entry.Links!.Single(l => l.Rel == OpdsXml.ThumbnailRel).Href);
        DoesNotContain(entry.Links!, l => l.Href.Contains("/page/0", Ordinal));
    }
    [Fact] public async Task AMeasuredSingleChapterFileIsListedWithoutOpeningIt() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Measured", "m.cbz", ["001.jpg", "002-01.jpg", "002-02.jpg", "003-01.jpg", "003-02.jpg"], [1m]);
        var (_, unmeasured) = SeedSeriesWithChapters("Unmeasured", "u.cbz", ["001.jpg", "002.jpg"], [1m]);
        var (_, resized) = SeedSeriesWithChapters("Resized", "r.cbz", ["001.jpg", "002.jpg"], [1m]);
        var (_, rewritten) = SeedSeriesWithChapters("Rewritten", "w.cbz", ["001.jpg", "002.jpg"], [1m]);
        File.SetLastWriteTimeUtc(Combine(_root, "w.cbz"), DateTime.UtcNow.AddMinutes(5));
        _db.Do(db =>
{
var file = db.ChapterFiles.Single(f => f.RelativePath == "m.cbz");
            file.PageCount = 3;
            file.SplitPageCount = 5;
            var other = db.ChapterFiles.Single(f => f.RelativePath == "r.cbz");
            other.PageCount = 9;
            other.Size += 1;
            var stale = db.ChapterFiles.Single(f => f.RelativePath == "w.cbz");
            stale.PageCount = 9;
            stale.ConversionCheckedAtUtc = DateTime.UtcNow.AddMinutes(10);
});
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        var entry = Single(feed!.Entries);
        Equal(5, entry.Stream!.Count);
        Equal(0, _archives.Loads);
        var slices = await Reader(_db.NewContext()).FeedSlicesAsync([chapters[0], unmeasured[0], resized[0], rewritten[0]], default);
        Equal(2, slices[unmeasured[0]].PageCount);
        Equal(2, slices[resized[0]].PageCount);
        Equal(2, slices[rewritten[0]].PageCount);
        Equal(3, _archives.Loads);
    }
    [Fact] public async Task ChaptersSharingAVolumeAreSlicedFromTheArchiveEvenWhenMeasured() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Volume", "v.cbz", ["S - c001 - p001.png", "S - c001 - p002.png", "S - c002 - p001.png"], [1m, 2m]);
        _db.Do(db => db.ChapterFiles.Single(f => f.RelativePath == "v.cbz").PageCount = 3);
        var slices = await Reader(_db.NewContext()).FeedSlicesAsync(chapters, default);
        Equal((0, 2), (slices[chapters[0]].StartPage, slices[chapters[0]].PageCount));
        Equal((2, 1), (slices[chapters[1]].StartPage, slices[chapters[1]].PageCount));
    }
    [Fact] public async Task AnArchivedSeriesHasNoChaptersFeed() {
        var (seriesId, _) = SeedSeriesWithChapters("Shelved", "shelved.cbz", ["001.jpg"], [1m]);
        _db.Do(db => db.Series.Single(s => s.Id == seriesId).ArchivedAt = DateTime.UtcNow);
        Null(await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default));
    }
    [Fact] public async Task PseCountIsTheChaptersSliceNotTheWholeVolume() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Volume", "v1.cbz", ["S - c001 - p001.png", "S - c001 - p002.png", "S - c002 - p001.png", "S - c003 - p001.png", "S - c003 - p002.png", "S - c003 - p003.png"], [1m, 2m, 3m]);
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        var counts = feed!.Entries.ToDictionary(e => e.Title, e => e.Stream!.Count);
        Equal(2, counts["Ch.1"]);
        Equal(1, counts["Ch.2"]);
        Equal(3, counts["Ch.3"]);
        Equal(3, chapters.Count);
    }
    [Fact] public async Task ChapterWhoseFileIsGoneIsDroppedRatherThanListed() { var (seriesId, _) = SeedSeriesWithChapters("Missing", "gone.cbz", ["001.jpg"], [1m]); File.Delete(Combine(_root, "gone.cbz")); var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default); Empty(feed!.Entries); }
    [Fact] public async Task OneShotsSortAfterNumberedChapters() { var (seriesId, _) = SeedSeriesWithChapters("Order", "o.cbz", ["001.jpg"], [2m, null, 1m]); var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default); Equal(["Ch.1", "Ch.2", "One-shot"], feed!.Entries.Select(e => e.Title)); }
    [Fact] public async Task LastReadReportsPagesReadNotThePageIndex() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Progress", "p.cbz", ["001.jpg", "002.jpg", "003.jpg"], [1m]);
        await using (var db = _db.NewContext()) {
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapters[0], PageIndex = 1, PageCount = 3, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        Equal(2, Single(feed!.Entries).Stream!.LastRead);
    }
    [Fact] public async Task LastReadDateRidesAlongSoReadersCanResolveSyncConflicts() {
        var stamp = Utc(2026, 5, 4, 12, 0, 0);
        var (seriesId, chapters) = SeedSeriesWithChapters("Dated", "dt.cbz", ["001.jpg", "002.jpg"], [1m]);
        await using (var db = _db.NewContext()) {
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapters[0], PageIndex = 0, PageCount = 2, StartedAt = stamp, UpdatedAt = stamp });
            await db.SaveChangesAsync();
        }
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        Equal(stamp, Single(feed!.Entries).Stream!.LastReadDate);
    }
    [Fact] public async Task TheSameChapterInTwoLanguagesIsLabelledWithEach() {
        var seriesId = SeedMultiLanguage("Bilingual", "bi.cbz", ["001.jpg"], [(1m, "en"), (1m, "es"), (2m, "en")]);
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        Contains("Ch.1 [en]", feed!.Entries.Select(e => e.Title));
        Contains("Ch.1 [es]", feed.Entries.Select(e => e.Title));
        Contains("Ch.2", feed.Entries.Select(e => e.Title));
    }
    [Fact] public async Task ACompletedChapterReportsEveryPageRead() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Done", "d.cbz", ["001.jpg", "002.jpg"], [1m]);
        await using (var db = _db.NewContext()) {
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapters[0], PageIndex = 1, PageCount = 0, Completed = true, External = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var feed = await Catalog().ChaptersFeedAsync(Ctx, seriesId, 0, default);
        Equal(2, Single(feed!.Entries).Stream!.LastRead);
    }
    [Fact] public async Task PagingLinksStopAtTheEndOfTheCatalogue() {
        for (var i = 0; i < OpdsCatalogService.SeriesPageSize + 1; i++) {
            SeedSeriesWithChapters($"Series {i:D3}", $"s{i}.cbz", ["001.jpg"], [1m]);
        }
        var catalog = Catalog();
        var first = await catalog.SeriesFeedAsync(Ctx, 0, default);
        var second = await catalog.SeriesFeedAsync(Ctx, 1, default);
        Contains(first.Links, l => l.Rel == "next");
        DoesNotContain(first.Links, l => l.Rel == "previous");
        DoesNotContain(second.Links, l => l.Rel == "next");
        Contains(second.Links, l => l.Rel == "previous");
        Single(second.Entries);
    }
    [Fact] public async Task SearchMatchesAlternateTitlesAndAuthors() {
        var (spy, _) = SeedSeriesWithChapters("Spy x Family", "s.cbz", ["001.jpg"], [1m]);
        var (other, _) = SeedSeriesWithChapters("Vagabond", "v.cbz", ["001.jpg"], [1m]);
        _db.Do(db =>
{
var series = db.Series.First(s => s.Id == spy); series.AltTitles = [new LocalizedTitle("SPY×FAMILY", "ja-Latn"), new LocalizedTitle("Familia Espia", "es")]; db.Series.First(s => s.Id == other).AuthorArt = "Takehiko Inoue";
});
        var catalog = Catalog();
        var byAlt = await catalog.SearchFeedAsync(Ctx, "espia", 0, default);
        var byAuthor = await catalog.SearchFeedAsync(Ctx, "INOUE", 0, default);
        Equal("Spy x Family", Single(byAlt.Entries).Title);
        Equal("Vagabond", Single(byAuthor.Entries).Title);
    }
    [Fact] public async Task SearchFindsAlternateTitlesTheDatabaseStoresEscaped() {
        var (spy, _) = SeedSeriesWithChapters("Spy x Family", "s.cbz", ["001.jpg"], [1m]);
        var (kaguya, _) = SeedSeriesWithChapters("Love Is War", "k.cbz", ["001.jpg"], [1m]);
        SeedSeriesWithChapters("100% Pure_Love", "p.cbz", ["001.jpg"], [1m]);
        SeedSeriesWithChapters("100 Percent", "q.cbz", ["001.jpg"], [1m]);
        _db.Do(db =>
{
db.Series.First(s => s.Id == spy).AltTitles = [new LocalizedTitle("SPY×FAMILY", "ja-Latn")]; db.Series.First(s => s.Id == kaguya).AltTitles = [new LocalizedTitle("Kaguya-sama's War", "en")];
});
        var catalog = Catalog();
        Equal("Spy x Family", Single((await catalog.SearchFeedAsync(Ctx, "y×f", 0, default)).Entries).Title);
        Equal("Love Is War", Single((await catalog.SearchFeedAsync(Ctx, "sama's", 0, default)).Entries).Title);
        Equal("100% Pure_Love", Single((await catalog.SearchFeedAsync(Ctx, "0% pure_", 0, default)).Entries).Title);
    }
    [Fact] public async Task SearchPrefilteredInSqlStillFindsATitleOnlyAnAlternateCarries() {
        var (berserk, _) = SeedSeriesWithChapters("Berserk", "b.cbz", ["001.jpg"], [1m]);
        SeedSeriesWithChapters("Vagabond", "v.cbz", ["001.jpg"], [1m]);
        _db.Do(db => db.Series.First(s => s.Id == berserk).AltTitles = [new LocalizedTitle("Kenpuu Denki", "ja-Latn")]);
        True(OpdsCatalogService.SqlPrefilterable("puu den"));
        var feed = await Catalog().SearchFeedAsync(Ctx, "puu den", 0, default);
        Equal("Berserk", Single(feed.Entries).Title);
    }
    [Fact] public async Task SearchOnlyFindsSeriesInRootFoldersTheReaderMaySee() {
        var (granted, _) = SeedSeriesWithChapters("Granted Ippo", "g.cbz", ["001.jpg"], [1m]);
        var (hidden, _) = SeedSeriesWithChapters("Hidden", "h.cbz", ["001.jpg"], [1m]);
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        _db.Do(db =>
{
db.Series.First(s => s.Id == granted).AltTitles = [new LocalizedTitle("Granted Ippö", "de")];
            db.Series.First(s => s.Id == hidden).AltTitles =
                [new LocalizedTitle("Hidden Ippo", "en"), new LocalizedTitle("Hidden Ippö", "de")];
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = db.Series.First(s => s.Id == granted).RootFolderId });
});
        var byPrefilter = await Catalog(_db.NewContext(reader, allRootFolders: false)).SearchFeedAsync(Ctx, "ippo", 0, default);
        var byScan = await Catalog(_db.NewContext(reader, allRootFolders: false)).SearchFeedAsync(Ctx, "ippö", 0, default);
        Equal("Granted Ippo", Single(byPrefilter.Entries).Title);
        Equal("Granted Ippo", Single(byScan.Entries).Title);
    }
    [Theory] [InlineData("100% pure_love!", true)]
    [InlineData("sama's", false)]
    [InlineData("ä", false)]
    public void OnlyNeedlesLikeAgreesOnArePrefilteredInSql(string needle, bool prefiltered) => Equal(prefiltered, OpdsCatalogService.SqlPrefilterable(needle));
    [Fact] public async Task SearchPagesOverTheMatchesNotTheLibrary() {
        var total = OpdsCatalogService.SeriesPageSize + 1;
        for (var i = 0; i < total + 5; i++) {
            var (id, _) = SeedSeriesWithChapters($"Series {i:D3}", $"s{i}.cbz", ["001.jpg"], [1m]);
            if (i < total) { using var db = _db.NewContext(); db.Series.First(s => s.Id == id).AltTitles = [new LocalizedTitle("Shared Alias", "en")]; db.SaveChanges(); }
        }
        var catalog = Catalog();
        var first = await catalog.SearchFeedAsync(Ctx, "shared alias", 0, default);
        var second = await catalog.SearchFeedAsync(Ctx, "shared alias", 1, default);
        Equal(OpdsCatalogService.SeriesPageSize, first.Entries.Count);
        Contains(first.Links, l => l.Rel == "next");
        Single(second.Entries);
        DoesNotContain(second.Links, l => l.Rel == "next");
    }
    [Fact] public async Task OnDeckOffersTheNextUnreadChapterOfARecentlyReadSeries() {
        var (seriesId, chapters) = SeedSeriesWithChapters("Deck", "deck.cbz", ["001.jpg"], [1m, 2m]);
        await using (var db = _db.NewContext()) {
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapters[0], PageIndex = 0, PageCount = 1, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var feed = await Catalog().OnDeckFeedAsync(Ctx, default);
        Equal("Deck - Ch.2", Single(feed.Entries).Title);
    }
    [Fact] public async Task RecentlyAddedListsTheNewestFilesFirst() {
        SeedSeriesWithChapters("Old", "old.cbz", ["001.jpg"], [1m], addedAt: Utc(2026, 1, 1));
        SeedSeriesWithChapters("New", "new.cbz", ["001.jpg"], [1m], addedAt: Utc(2026, 6, 1));
        var feed = await Catalog().RecentFeedAsync(Ctx, default);
        Equal(["New - Ch.1", "Old - Ch.1"], feed.Entries.Select(e => e.Title));
    }
    [Fact] public async Task RecentlyAddedLeavesOutRelinkedAndRedownloadedFiles() {
        var at = Utc(2026, 6, 1);
        var (relinked, _) = SeedSeriesWithChapters("Relinked", "r.cbz", ["001.jpg"], [1m], addedAt: at);
        var (redownloaded, _) = SeedSeriesWithChapters("Redownloaded", "d.cbz", ["001.jpg"], [1m], addedAt: at);
        SeedSeriesWithChapters("Fresh", "f.cbz", ["001.jpg"], [1m], addedAt: at.AddDays(-30));
        _db.Do(db =>
{
db.ChapterFiles.Single(f => f.SeriesId == relinked).SourceName = ChapterFile.RelinkSourceName; var file = db.ChapterFiles.Single(f => f.SeriesId == redownloaded); file.ReplacedAtUtc = file.DateAdded;
});
        var feed = await Catalog().RecentFeedAsync(Ctx, default);
        Equal(["Fresh - Ch.1"], feed.Entries.Select(e => e.Title));
    }
    private int SeedMultiLanguage(string title, string cbzName, string[] entries, (decimal? Number, string Language)[] chapters) { var (seriesId, _) = SeedSeriesWithChapters(title, cbzName, entries, [], languaged: chapters); return seriesId; }
    private (int SeriesId, List<int> ChapterIds) SeedSeriesWithChapters(string title, string cbzName, string[] entries, decimal?[] numbers, DateTime? addedAt = null, (decimal? Number, string Language)[]? languaged = null) {
        var seriesId = _db.SeedSeries(title);
        using var db = _db.NewContext();
        var series = db.Series.First(s => s.Id == seriesId);
        db.RootFolders.First(r => r.Id == series.RootFolderId).Path = _root;
        series.FolderName = "";
        db.SaveChanges();
        var path = Combine(_root, cbzName);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
            foreach (var entry in entries) { using var stream = archive.CreateEntry(entry).Open(); stream.WriteByte(0xFF); }
        }
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = cbzName, Size = new FileInfo(path).Length, SourceName = "Test", DateAdded = addedAt ?? DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var spec = languaged ?? numbers.Select(n => (Number: n, Language: "en")).ToArray();
        var rows = spec.Select(c => new Chapter { SeriesId = seriesId, Number = c.Number, IsOneShot = c.Number is null, Language = c.Language, ChapterFileId = file.Id }).ToList();
        db.Chapters.AddRange(rows);
        db.SaveChanges();
        return (seriesId, rows.Select(r => r.Id).ToList());
    }
}
