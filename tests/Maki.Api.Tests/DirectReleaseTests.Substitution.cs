using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>Volumes taken in place of the chapters somebody asked for (<see cref="VolumeSubstitution"/>).</summary>
public sealed partial class DirectReleaseTests
{
    private void TakeVolumes() => _world.Settings.Set(SettingKeys.DownloadsVolumeSubstitution, "true");

    private int[] ChapterIds(params int[] numbers)
    {
        using var db = _world.Db.NewContext();
        return [.. numbers.Select(n => db.Chapters.Single(c => c.Number == n).Id)];
    }

    /// <summary>What a request for these chapters would queue: "v1[1,2,3]" for a volume, "4,5" for a run of chapters.</summary>
    private async Task<string> PlanAsync(params int[] numbers)
    {
        using var db = _world.Db.NewContext();
        var steps = await Substitution(db).PlanAsync(_world.SeriesId, ChapterIds(numbers), CancellationToken.None);
        var numberOf = db.Chapters.ToDictionary(c => c.Id, c => c.Number);
        return string.Join(" ", steps.Select(s =>
        {
            var chapters = string.Join(",", s.ChapterIds.Select(id => numberOf[id]?.ToString("0.#")));
            return s.Volume is { } volume ? $"v{volume.Direct!.VolumeStart}[{chapters}]" : chapters;
        }));
    }

    private async Task<RequestedDownloads> RequestAsync(int[] numbers, DownloadOrigin origin = DownloadOrigin.Manual)
    {
        using var db = _world.Db.NewContext();
        return await Substitution(db).QueueAsync(_world.SeriesId, "Kaguya", ChapterIds(numbers), origin, null, CancellationToken.None);
    }

    /// <summary>The numbers of the chapters queued one by one, in queue order.</summary>
    private int[] QueuedChapters()
    {
        using var db = _world.Db.NewContext();
        return [.. db.DownloadQueue.Where(q => q.ChapterId != null).OrderBy(q => q.SortOrder).Select(q => (int)q.Chapter!.Number!)];
    }

    private DownloadQueueItem VolumeRow() => Rows().Single(q => q.Protocol == AcquisitionProtocol.Direct);

    private int[] Owed() => [.. DirectReleaseService.RequestedIn(VolumeRow().ReleaseInfoJson).Order()];

    private void Unlink(int mappingId) => Edit(db => db.ChapterSourceLinks.RemoveRange(db.ChapterSourceLinks.Where(l => l.SourceMappingId == mappingId)));

    // ---- What is taken

    [Fact]
    public async Task The_next_ten_chapters_come_as_volumes_where_there_are_volumes()
    {
        Chapters(12, withFiles: false);
        Volume(1, [1, 2, 3]);
        Volume(2, [4, 5, 6], size: long.MaxValue);
        Volume(3, [7, 8, 9]);
        var next = Enumerable.Range(1, 10).ToArray();
        Assert.Equal("1,2,3,4,5,6,7,8,9,10", await PlanAsync(next));

        TakeVolumes();

        Assert.Equal("v1[1,2,3] 4,5,6 v3[7,8,9] 10", await PlanAsync(next));
        Assert.Equal(new RequestedDownloads(4, 2, null), await RequestAsync(next));
        Assert.Equal([4, 5, 6, 10], QueuedChapters());
        Assert.Equal(
            [AcquisitionProtocol.Direct, AcquisitionProtocol.Scraper, AcquisitionProtocol.Scraper, AcquisitionProtocol.Scraper, AcquisitionProtocol.Direct, AcquisitionProtocol.Scraper],
            Rows().OrderBy(r => r.SortOrder).Select(r => r.Protocol));
        Assert.Single(Rows().Select(r => r.Priority).Distinct());
    }

    /// <summary>A volume can be claimed once it is queued, so somebody waiting for the answer must not get it ahead of chapter 1.</summary>
    [Fact]
    public async Task A_volume_is_queued_once_the_chapters_before_it_are_resolved()
    {
        Chapters(6, withFiles: false);
        Volume(1, [1, 2, 3], size: long.MaxValue);
        Volume(2, [4, 5, 6]);
        TakeVolumes();
        Assert.Equal("1,2,3 v2[4,5,6]", await PlanAsync(1, 2, 3, 4, 5, 6));
        using var listing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var listed = _world.AggListing;
        _world.AggListing = id =>
        {
            listing.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return listed(id);
        };

        var asked = Task.Run(async () =>
        {
            using var db = _world.Db.NewContext();
            return await Substitution(db).QueueAsync(
                _world.SeriesId, "Kaguya", ChapterIds(1, 2, 3, 4, 5, 6), DownloadOrigin.Manual, null, CancellationToken.None, answerFirst: true);
        });
        Assert.True(listing.Wait(TimeSpan.FromSeconds(10)));
        var answeredEarly = await Task.WhenAny(asked, Task.Delay(TimeSpan.FromMilliseconds(500))) == asked;
        release.Set();

        Assert.False(answeredEarly);
        Assert.Equal(new RequestedDownloads(3, 1, null), await asked);
    }

    [Fact]
    public async Task A_volume_that_runs_past_the_request_is_taken_for_the_part_asked_for()
    {
        Chapters(6, withFiles: false);
        Volume(1, [1, 2, 3]);
        Volume(2, [4, 5, 6]);
        TakeVolumes();

        Assert.Equal("v1[1,2,3] v2[4]", await PlanAsync(1, 2, 3, 4));
        Assert.Equal("v1[3,1,2]", await PlanAsync(3, 1, 2));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("unlinked")]
    [InlineData("paused")]
    [InlineData("blocked")]
    [InlineData("tooBig")]
    [InlineData("review")]
    public async Task What_the_user_settled_keeps_volumes_out(string why)
    {
        Chapters(3, withFiles: false);
        var guid = Volume(1, [1, 2, 3]);
        TakeVolumes();
        switch (why)
        {
            case "manual":
                Edit(db => db.Series.Single().SourceOrderMode = SourceOrderMode.Manual);
                break;
            case "unlinked":
                Edit(db => db.SourceMappings.Single(m => m.Id == _mappingId).Enabled = false);
                break;
            case "paused":
                _world.Queue.EnterRateLimitCooldown(FakeArchiveSource.SourceName, TimeSpan.FromHours(1));
                break;
            case "blocked":
                await BlockAsync(guid, true);
                break;
            case "tooBig":
                _world.Settings.Set(SettingKeys.UpgradesTorrentAutoGrabMaxBytes, "999");
                break;
            case "review":
                Edit(db =>
                {
                    var file = new HealthFile { SeriesId = _world.SeriesId, RootFolderId = db.RootFolders.First().Id, RelativePath = "Kaguya/x.cbz" };
                    db.HealthFiles.Add(file);
                    db.SaveChanges();
                    db.HealthOperations.Add(new HealthOperation { FileId = file.Id, Status = "review" });
                });
                break;
        }

        Assert.Equal("1,2,3", await PlanAsync(1, 2, 3));
    }

    [Fact]
    public async Task A_default_of_manual_order_does_not_keep_volumes_out()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        _world.Db.SetConfig((SettingKeys.DownloadSourceOrder, "manual"));

        Assert.Equal("v1[1,2,3]", await PlanAsync(1, 2, 3));
    }

    [Theory]
    [InlineData("Kaguya v01-03 (Digital) (1r0n)", 1, 3)]
    [InlineData("Kaguya Omnibus v01 (Digital) (1r0n)", 1, 1)]
    [InlineData("Kaguya (3-in-1 Edition) v01 (Digital) (1r0n)", 1, 1)]
    public async Task Several_volumes_in_one_are_never_taken_unasked(string name, int from, int through)
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3], name: name);
        Edit(db =>
        {
            var release = db.SourceReleases.Single();
            (release.VolumeStart, release.VolumeEnd, release.Contents) = (from, through, ReleaseContentState.FromPages);
        });
        TakeVolumes();

        Assert.Equal("1,2,3", await PlanAsync(1, 2, 3));
    }

    [Fact]
    public async Task Only_a_volume_known_to_hold_the_chapters_is_taken()
    {
        Chapters(6, withFiles: false);
        Volume(1, [], inside: []);
        Volume(2, [4, 5, 6]);
        Edit(db => db.SourceReleases.Single(r => r.VolumeStart == 2).ContentsReadAt = null);
        Edit(db => db.SourceReleases.Single(r => r.VolumeStart == 2).Contents = ReleaseContentState.Unread);
        TakeVolumes();

        Assert.Equal("1,2,3,4,5,6", await PlanAsync(1, 2, 3, 4, 5, 6));
    }

    /// <summary>A volume nobody has looked inside yet.</summary>
    private void UnreadVolume(int volume, int[] chapters, string group = "1r0n")
    {
        Volume(volume, chapters, group);
        Edit(db =>
        {
            var release = db.SourceReleases.OrderByDescending(r => r.Id).First();
            release.ForgetContents();
            release.Contents = ReleaseContentState.Unread;
        });
        _source.Pages = path => _archives[path];
    }

    private int[] VolumesAsked() => [.. _source.Asked.Select(p => int.Parse(p.Split(" v")[1][..2]))];

    [Fact]
    public async Task Volumes_nobody_read_yet_are_read_for_the_request()
    {
        Chapters(9, withFiles: false);
        UnreadVolume(1, [1, 2, 3]);
        UnreadVolume(2, [4, 5, 6]);
        UnreadVolume(3, [7, 8, 9]);
        Assert.Equal("1,2,3", await PlanAsync(1, 2, 3));
        Assert.Empty(_source.Asked);
        TakeVolumes();

        Assert.Equal("v1[1,2,3] v2[4,5]", await PlanAsync(1, 2, 3, 4, 5));
        Assert.Equal([1, 2, 3], VolumesAsked());

        Assert.Equal("v1[1,2,3] v2[4,5]", await PlanAsync(1, 2, 3, 4, 5));
        Assert.Equal(3, _source.Asked.Count);
    }

    [Fact]
    public async Task Only_volumes_that_could_hold_the_chapters_are_read()
    {
        Chapters(9, withFiles: false);
        for (var volume = 1; volume <= 3; volume++)
        {
            int[] chapters = [volume * 3 - 2, volume * 3 - 1, volume * 3];
            Volume(volume, chapters, group: "web");
            UnreadVolume(volume, chapters);
        }

        TakeVolumes();
        await PlanAsync(4, 5);

        Assert.Equal([2], VolumesAsked());
    }

    [Fact]
    public async Task A_request_reads_no_more_than_a_few_volumes()
    {
        Chapters(24, withFiles: false);
        for (var volume = 1; volume <= 8; volume++)
        {
            UnreadVolume(volume, [volume * 3 - 2, volume * 3 - 1, volume * 3]);
        }

        TakeVolumes();
        await PlanAsync([.. Enumerable.Range(1, 24)]);

        Assert.Equal([1, 2, 3, 4, 5], VolumesAsked());
    }

    [Theory]
    [InlineData("slow")]
    [InlineData("down")]
    public async Task A_site_that_does_not_answer_costs_the_request_nothing_but_the_volume(string site)
    {
        Chapters(3, withFiles: false);
        UnreadVolume(1, [1, 2, 3]);
        TakeVolumes();
        _readFor = TimeSpan.FromMilliseconds(100);
        _source.WhileReading = () =>
        {
            if (site == "down")
            {
                throw new HttpRequestException("down");
            }

            Thread.Sleep(300);
        };

        Assert.Equal(new RequestedDownloads(3, 0, null), await RequestAsync([1, 2, 3]));
    }

    [Fact]
    public async Task A_volume_in_another_language_is_not_taken()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3], language: "ja");
        TakeVolumes();

        Assert.Equal("1,2,3", await PlanAsync(1, 2, 3));
    }

    [Theory]
    [InlineData("volume first", true)]
    [InlineData("official first", false)]
    [InlineData("volume not allowed", false)]
    public async Task It_has_to_beat_the_tier_their_own_source_gives(string profile, bool taken)
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        Unlink(_world.AggMappingId);
        TakeVolumes();
        Edit(db =>
        {
            var row = db.UpgradeProfiles.Single(p => p.Id == _world.ProfileId);
            var first = profile == "official first" ? QualityTier.Official : QualityTier.Volume;
            row.Tiers = [.. row.Tiers.OrderByDescending(t => t.Tier == first)
                .Select(t => t.Tier == QualityTier.Volume ? t with { Allowed = profile != "volume not allowed" } : t)];
        });

        Assert.Equal(taken ? "v1[1,2,3]" : "1,2,3", await PlanAsync(1, 2, 3));
    }

    [Fact]
    public async Task Chapters_no_source_lists_come_from_the_volume()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        Unlink(_world.AggMappingId);
        Unlink(_world.OfficialMappingId);
        TakeVolumes();

        Assert.Equal("v1[1,2,3]", await PlanAsync(1, 2, 3));
    }

    [Fact]
    public async Task A_wanted_volume_entry_and_its_chapters_are_fetched_once()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        Edit(db => db.Chapters.Add(new Chapter { SeriesId = _world.SeriesId, Volume = 1, Wanted = true }));
        TakeVolumes();
        using var db = _world.Db.NewContext();
        var all = db.Chapters.OrderBy(c => c.Id).Select(c => c.Id).ToList();

        var step = Assert.Single(await Substitution(db).PlanAsync(_world.SeriesId, all, CancellationToken.None));

        Assert.Equal((1, 4), (step.Volume!.Direct!.VolumeStart, step.ChapterIds.Count));
    }

    [Fact]
    public async Task Of_two_uploads_of_a_volume_one_is_taken()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2], group: "other");
        Volume(1, [1, 2, 3]);
        TakeVolumes();

        Assert.Equal("v1[1,2,3]", await PlanAsync(1, 2, 3));
    }

    [Fact]
    public async Task A_volume_is_not_taken_beside_one_that_is_already_on_its_way()
    {
        Chapters(6, withFiles: false);
        await GrabAsync(Volume(1, [1, 2, 3]));
        Volume(1, [1, 2, 3], group: "other");
        Volume(2, [4, 5, 6]);
        TakeVolumes();

        Assert.Equal("1,2,3 v2[4,5,6]", await PlanAsync(1, 2, 3, 4, 5, 6));
    }

    [Theory]
    [InlineData(QueueStatus.Cancelled)]
    [InlineData(QueueStatus.Failed)]
    [InlineData(QueueStatus.Completed)]
    public async Task An_upload_is_tried_once(QueueStatus ended)
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db => db.DownloadQueue.Single().Status = ended);

        Assert.Equal("1,2,3", await PlanAsync(1, 2, 3));

        // Another upload in its place is another release.
        Edit(db => db.SourceReleases.Single().SizeBytes = 2000);
        Assert.Equal("v1[1,2,3]", await PlanAsync(1, 2, 3));
    }

    // ---- What it covers

    [Fact]
    public async Task A_chapter_a_volume_is_bringing_is_not_queued_again()
    {
        Chapters(4, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Assert.Equal([.. ChapterIds(1, 2, 3)], Owed());

        await RequestAsync([1, 2, 3, 4]);
        Assert.Null(await _world.Queue.EnqueueChapterAsync(ChapterIds(1)[0]));
        await _world.Queue.EnqueueChaptersAsync(ChapterIds(1, 2), DownloadOrigin.MonitorRefresh, null);
        Assert.Equal([4], QueuedChapters());

        // One source's copy of it was asked for.
        Assert.NotNull(await _world.Queue.EnqueueChapterAsync(ChapterIds(2)[0], preferMappingId: _world.AggMappingId));
        Assert.Equal([4, 2], QueuedChapters());
    }

    [Fact]
    public async Task Asking_for_the_rest_of_a_volume_on_its_way_waits_for_it()
    {
        Chapters(4, withFiles: false);
        Volume(1, [1, 2, 3], inside: [1, 2], name: "Kaguya v01 c001-003 (Digital) (1r0n)");
        TakeVolumes();
        await RequestAsync([1]);
        Assert.Equal(ChapterIds(1), Owed());

        Assert.Equal(new RequestedDownloads(1, 0, null), await RequestAsync([1, 2, 3, 4]));
        Assert.Equal([4], QueuedChapters());
        Assert.Equal(ChapterIds(1, 2, 3), Owed());

        // What it did not bring after all falls back, whoever asked for it.
        await ProcessAsync(VolumeRow().Id);
        Assert.Equal([4, 3], QueuedChapters());
    }

    [Fact]
    public async Task Chapters_that_join_while_it_downloads_fall_back_like_the_rest()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3], inside: [1, 2], name: "Kaguya v01 c001-003 (Digital) (1r0n)");
        TakeVolumes();
        await RequestAsync([1]);
        var works = _source.OnDownload;
        _source.OnDownload = async (path, target, ct) =>
        {
            Assert.Equal(new RequestedDownloads(0, 0, null), await RequestAsync([1, 2, 3]));
            await works(path, target, ct);
        };

        await ProcessAsync(VolumeRow().Id);

        Assert.Equal(QueueStatus.Completed, VolumeRow().Status);
        Assert.Equal([3], QueuedChapters());
    }

    [Fact]
    public async Task A_volume_another_request_took_since_the_plan_is_joined()
    {
        Chapters(3, withFiles: false);
        UnreadVolume(1, [1, 2, 3]);
        TakeVolumes();
        ReleaseDto release;
        using (var db = _world.Db.NewContext())
        {
            release = Assert.Single(await Direct(db).ListAsync(_world.SeriesId, CancellationToken.None));
        }

        // The other request lands while this one reads the volume, after it looked at what is on its way.
        _source.WhileReading = () =>
        {
            using var db = _world.Db.NewContext();
            Releases(db).GrabForChaptersAsync(_world.SeriesId, release, ChapterIds(1), DownloadOrigin.Manual, null,
                QueuePriority.Low, CancellationToken.None).GetAwaiter().GetResult();
        };

        Assert.Equal(new RequestedDownloads(0, 0, null), await RequestAsync([2, 3]));

        Assert.Empty(QueuedChapters());
        Assert.Equal(ChapterIds(1, 2, 3), Owed());
    }

    [Fact]
    public async Task What_was_queued_since_the_plan_is_left_to_that_download()
    {
        Chapters(3, withFiles: false);
        var release = await FindAsync(Volume(1, [1, 2, 3]));
        TakeVolumes();
        await _world.Queue.EnqueueChaptersAsync(ChapterIds(1, 2), DownloadOrigin.Manual, null);
        Edit(db => db.DownloadQueue.ExecuteUpdate(s => s.SetProperty(q => q.Status, QueueStatus.Downloading)));

        using var db = _world.Db.NewContext();
        Task<DownloadQueueItem> Grab(params int[] numbers) => Releases(db).GrabForChaptersAsync(
            _world.SeriesId, release, ChapterIds(numbers), DownloadOrigin.Manual, null, QueuePriority.Low, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<ReleaseRefusedException>(() => Grab(1, 2));
        Assert.Equal(ReleaseRefusedException.AlreadyQueued, refused.Key);

        await Grab(1, 2, 3);
        Assert.Equal(ChapterIds(3), Owed());
    }

    [Fact]
    public async Task Asking_again_queues_nothing_twice()
    {
        Chapters(9, withFiles: false);
        Volume(1, [1, 2, 3]);
        Volume(2, [4, 5, 6]);
        TakeVolumes();
        var next = Enumerable.Range(1, 9).ToArray();

        Assert.Equal(new RequestedDownloads(3, 2, null), await RequestAsync(next));
        Edit(db => db.DownloadQueue.Where(q => q.ChapterId != null).ExecuteUpdate(s => s.SetProperty(q => q.Status, QueueStatus.Downloading)));

        Assert.Equal(new RequestedDownloads(0, 0, null), await RequestAsync(next, DownloadOrigin.SmartDownload));
        Assert.Equal(new RequestedDownloads(0, 0, null), await RequestAsync(next));
    }

    [Fact]
    public async Task Smart_waits_for_a_volume_as_it_does_for_chapters()
    {
        Chapters(6, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3], DownloadOrigin.SmartDownload);

        async Task<(bool Pending, int BackingOff)> StateAsync()
        {
            using var db = _world.Db.NewContext();
            var chapters = db.Chapters.AsNoTracking().ToList();
            return (await SmartDownloadJob.PreviousBatchPendingAsync(db, chapters, 5, DateTime.UtcNow, CancellationToken.None),
                (await SmartDownloadJob.BackingOffAsync(db, chapters, 5, DateTime.UtcNow, CancellationToken.None)).Count);
        }

        Assert.Equal((true, 0), await StateAsync());

        Edit(db =>
        {
            var row = db.DownloadQueue.Single();
            (row.Status, row.RetryCount, row.NextAttempt) = (QueueStatus.Failed, 1, DateTime.UtcNow.AddMinutes(5));
        });
        Assert.Equal((true, 3), await StateAsync());

        Edit(db => db.DownloadQueue.Single().Status = QueueStatus.Cancelled);
        Assert.Equal((false, 0), await StateAsync());
    }

    // ---- Import

    [Fact]
    public async Task The_import_fills_what_is_missing_and_replaces_nothing()
    {
        Chapters(1, withFiles: true, onDisk: true);
        for (var n = 2; n <= 4; n++)
        {
            _world.Chapter(n, withFile: false, wanted: n != 4);
        }

        // 3 was removed on purpose; 4 is not wanted, but comes with the volume like it does with a torrent's.
        Edit(db =>
        {
            var removed = db.Chapters.Single(c => c.Number == 3);
            (removed.FileRemovedAt, removed.Wanted) = (DateTime.UtcNow, false);
        });
        Volume(1, [1, 2, 3, 4]);
        TakeVolumes();
        Assert.Equal(new RequestedDownloads(0, 1, null), await RequestAsync([2]));

        await ProcessAsync(VolumeRow().Id);

        Assert.Equal((QueueStatus.Completed, null), (VolumeRow().Status, VolumeRow().ErrorKey));
        using var db = _world.Db.NewContext();
        var files = db.Chapters.Include(c => c.ChapterFile).OrderBy(c => c.Number).Select(c => c.ChapterFile!.SourceName).ToList();
        Assert.Equal(new string?[] { UpgradeWorld.Agg, Provenance, null, Provenance }, files);
        Assert.Empty(QueuedChapters());
    }

    [Fact]
    public async Task A_volume_that_is_not_what_the_source_showed_asks_nobody()
    {
        Chapters(4, withFiles: false);
        Volume(1, [1, 2, 3], inside: [1, 2, 3, 4]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        var volume = VolumeRow();

        await ProcessAsync(volume.Id);

        Assert.Equal((QueueStatus.Failed, DownloadFailureReason.VolumeContentsDiffer, 0),
            (VolumeRow().Status, VolumeRow().ErrorKey, VolumeRow().RetryCount));
        Assert.False(File.Exists(Staged(volume)));
        Assert.Equal([1, 2, 3], QueuedChapters());
    }

    [Fact]
    public async Task A_volume_entry_does_not_stay_missing_beside_its_volume()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        Edit(db => db.Chapters.Add(new Chapter { SeriesId = _world.SeriesId, Volume = 1, Wanted = true }));
        TakeVolumes();
        await RequestAsync([1, 2, 3]);

        await ProcessAsync(VolumeRow().Id);

        using var db = _world.Db.NewContext();
        Assert.Empty(db.Chapters.Where(c => c.ChapterFileId == null));
    }

    // ---- Fallback

    [Fact]
    public async Task Chapters_the_volume_did_not_bring_are_downloaded_on_their_own()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3], inside: [1, 2], name: "Kaguya v01 c001-003 (Digital) (1r0n)");
        TakeVolumes();
        await RequestAsync([1, 2, 3]);

        await ProcessAsync(VolumeRow().Id);

        Assert.Equal(QueueStatus.Completed, VolumeRow().Status);
        Assert.Equal([3], QueuedChapters());
        Assert.Empty(Owed());
    }

    [Fact]
    public async Task Out_of_tries_its_chapters_go_to_their_own_sources()
    {
        Chapters(5, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        _world.Settings.Set(SettingKeys.DownloadRetryMaxAttempts, "2");
        _source.OnDownload = (_, _, _) => throw new HttpRequestException("down");
        await RequestAsync([1, 2, 3, 4], DownloadOrigin.SmartDownload);
        var volume = VolumeRow();

        await ProcessAsync(volume.Id);
        Assert.Equal([4], QueuedChapters());
        Assert.Equal(3, Owed().Length);

        Edit(db => db.DownloadQueue.Single(q => q.Id == volume.Id).Status = QueueStatus.Queued);
        await ProcessAsync(volume.Id);

        Assert.Equal(QueueStatus.Failed, VolumeRow().Status);
        Assert.Equal([1, 2, 3, 4], QueuedChapters().Order());
        Assert.All(Rows(), r => Assert.Equal((DownloadOrigin.SmartDownload, volume.Priority), (r.Origin, r.Priority)));
        Assert.Empty(Owed());
    }

    [Fact]
    public async Task With_retries_off_the_first_failure_is_the_last()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        _world.Settings.Set(SettingKeys.DownloadRetryEnabled, "false");
        _source.OnDownload = (_, _, _) => throw new HttpRequestException("down");
        await RequestAsync([1, 2, 3]);
        var before = _world.Notifications.Sent.Count;

        await ProcessAsync(VolumeRow().Id);

        Assert.Equal([1, 2, 3], QueuedChapters());
        Assert.Equal(before, _world.Notifications.Sent.Count);
    }

    [Fact]
    public async Task A_volume_that_settled_during_a_crash_is_picked_up_by_the_sweep()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db => (db.DownloadQueue.Single().Status, db.DownloadQueue.Single().ErrorKey) =
            (QueueStatus.Failed, ReleaseRefusedException.DirectGone));

        for (var tick = 0; tick < 2; tick++)
        {
            using var db = _world.Db.NewContext();
            await Substitution(db).FallBackSettledAsync(CancellationToken.None);
        }

        Assert.Equal([1, 2, 3], QueuedChapters());
        Assert.Empty(Owed());
    }

    private async Task SweepAsync()
    {
        using var db = _world.Db.NewContext();
        await Substitution(db).FallBackSettledAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_health_review_only_puts_the_fallback_off()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db =>
        {
            (db.DownloadQueue.Single().Status, db.DownloadQueue.Single().ErrorKey) = (QueueStatus.Failed, ReleaseRefusedException.DirectGone);
            var file = new HealthFile { SeriesId = _world.SeriesId, RootFolderId = db.RootFolders.First().Id, RelativePath = "Kaguya/x.cbz" };
            db.HealthFiles.Add(file);
            db.SaveChanges();
            db.HealthOperations.Add(new HealthOperation { FileId = file.Id, Status = "review" });
        });

        await SweepAsync();
        Assert.Empty(QueuedChapters());
        Assert.Equal(3, Owed().Length);

        Edit(db => db.HealthOperations.RemoveRange(db.HealthOperations));
        await SweepAsync();
        Assert.Equal([1, 2, 3], QueuedChapters());
    }

    [Fact]
    public async Task Grabbed_again_by_hand_the_older_try_waits_for_the_newer_one()
    {
        Chapters(3, withFiles: false);
        var guid = Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db => (db.DownloadQueue.Single().Status, db.DownloadQueue.Single().RetryCount) = (QueueStatus.Failed, 1));
        await SweepAsync();
        Assert.Empty(QueuedChapters());

        var newer = await GrabAsync(guid);
        await SweepAsync();
        Assert.Empty(QueuedChapters());

        // The sweep never tries the older row again, so nothing else would bring its chapters.
        Edit(db => db.DownloadQueue.Single(q => q.Id == newer.Id).Status = QueueStatus.Cancelled);
        await SweepAsync();
        Assert.Equal([1, 2, 3], QueuedChapters());
    }

    [Fact]
    public async Task A_failure_the_sweep_saw_to_first_is_not_announced()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db => (db.DownloadQueue.Single().Status, db.DownloadQueue.Single().ErrorKey) =
            (QueueStatus.Failed, ReleaseRefusedException.DirectGone));
        await SweepAsync();

        using var db = _world.Db.NewContext();
        Assert.True(await Substitution(db).FallBackAsync(VolumeRow().Id, CancellationToken.None));
        Assert.Equal([1, 2, 3], QueuedChapters());
    }

    [Fact]
    public async Task A_cancelled_volume_brings_nothing_in_its_place()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db => db.DownloadQueue.Single().Status = QueueStatus.Cancelled);

        using var db = _world.Db.NewContext();
        await Substitution(db).FallBackSettledAsync(CancellationToken.None);

        Assert.Empty(QueuedChapters());
    }

    [Fact]
    public async Task A_volume_whose_chapters_all_arrived_meanwhile_is_not_retried()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db => (db.DownloadQueue.Single().Status, db.DownloadQueue.Single().RetryCount) = (QueueStatus.Failed, 1));
        await _world.Queue.EnqueueChaptersAsync(ChapterIds(1, 2, 3), DownloadOrigin.Manual, null);
        Edit(db => db.DownloadQueue.Where(q => q.ChapterId != null).ExecuteUpdate(s => s.SetProperty(q => q.Status, QueueStatus.Downloading)));

        await _world.Queue.RequeueEligibleFailuresAsync(5, CancellationToken.None);

        Assert.Equal(QueueStatus.Failed, VolumeRow().Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_volume_counts_as_its_chapters_in_the_summary(bool joined)
    {
        Chapters(4, withFiles: false);
        Volume(1, [1, 2, 3], inside: [1, 2], name: "Kaguya v01 c001-003 (Digital) (1r0n)");
        TakeVolumes();
        await RequestAsync(joined ? [1, 4] : [1, 2, 3, 4]);
        if (joined)
        {
            await RequestAsync([2, 3]);
        }

        var sent = _world.Notifications.Sent.Count;

        await ProcessAsync(VolumeRow().Id);
        Assert.Equal(sent, _world.Notifications.Sent.Count);
        foreach (var row in Rows().Where(r => r.ChapterId is not null))
        {
            await _batches.CompletedAsync(_world.SeriesId, row.Id);
        }

        Assert.Equal(sent + 1, _world.Notifications.Sent.Count);
        Assert.Contains("4", _world.Notifications.Sent[^1].Message.Body);
    }

    // ---- What the pages are told

    /// <summary>The chapters each update of the volume's row named, in the order they were sent.</summary>
    private List<int[]> Announced(int rowId) =>
        [.. _hub.Sent.OfType<QueueItemDto>().Where(q => q.Id == rowId).Select(q => q.CoveredChapterIds?.Order().ToArray() ?? [])];

    [Fact]
    public async Task The_series_queue_names_every_chapter_a_volume_brings()
    {
        Chapters(4, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3, 4]);
        var volume = VolumeRow().Id;

        async Task<List<QueueChapterStateDto>> RowsShownAsync()
        {
            using var db = _world.Db.NewContext();
            return Assert.IsType<List<QueueChapterStateDto>>(
                Assert.IsType<OkObjectResult>(await QueueController(db).SeriesChapters(_world.SeriesId, CancellationToken.None)).Value);
        }

        var shown = await RowsShownAsync();
        Assert.Equal(ChapterIds(1, 2, 3, 4), shown.Select(r => r.ChapterId).Order());
        Assert.Equal(ChapterIds(1, 2, 3), shown.Where(r => r.Id == volume).Select(r => r.ChapterId).Order());

        Edit(db => db.DownloadQueue.Single(q => q.Id == volume).Status = QueueStatus.Cancelled);
        Assert.Equal(ChapterIds(4), (await RowsShownAsync()).Select(r => r.ChapterId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_names_the_chapters_that_joined_while_it_downloads(bool taken)
    {
        Chapters(3, withFiles: false);
        var guid = Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1]);
        var works = _source.OnDownload;
        _source.OnDownload = async (path, target, ct) =>
        {
            if (taken)
            {
                await RequestAsync([1, 2, 3]);
            }

            await works(path, target, ct);
        };

        await ProcessAsync(VolumeRow().Id);

        Assert.Equal(ChapterIds(1), Announced(VolumeRow().Id)[0]);
        Assert.Equal(taken ? ChapterIds(1, 2, 3) : ChapterIds(1), Announced(VolumeRow().Id)[^1]);
    }

    [Fact]
    public async Task Chapters_joining_a_volume_that_waits_are_announced_at_once()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1]);
        Assert.Empty(Announced(VolumeRow().Id));

        await RequestAsync([1, 2, 3]);
        Assert.Equal(ChapterIds(1, 2, 3), Assert.Single(Announced(VolumeRow().Id)));

        await RequestAsync([1, 2, 3]);
        Assert.Single(Announced(VolumeRow().Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fallback_the_sweep_makes_is_announced(bool mapped)
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        await RequestAsync([1, 2, 3]);
        Edit(db =>
        {
            (db.DownloadQueue.Single().Status, db.DownloadQueue.Single().ErrorKey) = (QueueStatus.Failed, ReleaseRefusedException.DirectGone);
            foreach (var mapping in db.SourceMappings)
            {
                mapping.Enabled = mapped;
            }
        });

        await SweepAsync();

        // With no source left nothing is queued, and the row no longer stands for anything either way.
        Assert.Equal(mapped ? [1, 2, 3] : [], QueuedChapters());
        Assert.Empty(Assert.Single(Announced(VolumeRow().Id)));
    }

    [Fact]
    public async Task Once_its_chapters_go_their_own_way_an_update_says_so()
    {
        Chapters(3, withFiles: false);
        Volume(1, [1, 2, 3]);
        TakeVolumes();
        _world.Settings.Set(SettingKeys.DownloadRetryEnabled, "false");
        _source.OnDownload = (_, _, _) => throw new HttpRequestException("down");
        await RequestAsync([1, 2, 3]);

        await ProcessAsync(VolumeRow().Id);

        Assert.Equal(ChapterIds(1, 2, 3), Announced(VolumeRow().Id)[0]);
        Assert.Empty(Announced(VolumeRow().Id)[^1]);
    }
}
