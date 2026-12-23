using Maki.Core.Configuration;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

public class DiscoverWeeklyTests
{
    private static RankedRecommendationPick Pick(long id, int? franchise = null, long? feelSeed = null,
        params string[] tags) =>
        new(id, 0, [], tags, false, false, false, false, franchise,
            FeelSeedIds: feelSeed is long seed ? [seed] : null);

    /// <summary>A whole-shelf ranking of ids 1..n and a focused one of ids 1001..1000+m.</summary>
    private static WeeklySelectorInput Input(
        int shelf = 400, int focus = 300, IReadOnlySet<long>? excluded = null, IReadOnlySet<int>? franchises = null,
        Func<long, RankedRecommendationPick>? focusPick = null) =>
        new(
            Enumerable.Range(1, shelf).Select(i => Pick(i)).ToList(),
            [],
            Enumerable.Range(1, focus).Select(i => (focusPick ?? (id => Pick(id, feelSeed: 7)))(1000 + i)).ToList(),
            [7, 8, 9, 10],
            "Space",
            excluded ?? new HashSet<long>(),
            franchises ?? new HashSet<int>());

    private static readonly Func<long, long, bool> NeverClose = (_, _) => false;

    [Fact]
    public void A_full_week_alternates_focus_and_shelf_and_never_repeats_the_first_page()
    {
        var picks = DiscoverWeeklySelector.Select(Input(), NeverClose);

        Assert.Equal(
            [WeeklyPickSource.FocusOutside, WeeklyPickSource.ShelfBelow, WeeklyPickSource.FocusOutside,
             WeeklyPickSource.ShelfBelow, WeeklyPickSource.Wildcard],
            picks.Select(p => p.Source));
        Assert.All(picks, p => Assert.True(p.Pick.SeriesId > DiscoverWeeklySelector.FirstPage));
        // Shelf picks are the strongest below the first page.
        Assert.Equal([41L, 42L], picks.Where(p => p.Source == WeeklyPickSource.ShelfBelow).Select(p => p.Pick.SeriesId));
    }

    [Fact]
    public void Focused_picks_inside_the_reference_set_lose_to_ones_outside_it()
    {
        // The focus ranking leads with whole-shelf ids 50 and 60 (inside the top 200), then 1001...
        var input = Input() with
        {
            Focus = new[] { Pick(50, feelSeed: 7), Pick(60, feelSeed: 7) }.Concat(Input().Focus).ToList(),
        };

        var picks = DiscoverWeeklySelector.Select(input, NeverClose);

        Assert.Equal(1001, picks[0].Pick.SeriesId);
        Assert.Equal(1002, picks[2].Pick.SeriesId);
    }

    /// <summary>A whole-shelf ranking of ids 1..200 and then <paramref name="below"/>.</summary>
    private static List<RankedRecommendationPick> ShelfThen(params long[] below) =>
        [.. Enumerable.Range(1, DiscoverWeeklySelector.ReferenceSize).Select(i => Pick(i)), .. below.Select(id => Pick(id))];

    private static long[] FocusIds(IEnumerable<WeeklySelection> picks) =>
        [.. picks.Where(p => p.Source != WeeklyPickSource.ShelfBelow).Select(p => p.Pick.SeriesId)];

    [Fact]
    public void Focused_picks_follow_the_whole_shelf_ranking_and_unranked_ones_keep_the_focus_order()
    {
        var input = Input() with { Shelf = ShelfThen(1050, 1030) };

        Assert.Equal([1050L, 1030L, 1001L], FocusIds(DiscoverWeeklySelector.Select(input, NeverClose)));
    }

    [Fact]
    public void Only_the_head_of_the_focus_takes_the_readers_order()
    {
        var last = 1000 + DiscoverWeeklySelector.OwnOrderHead;
        var input = Input() with { Shelf = ShelfThen(last + 1, last) };

        Assert.Equal([last, 1001L, 1002L], FocusIds(DiscoverWeeklySelector.Select(input, NeverClose)));
    }

    [Fact]
    public void A_place_with_the_weeks_theme_keeps_a_title_with_the_theme()
    {
        // The focus has the theme on its odd places. The shelf likes two titles without it best.
        var input = Input(focusPick: id => Pick(id, feelSeed: 7, tags: id % 2 == 1 ? ["space"] : [])) with
        {
            Shelf = ShelfThen(1020, 1040, 1031, 1011),
        };

        Assert.Equal([1031L, 1020L, 1011L], FocusIds(DiscoverWeeklySelector.Select(input, NeverClose)));
    }

    [Fact]
    public void A_week_without_a_theme_takes_the_readers_order_alone()
    {
        var input = Input(focusPick: id => Pick(id, feelSeed: 7, tags: id % 2 == 1 ? ["space"] : [])) with
        {
            Shelf = ShelfThen(1020, 1040, 1031, 1011),
            FocusTerm = null,
        };

        Assert.Equal([1020L, 1040L, 1031L], FocusIds(DiscoverWeeklySelector.Select(input, NeverClose)));
    }

    [Fact]
    public void Titles_inside_the_reference_set_take_no_place_from_the_ones_outside_it()
    {
        // 150 is ranked and has the theme, so sorted along with the rest it would push 1001 behind 1002.
        var input = Input() with
        {
            Shelf = ShelfThen(),
            Focus = [Pick(1001, feelSeed: 7, tags: "space"), Pick(1002, feelSeed: 7), Pick(150, feelSeed: 7, tags: "space")],
        };

        Assert.Equal([1001L, 1002L], FocusIds(DiscoverWeeklySelector.Select(input, NeverClose)).Take(2));
    }

    [Fact]
    public void The_order_comes_from_the_ranking_the_week_may_use_and_not_from_the_visible_one()
    {
        var input = Input() with { Shelf = ShelfThen(1050), VisibleShelf = ShelfThen(1030) };

        Assert.Equal([1050L, 1001L, 1002L], FocusIds(DiscoverWeeklySelector.Select(input, NeverClose)));
    }

    [Fact]
    public void The_outside_target_is_soft_when_the_focus_only_finds_reference_titles()
    {
        var input = Input() with { Focus = [Pick(150, feelSeed: 7), Pick(160, feelSeed: 7)] };

        var picks = DiscoverWeeklySelector.Select(input, NeverClose);

        Assert.Equal(WeeklyPickSource.FocusInside, picks[0].Source);
        Assert.Equal(150, picks[0].Pick.SeriesId);
        // Both focused titles went to the focus slots, so no evidenced title is left for the wildcard.
        Assert.Equal(4, picks.Count);
    }

    [Fact]
    public void Exclusions_franchises_and_close_premises_are_kept_out_even_when_the_week_runs_short()
    {
        var focus = new[]
        {
            Pick(1001, franchise: 5, feelSeed: 7), // franchise picked within the last year
            Pick(1002, feelSeed: 7),               // earlier weekly pick
            Pick(1003, feelSeed: 7),
            Pick(1004, feelSeed: 7),               // same premise as 1003
            Pick(1005, franchise: 9, feelSeed: 7),
            Pick(1006, franchise: 9, feelSeed: 7), // same franchise as 1005
        };
        var input = Input(shelf: 40, excluded: new HashSet<long> { 1002 }, franchises: new HashSet<int> { 5 }) with
        {
            Focus = focus,
        };

        var picks = DiscoverWeeklySelector.Select(input, (a, b) => (a, b) is (1003, 1004) or (1004, 1003));

        Assert.Equal([1003L, 1005L], picks.Select(p => p.Pick.SeriesId).Order());
    }

    [Fact]
    public void The_first_page_and_its_relations_rule_out_their_franchises()
    {
        var shelf = Enumerable.Range(1, 300).Select(i => Pick(i, franchise: i == 3 ? 77 : null)).ToList();
        var input = Input() with
        {
            Shelf = shelf,
            ShelfRelated = [(900, 88)],
            Focus = [Pick(1001, franchise: 77, feelSeed: 7), Pick(1002, franchise: 88, feelSeed: 7), Pick(1003, feelSeed: 7)],
        };

        var picks = DiscoverWeeklySelector.Select(input, NeverClose);

        Assert.DoesNotContain(picks, p => p.Pick.SeriesId is 1001 or 1002);
    }

    [Fact]
    public void Saved_seeds_the_week_may_not_use_still_rule_out_the_page_the_reader_sees()
    {
        // The reader's Recommended page leads with 1001 and 1002; the week ranks without that seed.
        var visible = new[] { Pick(1001), Pick(1002) }.Concat(Enumerable.Range(3, 300).Select(i => Pick(i))).ToList();
        var input = Input(focus: 0) with { VisibleShelf = visible };

        var picks = DiscoverWeeklySelector.Select(input, NeverClose);

        Assert.DoesNotContain(picks, p => p.Pick.SeriesId is 1001 or 1002);
        Assert.Contains(picks, p => p.Pick.SeriesId == 1);
    }

    [Fact]
    public void The_wildcard_needs_a_reason_the_reader_can_check()
    {
        // No focused pick carries evidence, so the last slot is left empty rather than unexplained.
        var input = Input(focusPick: id => Pick(id)) with { Shelf = Input().Shelf.Take(40).ToList() };

        var picks = DiscoverWeeklySelector.Select(input, NeverClose);

        Assert.Equal(4, picks.Count);
        Assert.DoesNotContain(picks, p => p.Source == WeeklyPickSource.Wildcard);
    }

    [Fact]
    public void A_shortage_pass_continues_the_week_from_where_the_first_stopped()
    {
        var first = DiscoverWeeklySelector.Select(Input(shelf: 40, focus: 2), NeverClose);
        Assert.Equal(2, first.Count);

        var alternate = Input(shelf: 40) with
        {
            Focus = Enumerable.Range(1, 50).Select(i => Pick(2000 + i, feelSeed: 8)).ToList(),
        };
        var picks = DiscoverWeeklySelector.Select(alternate, NeverClose, DiscoverWeeklySelector.ShortageDepth, first);

        Assert.Equal(5, picks.Count);
        Assert.Equal(first.Select(p => p.Pick.SeriesId), picks.Take(2).Select(p => p.Pick.SeriesId));
        Assert.Equal(picks.Count, picks.Select(p => p.Pick.SeriesId).Distinct().Count());
    }

    [Fact]
    public void A_theme_reason_needs_the_week_tag_on_the_pick()
    {
        var themed = DiscoverWeeklySelector.ReasonFor(Pick(1, tags: "space"), [7, 8], "Space");
        var plain = DiscoverWeeklySelector.ReasonFor(Pick(1, tags: "Romance"), [7, 8], "Space");

        Assert.Equal((WeeklyReasons.Theme, "Space"), (themed.Key, themed.Term));
        Assert.Equal(WeeklyReasons.Shelf, plain.Key);
    }

    [Fact]
    public void A_reason_whose_titles_are_gone_falls_back_without_naming_anything()
    {
        var pick = new WeeklyPick { ReasonKey = WeeklyReasons.Feel, SupportingIds = "5,6" };

        Assert.Equal("Visible", DiscoverWeeklyService.ReasonOf(pick, new Dictionary<long, string> { [6] = "Visible" })!.Title);
        var fallback = DiscoverWeeklyService.ReasonOf(pick, new Dictionary<long, string>())!;
        Assert.Equal((WeeklyReasons.Shelf, null), (fallback.Key, fallback.Title));
    }

    // ------------------------------------------------------------------ focus rotation

    private static WeeklyFocusSeed Seed(long id, double weight, params string[] tags) => new(id, weight, tags);

    [Fact]
    public void The_interest_used_least_recently_goes_next_and_its_seeds_rotate()
    {
        var shelf = new List<WeeklyFocusSeed>();
        shelf.AddRange(Enumerable.Range(1, 6).Select(i => Seed(i, 2, "Space")));
        shelf.AddRange(Enumerable.Range(11, 3).Select(i => Seed(i, 1, "Cooking")));
        shelf.AddRange(Enumerable.Range(21, 3).Select(i => Seed(i, 1, "Other")));
        var monday = new DateOnly(2026, 12, 14);

        var week1 = DiscoverWeeklyFocus.Plan(1, monday, shelf, []);
        Assert.Equal("Space", week1[0].Term);
        Assert.Equal(4, week1[0].Seeds.Count);

        // The focus ranks as one of the app's own rows, not as seeds the reader picked.
        var request = DiscoverWeeklyService.FocusRequest(week1[0], null, RecommendationDefaultsSpec.Parse(null));
        Assert.Equal(SeedSource.Recent, request.Row);
        Assert.Equal(week1[0].Seeds, request.SeedIds);

        var history = new List<WeeklyFocusHistory> { new(monday, week1[0].Term, week1[0].Seeds) };
        var week2 = DiscoverWeeklyFocus.Plan(1, monday.AddDays(7), shelf, history);
        Assert.NotEqual("Space", week2[0].Term);

        history.Add(new(monday.AddDays(7), week2[0].Term, week2[0].Seeds));
        history.Add(new(monday.AddDays(14), week2.Count > 1 ? week2[1].Term : "x", []));
        var nextSpace = DiscoverWeeklyFocus.Plan(1, monday.AddDays(21), shelf, history)
            .First(f => f.Term == "Space");
        // The two Space titles left out in week one lead the group next time.
        Assert.Equal(2, nextSpace.Seeds.Except(week1[0].Seeds).Count());
    }

    [Fact]
    public void A_shelf_with_no_shared_interest_rotates_its_favourites()
    {
        var shelf = Enumerable.Range(1, 6).Select(i => Seed(i, i)).ToList();

        var plan = DiscoverWeeklyFocus.Plan(1, new DateOnly(2026, 12, 14), shelf, []);

        Assert.Null(plan[0].Term);
        Assert.Equal([6L, 5L, 4L, 3L], plan[0].Seeds);
        Assert.Equal([2L, 1L], plan[1].Seeds);
    }

    // ------------------------------------------------------------------ calendar

    [Theory]
    // Sunday 23:30 in Tokyo is already Monday: the new week has begun there.
    [InlineData("2026-12-20T15:30:00Z", "Asia/Tokyo", "2026-12-21")]
    [InlineData("2026-12-20T15:30:00Z", "America/New_York", "2026-12-14")]
    // The night the clocks go back in Europe still belongs to the week that started on Monday.
    [InlineData("2026-10-25T01:30:00Z", "Europe/Berlin", "2026-10-19")]
    public void The_week_is_the_readers_local_monday(string utc, string zone, string monday)
    {
        var week = DiscoverWeeklyService.WeekOf(
            DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal),
            TimeZoneInfo.FindSystemTimeZoneById(zone));

        Assert.Equal(DateOnly.Parse(monday), week.Monday);
    }

    [Fact]
    public void The_next_refresh_is_local_monday_midnight_across_a_dst_change()
    {
        // Berlin leaves summer time on Sunday 25 October 2026: Monday midnight is 23:00 UTC, not 22:00.
        var week = DiscoverWeeklyService.WeekOf(
            new DateTime(2026, 10, 21, 12, 0, 0, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));

        Assert.Equal(new DateTime(2026, 10, 25, 23, 0, 0, DateTimeKind.Utc), week.NextRefreshUtc);
    }

    // ------------------------------------------------------------------ storage

    private static DiscoverWeeklyService Service(TestDb test) =>
        new(test.ScopeFactory(), null!, null!, null!, null!, null!, null!, null!, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscoverWeeklyService>.Instance);

    private static WeeklyIssue Issue(int userId, DateOnly week, params long[] works) => new()
    {
        UserId = userId,
        WeekStart = week,
        GeneratedAtUtc = DateTime.UtcNow,
        Outcome = WeeklyIssueOutcome.Published,
        Picks = works.Select((w, i) => new WeeklyPick
        {
            UserId = userId, Position = i, WorkId = w, CatalogueId = w, ReasonKey = WeeklyReasons.Shelf,
        }).ToList(),
    };

    [Fact]
    public async Task Competing_generations_publish_one_issue_and_the_loser_reads_the_winner()
    {
        using var test = new TestDb();
        var user = test.SeedUser();
        var service = Service(test);
        var monday = new DateOnly(2026, 12, 14);

        var results = await Task.WhenAll(
            service.PublishAsync(Issue(user, monday, 1, 2, 3), default),
            service.PublishAsync(Issue(user, monday, 4, 5), default));

        Assert.Single(results, r => r.Published);
        Assert.All(results, r => Assert.Equal(results.Single(x => x.Published).Issue.Picks.Count, r.Issue.Picks.Count));
        using var db = test.NewContext();
        Assert.Equal(1, await db.WeeklyIssues.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task An_issue_short_of_signals_is_replaced_in_one_write_once_signals_arrive()
    {
        using var test = new TestDb();
        var user = test.SeedUser();
        var service = Service(test);
        var monday = new DateOnly(2026, 12, 14);
        var (empty, _) = await service.PublishAsync(
            new WeeklyIssue { UserId = user, WeekStart = monday, Outcome = WeeklyIssueOutcome.InsufficientSignals }, default);

        var (replacement, published) = await service.PublishAsync(Issue(user, monday, 7, 8), default, replaces: empty.Id);

        Assert.True(published);
        using var db = test.NewContext();
        var stored = Assert.Single(await db.WeeklyIssues.IgnoreQueryFilters().Include(i => i.Picks).ToListAsync());
        Assert.Equal((replacement.Id, WeeklyIssueOutcome.Published, 2), (stored.Id, stored.Outcome, stored.Picks.Count));
    }

    [Fact]
    public async Task A_work_is_offered_once_per_reader_but_another_reader_can_get_it()
    {
        using var test = new TestDb();
        var first = test.SeedUser("first");
        var second = test.SeedUser("second");
        var service = Service(test);

        await service.PublishAsync(Issue(first, new DateOnly(2026, 12, 7), 1, 2), default);
        var (repeat, _) = await service.PublishAsync(Issue(first, new DateOnly(2026, 12, 14), 2, 3), default);
        var (other, _) = await service.PublishAsync(Issue(second, new DateOnly(2026, 12, 14), 2, 3), default);

        Assert.Equal([3L], repeat.Picks.Select(p => p.WorkId));
        Assert.Equal([2L, 3L], other.Picks.Select(p => p.WorkId));
    }

    [Fact]
    public async Task Deleting_a_reader_removes_their_weeks_and_sightings()
    {
        using var test = new TestDb();
        var user = test.SeedUser();
        var service = Service(test);
        await service.PublishAsync(Issue(user, new DateOnly(2026, 12, 14), 1, 2), default);
        await service.RecordSightingsAsync(user, [10, 11], default);

        using (var db = test.NewContext())
        {
            await db.Users.Where(u => u.Id == user).ExecuteDeleteAsync();
        }

        using var check = test.NewContext();
        Assert.False(await check.WeeklyPicks.IgnoreQueryFilters().AnyAsync());
        Assert.False(await check.DiscoverySightings.IgnoreQueryFilters().AnyAsync());
    }

    [Fact]
    public async Task Sightings_are_per_reader_and_expire_after_ninety_days()
    {
        using var test = new TestDb();
        var a = test.SeedUser("a");
        var b = test.SeedUser("b");
        var service = Service(test);
        await service.RecordSightingsAsync(a, [10, 11, 11, -1], default);
        await service.RecordSightingsAsync(b, [10], default);

        using (var db = test.NewContext())
        {
            Assert.Equal(3, await db.DiscoverySightings.IgnoreQueryFilters().CountAsync());
            await db.DiscoverySightings.IgnoreQueryFilters().Where(x => x.UserId == a && x.MangaBakaId == 10)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenUtc, DateTime.UtcNow.AddDays(-91)));
            Assert.Equal(1, await DiscoverWeeklyService.PruneSightingsAsync(db, DateTime.UtcNow));
        }

        using var check = test.NewContext();
        Assert.Equal([(a, 11L), (b, 10L)],
            (await check.DiscoverySightings.IgnoreQueryFilters().ToListAsync())
                .Select(x => (x.UserId, x.MangaBakaId)).Order());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"sections":[{"key":"hero","enabled":false}]}""", true)]
    [InlineData("""{"sections":[{"key":"weekly","enabled":false}]}""", false)]
    public void The_schedule_skips_readers_who_switched_the_section_off(string? discover, bool due) =>
        Assert.Equal(due, DiscoverWeeklyJob.ShowsWeekly(discover));
}
