namespace Maki.Api.Dtos;

public record CreditGroupListDto(IReadOnlyList<CreditGroupDto> Groups);

public record CreditGroupDto(
    string Key, string? Name, string NameSource, string Kind, IReadOnlyList<int> NoticeIds, int Notices, int Series, int Chapters,
    int ChaptersWithoutGroup, IReadOnlyList<string> Variants, IReadOnlyList<int> JoinedNoticeIds, int Unconfirmed);

public record CreditGroupDetailDto(IReadOnlyList<CreditNoticeDto> Notices, IReadOnlyList<CreditGroupSeriesDto> Series);

public record CreditNoticeDto(
    int Id, bool Hidden, bool Accepted, string Override, string Kind, string? GroupName, string GroupSource,
    string? SuggestedName, string? Invite, string? Excerpt, bool Whole, double Share, bool Tail, int Chapters, int Series);

public record CreditGroupSeriesDto(int SeriesId, string Title, IReadOnlyList<CreditGroupChapterDto> Chapters);

public record CreditGroupChapterDto(
    int ChapterId, string Label, decimal? Number, int? Volume, string? Title, bool IsOneShot, string? Group,
    IReadOnlyList<int> NoticeIds);

public record UpdateCreditNoticeRequest(CreditNoticeKind? Kind = null, string? GroupName = null, CreditNoticeOverride? Override = null);
public record NameCreditNoticesRequest(List<int> NoticeIds, string Name);
public record CreditNoticeIdsRequest(List<int> NoticeIds);
public record ApplyCreditGroupsResult(int ChaptersUpdated, int FilesRenamed, int Conflicts, IReadOnlyList<string> Warnings);
