namespace Maki.Api.Dtos;

public record TagDto(int Id, string Label, string Color, int SeriesCount);
public record CreateTagRequest(string Label, string? Color = null);
public record UpdateTagRequest(string? Label = null, string? Color = null);
public record BulkTagRequest(List<int> SeriesIds, List<int>? Add = null, List<int>? Remove = null);
public record SetSeriesTagsRequest(List<int> TagIds);

public record LibraryFilterSpec(
    string? Query = null, string Status = "all", List<int>? TagIds = null, string TagMatch = "any", string Monitored = "all",
    string Completeness = "all", string Sort = "added", List<string>? Genres = null, string GenreMatch = "any",
    List<string>? MetadataTags = null, string MetadataTagMatch = "any", int ReadMin = 0, int ReadMax = 100,
    int? ChapterMin = null, int? ChapterMax = null, string ChapterMode = "downloaded", List<string>? ContentRatings = null,
    List<string>? Sources = null, string SourceMatch = "any", string SourceState = "all", List<string>? FileSources = null,
    string FileSourceMatch = "any", string QualityProfile = "all", List<string>? Types = null, List<int>? ExcludeTagIds = null,
    List<string>? ExcludeGenres = null, bool UntaggedOnly = false, string SortDir = "", string RatingState = "all",
    double RatingMin = 1, double RatingMax = 10, double CommunityRatingMin = 0, double CommunityRatingMax = 10,
    List<string>? ReadingStatuses = null, int? YearMin = null, int? YearMax = null, List<string>? Credits = null,
    List<string>? Publishers = null, List<int>? RootFolderIds = null, string Incognito = "all", string Muted = "all",
    string Anime = "all", string NumberingClash = "all", List<string>? Overrides = null, int? AddedWithinDays = null,
    string GroupBy = "none");

public record SavedFilterDto(int Id, string Name, LibraryFilterSpec Spec, int SortOrder, bool IsDefault = false);
public record SetDefaultFilterRequest(bool IsDefault);
public record ReorderFiltersRequest(List<int> Ids);
public record SaveFilterRequest(string Name, LibraryFilterSpec Spec);
public record RestoreFilterRequest(int Id, string Name, LibraryFilterSpec Spec, int SortOrder, bool IsDefault);
public record AutoTagConditionDto(string Field, string Value);

public record AutoTagRuleDto(
    int Id, int TagId, bool Enabled, IReadOnlyList<AutoTagConditionDto> Conditions,
    IReadOnlyList<IReadOnlyList<AutoTagConditionDto>> Groups);

public record SaveAutoTagRuleRequest(int TagId, bool Enabled, List<AutoTagConditionDto>? Conditions, List<List<AutoTagConditionDto>>? Groups = null);

public static class RuleConditionDtos {
    public static IEnumerable<IEnumerable<Maki.Core.Tags.AutoTagCondition?>?>? Groups(IReadOnlyList<IReadOnlyList<AutoTagConditionDto?>?>? groups, IReadOnlyList<AutoTagConditionDto?>? conditions) =>
        groups is not null
            ? groups.Select(g => g?.Select(Condition))
            : conditions is null ? null : [conditions.Select(Condition)];
    public static List<IReadOnlyList<AutoTagConditionDto>> From(IEnumerable<IReadOnlyList<Maki.Core.Tags.AutoTagCondition>> groups) =>
        groups.Select(g => (IReadOnlyList<AutoTagConditionDto>)g.Select(c => new AutoTagConditionDto(c.Field, c.Value)).ToList())
            .ToList();
    private static Maki.Core.Tags.AutoTagCondition? Condition(AutoTagConditionDto? c) => c is null ? null : new(c.Field, c.Value);
}
