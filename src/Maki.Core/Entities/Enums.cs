namespace Maki.Core.Entities;

public enum SeriesStatus { Unknown = 0, Ongoing = 1, Completed = 2, Hiatus = 3, Cancelled = 4 }
public static class SeriesTypes {
    public const string Manga = "manga";
    public const string Manhwa = "manhwa";
    public const string Manhua = "manhua";
    public const string Oel = "oel";
    public const string Other = "other";
    public static readonly string[] All = [Manga, Manhwa, Manhua, Oel, Other];
    public static string? Normalize(string? value) {
        var lowered = value?.Trim().ToLowerInvariant();
        return lowered is not null && All.Contains(lowered) ? lowered : null;
    }
}

public enum ReadFileCleanup { Default = 0, On = 1, Off = 2 }
public enum PageConversionOverride { Default = 0, Never = 1, Smallest = 2, Compact = 3, Balanced = 4, High = 5, Lossless = 6 }
public enum NewChapterMonitorMode { All = 0, None = 1, MainOnly = 2, Smart = 3 }
public enum IncognitoMode { Off = 0, ScrobbleOnly = 1, Full = 2 }
public enum SeriesNotificationMode { Default = 0, All = 1, Reading = 2, Muted = 3 }
public enum PendingImportLink { None = 0, Link = 1, LinkAndComicInfo = 2 }
public enum AcquisitionProtocol { Scraper = 0, Torrent = 1 }
public enum SourceMappingOrigin { Unknown = 0, TitleSearch = 1, CrossId = 2, Manual = 3 }
public enum QueueStatus {
    Queued = 0, FetchingPages = 1, Downloading = 2, Validating = 3, Packaging = 4, Importing = 5, Completed = 6, Failed = 7,
    Cancelled = 8, RateLimited = 9, Resolving = 10, AwaitingImport = 11, Waiting = 12}
[Flags]
public enum RatingCheckpoints { None = 0, Hooked = 1, CaughtUp = 2, VolumeEnd = 4 }
public enum RatingSnapshotOrigin { Manual = 0, Checkpoint = 1, Finish = 2, Import = 3 }
public enum ReadingStatus { PlanToRead = 0, Reading = 1, OnHold = 2, Dropped = 3, Completed = 4 }
