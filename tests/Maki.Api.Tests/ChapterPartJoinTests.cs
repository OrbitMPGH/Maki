using System.IO.Compression;
using Maki.Api.Jobs;
using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Chapter 3 listed only as 3.1 and 3.2, by "one" and "two" alike, with chapter 4 after it.</summary>
public sealed class ChapterPartJoinTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("maki-join-").FullName;
    private readonly FakeSource _one = new() { Name = "one" };
    private readonly FakeSource _two = new() { Name = "two" };
    private readonly FakeAppSettings _settings = new();

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static SourceMapping Mapping(string source) => new()
    {
        SourceName = source, SourceSeriesId = "series", Url = $"https://{source}.test/series", Priority = 1, Enabled = true,
    };

    private static List<ulong> Hashes(int from, int count) => [.. Enumerable.Range(from, count).Select(seed =>
    {
        var random = new Random(seed);
        ulong hash;
        do
        {
            hash = (ulong)random.NextInt64();
        }
        while (System.Numerics.BitOperations.PopCount(hash) is < 24 or > 40);

        return hash;
    })];

    private static void SetHashes(ChapterSourceLink link, IReadOnlyList<ulong> pages)
    {
        link.PageCount = pages.Count;
        link.PageHashes = ChapterPageMatch.Format(pages);
        link.StripHashes = ChapterPageMatch.FormatStrip([.. pages]);
    }

    private int Seed(
        NewChapterMonitorMode mode = NewChapterMonitorMode.All, bool wanted = true,
        Action<MakiDbContext, Dictionary<decimal, Chapter>>? more = null)
    {
        var seriesId = _db.SeedSeries(monitor: mode, mappings: [Mapping("one"), Mapping("two")]);
        using var db = _db.NewContext();
        var series = db.Series.Single(s => s.Id == seriesId);
        db.RootFolders.Single(r => r.Id == series.RootFolderId).Path = _root;
        var rows = new Dictionary<decimal, Chapter>();
        foreach (var number in new[] { 3.1m, 3.2m, 4m })
        {
            rows[number] = db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = number, Language = "en", Volume = 1, Wanted = wanted || number == 4,
            }).Entity;
        }

        foreach (var source in new[] { _one, _two })
        {
            var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == source.Name);
            foreach (var (number, row) in rows)
            {
                var link = new ChapterSourceLink
                {
                    Chapter = row, SourceMapping = mapping, SourceChapterId = source.Chapter(number).SourceChapterId,
                    NumberRaw = source.Chapter(number).NumberRaw, PageCount = 40,
                };
                if (number != 4)
                {
                    SetHashes(link, number == 3.1m ? Hashes(0, 13) : Hashes(20, 14));
                }

                db.ChapterSourceLinks.Add(link);
            }
        }

        db.SaveChanges();
        more?.Invoke(db, rows);
        db.SaveChanges();
        return seriesId;
    }

    /// <summary>A part's file: <paramref name="pages"/> pages, each its own bytes so their order shows.</summary>
    private ChapterFile PartFile(MakiDbContext db, Chapter row, int pages, string? broken = null)
    {
        var name = FormattableString.Invariant($"{row.Number}.cbz");
        var path = Path.Combine(_root, "Test Series", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (broken is not null)
        {
            File.WriteAllText(path, broken);
        }
        else
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            for (var i = 0; i < pages; i++)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"p{i + 1}.jpg").Open());
                writer.Write(FormattableString.Invariant($"{row.Number}-{i}"));
            }
        }

        var file = db.ChapterFiles.Add(new ChapterFile
        {
            SeriesId = row.SeriesId, RelativePath = $"Test Series/{name}", SourceName = "one", PageCount = pages,
            DateAdded = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        }).Entity;
        row.ChapterFile = file;
        return file;
    }

    private ChapterFoldPreviewService Previews(MakiDbContext db) => new(db, Sources.AllEnabled);

    private async Task<(int Folded, List<(int SeriesId, int ChapterId)> New)> ApplyAsync(
        int seriesId, IReadOnlyList<FoldFloor>? decided = null, VolumeFirstDeferrals? deferrals = null, TimeProvider? time = null,
        MakiDbContext? context = null)
    {
        await using var db = context ?? _db.NewContext();
        var added = new List<(int, int)>();
        var folds = new ChapterFoldService(
            db, Previews(db), TestDeletion.For(db),
            new ChapterPartJoiner(db, new NamingService(_settings), TestQuality.Create(), new SourceRegistry([_one, _two]),
                new AppPaths(Path.Combine(_root, "config")), NullLogger<ChapterPartJoiner>.Instance),
            new SourceRegistry([_one, _two]), _settings, time ?? TimeProvider.System, NullLogger<ChapterFoldService>.Instance, deferrals,
            new AppPaths(Path.Combine(_root, "config")));
        return (await folds.ApplyAsync(seriesId, CancellationToken.None, decided, added), added);
    }

    private Task<List<int>> SyncAsync(int seriesId, params SourceChapter[] one)
    {
        var first = new FakeSource { Name = "one", OnListChapters = _ => one };
        var second = new FakeSource { Name = "two", OnListChapters = _ => [_two.Chapter(3.1m), _two.Chapter(3.2m), _two.Chapter(4)] };
        return new ChapterSyncService(
            _db.NewContext(), new SourceRegistry([first, second]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled, new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            _settings, NullLogger<ChapterSyncService>.Instance).SyncSeriesAsync(seriesId, CancellationToken.None);
    }

    private List<Chapter> Chapters(int seriesId)
    {
        using var db = _db.NewContext();
        return [.. db.Chapters.Include(c => c.SourceLinks).Include(c => c.ChapterFile)
            .Where(c => c.SeriesId == seriesId).AsEnumerable().OrderBy(c => c.Number)];
    }

    private static List<string> PageText(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return [.. CbzReader.PageNames(archive).Select(n =>
        {
            using var reader = new StreamReader(archive.GetEntry(n)!.Open());
            return reader.ReadToEnd();
        })];
    }

    private static void Had(MakiDbContext db, Dictionary<decimal, Chapter> rows) => rows[4].FileRemovedAt = DateTime.UtcNow;

    [Fact]
    public async Task With_specials_off_the_whole_chapter_is_made_and_wanted()
    {
        var seriesId = Seed(NewChapterMonitorMode.MainOnly, wanted: false, more: Had);

        var (folded, added) = await ApplyAsync(seriesId);

        Assert.Equal(2, folded);
        var chapters = Chapters(seriesId);
        Assert.Equal([3m, 4m], chapters.Select(c => c.Number!.Value));
        Assert.True(Chapter.IsMissing(chapters[0]));
        Assert.Equal((seriesId, chapters[0].Id), Assert.Single(added));
        Assert.All(chapters[0].SourceLinks, l => Assert.Equal([3.1m, 3.2m], ChapterFoldPart.Parse(l.Parts).Select(p => p.Number)));
        Assert.Equal(2, chapters[0].SourceLinks.Count);

        Assert.Empty(await SyncAsync(seriesId, _one.Chapter(3.1m), _one.Chapter(3.2m), _one.Chapter(4)));
        Assert.Equal([3m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_whole_chapter_specials_off_had_skipped_is_queued(bool afterMatching)
    {
        var seriesId = Seed(NewChapterMonitorMode.MainOnly, wanted: false, more: Had);
        var registry = new SourceRegistry([_one, _two]);
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddScoped(_ => _db.NewContext());
        collection.AddSingleton(registry);
        collection.AddSingleton(TimeProvider.System);
        collection.AddSingleton<IAppSettings>(_settings);
        collection.AddSingleton(Sources.AllEnabled);
        collection.AddSingleton(new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, Sources.Resolver(registry), NullLogger<DownloadQueueService>.Instance));
        collection.AddSingleton<NotificationService>(new RecordingNotifications());
        collection.AddSingleton<InboxService>(new RecordingInbox());
        collection.AddSingleton(new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(),
            new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance));
        collection.AddSingleton<Maki.Api.Localization.IMessageCatalog>(new TestLocalizer());
        collection.AddSingleton<Maki.Api.Localization.IUserLocaleResolver>(new TestUserLocaleResolver());
        collection.AddSingleton(new PageCountFailures());
        collection.AddSingleton<IChapterPageHasher>(new NoHasher());
        collection.AddScoped<ChapterFoldPreviewService>();
        collection.AddScoped<ChapterPageCountService>();
        collection.AddScoped<ChapterPageHashService>();
        collection.AddScoped(sp => TestDeletion.For(sp.GetRequiredService<MakiDbContext>()));
        collection.AddScoped<NamingService>();
        collection.AddScoped<ChapterFileQualityService>();
        collection.AddSingleton(new AppPaths(Path.Combine(_root, "config")));
        collection.AddScoped<ChapterPartJoiner>();
        collection.AddScoped<ChapterFoldService>();
        await using var provider = collection.BuildServiceProvider();
        using var scope = provider.CreateScope();

        if (afterMatching)
        {
            await new ChapterFoldChecks(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ChapterFoldChecks>.Instance)
                .CheckAsync(seriesId, CancellationToken.None);
        }
        else
        {
            await ActivatorUtilities.CreateInstance<ChapterPageCountJob>(scope.ServiceProvider).Execute(new TestJobContext());
        }

        var three = Chapters(seriesId)[0];
        using var db = _db.NewContext();
        Assert.Equal((3m, three.Id), (three.Number!.Value, Assert.Single(db.DownloadQueue).ChapterId));
    }

    private sealed class NoHasher : IChapterPageHasher
    {
        public Task<PageEvidence?> HashAsync(ISource source, SourceChapter chapter, CancellationToken ct) =>
            Task.FromResult<PageEvidence?>(null);
    }

    [Fact]
    public async Task Parts_turned_off_by_hand_leave_the_whole_off()
    {
        var seriesId = Seed(wanted: false);

        var (folded, added) = await ApplyAsync(seriesId);

        Assert.Equal(2, folded);
        Assert.False(Chapters(seriesId)[0].Wanted);
        Assert.Empty(added);
    }

    [Fact]
    public async Task With_specials_off_the_chapters_beside_it_decide()
    {
        // Nothing of the series was downloaded: chapter 3 is missing like chapter 4, and nothing queues it.
        var backlog = Seed(NewChapterMonitorMode.MainOnly, wanted: false);
        Assert.Empty((await ApplyAsync(backlog)).New);
        Assert.True(Chapter.IsMissing(Chapters(backlog)[0]));

        // Chapter 4 was turned off by hand, so chapter 3 is not turned on behind the reader's back.
        var off = Seed(NewChapterMonitorMode.MainOnly, wanted: false, more: (_, rows) => rows[4].Wanted = false);
        Assert.Empty((await ApplyAsync(off)).New);
        Assert.False(Chapters(off)[0].Wanted);
    }

    [Fact]
    public async Task A_whole_takes_its_parts_place_in_a_volume_hold()
    {
        var deferrals = new VolumeFirstDeferrals();
        var seriesId = Seed(more: (_, rows) => deferrals.Add(rows[3.1m].SeriesId, [rows[3.1m].Id, rows[3.2m].Id]));

        await ApplyAsync(seriesId, deferrals: deferrals);

        Assert.Contains(Chapters(seriesId)[0].Id, deferrals.For(seriesId));
    }

    [Fact]
    public async Task Pages_that_changed_since_the_decision_are_compared_again()
    {
        var seriesId = Seed();
        IReadOnlyList<FoldFloor> decided;
        using (var db = _db.NewContext())
        {
            decided = (await Previews(db).DecideAsync(seriesId, CancellationToken.None)).Floors;
            Assert.Contains(decided, f => f.Decision.Fold);
            var second = db.ChapterSourceLinks.Include(l => l.Chapter).Where(l => l.Chapter!.SeriesId == seriesId).AsEnumerable()
                .First(l => l.Chapter!.Number == 3.2m);
            SetHashes(second, Hashes(0, 14));
            db.SaveChanges();
        }

        Assert.Equal(0, (await ApplyAsync(seriesId, decided)).Folded);
        Assert.Equal([3.1m, 3.2m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task Parts_whose_files_were_deleted_on_purpose_are_not_downloaded_again()
    {
        var removed = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var seriesId = Seed(more: (_, rows) =>
        {
            rows[3.1m].FileRemovedAt = removed;
            rows[3.2m].FileRemovedAt = removed;
        });

        await ApplyAsync(seriesId);

        var three = Chapters(seriesId)[0];
        Assert.Equal((3m, true, false), (three.Number!.Value, Chapter.IsRemoved(three), Chapter.IsMissing(three)));
    }

    [Fact]
    public async Task One_chapter_from_two_groups_stays_two_rows()
    {
        var seriesId = Seed(more: (db, rows) =>
        {
            foreach (var link in db.ChapterSourceLinks.Local.Where(l => l.Chapter == rows[3.2m]))
            {
                SetHashes(link, Hashes(0, 14));
            }
        });

        Assert.Equal(0, (await ApplyAsync(seriesId)).Folded);
        Assert.Equal([3.1m, 3.2m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task Part_files_are_joined_and_go_to_the_recycle_bin()
    {
        var reader = _db.SeedUser();
        var seriesId = Seed(more: (db, rows) =>
        {
            PartFile(db, rows[3.1m], 12);
            PartFile(db, rows[3.2m], 3);
            db.Add(new ChapterProgress
            {
                UserId = reader, SeriesId = rows[3.2m].SeriesId, ChapterId = rows[3.2m].Id, PageIndex = 1, PageCount = 3,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        });

        var (folded, added) = await ApplyAsync(seriesId);

        Assert.Equal(2, folded);
        Assert.Empty(added);
        var three = Chapters(seriesId)[0];
        Assert.Equal((3m, 15, "one"), (three.Number!.Value, three.ChapterFile!.PageCount, three.ChapterFile.SourceName));
        Assert.Equal(new DateTime(2026, 5, 1), three.ChapterFile.DateAdded);
        var path = Path.Combine(_root, three.ChapterFile.RelativePath);
        Assert.Equal(
            [.. Enumerable.Range(0, 12).Select(i => $"3.1-{i}"), .. Enumerable.Range(0, 3).Select(i => $"3.2-{i}")], PageText(path));
        Assert.Equal([Path.GetFileName(path)], Directory.GetFiles(Path.Combine(_root, "Test Series")).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, ".maki", "tmp")));
        using var db = _db.NewContext();
        Assert.Equal(2, db.RecycleBin.Count(e => e.SeriesId == seriesId));
        Assert.Equal(three.ChapterFile.Id, db.ChapterFiles.Single(f => f.SeriesId == seriesId).Id);
        var progress = db.ChapterProgress.IgnoreQueryFilters().Single(p => p.SeriesId == seriesId);
        Assert.Equal((three.Id, 13, 15), (progress.ChapterId, progress.PageIndex, progress.PageCount));
    }

    [Fact]
    public async Task Parts_wait_while_one_has_no_file_or_a_file_cannot_be_read()
    {
        var half = Seed(more: (db, rows) => PartFile(db, rows[3.1m], 13));
        Assert.Equal(0, (await ApplyAsync(half)).Folded);
        File.Delete(Path.Combine(_root, "Test Series", "3.1.cbz"));

        var unreadable = Seed(more: (db, rows) =>
        {
            PartFile(db, rows[3.1m], 13);
            PartFile(db, rows[3.2m], 14, broken: "not a zip");
        });
        Assert.Equal(0, (await ApplyAsync(unreadable)).Folded);

        Assert.Equal([3.1m, 3.2m, 4m], Chapters(unreadable).Select(c => c.Number!.Value));
        Assert.Equal(["3.1.cbz", "3.2.cbz"], Directory.GetFiles(Path.Combine(_root, "Test Series")).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, ".maki", "tmp")));
    }

    [Fact]
    public async Task The_newest_floor_and_a_source_with_only_one_part_wait()
    {
        var newest = Seed(more: (db, rows) => db.Chapters.Remove(rows[4]));
        Assert.Equal(0, (await ApplyAsync(newest)).Folded);

        var behind = Seed(more: (db, rows) =>
            db.ChapterSourceLinks.Remove(db.ChapterSourceLinks.Local.Single(l => l.Chapter == rows[3.2m] && l.SourceMapping!.SourceName == "two")));
        Assert.Equal(0, (await ApplyAsync(behind)).Folded);
        Assert.Equal([3.1m, 3.2m, 4m], Chapters(behind).Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task A_switched_off_source_listing_the_same_parts_folds_along()
    {
        var seriesId = Seed(more: (db, _) => db.SourceMappings.Local.Single(m => m.SourceName == "two").Enabled = false);

        Assert.Equal(2, (await ApplyAsync(seriesId)).Folded);
        Assert.Equal([3m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task A_switched_off_source_with_the_chapter_twice_gets_no_fold()
    {
        var seriesId = Seed(more: (db, rows) =>
        {
            db.SourceMappings.Local.Single(m => m.SourceName == "two").Enabled = false;
            SetHashes(db.ChapterSourceLinks.Local.Single(l => l.Chapter == rows[3.2m] && l.SourceMapping!.SourceName == "two"), Hashes(0, 14));
        });

        Assert.Equal(1, (await ApplyAsync(seriesId)).Folded);
        Assert.Equal(["one"], SourcesOf(Chapters(seriesId)[0]));
    }

    [Fact]
    public async Task The_joined_file_names_the_source_its_pages_came_from()
    {
        var seriesId = Seed(more: (db, rows) =>
        {
            PartFile(db, rows[3.1m], 13).SourceName = "two";
            PartFile(db, rows[3.2m], 14).SourceName = "two";
        });

        await ApplyAsync(seriesId);

        using var archive = ZipFile.OpenRead(Path.Combine(_root, Chapters(seriesId)[0].ChapterFile!.RelativePath));
        using var info = new StreamReader(archive.GetEntry("ComicInfo.xml")!.Open());
        Assert.Contains("URL: https://two.test/series", await info.ReadToEndAsync());
    }

    private List<string> SourcesOf(Chapter chapter)
    {
        using var db = _db.NewContext();
        return [.. db.ChapterSourceLinks.Where(l => l.ChapterId == chapter.Id).Select(l => l.SourceMapping!.SourceName)];
    }

    [Theory]
    [InlineData("webp", null)]
    [InlineData("webp", "webp")]
    public async Task A_joined_file_counts_as_converted_only_when_every_part_was(string first, string? second)
    {
        var seriesId = Seed(more: (db, rows) =>
        {
            foreach (var (number, format) in new[] { (3.1m, first), (3.2m, second) })
            {
                var file = PartFile(db, rows[number], 13);
                file.OriginalImageFormat = format;
                file.ConversionSavedBytes = format is null ? 0 : 100;
            }
        });

        await ApplyAsync(seriesId);

        var joined = Chapters(seriesId)[0].ChapterFile!;
        Assert.Equal(second is null ? (null, 0L) : ("webp", 200L), (joined.OriginalImageFormat, joined.ConversionSavedBytes));
    }

    /// <summary>A CBZ of drawn pages, <paramref name="stacked"/> to one tall image, and what hashing them gives.</summary>
    private async Task<PageEvidence> DrawnAsync(string path, IEnumerable<int> seeds, int stacked = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var work = Directory.CreateDirectory(Path.Combine(_root, "work", Guid.NewGuid().ToString("N"))).FullName;
        var pages = new List<string>();
        foreach (var page in seeds.Chunk(stacked))
        {
            var blocks = page.SelectMany(seed =>
            {
                var random = new Random(seed);
                return Enumerable.Range(0, 400).Select(_ => (byte)random.Next(256)).ToArray();
            }).ToArray();
            var raster = new Raster(200, 280 * page.Length, 3);
            for (var y = 0; y < 280 * page.Length; y++)
            for (var x = 0; x < 200; x++)
            {
                var v = blocks[y / 14 * 20 + x / 10];
                raster[x, y] = new Rgba(v, v, v);
            }

            pages.Add(Path.Combine(work, $"{pages.Count:D3}.png"));
            await File.WriteAllBytesAsync(pages[^1], raster.EncodePng(3));
        }

        File.Delete(path);
        await ZipFile.CreateFromDirectoryAsync(work, path);
        return (await PageHashStore.OfAsync(pages, NullLogger.Instance))!;
    }

    [Fact]
    public async Task A_file_already_under_the_whole_number_replaces_the_parts_only_when_it_holds_them()
    {
        var folder = Path.Combine(_root, "Test Series");
        var first = await DrawnAsync(Path.Combine(folder, "3.1.cbz"), Enumerable.Range(0, 5));
        var second = await DrawnAsync(Path.Combine(folder, "3.2.cbz"), Enumerable.Range(10, 5));
        await DrawnAsync(Path.Combine(folder, "3.cbz"), Enumerable.Range(50, 10));
        var seriesId = Seed(more: (db, rows) =>
        {
            foreach (var link in db.ChapterSourceLinks.Local.Where(l => l.Chapter != rows[4]))
            {
                var pages = link.Chapter == rows[3.1m] ? first : second;
                link.PageHashes = ChapterPageMatch.Format(pages.Pages);
                link.StripHashes = ChapterPageMatch.FormatStrip([.. pages.Strip!]);
            }

            ChapterFile Listed(string name, int pages) => db.ChapterFiles.Add(new ChapterFile
            {
                SeriesId = rows[4].SeriesId, RelativePath = $"Test Series/{name}.cbz", PageCount = pages, SourceName = "one",
            }).Entity;
            rows[3.1m].ChapterFile = Listed("3.1", 5);
            rows[3.2m].ChapterFile = Listed("3.2", 5);
            db.Chapters.Add(new Chapter { SeriesId = rows[4].SeriesId, Number = 3, Language = "en", ChapterFile = Listed("3", 10) });
        });

        // As many pages as the parts, but other ones.
        Assert.Equal(0, (await ApplyAsync(seriesId)).Folded);
        Assert.Equal(3, Directory.GetFiles(folder).Length);

        await DrawnAsync(Path.Combine(folder, "3.cbz"), [.. Enumerable.Range(0, 5), .. Enumerable.Range(10, 5)]);
        Assert.Equal(2, (await ApplyAsync(seriesId)).Folded);
        Assert.Equal(["3.cbz"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_whole_file_cut_into_shorter_pages_still_holds_its_parts()
    {
        var folder = Path.Combine(_root, "Test Series");
        var first = await DrawnAsync(Path.Combine(_root, "a.cbz"), Enumerable.Range(0, 18), stacked: 3);
        var second = await DrawnAsync(Path.Combine(_root, "b.cbz"), Enumerable.Range(30, 18), stacked: 3);
        await DrawnAsync(Path.Combine(folder, "3.cbz"), [.. Enumerable.Range(0, 18), .. Enumerable.Range(30, 18)]);
        var seriesId = Seed(more: (db, rows) =>
        {
            foreach (var link in db.ChapterSourceLinks.Local.Where(l => l.Chapter != rows[4]))
            {
                var pages = link.Chapter == rows[3.1m] ? first : second;
                link.PageHashes = ChapterPageMatch.Format(pages.Pages);
                link.StripHashes = ChapterPageMatch.FormatStrip([.. pages.Strip!]);
            }

            db.Chapters.Add(new Chapter
            {
                SeriesId = rows[4].SeriesId, Number = 3, Language = "en",
                ChapterFile = new ChapterFile
                {
                    SeriesId = rows[4].SeriesId, RelativePath = "Test Series/3.cbz", PageCount = 12, SplitPageCount = 36, SourceName = "one",
                },
            });
        });

        Assert.Equal(2, (await ApplyAsync(seriesId)).Folded);
        Assert.Equal([3m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task A_download_queued_while_the_files_are_joined_calls_the_join_off()
    {
        var seriesId = Seed(more: (db, rows) =>
        {
            PartFile(db, rows[3.1m], 13);
            PartFile(db, rows[3.2m], 14);
        });
        var queued = false;

        // The clock is read once the joined file is ready and before the transaction opens.
        var (folded, _) = await ApplyAsync(seriesId, time: new Ticking(() =>
        {
            if (queued)
            {
                return;
            }

            queued = true;
            using var db = _db.NewContext();
            var part = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 3.2m);
            db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, ChapterId = part.Id, Status = QueueStatus.Queued });
            db.SaveChanges();
        }));

        Assert.True(queued);
        Assert.Equal(0, folded);
        Assert.Equal([3.1m, 3.2m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
        Assert.Equal(["3.1.cbz", "3.2.cbz"], Directory.GetFiles(_root, "*.cbz", SearchOption.AllDirectories).Select(Path.GetFileName).Order());
        using var after = _db.NewContext();
        Assert.Empty(after.ChapterFolds);
    }

    private sealed class Ticking(Action tick) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            tick();
            return base.GetUtcNow();
        }
    }

    [Fact]
    public async Task An_upload_replaced_later_unfolds_and_joins_again_onto_the_same_chapter()
    {
        var first = await DrawnAsync(Path.Combine(_root, "a.cbz"), Enumerable.Range(0, 5));
        var second = await DrawnAsync(Path.Combine(_root, "b.cbz"), Enumerable.Range(10, 5));
        var seriesId = Seed(more: (db, rows) =>
        {
            foreach (var (number, pages) in new[] { (3.1m, first), (3.2m, second) })
            {
                PartFile(db, rows[number], 1).PageCount = 5;
                var link = db.ChapterSourceLinks.Local.Single(l => l.Chapter == rows[number] && l.SourceMapping!.SourceName == "one");
                link.PageHashes = ChapterPageMatch.Format(pages.Pages);
                link.StripHashes = ChapterPageMatch.FormatStrip([.. pages.Strip!]);
            }

            // One source only, so nothing else keeps the whole listed when its fold breaks.
            foreach (var link in db.ChapterSourceLinks.Local.Where(l => l.SourceMapping!.SourceName == "two").ToList())
            {
                db.ChapterSourceLinks.Remove(link);
            }

            db.SourceMappings.Remove(db.SourceMappings.Local.Single(m => m.SourceName == "two"));
        });
        File.Copy(Path.Combine(_root, "a.cbz"), Path.Combine(_root, "Test Series", "3.1.cbz"), overwrite: true);
        File.Copy(Path.Combine(_root, "b.cbz"), Path.Combine(_root, "Test Series", "3.2.cbz"), overwrite: true);
        await ApplyAsync(seriesId);
        var three = Chapters(seriesId)[0];

        await SyncAsync(seriesId, _one.Chapter(3.1m), _one.Chapter(3.2m) with { SourceChapterId = "replaced" }, _one.Chapter(4));

        Assert.Equal([3m, 3.1m, 3.2m, 4m], Chapters(seriesId).Select(c => c.Number!.Value));
        using (var db = _db.NewContext())
        {
            Assert.Empty(db.ChapterFolds.Where(f => f.SeriesId == seriesId));
            foreach (var link in db.ChapterSourceLinks.Include(l => l.Chapter).Where(l => l.Chapter!.SeriesId == seriesId).AsEnumerable()
                         .Where(l => l.Chapter!.Number != 4))
            {
                var pages = link.Chapter!.Number == 3.1m ? first : second;
                link.PageHashes = ChapterPageMatch.Format(pages.Pages);
                link.StripHashes = ChapterPageMatch.FormatStrip([.. pages.Strip!]);
            }

            db.SaveChanges();
        }

        Assert.Equal(1, (await ApplyAsync(seriesId)).Folded);
        var again = Chapters(seriesId);
        Assert.Equal([3m, 4m], again.Select(c => c.Number!.Value));
        Assert.Equal((three.Id, three.ChapterFileId, null), (again[0].Id, again[0].ChapterFileId, again[0].DelistedAt));
        Assert.Equal("replaced", ChapterFoldPart.Parse(again[0].SourceLinks.Single().Parts)[1].SourceChapterId);
    }

    [Fact]
    public async Task A_commit_that_fails_leaves_no_joined_file_beside_the_parts()
    {
        var seriesId = Seed(more: (db, rows) =>
        {
            PartFile(db, rows[3.1m], 12);
            PartFile(db, rows[3.2m], 3);
        });
        var before = Directory.GetFiles(Path.Combine(_root, "Test Series"));

        Assert.Equal(0, (await ApplyAsync(seriesId, context: new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(new FailCommit()).Options))).Folded);

        Assert.Equal(before, Directory.GetFiles(Path.Combine(_root, "Test Series")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, ".maki", "tmp")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "config", "moves")));
        Assert.Equal(3, Chapters(seriesId).Count);
        Assert.Equal(2, (await ApplyAsync(seriesId)).Folded);
    }

    private sealed class FailCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new IOException("the disk is full");
    }
}
