namespace Maki.Core.Download;

public enum TorrentClientKind { QBittorrent, Transmission, Deluge }
public static class TorrentClientKinds {
    public static string Key(this TorrentClientKind kind) => kind switch {
        TorrentClientKind.QBittorrent => "qbittorrent",
        TorrentClientKind.Transmission => "transmission",
        TorrentClientKind.Deluge => "deluge",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    public static string DisplayName(this TorrentClientKind kind) => kind switch {
        TorrentClientKind.QBittorrent => "qBittorrent",
        TorrentClientKind.Transmission => "Transmission",
        TorrentClientKind.Deluge => "Deluge",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    public static TorrentClientKind? Parse(string? key) => key?.Trim().ToLowerInvariant() switch {
        null or "" or "qbittorrent" => TorrentClientKind.QBittorrent,
        "transmission" => TorrentClientKind.Transmission,
        "deluge" => TorrentClientKind.Deluge,
        _ => null,
    };
}

public sealed record TorrentClientSettings(TorrentClientKind Kind, string Url, string Username, string Password, string Label) {
    public const string DefaultLabel = "maki";
}

public sealed record ClientTorrent(
    string Hash, string Name, double Progress, bool IsComplete, string ContentPath, DateTimeOffset AddedAt, bool IsErrored,
    string? Message, bool IsHeld = false, int? Peers = null, double? Ratio = null, TimeSpan? SeedingTime = null);

public sealed record TorrentSeedLimits(double? Ratio, int? SeedingMinutes) {
    public static readonly TorrentSeedLimits None = new(null, null);
}

public enum TorrentClientFailure { Unreachable, LoginFailed, Rejected, HeldOutsideLabel }
public enum TorrentRemoval { Removed, Absent, HeldOutsideLabel }
public sealed class TorrentClientException(TorrentClientFailure failure, string message, Exception? inner = null)
    : InvalidOperationException(message, inner) {
    public TorrentClientFailure Failure { get; } = failure;
}

public abstract class TorrentClientBase : ITorrentClient {
    protected TorrentClientBase(bool cookies = false) {
        var handler = cookies
            ? new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true }
            : new HttpClientHandler();
        Client = new HttpClient(new TransientRetryHandler { InnerHandler = handler }) { Timeout = Secs(30) };
    }

    protected TorrentClientBase(HttpMessageHandler handler) => Client = new HttpClient(handler);
    protected HttpClient Client { get; }
    public abstract TorrentClientKind Kind { get; }
    public abstract bool UsesUsername { get; }
    public abstract string DefaultUrl { get; }
    public abstract Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default);
    public abstract Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default);
    public abstract Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default);
    public abstract Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default);
    public abstract Task<TorrentRemoval> RemoveAsync(TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default);
    public abstract Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default);

    protected static string JoinPath(string directory, string name) {
        if (directory.Length == 0) return name;
        var sep = directory.Contains('\\') && !directory.Contains('/') ? '\\' : '/';
        return directory.TrimEnd('/', '\\') + sep + name;
    }

    protected static TorrentClientException Fail(TorrentClientFailure failure, string message, Exception? inner = null) =>
        new(failure, message, inner);

    protected static bool IsNetworkFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or JsonException or UriFormatException || (ex is TaskCanceledException && !ct.IsCancellationRequested);
}

public interface ITorrentClient {
    TorrentClientKind Kind { get; }
    bool UsesUsername { get; }
    string DefaultUrl { get; }
    Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default);
    Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default);
    Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default);
    Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default);
    Task<TorrentRemoval> RemoveAsync(TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default);
    Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default);
}

public static class DownloadClientSettingsStore {
    public static async Task<TorrentClientSettings> LoadAsync(IAppSettings settings, CancellationToken ct = default) => new(
        TorrentClientKinds.Parse(await settings.GetAsync(SettingKeys.DownloadClientKind, ct)) ?? TorrentClientKind.QBittorrent,
        await settings.GetAsync(SettingKeys.DownloadClientUrl, ct) ?? "",
        await settings.GetAsync(SettingKeys.DownloadClientUsername, ct) ?? "",
        await settings.GetAsync(SettingKeys.DownloadClientPassword, ct) ?? "",
        LabelOrDefault(await settings.GetAsync(SettingKeys.DownloadClientLabel, ct)));
    public static string LabelOrDefault(string? label) =>
        Blank(label) ? TorrentClientSettings.DefaultLabel : label;
    public static string Fingerprint(TorrentClientSettings settings) =>
        $"{settings.Kind.Key()}|{settings.Url.Trim().TrimEnd('/').ToLowerInvariant()}|{settings.Label}";
}

public static class TorrentRemovalModes {
    public const string Never = "never";
    public const string AfterImport = "afterimport";
    public const string AfterSeeding = "afterseeding";
    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch {
        null or "" or Never => Never,
        AfterImport => AfterImport,
        AfterSeeding => AfterSeeding,
        _ => null,
    };
    public static bool Removes(string? mode) => mode is AfterImport or AfterSeeding;
}

public sealed record TorrentSeedTargets(double? Ratio, int? Minutes) {
    public bool IsEmpty => Ratio is null && Minutes is null;
    public bool MetBy(ClientTorrent torrent) =>
        (Ratio is { } ratio && torrent.Ratio is { } has && has >= ratio) ||
        (Minutes is { } minutes && torrent.SeedingTime is { } seeded && seeded >= Mins(minutes));
    public static async Task<TorrentSeedTargets> LoadAsync(IAppSettings settings, CancellationToken ct = default) => new(
        ParseRatio(await settings.GetAsync(SettingKeys.DownloadClientSeedRatio, ct)),
        ParseMinutes(await settings.GetAsync(SettingKeys.DownloadClientSeedMinutes, ct)));
    public static async Task SaveAsync(IAppSettings settings, TorrentSeedTargets targets, CancellationToken ct = default) {
        await settings.SetAsync(SettingKeys.DownloadClientSeedRatio,
            targets.Ratio?.ToString("0.###", Inv), ct);
        await settings.SetAsync(SettingKeys.DownloadClientSeedMinutes,
            targets.Minutes?.ToString(Inv), ct);
    }

    public static double? ParseRatio(string? value) =>
        double.TryParse(value, Float, Inv, out var ratio) && ratio >= 0 && double.IsFinite(ratio)
            ? ratio
            : null;
    public static int? ParseMinutes(string? value) =>
        int.TryParse(value, Integer, Inv, out var minutes) && minutes >= 0
            ? minutes
            : null;
}

public sealed class TorrentClientRegistry(IEnumerable<ITorrentClient> clients) {
    readonly Dictionary<TorrentClientKind, ITorrentClient> _clients = clients.ToDictionary(c => c.Kind);
    public IReadOnlyCollection<ITorrentClient> All => _clients.Values;
    public ITorrentClient For(TorrentClientKind kind) => _clients.TryGetValue(kind, out var client)
        ? client
        : throw new InvalidOperationException($"No driver registered for {kind}");
}
