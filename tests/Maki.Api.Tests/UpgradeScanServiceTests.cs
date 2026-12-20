namespace Maki.Api.Tests;
[Collection(OneRunPerProcessCollection.Name)]
public class UpgradeScanServiceTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    public void Dispose() => _world.Dispose();
    private async Task<UpgradeScanResult> ScanAsync() { using var db = _world.Db.NewContext(); using var batches = _world.Batches(); return await _world.Scanner(db, batches).ScanSeriesAsync(_world.SeriesId, default); }
    private async Task<UpgradeScanResult> DailyScanAsync() { using var db = _world.Db.NewContext(); using var batches = _world.Batches(); return await _world.Scanner(db, batches).ScanAllAsync(default, ignoreGlobalSwitch: true); }
    private List<DownloadQueueItem> Queue() { using var db = _world.Db.NewContext(); return db.DownloadQueue.AsNoTracking().OrderBy(q => q.Id).ToList(); }
    private List<UpgradeAttempt> Attempts() { using var db = _world.Db.NewContext(); return db.UpgradeAttempts.AsNoTracking().ToList(); }
    [Fact] public async Task Queues_a_better_copy_pinned_to_its_mapping_behind_everything_already_queued() {
        _world.Seed();
        var (chapterId, fileId) = _world.Chapter(1);
        var (missingId, _) = _world.Chapter(2, withFile: false, wanted: true);
        var (unwantedId, _) = _world.Chapter(3, wanted: false, file: f => f.Trusted = true);
        _world.Db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = missingId, Status = QueueStatus.Completed, QueuedAt = DateTime.UtcNow, SortOrder = 7, Origin = DownloadOrigin.Manual });
});
        Dictionary<int, bool> WantedFlags() { using var db = _world.Db.NewContext(); return db.Chapters.AsNoTracking().ToDictionary(c => c.Id, c => c.Wanted); }
        var wantedBefore = WantedFlags();
        var result = await ScanAsync();
        Equal(1, result.Enqueued);
        Equal(1, result.CandidatesProbed);
        var item = Single(Queue(), q => q.Origin == DownloadOrigin.Upgrade);
        Equal(chapterId, item.ChapterId);
        Equal(QueueStatus.Queued, item.Status);
        Equal(_world.OfficialMappingId, item.PreferredMappingId);
        Equal(_world.OfficialMappingId, item.SourceMappingId);
        Equal("o1", item.SourceChapterId);
        True(item.SortOrder > 7);
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson)!;
        Equal(fileId, info.ChapterFileId);
        Equal("aggregator", info.Before.Tier);
        Equal("official", info.Predicted.Tier);
        Equal(1600, info.Predicted.MedianWidth);
        Equal(UpgradeOutcomes.Pending, info.Outcome);
        var attempt = Single(Attempts());
        Equal(UpgradeReasons.Enqueued, attempt.Reason);
        Equal(attempt.Id, info.AttemptId);
        DoesNotContain(Queue(), q => q.ChapterId == missingId && q.Origin == DownloadOrigin.Upgrade);
        DoesNotContain(Queue(), q => q.ChapterId == unwantedId);
        Equal(wantedBefore, WantedFlags());
    }
    [Fact] public async Task A_chapter_without_a_file_is_never_touched_even_when_wanted() { _world.Seed(); _world.Chapter(1, withFile: false, wanted: true); var result = await ScanAsync(); Equal(0, result.ChaptersChecked); Empty(Queue()); Empty(Attempts()); Empty(_world.Http.Requested); }
    public static TheoryData<string, string> SkippedFiles => new() {
        { "unmeasured", "unmeasured" },
        { "trusted", "trusted" },
        { "cutoff", "cutoff_met" },
        { "quiet", UpgradeReasons.QuietPeriod },
        { "replacedRecently", UpgradeReasons.QuietPeriod },
    };
    [Theory] [MemberData(nameof(SkippedFiles))]
    public async Task Leaves_files_alone_that_are_not_up_for_upgrade(string state, string reason) {
        _world.Seed();
        _world.Chapter(1, file: f => { switch (state) { case "unmeasured": f.MeasuredAtUtc = null; break; case "trusted": f.Trusted = true; break; case "cutoff": f.Tier = QualityTier.Official; f.SourceName = UpgradeWorld.Official; break; case "quiet": f.DateAdded = DateTime.UtcNow.AddDays(-2); break; case "replacedRecently": f.ReplacedAtUtc = DateTime.UtcNow.AddDays(-1); break; } });
        var result = await DailyScanAsync();
        Equal(0, result.Enqueued);
        Equal(1, result.Skipped[reason]);
        Empty(_world.Http.Requested);
        Empty(Queue());
    }
    [Fact] public async Task A_chapter_read_file_cleanup_is_going_to_delete_takes_no_upgrade() {
        _world.Seed(series: s => s.ReadFileCleanup = ReadFileCleanup.On);
        var (due, _) = _world.Chapter(1);
        var (kept, _) = _world.Chapter(2);
        _world.Db.Do(db =>
{
foreach (var (chapterId, daysAgo) in new[] { (due, 2), (kept, 1) }) {
                var at = DateTime.UtcNow.AddDays(-daysAgo);
                db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = _world.SeriesId, ChapterId = chapterId, Completed = true, StartedAt = at, UpdatedAt = at, CompletedAt = at, });
            }
});
        var result = await ScanAsync();
        Equal(1, result.Skipped[UpgradeReasons.RemovalScheduled]);
        Equal(kept, Single(Queue()).ChapterId);
    }
    private void Finish(int userId, int chapterId, bool watched = false) {
        using var db = _world.Db.NewContext();
        if (!db.Users.Any(u => u.Id == userId)) {
            db.Users.Add(new MakiUser { Id = userId, UserName = $"reader{userId}", NormalizedUserName = $"READER{userId}", SecurityStamp = Guid.NewGuid().ToString(), ConcurrencyStamp = Guid.NewGuid().ToString(), });
        }
        var at = DateTime.UtcNow.AddDays(-1);
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = _world.SeriesId, ChapterId = chapterId, Completed = true, Watched = watched, StartedAt = at, UpdatedAt = at, CompletedAt = at, });
        db.SaveChanges();
    }
    [Fact] public async Task Unread_only_skips_a_chapter_everyone_reading_the_series_has_finished() {
        _world.Seed();
        _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true");
        var (readByAll, _) = _world.Chapter(1);
        var (readByOne, _) = _world.Chapter(2);
        var (watched, _) = _world.Chapter(3);
        var (unread, _) = _world.Chapter(4);
        Finish(1, readByAll);
        Finish(2, readByAll);
        Finish(1, readByOne);
        Finish(1, watched, watched: true);
        Finish(2, watched);
        var result = await DailyScanAsync();
        Equal(1, result.Skipped[UpgradeReasons.AlreadyRead]);
        Equal([readByOne, watched, unread], Queue().Select(q => q.ChapterId!.Value).Order());
    }
    [Fact] public async Task Read_chapters_are_upgraded_while_unread_only_is_off() { _world.Seed(); var (read, _) = _world.Chapter(1); Finish(1, read); var result = await ScanAsync(); False(result.Skipped.ContainsKey(UpgradeReasons.AlreadyRead)); Equal(read, Single(Queue()).ChapterId); }
    [Fact] public async Task A_series_scan_by_hand_honours_unread_only() { _world.Seed(); _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true"); var (read, _) = _world.Chapter(1); Finish(1, read); var result = await ScanAsync(); Equal(1, result.Skipped[UpgradeReasons.AlreadyRead]); Empty(Queue()); }
    [Fact] public async Task Upgrade_now_on_a_read_chapter_ignores_unread_only() {
        _world.Seed();
        _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true");
        var (read, _) = _world.Chapter(1);
        Finish(1, read);
        var result = await ScanChapterAsync(read);
        Equal(1, result.Enqueued);
        True(UpgradeInfo.Parse(Single(Queue()).UpgradeInfoJson)!.Requested);
    }
    [Fact] public async Task Incognito_series_are_skipped_when_the_setting_is_off() {
        _world.Seed(series: s => s.Incognito = IncognitoMode.Full);
        _world.Chapter(1);
        _world.Settings.Set(SettingKeys.UpgradesScanIncognito, "false");
        var result = await ScanAsync();
        Equal(0, result.SeriesScanned);
        Empty(Queue());
        _world.Settings.Set(SettingKeys.UpgradesScanIncognito, "true");
        Equal(1, (await ScanAsync()).Enqueued);
    }
    [Fact] public async Task A_disabled_mapping_is_not_a_candidate() {
        _world.Seed();
        _world.Chapter(1);
        using (var db = _world.Db.NewContext()) { db.SourceMappings.Where(m => m.Id == _world.OfficialMappingId).ExecuteUpdate(s => s.SetProperty(m => m.Enabled, false)); }
        var result = await ScanAsync();
        Equal(0, result.CandidatesProbed);
        Empty(_world.Http.Requested);
        Empty(Queue());
    }
    [Fact] public async Task A_globally_disabled_source_is_not_a_candidate() { _world.Seed(); _world.Chapter(1); _world.Settings.Set(SettingKeys.SourcesDisabled, UpgradeWorld.Official); var result = await ScanAsync(); Equal(0, result.CandidatesProbed); Empty(_world.Http.Requested); Empty(Queue()); }
    [Fact] public async Task The_files_own_source_is_only_a_candidate_for_a_re_upload() {
        _world.Seed(p => p.Cutoff = QualityTier.Volume);
        _world.AggPages = UpgradeWorld.UrlPages(20);
        _world.Chapter(1, file: f => f.SourceChapterId = "a1");
        using (var db = _world.Db.NewContext()) { db.SourceMappings.Where(m => m.Id == _world.OfficialMappingId).ExecuteUpdate(s => s.SetProperty(m => m.Enabled, false)); }
        Equal(0, (await ScanAsync()).CandidatesProbed);
        Empty(Queue());
        using (var db = _world.Db.NewContext()) { db.ChapterSourceLinks.Where(l => l.SourceMappingId == _world.AggMappingId).ExecuteUpdate(s => s.SetProperty(l => l.SourceChapterId, "a1-v2")); }
        var result = await ScanAsync();
        Equal(1, result.CandidatesProbed);
        var item = Single(Queue());
        Equal(_world.AggMappingId, item.PreferredMappingId);
        Equal("a1-v2", item.SourceChapterId);
    }
    [Fact] public async Task A_losing_candidate_is_memoised_and_not_probed_again() {
        _world.Seed();
        _world.OfficialPages = UpgradeWorld.UrlPages(5);
        _world.Chapter(1);
        var first = await DailyScanAsync();
        var requests = _world.Http.Requested.Count;
        var second = await DailyScanAsync();
        Equal(1, first.CandidatesProbed);
        Equal(1, first.Skipped[UpgradeReasons.FewerPages]);
        Equal(0, second.CandidatesProbed);
        Equal(1, second.Skipped["memoised"]);
        Equal(requests, _world.Http.Requested.Count);
        var attempt = Single(Attempts());
        Equal(UpgradeReasons.FewerPages, attempt.Reason);
        True(attempt.Probed);
        Empty(Queue());
    }
    [Fact] public async Task A_scan_asked_for_by_hand_looks_again_at_memoised_and_quiet_chapters() {
        _world.Seed();
        _world.OfficialPages = UpgradeWorld.UrlPages(5);
        _world.Chapter(1);
        _world.Chapter(2, file: f => f.DateAdded = DateTime.UtcNow.AddDays(-1));
        var daily = await DailyScanAsync();
        var manual = await ScanAsync();
        Equal(1, daily.CandidatesProbed);
        Equal(1, daily.Skipped[UpgradeReasons.QuietPeriod]);
        Equal(2, manual.CandidatesProbed);
        False(manual.Skipped.ContainsKey("memoised"));
        False(manual.Skipped.ContainsKey(UpgradeReasons.QuietPeriod));
    }
    [Fact] public async Task The_series_keeps_why_its_last_scan_passed_chapters_over() {
        _world.Seed();
        _world.Chapter(1, file: f => f.Trusted = true);
        var (onlyOwnSource, _) = _world.Chapter(2);
        _world.Db.Do(db => db.ChapterSourceLinks.RemoveRange(db.ChapterSourceLinks.Where(l => l.ChapterId == onlyOwnSource && l.SourceMappingId == _world.OfficialMappingId)));
        var result = await ScanAsync();
        Equal(0, result.CandidatesProbed);
        Equal(1, result.Skipped[UpgradeReasons.NoOtherSource]);
        using var check = _world.Db.NewContext();
        var scan = SeriesDto.FromEntity(check.Series.Single()).LastUpgradeScan!;
        Equal(2, scan.Checked);
        Equal(new Dictionary<string, int> { ["trusted"] = 1, [UpgradeReasons.NoOtherSource] = 1 }, scan.Skipped);
    }
    [Fact] public async Task A_pdf_file_is_skipped_as_unsupported() { _world.Seed(); _world.Chapter(1, extension: "pdf"); var result = await ScanAsync(); Equal(1, result.Skipped[UpgradeReasons.UnsupportedFile]); Empty(_world.Http.Requested); Empty(Queue()); }
    [Fact] public async Task An_enqueued_memo_whose_download_was_cancelled_is_probed_again() {
        _world.Seed();
        _world.Chapter(1);
        Equal(1, (await ScanAsync()).Enqueued);
        using (var db = _world.Db.NewContext()) { db.DownloadQueue.ExecuteUpdate(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled)); }
        var again = await ScanAsync();
        Equal(1, again.CandidatesProbed);
        Equal(1, again.Enqueued);
        Equal(2, Queue().Count);
        Single(Attempts());
    }
    private void FailUpgradeDownloads(int total) {
        using var db = _world.Db.NewContext();
        var first = db.DownloadQueue.AsNoTracking().OrderBy(q => q.Id).First();
        db.DownloadQueue.ExecuteUpdate(s => s.SetProperty(q => q.Status, QueueStatus.Failed));
        for (var i = 1; i < total; i++) {
            db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = first.SeriesId, ChapterId = first.ChapterId, SourceMappingId = first.SourceMappingId, SourceChapterId = first.SourceChapterId, Origin = DownloadOrigin.Upgrade, Status = QueueStatus.Failed, QueuedAt = DateTime.UtcNow });
        }
        db.SaveChanges();
    }
    [Fact] public async Task A_copy_whose_download_failed_three_times_is_not_queued_by_the_daily_scan_again() {
        _world.Seed();
        _world.Chapter(1);
        Equal(1, (await ScanAsync()).Enqueued);
        FailUpgradeDownloads(3);
        var daily = await DailyScanAsync();
        Equal(0, daily.CandidatesProbed);
        Equal(0, daily.Enqueued);
        Equal(1, daily.Skipped["memoised"]);
        Equal(UpgradeReasons.RepeatedFailure, Single(Attempts()).Reason);
        var later = await DailyScanAsync();
        Equal(0, later.Enqueued);
        Equal(3, Queue().Count);
    }
    [Fact] public async Task A_copy_whose_download_failed_twice_is_still_reopened_by_the_daily_scan() { _world.Seed(); _world.Chapter(1); Equal(1, (await ScanAsync()).Enqueued); FailUpgradeDownloads(2); var daily = await DailyScanAsync(); Equal(1, daily.Enqueued); }
    [Fact] public async Task A_scan_by_hand_tries_a_copy_that_keeps_failing_again() { _world.Seed(); _world.Chapter(1); Equal(1, (await ScanAsync()).Enqueued); FailUpgradeDownloads(3); Equal(1, (await ScanAsync()).Enqueued); }
    [Theory] [InlineData(2, false)]
    [InlineData(3, true)]
    public void Giving_up_starts_at_the_failure_limit(int failures, bool givenUp) => Equal(givenUp, UpgradeCandidateRules.GivenUp(failures));
    [Fact] public async Task An_enqueued_memo_whose_download_is_still_live_blocks_the_chapter() { _world.Seed(); _world.Chapter(1); await ScanAsync(); var again = await ScanAsync(); Equal(0, again.CandidatesProbed); Equal(1, again.Skipped["queued"]); }
    [Fact] public async Task A_full_scan_writes_the_marker_and_a_series_scan_does_not() {
        _world.Seed();
        _world.Chapter(1);
        await ScanAsync();
        Null(await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        using var db = _world.Db.NewContext();
        using var batches = _world.Batches();
        await _world.Scanner(db, batches).ScanAllAsync(default);
        Equal(UpgradeOptions.MarkerDate(UpgradeOptions.LocalNow(TimeProvider.System)), await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
    }
    [Fact] public async Task A_profile_edit_reopens_memoised_candidates() {
        _world.Seed();
        _world.OfficialPages = UpgradeWorld.UrlPages(5);
        _world.Chapter(1);
        await ScanAsync();
        using (var db = _world.Db.NewContext()) { db.UpgradeProfiles.ExecuteUpdate(s => s.SetProperty(p => p.Version, p => p.Version + 1)); }
        Equal(1, (await ScanAsync()).CandidatesProbed);
        Equal(2, Attempts().Count);
    }
    [Fact] public async Task Stops_probing_at_maxProbesPerRun() {
        _world.Seed();
        _world.Chapter(1);
        _world.Chapter(2);
        _world.Chapter(3);
        _world.Settings.Set(SettingKeys.UpgradesMaxProbesPerRun, "2");
        var result = await ScanAsync();
        Equal(2, result.CandidatesProbed);
        Equal(2, result.Enqueued);
        Equal(1, result.Skipped["probe_budget"]);
        Equal(2, Attempts().Count);
    }
    [Fact] public async Task Stops_queueing_at_maxPerDay_without_memoising_the_rest() {
        _world.Seed();
        _world.Chapter(1);
        _world.Chapter(2);
        _world.Chapter(3);
        _world.Settings.Set(SettingKeys.UpgradesMaxPerDay, "1");
        var result = await ScanAsync();
        Equal(3, result.CandidatesProbed);
        Equal(1, result.Enqueued);
        Equal(2, result.Skipped["daily_cap"]);
        Single(Queue());
        Single(Attempts());
        var again = await ScanAsync();
        Equal(0, again.Enqueued);
        Equal(2, again.CandidatesProbed);
    }
    [Fact] public async Task A_volume_file_backing_several_chapters_is_never_replaced() {
        _world.Seed();
        var (_, fileId) = _world.Chapter(1);
        var (second, _) = _world.Chapter(2, withFile: false);
        using (var db = _world.Db.NewContext()) { db.Chapters.Where(c => c.Id == second).ExecuteUpdate(s => s.SetProperty(c => c.ChapterFileId, fileId)); }
        var result = await ScanAsync();
        Equal(2, result.Skipped["shared_file"]);
        Empty(Queue());
    }
    [Fact] public async Task The_daily_scan_does_nothing_while_upgrades_are_switched_off() {
        _world.Seed();
        _world.Chapter(1);
        using var db = _world.Db.NewContext();
        using var batches = _world.Batches();
        var result = await _world.Scanner(db, batches).ScanAllAsync(default);
        Equal(0, result.SeriesScanned);
        Empty(Queue());
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        Equal(1, (await _world.Scanner(db, batches).ScanAllAsync(default)).Enqueued);
    }
    private async Task<UpgradeScanResult> ScanChapterAsync(int chapterId, int? userId = null) { using var db = _world.Db.NewContext(); using var batches = _world.Batches(); return await _world.Scanner(db, batches).ScanChapterAsync(chapterId, userId, default); }
    private Series SeriesRow() { using var db = _world.Db.NewContext(); return db.Series.AsNoTracking().Single(s => s.Id == _world.SeriesId); }
    [Fact] public async Task A_chapter_scan_reports_every_candidate_and_ignores_the_quiet_period() {
        _world.Seed();
        var (chapterId, _) = _world.Chapter(1, file: f => { f.SourceChapterId = "old"; f.DateAdded = DateTime.UtcNow.AddDays(-1); });
        _world.Chapter(2);
        var result = await ScanChapterAsync(chapterId);
        Equal(1, result.Enqueued);
        Equal(1, result.ChaptersChecked);
        Equal(_world.OfficialMappingId, result.QueuedFromMappingId);
        Equal(2, result.Candidates.Count);
        var official = Single(result.Candidates, c => c.MappingId == _world.OfficialMappingId);
        Equal(UpgradeReasons.Enqueued, official.Reason);
        Equal(UpgradeWorld.Official, official.SourceName);
        Equal("o1", official.SourceChapterId);
        True(official.Probed);
        Equal(1600, official.MedianWidth);
        Equal(20, official.PageCount);
        Equal(10, official.Score);
        var agg = Single(result.Candidates, c => c.MappingId == _world.AggMappingId);
        Equal(UpgradeReasons.ProbeFailed, agg.Reason);
        Null(agg.MedianWidth);
        Equal(chapterId, Single(Queue()).ChapterId);
        var series = SeriesRow();
        NotNull(series.LastUpgradeScanUtc);
        Equal(2, series.LastUpgradeScanProbed);
        Equal(1, series.LastUpgradeScanQueued);
    }
    [Fact] public async Task A_chapter_scan_still_leaves_a_protected_file_alone() {
        _world.Seed();
        var (chapterId, _) = _world.Chapter(1, file: f => f.Trusted = true);
        var result = await ScanChapterAsync(chapterId);
        Equal(1, result.Skipped["trusted"]);
        Empty(result.Candidates);
        Null(result.QueuedFromMappingId);
        Empty(_world.Http.Requested);
        Empty(Queue());
    }
    [Fact] public async Task A_chapter_scan_reports_a_memoised_candidate_without_probing_it() {
        _world.Seed();
        var (chapterId, _) = _world.Chapter(1);
        using (var db = _world.Db.NewContext()) { await UpgradeAttempts.UpsertAsync(db, chapterId, _world.SeriesId, _world.OfficialMappingId, "o1", _world.ProfileId, 1, UpgradeReasons.FewerPages, true, 3, 1600, 10, default); db.SaveChanges(); }
        var result = await ScanChapterAsync(chapterId);
        var outcome = Single(result.Candidates);
        Equal(UpgradeReasons.FewerPages, outcome.Reason);
        True(outcome.Probed);
        Equal(3, outcome.PageCount);
        Equal(1, result.Skipped["memoised"]);
        Empty(_world.Http.Requested);
        Null(result.QueuedFromMappingId);
        Equal(0, SeriesRow().LastUpgradeScanProbed);
    }
    [Fact] public async Task A_chapter_scan_records_who_asked_on_the_upgrade_row() { _world.Seed(); var (chapterId, _) = _world.Chapter(1); await ScanChapterAsync(chapterId, userId: 5); var item = Single(Queue()); Equal(DownloadOrigin.Upgrade, item.Origin); Equal(5, item.QueuedByUserId); }
    [Fact] public async Task A_chapter_scan_ignores_the_daily_cap() {
        _world.Seed();
        var (chapterId, _) = _world.Chapter(1);
        var (earlierId, _) = _world.Chapter(2);
        _world.Settings.Set(SettingKeys.UpgradesMaxPerDay, "1");
        _world.Db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = earlierId, Status = QueueStatus.Completed, QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Upgrade });
});
        var result = await ScanChapterAsync(chapterId);
        Equal(1, result.Enqueued);
        False(result.Skipped.ContainsKey("daily_cap"));
        Equal(_world.OfficialMappingId, result.QueuedFromMappingId);
    }
    public static TheoryData<string, string> SkippedSeries => new() {
        { "noProfile", "no_profile" },
        { "upgradesOff", "upgrades_disabled" },
        { "incognito", "incognito" },
    };
    [Theory] [MemberData(nameof(SkippedSeries))]
    public async Task A_skipped_series_keeps_its_last_scan_empty(string state, string reason) {
        _world.Seed(p => p.UpgradesEnabled = state != "upgradesOff", s => { if (state == "noProfile") s.UpgradeProfileId = null; if (state == "incognito") s.Incognito = IncognitoMode.Full; });
        _world.Chapter(1);
        _world.Settings.Set(SettingKeys.UpgradesScanIncognito, "false");
        var result = await ScanAsync();
        Equal(0, result.SeriesScanned);
        Equal(1, result.Skipped[reason]);
        var series = SeriesRow();
        Null(series.LastUpgradeScanUtc);
        Null(series.LastUpgradeScanProbed);
        Null(series.LastUpgradeScanQueued);
    }
    [Fact] public async Task A_reverted_copy_stays_out_after_a_profile_edit_and_in_a_scan_by_hand() {
        _world.Seed();
        var (chapterId, _) = _world.Chapter(1);
        using (var db = _world.Db.NewContext()) {
            db.UpgradeAttempts.Add(new UpgradeAttempt { ChapterId = chapterId, SeriesId = _world.SeriesId, SourceMappingId = _world.OfficialMappingId, SourceChapterId = "o1", ProfileId = _world.ProfileId, ProfileVersion = 1, Reason = UpgradeReasons.RevertedByUser, Probed = true, CreatedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
            db.UpgradeProfiles.ExecuteUpdate(s => s.SetProperty(p => p.Version, p => p.Version + 1));
        }
        var manual = await ScanAsync();
        var daily = await DailyScanAsync();
        Equal(0, manual.CandidatesProbed);
        Equal(1, manual.Skipped["memoised"]);
        Equal(0, daily.CandidatesProbed);
        Empty(Queue());
        var outcome = Single((await ScanChapterAsync(chapterId)).Candidates);
        Equal(UpgradeReasons.RevertedByUser, outcome.Reason);
    }
}
