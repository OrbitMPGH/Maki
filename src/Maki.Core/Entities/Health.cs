namespace Maki.Core.Entities;

// Instance-wide operational data. Only admin endpoints expose these records.
public class HealthCheckRecord
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string Status { get; set; } = "unchecked";

    /// <summary>
    /// The catalogue key this check renders from, rendered when an admin loads the page rather than
    /// when the check ran. Null on rows written before these checks were keyed.
    /// </summary>
    public string? MessageKey { get; set; }

    /// <summary>JSON object of the values filling the message's placeholders, or null when it has none.</summary>
    public string? ParamsJson { get; set; }

    /// <summary>English, written when the check ran. Used when <see cref="MessageKey"/> is null.</summary>
    public string Message { get; set; } = "";
    public string? Url { get; set; }
    public DateTime CheckedAt { get; set; }
    public DateTime ChangedAt { get; set; }
    public int ConsecutiveFailures { get; set; }
    public string NotifiedStatus { get; set; } = "healthy";

    /// <summary>Hidden now. The one flag every count and badge reads; the three below only say for how long.</summary>
    public bool Acknowledged { get; set; }

    /// <summary>"worse", "week" or "good". Null on rows hidden before this existed, which count as "worse".</summary>
    public string? HiddenFor { get; set; }

    /// <summary>The status it had when it was hidden, to tell what is worse.</summary>
    public string? HiddenStatus { get; set; }

    /// <summary>When a hide for a week is over.</summary>
    public DateTime? HiddenUntil { get; set; }
}

public class HealthFile
{
    public int Id { get; set; }
    public int RootFolderId { get; set; }
    public int? SeriesId { get; set; }
    public int? ChapterFileId { get; set; }
    public string RelativePath { get; set; } = "";
    public string Version { get; set; } = Guid.NewGuid().ToString("N");
    public long Size { get; set; }
    public DateTime ModifiedAt { get; set; }
    public string? ContentHash { get; set; }
    /// <summary>Which index-layer analyzer wrote the stored analysis.</summary>
    public int AnalyzerVersion { get; set; }
    /// <summary>
    /// Which verify-layer analyzer last read this file's contents, or 0 if none ever has. Separate
    /// from <see cref="AnalyzerVersion"/> so a change to what the index reports does not force the
    /// library to be read again.
    /// </summary>
    public int VerifiedVersion { get; set; }
    public string Status { get; set; } = "pending";
    public string AnalysisJson { get; set; } = "{}";
    public DateTime? AnalyzedAt { get; set; }
    public bool Removed { get; set; }
}

public class HealthFinding
{
    public int Id { get; set; }
    public int FileId { get; set; }
    public string Version { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Severity { get; set; } = "warning";

    /// <summary>
    /// The catalogue key for what the scan found, or null when the text came from the analyzer
    /// rather than from Maki, and on rows written before findings were keyed.
    /// </summary>
    public string? MessageKey { get; set; }

    /// <summary>JSON object of the values filling the message's placeholders, or null when it has none.</summary>
    public string? ParamsJson { get; set; }

    /// <summary>Used when <see cref="MessageKey"/> is null.</summary>
    public string Message { get; set; } = "";
    public string State { get; set; } = "open";
    public DateTime CreatedAt { get; set; }
}

public class HealthAnalysis
{
    public string Id { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public int AnalyzerVersion { get; set; }
    public string AnalysisJson { get; set; } = "{}";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class HealthFileVersion
{
    public string Id { get; set; } = "";
    public int FileId { get; set; }
    public string? ContentHash { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedAt { get; set; }
    public int AnalyzerVersion { get; set; }
    public string RelativePath { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class HealthScan
{
    public int Id { get; set; }
    public string Status { get; set; } = "pending";
    public int? RootFolderId { get; set; }
    public int? SeriesId { get; set; }
    public string FileIdsJson { get; set; } = "[]";
    public bool Force { get; set; }
    /// <summary>
    /// Read every byte of each archive rather than only its index. Costs a full read of whatever
    /// the scan covers, so it is what arriving files get, not what a sweep of the library does.
    /// </summary>
    public bool Verify { get; set; }
    public int Completed { get; set; }
    public int Total { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }
}

public class HealthOperation
{
    public int Id { get; set; }
    public string Kind { get; set; } = "repair";
    public string Status { get; set; } = "pending";
    public int FileId { get; set; }
    public string Version { get; set; } = "";
    public int? SourceMappingId { get; set; }
    public int UserId { get; set; }
    public string JournalJson { get; set; } = "[]";

    /// <summary>
    /// The catalogue key for why this operation failed. Null on rows written before operations were
    /// keyed, and while nothing has failed.
    /// </summary>
    public string? ErrorKey { get; set; }

    /// <summary>JSON object of the values filling the message's placeholders, or null when it has none.</summary>
    public string? ErrorParamsJson { get; set; }

    /// <summary>English, written before operations were keyed. Used when <see cref="ErrorKey"/> is null.</summary>
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }

    /// <summary>Set when someone cleared a finished operation off the Repairs list. The row stays for the record.</summary>
    public DateTime? DismissedAt { get; set; }

    /// <summary>
    /// A deletion only: the byte-identical copy the deleted file's chapters move to, chosen when the
    /// deletion was previewed. Null when the chapters are unlinked instead, or nothing backs them.
    /// </summary>
    public int? RelinkFileId { get; set; }
}

public class HealthHistory
{
    public long Id { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string Kind { get; set; } = "";

    /// <summary>
    /// The catalogue key for this line of the audit trail. Null on rows written before it was keyed.
    /// </summary>
    public string? MessageKey { get; set; }

    /// <summary>JSON object of the values filling the message's placeholders, or null when it has none.</summary>
    public string? ParamsJson { get; set; }

    /// <summary>Used when <see cref="MessageKey"/> is null.</summary>
    public string Message { get; set; } = "";
    public int? FileId { get; set; }
    public int? UserId { get; set; }
}
