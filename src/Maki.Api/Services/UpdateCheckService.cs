namespace Maki.Api.Services;

public record UpdateStatus(
    string CurrentVersion, bool IsDevBuild, bool IsDocker, bool UpdateAvailable, string? LatestVersion, string? ReleaseUrl,
    string? ReleaseNotes, DateTimeOffset? CheckedAt) {
    public string Runtime { get; init; } = HostRuntime.Name(HostRuntime.Kind);
    public bool UpdateReady { get; init; }
}

public class UpdateCheckService(
    IHttpClientFactory httpClientFactory, IAppSettings settings, NotificationService notifications, InboxService inbox,
    EventBroadcaster events, IMessageCatalog localizer, IUserLocaleResolver locales, ILogger<UpdateCheckService> logger) {
    public const string HttpClientName = "github-releases";
    public const string ReleasePageClientName = "github-release-page";
    const string Repo = "OrbitMPGH/Maki";
    public static readonly bool IsDocker = HostRuntime.Kind == HostRuntimeKind.Docker;
    UpdateStatus _lastStatus = new(VersionInfo.Version, VersionInfo.IsDevBuild, IsDocker, false, null, null, null, null);
    public UpdateStatus GetStatus() => _lastStatus;
    public async Task<UpdateStatus?> CheckAsync(CancellationToken ct = default) {
        if (VersionInfo.IsDevBuild) {

            _lastStatus = _lastStatus with { CheckedAt = DateTimeOffset.UtcNow };
            return _lastStatus;
        }
        var release = await LatestFromApiAsync(ct) ?? await LatestFromReleasePageAsync(ct);
        if (release?.TagName is null) return null;
        var latestVersion = release.TagName.TrimStart('v', 'V');
        var isNewer = IsNewer(latestVersion, VersionInfo.Version);

        var notes = release.Body
            ?? (EqI(_lastStatus.LatestVersion, latestVersion)
                ? _lastStatus.ReleaseNotes
                : null);
        _lastStatus = new UpdateStatus(VersionInfo.Version, false, IsDocker, isNewer, latestVersion, release.HtmlUrl, notes, DateTimeOffset.UtcNow);
        if (isNewer) {
            var lastNotified = await settings.GetAsync(UpdatesLastNotifiedVersion, ct);
            if (!EqI(lastNotified, latestVersion)) {
                await settings.SetAsync(UpdatesLastNotifiedVersion, latestVersion, ct);
                logger.LogInformation("Update available: {Latest} (running {Current})", latestVersion, VersionInfo.Version);
                var locale = await locales.DefaultAsync(ct);
                notifications.Dispatch(
        NotificationEventType.UpdateAvailable,
        new NotificationMessage(
                    NotificationEventType.UpdateAvailable, Title: localizer.GetFor(locale, "notify.update.available.title"),
                    Body: localizer.GetFor(locale, "notify.update.available.body", new { latest = latestVersion, current = VersionInfo.Version, }),
                    Url: release.HtmlUrl));

                inbox.Raise(
                    InboxEventType.UpdateAvailable,
                    new InboxMessage(
                    Key: "inbox.update.available",
                    Params: InboxMessage.Args(new { latest = latestVersion, current = VersionInfo.Version }),
                    Url: "/settings?tab=system&s=updates"),
                    InboxAudience.Admins);
                _ = events.UpdateAvailable(latestVersion, release.HtmlUrl);
            }
        }
        return _lastStatus;
    }

    async Task<GitHubRelease?> LatestFromApiAsync(CancellationToken ct) {
        try {
            var client = httpClientFactory.CreateClient(HttpClientName);
            return await client.GetFromJsonAsync<GitHubRelease>($"repos/{Repo}/releases/latest", ct);
        } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogWarning(ex, "Update check failed against the GitHub API, trying the release page");
            return null;
        }
    }

    async Task<GitHubRelease?> LatestFromReleasePageAsync(CancellationToken ct) {
        try {
            var client = httpClientFactory.CreateClient(ReleasePageClientName);
            using var request = new HttpRequestMessage(HttpMethod.Head, $"{Repo}/releases/latest");
            using var response = await client.SendAsync(request, ct);
            var tag = TagFromReleaseLocation(response.Headers.Location);
            if (tag is null) {
                logger.LogWarning("Update check failed: the release page answered {Status} without a release tag", (int)response.StatusCode);
                return null;
            }
            return new GitHubRelease(tag, $"https://github.com/{Repo}/releases/tag/{Uri.EscapeDataString(tag)}", null);
        } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogWarning(ex, "Update check failed");
            return null;
        }
    }

    internal static string? TagFromReleaseLocation(Uri? location) {
        const string marker = "/releases/tag/";
        if (location is null) return null;
        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', '#')[0];
        var at = path.IndexOf(marker, Ordinal);
        if (at < 0) return null;
        var tag = Uri.UnescapeDataString(path[(at + marker.Length)..].TrimEnd('/'));
        return tag.Length == 0 || tag.Contains('/') ? null : tag;
    }

    internal static bool IsNewer(string latest, string current) {
        var latestCore = latest.Split('-', '+')[0];
        var currentCore = current.Split('-', '+')[0];
        if (!Version.TryParse(latestCore, out var l) || !Version.TryParse(currentCore, out var c)) return false;

        var currentIsPrerelease = current.Split('+')[0].Contains('-');
        var latestIsPrerelease = latest.Split('+')[0].Contains('-');
        return l > c || (l == c && currentIsPrerelease && !latestIsPrerelease);
    }

    record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName, [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("body")] string? Body);
}
