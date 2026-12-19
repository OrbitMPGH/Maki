namespace Maki.Core.Scrobbling;

public record ScrobblePlan(
    bool Write, int Chapter, int Volume, ScrobbleStatus PushStatus, ScrobbleStatus RecordStatus);

// Forward-only push planner: max(remote, local), never demotes completed, preserves user-set statuses unless reading advances.
public static class ScrobblePlanner
{
    public static ScrobblePlan Decide(
        RemoteEntry entry, int chapter, int volume, ScrobbleStatus? fallbackStatus = null, bool finished = false,
        bool completedLocally = false, ScrobbleStatus? held = null)
    {
        finished = finished && entry.TotalChapters is null or <= 1 && entry.Releasing != true &&
                   (completedLocally || entry.Releasing == false || entry.TotalChapters == 1);
        if (finished) chapter = Math.Max(chapter, 1);

        var done = held == ScrobbleStatus.Completed;
        if (chapter <= 0 && volume <= 0)
        {
            if (entry.Status is { } existing)
            {
                if (held is { } hold && existing != hold && existing != ScrobbleStatus.Completed)
                {
                    return done
                        ? new(true, Math.Max(entry.ProgressChapter, entry.TotalChapters ?? 0),
                            Math.Max(entry.ProgressVolume, entry.TotalVolumes ?? 0), hold, hold)
                        : new(true, entry.ProgressChapter, entry.ProgressVolume, hold, hold);
                }
                return new(false, entry.ProgressChapter, entry.ProgressVolume, existing, existing);
            }

            return fallbackStatus is { } listAs
                ? new(true, 0, 0, listAs, listAs)
                : new(false, 0, 0, ScrobbleStatus.Other, ScrobbleStatus.Other);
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
            if (newCh >= entry.TotalChapters.Value) completed = true;
        }
        else if (entry.TotalVolumes is > 0 && newVol >= entry.TotalVolumes && entry.TotalChapters is null)
        {
            completed = true;
        }

        if (entry.Status == ScrobbleStatus.Completed) completed = true;

        var status = completed ? ScrobbleStatus.Completed : held ?? ScrobbleStatus.Reading;
        var noProgressChange = newCh == entry.ProgressChapter && newVol == entry.ProgressVolume;
        var userSet = IsUserSet(entry.Status);
        var statusUnchanged = entry.Status == status || (userSet && status == ScrobbleStatus.Reading);
        if (entry.Status is { } current && noProgressChange && statusUnchanged)
            return new(false, newCh, newVol, current, current);

        if (userSet && noProgressChange && held is null)
            return new(false, newCh, newVol, entry.Status!.Value, entry.Status!.Value);

        return new(true, newCh, newVol, status, status);
    }

    public static bool IsUserSet(ScrobbleStatus? status) =>
        status is ScrobbleStatus.Other or ScrobbleStatus.Paused or ScrobbleStatus.Dropped;
}
