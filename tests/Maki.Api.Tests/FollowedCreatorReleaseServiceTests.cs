using Maki.Metadata.Catalogue;
using Maki.Metadata.Tests;
namespace Maki.Api.Tests;
public sealed class FollowedCreatorReleaseServiceTests : IDisposable {
    private static readonly int ThisYear = DateTime.UtcNow.Year;
    private readonly TestDb _db = new();
    private readonly DumpDbBuilder _dump = new();
    private readonly FakeAppSettings _settings = new();
    private readonly RecordingInbox _inbox = new();
    public void Dispose() { _dump.Dispose(); _db.Dispose(); }
    public FollowedCreatorReleaseServiceTests() { _dump.AddSeries(1, "Uzumaki", year: 1998, authorsJson: """["Junji Ito"]"""); _dump.AddSeries(2, "Berserk", year: 1989, authorsJson: """["Kentaro Miura"]"""); }
    private Task RunAsync() => RunAsync(out _);
    private Task RunAsync(out CatalogueIndexCache catalogue) {
        var options = new MangaBakaDumpOptions(_dump.Path, GetTempPath());
        catalogue = new CatalogueIndexCache(options, NullLogger<CatalogueIndexCache>.Instance);
        var service = new FollowedCreatorReleaseService(_db.ScopeFactory(), _settings, catalogue, new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance), _inbox, TimeProvider.System, NullLogger<FollowedCreatorReleaseService>.Instance);
        return service.RunAsync();
    }
    private int Follower(string name, string ceiling = "erotica", CatalogueCredit[]? follows = null) { var id = _db.SeedUser(name, maxContentRating: ceiling); _db.SetUserConfig(id, (SettingKeys.DiscoverFollowing, FollowedCreatorsSpec.Serialize(new FollowedCreatorsSpec(follows ?? [])))); return id; }
    [Fact] public async Task The_first_pass_only_records_where_the_catalogue_is() { Follower("reader", follows: [new CatalogueCredit("Junji Ito")]); await RunAsync(); Empty(_inbox.Raised); Equal("2", await _settings.GetAsync(SettingKeys.DiscoverFollowingWatermark)); }
    [Fact] public async Task With_nobody_following_the_watermark_moves_without_building_the_catalogue_index() {
        Follower("reader");
        await RunAsync(out var first);
        _dump.AddSeries(10, "Dark Colors", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(11, "Uncredited", year: ThisYear);
        await RunAsync(out var second);
        False(first.IsLoaded);
        False(second.IsLoaded);
        Empty(_inbox.Raised);
        Equal("10", await _settings.GetAsync(SettingKeys.DiscoverFollowingWatermark));
    }
    [Fact] public async Task A_new_series_by_a_followed_creator_notifies_that_follower_once() {
        var reader = Follower("reader", follows: [new CatalogueCredit("Junji Ito")]);
        Follower("other", follows: [new CatalogueCredit("Kentaro Miura")]);
        await RunAsync();
        _dump.AddSeries(10, "Dark Colors", year: ThisYear, authorsJson: """["ITO, Junji"]""");
        await RunAsync();
        await RunAsync();
        var (type, message, audience) = Single(_inbox.Raised);
        Equal(InboxEventType.FollowedCreatorRelease, type);
        Equal(InboxAudience.User(reader), audience);
        Equal("inbox.followedRelease", message.Key);
        Equal("Dark Colors", message.Params!["title"]);
        Equal("/creator/Junji%20Ito?open=10", message.Url);
        Equal("10", await _settings.GetAsync(SettingKeys.DiscoverFollowingWatermark));
    }
    [Fact] public async Task A_transient_notification_write_failure_is_retried_once() {
        var reader = Follower("reader", follows: [new CatalogueCredit("Junji Ito")]);
        await RunAsync();
        _dump.AddSeries(10, "Dark Colors", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _inbox.DurableRaiseFailures = 1;
        await RunAsync();
        var (_, _, audience) = Single(_inbox.Raised);
        Equal(InboxAudience.User(reader), audience);
        Equal("10", await _settings.GetAsync(SettingKeys.DiscoverFollowingWatermark));
    }
    [Fact] public async Task A_notification_write_that_keeps_failing_does_not_hold_back_the_watermark() {
        Follower("reader", follows: [new CatalogueCredit("Junji Ito")]);
        await RunAsync();
        _dump.AddSeries(10, "Dark Colors", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _inbox.DurableRaiseFailures = int.MaxValue;
        await RunAsync();
        Empty(_inbox.Raised);
        Equal("10", await _settings.GetAsync(SettingKeys.DiscoverFollowingWatermark));
    }
    [Fact] public async Task Owned_old_and_over_the_ceiling_entries_are_left_out() {
        Follower("reader", ceiling: "safe", follows: [new CatalogueCredit("Junji Ito")]);
        _db.SeedSeries("Tomie", configure: s => s.MangaBakaId = 11);
        await RunAsync();
        _dump.AddSeries(11, "Tomie", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(12, "Backfilled Oneshot", year: 1995, authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(13, "Explicit", year: ThisYear, contentRating: "erotica", authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(14, "Announced", authorsJson: """["Junji Ito"]""");
        await RunAsync();
        var raised = Single(_inbox.Raised);
        Equal("Announced", raised.Message.Params!["title"]);
    }
    [Fact] public async Task Titles_the_reader_already_has_an_opinion_on_are_left_out() {
        var reader = Follower("reader", follows: [new CatalogueCredit("Junji Ito")]);
        var other = Follower("other", follows: [new CatalogueCredit("Junji Ito")]);
        await RunAsync();
        _dump.AddSeries(10, "Liked", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(11, "Seen", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(12, "Fresh", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _db.Do(db =>
{
db.RecommendationFeedback.AddRange(new RecommendationFeedback { UserId = reader, ProviderId = 10, Sentiment = RecommendationSentiment.Liked }, new RecommendationFeedback { UserId = reader, ProviderId = 11, Exposure = RecommendationExposure.Manga });
});
        await RunAsync();
        var mine = Single(_inbox.Raised, r => r.Audience == InboxAudience.User(reader));
        Equal("Fresh", mine.Message.Params!["title"]);
        Equal(3, _inbox.Raised.Count(r => r.Audience == InboxAudience.User(other)));
    }
    [Fact] public async Task Shortlisted_titles_are_left_out_for_that_reader_only() {
        var reader = Follower("reader", follows: [new CatalogueCredit("Junji Ito")]);
        var other = Follower("other", follows: [new CatalogueCredit("Junji Ito")]);
        await RunAsync();
        _dump.AddSeries(10, "Saved", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _dump.AddSeries(11, "Fresh", year: ThisYear, authorsJson: """["Junji Ito"]""");
        _db.Do(db =>
{
db.ShortlistEntries.Add(new ShortlistEntry { UserId = reader, MangaBakaId = 10, Title = "Saved", SavedFrom = "other", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow, });
});
        await RunAsync();
        var mine = Single(_inbox.Raised, r => r.Audience == InboxAudience.User(reader));
        Equal("Fresh", mine.Message.Params!["title"]);
        Equal(2, _inbox.Raised.Count(r => r.Audience == InboxAudience.User(other)));
    }
    [Fact] public async Task A_role_limited_follow_ignores_the_name_in_other_roles() { Follower("reader", follows: [new CatalogueCredit("Kentaro Miura", CatalogueCredits.Artist)]); await RunAsync(); _dump.AddSeries(20, "Written only", year: ThisYear, authorsJson: """["Kentaro Miura"]"""); await RunAsync(); Empty(_inbox.Raised); }
    [Fact] public async Task Many_new_titles_become_one_summary() {
        Follower("reader", follows: [new CatalogueCredit("Junji Ito"), new CatalogueCredit("Kentaro Miura")]);
        await RunAsync();
        for (var i = 0; i < FollowedCreatorReleaseService.MaxSingleNotifications + 1; i++) {
            _dump.AddSeries(30 + i, $"New {i}", year: ThisYear, authorsJson: i % 2 == 0 ? """["Junji Ito"]""" : """["Kentaro Miura"]""");
        }
        await RunAsync();
        var raised = Single(_inbox.Raised);
        Equal("inbox.followedReleases", raised.Message.Key);
        Equal(FollowedCreatorReleaseService.MaxSingleNotifications + 1, raised.Message.Params!["count"]);
    }
}
