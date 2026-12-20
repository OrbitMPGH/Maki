namespace Maki.Api.Tests;
public class UpgradeRevertServiceTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    private readonly int _fileId;
    private readonly string _path;
    private readonly byte[] _original;
    private readonly int _historyId;
    private readonly byte[] _upgraded;
    public UpgradeRevertServiceTests() {
        _world.Seed(minWidth: 150);
        var (chapterId, fileId) = _world.Chapter(1, onDisk: true, pages: 4, width: 80, file: f => { f.ReleaseName = "[Group] Series 001"; f.ReleaseHash = "abc123"; f.UpscaleFactor = UpscaleDetector.Upscaled; f.UpscaleCheckedAtUtc = DateTime.UtcNow; });
        _fileId = fileId!.Value;
        _path = Combine(_world.Library, "Series", "Series 001.cbz");
        _original = File.ReadAllBytes(_path);
        _world.OfficialPages = UpgradeWorld.InlinePages(4, 160);
        _world.ProcessAsync(_world.QueueUpgrade(chapterId, _fileId)).GetAwaiter().GetResult();
        _upgraded = File.ReadAllBytes(_path);
        using var db = _world.Db.NewContext();
        _historyId = db.UpgradeHistory.Single().Id;
    }
    public void Dispose() => _world.Dispose();
    private async Task<UpgradeRevertError> RevertAsync() { using var db = _world.Db.NewContext(); var (_, error) = await new UpgradeRevertService(db, _world.Archives, NullLogger<UpgradeRevertService>.Instance).RevertAsync(_historyId, null, default); return error; }
    [Fact] public async Task Round_trip_restores_the_bytes_and_the_columns() {
        NotEqual(_original, _upgraded);
        await _world.Archives.GetAsync(_fileId, _upgraded.Length, _path);
        var loads = _world.Archives.Loads;
        Equal(UpgradeRevertError.None, await RevertAsync());
        Equal(_original, File.ReadAllBytes(_path));
        await _world.Archives.GetAsync(_fileId, _upgraded.Length, _path);
        Equal(loads + 1, _world.Archives.Loads);
        using var db = _world.Db.NewContext();
        var file = db.ChapterFiles.Single(f => f.Id == _fileId);
        Equal(QualityTier.Aggregator, file.Tier);
        Equal(UpgradeWorld.Agg, file.SourceName);
        Equal("a1", file.SourceChapterId);
        Equal(80, file.MedianWidth);
        Equal(4, file.PageCount);
        Equal(_original.Length, file.Size);
        NotNull(file.ReplacedAtUtc);
        Equal("[Group] Series 001", file.ReleaseName);
        Equal("abc123", file.ReleaseHash);
        Equal(UpscaleDetector.Upscaled, file.UpscaleFactor);
        NotNull(file.UpscaleCheckedAtUtc);
        var history = db.UpgradeHistory.Single();
        NotNull(history.RevertedAtUtc);
        Equal($".maki-trash/{_world.SeriesId}/{_fileId}-reverted-Series 001.cbz", history.TrashPath);
        Equal(_upgraded.Length, history.TrashBytes);
        Equal(_upgraded, File.ReadAllBytes(Combine(_world.Library, history.TrashPath!)));
        var attempt = db.UpgradeAttempts.Single(a => a.SourceChapterId == "o1");
        Equal(UpgradeReasons.RevertedByUser, attempt.Reason);
        Equal(_world.OfficialMappingId, attempt.SourceMappingId);
    }
    [Fact] public void The_upgrade_clears_the_release_and_keeps_it_in_the_before_snapshot() {
        using var db = _world.Db.NewContext();
        var file = db.ChapterFiles.Single(f => f.Id == _fileId);
        Null(file.ReleaseName);
        Null(file.ReleaseHash);
        var before = QualitySnapshot.Parse(db.UpgradeHistory.Single().BeforeJson)!;
        Equal("[Group] Series 001", before.ReleaseName);
        Equal("abc123", before.ReleaseHash);
        Equal(UpscaleDetector.Upscaled, before.UpscaleFactor);
    }
    [Fact] public async Task Only_the_newest_standing_upgrade_of_a_file_can_be_reverted() {
        int newer;
        using (var db = _world.Db.NewContext()) {
            var first = db.UpgradeHistory.Single();
            var row = new UpgradeHistory { SeriesId = first.SeriesId, ChapterId = first.ChapterId, ChapterFileId = first.ChapterFileId, ProfileId = first.ProfileId, ProfileVersion = 1, BeforeJson = first.AfterJson, AfterJson = first.AfterJson, TrashPath = first.TrashPath, TrashBytes = first.TrashBytes, CreatedAtUtc = DateTime.UtcNow };
            db.UpgradeHistory.Add(row);
            db.SaveChanges();
            newer = row.Id;
        }
        Equal(UpgradeRevertError.NotLatest, await RevertAsync());
        Equal(_upgraded, File.ReadAllBytes(_path));
        _world.Db.Do(db => db.UpgradeHistory.Single(h => h.Id == newer).RevertedAtUtc = DateTime.UtcNow);
        Equal(UpgradeRevertError.None, await RevertAsync());
    }
    [Fact] public async Task A_cancel_after_the_first_move_still_leaves_the_rows_matching_the_disk() {
        using var cts = new CancellationTokenSource();
        using var db = _world.Db.NewContext();
        var service = new UpgradeRevertService(db, _world.Archives, new CancelOnLog(cts));
        var (_, error) = await service.RevertAsync(_historyId, null, cts.Token);
        True(cts.IsCancellationRequested);
        Equal(UpgradeRevertError.None, error);
        Equal(_original, File.ReadAllBytes(_path));
        using var check = _world.Db.NewContext();
        NotNull(check.UpgradeHistory.Single().RevertedAtUtc);
        Equal(80, check.ChapterFiles.Single(f => f.Id == _fileId).MedianWidth);
        Single(check.UpgradeAttempts, a => a.Reason == UpgradeReasons.RevertedByUser);
    }
    private sealed class CancelOnLog(CancellationTokenSource cts) : Microsoft.Extensions.Logging.ILogger<UpgradeRevertService> {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => cts.Cancel();
    }
    [Fact] public async Task Queue_history_carries_the_upgrades_revert_state() {
        async Task<UpgradeQueueInfoDto> HistoryUpgradeAsync() {
            using var db = _world.Db.NewContext();
            using var batches = _world.Batches();
            var controller = new QueueController(Loc, db, _world.Queue, batches, null!, null!, null!, new EventBroadcaster(new NoopHubContext(), _world.Db.ScopeFactory()), null!, NullLogger<QueueController>.Instance);
            var ok = IsType<OkObjectResult>(await controller.History(1, 25, default));
            var page = IsType<QueueHistoryDto>(ok.Value);
            var row = Single(page.Items);
            Equal("upgrade", row.Origin);
            return row.Upgrade!;
        }
        var applied = await HistoryUpgradeAsync();
        Equal(_historyId, applied.HistoryId);
        False(applied.Reverted);
        True(applied.TrashAvailable);
        await RevertAsync();
        var reverted = await HistoryUpgradeAsync();
        True(reverted.Reverted);
        False(reverted.TrashAvailable);
    }
    [Fact] public async Task A_second_revert_is_refused() { Equal(UpgradeRevertError.None, await RevertAsync()); Equal(UpgradeRevertError.AlreadyReverted, await RevertAsync()); Equal(_original, File.ReadAllBytes(_path)); }
    [Fact] public async Task A_file_downloaded_again_after_the_upgrade_is_left_alone() {
        _world.Db.Do(db => db.ChapterFiles.Single(f => f.Id == _fileId).DateAdded = DateTime.UtcNow.AddMinutes(1));
        Equal(UpgradeRevertError.FileChanged, await RevertAsync());
        Equal(_upgraded, File.ReadAllBytes(_path));
        using var check = _world.Db.NewContext();
        Null(check.UpgradeHistory.Single().RevertedAtUtc);
    }
    [Fact] public async Task Refused_while_a_download_of_the_chapter_is_running() {
        _world.Db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = db.UpgradeHistory.Single().ChapterId, Status = QueueStatus.Downloading, QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual });
});
        Equal(UpgradeRevertError.DownloadInFlight, await RevertAsync());
        Equal(_upgraded, File.ReadAllBytes(_path));
    }
    [Fact] public async Task A_revert_waits_for_the_series_lock() {
        var held = await SeriesLocks.SeriesAsync(_world.SeriesId, default);
        Task<UpgradeRevertError> revert;
        try { revert = RevertAsync(); var waiting = revert; await Wait.UntilAsync(() => waiting.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2, "the revert never asked for the series lock"); False(revert.IsCompleted); Equal(_upgraded, File.ReadAllBytes(_path)); }
        finally { held.Dispose(); }
        Equal(UpgradeRevertError.None, await revert);
        Equal(_original, File.ReadAllBytes(_path));
    }
    [Fact] public async Task Refused_when_the_trashed_file_is_gone() {
        File.Delete(Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString(), $"{_fileId}-Series 001.cbz"));
        Equal(UpgradeRevertError.TrashGone, await RevertAsync());
        Equal(_upgraded, File.ReadAllBytes(_path));
    }
    [Fact] public async Task The_controller_answers_409_for_both_refusals() {
        using var db = _world.Db.NewContext();
        var controller = new UpgradesController(new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), db, Loc, NullLogger<UpgradesController>.Instance);
        var reverts = new UpgradeRevertService(db, _world.Archives, NullLogger<UpgradeRevertService>.Instance);
        var user = new TestCurrentUser(1);
        IsType<OkObjectResult>(await controller.Revert(_historyId, reverts, user, default));
        var again = IsType<ConflictObjectResult>(await controller.Revert(_historyId, reverts, user, default));
        Equal(409, again.StatusCode);
    }
}
public class UpgradeGroupRevertTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    private readonly Guid _group = Guid.NewGuid();
    private readonly int _volumeId;
    private readonly int[] _chapterIds;
    private readonly string _volumePath;
    private readonly byte[] _volumeBytes;
    private readonly Dictionary<int, byte[]> _originals = [];
    public UpgradeGroupRevertTests() {
        _world.Seed();
        var one = _world.Chapter(1, withFile: false).ChapterId;
        var two = _world.Chapter(2, withFile: false).ChapterId;
        _chapterIds = [one, two];
        _volumePath = Combine(_world.Library, "Series", "Series v01.cbz");
        TestQuality.WriteCbz(_volumePath, 8, 120, 180);
        _volumeBytes = File.ReadAllBytes(_volumePath);
        using var db = _world.Db.NewContext();
        var volume = new ChapterFile { SeriesId = _world.SeriesId, RelativePath = "Series/Series v01.cbz", SourceName = "torrent:Nyaa", Tier = QualityTier.Volume, Size = _volumeBytes.Length, DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(volume);
        db.SaveChanges();
        _volumeId = volume.Id;
        var trashDir = Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString());
        Directory.CreateDirectory(trashDir);
        for (var i = 0; i < 2; i++) {
            var oldId = 900 + i;
            var name = $"Series {i + 1:000}.cbz";
            var trash = Combine(trashDir, $"{oldId}-{name}");
            TestQuality.WriteCbz(trash, 4, 80 + i, 120);
            _originals[_chapterIds[i]] = File.ReadAllBytes(trash);
            db.Chapters.Single(c => c.Id == _chapterIds[i]).ChapterFileId = volume.Id;
            db.UpgradeHistory.Add(new UpgradeHistory { SeriesId = _world.SeriesId, ChapterId = _chapterIds[i], ChapterFileId = oldId, BeforeJson = new QualitySnapshot { Tier = "aggregator", SourceName = UpgradeWorld.Agg, PageCount = 4, MedianWidth = 80 + i, UpscaleFactor = i == 0 ? UpscaleDetector.Upscaled : null }.Serialize(),
                AfterJson = new QualitySnapshot { Tier = "volume", SourceName = "torrent:Nyaa", PageCount = 8 }.Serialize(),
                TrashPath = $".maki-trash/{_world.SeriesId}/{oldId}-{name}",
                TrashBytes = _originals[_chapterIds[i]].Length,
                CreatedAtUtc = DateTime.UtcNow,
                GroupId = _group,
                DetailJson = new VolumeReplacementDetail {
                    RelativePath = $"Series/{name}", ChapterIds = [_chapterIds[i]], ReplacementFileId = volume.Id,
                    DateAdded = Utc(2026, 1, 1)
                }.Serialize()
            });
        }
        db.SaveChanges();
    }
    public void Dispose() => _world.Dispose();
    private async Task<UpgradeRevertError> RevertAsync() { using var db = _world.Db.NewContext(); var (_, error) = await new UpgradeRevertService(db, _world.Archives, NullLogger<UpgradeRevertService>.Instance).RevertGroupAsync(_group, null, default); return error; }
    private string Original(int index) => Combine(_world.Library, "Series", $"Series {index + 1:000}.cbz");
    [Fact] public async Task A_group_revert_puts_every_file_back_and_the_volume_in_the_trash() {
        Equal(UpgradeRevertError.None, await RevertAsync());
        for (var i = 0; i < 2; i++) { Equal(_originals[_chapterIds[i]], File.ReadAllBytes(Original(i))); }
        False(File.Exists(_volumePath));
        using var db = _world.Db.NewContext();
        False(db.ChapterFiles.Any(f => f.Id == _volumeId));
        foreach (var (chapterId, index) in _chapterIds.Select((id, i) => (id, i))) {
            var fileId = db.Chapters.Single(c => c.Id == chapterId).ChapterFileId;
            var file = db.ChapterFiles.Single(f => f.Id == fileId);
            Equal($"Series/Series {index + 1:000}.cbz", file.RelativePath);
            Equal(QualityTier.Aggregator, file.Tier);
            Equal(80 + index, file.MedianWidth);
            Equal(index == 0 ? UpscaleDetector.Upscaled : null, file.UpscaleFactor);
            Equal(index == 0, file.UpscaleCheckedAtUtc is not null);
        }
        var rows = db.UpgradeHistory.Where(h => h.GroupId == _group).ToList();
        All(rows, r => NotNull(r.RevertedAtUtc));
        var aside = Single(rows.Select(r => r.TrashPath).Distinct());
        Equal($".maki-trash/{_world.SeriesId}/{_volumeId}-reverted-Series v01.cbz", aside);
        Equal(_volumeBytes, File.ReadAllBytes(Combine(_world.Library, aside!)));
        using var trashDb = _world.Db.NewContext();
        var trash = new UpgradeTrashService(trashDb, _world.Settings, NullLogger<UpgradeTrashService>.Instance);
        Equal((_volumeBytes.LongLength, 1), await trash.SizeAsync(default));
        Equal(UpgradeRevertError.AlreadyReverted, await RevertAsync());
    }
    [Fact] public async Task A_chapter_the_volume_brought_that_no_row_names_is_unlinked() {
        var extra = _world.Chapter(3, withFile: false).ChapterId;
        _world.Db.Do(db => db.Chapters.Single(c => c.Id == extra).ChapterFileId = _volumeId);
        Equal(UpgradeRevertError.None, await RevertAsync());
        using var check = _world.Db.NewContext();
        Null(check.Chapters.Single(c => c.Id == extra).ChapterFileId);
    }
    [Fact] public async Task A_file_split_across_two_volumes_still_reverts() {
        var three = _world.Chapter(3, withFile: false).ChapterId;
        var four = _world.Chapter(4, withFile: false).ChapterId;
        var secondPath = Combine(_world.Library, "Series", "Series v02.cbz");
        TestQuality.WriteCbz(secondPath, 8, 120, 180);
        var trash = Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString(), "902-Series 003-004.cbz");
        TestQuality.WriteCbz(trash, 8, 90, 120);
        var original = File.ReadAllBytes(trash);
        int secondId = 0;
        _world.Db.Do(db =>
{
var second = new ChapterFile { SeriesId = _world.SeriesId, RelativePath = "Series/Series v02.cbz", SourceName = "torrent:Nyaa", Tier = QualityTier.Volume, DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(second);
            db.SaveChanges();
            secondId = second.Id;
            db.Chapters.Single(c => c.Id == three).ChapterFileId = _volumeId;
            db.Chapters.Single(c => c.Id == four).ChapterFileId = second.Id;
            db.UpgradeHistory.Add(new UpgradeHistory { SeriesId = _world.SeriesId, ChapterId = three, ChapterFileId = 902, BeforeJson = new QualitySnapshot { Tier = "aggregator", PageCount = 8, MedianWidth = 90 }.Serialize(), AfterJson = new QualitySnapshot { Tier = "volume" }.Serialize(),
                TrashPath = $".maki-trash/{_world.SeriesId}/902-Series 003-004.cbz", TrashBytes = original.Length,
                CreatedAtUtc = DateTime.UtcNow, GroupId = _group,
                DetailJson = new VolumeReplacementDetail {
                    RelativePath = "Series/Series 003-004.cbz", ChapterIds = [three, four],
                    ReplacementFileId = _volumeId, ReplacementFileIds = [_volumeId, second.Id]
                }.Serialize()
            });
});
        Equal(UpgradeRevertError.None, await RevertAsync());
        Equal(original, File.ReadAllBytes(Combine(_world.Library, "Series", "Series 003-004.cbz")));
        False(File.Exists(secondPath));
        using var check = _world.Db.NewContext();
        False(check.ChapterFiles.Any(f => f.Id == secondId || f.Id == _volumeId));
        var restored = check.ChapterFiles.Single(f => f.RelativePath == "Series/Series 003-004.cbz");
        Equal(restored.Id, check.Chapters.Single(c => c.Id == three).ChapterFileId);
        Equal(restored.Id, check.Chapters.Single(c => c.Id == four).ChapterFileId);
    }
    [Fact] public async Task A_group_whose_trash_is_gone_is_refused_untouched() { File.Delete(Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString(), "901-Series 002.cbz")); Equal(UpgradeRevertError.TrashGone, await RevertAsync()); True(File.Exists(_volumePath)); False(File.Exists(Original(0))); }
    [Fact] public async Task A_group_whose_chapters_moved_on_is_refused_untouched() {
        _world.Db.Do(db =>
{
var other = new ChapterFile { SeriesId = _world.SeriesId, RelativePath = "Series/newer.cbz", SourceName = "agg", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(other);
            db.SaveChanges();
            db.Chapters.Single(c => c.Id == _chapterIds[1]).ChapterFileId = other.Id;
});
        Equal(UpgradeRevertError.NotLatest, await RevertAsync());
        True(File.Exists(_volumePath));
    }
    [Fact] public async Task A_collision_rolls_back_what_already_moved() {
        Directory.CreateDirectory(GetDirectoryName(Original(1))!);
        File.WriteAllText(Original(1), "someone else's file");
        Equal(UpgradeRevertError.MoveFailed, await RevertAsync());
        Equal(_volumeBytes, File.ReadAllBytes(_volumePath));
        False(File.Exists(Original(0)));
        True(File.Exists(Combine(_world.Library, ".maki-trash", _world.SeriesId.ToString(), "900-Series 001.cbz")));
        Equal("someone else's file", File.ReadAllText(Original(1)));
        using var db = _world.Db.NewContext();
        All(db.Chapters.Where(c => _chapterIds.Contains(c.Id)).ToList(), c => Equal(_volumeId, c.ChapterFileId));
        All(db.UpgradeHistory.ToList(), h => Null(h.RevertedAtUtc));
    }
    [Fact] public async Task Reverting_a_volume_replacement_dismisses_its_release() {
        _world.Db.Do(db =>
{
var item = new DownloadQueueItem {
                SeriesId = _world.SeriesId, Protocol = AcquisitionProtocol.Torrent,
                Status = QueueStatus.Completed, QueuedAt = DateTime.UtcNow,
                Origin = DownloadOrigin.Upgrade,
                ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("guid-v01", "Series v01", "Nyaa", null))
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            foreach (var history in db.UpgradeHistory) { history.QueueItemId = item.Id; }
});
        Equal(UpgradeRevertError.None, await RevertAsync());
        using var check = _world.Db.NewContext();
        var proposal = Single(check.TorrentProposals);
        Equal("guid-v01", proposal.ReleaseGuid);
        Equal(TorrentProposalStatus.Dismissed, proposal.Status);
    }
}
