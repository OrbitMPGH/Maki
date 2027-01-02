using System.IO.Compression;
using Maki.Api.Configuration;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Images;
using Maki.Core.Kavita;
using Maki.Core.Metadata;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>A folder no metadata provider knows is imported under a typed title and what its files say.</summary>
public class LibraryImportLocalTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly SourceMatchQueue _queue = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-local-import-" + Guid.NewGuid().ToString("N")[..8]);

    public LibraryImportLocalTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void WriteComic(string path, string? comicInfo = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var page = archive.CreateEntry("001.png").Open())
        {
            page.Write(new Raster(8, 12).EncodePng());
        }

        if (comicInfo is not null)
        {
            using var writer = new StreamWriter(archive.CreateEntry("ComicInfo.xml").Open());
            writer.Write(comicInfo);
        }
    }

    private LibraryImportService ImportService(MakiDbContext db)
    {
        var registry = new SourceRegistry([]);
        var link = new CbzLinkService(
            db, registry,
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(),
                NullLogger<KavitaScanService>.Instance),
            new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new SourceAvailability(_settings, registry), TestQuality.Create(registry), _settings,
            NullLogger<CbzLinkService>.Instance);
        var covers = new CoverService(null!, new AppPaths(Path.Combine(_root, ".config")), _settings,
            NullLogger<CoverService>.Instance);
        return new LibraryImportService(
            db, [new NoProvider()], covers, link, _queue,
            new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()),
            _settings, new NamingService(_settings), new StatsEventService(db),
            new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance), new TestLocalizer(),
            new TestCurrentUser(1), null!, NullLogger<LibraryImportService>.Instance);
    }

    private int SeedRoot()
    {
        using var db = _db.NewContext();
        var root = new Maki.Core.Entities.RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        return root.Id;
    }

    [Fact]
    public async Task A_folder_imports_under_its_typed_title_with_what_its_comic_info_says()
    {
        var rootId = SeedRoot();
        const string info = """
            <?xml version="1.0"?>
            <ComicInfo>
              <Series>名偵探柯南</Series>
              <Summary>A detective shrunk to a child.</Summary>
              <Writer>Gosho Aoyama</Writer>
              <Year>1994</Year>
              <Genre>Mystery, Comedy</Genre>
              <Manga>YesAndRightToLeft</Manga>
            </ComicInfo>
            """;
        WriteComic(Path.Combine(_root, "Conan", "名偵探柯南 第01卷.cbz"), info);
        WriteComic(Path.Combine(_root, "Conan", "名偵探柯南 第02卷.cbz"));

        ImportResult result;
        await using (var db = _db.NewContext())
        {
            result = await ImportService(db).ImportAsync(
                rootId, new ImportRequestItem("Conan", "", LocalTitle: " 名偵探柯南 "));
        }

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.FilesAdded);
        await using var check = _db.NewContext();
        var series = await check.Series.SingleAsync();
        Assert.Equal("名偵探柯南", series.Title);
        Assert.Null(series.MangaBakaId);
        Assert.Equal("A detective shrunk to a child.", series.Overview);
        Assert.Equal("Gosho Aoyama", series.AuthorStory);
        Assert.Equal(1994, series.Year);
        Assert.Equal(["Mystery", "Comedy"], series.Genres);
        Assert.Equal(Maki.Core.Entities.SeriesTypes.Manga, series.Type);
        Assert.NotNull(series.CoverPath);
        Assert.True(File.Exists(series.CoverPath));
        Assert.True(series.SourceMatchPending);
    }

    [Fact]
    public async Task Two_local_folders_do_not_share_an_import_lane()
    {
        var lanes = LibraryImportService.ImportLanes(
        [
            new ImportRequestItem("A", "", LocalTitle: "A"),
            new ImportRequestItem("B", "", LocalTitle: "B"),
        ]);

        Assert.Equal(2, lanes.Count);
    }

    [Fact]
    public async Task Importing_the_same_folder_again_is_refused_and_leaves_the_first_series_in_place()
    {
        var rootId = SeedRoot();
        WriteComic(Path.Combine(_root, "Conan", "Conan 01.cbz"));
        var item = new ImportRequestItem("Conan", "", LocalTitle: "Detective Conan");

        ImportResult first;
        await using (var db = _db.NewContext())
        {
            first = await ImportService(db).ImportAsync(rootId, item);
        }

        Assert.True(first.Success, first.Error);
        ImportResult second;
        LibraryImportPlan plan;
        await using (var db = _db.NewContext())
        {
            plan = await ImportService(db).PlanAsync(rootId, item with { FolderName = first.NewFolderName! });
            second = await ImportService(db).ImportAsync(rootId, item with { FolderName = first.NewFolderName! });
        }

        Assert.NotNull(plan.Error);
        Assert.False(second.Success);
        await using var check = _db.NewContext();
        var series = await check.Series.SingleAsync();
        Assert.Equal(first.NewFolderName, series.FolderName);
        Assert.True(File.Exists(Path.Combine(_root, series.FolderName, "Conan 01.cbz")));
    }

    [Fact]
    public async Task The_preview_of_loose_files_reads_their_comic_info_like_the_import()
    {
        var rootId = SeedRoot();
        WriteComic(Path.Combine(_root, "Conan 01.cbz"), "<ComicInfo><Year>1994</Year></ComicInfo>");
        var item = new ImportRequestItem("Conan", "", ["Conan 01.cbz"], "Detective Conan");

        LibraryImportPlan plan;
        await using (var db = _db.NewContext())
        {
            plan = await ImportService(db).PlanAsync(rootId, item);
        }

        ImportResult result;
        await using (var db = _db.NewContext())
        {
            result = await ImportService(db).ImportAsync(rootId, item);
        }

        Assert.Null(plan.Error);
        Assert.True(result.Success, result.Error);
        Assert.Contains("1994", result.NewFolderName);
        Assert.Equal(result.NewFolderName, plan.SeriesFolderName);
    }

    [Fact]
    public void A_named_cover_image_beats_the_first_page()
    {
        var dir = Path.Combine(_root, "Covered");
        WriteComic(Path.Combine(dir, "Covered 01.cbz"));
        var poster = new Raster(4, 4).EncodePng();
        File.WriteAllBytes(Path.Combine(dir, "folder.png"), new Raster(2, 2).EncodePng());
        File.WriteAllBytes(Path.Combine(dir, "cover.png"), poster);

        var cover = Maki.Core.Import.LocalSeriesMetadata.FindCover(dir, Maki.Core.Import.ComicSourceScanner.Scan(dir));

        Assert.Equal(poster, cover);
    }

    [Theory]
    [InlineData("Teen", "safe")]
    [InlineData("everyone", "safe")]
    [InlineData("MA15+", "suggestive")]
    [InlineData("Mature 17+", "suggestive")]
    [InlineData("R18+", "erotica")]
    [InlineData("Adults Only 18+", "erotica")]
    [InlineData("X18+", "pornographic")]
    [InlineData("Rating Pending", null)]
    public void Reads_the_comic_info_age_rating(string ageRating, string? contentRating)
    {
        var prefixed = Maki.Core.Import.LocalSeriesMetadata.From("Series", new Maki.Core.ComicInfo.ComicInfo
        {
            Genre = "Demographic: Shounen, Tags: Romance, Content Rating: Safe, romance, Drama", Tags = "School, Time Travel",
        });
        Assert.Equal(["Shounen", "Romance", "Drama"], prefixed.Genres);
        Assert.Equal(["School", "Time Travel"], prefixed.Tags);

        var metadata = Maki.Core.Import.LocalSeriesMetadata.From(
            "T", new Maki.Core.ComicInfo.ComicInfo { AgeRating = ageRating, Manga = "Yes" });

        Assert.Equal(contentRating, metadata.ContentRating);
        Assert.Equal(Maki.Core.Entities.SeriesTypes.Manga, metadata.Type);
    }

    private sealed class NoProvider : IMetadataProvider
    {
        public string Name => "none";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) =>
            Task.FromResult<SeriesMetadata?>(null);
    }
}
