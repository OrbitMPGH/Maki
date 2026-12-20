namespace Maki.Core.Entities;

public class ScrobbleToken : IUserOwned {
    public int UserId { get; set; }
    public string Service { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string? RefreshToken { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? Username { get; set; }
}

public class ScrobbleMapping : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int KavitaSeriesId { get; set; }
    public string Service { get; set; } = string.Empty;
    public string RemoteId { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
}

public class ScrobbleSyncState : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int KavitaSeriesId { get; set; }
    public string Service { get; set; } = string.Empty;
    public int Chapter { get; set; }
    public int Volume { get; set; }
    public string? Status { get; set; }
    public string Title { get; set; } = string.Empty;
    public DateTime SyncedAt { get; set; }
    public string? Error { get; set; }
}

public class SeriesScrobbleState : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public string Service { get; set; } = string.Empty;
    public int Chapter { get; set; }
    public int Volume { get; set; }
    public string? Status { get; set; }
    public DateTime SyncedAt { get; set; }
    public string? Error { get; set; }
    public string? RemoteId { get; set; }
}

public class ScrobbleUnmatched : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int KavitaSeriesId { get; set; }
    public string Service { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string CandidatesJson { get; set; } = "[]";
    public DateTime UpdatedAt { get; set; }
}

public class ScrobbleLogEntry : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public DateTime Timestamp { get; set; }
    public string Level { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? MessageKey { get; set; }
    public string? ParamsJson { get; set; }
    public string Message { get; set; } = string.Empty;
}
