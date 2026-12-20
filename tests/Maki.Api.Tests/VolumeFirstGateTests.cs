namespace Maki.Api.Tests;
public sealed class VolumeFirstGateTests : IDisposable {
    private static readonly DateTime Now = new(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly StoppedClock _clock = new(Now);
    private readonly VolumeFirstSearches _searches;
    public VolumeFirstGateTests() { _searches = new VolumeFirstSearches(_clock); _settings.Set(SettingKeys.DownloadsVolumeFirst, "true"); }
    public void Dispose() => _db.Dispose();
    private int Series(bool volumes = true) {
        var id = _db.SeedSeries();
        using var db = _db.NewContext();
        for (var n = 1; n <= 12; n++) {
            db.Chapters.Add(new Chapter { SeriesId = id, Number = n, Volume = volumes ? (n + 3) / 4 : null });
        }
        db.SaveChanges();
        return id;
    }
    private async Task<VolumeHold> CheckAsync(int seriesId) {
        using var db = _db.NewContext();
        var torrents = new TorrentUpgradeService(db, null!, null!, null!, _settings, TimeProvider.System, null!, NullLogger<TorrentUpgradeService>.Instance);
        return await new VolumeFirstGate(db, _settings, _searches, torrents, _clock).CheckAsync(seriesId, default);
    }
    private void Proposal(int seriesId, TimeSpan age, string title = "S v01-02 (Digital)", TorrentProposalStatus status = TorrentProposalStatus.Pending, bool volumeFirst = true) {
        using var db = _db.NewContext();
        db.TorrentProposals.Add(new TorrentProposal { SeriesId = seriesId, ReleaseGuid = Guid.NewGuid().ToString(), Title = title, Status = status, CreatedAtUtc = Now - age, VolumeFirst = volumeFirst });
        db.SaveChanges();
    }
    private void TorrentItem(int seriesId, QueueStatus status, TimeSpan age, string title = "S v01-02 (Digital)", bool volumeFirst = true) {
        using var db = _db.NewContext();
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, Protocol = AcquisitionProtocol.Torrent, Status = status, Title = title, QueuedAt = Now - age, UpgradeInfoJson = new TorrentUpgradeInfo { VolumeFirst = volumeFirst }.Serialize() });
        db.SaveChanges();
    }
    private static Chapter Numbered(decimal n) => new() { Number = n };
    [Fact] public async Task Nothing_is_held_when_the_setting_is_off() { _settings.Set(SettingKeys.DownloadsVolumeFirst, "false"); var id = Series(); Proposal(id, Hours(1)); using var _ = _searches.Begin(id); False((await CheckAsync(id)).Active); }
    [Fact] public async Task A_running_search_holds_every_chapter_until_it_ends() {
        var id = Series();
        var search = _searches.Begin(id);
        var hold = await CheckAsync(id);
        Equal(VolumeHoldReason.Searching, hold.Reason);
        True(hold.Holds(Numbered(500)));
        search.Dispose();
        search.Dispose();
        False((await CheckAsync(id)).Active);
        False(_searches.IsRunning(id));
    }
    [Fact] public async Task A_search_that_never_ends_stops_holding_at_the_deadline() { var id = Series(); _searches.Begin(id); _clock.Now += VolumeFirstSearches.Deadline - Mins(1); True((await CheckAsync(id)).Active); _clock.Now += Mins(2); False((await CheckAsync(id)).Active); _clock.Now = Now; }
    [Fact] public async Task An_older_search_ending_does_not_end_a_newer_one() { var id = Series(); var first = _searches.Begin(id); using var second = _searches.Begin(id); first.Dispose(); True(_searches.IsRunning(id)); }
    [Fact] public async Task A_pending_proposal_holds_only_the_chapters_its_volumes_cover() {
        var id = Series();
        Proposal(id, Hours(1));
        var hold = await CheckAsync(id);
        Equal(VolumeHoldReason.Proposal, hold.Reason);
        Equal(8m, hold.Through);
        Equal(Now + VolumeFirstGate.ProposalHold - Hours(1), hold.Until);
        True(hold.Holds(Numbered(8)));
        False(hold.Holds(Numbered(9)));
    }
    [Fact] public async Task A_release_whose_volumes_cannot_be_placed_holds_every_chapter() { var id = Series(volumes: false); Proposal(id, Hours(1)); var hold = await CheckAsync(id); Equal(VolumeHoldReason.Proposal, hold.Reason); Null(hold.Through); True(hold.Holds(Numbered(12))); }
    [Fact] public async Task A_proposal_holds_for_two_days_and_no_longer() { var recent = Series(); Proposal(recent, Hours(47)); var old = Series(); Proposal(old, Hours(49)); True((await CheckAsync(recent)).Active); False((await CheckAsync(old)).Active); }
    [Fact] public async Task An_answered_proposal_holds_nothing() { var id = Series(); Proposal(id, Hours(1), status: TorrentProposalStatus.Dismissed); False((await CheckAsync(id)).Active); }
    [Theory] [InlineData(QueueStatus.Queued, true)]
    [InlineData(QueueStatus.AwaitingImport, true)]
    [InlineData(QueueStatus.Completed, false)]
    [InlineData(QueueStatus.Failed, false)]
    [InlineData(QueueStatus.Cancelled, false)]
    public async Task A_release_still_downloading_holds_the_chapters_it_covers(QueueStatus status, bool holds) {
        var id = Series();
        TorrentItem(id, status, Hours(1));
        var hold = await CheckAsync(id);
        Equal(holds, hold.Active);
        if (holds) { Equal(VolumeHoldReason.Downloading, hold.Reason); Equal(8m, hold.Through); }
    }
    [Fact] public async Task A_bulk_add_waiting_for_the_job_holds_every_chapter_for_a_day() {
        var id = Series();
        _db.Do(db => db.Series.Single(s => s.Id == id).VolumeFirstPendingAt = Now - Hours(23));
        var hold = await CheckAsync(id);
        Equal(VolumeHoldReason.Searching, hold.Reason);
        Equal(Now + Hours(1), hold.Until);
        True(hold.Holds(Numbered(500)));
        _clock.Now += Hours(2);
        False((await CheckAsync(id)).Active);
        _clock.Now = Now;
    }
    [Fact] public async Task An_ordinary_upgrade_proposal_holds_nothing() { var id = Series(); Proposal(id, Hours(1), volumeFirst: false); False((await CheckAsync(id)).Active); }
    [Fact] public async Task An_ordinary_upgrade_download_holds_nothing() { var id = Series(); TorrentItem(id, QueueStatus.Downloading, Hours(1), volumeFirst: false); False((await CheckAsync(id)).Active); }
    [Fact] public async Task A_download_stops_holding_after_three_days() { var id = Series(); TorrentItem(id, QueueStatus.Downloading, Hours(73)); False((await CheckAsync(id)).Active); }
}
