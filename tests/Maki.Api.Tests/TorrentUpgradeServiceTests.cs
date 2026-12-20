using Maki.Core.Parsing;
namespace Maki.Api.Tests;
internal sealed class FakeReleases() : ReleaseService(null!, null!, null!, null!, NullLogger<ReleaseService>.Instance) {
    public List<ReleaseDto> Results { get; } = [];
    public List<(int SeriesId, string Query)> Queries { get; } = [];
    public List<(int SeriesId, ReleaseDto Release, DownloadOrigin Origin, int? UserId, string? Info)> Grabs { get; } = [];
    public Exception? SearchError { get; set; }
    public Exception? GrabError { get; set; }
    public Action? OnSearch { get; set; }
    public override Task<ReleaseSearchResult> SearchAsync(int seriesId, string? query = null, CancellationToken ct = default) {
        Queries.Add((seriesId, query ?? ""));
        OnSearch?.Invoke();
        if (SearchError is not null) { throw SearchError; }
        return FromResult(new ReleaseSearchResult(query ?? "", [.. Results]));
    }
    public override Task<DownloadQueueItem> GrabAsync(int seriesId, ReleaseDto release, DownloadOrigin origin, int? queuedByUserId, string? upgradeInfoJson, CancellationToken ct = default) {
        Grabs.Add((seriesId, release, origin, queuedByUserId, upgradeInfoJson));
        if (GrabError is not null) { throw GrabError; }
        return FromResult(new DownloadQueueItem { Id = 1000 + Grabs.Count, SeriesId = seriesId, Origin = origin });
    }
    public static ReleaseDto Release(string title, long size = 100L * 1024 * 1024, int seeders = 5, string? guid = null) => new(guid ?? title, title, size, "Nyaa", seeders, 0, "torrent", null, "magnet:?xt=urn:btih:abc", null);
}
internal sealed class FakeRelatedTitles() : MangaBakaLocalStore(new MangaBakaDumpOptions("", GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance) {
    public Dictionary<long, IReadOnlyList<string>> Related { get; } = [];
    public bool Broken { get; set; }
    public override Task<IReadOnlyList<string>> GetRelatedTitlesAsync(long id, CancellationToken ct = default) => Broken ? throw new InvalidOperationException("dump unreadable") : FromResult(Related.GetValueOrDefault(id) ?? []);
    public RivalTitleProvider Provider() => new(this, TimeProvider.System, NullLogger<RivalTitleProvider>.Instance);
}
internal sealed class SettableClock(DateTimeOffset now) : TimeProvider {
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public static SettableClock LocalNoon() => new(new DateTimeOffset(DateTime.SpecifyKind(new DateTime(2026, 9, 29, 12, 0, 0), DateTimeKind.Local)));
}
public class TorrentUpgradeServiceTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    private readonly FakeReleases _releases = new();
    private readonly SettableClock _clock = SettableClock.LocalNoon();
    private readonly FakeRelatedTitles _store = new();
    public TorrentUpgradeServiceTests() { _world.Seed(p => p.Cutoff = QualityTier.Volume, s => s.Title = "Kaguya"); _world.Settings.Set(SettingKeys.UpgradesEnabled, "true"); _world.Settings.Set(SettingKeys.ProwlarrUrl, "http://prowlarr.test"); _world.Settings.Set(SettingKeys.ProwlarrApiKey, "key"); }
    public void Dispose() => _world.Dispose();
    private SourceRegistry? _sources;
    private TorrentUpgradeService Service(MakiDbContext db) => new(db, new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)), _releases, _world.Inbox, _world.Settings, _clock, _store.Provider(), NullLogger<TorrentUpgradeService>.Instance, _sources, _sources is null ? null : new SourceAvailability(_world.Settings, _sources));
    private int Chapter(decimal number, int? volume, bool withFile = true, bool wanted = true, Action<ChapterFile>? file = null, string language = "en") {
        var (chapterId, _) = _world.Chapter(number, file, withFile, wanted);
        using var db = _world.Db.NewContext();
        var chapter = db.Chapters.Single(c => c.Id == chapterId);
        chapter.Volume = volume;
        chapter.Language = language;
        db.SaveChanges();
        return chapterId;
    }
    private async Task<SeriesVolumeSearchResult> SearchAsync(bool respectInterval = false, bool ignoreGlobalSwitch = false) { using var db = _world.Db.NewContext(); return await Service(db).SearchSeriesAsync(_world.SeriesId, default, respectInterval, ignoreGlobalSwitch); }
    private async Task<SeriesVolumeSearchResult> VolumeFirstSearchAsync() { using var db = _world.Db.NewContext(); return await Service(db).SearchSeriesAsync(_world.SeriesId, default, volumeFirst: true); }
    private void NothingOnDisk() {
        _world.Db.Do(db =>
{
db.Chapters.RemoveRange(db.Chapters); db.ChapterFiles.RemoveRange(db.ChapterFiles);
});
        Chapter(1, 1, withFile: false);
        Chapter(2, 1, withFile: false);
    }
    [Fact] public async Task The_volume_first_setting_leaves_the_upgrade_search_alone() {
        _world.Settings.Set(SettingKeys.DownloadsVolumeFirst, "true");
        Chapter(1, 1, file: f => f.Trusted = true);
        Chapter(2, 1, withFile: false);
        Equal(VolumeSearchReasons.NothingBelowCutoff, (await SearchAsync()).Reason);
        NothingOnDisk();
        Equal(VolumeSearchReasons.NothingBelowCutoff, (await SearchAsync()).Reason);
    }
    [Fact] public async Task A_volume_first_search_looks_for_a_series_with_no_files_and_marks_what_it_leaves() {
        NothingOnDisk();
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        var result = await VolumeFirstSearchAsync();
        True(result.Searched);
        NotNull(result.ProposalId);
        using var db = _world.Db.NewContext();
        True(db.TorrentProposals.Single().VolumeFirst);
    }
    [Fact] public async Task A_volume_first_search_follows_the_upgrade_eligibility_of_the_profile() {
        NothingOnDisk();
        _world.Db.Do(db => db.UpgradeProfiles.Single().UpgradesEnabled = false);
        Equal(VolumeSearchReasons.ProfileDisabled, (await VolumeFirstSearchAsync()).Reason);
        _world.Db.Do(db =>
{
var profile = db.UpgradeProfiles.Single(); profile.UpgradesEnabled = true; profile.Cutoff = QualityTier.Official;
});
        Equal(VolumeSearchReasons.Cutoff, (await VolumeFirstSearchAsync()).Reason);
        Empty(_releases.Queries);
    }
    [Fact] public async Task With_the_upgrade_switches_off_a_volume_first_search_only_proposes() {
        NothingOnDisk();
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "false");
        AutoApprove(true, 5L * 1024 * 1024 * 1024);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        var result = await VolumeFirstSearchAsync();
        Empty(_releases.Grabs);
        NotNull(result.ProposalId);
        using var db = _world.Db.NewContext();
        var row = db.TorrentProposals.Single();
        True(row.VolumeFirst);
        Contains(SpanVerdictReasons.UpgradesDisabled, row.ReasonsJson);
    }
    [Fact] public async Task A_manual_search_judges_releases_that_only_add_chapters_while_volume_first_is_on() {
        Chapter(1, 1, file: f => f.Trusted = true);
        Chapter(2, 1, withFile: false);
        Equal(VolumeSearchReasons.NothingBelowCutoff, (await SearchAsync(ignoreGlobalSwitch: true)).Reason);
        _world.Settings.Set(SettingKeys.DownloadsVolumeFirst, "true");
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        var manual = await SearchAsync(ignoreGlobalSwitch: true);
        True(manual.Searched);
        NotNull(manual.ProposalId);
        using var db = _world.Db.NewContext();
        False(db.TorrentProposals.Single().VolumeFirst);
    }
    private void MarkPending(TimeSpan age) { using var db = _world.Db.NewContext(); db.Series.Single().VolumeFirstPendingAt = _clock.GetUtcNow().UtcDateTime - age; db.SaveChanges(); }
    private DateTime? PendingMark() { using var db = _world.Db.NewContext(); return db.Series.Single().VolumeFirstPendingAt; }
    [Fact] public async Task A_bulk_added_series_is_due_for_its_search_for_a_day() {
        MarkPending(Hours(23));
        using (var db = _world.Db.NewContext()) { Equal([_world.SeriesId], await Service(db).VolumeFirstDueAsync(5, default)); }
        MarkPending(Hours(25));
        using (var db = _world.Db.NewContext()) { Empty(await Service(db).VolumeFirstDueAsync(5, default)); }
        Null(PendingMark());
    }
    [Fact] public async Task A_bulk_added_series_loses_its_mark_once_searched() {
        NothingOnDisk();
        MarkPending(Hours(1));
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        using (var db = _world.Db.NewContext()) { var result = await Service(db).SearchPendingVolumeFirstAsync(_world.SeriesId, default); NotNull(result.ProposalId); }
        Null(PendingMark());
    }
    [Fact] public async Task A_volume_first_search_still_needs_an_indexer_and_a_profile() {
        NothingOnDisk();
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "");
        Equal(VolumeSearchReasons.NoIndexer, (await VolumeFirstSearchAsync()).Reason);
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "key");
        _world.Db.Do(db => db.Series.Single().UpgradeProfileId = null);
        Equal(VolumeSearchReasons.NoProfile, (await VolumeFirstSearchAsync()).Reason);
        Empty(_releases.Queries);
    }
    [Fact] public async Task Only_a_series_that_can_take_a_volume_is_marked_for_volume_first() {
        NothingOnDisk();
        True(await CanTakeVolumesAsync());
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "");
        False(await CanTakeVolumesAsync());
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "key");
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "false");
        True(await CanTakeVolumesAsync());
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        _world.Db.Do(db => db.UpgradeProfiles.Single().UpgradesEnabled = false);
        False(await CanTakeVolumesAsync());
        _world.Db.Do(db =>
{
var profile = db.UpgradeProfiles.Single(); profile.UpgradesEnabled = true; profile.Cutoff = QualityTier.Official;
});
        False(await CanTakeVolumesAsync());
        _world.Db.Do(db => db.Series.Single().UpgradeProfileId = null);
        False(await CanTakeVolumesAsync());
    }
    private async Task<bool> CanTakeVolumesAsync() { using var db = _world.Db.NewContext(); return await Service(db).VolumeFirstCanTakeVolumesAsync(_world.SeriesId, default); }
    [Fact] public async Task A_volume_release_for_a_series_with_nothing_yet_is_only_considered_when_additions_are_judged() {
        Chapter(1, 1, withFile: false);
        Chapter(2, 1, withFile: false);
        var upgrade = await EvaluateAsync("Kaguya v01 (2022) (Digital) (1r0n)");
        var additions = await EvaluateAsync("Kaguya v01 (2022) (Digital) (1r0n)", judgeAdditions: true);
        Equal(SpanOutcome.Ignore, upgrade.Verdict.Outcome);
        NotEqual(SpanOutcome.Ignore, additions.Verdict.Outcome);
    }
    private async Task<TorrentCandidateView> EvaluateAsync(string title, long size = 100L * 1024 * 1024, bool judgeAdditions = false) { using var db = _world.Db.NewContext(); return (await Service(db).EvaluateAsync(_world.SeriesId, [FakeReleases.Release(title, size)], default, judgeAdditions)).Single(); }
    private Dictionary<int, bool> WantedFlags() { using var db = _world.Db.NewContext(); return db.Chapters.AsNoTracking().ToDictionary(c => c.Id, c => c.Wanted); }
    [Fact] public async Task A_release_that_would_parse_with_a_language_switched_off_says_so() {
        Chapter(1, 1);
        var french = await EvaluateAsync("Kaguya T01 (1r0n)");
        var frenchDigital = await EvaluateAsync("Kaguya T01 (Digital) (1r0n)");
        var english = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        Equal(SpanOutcome.Ignore, french.Verdict.Outcome);
        Contains(SpanVerdictReasons.MarkersOff, french.Verdict.Reasons);
        True(frenchDigital.WholeSeries);
        Contains(SpanVerdictReasons.MarkersOff, frenchDigital.Verdict.Reasons);
        DoesNotContain(SpanVerdictReasons.MarkersOff, english.Verdict.Reasons);
    }
    private void Finish(int chapterId) {
        using var db = _world.Db.NewContext();
        var at = DateTime.UtcNow.AddDays(-1);
        db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = _world.SeriesId, ChapterId = chapterId, Completed = true, StartedAt = at, UpdatedAt = at, CompletedAt = at, });
        db.SaveChanges();
    }
    [Fact] public async Task Under_unread_only_a_read_chapter_counts_as_met() {
        var read = Chapter(1, 1);
        Chapter(2, 1);
        Finish(read);
        Equal(2, (await EvaluateAsync("Kaguya v01 (Digital) (1r0n)")).Verdict.UpgradeCount);
        _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true");
        var v = (await EvaluateAsync("Kaguya v01 (Digital) (1r0n)")).Verdict;
        Equal((1, 1), (v.UpgradeCount, v.AlreadyMetCount));
    }
    [Fact] public async Task Under_unread_only_a_series_read_to_the_end_is_not_searched() { _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true"); Finish(Chapter(1, 1)); Finish(Chapter(2, 1)); Equal(VolumeSearchReasons.NothingBelowCutoff, (await SearchAsync()).Reason); Empty(_releases.Queries); }
    [Fact] public async Task Chapter_states_follow_the_file_the_profile_and_the_wanted_flag() {
        var below = Chapter(1, 1);
        Chapter(2, 1, file: f => f.Tier = QualityTier.Volume);
        Chapter(3, 1, file: f => f.Trusted = true);
        Chapter(4, 1, withFile: false, wanted: true);
        Chapter(5, 1, withFile: false, wanted: false);
        var view = await EvaluateAsync("Kaguya v01 + 006-007 (Digital) (1r0n)");
        var v = view.Verdict;
        True(view.TitleMatched);
        Equal(QualityTier.Volume, view.Tier);
        Equal((1, 2, 1, 1, 2), (v.UpgradeCount, v.AlreadyMetCount, v.MissingCount, v.SkippedCount, v.UnknownCount));
        using var db = _world.Db.NewContext();
        Equal([db.Chapters.Single(c => c.Id == below).ChapterFileId!.Value], v.ReplacedFileIds);
        Equal(SpanOutcome.Proposal, v.Outcome);
        Contains(SpanVerdictReasons.UnknownChapters, v.Reasons);
    }
    [Fact] public async Task Volume_mapping_comes_from_the_chapter_column_and_from_an_existing_volume_file() {
        Chapter(1, 1);
        Chapter(2, 1);
        var volumeFile = Combine(_world.Library, "Series", "Kaguya v02.cbz");
        Directory.CreateDirectory(GetDirectoryName(volumeFile)!);
        using (var zip = ZipFile.Open(volumeFile, ZipArchiveMode.Create)) { zip.CreateEntry("Kaguya - c003 - p001.png"); zip.CreateEntry("Kaguya - c004 - p001.png"); }
        int volumeFileId;
        using (var db = _world.Db.NewContext()) {
            var row = new ChapterFile { SeriesId = _world.SeriesId, RelativePath = "Series/Kaguya v02.cbz", SourceName = "rescan", Tier = QualityTier.Aggregator, MeasuredAtUtc = DateTime.UtcNow, MedianWidth = 800, PageCount = 40, DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(row);
            db.SaveChanges();
            volumeFileId = row.Id;
        }
        Chapter(3, null, withFile: false);
        Chapter(4, null, withFile: false);
        _world.Db.Do(db =>
{
foreach (var chapter in db.Chapters.Where(c => c.Number == 3 || c.Number == 4)) { chapter.ChapterFileId = volumeFileId; }
});
        var known = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        var unknown = await EvaluateAsync("Kaguya v01-03 (Digital) (1r0n)");
        DoesNotContain(SpanVerdictReasons.VolumeSpanUnknown, known.Verdict.Reasons);
        Equal(4, known.Verdict.UpgradeCount);
        Contains(volumeFileId, known.Verdict.ReplacedFileIds);
        Contains(SpanVerdictReasons.VolumeSpanUnknown, unknown.Verdict.Reasons);
    }
    [Fact] public async Task Chapter_rows_without_a_volume_take_it_from_the_mangadex_map() {
        foreach (var number in new[] { 1m, 2m, 3m, 4m }) { Chapter(number, null); }
        var unmapped = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        MangaDexMap(() => new Dictionary<decimal, int> { [1] = 1, [2] = 1, [3] = 2, [4] = 2 });
        var mapped = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        Equal(0, unmapped.Verdict.UpgradeCount);
        DoesNotContain(SpanVerdictReasons.VolumeSpanUnknown, mapped.Verdict.Reasons);
        Equal(4, mapped.Verdict.UpgradeCount);
        All(StoredVolumes().Values, Null);
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task A_switched_off_mangadex_mapping_or_source_is_not_asked(bool sourceOff) {
        foreach (var number in new[] { 1m, 2m, 3m, 4m }) { Chapter(number, null); }
        var calls = 0;
        MangaDexMap(() => { calls++; return new Dictionary<decimal, int> { [1] = 1, [2] = 1, [3] = 2, [4] = 2 }; }, mappingEnabled: sourceOff);
        if (sourceOff) { _world.Settings.Set(SettingKeys.SourcesDisabled, "mangadex"); }
        var view = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        Equal(0, view.Verdict.UpgradeCount);
        Equal(0, calls);
    }
    private void MangaDexMap(Func<IReadOnlyDictionary<decimal, int>> map, bool mappingEnabled = true) {
        var uuid = Guid.NewGuid().ToString();
        _world.Db.Do(db =>
{
db.SourceMappings.Add(new SourceMapping { SeriesId = _world.SeriesId, SourceName = "mangadex", SourceSeriesId = uuid, Url = $"https://mangadex.org/title/{uuid}", Enabled = mappingEnabled });
});
        _sources = new SourceRegistry([new FakeSource { Name = "mangadex", OnChapterVolumes = id => id == uuid ? map() : new Dictionary<decimal, int>() }]);
    }
    private Dictionary<decimal, int?> StoredVolumes() { using var db = _world.Db.NewContext(); return db.Chapters.Where(c => c.SeriesId == _world.SeriesId).ToDictionary(c => c.Number!.Value, c => c.Volume); }
    [Fact] public async Task A_volume_the_library_already_knows_outranks_the_mangadex_map() {
        Chapter(1, 1);
        Chapter(2, 1);
        Chapter(3, null);
        Chapter(4, null);
        MangaDexMap(() => new Dictionary<decimal, int> { [1] = 2, [2] = 2, [3] = 2, [4] = 2 });
        var view = await EvaluateAsync("Kaguya v02 (Digital) (1r0n)");
        Equal(2, view.Verdict.UpgradeCount);
        Equal(new Dictionary<decimal, int?> { [1] = 1, [2] = 1, [3] = null, [4] = null }, StoredVolumes());
    }
    [Fact] public async Task A_chapter_the_mangadex_map_leaves_out_stays_without_a_volume() {
        foreach (var number in new[] { 1m, 2m, 3m, 4m }) { Chapter(number, null); }
        MangaDexMap(() => new Dictionary<decimal, int> { [1] = 1, [2] = 1, [3] = 2 });
        var view = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        Equal(3, view.Verdict.UpgradeCount);
    }
    public static TheoryData<Exception> MangaDexFailures() => [new Maki.Core.Http.RateLimitException("Rate limited by api.mangadex.org (HTTP 429)"), new HttpRequestException("503"), new JsonException("odd answer"), new TaskCanceledException("timeout")];
    [Theory] [MemberData(nameof(MangaDexFailures))]
    public async Task A_failed_mangadex_read_costs_the_verdict_the_map_and_is_tried_again(Exception failure) {
        foreach (var number in new[] { 1m, 2m, 3m, 4m }) { Chapter(number, null); }
        var calls = 0;
        MangaDexMap(() => ++calls == 1 ? throw failure : new Dictionary<decimal, int> { [1] = 1, [2] = 1, [3] = 2, [4] = 2 });
        var failed = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        var recovered = await EvaluateAsync("Kaguya v01-02 (Digital) (1r0n)");
        Equal(0, failed.Verdict.UpgradeCount);
        Equal(4, recovered.Verdict.UpgradeCount);
        All(StoredVolumes().Values, Null);
    }
    [Fact] public async Task A_chapter_read_off_a_trailing_number_is_at_most_a_proposal() { Chapter(2, 1); var view = await EvaluateAsync("Kaguya 2 (Digital) (1r0n)"); Equal(SpanOutcome.Proposal, view.Verdict.Outcome); Contains(SpanVerdictReasons.TrailingNumber, view.Verdict.Reasons); Equal(1, view.Verdict.UpgradeCount); }
    [Fact] public async Task Without_english_the_verdict_judges_only_the_language_with_the_most_files() {
        Action<ChapterFile> Named(string suffix) => f => f.RelativePath = f.RelativePath.Replace(".cbz", $" [{suffix}].cbz");
        Chapter(1, 1, file: Named("es"), language: "es");
        Chapter(2, 1, withFile: false, language: "es");
        Chapter(3, 1, withFile: false, language: "es");
        var fr1 = Chapter(1, 1, file: Named("fr"), language: "fr");
        var fr2 = Chapter(2, 1, file: Named("fr"), language: "fr");
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)"));
        var view = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        await SearchAsync();
        using var db = _world.Db.NewContext();
        var frFiles = db.Chapters.Where(c => c.Id == fr1 || c.Id == fr2).Select(c => c.ChapterFileId!.Value).ToHashSet();
        Equal("fr", view.Language);
        Equal((2, 0), (view.Verdict.UpgradeCount, view.Verdict.MissingCount));
        Equal(frFiles, view.Verdict.ReplacedFileIds.ToHashSet());
        var info = TorrentUpgradeInfo.Parse(Single(_releases.Grabs).Info)!;
        Equal("fr", info.Language);
        Equal(frFiles, info.ReplacedFileIds.ToHashSet());
    }
    [Fact] public void A_file_count_tie_goes_to_the_language_with_more_rows_then_to_ordinal_order() {
        List<Chapter> Rows(params (string Language, int? FileId)[] rows) => [.. rows.Select((r, i) => new Chapter { Id = i + 1, Number = i + 1, Language = r.Language, ChapterFileId = r.FileId })];
        Equal("fr", TorrentUpgradeRules.PrimaryLanguage(Rows(("es", 1), ("fr", 2), ("fr", null))).Language);
        Equal("de", TorrentUpgradeRules.PrimaryLanguage(Rows(("fr", 1), ("de", 2))).Language);
        Equal("en", TorrentUpgradeRules.PrimaryLanguage(Rows(("fr", 1), ("fr", 2), ("en", null))).Language);
    }
    [Fact] public async Task No_profile_ignores_every_release() {
        Chapter(1, 1);
        _world.Db.Do(db => db.Series.Single().UpgradeProfileId = null);
        var view = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        Equal(SpanOutcome.Ignore, view.Verdict.Outcome);
        Equal([SpanVerdictReasons.NoProfile], view.Verdict.Reasons);
    }
    [Fact] public async Task An_auto_grab_goes_through_the_release_service_as_an_upgrade_with_no_user() {
        Chapter(1, 1);
        Chapter(2, 1);
        Chapter(3, 2);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)"));
        var wanted = WantedFlags();
        var result = await SearchAsync();
        Equal("", Single(_releases.Queries).Query);
        var grab = Single(_releases.Grabs);
        Equal(DownloadOrigin.Upgrade, grab.Origin);
        Null(grab.UserId);
        var info = TorrentUpgradeInfo.Parse(grab.Info)!;
        Equal(2, info.ReplacedFileIds.Count);
        Equal(_world.ProfileId, info.ProfileId);
        Equal(1001, result.Grabbed);
        Null(result.ProposalId);
        Equal(wanted, WantedFlags());
    }
    [Fact] public async Task An_auto_grab_skips_a_release_nobody_seeds_for_one_that_is_seeded() {
        Chapter(1, 1);
        Chapter(2, 1);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", seeders: 0, guid: "dead"));
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (LuCaZ)", seeders: 3, guid: "alive"));
        await SearchAsync();
        Equal("alive", Single(_releases.Grabs).Release.Guid);
    }
    [Fact] public async Task An_auto_grab_with_no_seeders_at_all_grabs_nothing() { Chapter(1, 1); _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", seeders: 0)); var result = await SearchAsync(); Empty(_releases.Grabs); Null(result.Grabbed); }
    [Theory] [InlineData("Kaguya v01-03 (Digital) (1r0n)", true)]
    [InlineData("Kaguya v02 (Digital) (1r0n)", false)]
    public async Task A_release_overlapping_a_torrent_still_downloading_is_not_grabbed(string active, bool overlaps) {
        Chapter(1, 1);
        Chapter(2, 1);
        Chapter(3, 2);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (LuCaZ)", guid: "next"));
        _world.Db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, Protocol = AcquisitionProtocol.Torrent, Status = QueueStatus.Downloading, QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Upgrade, Title = active, ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("active", active, "Nyaa", "abc")) });
});
        await SearchAsync();
        Equal(overlaps ? 0 : 1, _releases.Grabs.Count);
    }
    [Theory] [InlineData("v01-03", "v03", true)]
    [InlineData("v01", "v02", false)]
    [InlineData("c001-010", "c011-020", false)]
    [InlineData("c001-010", "c010", true)]
    [InlineData("v01", "c005", true)]
    [InlineData("", "v02", true)]
    public void Release_spans_overlap_only_when_they_can_share_a_chapter(string a, string b, bool overlaps) {
        static ReleaseSpan Span(string s) => ReleaseTitleParser.Parse(("Kaguya " + s + " (Digital)").Trim()).Span;
        Equal(overlaps, TorrentUpgradeRules.Overlaps(Span(a), Span(b)));
        Equal(overlaps, TorrentUpgradeRules.Overlaps(Span(b), Span(a)));
    }
    private void AddLibrarySeries(string title) {
        using var db = _world.Db.NewContext();
        var rootFolderId = db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId;
        db.Series.Add(new Series { Title = title, SortTitle = title.ToLowerInvariant(), FolderName = title, RootFolderId = rootFolderId, Added = Utc(2026, 1, 1) });
        db.SaveChanges();
    }
    [Fact] public async Task A_release_naming_a_related_series_is_ignored_with_its_own_reason() {
        Chapter(1, 1);
        Chapter(2, 1);
        _world.Db.Do(db => db.Series.Single(s => s.Id == _world.SeriesId).MangaBakaId = 4323);
        _store.Related[4323] = ["Kaguya Gaiden", "Unrelated Title"];
        var spinOff = await EvaluateAsync("Kaguya Gaiden v01 (Digital) (1r0n)");
        var own = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        False(spinOff.TitleMatched);
        Equal(SpanOutcome.Ignore, spinOff.Verdict.Outcome);
        Equal([SpanVerdictReasons.TitleRelatedSeries], spinOff.Verdict.Reasons);
        Equal("Kaguya Gaiden", spinOff.RivalTitle);
        True(own.TitleMatched);
        Null(own.RivalTitle);
        _releases.Results.Add(FakeReleases.Release("Kaguya Gaiden v01 (Digital) (1r0n)"));
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)"));
        await SearchAsync();
        Equal("Kaguya v01 (Digital) (1r0n)", Single(_releases.Grabs).Release.Title);
    }
    [Fact] public async Task Another_library_series_is_a_rival_when_there_is_no_dump() {
        Chapter(1, 1);
        AddLibrarySeries("Kaguya Gaiden");
        var spinOff = await EvaluateAsync("Kaguya Gaiden v01 (Digital) (1r0n)");
        var own = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        False(spinOff.TitleMatched);
        Equal("Kaguya Gaiden", spinOff.RivalTitle);
        True(own.TitleMatched);
    }
    private void AutoApprove(bool on, long? ceilingBytes = null) {
        _world.Settings.Set(SettingKeys.UpgradesAutoApprove, on ? "true" : "false");
        if (ceilingBytes is { } bytes) { _world.Settings.Set(SettingKeys.UpgradesAutoApproveMaxBytes, bytes.ToString()); }
    }
    [Fact] public async Task A_proposal_the_rule_allows_is_approved_at_once_when_automatic_approval_is_on() {
        Chapter(1, 1);
        AutoApprove(true, 2L * 1024 * 1024 * 1024);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        var result = await SearchAsync();
        var grab = Single(_releases.Grabs);
        Equal(DownloadOrigin.Upgrade, grab.Origin);
        True(TorrentUpgradeInfo.Parse(grab.Info)!.AutoApproved);
        NotNull(result.Grabbed);
        Null(result.ProposalId);
        using var db = _world.Db.NewContext();
        var row = db.TorrentProposals.Single();
        Equal(TorrentProposalStatus.Accepted, row.Status);
        Null(row.ResolvedByUserId);
    }
    [Fact]
    public async Task A_release_over_the_ceiling_stays_a_proposal_even_with_automatic_approval_on() { Chapter(1, 1); AutoApprove(true, 100L * 1024 * 1024); _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024)); var result = await SearchAsync(); Empty(_releases.Grabs); NotNull(result.ProposalId); }
    private int PendingProposal(string title, string reasonsJson, long sizeBytes) {
        using var db = _world.Db.NewContext();
        var row = new TorrentProposal {
            SeriesId = _world.SeriesId, ReleaseGuid = title, Title = title, Indexer = "Nyaa", SizeBytes = sizeBytes,
            ReasonsJson = reasonsJson, Status = TorrentProposalStatus.Pending, CreatedAtUtc = DateTime.UtcNow,
            ReleaseInfoJson = JsonSerializer.Serialize(FakeReleases.Release(title, sizeBytes), QualitySnapshot.Json)
        };
        db.TorrentProposals.Add(row);
        db.SaveChanges();
        return row.Id;
    }
    private async Task<int> SweepAsync() { using var db = _world.Db.NewContext(); return await Service(db).AutoApprovePendingAsync(default); }
    [Fact] public async Task The_sweep_approves_the_pending_proposals_the_rule_allows_and_leaves_the_rest() {
        Chapter(1, 1);
        AutoApprove(true, 5L * 1024 * 1024 * 1024);
        var allowed = PendingProposal("Kaguya (2021) (Digital) (danke-Empire)", "[\"whole_series_pack\"]", 800L * 1024 * 1024);
        var unsure = PendingProposal("Kaguya v02 (Digital) (1r0n)", "[\"unknown_chapters\"]", 100L * 1024 * 1024);
        var notDigital = PendingProposal("Kaguya vol 3 scans", "[\"whole_series_pack\"]", 100L * 1024 * 1024);
        Equal(1, await SweepAsync());
        Equal("Kaguya (2021) (Digital) (danke-Empire)", Single(_releases.Grabs).Release.Title);
        using var db = _world.Db.NewContext();
        Equal(TorrentProposalStatus.Accepted, db.TorrentProposals.Single(p => p.Id == allowed).Status);
        Equal(TorrentProposalStatus.Pending, db.TorrentProposals.Single(p => p.Id == unsure).Status);
        Equal(TorrentProposalStatus.Pending, db.TorrentProposals.Single(p => p.Id == notDigital).Status);
    }
    [Fact] public async Task The_sweep_leaves_a_proposal_whose_chapters_were_all_read_since() {
        Finish(Chapter(1, 1));
        AutoApprove(true, 5L * 1024 * 1024 * 1024);
        var proposal = PendingProposal("Kaguya (2021) (Digital) (danke-Empire)", "[\"whole_series_pack\"]", 800L * 1024 * 1024);
        _world.Settings.Set(SettingKeys.UpgradesUnreadOnly, "true");
        Equal(0, await SweepAsync());
        Empty(_releases.Grabs);
        using var db = _world.Db.NewContext();
        Equal(TorrentProposalStatus.Pending, db.TorrentProposals.Single(p => p.Id == proposal).Status);
    }
    [Fact] public async Task A_manual_search_with_the_switches_off_never_approves_on_its_own() {
        Chapter(1, 1);
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "false");
        AutoApprove(true, 5L * 1024 * 1024 * 1024);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        var result = await SearchAsync(ignoreGlobalSwitch: true);
        Empty(_releases.Grabs);
        NotNull(result.ProposalId);
    }
    [Fact] public async Task The_sweep_does_nothing_when_automatic_approval_is_off() { Chapter(1, 1); AutoApprove(false); PendingProposal("Kaguya (2021) (Digital) (danke-Empire)", "[\"whole_series_pack\"]", 100L * 1024 * 1024); Equal(0, await SweepAsync()); Empty(_releases.Grabs); }
    [Fact] public void Expired_volume_maps_are_swept_and_fresh_ones_kept() {
        var now = DateTimeOffset.UtcNow;
        var stale = ("sweep-test", Guid.NewGuid().ToString("N"));
        var fresh = ("sweep-test", Guid.NewGuid().ToString("N"));
        TorrentUpgradeService.VolumeMaps[stale] = (now - Hours(13), new Dictionary<decimal, int>());
        TorrentUpgradeService.VolumeMaps[fresh] = (now - Hours(1), new Dictionary<decimal, int>());
        True(TorrentUpgradeService.DropExpiredVolumeMaps(now) >= 1);
        False(TorrentUpgradeService.VolumeMaps.ContainsKey(stale));
        True(TorrentUpgradeService.VolumeMaps.TryRemove(fresh, out _));
    }
    [Fact] public async Task The_sweep_approves_a_bounded_number_per_run() {
        Chapter(1, 1);
        AutoApprove(true, 5L * 1024 * 1024 * 1024);
        for (var i = 0; i < TorrentUpgradeService.MaxAutoApprovalsPerSweep + 3; i++) {
            PendingProposal($"Kaguya (2021) (Digital) (danke-Empire) [r{(char)('a' + i)}]", "[\"whole_series_pack\"]", 100L * 1024 * 1024);
        }
        Equal(TorrentUpgradeService.MaxAutoApprovalsPerSweep, await SweepAsync());
    }
    [Theory] [InlineData("Kaguya (2021) (Digital) (danke-Empire)")]
    [InlineData("Kaguya (2021) (Digital) [ENG] (danke-Empire)")]
    public async Task The_sweep_judges_the_language_of_a_pending_proposal_again(string title) { Chapter(1, 1, language: "ja"); AutoApprove(true, 5L * 1024 * 1024 * 1024); PendingProposal(title, "[\"whole_series_pack\"]", 100L * 1024 * 1024); Equal(0, await SweepAsync()); Empty(_releases.Grabs); }
    [Fact] public async Task Automatic_approval_never_takes_a_release_whose_language_is_in_doubt() {
        Chapter(1, 1, language: "ja");
        AutoApprove(true, 5L * 1024 * 1024 * 1024);
        _releases.Results.Add(FakeReleases.Release("Kaguya (2021) (Digital) (danke-Empire)", size: 100L * 1024 * 1024));
        var result = await SearchAsync();
        Empty(_releases.Grabs);
        NotNull(result.ProposalId);
    }
    [Fact] public async Task An_untagged_release_for_a_japanese_series_waits_for_a_click_instead_of_replacing_its_files() {
        Chapter(1, 1, language: "ja");
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)"));
        var view = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        var result = await SearchAsync();
        Equal(SpanOutcome.Proposal, view.Verdict.Outcome);
        Equal([SpanVerdictReasons.LanguageUnknown], view.Verdict.Reasons);
        NotNull(result.ProposalId);
        Empty(_releases.Grabs);
    }
    [Fact]
    public async Task The_same_untagged_release_is_still_grabbed_for_an_english_series() { Chapter(1, 1); _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)")); var view = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)"); await SearchAsync(); Equal(SpanOutcome.AutoGrab, view.Verdict.Outcome); Single(_releases.Grabs); }
    [Fact] public async Task A_release_tagged_english_is_ignored_for_a_japanese_series() {
        Chapter(1, 1, language: "ja");
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (English)", size: 900L * 1024 * 1024));
        var view = await EvaluateAsync("Kaguya v01 (Digital) (English)");
        var result = await SearchAsync();
        Equal(SpanOutcome.Ignore, view.Verdict.Outcome);
        Equal([SpanVerdictReasons.LanguageMismatch], view.Verdict.Reasons);
        Null(result.ProposalId);
        Empty(_releases.Grabs);
        using var db = _world.Db.NewContext();
        Empty(db.TorrentProposals);
    }
    [Fact] public async Task A_japanese_release_is_judged_normally_for_a_japanese_series() { Chapter(1, 1, language: "ja"); var view = await EvaluateAsync("Kaguya v01 (Digital) (Japanese)"); Equal(SpanOutcome.AutoGrab, view.Verdict.Outcome); }
    [Fact] public async Task A_release_tagged_japanese_is_ignored_for_an_english_series() { Chapter(1, 1); var view = await EvaluateAsync("Kaguya v01 (Digital) [JP]"); Equal(SpanOutcome.Ignore, view.Verdict.Outcome); Equal([SpanVerdictReasons.LanguageMismatch], view.Verdict.Reasons); }
    [Theory] [InlineData("Kaguya v01 (Digital) (1r0n)")]
    [InlineData("Kaguya v01 (Digital) (English)")]
    [InlineData("Kaguya v01 (Digital) (Japanese)")]
    public async Task A_mostly_japanese_series_with_one_english_file_never_has_a_volume_replaced_unattended(string title) {
        var japanese = new[] { Chapter(1, 1, language: "ja"), Chapter(2, 1, language: "ja"), Chapter(3, 1, language: "ja") };
        Chapter(4, 1);
        _releases.Results.Add(FakeReleases.Release(title));
        var view = await EvaluateAsync(title);
        await SearchAsync();
        using var db = _world.Db.NewContext();
        var japaneseFiles = db.Chapters.Where(c => japanese.Contains(c.Id)).Select(c => c.ChapterFileId!.Value).ToHashSet();
        NotEqual(SpanOutcome.AutoGrab, view.Verdict.Outcome);
        Contains(SpanVerdictReasons.LanguageMixed, view.Verdict.Reasons);
        DoesNotContain(view.Verdict.ReplacedFileIds, japaneseFiles.Contains);
        Empty(_releases.Grabs);
    }
    [Fact] public async Task A_series_in_another_language_is_not_judged_on_language() { Chapter(1, 1, language: "fr"); var view = await EvaluateAsync("Kaguya v01 (Digital) [JP]"); Equal(SpanOutcome.AutoGrab, view.Verdict.Outcome); }
    [Fact] public async Task A_duplicate_library_entry_is_not_a_rival() { Chapter(1, 1); AddLibrarySeries("Kaguya"); True((await EvaluateAsync("Kaguya v01 (Digital) (1r0n)")).TitleMatched); }
    [Fact] public async Task A_proposal_is_written_and_announced() {
        Chapter(1, 1);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024));
        var wanted = WantedFlags();
        var result = await SearchAsync();
        Empty(_releases.Grabs);
        NotNull(result.ProposalId);
        using var db = _world.Db.NewContext();
        var row = db.TorrentProposals.Single();
        Equal(TorrentProposalStatus.Pending, row.Status);
        Contains(SpanVerdictReasons.OverBudget, row.ReasonsJson);
        Equal(1, row.UpgradeCount);
        var raised = Single(_world.Inbox.RaisedForSeries);
        Equal(InboxEventType.TorrentProposalPending, raised.Type);
        Equal($"/series/{_world.SeriesId}?tab=chapters", raised.Message.Url);
        NotNull(db.Series.Single().LastVolumeSearchUtc);
        Equal(wanted, WantedFlags());
    }
    [Fact] public async Task A_dismissed_release_is_never_proposed_or_grabbed_again() {
        Chapter(1, 1);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", size: 900L * 1024 * 1024, guid: "g1"));
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (other)", guid: "g2"));
        _world.Db.Do(db =>
{
db.TorrentProposals.AddRange(new TorrentProposal { SeriesId = _world.SeriesId, ReleaseGuid = "g1", Status = TorrentProposalStatus.Dismissed }, new TorrentProposal { SeriesId = _world.SeriesId, ReleaseGuid = "g2", Status = TorrentProposalStatus.Dismissed });
});
        var result = await SearchAsync();
        True(result.Searched);
        Null(result.ProposalId);
        Empty(_releases.Grabs);
        using var check = _world.Db.NewContext();
        All(check.TorrentProposals.ToList(), p => Equal(TorrentProposalStatus.Dismissed, p.Status));
        Empty(_world.Inbox.RaisedForSeries);
    }
    [Fact] public async Task A_pending_proposal_blocks_the_search() {
        Chapter(1, 1);
        _world.Db.Do(db =>
{
db.TorrentProposals.Add(new TorrentProposal { SeriesId = _world.SeriesId, ReleaseGuid = "g", Status = TorrentProposalStatus.Pending });
});
        var result = await SearchAsync();
        Equal(VolumeSearchReasons.PendingProposal, result.Reason);
        Empty(_releases.Queries);
    }
    [Fact] public async Task Each_rule_that_makes_a_series_ineligible_names_itself() {
        Chapter(1, 1);
        _world.Settings.Set(SettingKeys.UpgradesVolumeSearch, "false");
        Equal(VolumeSearchReasons.Disabled, (await SearchAsync()).Reason);
        _world.Settings.Set(SettingKeys.UpgradesVolumeSearch, "true");
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "false");
        Equal(VolumeSearchReasons.Disabled, (await SearchAsync()).Reason);
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        _world.Db.Do(db => db.UpgradeProfiles.Single().UpgradesEnabled = false);
        Equal(VolumeSearchReasons.ProfileDisabled, (await SearchAsync(ignoreGlobalSwitch: true)).Reason);
        _world.Db.Do(db => db.UpgradeProfiles.Single().UpgradesEnabled = true);
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "");
        Equal(VolumeSearchReasons.NoIndexer, (await SearchAsync()).Reason);
        _world.Settings.Set(SettingKeys.ProwlarrApiKey, "key");
        _world.Settings.Set(SettingKeys.IndexerBackend, "jackett");
        Equal(VolumeSearchReasons.NoIndexer, (await SearchAsync()).Reason);
        _world.Settings.Set(SettingKeys.IndexerBackend, "prowlarr");
        _world.Db.Do(db => db.Series.Single().Incognito = IncognitoMode.Full);
        _world.Settings.Set(SettingKeys.UpgradesScanIncognito, "false");
        Equal(VolumeSearchReasons.Incognito, (await SearchAsync()).Reason);
        _world.Settings.Set(SettingKeys.UpgradesScanIncognito, "true");
        _world.Db.Do(db => db.UpgradeProfiles.Single().Cutoff = QualityTier.Official);
        Equal(VolumeSearchReasons.Cutoff, (await SearchAsync()).Reason);
        _world.Db.Do(db =>
{
db.UpgradeProfiles.Single().Cutoff = QualityTier.Volume; db.ChapterFiles.Single().Trusted = true;
});
        Equal(VolumeSearchReasons.NothingBelowCutoff, (await SearchAsync()).Reason);
        _world.Db.Do(db => db.Series.Single().UpgradeProfileId = null);
        Equal(VolumeSearchReasons.NoProfile, (await SearchAsync()).Reason);
        Empty(_releases.Queries);
    }
    [Fact] public async Task The_manual_search_overrides_only_the_instance_switches() {
        Chapter(1, 1);
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "false");
        _world.Settings.Set(SettingKeys.UpgradesVolumeSearch, "false");
        Equal(VolumeSearchReasons.Disabled, (await SearchAsync()).Reason);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)"));
        var manual = await SearchAsync(ignoreGlobalSwitch: true);
        True(manual.Searched);
        Null(manual.Reason);
        Empty(_releases.Grabs);
        NotNull(manual.ProposalId);
        _world.Db.Do(db =>
{
Contains(SpanVerdictReasons.UpgradesDisabled, db.TorrentProposals.Single().ReasonsJson); db.TorrentProposals.RemoveRange(db.TorrentProposals);
});
        _world.Settings.Set(SettingKeys.ProwlarrUrl, "");
        Equal(VolumeSearchReasons.NoIndexer, (await SearchAsync(ignoreGlobalSwitch: true)).Reason);
        _world.Settings.Set(SettingKeys.ProwlarrUrl, "http://prowlarr.test");
        _world.Db.Do(db => db.UpgradeProfiles.Single().Cutoff = QualityTier.Official);
        Equal(VolumeSearchReasons.Cutoff, (await SearchAsync(ignoreGlobalSwitch: true)).Reason);
    }
    [Fact] public async Task The_weekly_interval_binds_the_job_but_not_the_manual_search() {
        Chapter(1, 1);
        _world.Db.Do(db => db.Series.Single().LastVolumeSearchUtc = _clock.Now.UtcDateTime.AddDays(-2));
        Equal(VolumeSearchReasons.Recent, (await SearchAsync(respectInterval: true)).Reason);
        using (var db = _world.Db.NewContext()) { Empty(await Service(db).CandidateSeriesAsync(default)); }
        True((await SearchAsync()).Searched);
        _clock.Now = _clock.Now.AddDays(8);
        using (var db = _world.Db.NewContext()) { Equal([_world.SeriesId], await Service(db).CandidateSeriesAsync(default)); }
    }
    [Fact] public async Task A_failed_search_is_retried_after_a_day_not_a_week() {
        Chapter(1, 1);
        _releases.SearchError = new HttpRequestException("prowlarr down");
        var result = await SearchAsync();
        Equal(VolumeSearchReasons.SearchFailed, result.Reason);
        using var db = _world.Db.NewContext();
        Equal(_clock.Now.UtcDateTime - (TorrentUpgradeService.SearchInterval - TorrentUpgradeService.RetryAfterFailure), db.Series.Single().LastVolumeSearchUtc!.Value);
        _clock.Now = _clock.Now.AddHours(23);
        using (var recent = _world.Db.NewContext()) { Empty(await Service(recent).CandidateSeriesAsync(default)); }
        _clock.Now = _clock.Now.AddHours(2);
        using var later = _world.Db.NewContext();
        Equal([_world.SeriesId], await Service(later).CandidateSeriesAsync(default));
    }
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task A_grab_the_client_holds_in_another_category_waits_the_full_interval(bool heldOutsideLabel) {
        Chapter(1, 1);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)"));
        _releases.GrabError = heldOutsideLabel ? new Maki.Core.Download.TorrentClientException(Maki.Core.Download.TorrentClientFailure.HeldOutsideLabel, "held") : new HttpRequestException("qbittorrent down");
        var result = await SearchAsync();
        Equal(VolumeSearchReasons.GrabFailed, result.Reason);
        Single(_releases.Grabs);
        using var db = _world.Db.NewContext();
        Equal(heldOutsideLabel ? _clock.Now.UtcDateTime : _clock.Now.UtcDateTime - (TorrentUpgradeService.SearchInterval - TorrentUpgradeService.RetryAfterFailure), db.Series.Single().LastVolumeSearchUtc);
        DoesNotContain(db.TorrentProposals, p => p.Status == TorrentProposalStatus.Dismissed);
    }
    private void RenameSeries(string title) { using var db = _world.Db.NewContext(); db.Series.Single().Title = title; db.SaveChanges(); }
    private void SeedEightFilesAndTwoGaps() {
        for (var n = 1; n <= 8; n++) { Chapter(n, null); }
        Chapter(9, null, withFile: false, wanted: true);
        Chapter(10, null, withFile: false, wanted: true);
    }
    [Fact] public async Task A_digital_pack_with_no_span_is_a_whole_series_proposal_that_never_auto_grabs() {
        RenameSeries("Boy Meets Maria");
        SeedEightFilesAndTwoGaps();
        _world.Settings.Set(SettingKeys.UpgradesVolumeMissingTolerance, "50");
        const string title = "Boy Meets Maria (2021) (Digital) (danke-Empire)";
        _releases.Results.Add(FakeReleases.Release(title, size: 10L * 1024 * 1024));
        var view = await EvaluateAsync(title, size: 10L * 1024 * 1024);
        var result = await SearchAsync();
        True(view.WholeSeries);
        Equal(QualityTier.Volume, view.Tier);
        Equal(SpanOutcome.Proposal, view.Verdict.Outcome);
        Equal([SpanVerdictReasons.WholeSeriesPack, SpanVerdictReasons.AddsMissingChapters], view.Verdict.Reasons);
        Equal((8, 2), (view.Verdict.UpgradeCount, view.Verdict.MissingCount));
        Empty(_releases.Grabs);
        NotNull(result.ProposalId);
        using var db = _world.Db.NewContext();
        var row = db.TorrentProposals.Single();
        Equal(8, row.UpgradeCount);
        Contains(SpanVerdictReasons.WholeSeriesPack, row.ReasonsJson);
        True(JsonSerializer.Deserialize<StoredReleaseSpan>(row.SpanJson, QualitySnapshot.Json)!.WholeSeries);
    }
    [Fact] public async Task The_same_pack_without_the_digital_tag_stays_ignored() { RenameSeries("Boy Meets Maria"); SeedEightFilesAndTwoGaps(); var view = await EvaluateAsync("Boy Meets Maria (2021) (danke-Empire)", size: 10L * 1024 * 1024); False(view.WholeSeries); Equal(SpanOutcome.Ignore, view.Verdict.Outcome); }
    [Fact] public async Task A_trailing_number_the_series_title_lacks_is_a_chapter() {
        RenameSeries("Ayakashi Triangle");
        Chapter(133, null);
        var view = await EvaluateAsync("Ayakashi Triangle 133 (2023) (Digital) (Oak)");
        True(view.TitleMatched);
        False(view.WholeSeries);
        Equal([new NumberRange(133, 133)], view.Parsed.Span.ChapterSegments);
        Equal(1, view.Verdict.UpgradeCount);
    }
    [Fact] public async Task A_trailing_number_that_ends_the_series_title_is_part_of_the_title() {
        RenameSeries("Mob Psycho 100");
        Chapter(1, null);
        Chapter(100, null);
        var view = await EvaluateAsync("Mob Psycho 100 (Digital)");
        True(view.WholeSeries);
        True(view.Parsed.Span.IsEmpty);
        Equal(2, view.Verdict.UpgradeCount);
        Contains(SpanVerdictReasons.WholeSeriesPack, view.Verdict.Reasons);
    }
    [Fact] public async Task A_sharp_file_is_still_an_upgrade_for_a_volume_under_a_tier_drop_limit() {
        _world.Db.Do(db =>
{
var profile = db.UpgradeProfiles.Single(); profile.MaxTierScoreDrop = 10; profile.ResolutionWeight = 10; profile.CompressionWeight = 10;
});
        Chapter(1, 1, file: f => { f.MedianWidth = 2000; f.MedianHeight = 3000; f.ImageFormat = "jpg"; f.Size = 90_000_000; });
        var view = await EvaluateAsync("Kaguya v01 (Digital) (1r0n)");
        Equal(1, view.Verdict.UpgradeCount);
    }
    [Fact] public async Task A_profile_that_never_stops_searches_for_volumes() {
        _world.Db.Do(db =>
{
var profile = db.UpgradeProfiles.Single();
            profile.Cutoff = QualityTier.Official;
            profile.UpgradeUntilScore = 10000;
            profile.Tiers =
            [new(QualityTier.Volume, true), new(QualityTier.Official, true), new(QualityTier.Scanlator, true, Grouped: true), new(QualityTier.Aggregator, true, Grouped: true), new(QualityTier.Unknown, true, Grouped: true)];
});
        Chapter(1, 1, file: f => f.Tier = QualityTier.Official);
        var result = await SearchAsync();
        True(result.Searched);
        Null(result.Reason);
    }
    [Fact] public async Task A_rejected_import_is_never_grabbed_again_once_the_history_is_cleared() {
        Chapter(1, 1);
        _releases.Results.Add(FakeReleases.Release("Kaguya v01 (Digital) (1r0n)", guid: "g1"));
        int itemId;
        using (var db = _world.Db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = _world.SeriesId, Protocol = AcquisitionProtocol.Torrent, Status = QueueStatus.Cancelled, QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Upgrade, ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("g1", "Kaguya v01", "Nyaa", null)) };
            item.SetError("error.download.importRejected");
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }
        True((await SearchAsync()).Searched);
        using (var db = _world.Db.NewContext()) { db.DownloadQueue.Where(q => q.Id == itemId).ExecuteDelete(); }
        True((await SearchAsync()).Searched);
        Empty(_releases.Grabs);
        using var check = _world.Db.NewContext();
        Equal(TorrentProposalStatus.Dismissed, check.TorrentProposals.Single(p => p.ReleaseGuid == "g1").Status);
    }
    [Fact] public async Task The_job_stamps_a_series_with_nothing_to_upgrade_so_it_is_not_walked_daily() {
        Chapter(1, 1, file: f => f.Trusted = true);
        Equal(VolumeSearchReasons.NothingBelowCutoff, (await SearchAsync(respectInterval: true)).Reason);
        using var db = _world.Db.NewContext();
        NotNull(db.Series.Single().LastVolumeSearchUtc);
        Empty(await Service(db).CandidateSeriesAsync(default));
        Empty(_releases.Queries);
    }
}
