using Maki.Core.Entities;

namespace Maki.Api.Services;

public static class HealthTransitions
{
    public static bool IsIssue(string status) => status is "warning" or "error" or "unavailable";

    /// <summary>
    /// Checks that still want someone's attention: an unresolved status nobody has hidden.
    /// <para>
    /// An expression rather than a method so EF can translate it, and one definition rather than a
    /// copy per caller so the header badge and anything else counting problems cannot drift apart
    /// on what "hidden" means.
    /// </para>
    /// </summary>
    public static readonly System.Linq.Expressions.Expression<Func<HealthCheckRecord, bool>> Unattended =
        row => !row.Acknowledged && (row.Status == "warning" || row.Status == "error" || row.Status == "unavailable");

    public const string HideUntilWorse = "worse";
    public const string HideForWeek = "week";
    public const string HideForGood = "good";

    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <param name="until">Undo's own end for a week that had already begun. Never later than a new week's.</param>
    public static void Hide(HealthCheckRecord row, string how, DateTime now, DateTime? until = null)
    {
        row.Acknowledged = true;
        row.HiddenFor = how;
        row.HiddenStatus = row.Status;
        var week = now + Week;
        row.HiddenUntil = how != HideForWeek ? null : until < week ? until : week;
    }

    public static void Show(HealthCheckRecord row)
    {
        row.Acknowledged = false;
        row.HiddenFor = null;
        row.HiddenStatus = null;
        row.HiddenUntil = null;
    }

    /// <summary>Such a check keeps its place on the page and in the history, and announces nothing.</summary>
    public static bool HiddenForGood(HealthCheckRecord row) => row.Acknowledged && row.HiddenFor == HideForGood;

    /// <summary>
    /// Shows a hidden check again when <paramref name="status"/> is more than it was hidden for: worse than
    /// it was then, no problem any more (the next one is a new one), or its week is over. Call it with the
    /// new status before that is written to the row. Compared with the status at the time of hiding on every
    /// look rather than on a change only, so a hide that lands in the middle of a check run still ends.
    /// </summary>
    public static void Settle(HealthCheckRecord row, string status, DateTime now)
    {
        if (!row.Acknowledged || row.HiddenFor == HideForGood) return;
        // Hidden before the status was kept: any change showed it again, so it still has that one.
        row.HiddenStatus ??= row.Status;
        if (!IsIssue(row.Status) || !IsIssue(status) || Weight(status) > Weight(row.HiddenStatus) || row.HiddenUntil <= now) Show(row);
    }

    private static int Weight(string status) => status is "error" or "unavailable" ? 2 : IsIssue(status) ? 1 : 0;

    /// <summary>Updates persisted state and returns whether to announce a meaningful transition.</summary>
    public static bool Observe(HealthCheckRecord row, string status, bool connectivity, DateTime now)
    {
        var bad = IsIssue(status);
        row.ConsecutiveFailures = bad ? Math.Min(row.ConsecutiveFailures + 1, 1000) : 0;
        Settle(row, status, now);
        if (row.Status != status) row.ChangedAt = now;
        row.Status = status;
        row.CheckedAt = now;
        if (connectivity && bad && row.ConsecutiveFailures < 2) return false;
        if (row.NotifiedStatus == status) return false;
        var announce = bad || IsIssue(row.NotifiedStatus);
        row.NotifiedStatus = status;
        return announce;
    }
}
