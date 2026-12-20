namespace Maki.Core.Entities;

public class QualityFormat {
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<FormatCondition> Conditions { get; set; } = [];
    public int Version { get; set; } = 1;
}

public record FormatCondition(FormatConditionType Type, string Value, bool Required, bool Negate);
