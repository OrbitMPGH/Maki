using Maki.Api.Services;

namespace Maki.Api.Tests;

public class SourceDiscoveryPlannerTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlySet<(int, string)> NoneMapped = new HashSet<(int, string)>();
    private static readonly IReadOnlyDictionary<(int, string), DiscoveryState> NoStates = new Dictionary<(int, string), DiscoveryState>();
    private static readonly IReadOnlyDictionary<string, int> NoneSpent = new Dictionary<string, int>();

    private static List<DiscoveryCandidate> Series(int count, int rank = 2) =>
        [.. Enumerable.Range(1, count).Select(id => new DiscoveryCandidate(id, rank))];

    private static List<DiscoveryPair> Plan(
        IReadOnlyList<DiscoverySource> sources, IReadOnlyList<DiscoveryCandidate> series,
        IReadOnlySet<(int, string)>? mapped = null, IReadOnlyDictionary<(int, string), DiscoveryState>? states = null,
        int run = 1, int rotation = 0, bool busy = false, IReadOnlyDictionary<string, int>? spent = null) =>
        SourceDiscoveryPlanner.Plan(sources, series, mapped ?? NoneMapped, states ?? NoStates, spent ?? NoneSpent,
            Now, run, rotation, busy);

    [Fact]
    public void An_ordinary_source_takes_three_a_costly_one_takes_one()
    {
        var pairs = Plan([new("plain", false, false), new("browser", true, false)], Series(10));

        Assert.Equal(3, pairs.Count(p => p.SourceName == "plain"));
        Assert.Single(pairs, p => p.SourceName == "browser");
    }

    [Fact]
    public void Busy_downloads_halve_the_ordinary_allowance_and_stop_costly_sources()
    {
        var pairs = Plan([new("plain", false, false), new("browser", true, false)], Series(10), busy: true);

        Assert.Equal(["plain"], pairs.Select(p => p.SourceName));
    }

    [Fact]
    public void A_mapped_source_and_a_pair_not_yet_due_are_left_alone()
    {
        var states = new Dictionary<(int, string), DiscoveryState>
        {
            [(2, "s")] = new(Now.AddDays(3), 1),
            [(3, "s")] = new(Now.AddDays(-1), 1),
        };

        var pairs = Plan([new("s", false, false)], Series(3), mapped: new HashSet<(int, string)> { (1, "s") }, states: states);

        Assert.Equal([3], pairs.Select(p => p.SeriesId));
    }

    [Fact]
    public void Series_without_a_working_source_go_first_then_never_searched_then_most_overdue()
    {
        DiscoveryCandidate[] series = [new(1, 2), new(2, 2), new(3, 2), new(4, 0), new(5, 1)];
        var states = new Dictionary<(int, string), DiscoveryState>
        {
            [(1, "s")] = new(Now.AddDays(-1), 1),
            [(2, "s")] = new(Now.AddDays(-5), 1),
            [(4, "s")] = new(Now.AddDays(-1), 1),
        };

        var pairs = Plan([new("s", false, false)], series, states: states);

        Assert.Equal([4, 5, 3], pairs.Select(p => p.SeriesId));
    }

    [Fact]
    public void Every_fourth_run_the_most_overdue_recheck_gets_the_first_slot()
    {
        var states = new Dictionary<(int, string), DiscoveryState> { [(9, "s")] = new(Now.AddDays(-40), 1) };

        var reserved = Plan([new("s", false, false)], Series(9, rank: 0), states: states, run: 4);
        var ordinary = Plan([new("s", false, false)], Series(9, rank: 0), states: states, run: 5);

        Assert.Equal(9, reserved[0].SeriesId);
        Assert.DoesNotContain(ordinary, p => p.SeriesId == 9);
    }

    [Fact]
    public void Under_the_total_cap_sources_take_turns_from_a_moving_start()
    {
        var sources = Enumerable.Range(0, 30).Select(i => new DiscoverySource($"s{i:00}", false, false)).ToList();

        var first = Plan(sources, Series(10), rotation: 0);
        var later = Plan(sources, Series(10), rotation: 20);

        Assert.Equal(SourceDiscoveryPlanner.TotalPerRun, first.Count);
        // 40 picks over 30 sources: everyone gets one before anyone gets a second.
        Assert.All(first.GroupBy(p => p.SourceName), g => Assert.InRange(g.Count(), 1, 2));
        Assert.Contains(later, p => p.SourceName == "s29");
        Assert.Equal(2, later.Count(p => p.SourceName == "s20"));
    }

    [Fact]
    public void Suwayomi_sources_share_one_allowance()
    {
        var sources = Enumerable.Range(0, 5).Select(i => new DiscoverySource($"suwa{i}", false, Suwayomi: true)).ToList();

        Assert.Equal(SourceDiscoveryPlanner.SuwayomiPerRun, Plan(sources, Series(10)).Count);
    }

    [Fact]
    public void Retries_spent_this_run_and_a_pause_cap_count_against_the_allowance()
    {
        var pairs = Plan(
            [new("spent", false, false), new("paused", false, false, Cap: 0), new("probe", false, false, Cap: 1)],
            Series(10), spent: new Dictionary<string, int> { ["spent"] = 2 });

        Assert.Single(pairs, p => p.SourceName == "spent");
        Assert.DoesNotContain(pairs, p => p.SourceName == "paused");
        Assert.Single(pairs, p => p.SourceName == "probe");
    }

    [Fact]
    public void Rechecks_search_the_main_title_except_every_third()
    {
        var states = new Dictionary<(int, string), DiscoveryState>
        {
            [(2, "s")] = new(Now.AddDays(-1), 1),
            [(3, "s")] = new(Now.AddDays(-1), 3),
        };

        var pairs = Plan([new("s", false, false)], Series(3), states: states).ToDictionary(p => p.SeriesId);

        Assert.True(pairs[1].FullSearch);
        Assert.False(pairs[2].FullSearch);
        Assert.True(pairs[3].FullSearch);
    }
}

public class SourceDiscoveryGovernorTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_source_is_paused_after_five_failures_then_probed_once()
    {
        var clock = new Clock();
        var governor = new SourceDiscoveryGovernor(clock);

        for (var i = 0; i < SourceDiscoveryGovernor.PauseAfter - 1; i++)
        {
            governor.Failed("site");
        }

        Assert.Null(governor.Cap("site"));
        governor.Failed("site");
        Assert.Equal(0, governor.Cap("site"));

        clock.Now += SourceDiscoveryGovernor.FirstPause;
        Assert.Equal(1, governor.Cap("site"));
    }

    [Fact]
    public void A_failed_probe_doubles_the_pause_up_to_two_days_and_an_answer_lifts_it()
    {
        var clock = new Clock();
        var governor = new SourceDiscoveryGovernor(clock);
        for (var i = 0; i < SourceDiscoveryGovernor.PauseAfter; i++)
        {
            governor.Failed("site");
        }

        clock.Now += SourceDiscoveryGovernor.FirstPause;
        governor.Failed("site");
        clock.Now += SourceDiscoveryGovernor.FirstPause;
        Assert.Equal(0, governor.Cap("site"));
        clock.Now += SourceDiscoveryGovernor.FirstPause;
        Assert.Equal(1, governor.Cap("site"));

        // The probe fails (24 h); searches already planned when the pause began fail too and change nothing.
        for (var i = 0; i < 5; i++)
        {
            governor.Failed("site");
        }

        clock.Now += TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1);
        Assert.Equal(0, governor.Cap("site"));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(1, governor.Cap("site"));

        governor.Failed("site");
        clock.Now += SourceDiscoveryGovernor.LongestPause - TimeSpan.FromMinutes(1);
        Assert.Equal(0, governor.Cap("site"));
        clock.Now += TimeSpan.FromMinutes(1);
        governor.Failed("site");
        clock.Now += SourceDiscoveryGovernor.LongestPause;
        Assert.Equal(1, governor.Cap("site"));

        governor.Answered("site");
        Assert.Null(governor.Cap("site"));
    }
}
