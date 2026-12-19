namespace Maki.Core.Scrobbling;

public enum ScrobbleStatus
{
    Reading,
    Completed,
    PlanToRead,
    // Custom or non-standard remote list (e.g. MangaBaka "considering"). Never stomped implicitly.
    Other,
    Paused,
    Dropped,
}

public record RemoteEntry(
    int ProgressChapter = 0,
    int ProgressVolume = 0,
    ScrobbleStatus? Status = null,
    int? TotalChapters = null,
    int? TotalVolumes = null,
    string Title = "",
    double? Score = null,
    bool? Releasing = null,
    bool Repeating = false);

public record RemoteListEntry(
    string RemoteId,
    ScrobbleStatus Status,
    string Title,
    long? AniListId = null,
    long? MalId = null,
    long? KitsuId = null,
    long? MangaBakaId = null,
    string? MangaUpdatesId = null);

public record ScrobbleCandidate(string Id, string Title, IReadOnlyList<string> AltTitles, string Url, bool Novel = false);

public class TrackerException(string message, Exception? inner = null) : Exception(message, inner);

public class TrackerBackOffException(string message, DateTimeOffset until) : TrackerException(message)
{
    public DateTimeOffset Until { get; } = until;
}

public class TrackerEntryNotFoundException(string message, Exception? inner = null) : TrackerException(message, inner);

public interface IScrobbleTokenStore
{
    Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default);
    Task SaveAsync(ScrobbleToken token, CancellationToken ct = default);
    Task DeleteAsync(int userId, string service, CancellationToken ct = default);
}

public interface IScrobbleTracker
{
    string Name { get; }
    string Label { get; }
    DateTimeOffset? BackOffUntil => null;
    bool UsesOAuth { get; }
    double ScoreStep => 1;

    Task<bool> ConfiguredAsync(CancellationToken ct = default);
    Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default);
    Task<string?> UsernameAsync(int userId, CancellationToken ct = default);
    Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default);

    Task<RemoteEntry> GetEntryWithScoreAsync(int userId, string remoteId, CancellationToken ct = default) =>
        GetEntryAsync(userId, remoteId, ct);

    Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false);

    Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default);
    Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default);

    Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} cannot list entries");

    string EntryUrl(string remoteId);
}

public record ScrobbleWrite(string RemoteId, int Chapter, int Volume, ScrobbleStatus Status, bool KeepStatus = false);

public interface IBatchScrobbleTracker : IScrobbleTracker
{
    int MaxBatch { get; }

    Task<IReadOnlyList<Exception?>> UpdateManyAsync(
        int userId, IReadOnlyList<ScrobbleWrite> writes, CancellationToken ct = default);
}
