namespace Maki.Core.Tags;

public sealed record AutoTagCondition(string Field, string Value);

public static class AutoTagFields {
    public const string Genre = "genre";
    public const string Type = "type";
    public const string ContentRating = "contentRating";
    public const string AddedVia = "addedVia";
    public const string AddedBy = "addedBy";
    public const string RootFolder = "rootFolder";
    public static readonly string[] All = [Genre, Type, ContentRating, AddedVia, AddedBy, RootFolder];
    public static readonly string[] ForRootFolderRules = [Genre, Type, ContentRating, AddedVia, AddedBy];
}

public static class AutoTagAddedVia {
    public const string Manual = "manual";
    public const string Discover = "discover";
    public const string Request = "request";
    public const string ImportList = "importList";
    public const string Mihon = "mihon";
    public const string LibraryImport = "libraryImport";
    public static readonly string[] All = [Manual, Discover, Request, ImportList, Mihon, LibraryImport];
    public static string FromAddedFrom(string? addedFrom) => addedFrom switch {
        "recommendation" => Discover,
        "request" => Request,
        "importlist" => ImportList,
        "mihon" => Mihon,
        _ => Manual,
    };
}

public sealed record AutoTagSubject(IReadOnlyCollection<string> Genres, string? Type, string? ContentRating, int RootFolderId, string? AddedVia, int? AddedBy) {
    public static AutoTagSubject For(Series series, string? addedVia, int? addedBy) =>
        new(series.Genres, series.Type, series.ContentRating, series.RootFolderId, addedVia, addedBy);
}

public static class AutoTagRules {
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] ContentRatings = ["safe", "suggestive", "erotica", "pornographic"];
    public static IReadOnlyList<AutoTagCondition> Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try {
            return JsonSerializer.Deserialize<List<AutoTagCondition>>(json, Json)?
                .Where(c => c is { Field: not null, Value: not null })
                .ToList() ?? [];
        } catch (JsonException) { return []; }
    }

    public static string Serialize(IEnumerable<AutoTagCondition> conditions) =>
        JsonSerializer.Serialize(conditions.ToList(), Json);
    public static IReadOnlyList<AutoTagCondition>? Normalize(IEnumerable<AutoTagCondition?>? conditions) =>
        Normalize(conditions, AutoTagFields.All);
    public static IReadOnlyList<AutoTagCondition>? Normalize(IEnumerable<AutoTagCondition?>? conditions, IReadOnlyCollection<string> fields) {
        var result = new List<AutoTagCondition>();
        foreach (var c in conditions ?? []) {
            if (NormalizeOne(c, fields) is not { } normalized) return null;
            result.Add(normalized);
        }
        return result.Count == 0 || result.Count > MaxConditions ? null : result.Distinct().ToList();
    }

    public const int MaxConditions = 20;
    internal static AutoTagCondition? NormalizeOne(AutoTagCondition? c, IReadOnlyCollection<string> fields) {
        if (c is null) return null;
        var field = c.Field?.Trim() ?? "";
        var value = c.Value?.Trim() ?? "";
        if (!fields.Contains(field) || value.Length == 0) return null;
        var valid = field switch {
            AutoTagFields.Type => SeriesTypes.All.Contains(value),
            AutoTagFields.AddedVia => AutoTagAddedVia.All.Contains(value),
            AutoTagFields.ContentRating => ContentRatings.Contains(value),
            AutoTagFields.AddedBy or AutoTagFields.RootFolder => int.TryParse(value, out var id) && id > 0,
            _ => value.Length <= 100,
        };
        return valid ? new AutoTagCondition(field, value) : null;
    }

    public static bool Matches(IReadOnlyList<AutoTagCondition> conditions, AutoTagSubject subject) =>
        conditions.Count > 0 && conditions.All(c => Holds(c, subject));
    internal static bool Holds(AutoTagCondition c, AutoTagSubject s) => c.Field switch {
        AutoTagFields.Genre => s.Genres.Any(g => string.Equals(g.Trim(), c.Value, StringComparison.OrdinalIgnoreCase)),
        AutoTagFields.Type => string.Equals(s.Type, c.Value, StringComparison.OrdinalIgnoreCase),
        AutoTagFields.ContentRating => string.Equals(s.ContentRating, c.Value, StringComparison.OrdinalIgnoreCase),
        AutoTagFields.AddedVia => s.AddedVia == c.Value,
        AutoTagFields.AddedBy => s.AddedBy is { } user && c.Value == user.ToString(System.Globalization.CultureInfo.InvariantCulture),
        AutoTagFields.RootFolder => c.Value == s.RootFolderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => false,
    };
}
