namespace Maki.Core.Entities;

public class ChapterFold {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int SourceMappingId { get; set; }
    public string Language { get; set; } = "en";
    public decimal Floor { get; set; }
    public string PartsJson { get; set; } = "[]";
    public DateTime FoldedAt { get; set; }
    public IReadOnlyList<ChapterFoldPart> Parts => ChapterFoldPart.Parse(PartsJson);
}

public sealed record ChapterFoldPart(string SourceChapterId, decimal Number, string? NumberRaw, int Pages) {
    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Format(IEnumerable<ChapterFoldPart> parts) => JsonSerializer.Serialize(parts.ToList(), Options);
    public static IReadOnlyList<ChapterFoldPart> Parse(string? json) {
        if (Blank(json)) return [];
        try { return JsonSerializer.Deserialize<List<ChapterFoldPart>>(json, Options) ?? []; } catch (JsonException) { return []; }
    }
}
