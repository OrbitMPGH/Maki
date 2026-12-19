namespace Maki.Sources.MangaPlus;

// Protobuf Title.language ids: absent or 0 is English; unknown ids return null rather than guessing.
internal static class MangaPlusLanguages
{
    private static readonly Dictionary<ulong, string> ById = new()
    {
        [0] = "en", [1] = "es", [2] = "fr", [3] = "id", [4] = "pt-br", [5] = "ru", [6] = "th", [7] = "de", [9] = "vi",
    };

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English", ["es"] = "Spanish", ["fr"] = "French", ["id"] = "Indonesian",
        ["pt-br"] = "Portuguese (Br)", ["ru"] = "Russian", ["th"] = "Thai", ["de"] = "German", ["vi"] = "Vietnamese",
    };

    public static readonly IReadOnlyList<string> Codes = ById.Values.Distinct().ToArray();

    public static string? Code(ulong? id) => id is null ? "en" : ById.GetValueOrDefault(id.Value);

    public static string Name(string? code) =>
        code is not null && Names.TryGetValue(code, out var name) ? name : code ?? "Unknown";
}
