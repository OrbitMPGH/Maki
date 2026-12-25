using System.Collections.Concurrent;

namespace Maki.Api.Services;

/// <summary>One (series, source) search a discovery run will make.</summary>
/// <param name="FullSearch">Whether the alt-title and native-title fallbacks run too (<see cref="SourceDiscoverySchedule.RunsFullSearch"/>).</param>
public sealed record DiscoveryPair(int SeriesId, string SourceName, bool FullSearch);

/// <summary>A source discovery may search this run, in global priority order.</summary>
/// <param name="Cap">At most this many pairs, from <see cref="SourceDiscoveryGovernor.Cap"/>; null for no cap.</param>
public sealed record DiscoverySource(string Name, bool Costly, bool Suwayomi, int? Cap = null);

/// <summary>An eligible series and how badly it needs a source: 0 has none that works, 1 has a gap or an erroring source, 2 the rest.</summary>
public sealed record DiscoveryCandidate(int SeriesId, int Rank);

/// <summary>The parts of a <see cref="Maki.Core.Entities.SourceSearchState"/> row the planner reads.</summary>
public sealed record DiscoveryState(DateTime NextSearchAt, int NoMatchStreak);

/// <summary>
/// Picks the (series, source) pairs one discovery run searches. Every limit here is per run of the
/// half-hourly job, so the load on a site is bounded whatever the library size: a newly enabled
/// source works through a library at <see cref="OrdinaryPerRun"/> series per half hour.
/// </summary>
public static class SourceDiscoveryPlanner
{
    /// <summary>Searches per ordinary source per run. Halved (to 1) while downloads are busy.</summary>
    public const int OrdinaryPerRun = 3;

    /// <summary>
    /// Searches per run for a source whose search may cost a browser page or a FlareSolverr solve
    /// (<see cref="Maki.Core.Sources.ISource.SearchIsCostly"/>). None while downloads are busy.
    /// </summary>
    public const int CostlyPerRun = 1;

    /// <summary>Searches per run across every Suwayomi source together: they share one server.</summary>
    public const int SuwayomiPerRun = 3;

    /// <summary>Searches per run across all sources.</summary>
    public const int TotalPerRun = 40;

    /// <summary>
    /// Every this-many-th run, each source's first slot goes to its most overdue re-check, so a steady
    /// stream of never-searched series cannot starve the re-checks forever.
    /// </summary>
    public const int ReserveEvery = 4;

    public static int Allowance(DiscoverySource source, bool downloadsBusy)
    {
        var allowance = source.Costly
            ? downloadsBusy ? 0 : CostlyPerRun
            : downloadsBusy ? OrdinaryPerRun / 2 : OrdinaryPerRun;
        return source.Cap is { } cap ? Math.Min(allowance, cap) : allowance;
    }

    /// <param name="sources">Searchable sources in global priority order.</param>
    /// <param name="series">Eligible series.</param>
    /// <param name="mapped">(series id, source name) pairs that already have a mapping, enabled or not.</param>
    /// <param name="states">Search state by (series id, source name); a missing pair was never searched.</param>
    /// <param name="spent">Searches each source already spent this run (first-listing retries).</param>
    /// <param name="run">The run's number, for the overdue reserve.</param>
    /// <param name="rotation">Where the turn-taking starts, so no source is always last under the total.</param>
    public static List<DiscoveryPair> Plan(
        IReadOnlyList<DiscoverySource> sources,
        IReadOnlyList<DiscoveryCandidate> series,
        IReadOnlySet<(int SeriesId, string Source)> mapped,
        IReadOnlyDictionary<(int SeriesId, string Source), DiscoveryState> states,
        IReadOnlyDictionary<string, int> spent,
        DateTime now,
        int run,
        int rotation,
        bool downloadsBusy)
    {
        var queues = new List<(DiscoverySource Source, Queue<DiscoveryPair> Picks)>();
        foreach (var source in sources)
        {
            var allowance = Allowance(source, downloadsBusy) - spent.GetValueOrDefault(Key(source.Name));
            if (allowance <= 0)
            {
                continue;
            }

            var key = Key(source.Name);
            var due = new List<(DiscoveryCandidate Series, DiscoveryState? State)>();
            foreach (var candidate in series)
            {
                if (mapped.Contains((candidate.SeriesId, key)))
                {
                    continue;
                }

                var state = states.GetValueOrDefault((candidate.SeriesId, key));
                if (state is null || state.NextSearchAt <= now)
                {
                    due.Add((candidate, state));
                }
            }

            if (due.Count == 0)
            {
                continue;
            }

            var picks = new List<(DiscoveryCandidate Series, DiscoveryState? State)>();
            if (run % ReserveEvery == 0 &&
                due.Where(d => d.State is not null).OrderBy(d => d.State!.NextSearchAt).ThenBy(d => d.Series.SeriesId)
                    .FirstOrDefault() is { Series: not null } overdue)
            {
                picks.Add(overdue);
            }

            picks.AddRange(due
                .Where(d => !picks.Any(p => p.Series.SeriesId == d.Series.SeriesId))
                .OrderBy(d => d.Series.Rank)
                .ThenBy(d => d.State is null ? 0 : 1)
                .ThenBy(d => d.State?.NextSearchAt ?? DateTime.MinValue)
                .ThenBy(d => d.Series.SeriesId)
                .Take(allowance - picks.Count));

            queues.Add((source, new Queue<DiscoveryPair>(picks.Select(p =>
                new DiscoveryPair(p.Series.SeriesId, source.Name,
                    SourceDiscoverySchedule.RunsFullSearch(p.State is null ? null
                        : new Maki.Core.Entities.SourceSearchState { NoMatchStreak = p.State.NoMatchStreak }))))));
        }

        // Sources take one pair each in turn, from a start that moves every run, so the total and the
        // Suwayomi caps fall on different sources each time instead of always on the last ones.
        var result = new List<DiscoveryPair>();
        if (queues.Count == 0)
        {
            return result;
        }

        // What the run already spent on first-listing retries counts against both shared caps.
        var start = (int)((uint)rotation % (uint)queues.Count);
        var suwayomi = sources.Where(s => s.Suwayomi).Sum(s => spent.GetValueOrDefault(Key(s.Name)));
        var total = TotalPerRun - spent.Values.Sum();
        var progressed = true;
        while (result.Count < total && progressed)
        {
            progressed = false;
            for (var i = 0; i < queues.Count && result.Count < total; i++)
            {
                var (source, picks) = queues[(start + i) % queues.Count];
                if (picks.Count == 0 || (source.Suwayomi && suwayomi >= SuwayomiPerRun))
                {
                    continue;
                }

                result.Add(picks.Dequeue());
                suwayomi += source.Suwayomi ? 1 : 0;
                progressed = true;
            }
        }

        return result;
    }

    /// <summary>Source names compare case-insensitively everywhere else, so the planner keys them in one case.</summary>
    public static string Key(string sourceName) => sourceName.ToLowerInvariant();
}

/// <summary>
/// Run counting and a per-source pause for source discovery, in memory. A source that fails
/// <see cref="PauseAfter"/> discovery searches in a row is left alone for <see cref="FirstPause"/>,
/// then asked once; an answer lifts the pause, another failure doubles it up to <see cref="LongestPause"/>.
/// Without the probe a broken source would never be seen to recover. A restart forgets it all, which
/// costs at most a few searches. Kept apart from the match worker's failure streaks, which decide an
/// alert and must not be moved by background traffic.
/// </summary>
public sealed class SourceDiscoveryGovernor(TimeProvider time)
{
    public const int PauseAfter = 5;
    public static readonly TimeSpan FirstPause = TimeSpan.FromHours(6);
    public static readonly TimeSpan LongestPause = TimeSpan.FromHours(48);

    private sealed record Health(int Failures, DateTimeOffset? PausedUntil, TimeSpan Pause);

    private readonly ConcurrentDictionary<string, Health> _health = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _offset = Random.Shared.Next(1 << 16);
    private int _run;

    /// <summary>Counts a new run and returns its number, starting at 1.</summary>
    public int NextRun() => Interlocked.Increment(ref _run);

    /// <summary>Where a run's turn-taking starts: random per process, then one further on each run.</summary>
    public int Rotation(int run) => _offset + run;

    /// <summary>
    /// How many pairs the source may take this run: null for its normal allowance, 0 while paused, 1
    /// for the probe once a pause has run out.
    /// </summary>
    public int? Cap(string sourceName)
    {
        if (!_health.TryGetValue(sourceName, out var health) || health.PausedUntil is not { } until)
        {
            return null;
        }

        return until > time.GetUtcNow() ? 0 : 1;
    }

    public void Answered(string sourceName) => _health.TryRemove(sourceName, out _);

    public void Failed(string sourceName) =>
        _health.AddOrUpdate(sourceName,
            _ => new Health(1, null, TimeSpan.Zero),
            (_, health) =>
            {
                var now = time.GetUtcNow();
                if (health.PausedUntil is { } until)
                {
                    // Only the probe after a pause escalates it. A search that was already planned when
                    // the pause began says nothing new about the site.
                    if (until > now)
                    {
                        return health with { Failures = health.Failures + 1 };
                    }

                    var pause = TimeSpan.FromTicks(Math.Min(health.Pause.Ticks * 2, LongestPause.Ticks));
                    return health with { Failures = health.Failures + 1, PausedUntil = now + pause, Pause = pause };
                }

                return health.Failures + 1 >= PauseAfter
                    ? new Health(health.Failures + 1, now + FirstPause, FirstPause)
                    : health with { Failures = health.Failures + 1 };
            });
}
