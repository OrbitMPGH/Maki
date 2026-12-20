namespace Maki.Core.Quality;

public sealed class TorrentUpgradeInfo {
    public const string KindName = "torrent";
    public string Kind { get; set; } = KindName;
    public int? ProposalId { get; set; }
    public bool AutoApproved { get; set; }
    public bool VolumeFirst { get; set; }
    public int ProfileId { get; set; }
    public int ProfileVersion { get; set; }
    public List<int> ReplacedFileIds { get; set; } = [];
    public List<string> SkipFileNames { get; set; } = [];
    public List<string> Reasons { get; set; } = [];
    public string? Language { get; set; }
    public string Outcome { get; set; } = TorrentUpgradeOutcomes.Pending;
    public Guid? HistoryGroupId { get; set; }
    public string Serialize() => JsonSerializer.Serialize(this, QualitySnapshot.Json);
    public static TorrentUpgradeInfo? Parse(string? json) {
        if (string.IsNullOrEmpty(json)) return null;
        try {
            using (var doc = JsonDocument.Parse(json))
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("kind", out var kind) ||
                    kind.ValueKind != JsonValueKind.String || kind.GetString() != KindName)
                    return null;
            return JsonSerializer.Deserialize<TorrentUpgradeInfo>(json, QualitySnapshot.Json);
        } catch (JsonException) { return null; }
    }

    public static bool IsTorrent(string? json) => Parse(json) is not null;
}

public static class TorrentUpgradeOutcomes {
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Parked = "parked";
    public const string Rejected = "rejected";
}
