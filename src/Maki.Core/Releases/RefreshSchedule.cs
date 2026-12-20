namespace Maki.Core.Releases;

public enum RefreshTier { Fixed, Unknown, JustReleased, Active, Slowing, Quiet, Announced }
public readonly record struct RefreshPlan(TimeSpan Interval, RefreshTier Tier);

public static class RefreshSchedule {
    public static readonly TimeSpan Floor = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan JustReleasedFor = TimeSpan.FromHours(6);
    public static readonly TimeSpan ActiveInterval = TimeSpan.FromHours(2);
    public static readonly TimeSpan ActiveFor = TimeSpan.FromDays(14);
    public static readonly TimeSpan SlowingInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan SlowingFor = TimeSpan.FromDays(60);
    public static readonly TimeSpan QuietInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan UnknownInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan AnnouncedWatch = TimeSpan.FromHours(6);
    public static readonly TimeSpan AnnouncedSlack = TimeSpan.FromMinutes(5);
    public static RefreshPlan Plan(DateTime now, DateTime? lastNewChapter, SeriesStatus status, DateTime? announcedNext, bool adaptive) {
        if (!adaptive) return new RefreshPlan(Floor, RefreshTier.Fixed);
        var plan = ByActivity(now, lastNewChapter, status);
        if (announcedNext is not { } next) return plan;
        if (next <= now) {
            var unseen = lastNewChapter is null || lastNewChapter < next;
            return unseen && now - next < AnnouncedWatch ? new RefreshPlan(Floor, RefreshTier.Announced) : plan;
        }
        var wait = next - now + AnnouncedSlack;
        return wait < plan.Interval ? new RefreshPlan(wait, RefreshTier.Announced) : plan;
    }

    private static RefreshPlan ByActivity(DateTime now, DateTime? lastNewChapter, SeriesStatus status) {
        if (lastNewChapter is not { } last) return new RefreshPlan(UnknownInterval, RefreshTier.Unknown);
        var age = now - last;
        if (age < JustReleasedFor) return new RefreshPlan(Floor, RefreshTier.JustReleased);
        if (age <= ActiveFor) return new RefreshPlan(ActiveInterval, RefreshTier.Active);
        // Activity wins over status: a "completed" series whose translation is still catching up
        // stays on the fast tiers above while chapters keep coming.
        if (status is SeriesStatus.Completed or SeriesStatus.Hiatus or SeriesStatus.Cancelled || age > SlowingFor)
            return new RefreshPlan(QuietInterval, RefreshTier.Quiet);
        return new RefreshPlan(SlowingInterval, RefreshTier.Slowing);
    }
}
