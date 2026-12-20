namespace Maki.Core.Entities;

public class UserAchievement : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Key { get; set; } = string.Empty;
    public int Tier { get; set; }
    public DateTime UnlockedAt { get; set; }
    public DateTime? SeenAt { get; set; }
}

public enum GoalPeriod { Day = 0, Week = 1, Month = 2, Year = 3 }
public enum GoalMetric { Chapters = 0, Minutes = 1, SeriesFinished = 2 }
public class ReadingGoal : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public GoalPeriod Period { get; set; }
    public GoalMetric Metric { get; set; }
    public int Target { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
