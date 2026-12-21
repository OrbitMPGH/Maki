using System.Net;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>
/// A mirror that carries the publisher's web copy of some chapters, behind an aggregator and an official
/// source in the user's priority. Chapter 1's copy there is the web release, chapter 2's is a scan.
/// </summary>
[Collection(OneRunPerProcessCollection.Name)]
public sealed class WebReleaseOrderTests : IDisposable
{
    private const string Mirror = "mirror";

    private readonly UpgradeWorld _world = new(extra: new FakeSource
    {
        Name = Mirror, OnIsWebRelease = id => id.StartsWith("web", StringComparison.Ordinal), ReplacesUploadsInPlace = true,
        OnListChapters = _ => [Listed(Mirror, "web1", 1), Listed(Mirror, "scan2", 2)],
        OnGetPages = UpgradeWorld.InlinePages(2, 40)
    });

    private int _mirror;
    private int _web;
    private int _scan;

    public void Dispose() => _world.Dispose();

    private static SourceChapter Listed(string source, string id, decimal number) =>
        new(source, "s", id, number.ToString(), number, null, null, "en", null);

    private void Seed(SourceOrderMode? seriesMode = null, string? instanceDefault = null, Action<UpgradeProfile>? profile = null)
    {
        _world.Seed(p =>
        {
            // Every tier but Volume on one rank, as the default profile has it, so the score decides.
            p.Tiers = [new(QualityTier.Volume, true), .. p.Tiers.Where(t => t.Tier != QualityTier.Volume)
                .Select((t, i) => t with { Grouped = i > 0 })];
            p.ResolutionWeight = p.CompressionWeight = 10;
            profile?.Invoke(p);
        }, s => s.SourceOrderMode = seriesMode);
        Directory.CreateDirectory(_world.Library);
        (_web, _) = _world.Chapter(1, withFile: false);
        (_scan, _) = _world.Chapter(2, withFile: false);
        _world.AggListing = _ => [Listed(UpgradeWorld.Agg, "a1", 1), Listed(UpgradeWorld.Agg, "a2", 2)];
        _world.OfficialListing = _ => [Listed(UpgradeWorld.Official, "o1", 1), Listed(UpgradeWorld.Official, "o2", 2)];
        using var db = _world.Db.NewContext();
        var mapping = new SourceMapping { SeriesId = _world.SeriesId, SourceName = Mirror, SourceSeriesId = "s", Priority = 3 };
        db.SourceMappings.Add(mapping);
        if (instanceDefault is not null)
        {
            db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.DownloadSourceOrder, Value = instanceDefault });
        }

        db.SaveChanges();
        _mirror = mapping.Id;
        db.ChapterSourceLinks.AddRange(
            new ChapterSourceLink { ChapterId = _web, SourceMappingId = _mirror, SourceChapterId = "web1" },
            new ChapterSourceLink { ChapterId = _scan, SourceMappingId = _mirror, SourceChapterId = "scan2" });
        db.SaveChanges();
    }

    private void Measure(int mappingId, int width, int[] chapters, int daysAgo = 0)
    {
        using var db = _world.Db.NewContext();
        foreach (var chapter in chapters)
        {
            db.SourceQualitySamples.Add(new SourceQualitySample
            {
                SourceMappingId = mappingId, SeriesId = _world.SeriesId, ChapterId = chapter, PageCount = 20,
                MedianWidth = width, MedianHeight = width * 3 / 2, SizeBytes = (long)(1.5 * width * width * 1.5 / 8) * 20,
                ImageFormat = "jpg", MeasuredAtUtc = DateTime.UtcNow.AddDays(-daysAgo)
            });
        }

        db.SaveChanges();
    }

    private async Task<int[]> OrderAsync(int chapterId, params string[] held)
    {
        using var db = _world.Db.NewContext();
        var order = await Sources.Resolver(_world.Registry, _world.Availability)
            .CandidateOrderAsync(db, _world.SeriesId, [_web, _scan], held.ToHashSet(), CancellationToken.None);
        return [.. order.For(chapterId).Select(m => m.Id)];
    }

    private int Agg => _world.AggMappingId;
    private int Official => _world.OfficialMappingId;

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "manual")]
    [InlineData(null, "quality")]
    [InlineData(SourceOrderMode.Quality, null)]
    public async Task An_unmeasured_web_release_goes_first_for_its_own_chapter_only(SourceOrderMode? seriesMode, string? instanceDefault)
    {
        Seed(seriesMode, instanceDefault);
        Measure(Agg, 900, [_web, _scan]);

        Assert.Equal(_mirror, (await OrderAsync(_web))[0]);
        Assert.Equal(Agg, (await OrderAsync(_scan))[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("quality")]
    public async Task A_series_set_to_manual_keeps_its_order(string? instanceDefault)
    {
        Seed(SourceOrderMode.Manual, instanceDefault);

        Assert.Equal([Agg, Official, _mirror], await OrderAsync(_web));
    }

    [Theory]
    [InlineData(1600, 0, false)]
    [InlineData(700, 0, true)]
    // Past SourceQualityEstimate.MaxAge, so it no longer says how the source measures.
    [InlineData(1600, 90, true)]
    public async Task It_gives_way_only_to_a_source_that_reliably_measures_better(int width, int daysAgo, bool first)
    {
        Seed();
        Measure(_mirror, 800, [_web]);
        Measure(Agg, width, [_web, _scan], daysAgo);

        Assert.Equal(first ? _mirror : Agg, (await OrderAsync(_web))[0]);
    }

    [Fact]
    public async Task The_mirrors_scans_do_not_count_as_measurements_of_its_web_release()
    {
        Seed();
        Measure(_mirror, 500, [_scan]);
        Measure(Agg, 900, [_web, _scan]);

        Assert.Equal(_mirror, (await OrderAsync(_web))[0]);
    }

    [Fact]
    public async Task A_better_measured_copy_the_profile_would_replace_with_it_does_not_hold_it_back()
    {
        // Official above Aggregator whatever the score: agg's copy would be swapped for the web one.
        Seed(profile: p =>
        {
            p.Tiers = [];
            UpgradeProfileDefaults.Normalise(p);
        });
        Measure(_mirror, 800, [_web]);
        Measure(Agg, 1600, [_web, _scan]);

        Assert.Equal(_mirror, (await OrderAsync(_web))[0]);
    }

    [Fact]
    public async Task A_profile_that_rules_the_official_tier_out_gives_it_no_preference()
    {
        Seed(profile: p => p.Tiers = [.. p.Tiers.Select(t => t.Tier == QualityTier.Official ? t with { Allowed = false } : t)]);

        Assert.Equal(Agg, (await OrderAsync(_web))[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("quality")]
    public async Task A_mirror_that_keeps_failing_gets_no_preference(string? instanceDefault)
    {
        Seed(instanceDefault: instanceDefault);
        using (var db = _world.Db.NewContext())
        {
            for (var i = 0; i < SourceReliability.MinFailures; i++)
            {
                db.SourceFailures.Add(new SourceFailure
                {
                    SeriesId = _world.SeriesId, SourceMappingId = _mirror, ErrorKey = "error.download.sourceError",
                    OccurredAtUtc = DateTime.UtcNow
                });
            }

            db.SaveChanges();
        }

        Assert.Equal([Agg, Official, _mirror], await OrderAsync(_web));
    }

    [Fact]
    public async Task A_held_source_goes_last_and_does_not_hold_the_web_release_back()
    {
        Seed();
        Measure(_mirror, 800, [_web]);
        Measure(Agg, 1600, [_web, _scan]);

        Assert.Equal([_mirror, Official, Agg], await OrderAsync(_web, UpgradeWorld.Agg));
        Assert.Equal([Agg, Official, _mirror], await OrderAsync(_web, Mirror));
    }

    [Fact]
    public async Task Resolving_follows_the_order_unless_a_source_was_picked()
    {
        Seed();
        var resolver = Sources.Resolver(_world.Registry, _world.Availability);
        using var db = _world.Db.NewContext();
        var chapter = db.Chapters.Single(c => c.Id == _web);

        Assert.Equal(_mirror, (await resolver.ResolveAsync(db, chapter, null, CancellationToken.None)).Mapping.Id);
        Assert.Equal(Agg, (await resolver.ResolveAsync(db, chapter, Agg, CancellationToken.None, onlyPreferred: true)).Mapping.Id);
        Assert.Equal(Agg, (await resolver.ResolveAsync(db, chapter, null, CancellationToken.None, [_mirror])).Mapping.Id);
    }

    private int Queue(int chapterId, int? mappingId, string? sourceChapterId, QueueStatus status = QueueStatus.Queued,
        string? errorKey = null)
    {
        using var db = _world.Db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = mappingId, SourceChapterId = sourceChapterId,
            Protocol = AcquisitionProtocol.Scraper, Status = status, ErrorKey = errorKey, QueuedAt = DateTime.UtcNow
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    [Fact]
    public async Task A_failover_tries_the_web_release_next_and_stores_it_as_official()
    {
        Seed();
        _world.AggPages = _ => throw new HttpRequestException("gone", null, HttpStatusCode.NotFound);

        await _world.ProcessAsync(Queue(_web, Agg, "a1"));

        using var db = _world.Db.NewContext();
        var file = db.Chapters.Include(c => c.ChapterFile).Single(c => c.Id == _web).ChapterFile!;
        Assert.Equal((Mirror, "web1", QualityTier.Official), (file.SourceName, file.SourceChapterId, file.Tier));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Pages_cached_from_an_earlier_upload_are_not_packaged_with_a_newer_one(int cachedDay, bool kept)
    {
        Seed();
        using (var db = _world.Db.NewContext())
        {
            db.ChapterSourceLinks.Single(l => l.ChapterId == _web && l.SourceMappingId == _mirror).ReleaseDate =
                new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            db.SaveChanges();
        }

        var id = Queue(_web, _mirror, "web1");
        var cache = Path.Combine(_world.Paths.DownloadCacheDir, id.ToString());
        PageCacheManifest.Prepare(cache, PageCacheManifest.Key(_mirror, $"web1@2026010{cachedDay}1000", 2));
        File.WriteAllBytes(Path.Combine(cache, "000.png"), TestQuality.Png(80, 30));

        await _world.ProcessAsync(id);

        using var check = _world.Db.NewContext();
        var path = Path.Combine(_world.Library, check.ChapterFiles.Single().RelativePath);
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        var first = archive.Entries.Where(e => e.Name.EndsWith(".png", StringComparison.Ordinal)).OrderBy(e => e.Name).First();
        Assert.Equal(kept ? TestQuality.Png(80, 30).Length : TestQuality.Png(40, 30).Length, first.Length);
    }

    [Fact]
    public async Task The_mirrors_scan_is_stored_under_the_sources_own_tier()
    {
        Seed();

        await _world.ProcessAsync(Queue(_scan, _mirror, "scan2"));

        using var db = _world.Db.NewContext();
        Assert.Equal(QualityTier.Aggregator, db.ChapterFiles.Single().Tier);
    }

    [Fact]
    public async Task A_row_only_held_sources_can_serve_waits_on_the_web_release()
    {
        Seed();
        foreach (var name in new[] { UpgradeWorld.Agg, UpgradeWorld.Official, Mirror })
        {
            _world.Queue.EnterRateLimitCooldown(name, TimeSpan.FromMinutes(10));
        }

        var id = Queue(_web, null, null);

        Assert.Equal(DownloadOutcome.RateLimited, await _world.ProcessAsync(id));
        using var db = _world.Db.NewContext();
        Assert.Equal(_mirror, db.DownloadQueue.Single(q => q.Id == id).SourceMappingId);
    }

    [Fact]
    public async Task A_retry_leaves_a_source_the_web_release_now_outranks()
    {
        Seed();
        var web = Queue(_web, Agg, "a1", QueueStatus.Failed, "error.download.noPages");
        var scan = Queue(_scan, Agg, "a2", QueueStatus.Failed, "error.download.noPages");
        using var db = _world.Db.NewContext();
        var items = db.DownloadQueue.ToList();

        await _world.Queue.ReleaseOutrankedSourcesAsync(db, items, CancellationToken.None);

        Assert.Null(items.Single(q => q.Id == web).SourceMappingId);
        Assert.Equal(Agg, items.Single(q => q.Id == scan).SourceMappingId);
    }

    [Fact]
    public async Task An_upgrade_scan_offers_the_web_release_as_official_and_a_scan_as_what_it_is()
    {
        Seed(profile: p =>
        {
            p.Tiers = [];
            UpgradeProfileDefaults.Normalise(p);
        });
        using (var db = _world.Db.NewContext())
        {
            db.ChapterSourceLinks.RemoveRange(db.ChapterSourceLinks.Where(l => l.SourceMappingId == Official));
            foreach (var chapter in db.Chapters.ToList())
            {
                chapter.ChapterFile = new ChapterFile
                {
                    SeriesId = _world.SeriesId, RelativePath = $"Series/{chapter.Number}.cbz", SourceName = UpgradeWorld.Agg,
                    SourceChapterId = $"a{chapter.Number}", Tier = QualityTier.Scanlator, PageCount = 2, MedianWidth = 40,
                    MedianHeight = 30, ImageFormat = "png", Size = 1000, DateAdded = DateTime.UtcNow.AddDays(-30),
                    MeasuredAtUtc = DateTime.UtcNow.AddDays(-30)
                };
            }

            db.SaveChanges();
        }

        using var context = _world.Db.NewContext();
        using var batches = _world.Batches();
        await _world.Scanner(context, batches).ScanSeriesAsync(_world.SeriesId, CancellationToken.None);

        using var check = _world.Db.NewContext();
        var queued = Assert.Single(check.DownloadQueue);
        Assert.Equal((_web, _mirror), (queued.ChapterId, queued.SourceMappingId));
        Assert.Equal("official", UpgradeInfo.Parse(queued.UpgradeInfoJson)!.Predicted.Tier);
    }

    [Theory]
    [InlineData(QualityTier.Official, true)]
    [InlineData(QualityTier.Volume, false)]
    public void A_digital_volume_replaces_a_web_single_and_never_the_other_way(QualityTier current, bool replaced)
    {
        var profile = new UpgradeProfile { UpgradesEnabled = true, Cutoff = QualityTier.Volume };
        UpgradeProfileDefaults.Normalise(profile);
        var candidate = current == QualityTier.Official ? QualityTier.Volume : QualityTier.Official;

        Assert.Equal(replaced, QualityScorer.IsUnmeasuredUpgrade(
            profile, new QualityScore(current, 0, []), trusted: false, new QualityScore(candidate, 0, [])));
    }
}
