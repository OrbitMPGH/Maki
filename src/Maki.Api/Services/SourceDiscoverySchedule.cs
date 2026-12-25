using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// When source discovery may ask a source about a series again (<see cref="SourceSearchState"/>).
/// Each answer without a match waits longer than the one before, since a site that has not picked a
/// work up in a month rarely does so the week after; a failed search is retried within days, since it
/// said nothing about the site. Every interval is jittered so a big import does not come due on the
/// same tick forever.
/// </summary>
public static class SourceDiscoverySchedule
{
    /// <summary>Waits after the first, second, third and later answers without a match.</summary>
    internal static readonly TimeSpan[] NoMatchWaits =
    [
        TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(60), TimeSpan.FromDays(90),
    ];

    /// <summary>Waits after the first, second, third and later failed searches in a row.</summary>
    internal static readonly TimeSpan[] FailureWaits =
    [
        TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(4), TimeSpan.FromDays(7),
    ];

    /// <summary>How far either way an interval may move, as a share of it.</summary>
    internal const double Jitter = 0.2;

    /// <summary>A series this recent, by add date or start year, is checked twice as often: sites pick new works up fast.</summary>
    internal static readonly TimeSpan YoungFor = TimeSpan.FromDays(90);

    /// <summary>Every this-many-th re-check also runs the alt-title and native-title fallbacks.</summary>
    internal const int FullSearchEvery = 3;

    public static bool IsYoung(Series series, DateTime now) =>
        now - series.Added < YoungFor || series.Year >= now.Year - 1;

    /// <summary>
    /// Whether the next search of this pair runs every fallback query. The first one always does, and
    /// so does every <see cref="FullSearchEvery"/>-th re-check; the rest search the main title only.
    /// </summary>
    public static bool RunsFullSearch(SourceSearchState? state) =>
        state is null || state.NoMatchStreak % FullSearchEvery == 0;

    /// <summary>Writes one real search's answer into <paramref name="state"/> and plans the next one.</summary>
    public static void Record(SourceSearchState state, SourceSearchOutcome outcome, bool young, DateTime now, Random random)
    {
        state.LastAttemptAt = now;
        state.LastOutcome = outcome;

        TimeSpan wait;
        if (outcome == SourceSearchOutcome.Failed)
        {
            state.FailureStreak++;
            wait = Pick(FailureWaits, state.FailureStreak);
        }
        else
        {
            state.FailureStreak = 0;
            state.NoMatchStreak++;
            wait = Pick(NoMatchWaits, state.NoMatchStreak);
            if (young)
            {
                wait /= 2;
            }
        }

        state.NextSearchAt = now + Jittered(wait, random);
    }

    private static TimeSpan Pick(TimeSpan[] waits, int streak) => waits[Math.Clamp(streak, 1, waits.Length) - 1];

    internal static TimeSpan Jittered(TimeSpan wait, Random random) =>
        wait * (1 + (random.NextDouble() * 2 - 1) * Jitter);
}
