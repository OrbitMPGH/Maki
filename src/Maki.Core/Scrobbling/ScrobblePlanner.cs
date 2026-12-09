namespace Maki.Core.Scrobbling;

/// <summary>
/// The forward-only push decision for one series on one tracker. When
/// <see cref="Write"/> is false only the local sync state is recorded.
/// </summary>
/// <param name="Write">Whether to send an update to the tracker.</param>
/// <param name="Chapter">Chapter progress to push / record.</param>
/// <param name="Volume">Volume progress to push / record.</param>
/// <param name="PushStatus">Status to send when writing.</param>
/// <param name="RecordStatus">Status to record in the local sync state.</param>
public record ScrobblePlan(
    bool Write, int Chapter, int Volume, ScrobbleStatus PushStatus, ScrobbleStatus RecordStatus);

/// <summary>
/// Pure decision logic for pushing progress to a tracker. Forward-only: the pushed
/// value is max(remote, kavita); remote progress is never lowered, completed entries
/// are never demoted, and user-set statuses (paused/dropped/other lists) are only moved
/// back to reading when Kavita shows further reading progress, or to the status the
/// reader holds the series at in Maki.
/// </summary>
public static class ScrobblePlanner
{
    /// <param name="entry">The user's current entry on the tracker.</param>
    /// <param name="chapter">Highest fully-read chapter in Kavita (floored).</param>
    /// <param name="volume">Highest fully-read volume in Kavita (floored).</param>
    /// <param name="fallbackStatus">
    /// Status to list a not-yet-listed series under when there is no scrobbable
    /// progress (plan-to-read sync); null when that behavior is off.
    /// </param>
    /// <param name="finished">
    /// Every chapter of a one-shot is read. A one-shot has no number to raise the chapter mark to,
    /// so without this it could never reach Completed; it pushes Completed with at least chapter 1.
    /// Ignored when the tracker lists more than one chapter or says the work is still publishing:
    /// the series is not a one-shot there. Callers pass the raw chapter mark; the planner owns the
    /// "finished one-shot means chapter 1" rule.
    /// </param>
    /// <param name="completedLocally">
    /// The library already records the work as completed. Without it, a finished one-shot also needs
    /// the tracker to confirm it (not releasing, or exactly one chapter): a few read unnumbered
    /// chapters of a series whose status is simply unknown are not evidence the work is over.
    /// </param>
    /// <param name="held">
    /// <see cref="ScrobbleStatus.Paused"/> or <see cref="ScrobbleStatus.Dropped"/> when the reader put
    /// the series on hold or dropped it in Maki, else null. It replaces Reading in every push, and an
    /// entry already on the list is moved to it even with no new progress. Completed still wins.
    /// <see cref="ScrobbleStatus.Completed"/> when the series is Completed in Maki: the entry is
    /// completed whatever the tracker's total, with its progress filled to that total, because the
    /// reader's mark can fall short of it for chapters the tracker counts and the reader skipped. An
    /// entry already completed keeps the progress it has.
    /// </param>
    public static ScrobblePlan Decide(
        RemoteEntry entry, int chapter, int volume, ScrobbleStatus? fallbackStatus = null, bool finished = false,
        bool completedLocally = false, ScrobbleStatus? held = null)
    {
        finished = finished && entry.TotalChapters is null or <= 1 && entry.Releasing != true &&
                   (completedLocally || entry.Releasing == false || entry.TotalChapters == 1);
        if (finished)
        {
            chapter = Math.Max(chapter, 1);
        }

        var done = held == ScrobbleStatus.Completed;

        if (chapter <= 0 && volume <= 0)
        {
            // No scrobbable progress: only add the series to the list if it isn't there yet, and
            // never touch an existing entry beyond moving it to the status the reader holds it at.
            if (entry.Status is { } existing)
            {
                if (held is { } hold && existing != hold && existing != ScrobbleStatus.Completed)
                {
                    return done
                        ? new ScrobblePlan(true, Math.Max(entry.ProgressChapter, entry.TotalChapters ?? 0),
                            Math.Max(entry.ProgressVolume, entry.TotalVolumes ?? 0), hold, hold)
                        : new ScrobblePlan(true, entry.ProgressChapter, entry.ProgressVolume, hold, hold);
                }

                return new ScrobblePlan(false, entry.ProgressChapter, entry.ProgressVolume, existing, existing);
            }

            if (fallbackStatus is not { } listAs)
            {
                return new ScrobblePlan(false, 0, 0, ScrobbleStatus.Other, ScrobbleStatus.Other);
            }

            return new ScrobblePlan(true, 0, 0, listAs, listAs);
        }

        var newCh = Math.Max(chapter, entry.ProgressChapter);
        var newVol = Math.Max(volume, entry.ProgressVolume);
        if (done && entry.Status != ScrobbleStatus.Completed)
        {
            newCh = Math.Max(newCh, entry.TotalChapters ?? 0);
            newVol = Math.Max(newVol, entry.TotalVolumes ?? 0);
        }

        var completed = finished || done;
        if (entry.TotalChapters is > 0)
        {
            newCh = Math.Max(entry.ProgressChapter, Math.Min(newCh, entry.TotalChapters.Value));
            if (newCh >= entry.TotalChapters.Value)
            {
                completed = true;
            }
        }
        else if (entry.TotalVolumes is > 0 && newVol >= entry.TotalVolumes && entry.TotalChapters is null)
        {
            completed = true;
        }

        if (entry.Status == ScrobbleStatus.Completed)
        {
            completed = true; // never demote a completed entry
        }

        var status = completed ? ScrobbleStatus.Completed : held ?? ScrobbleStatus.Reading;

        var noProgressChange = newCh == entry.ProgressChapter && newVol == entry.ProgressVolume;
        var userSet = IsUserSet(entry.Status);
        var statusUnchanged = entry.Status == status || (userSet && status == ScrobbleStatus.Reading);
        if (entry.Status is { } current && noProgressChange && statusUnchanged)
        {
            return new ScrobblePlan(false, newCh, newVol, current, current);
        }

        if (userSet && noProgressChange && held is null)
        {
            return new ScrobblePlan(false, newCh, newVol, entry.Status!.Value, entry.Status!.Value);
        }

        // A status the reader set on the tracker (paused, dropped, another list) moves back to
        // reading once they read further, since they clearly are.
        return new ScrobblePlan(true, newCh, newVol, status, status);
    }

    /// <summary>A list status somebody chose rather than one reading progress implies.</summary>
    public static bool IsUserSet(ScrobbleStatus? status) =>
        status is ScrobbleStatus.Other or ScrobbleStatus.Paused or ScrobbleStatus.Dropped;
}
