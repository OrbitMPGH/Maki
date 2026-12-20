namespace Maki.Core.Entities;

public class PageConversionRule {
    public int Id { get; set; }
    public int Order { get; set; }
    public string Name { get; set; } = "";
    public string ConditionsJson { get; set; } = "{}";
    public bool Skip { get; set; }
    public PageConversionStop? Stop { get; set; }
    public PageConversionFormat? Format { get; set; }
    public PageConversionFormat? ColourFormat { get; set; }
    public PageConversionStop? ColourStop { get; set; }
}
