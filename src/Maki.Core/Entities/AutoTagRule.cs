namespace Maki.Core.Entities;

public class AutoTagRule {
    public int Id { get; set; }
    public int TagId { get; set; }
    public Tag? Tag { get; set; }
    public bool Enabled { get; set; } = true;
    public string ConditionsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
}
