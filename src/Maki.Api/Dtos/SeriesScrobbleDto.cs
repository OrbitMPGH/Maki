namespace Maki.Api.Dtos;

public record SeriesScrobbleDto(bool Configured, bool Matched, int? KavitaSeriesId, List<SeriesScrobbleServiceDto> Services);

public record SeriesScrobbleServiceDto(
    string Service, string Label, bool Connected, string? RemoteId, string? Method, string? Url, int Chapter, int Volume,
    string? Status, DateTime? SyncedAt, string? Error, string? ReviewReason, List<ScrobbleService.CandidateDto> ReviewCandidates);
