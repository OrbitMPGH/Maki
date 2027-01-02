using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Drives <see cref="ChapterSyncService.SyncSeriesAsync"/> against an in-memory DB and
/// canned sources — covering insert, enrich-not-duplicate, duplicate healing, one-shot
/// matching, monitor modes, rate-limit backoff, clash detection and uuid backfill.
/// </summary>
public class ChapterSyncServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ChapterSyncService BuildService(DownloadQueueService? queue, params ISource[] sources) =>
        BuildService(Sources.AllEnabled, queue, sources);

    private ChapterSyncService BuildService(
        SourceAvailability availability, DownloadQueueService? queue, params ISource[] sources) =>
        BuildService(availability, queue, new FakeAppSettings(), sources);

    private ChapterSyncService BuildService(
        SourceAvailability availability, DownloadQueueService? queue, IAppSettings settings, params ISource[] sources) =>
        BuildService(availability, queue, settings, new SourceRegistry(sources));

    private ChapterSyncService BuildService(
        SourceAvailability availability, DownloadQueueService? queue, IAppSettings settings, SourceRegistry registry) =>
        new(
            _db.NewContext(),
            registry,
            queue ?? new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            availability,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            settings,
            NullLogger<ChapterSyncService>.Instance);

    private static SourceMapping Mapping(string source, bool enabled = true) => new()
    {
        SourceName = source,
        SourceSeriesId = "series",
        Url = $"https://{source}.test/series",
        Enabled = enabled
    };

    private List<Chapter> ChaptersOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Id).ToList();
    }

    private List<ChapterSourceLink> LinksOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.ChapterSourceLinks
            .Where(l => l.Chapter!.SeriesId == seriesId)
            .OrderBy(l => l.ChapterId)
            .ToList();
    }

    private sealed class StubProvider : ISourceProvider
    {
        public IReadOnlyList<ISource> Next { get; set; } = [];
        public IReadOnlyList<ISource> Current { get; private set; } = [];

        public Task ReloadAsync(CancellationToken ct = default)
        {
            Current = Next;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_second_season_that_starts_over_leaves_the_first_ones_chapters_alone()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        static SourceChapter Listed(string label, string id)
        {
            var parsed = Maki.Core.Parsing.ChapterNumberParser.Parse(label);
            return new("fake", "x", id, label, parsed.Number, parsed.Volume, null, "en", null, "");
        }

        List<SourceChapter> listed = [Listed("Chapter 2", "s1-2"), Listed("Chapter 1", "s1-1")];
        var source = new FakeSource { Name = "fake", OnListChapters = _ => SourceChapterList.Normalize(listed) };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var first = ChaptersOf(seriesId).Single(c => c.Number == 1).Id;

        listed.Insert(0, Listed("S2 - Chapter 1", "s2-1"));
        var added = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Single(added);
        Assert.Equal(3, ChaptersOf(seriesId).Count);
        Assert.Equal("s1-1", LinksOf(seriesId).Single(l => l.ChapterId == first).SourceChapterId);
        Assert.Empty(await BuildService(null, source).SyncSeriesAsync(seriesId));
    }

    /// <summary>
    /// The library of a release that kept only the newest upload of a number: chapter 1 without a volume, linked to
    /// season 3, with a file. Returns the volume of each row with its file and link after the seasons are told apart.
    /// </summary>
    private async Task<(int SeriesId, List<(int Id, int? Volume, bool HasFile, string Link)> Rows)> SyncSeasonsOverAsync(
        string? fileFrom, DateTime downloaded, string fileSource = "fake", bool datesReliable = true,
        Action<ChapterFile, RootFolder>? configure = null, params ISource[] before)
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SourceChapter Listed(string label, string id, int month)
        {
            var parsed = Maki.Core.Parsing.ChapterNumberParser.Parse(label);
            return new("fake", "x", id, label, parsed.Number, parsed.Volume, null, "en", day.AddMonths(month), "");
        }

        var seriesId = _db.SeedSeries(mappings: [.. before.Select(s => Mapping(s.Name)), Mapping("fake")]);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = 1, NumberRaw = "S3 - Chapter 1", Language = "en", Wanted = true,
                ChapterFile = new ChapterFile
                {
                    SeriesId = seriesId, RelativePath = "x/1.cbz", Size = 1, SourceName = fileSource, SourceChapterId = fileFrom,
                    DateAdded = downloaded,
                },
                SourceLinks = [new ChapterSourceLink
                {
                    SourceMapping = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "fake"),
                    SourceChapterId = "s3-1", NumberRaw = "S3 - Chapter 1",
                }],
            });
            db.SaveChanges();
            configure?.Invoke(db.ChapterFiles.Single(f => f.SeriesId == seriesId), db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId).RootFolder!);
            db.SaveChanges();
        }

        var source = new FakeSource
        {
            Name = "fake",
            ReleaseDatesAreReliable = datesReliable,
            OnListChapters = _ => SourceChapterList.Normalize([
                Listed("S3 - Chapter 1", "s3-1", 8), Listed("S2 - Chapter 1", "s2-1", 4), Listed("Chapter 1", "s1-1", 0)]),
        };
        await BuildService(null, [.. before, source]).SyncSeriesAsync(seriesId);
        await BuildService(null, [.. before, source]).SyncSeriesAsync(seriesId);

        using var after = _db.NewContext();
        return (seriesId, [.. after.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Volume)
            .Select(c => new { c.Id, c.Volume, HasFile = c.ChapterFileId != null, Link = c.SourceLinks.First(l => l.SourceMapping!.SourceName == "fake").SourceChapterId })
            .AsEnumerable().Select(c => (c.Id, c.Volume, c.HasFile, c.Link))]);
    }

    [Theory]
    [InlineData("s3-1", 3)]
    [InlineData("s2-1", 2)]
    [InlineData("s1-1", 1)]
    // Its upload is not listed any more, so nothing says which season it is.
    [InlineData("gone", 1)]
    public async Task A_file_from_before_the_seasons_were_told_apart_stays_with_its_season(string upload, int season)
    {
        var (_, rows) = await SyncSeasonsOverAsync(upload, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal([(1, "s1-1"), (2, "s2-1"), (3, "s3-1")], rows.Select(r => (r.Volume!.Value, r.Link)));
        Assert.Equal(season, Assert.Single(rows, r => r.HasFile).Volume);
        Assert.Equal(1, rows.Single(r => r.HasFile).Id);
    }

    [Theory]
    [InlineData(12, 3)]
    [InlineData(6, 2)]
    [InlineData(2, 1)]
    public async Task A_file_that_names_no_upload_is_the_newest_season_out_when_it_was_downloaded(int month, int season)
    {
        var (_, rows) = await SyncSeasonsOverAsync(null, new DateTime(2026, month, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(season, Assert.Single(rows, r => r.HasFile).Volume);
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public async Task A_source_listed_earlier_does_not_take_a_later_season_s_file_for_its_first_volume()
    {
        static SourceChapter Listed(int volume) => new("other", "x", $"v{volume}", "1", 1m, volume, null, "en", null, "");
        var other = new FakeSource { Name = "other", OnListChapters = _ => [Listed(1), Listed(2)] };

        var (_, rows) = await SyncSeasonsOverAsync("s3-1", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), before: other);

        Assert.Equal(3, Assert.Single(rows, r => r.HasFile).Volume);
        Assert.Equal([1, 2, 3], rows.Select(r => r.Volume));
    }

    [Theory]
    // Season 3 came out at some hour of the day the file was downloaded.
    [InlineData(9, true, false)]
    [InlineData(12, false, false)]
    [InlineData(12, true, true)]
    public async Task A_date_that_does_not_say_which_season_a_file_is_from_is_not_asked(int month, bool reliable, bool replaced)
    {
        var (_, rows) = await SyncSeasonsOverAsync(null, new DateTime(2026, month, 1, 9, 0, 0, DateTimeKind.Utc),
            datesReliable: reliable, configure: (file, _) => file.ReplacedAtUtc = replaced ? file.DateAdded : null);

        Assert.Equal(1, Assert.Single(rows, r => r.HasFile).Volume);
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 1)]
    public async Task A_file_another_one_took_the_place_of_is_not_the_upload_it_was(int bytes, int season)
    {
        var root = Directory.CreateTempSubdirectory("maki-season");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "x"));
            File.WriteAllBytes(Path.Combine(root.FullName, "x", "1.cbz"), new byte[bytes]);

            var (_, rows) = await SyncSeasonsOverAsync("s3-1", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                configure: (_, folder) => folder.Path = root.FullName);

            Assert.Equal(season, Assert.Single(rows, r => r.HasFile).Volume);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(1, 1, false, false)]
    [InlineData(1, 1, true, false)]
    [InlineData(1, 1, true, true)]
    // Maki was off.
    [InlineData(40, 40, false, false)]
    // Not listed for so long that nobody knows if it ever will be again.
    [InlineData(32, 1, false, false)]
    public async Task A_file_waits_for_its_own_source_to_say_which_season_it_is(
        int daysAgo, int otherDaysAgo, bool onlyTheOther, bool oneVolume)
    {
        static SourceChapter Listed(string source, int volume, decimal number = 1) =>
            new(source, "series", $"{source}-v{volume}c{number:0}", $"{number:0}", number, volume, null, "en", null, "");
        var seriesId = _db.SeedSeries(mappings: [Mapping("other"), Mapping("fake")]);
        int otherId;
        using (var db = _db.NewContext())
        {
            var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "fake");
            mapping.LastRefresh = mapping.ChapterSnapshotAt = DateTime.UtcNow.AddDays(-daysAgo);
            var second = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "other");
            second.LastRefresh = DateTime.UtcNow.AddDays(-otherDaysAgo);
            otherId = second.Id;
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = 1, NumberRaw = "1", Language = "en", Wanted = true,
                ChapterFile = new ChapterFile
                {
                    SeriesId = seriesId, RelativePath = "x/1.cbz", Size = 1, SourceName = "fake",
                    SourceChapterId = "fake-v3c1", DateAdded = DateTime.UtcNow,
                },
                SourceLinks = [new ChapterSourceLink { SourceMapping = mapping, SourceChapterId = "fake-v3c1", NumberRaw = "S3 - Chapter 1" }],
            });
            db.SaveChanges();
        }

        var down = true;
        var other = new FakeSource { Name = "other", OnListChapters = _ => oneVolume ? [Listed("other", 1), Listed("other", 2, 2)] : [Listed("other", 1), Listed("other", 2), Listed("other", 2, 2)] };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => down ? throw new HttpRequestException("down") : [Listed("fake", 1), Listed("fake", 2), Listed("fake", 3)],
        };
        (decimal?, int?, bool, bool)[] Rows() =>
            [.. ChaptersOf(seriesId).OrderBy(c => c.Number).ThenBy(c => c.Volume)
                .Select(c => (c.Number, c.Volume, c.ChapterFileId != null, c.DelistedAt != null))];

        if (onlyTheOther)
        {
            await BuildService(null, other, source).SyncMappingsAsync(seriesId, [otherId]);
        }
        else
        {
            await BuildService(null, other, source).SyncSeriesAsync(seriesId);
        }

        if (daysAgo - otherDaysAgo > 30)
        {
            Assert.Equal([(1, 1, true, false), (1, 2, false, false), (2, 2, false, false)], Rows());
            return;
        }

        Assert.Equal([(1, null, true, false), (2, 2, false, false)], Rows());

        down = false;
        await BuildService(null, other, source).SyncSeriesAsync(seriesId);

        Assert.Equal([(1, 1, false, false), (1, 2, false, false), (1, 3, true, false), (2, 2, false, false)], Rows());
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task A_source_listed_before_the_one_a_file_came_from_gets_its_seasons_in_the_same_refresh(bool fails, int daysAgo)
    {
        static SourceChapter Listed(string source, int? volume) =>
            new(source, "series", $"{source}-v{volume}", "1", 1, volume, null, "en", null, "");
        // Read in the order of their names.
        var seriesId = _db.SeedSeries(mappings: [Mapping("a-first"), Mapping("browser")]);
        using (var db = _db.NewContext())
        {
            var browser = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "browser");
            var first = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "a-first");
            browser.LastRefresh = DateTime.UtcNow.AddDays(-daysAgo);
            first.LastRefresh = DateTime.UtcNow;
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = 1, NumberRaw = "1", Language = "en",
                ChapterFile = new ChapterFile
                {
                    SeriesId = seriesId, RelativePath = "x/1.cbz", Size = 1, SourceName = "browser", SourceChapterId = "browser-v", DateAdded = DateTime.UtcNow,
                },
                SourceLinks = [
                    new ChapterSourceLink { SourceMapping = browser, SourceChapterId = "browser-v", NumberRaw = "1" },
                    new ChapterSourceLink { SourceMapping = first, SourceChapterId = "a-first-v2", NumberRaw = "1" }],
            });
            db.SaveChanges();
        }

        var asked = 0;
        ISource[] sources =
        [
            new FakeSource { Name = "a-first", OnListChapters = _ => { asked++; return [Listed("a-first", 1), Listed("a-first", 2)]; } },
            // Never asked ahead, and it knows no volumes, so the file goes by its number.
            new FakeSource
            {
                Name = "browser", Capabilities = SourceCapabilities.NeedsBrowser,
                OnListChapters = _ => fails ? throw new HttpRequestException("down") : [Listed("browser", null)],
            },
        ];

        await BuildService(null, sources).SyncSeriesAsync(seriesId);

        Assert.Equal(1, asked);
        var rows = ChaptersOf(seriesId).Select(c => (c.Volume, c.ChapterFileId != null, c.DelistedAt != null));
        var ofFirst = LinksOf(seriesId).Select(l => l.SourceChapterId).Where(id => id.StartsWith("a-first")).Order();
        if (fails)
        {
            Assert.Equal([(null, true, false)], rows);
            Assert.Equal(["a-first-v2"], ofFirst);
            return;
        }

        Assert.Equal([(1, true, false), (2, false, false)], rows);
        Assert.Equal(["a-first-v1", "a-first-v2"], ofFirst);
    }

    [Fact]
    public async Task A_source_that_failed_for_long_still_says_which_season_its_file_is_when_it_answers()
    {
        static SourceChapter Listed(string source, int volume) =>
            new(source, "series", $"{source}-v{volume}", "1", 1, volume, null, "en", null, "");
        // Read in the order of their names.
        var seriesId = _db.SeedSeries(mappings: [Mapping("a-first"), Mapping("browser")]);
        using (var db = _db.NewContext())
        {
            var browser = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "browser");
            browser.LastRefresh = DateTime.UtcNow.AddDays(-40);
            db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "a-first").LastRefresh = DateTime.UtcNow;
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = 1, NumberRaw = "1", Language = "en",
                ChapterFile = new ChapterFile
                {
                    SeriesId = seriesId, RelativePath = "x/1.cbz", Size = 1, SourceName = "browser", SourceChapterId = "browser-v3", DateAdded = DateTime.UtcNow,
                },
                SourceLinks = [new ChapterSourceLink { SourceMapping = browser, SourceChapterId = "browser-v3", NumberRaw = "S3 - Chapter 1" }],
            });
            db.SaveChanges();
        }

        await BuildService(null,
            new FakeSource { Name = "a-first", OnListChapters = _ => [Listed("a-first", 1), Listed("a-first", 2)] },
            new FakeSource
            {
                Name = "browser", Capabilities = SourceCapabilities.NeedsBrowser,
                OnListChapters = _ => [Listed("browser", 1), Listed("browser", 2), Listed("browser", 3)],
            }).SyncSeriesAsync(seriesId);

        Assert.Equal([(1, false), (2, false), (3, true)],
            ChaptersOf(seriesId).OrderBy(c => c.Volume).Select(c => (c.Volume, c.ChapterFileId != null)));
    }

    [Fact]
    public async Task Another_source_s_file_with_the_same_id_is_not_taken_for_a_season()
    {
        var (_, rows) = await SyncSeasonsOverAsync("s3-1", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), fileSource: "elsewhere");

        Assert.Equal(1, Assert.Single(rows, r => r.HasFile).Volume);
    }

    [Fact]
    public async Task Extras_sharing_a_title_each_get_a_chapter_and_keep_it()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        SourceChapter Bonus(string id) => fake.Chapter(null, title: "Bonus") with { SourceChapterId = id };
        List<SourceChapter> listed = [Bonus("a")];
        var source = new FakeSource { Name = "fake", OnListChapters = _ => SourceChapterList.Normalize(listed) };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var first = Assert.Single(ChaptersOf(seriesId)).Id;

        listed.Add(Bonus("b"));
        var added = await BuildService(null, source).SyncSeriesAsync(seriesId);
        var again = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Single(added);
        Assert.Empty(again);
        var chapters = ChaptersOf(seriesId);
        Assert.Equal(["Bonus", "Bonus (2)"], chapters.Select(c => c.Title).Order());
        Assert.Equal("Bonus", chapters.Single(c => c.Id == first).Title);
        Assert.Equal(["a", "b"], LinksOf(seriesId).Select(l => l.SourceChapterId).Order());
    }

    [Fact]
    public async Task A_provider_source_gone_after_a_reload_is_skipped_and_keeps_its_chapters()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("suwayomi-1"));
        var source = new FakeSource
        {
            Name = "suwayomi-1",
            OnListChapters = _ => [new FakeSource { Name = "suwayomi-1" }.Chapter(1)]
        };
        var provider = new StubProvider { Next = [source] };
        var registry = new SourceRegistry([], [provider]);
        await registry.ReloadAsync();

        Assert.Single(await BuildService(Sources.AllEnabled, null, new FakeAppSettings(), registry).SyncSeriesAsync(seriesId));

        provider.Next = [];
        await registry.ReloadAsync();

        Assert.Empty(await BuildService(Sources.AllEnabled, null, new FakeAppSettings(), registry).SyncSeriesAsync(seriesId));
        Assert.Single(ChaptersOf(seriesId));
        Assert.Single(LinksOf(seriesId));
        using var db = _db.NewContext();
        Assert.Null(db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
    }

    [Fact]
    public async Task A_volume_the_source_corrects_moves_the_chapter_instead_of_adding_it_again()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var volume = 1;
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = id => [new SourceChapter("fake", id, "upload-a", "5", 5m, volume, null, "en", null)]
        };
        await BuildService(Sources.AllEnabled, null, source).SyncSeriesAsync(seriesId);
        var before = Assert.Single(ChaptersOf(seriesId));

        volume = 2;
        Assert.Empty(await BuildService(Sources.AllEnabled, null, source).SyncSeriesAsync(seriesId));

        var after = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal((before.Id, (int?)2, (DateTime?)null), (after.Id, after.Volume, after.DelistedAt));
    }

    [Fact]
    public async Task New_chapters_are_inserted_and_returned()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => [new FakeSource { Name = "fake" }.Chapter(1), new FakeSource { Name = "fake" }.Chapter(2)]
        };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Equal(2, newIds.Count);
        var chapters = ChaptersOf(seriesId);
        Assert.Equal([1m, 2m], chapters.Select(c => c.Number));
        Assert.All(chapters, c => Assert.True(c.Wanted));

        using var db = _db.NewContext();
        Assert.NotNull(db.SourceMappings.Single(m => m.SeriesId == seriesId).ChapterSnapshotAt);
        Assert.Equal(2, db.ChapterSourceLinks.Count());
    }

    [Fact]
    public async Task Successful_refresh_replaces_only_the_mapping_snapshot()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var listed = new List<SourceChapter>();
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        listed.AddRange([fake.Chapter(1, title: "Old"), fake.Chapter(2)]);

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        listed.Clear();
        listed.Add(fake.Chapter(2, title: "Still listed"));
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        // Refresh stays additive, but the source snapshot mirrors its last successful listing.
        Assert.Equal(2, ChaptersOf(seriesId).Count);
        var link = Assert.Single(LinksOf(seriesId));
        Assert.Equal(2m, ChaptersOf(seriesId).Single(c => c.Id == link.ChapterId).Number);
        Assert.Equal("Still listed", link.Title);
    }

    [Fact]
    public async Task Failed_refresh_preserves_the_last_successful_snapshot()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        await BuildService(null, new FakeSource
        {
            Name = "fake", OnListChapters = _ => [fake.Chapter(1, title: "Known")]
        }).SyncSeriesAsync(seriesId);

        DateTime? snapshotAt;
        using (var db = _db.NewContext())
        {
            snapshotAt = db.SourceMappings.Single(m => m.SeriesId == seriesId).ChapterSnapshotAt;
        }

        await BuildService(null, new FakeSource
        {
            Name = "fake", ListThrows = new InvalidOperationException("offline")
        }).SyncSeriesAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Equal(snapshotAt, check.SourceMappings.Single(m => m.SeriesId == seriesId).ChapterSnapshotAt);
        Assert.Equal("Known", Assert.Single(check.ChapterSourceLinks).Title);
    }

    [Fact]
    public async Task Existing_chapter_is_enriched_not_duplicated()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(1, volume: 3, title: "The Start", releaseDate: new DateTime(2020, 5, 1))]
        };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        var chapter = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal(3, chapter.Volume);
        Assert.Equal("The Start", chapter.Title);
        Assert.Equal(new DateTime(2020, 5, 1), chapter.ReleaseDate);
    }

    [Fact]
    public async Task A_row_stored_under_an_older_spelling_is_rewritten_on_the_next_sync()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Language = "pt-br" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2m, Language = "zh" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 3m, Language = "en" });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
            [
                fake.Chapter(1, language: "pt-BR"), fake.Chapter(2, language: "zh-Hans"), fake.Chapter(3)
            ]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var languages = ChaptersOf(seriesId).OrderBy(c => c.Number).Select(c => c.Language).ToList();
        Assert.Equal(["pt-BR", "zh-Hans", "en"], languages);
    }

    [Fact]
    public async Task Volume_wildcard_matches_a_volumeless_existing_chapter()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 27m, Volume = null, Language = "en" });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(27, volume: 4)] };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal(4, Assert.Single(ChaptersOf(seriesId)).Volume);
    }

    [Fact]
    public async Task Duplicate_rows_are_healed_keeping_the_richest_copy()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = null, Language = "en" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = 2, Title = "Vol copy", Language = "en" });
            db.SaveChanges();
        }

        // Empty source list — the heal runs before the source loop.
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var chapter = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal(2, chapter.Volume);
        Assert.Equal("Vol copy", chapter.Title);
    }

    [Theory]
    [InlineData(QueueStatus.Queued)]
    [InlineData(QueueStatus.Downloading)]
    public async Task A_duplicate_with_a_live_download_is_kept_until_the_download_settles(QueueStatus status)
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int dupId;
        int itemId;
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = 2, Language = "en" });
            var dup = new Chapter { SeriesId = seriesId, Number = 5m, Language = "en" };
            db.Chapters.Add(dup);
            db.SaveChanges();
            dupId = dup.Id;
            var item = new DownloadQueueItem
            {
                SeriesId = seriesId, ChapterId = dupId, Status = status, QueuedAt = DateTime.UtcNow,
                Origin = DownloadOrigin.Manual
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }

        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Equal(2, ChaptersOf(seriesId).Count);
        using (var db = _db.NewContext())
        {
            Assert.Equal(status, db.DownloadQueue.Single(q => q.Id == itemId).Status);
            db.DownloadQueue.Single(q => q.Id == itemId).Status = QueueStatus.Cancelled;
            db.SaveChanges();
        }

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Equal(2, Assert.Single(ChaptersOf(seriesId)).Volume);
    }

    [Fact]
    public async Task Rows_differing_only_by_language_spelling_are_merged()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Language = "pt-BR" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Volume = 2, Language = "pt-br" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 6m, Language = "zh" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 6m, Language = "zh-Hans" });
            db.SaveChanges();
        }

        await BuildService(null, new FakeSource { Name = "fake", OnListChapters = _ => [] }).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.Equal(2, chapters.Count);
        Assert.Equal(2, chapters.Single(c => c.Number == 5m).Volume);
        Assert.Equal("pt-BR", chapters.Single(c => c.Number == 5m).Language);
        Assert.Equal("zh-Hans", chapters.Single(c => c.Number == 6m).Language);
    }

    [Fact]
    public async Task Rows_differing_by_language_spelling_are_both_kept_when_each_holds_a_file()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            var first = new ChapterFile { SeriesId = seriesId, RelativePath = "a.cbz", DateAdded = DateTime.UtcNow };
            var second = new ChapterFile { SeriesId = seriesId, RelativePath = "b.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.AddRange(first, second);
            db.SaveChanges();
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Language = "pt-BR", ChapterFileId = first.Id });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 5m, Language = "pt-br", ChapterFileId = second.Id });
            db.SaveChanges();
        }

        await BuildService(null, new FakeSource { Name = "fake", OnListChapters = _ => [] }).SyncSeriesAsync(seriesId);

        Assert.Equal(2, ChaptersOf(seriesId).Count);
    }

    [Fact]
    public async Task Duplicate_merge_transfers_source_snapshot_links_to_the_keeper()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        int keeperId;
        using (var db = _db.NewContext())
        {
            var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var keeper = new Chapter
            {
                SeriesId = seriesId, Number = 5, Volume = 2, Title = "Rich", Language = "en"
            };
            var duplicate = new Chapter { SeriesId = seriesId, Number = 5, Language = "en" };
            db.Chapters.AddRange(keeper, duplicate);
            db.SaveChanges();
            keeperId = keeper.Id;
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                ChapterId = duplicate.Id,
                SourceMappingId = mappingId,
                SourceChapterId = "source-5",
                Title = "Source title"
            });
            db.SaveChanges();
        }

        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);

        Assert.Equal(keeperId, Assert.Single(ChaptersOf(seriesId)).Id);
        Assert.Equal(keeperId, Assert.Single(LinksOf(seriesId)).ChapterId);
    }

    [Fact]
    public async Task Duplicate_merge_keeps_the_scanlation_group_on_the_moved_link()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        using (var db = _db.NewContext())
        {
            var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Language = "en" };
            var duplicate = new Chapter { SeriesId = seriesId, Number = 5, Language = "en" };
            db.Chapters.AddRange(keeper, duplicate);
            db.SaveChanges();
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                ChapterId = duplicate.Id,
                SourceMappingId = mappingId,
                SourceChapterId = "source-5",
                Group = "Night Scans"
            });
            db.SaveChanges();
        }

        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);

        Assert.Equal("Night Scans", Assert.Single(LinksOf(seriesId)).Group);
    }

    [Fact]
    public async Task A_file_from_the_same_source_with_no_group_takes_the_links_group()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int sameSource, otherSource, alreadyNamed;
        using (var db = _db.NewContext())
        {
            ChapterFile NewFile(string name, string source, string? group = null) => new()
            {
                SeriesId = seriesId, RelativePath = name, SourceName = source, Group = group, DateAdded = DateTime.UtcNow
            };

            var same = NewFile("1.cbz", "fake");
            var other = NewFile("2.cbz", "import");
            var named = NewFile("3.cbz", "fake", "Old Group");
            db.ChapterFiles.AddRange(same, other, named);
            db.SaveChanges();
            db.Chapters.AddRange(
                new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = same.Id },
                new Chapter { SeriesId = seriesId, Number = 2, Language = "en", ChapterFileId = other.Id },
                new Chapter { SeriesId = seriesId, Number = 3, Language = "en", ChapterFileId = named.Id });
            db.SaveChanges();
            (sameSource, otherSource, alreadyNamed) = (same.Id, other.Id, named.Id);
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
            [
                fake.Chapter(1) with { Group = "Night Scans" },
                fake.Chapter(2) with { Group = "Night Scans" },
                fake.Chapter(3) with { Group = "Night Scans" }
            ]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Equal("Night Scans", check.ChapterFiles.Single(f => f.Id == sameSource).Group);
        Assert.Null(check.ChapterFiles.Single(f => f.Id == otherSource).Group);
        Assert.Equal("Old Group", check.ChapterFiles.Single(f => f.Id == alreadyNamed).Group);
    }

    [Fact]
    public async Task Distinct_explicit_volumes_are_not_treated_as_duplicates()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Volume = 1, Language = "en" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1m, Volume = 2, Language = "en" });
            db.SaveChanges();
        }

        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Equal(2, ChaptersOf(seriesId).Count);
    }

    [Fact]
    public async Task One_shot_matches_by_title_case_insensitive()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Omake", Language = "en"
            });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(null, title: "omake")] };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Single(ChaptersOf(seriesId));
    }

    [Fact]
    public async Task One_shot_titled_by_a_now_numbered_label_is_promoted_in_place()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int fileId;
        using (var db = _db.NewContext())
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = "Series/Episode 124.cbz" };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            fileId = file.Id;
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Episode 124",
                Language = "en", ChapterFileId = fileId
            });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(124) with { NumberRaw = "Episode 124" }]
        };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        var chapter = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal(124m, chapter.Number);
        Assert.False(chapter.IsOneShot);
        Assert.Null(chapter.Title);
        Assert.Equal(fileId, chapter.ChapterFileId);
    }

    [Fact]
    public async Task One_shot_titled_by_a_now_numbered_label_merges_into_the_existing_number()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake"), Mapping("other")]);
        int keeperId;
        using (var db = _db.NewContext())
        {
            var numbered = new Chapter { SeriesId = seriesId, Number = 224, Volume = 17, Language = "en" };
            db.Chapters.AddRange(
                numbered,
                new Chapter
                {
                    SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Anna-chan Can't Study",
                    Language = "en"
                });
            db.SaveChanges();
            keeperId = numbered.Id;
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
                [fake.Chapter(224) with { NumberRaw = "Anna-chan Can't Study", Title = "Anna-chan Can't Study" }]
        };
        var other = new FakeSource { Name = "other", OnListChapters = _ => [fake.Chapter(224) with { SourceName = "other" }] };

        var newIds = await BuildService(null, source, other).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        var chapter = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal(keeperId, chapter.Id);
        Assert.Equal(224m, chapter.Number);
        Assert.Equal("Anna-chan Can't Study", chapter.Title);
        Assert.All(LinksOf(seriesId), l => Assert.Equal(keeperId, l.ChapterId));
    }

    [Fact]
    public async Task Untitled_unnumbered_chapters_with_different_labels_stay_distinct()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
            [
                fake.Chapter(null) with { SourceChapterId = "a", NumberRaw = "Special" },
                fake.Chapter(null) with { SourceChapterId = "b", NumberRaw = "Extra" },
            ]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        var chapters = ChaptersOf(seriesId);
        Assert.Equal(["Special", "Extra"], chapters.Select(c => c.Title));
        Assert.All(chapters, c => Assert.True(c.IsOneShot));
        Assert.Equal(2, LinksOf(seriesId).Count);
    }

    [Fact]
    public async Task One_shot_titled_with_more_than_its_label_is_promoted_by_its_upload()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        SourceChapter Listed(decimal? number) =>
            fake.Chapter(number) with { SourceChapterId = "e6", NumberRaw = "第6章", Title = "第6章 - The Crossing" };
        var listed = new List<SourceChapter> { Listed(null) };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        listed[0] = Listed(6);
        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal(6m, Assert.Single(ChaptersOf(seriesId)).Number);
    }

    [Fact]
    public async Task One_shot_keeps_its_row_when_the_source_starts_to_decode_its_title()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var listed = new List<SourceChapter> { fake.Chapter(null) with { SourceChapterId = "u1", Title = "Q &amp; A" } };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        listed[0] = listed[0] with { Title = "Q & A" };
        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal("Q & A", Assert.Single(ChaptersOf(seriesId)).Title);
    }

    [Theory]
    [InlineData("b", "a", false)]
    [InlineData("b", null, false)]
    [InlineData("a", "a", true)]
    [InlineData("a", null, true)]
    public async Task A_file_takes_the_links_group_only_from_the_upload_it_came_from(string listedNow, string? fileUpload, bool filled)
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var listed = new List<SourceChapter> { fake.Chapter(1) with { SourceChapterId = "a", Group = null } };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        using (var db = _db.NewContext())
        {
            var file = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = "1.cbz", SourceName = "fake", SourceChapterId = fileUpload, DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Single(c => c.SeriesId == seriesId).ChapterFileId = file.Id;
            db.SaveChanges();
        }

        listed[0] = listed[0] with { SourceChapterId = listedNow, Group = "Night Scans" };
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Equal(filled ? "Night Scans" : null, check.ChapterFiles.Single(f => f.SeriesId == seriesId).Group);
    }

    [Fact]
    public async Task Labelled_one_shot_is_promoted_once_its_label_parses()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var listed = new List<SourceChapter> { fake.Chapter(null) with { NumberRaw = "Episode 7" } };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        listed[0] = fake.Chapter(7) with { NumberRaw = "Episode 7" };
        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        var chapter = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal(7m, chapter.Number);
        Assert.False(chapter.IsOneShot);
    }

    [Fact]
    public async Task One_shots_that_share_a_label_each_get_the_number_of_their_own_upload()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        SourceChapter Row(string id, decimal? number, string? title) =>
            fake.Chapter(number) with { SourceChapterId = id, NumberRaw = "(1r0n)", Title = title };
        var listed = new List<SourceChapter>
        {
            Row("chapter-111.1", null, "(1r0n)"), Row("chapter-49.1", null, "(1r0n) (2)"), Row("chapter-32.1", null, "(1r0n) (3)"),
        };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var before = LinksOf(seriesId).ToDictionary(l => l.SourceChapterId, l => l.ChapterId);
        Assert.Equal(3, before.Count);
        using (var db = _db.NewContext())
        {
            // Another source already listed one of them under its number, without a file.
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 32.1m, Language = "en" });
            db.SaveChanges();
        }

        var files = before.ToDictionary(b => b.Key, b => SeedFile(seriesId, $"Series/{b.Key}.cbz"));
        using (var db = _db.NewContext())
        {
            foreach (var (id, chapterId) in before)
            {
                db.Chapters.Single(c => c.Id == chapterId).ChapterFileId = files[id];
            }

            db.SaveChanges();
        }

        listed = [Row("chapter-32.1", 32.1m, "(1r0n)"), Row("chapter-49.1", 49.1m, "(1r0n)"), Row("chapter-111.1", 111.1m, "(1r0n)")];
        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        var chapters = ChaptersOf(seriesId);
        Assert.Equal(3, chapters.Count);
        Assert.All(chapters, c => Assert.False(c.IsOneShot));
        Assert.All(chapters, c => Assert.Null(c.Title));
        Assert.All(chapters, c => Assert.Equal(files[$"chapter-{c.Number!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"], c.ChapterFileId));
    }

    [Fact]
    public async Task Untitled_one_shot_from_before_labelling_is_adopted_not_duplicated()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Language = "en" });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(null) with { SourceChapterId = "a", NumberRaw = "Special" }]
        };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal("Special", Assert.Single(ChaptersOf(seriesId)).Title);
    }

    private int SeedFile(int seriesId, string path)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = path };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        return file.Id;
    }

    private void SeedProgress(int userId, int seriesId, int chapterId, int page)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId, SeriesId = seriesId, ChapterId = chapterId, PageIndex = page, PageCount = 20,
            StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.SaveChanges();
    }

    private List<ChapterProgress> ProgressOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.ChapterProgress.Where(p => p.SeriesId == seriesId).OrderBy(p => p.UserId).ToList();
    }

    [Fact]
    public async Task Locked_rows_no_source_lists_any_more_are_removed_unless_read_or_on_disk()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var reader = _db.SeedUser("locked-reader");
        var file = SeedFile(seriesId, "Series/locked 4.cbz");
        int readId, onDiskId;
        using (var db = _db.NewContext())
        {
            var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            Chapter Locked(string label, int? fileId = null) => new()
            {
                SeriesId = seriesId, IsOneShot = true, Title = label, NumberRaw = label, Language = "en",
                Wanted = true, ChapterFileId = fileId,
                SourceLinks = [new ChapterSourceLink { SourceMappingId = mappingId, SourceChapterId = label }]
            };

            var read = Locked("\U0001F512 第3話");
            var onDisk = Locked("\U0001F512 第4話", file);
            db.Chapters.AddRange(Locked("\U0001F512 第2話"), Locked("(Preview) 1巻"), read, onDisk);
            db.SaveChanges();
            readId = read.Id;
            onDiskId = onDisk.Id;
        }

        SeedProgress(reader, seriesId, readId, page: 2);
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1)] };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.Equal([readId, onDiskId], chapters.Where(c => c.Number is null).Select(c => c.Id));
        Assert.Contains(chapters, c => c.Number == 1);
    }

    private async Task<List<int>> SyncStrayAsync(int seriesId, FakeAppSettings? settings = null)
    {
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake", OnListChapters = _ => [fake.Chapter(51), fake.Chapter(52), fake.Chapter(53), fake.Chapter(9000)]
        };
        return await BuildService(Sources.AllEnabled, null, settings ?? new FakeAppSettings(), source).SyncSeriesAsync(seriesId);
    }

    [Fact]
    public async Task A_chapter_numbered_far_past_the_series_total_is_not_added()
    {
        var seriesId = _db.SeedSeries(configure: s => s.TotalChapters = 52, mappings: Mapping("fake"));

        Assert.Equal(3, (await SyncStrayAsync(seriesId)).Count);

        Assert.Equal([51m, 52m, 53m], ChaptersOf(seriesId).Select(c => c.Number).Order());
    }

    [Fact]
    public async Task A_free_window_source_keeps_its_newest_chapters_past_an_outdated_total()
    {
        var seriesId = _db.SeedSeries(configure: s => s.TotalChapters = 30, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake", Capabilities = SourceCapabilities.FreeWindowListing,
            OnListChapters = _ => [fake.Chapter(1), fake.Chapter(2), fake.Chapter(60), fake.Chapter(61)]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Equal([1m, 2m, 60m, 61m], ChaptersOf(seriesId).Select(c => c.Number).Order());
    }

    [Fact]
    public async Task A_listing_of_only_the_latest_chapters_keeps_them_past_an_outdated_total()
    {
        var seriesId = _db.SeedSeries(configure: s => s.TotalChapters = 50, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake", OnListChapters = _ => [fake.Chapter(201), fake.Chapter(202), fake.Chapter(203), fake.Chapter(204)]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Equal(4, ChaptersOf(seriesId).Count);
    }

    [Fact]
    public async Task The_stray_limit_set_to_0_keeps_every_chapter()
    {
        var seriesId = _db.SeedSeries(configure: s => s.TotalChapters = 52, mappings: Mapping("fake"));

        var newIds = await SyncStrayAsync(seriesId, new FakeAppSettings().Set(SettingKeys.MonitoringStrayChapterLimit, "0"));

        Assert.Equal(4, newIds.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stray_chapter_synced_earlier_goes_unless_it_is_on_disk(bool onDisk)
    {
        var seriesId = _db.SeedSeries(configure: s => s.TotalChapters = 52, mappings: Mapping("fake"));
        await SyncStrayAsync(seriesId, new FakeAppSettings().Set(SettingKeys.MonitoringStrayChapterLimit, "0"));
        if (onDisk)
        {
            var file = SeedFile(seriesId, "Series/Ch 9000.cbz");
            using var db = _db.NewContext();
            db.Chapters.Single(c => c.Number == 9000).ChapterFileId = file;
            db.SaveChanges();
        }

        await SyncStrayAsync(seriesId);

        var stray = ChaptersOf(seriesId).Where(c => c.Number == 9000).ToList();
        Assert.Equal(onDisk ? 1 : 0, stray.Count);
        Assert.All(stray, c => Assert.Null(c.DelistedAt));
        Assert.Equal(3, LinksOf(seriesId).Count);
    }

    [Fact]
    public async Task A_stray_number_the_user_renumbered_keeps_its_link()
    {
        var seriesId = _db.SeedSeries(configure: s => s.TotalChapters = 52, mappings: Mapping("fake"));
        await SyncStrayAsync(seriesId, new FakeAppSettings().Set(SettingKeys.MonitoringStrayChapterLimit, "0"));
        using (var db = _db.NewContext())
        {
            var chapter = db.Chapters.Single(c => c.Number == 9000);
            chapter.Number = 52.5m;
            chapter.EditedAt = DateTime.UtcNow;
            db.SaveChanges();
        }

        await SyncStrayAsync(seriesId);

        Assert.Equal([51m, 52m, 52.5m, 53m], ChaptersOf(seriesId).Select(c => c.Number).Order());
        Assert.Equal(4, LinksOf(seriesId).Count);
    }

    [Fact]
    public async Task One_shot_with_its_own_file_is_not_promoted_onto_a_numbered_row_with_another()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var numberedFile = SeedFile(seriesId, "Series/Ch 124.cbz");
        var oneShotFile = SeedFile(seriesId, "Series/Episode 124.cbz");
        using (var db = _db.NewContext())
        {
            db.Chapters.AddRange(
                new Chapter { SeriesId = seriesId, Number = 124, Language = "en", ChapterFileId = numberedFile },
                new Chapter
                {
                    SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Episode 124",
                    Language = "en", ChapterFileId = oneShotFile
                });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => [fake.Chapter(124) with { NumberRaw = "Episode 124" }]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.Equal(2, chapters.Count);
        Assert.Equal([numberedFile, oneShotFile], chapters.Select(c => c.ChapterFileId));
        Assert.True(chapters[1].IsOneShot);
    }

    [Fact]
    public async Task Duplicate_merge_moves_the_removed_rows_progress_to_the_keeper()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        var reader = _db.SeedUser("merge-reader");
        var file = SeedFile(seriesId, "Series/Ch 5.cbz");
        int keeperId, dupId;
        using (var db = _db.NewContext())
        {
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Language = "en", ChapterFileId = file };
            var dup = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Language = "en" };
            db.Chapters.AddRange(keeper, dup);
            db.SaveChanges();
            keeperId = keeper.Id;
            dupId = dup.Id;
        }

        SeedProgress(reader, seriesId, dupId, page: 7);
        using (var db = _db.NewContext())
        {
            db.ChapterNotes.Add(new ChapterNote
            {
                AuthorId = reader, SeriesId = seriesId, ChapterId = dupId, PageIndex = 3, Body = "kept", CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);

        var chapter = Assert.Single(ChaptersOf(seriesId));
        Assert.Equal(keeperId, chapter.Id);
        Assert.Equal(file, chapter.ChapterFileId);
        var progress = Assert.Single(ProgressOf(seriesId));
        Assert.Equal(keeperId, progress.ChapterId);
        Assert.Equal(7, progress.PageIndex);
        using var check = _db.NewContext();
        var note = Assert.Single(check.ChapterNotes);
        Assert.Equal(keeperId, note.ChapterId);
        Assert.Equal(3, note.PageIndex);
    }

    [Fact]
    public async Task Duplicate_rows_both_read_by_one_reader_are_left_apart()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        var reader = _db.SeedUser("both-reader");
        int keeperId, dupId;
        using (var db = _db.NewContext())
        {
            var keeper = new Chapter { SeriesId = seriesId, Number = 5, Volume = 2, Language = "en" };
            var dup = new Chapter { SeriesId = seriesId, Number = 5, Language = "en" };
            db.Chapters.AddRange(keeper, dup);
            db.SaveChanges();
            keeperId = keeper.Id;
            dupId = dup.Id;
        }

        SeedProgress(reader, seriesId, keeperId, page: 3);
        SeedProgress(reader, seriesId, dupId, page: 9);

        await BuildService(null, new FakeSource { Name = "fake" }).SyncSeriesAsync(seriesId);

        Assert.Equal(2, ChaptersOf(seriesId).Count);
        Assert.Equal([3, 9], ProgressOf(seriesId).OrderBy(p => p.PageIndex).Select(p => p.PageIndex));
    }

    [Fact]
    public async Task Untitled_one_shot_is_adopted_by_the_listing_it_was_linked_to()
    {
        // Before labelling, every unnumbered listing matched the one untitled row, and its link kept
        // the first one's id. The listing that comes first now is a different chapter.
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        int oneShotId;
        using (var db = _db.NewContext())
        {
            var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id;
            var oneShot = new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, Language = "en" };
            db.Chapters.Add(oneShot);
            db.SaveChanges();
            oneShotId = oneShot.Id;
            db.ChapterSourceLinks.Add(new ChapterSourceLink
            {
                ChapterId = oneShot.Id, SourceMappingId = mappingId, SourceChapterId = "a"
            });
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
            [
                fake.Chapter(null) with { SourceChapterId = "b", NumberRaw = "Extra" },
                fake.Chapter(null) with { SourceChapterId = "a", NumberRaw = "Special" },
            ]
        };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.Equal(2, chapters.Count);
        Assert.Equal("Special", chapters.Single(c => c.Id == oneShotId).Title);
        Assert.Equal("Extra", chapters.Single(c => c.Id != oneShotId).Title);
    }

    [Fact]
    public async Task Empty_listing_keeps_existing_links_and_records_an_error()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var listed = new List<SourceChapter> { fake.Chapter(1), fake.Chapter(2) };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => listed };
        var cache = new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);
        ChapterSyncService Service() => new(
            _db.NewContext(), new SourceRegistry([source]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled, cache, new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance);

        await Service().SyncSeriesAsync(seriesId);
        listed.Clear();
        await Service().SyncSeriesAsync(seriesId);

        Assert.Equal(2, LinksOf(seriesId).Count);
        using var db = _db.NewContext();
        Assert.NotNull(db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
        var cached = await cache.GetAsync(source, "series", null);
        Assert.Equal(2, cached.Count);
    }

    [Fact]
    public async Task Empty_listing_is_accepted_for_a_mapping_with_no_links()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [] };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        using var db = _db.NewContext();
        var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId);
        Assert.Null(mapping.LastError);
        Assert.NotNull(mapping.ChapterSnapshotAt);
    }

    [Fact]
    public async Task MainOnly_mode_leaves_specials_unwanted()
    {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.MainOnly, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(10), fake.Chapter(10.5m)] };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.True(chapters.Single(c => c.Number == 10m).Wanted);
        Assert.False(chapters.Single(c => c.Number == 10.5m).Wanted);
    }

    /// <summary>
    /// A Smart series' new chapters are wanted like anyone else's — Smart decides *when* they get
    /// queued, not whether they exist. This used to stamp them unwanted (MonitoredUnder had no Smart
    /// case), which is why a Smart series' card read "10 / 10" however long the series really was.
    /// </summary>
    [Fact]
    public async Task Smart_mode_wants_new_chapters()
    {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(10), fake.Chapter(10.5m)] };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.All(ChaptersOf(seriesId), c => Assert.True(c.Wanted));
    }

    /// <summary>Smart can't be combined with MainOnly, so it reads the global specials setting.</summary>
    [Fact]
    public async Task Smart_mode_honours_the_specials_setting()
    {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.Smart, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(10), fake.Chapter(10.5m)] };
        var settings = new FakeAppSettings().Set(SettingKeys.MonitoringUnmonitorSpecials, "true");

        await BuildService(Sources.AllEnabled, null, settings, source).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.True(chapters.Single(c => c.Number == 10m).Wanted);
        Assert.False(chapters.Single(c => c.Number == 10.5m).Wanted);
    }

    [Fact]
    public async Task Skip_chapter_zero_lists_chapter_zero_unwanted_even_under_All()
    {
        var seriesId = _db.SeedSeries(monitor: NewChapterMonitorMode.All, mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(0), fake.Chapter(1)] };
        var settings = new FakeAppSettings().Set(SettingKeys.MonitoringSkipChapterZero, "true");

        await BuildService(Sources.AllEnabled, null, settings, source).SyncSeriesAsync(seriesId);

        var chapters = ChaptersOf(seriesId);
        Assert.False(chapters.Single(c => c.Number == 0m).Wanted);
        Assert.True(chapters.Single(c => c.Number == 1m).Wanted);
    }

    [Fact]
    public async Task Disabled_mapping_is_never_queried()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake", enabled: false));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1)] };

        var newIds = await BuildService(null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal(0, source.ListCalls);
        Assert.Empty(ChaptersOf(seriesId));
    }

    [Fact]
    public async Task Globally_disabled_source_is_never_queried_and_keeps_its_mapping_enabled()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1)] };

        var newIds = await BuildService(Sources.Disabled("fake"), null, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal(0, source.ListCalls);

        // The per-series flag is untouched, so switching the source back on restores it.
        using var db = _db.NewContext();
        Assert.True(db.SourceMappings.Single(m => m.SeriesId == seriesId).Enabled);
    }

    [Fact]
    public async Task Numbering_clash_clears_when_every_still_live_source_fetched()
    {
        // "All fetched" counts live mappings only: with one source switched off globally, the
        // remaining source fetching on its own is enough to clear a stale clash flag.
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake"), Mapping("off")]);
        using (var db = _db.NewContext())
        {
            var series = db.Series.Single(s => s.Id == seriesId);
            series.NumberingClash = "off|fake";
            db.SaveChanges();
        }

        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [fake.Chapter(1), fake.Chapter(2)] };

        await BuildService(Sources.Disabled("off"), null, source).SyncSeriesAsync(seriesId);

        using var check = _db.NewContext();
        Assert.Null(check.Series.Single(s => s.Id == seriesId).NumberingClash);
    }

    [Fact]
    public async Task Rate_limit_backs_off_the_queue_and_records_the_error()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        var source = new FakeSource
        {
            Name = "fake",
            ListThrows = new RateLimitException("429", TimeSpan.FromMinutes(2))
        };

        var newIds = await BuildService(queue, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.True(queue.CooldownRemaining("fake") > TimeSpan.Zero);
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId);
        Assert.NotNull(mapping.LastError);
        Assert.Contains("paused", mapping.LastError);
    }

    // The sync listed a source that had just answered 429 for every remaining due series, ignoring the cooldown
    // every other caller respects (bug hunt L01-02).
    [Fact]
    public async Task A_source_cooling_down_after_a_rate_limit_is_not_listed()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        queue.EnterRateLimitCooldown("fake", TimeSpan.FromMinutes(5));
        var listed = 0;
        var fake = new FakeSource { Name = "fake" };
        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ =>
            {
                listed++;
                return [fake.Chapter(1)];
            },
        };

        var newIds = await BuildService(queue, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal(0, listed);
        using var db = _db.NewContext();
        Assert.Contains("paused", db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
    }

    [Fact]
    public async Task Ordinary_source_failure_is_recorded_without_touching_the_queue()
    {
        var seriesId = _db.SeedSeries(mappings: Mapping("fake"));
        var queue = new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        var source = new FakeSource { Name = "fake", ListThrows = new InvalidOperationException("boom") };

        var newIds = await BuildService(queue, source).SyncSeriesAsync(seriesId);

        Assert.Empty(newIds);
        Assert.Equal(TimeSpan.Zero, queue.CooldownRemaining("fake"));
        using var db = _db.NewContext();
        Assert.Equal("boom", db.SourceMappings.Single(m => m.SeriesId == seriesId).LastError);
    }

    [Fact]
    public async Task Cross_source_numbering_clash_is_flagged()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("sub"), Mapping("whole")]);
        var sub = new FakeSource
        {
            Name = "sub",
            OnListChapters = _ => [new FakeSource { Name = "sub" }.Chapter(1.1m),
                new FakeSource { Name = "sub" }.Chapter(2.1m), new FakeSource { Name = "sub" }.Chapter(3.1m)]
        };
        var whole = new FakeSource
        {
            Name = "whole",
            OnListChapters = _ => [new FakeSource { Name = "whole" }.Chapter(1),
                new FakeSource { Name = "whole" }.Chapter(2), new FakeSource { Name = "whole" }.Chapter(3)]
        };

        await BuildService(null, sub, whole).SyncSeriesAsync(seriesId);

        using var db = _db.NewContext();
        Assert.Equal("sub|whole", db.Series.Single(s => s.Id == seriesId).NumberingClash);
    }

    [Fact]
    public async Task Listed_page_counts_and_publisher_numbers_feed_the_fold_preview()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("parts"), Mapping("whole")]);
        var partsShape = new FakeSource { Name = "parts" };
        var parts = new FakeSource
        {
            Name = "parts",
            Publisher = [2.1m, 2.2m],
            OnListChapters = _ =>
            [
                partsShape.Chapter(1.1m) with { PageCount = 27 }, partsShape.Chapter(1.2m) with { PageCount = 23 },
                partsShape.Chapter(2.1m) with { PageCount = 14 }, partsShape.Chapter(2.2m) with { PageCount = 16 },
            ]
        };
        var wholeShape = new FakeSource { Name = "whole" };
        var whole = new FakeSource
        {
            Name = "whole",
            OnListChapters = _ =>
            [
                wholeShape.Chapter(1) with { PageCount = 43 }, wholeShape.Chapter(2) with { PageCount = 48 },
                wholeShape.Chapter(3) with { PageCount = 34 },
            ]
        };

        await BuildService(null, parts, whole).SyncSeriesAsync(seriesId);

        using var db = _db.NewContext();
        Assert.Equal("2.1;2.2", db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "parts").PublisherNumbers);
        Assert.Equal(43, LinksOf(seriesId).Single(l => l.SourceChapterId == wholeShape.Chapter(1).SourceChapterId).PageCount);
        // Nothing is folded yet: the chapter rows are as they were.
        Assert.Equal(7, ChaptersOf(seriesId).Count);

        var preview = await new ChapterFoldPreviewService(db, Sources.AllEnabled).ForSeriesAsync(seriesId, CancellationToken.None);
        var one = preview!.Floors.Single(f => f.Floor == 1);
        // The counts nominate the merge; it waits for the pages before anything folds.
        Assert.Equal("Pending", one.State);
        Assert.Equal("needsPageCheck", one.Reason);
        Assert.Equal("pageCounts", one.Nominated);
        Assert.Equal(["whole"], one.Wholes);
        Assert.Equal([1.1m, 1.2m], one.Parts["parts"]);
        Assert.Equal("pageCounts+publisherNumbering", preview.Floors.Single(f => f.Floor == 2).Nominated);
    }

    [Fact]
    public async Task A_fetched_page_count_stays_while_the_source_lists_the_same_upload()
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake")]);
        var shape = new FakeSource { Name = "fake" };
        var upload = shape.Chapter(5);
        var source = new FakeSource { Name = "fake", OnListChapters = _ => [upload] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        using (var db = _db.NewContext())
        {
            db.ChapterSourceLinks.Single().PageCount = 41;
            db.SaveChanges();
        }

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Assert.Equal(41, LinksOf(seriesId).Single().PageCount);

        upload = upload with { SourceChapterId = "re-upload" };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Assert.Null(LinksOf(seriesId).Single().PageCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_upload_time_under_the_same_id_clears_what_was_learned_only_where_uploads_are_replaced(bool replaces)
    {
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake")]);
        var upload = new FakeSource { Name = "fake" }.Chapter(5, releaseDate: new DateTime(2025, 4, 1, 10, 0, 0, DateTimeKind.Utc));
        var source = new FakeSource { Name = "fake", ReplacesUploadsInPlace = replaces, OnListChapters = _ => [upload] };
        await BuildService(null, source).SyncSeriesAsync(seriesId);
        using (var db = _db.NewContext())
        {
            var link = db.ChapterSourceLinks.Single();
            link.PageCount = 41;
            link.PageHashes = "aa";
            db.SourceQualitySamples.Add(new SourceQualitySample
            {
                SourceMappingId = link.SourceMappingId, SeriesId = seriesId, ChapterId = link.ChapterId, PageCount = 41,
                MedianWidth = 800, MedianHeight = 1200, SizeBytes = 1000
            });
            foreach (var (reason, version) in new[]
                     {
                         (UpgradeReasons.ScoreNotHigher, 1), (UpgradeReasons.RevertedByUser, 2), (UpgradeReasons.Enqueued, 3)
                     })
            {
                db.UpgradeAttempts.Add(new UpgradeAttempt
                {
                    ChapterId = link.ChapterId, SeriesId = seriesId, SourceMappingId = link.SourceMappingId,
                    SourceChapterId = link.SourceChapterId, ProfileId = 1, ProfileVersion = version, Reason = reason
                });
            }

            db.SaveChanges();
        }

        string[] Reasons()
        {
            using var db = _db.NewContext();
            return [.. db.UpgradeAttempts.OrderBy(a => a.ProfileVersion).Select(a => a.Reason)];
        }

        await BuildService(null, source).SyncSeriesAsync(seriesId);
        Assert.Equal(41, LinksOf(seriesId).Single().PageCount);
        Assert.Equal(3, Reasons().Length);

        upload = upload with { ReleaseDate = upload.ReleaseDate!.Value.AddDays(1) };
        await BuildService(null, source).SyncSeriesAsync(seriesId);

        var after = LinksOf(seriesId).Single();
        Assert.Equal(replaces ? null : 41, after.PageCount);
        Assert.Equal(replaces ? null : "aa", after.PageHashes);
        string[] kept = [UpgradeReasons.RevertedByUser, UpgradeReasons.Enqueued];
        Assert.Equal(replaces ? kept : [UpgradeReasons.ScoreNotHigher, .. kept], Reasons());
        using var check = _db.NewContext();
        Assert.Equal(replaces ? 0 : 1, check.SourceQualitySamples.Count());
    }

    [Fact]
    public async Task MangaDex_uuid_is_backfilled_from_the_mapping()
    {
        var seriesId = _db.SeedSeries(mappings: new SourceMapping
        {
            SourceName = "mangadex",
            SourceSeriesId = "uuid-123",
            Url = "https://mangadex.test/series",
            Enabled = true
        });
        var source = new FakeSource { Name = "mangadex", OnListChapters = _ => [] };

        await BuildService(null, source).SyncSeriesAsync(seriesId);

        using var db = _db.NewContext();
        Assert.Equal("uuid-123", db.Series.Single(s => s.Id == seriesId).MangaDexUuid);
    }
}
