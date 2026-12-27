using System.IO.Compression;
using Maki.Api.Komga;
using Maki.Api.Services;
using Maki.Core.ComicInfo;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Opds;
using Maki.Core.Paths;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// End-to-end checks for issue #325: release-group junk chapter titles filtered across sync,
/// Komga, OPDS and ComicInfo, plus configurable chapter display title formatting and hardlink
/// safety during ComicInfo refresh.
/// </summary>
public sealed class ChapterTitleFormatApiTests : IDisposable
{
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly FakeAppSettings _settings = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly ReadingProgressGate _gate = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-title-fmt-" + Guid.NewGuid().ToString("N")[..8]);

    public ChapterTitleFormatApiTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private ReaderService Reader(Maki.Data.MakiDbContext db) =>
        new(db, _archives, new ReadingProgressService(db, _gate, NullLogger<ReadingProgressService>.Instance),
            InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(db), NullLogger<ReaderService>.Instance);

    private KomgaCatalogService Komga(Maki.Data.MakiDbContext db) =>
        new(db, Reader(db), new ContinueReadingService(db), new NamingService(_settings));

    private OpdsCatalogService Opds(Maki.Data.MakiDbContext db) =>
        new(db, Reader(db), new ContinueReadingService(db), new TestLocalizer(), new NamingService(_settings));

    private CbzLinkService Linker(Maki.Data.MakiDbContext db)
    {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(
            db,
            registry,
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(),
                NullLogger<KavitaScanService>.Instance),
            new StatsEventService(db),
            _archives,
            new SourceAvailability(_settings, registry),
            TestQuality.Create(registry),
            _settings,
            NullLogger<CbzLinkService>.Instance);
    }

    private string CreateCbz(string folder, string fileName, string? comicInfoXml = null)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        if (comicInfoXml is not null)
        {
            var entry = archive.CreateEntry("ComicInfo.xml");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(comicInfoXml);
        }

        var page = archive.CreateEntry("001.jpg", CompressionLevel.NoCompression);
        using var stream = page.Open();
        stream.Write("fake"u8);
        return path;
    }

    private static ComicInfo ReadComicInfo(string cbzPath)
    {
        using var archive = ZipFile.OpenRead(cbzPath);
        var entry = archive.Entries.Single(e => e.Name == "ComicInfo.xml");
        using var stream = entry.Open();
        return ComicInfoBuilder.Deserialize(stream)!;
    }

    private (int SeriesId, int RootFolderId) SeedDownloadedChapters(
        string seriesTitle,
        params (decimal? Number, int? Volume, string? Title, string Language, bool OneShot, DateTime? EditedAt)[] specs)
    {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = seriesTitle,
            SortTitle = seriesTitle.ToLowerInvariant(),
            FolderName = seriesTitle,
            RootFolderId = root.Id,
            Year = 2012
        };
        db.Series.Add(series);
        db.SaveChanges();

        var index = 0;
        foreach (var spec in specs)
        {
            index++;
            var fileName = $"{seriesTitle} Ch.{spec.Number ?? index}-{spec.Language}.cbz";
            CreateCbz(seriesTitle, fileName);
            var file = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = Path.Combine(seriesTitle, fileName),
                Size = 100,
                DateAdded = DateTime.UtcNow.AddMinutes(index),
                PageCount = 1,
                SourceName = "mangafire"
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();

            db.Chapters.Add(new Chapter
            {
                SeriesId = series.Id,
                Number = spec.Number,
                Volume = spec.Volume,
                Title = spec.Title,
                Language = spec.Language,
                IsOneShot = spec.OneShot,
                EditedAt = spec.EditedAt,
                ChapterFileId = file.Id
            });
        }

        db.SaveChanges();
        return (series.Id, root.Id);
    }

    [Fact]
    public async Task Komga_automatic_filters_junk_titles_and_custom_format_applies_to_metadata_title_only()
    {
        var (seriesId, _) = SeedDownloadedChapters(
            "ONE-PUNCH MAN",
            (1m, 1, "(1r0n)", "en", false, null),
            (2m, 1, "Crab and Job Hunting", "en", false, null),
            (3m, null, "(1r0n)", "en", false, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        // Automatic mode: junk "(1r0n)" falls back to label, real title kept, manual edit preserved.
        using (var db = _db.NewContext())
        {
            var page = await Komga(db).SeriesBooksAsync(seriesId, null, null, 0, 50, CancellationToken.None);
            Assert.NotNull(page);
            Assert.Equal("Vol.1 Ch.1", page!.Content[0].Name);
            Assert.Equal("Vol.1 Ch.1", page.Content[0].Metadata.Title);
            Assert.Equal("Vol.1 Ch.2", page.Content[1].Name);
            Assert.Equal("Crab and Job Hunting", page.Content[1].Metadata.Title);
            Assert.Equal("(1r0n)", page.Content[2].Metadata.Title);
        }

        // Custom format: formats metadata.title while keeping book.name as ChapterLabel.
        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat,
            "<Volume {Chapter Volume}, >Chapter {Chapter Number}< - {Chapter Title}>");
        using (var db = _db.NewContext())
        {
            var page = await Komga(db).SeriesBooksAsync(seriesId, null, null, 0, 50, CancellationToken.None);
            Assert.NotNull(page);
            Assert.Equal("Vol.1 Ch.1", page!.Content[0].Name);
            Assert.Equal("Volume 1, Chapter 1", page.Content[0].Metadata.Title);
            Assert.Equal("Volume 1, Chapter 2 - Crab and Job Hunting", page.Content[1].Metadata.Title);
            Assert.Equal("Chapter 3 - (1r0n)", page.Content[2].Metadata.Title);
        }
    }

    [Fact]
    public async Task Komga_and_opds_skip_language_suffix_when_custom_format_already_includes_language()
    {
        var (seriesId, _) = SeedDownloadedChapters(
            "Dandadan",
            (1m, null, "First", "en", false, null),
            (1m, null, "Primero", "es", false, null));

        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat, "Chapter {Chapter Number} ({Chapter Language})");
        using var db = _db.NewContext();

        var komgaPage = await Komga(db).SeriesBooksAsync(seriesId, null, null, 0, 50, CancellationToken.None);
        Assert.Equal(["Chapter 1 (en)", "Chapter 1 (es)"], komgaPage!.Content.Select(b => b.Metadata.Title).ToList());

        var opdsFeed = await Opds(db).ChaptersFeedAsync(new OpdsContext(string.Empty, "tok"), seriesId, 0, CancellationToken.None);
        Assert.Equal(["Dandadan - Chapter 1 (en)", "Dandadan - Chapter 1 (es)"], opdsFeed!.Entries.Select(e => e.Title).ToList());
    }

    [Fact]
    public async Task Opds_recent_shelf_avoids_duplicating_series_title_when_format_includes_it()
    {
        SeedDownloadedChapters("ONE-PUNCH MAN", (1m, null, "(1r0n)", "en", false, null));
        var ctx = new OpdsContext(string.Empty, "tok");

        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat, "Chapter {Chapter Number}");
        using (var db = _db.NewContext())
        {
            var recent = await Opds(db).RecentFeedAsync(ctx, CancellationToken.None);
            Assert.Equal("ONE-PUNCH MAN - Chapter 1", Assert.Single(recent.Entries).Title);
        }

        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat, "{Series Title} Ch.{Chapter Number}");
        using (var db = _db.NewContext())
        {
            var recent = await Opds(db).RecentFeedAsync(ctx, CancellationToken.None);
            Assert.Equal("ONE-PUNCH MAN Ch.1", Assert.Single(recent.Entries).Title);
        }
    }

    [Fact]
    public async Task Sync_strips_junk_titles_replaces_existing_junk_and_respects_manual_edits()
    {
        var seriesId = _db.SeedSeries(mappings: new SourceMapping
        {
            SourceName = "mangafire",
            SourceSeriesId = "opm",
            Url = "https://mangafire.test/opm",
            Enabled = true
        });

        using (var db = _db.NewContext())
        {
            db.Chapters.AddRange(
                new Chapter { SeriesId = seriesId, Number = 1m, Title = "(1r0n)", Language = "en" },
                new Chapter
                {
                    SeriesId = seriesId, Number = 2m, Title = "(1r0n)", Language = "en",
                    EditedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                });
            await db.SaveChangesAsync();
        }

        var source = new FakeSource
        {
            Name = "mangafire",
            OnListChapters = _ =>
            [
                new SourceChapter("mangafire", "opm", "c1", "1", 1m, null, "One Punch", "en", null, null),
                new SourceChapter("mangafire", "opm", "c2", "2", 2m, null, "Real Title", "en", null, null),
                new SourceChapter("mangafire", "opm", "c3", "3", 3m, null, "(1r0n)", "en", null, null),
            ]
        };

        var sync = new ChapterSyncService(
            _db.NewContext(),
            new SourceRegistry([source]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            _settings,
            NullLogger<ChapterSyncService>.Instance);

        await sync.SyncSeriesAsync(seriesId);

        using var verify = _db.NewContext();
        var chapters = await verify.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Number).ToListAsync();
        Assert.Equal("One Punch", chapters[0].Title);
        Assert.Equal("(1r0n)", chapters[1].Title); // manual edit preserved
        Assert.Null(chapters[2].Title);            // new chapter junk stripped
    }

    [Fact]
    public async Task UpdateComicInfo_skips_hardlinked_archives_and_respects_replaceTitles_opt_in()
    {
        var seriesTitle = "OPM";
        var file1 = CreateCbz(seriesTitle, "OPM Ch.1.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Title>Original Title</Title><Number>1</Number></ComicInfo>
            """);
        var file2 = CreateCbz(seriesTitle, "OPM Ch.2.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Title>(1r0n)</Title><Number>2</Number></ComicInfo>
            """);
        var hardlinkCopy = Path.Combine(_root, "seeding-copy.cbz");
        var linked = FileLinker.Place(file2, hardlinkCopy, preferHardlink: true) == FilePlacement.Hardlinked;

        int seriesId;
        using (var db = _db.NewContext())
        {
            var root = new RootFolder { Path = _root };
            db.RootFolders.Add(root);
            await db.SaveChangesAsync();

            var series = new Series
            {
                Title = seriesTitle, SortTitle = "opm", FolderName = seriesTitle, RootFolderId = root.Id
            };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            seriesId = series.Id;

            var cf1 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(seriesTitle, "OPM Ch.1.cbz"), Size = 10, SourceName = "import" };
            var cf2 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(seriesTitle, "OPM Ch.2.cbz"), Size = 10, SourceName = "import" };
            db.ChapterFiles.AddRange(cf1, cf2);
            await db.SaveChangesAsync();

            db.Chapters.AddRange(
                new Chapter { SeriesId = series.Id, Number = 1m, Title = "Original Title", ChapterFileId = cf1.Id },
                new Chapter { SeriesId = series.Id, Number = 2m, Title = "(1r0n)", ChapterFileId = cf2.Id });
            await db.SaveChangesAsync();
        }

        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat, "Chapter {Chapter Number}");

        // Default: replaceTitles = false preserves Original Title on file1; file2 skipped if hardlinked.
        using (var db = _db.NewContext())
        {
            var series = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == seriesId);
            var (_, _, skipped) = await Linker(db).UpdateComicInfoAsync(series, replaceTitles: false);
            Assert.Equal("Original Title", ReadComicInfo(file1).Title);
            if (linked)
            {
                Assert.Equal(1, skipped);
                Assert.Equal("(1r0n)", ReadComicInfo(file2).Title);
            }
        }

        // Opt-in: replaceTitles = true overwrites file1's title with custom format, still skips hardlinked file2.
        using (var db = _db.NewContext())
        {
            var series = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == seriesId);
            var (updated, _, skipped) = await Linker(db).UpdateComicInfoAsync(series, replaceTitles: true);
            Assert.Equal(1, updated);
            Assert.Equal("Chapter 1", ReadComicInfo(file1).Title);
            if (linked)
            {
                Assert.Equal(1, skipped);
                Assert.Equal("(1r0n)", ReadComicInfo(file2).Title);
            }
        }
    }

    [Fact]
    public async Task Optional_language_and_series_tokens_that_do_not_render_still_disambiguate()
    {
        var (seriesId, _) = SeedDownloadedChapters(
            "Dandadan",
            (1m, null, "First", "en", false, null),
            (1m, null, "Primero", "es", false, null));

        // Titled chapters choose the first branch, so {Chapter Language} never renders -> [lang] must remain.
        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat,
            "<{Chapter Title}|Chapter {Chapter Number} ({Chapter Language})>");
        using (var db = _db.NewContext())
        {
            var komgaPage = await Komga(db).SeriesBooksAsync(seriesId, null, null, 0, 50, CancellationToken.None);
            Assert.Equal(["First [en]", "Primero [es]"], komgaPage!.Content.Select(b => b.Metadata.Title).ToList());

            var opdsFeed = await Opds(db).ChaptersFeedAsync(new OpdsContext(string.Empty, "tok"), seriesId, 0, CancellationToken.None);
            Assert.Equal(["Dandadan - First [en]", "Dandadan - Primero [es]"], opdsFeed!.Entries.Select(e => e.Title).ToList());
        }

        // OriginalTitle is null so the optional series token drops out -> Recent must still prepend series title.
        await _settings.SetAsync(SettingKeys.LibraryChapterTitleFormat,
            "<{Series OriginalTitle} - >Chapter {Chapter Number}");
        using (var db = _db.NewContext())
        {
            var recent = await Opds(db).RecentFeedAsync(new OpdsContext(string.Empty, "tok"), CancellationToken.None);
            Assert.All(recent.Entries, e => Assert.StartsWith("Dandadan - Chapter 1", e.Title));
        }
    }

    [Fact]
    public async Task Removing_a_source_mapping_does_not_copy_junk_titles_from_remaining_links()
    {
        var snapshot = DateTime.UtcNow;
        var seriesId = _db.SeedSeries(
            mappings:
            [
                new SourceMapping { SourceName = "mangafire", SourceSeriesId = "opm", Url = "https://mf.test/opm", Priority = 1, Enabled = true, ChapterSnapshotAt = snapshot },
                new SourceMapping { SourceName = "mangadex", SourceSeriesId = "opm", Url = "https://md.test/opm", Priority = 2, Enabled = true, ChapterSnapshotAt = snapshot },
                new SourceMapping { SourceName = "weebcentral", SourceSeriesId = "opm", Url = "https://wc.test/opm", Priority = 3, Enabled = true, ChapterSnapshotAt = snapshot },
            ]);

        int mappingToRemoveId;
        using (var db = _db.NewContext())
        {
            var mappings = await db.SourceMappings.Where(m => m.SeriesId == seriesId).OrderBy(m => m.Priority).ToListAsync();
            mappingToRemoveId = mappings[2].Id;
            var chapter = new Chapter { SeriesId = seriesId, Number = 1m, Title = "One Punch", Language = "en" };
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync();

            db.ChapterSourceLinks.AddRange(
                new ChapterSourceLink { ChapterId = chapter.Id, SourceMappingId = mappings[0].Id, SourceChapterId = "mf-1", NumberRaw = "1", Title = "(1r0n)" },
                new ChapterSourceLink { ChapterId = chapter.Id, SourceMappingId = mappings[1].Id, SourceChapterId = "md-1", NumberRaw = "1", Title = "One Punch" },
                new ChapterSourceLink { ChapterId = chapter.Id, SourceMappingId = mappings[2].Id, SourceChapterId = "wc-1", NumberRaw = "1", Title = "One Punch" });
            await db.SaveChangesAsync();
        }

        using (var db = _db.NewContext())
        {
            var remover = new SourceMappingRemovalService(
                db,
                Sources.AllEnabled,
                new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
                batches: null!,
                _archives,
                new ChapterFileDeletion(db, _archives, TimeProvider.System, TestRecycleBin.For(db), NullLogger<ChapterFileDeletion>.Instance),
                NullLogger<SourceMappingRemovalService>.Instance);
            var outcome = await remover.RemoveAsync(mappingToRemoveId, deleteFiles: false);
            Assert.NotNull(outcome);
        }

        using (var verify = _db.NewContext())
        {
            var chapter = await verify.Chapters.SingleAsync(c => c.SeriesId == seriesId);
            Assert.Equal("One Punch", chapter.Title);
        }
    }
}
