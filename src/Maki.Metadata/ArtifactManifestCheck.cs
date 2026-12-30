using System.Globalization;
using System.Net;
using System.Text.Json;
using Maki.Core.Configuration;

namespace Maki.Metadata;

/// <summary>
/// Warm-start freshness gate and conditional ETag fetch shared by prebuilt artifact installers.
/// Skips outbound <c>manifest.json</c> requests when a healthy local artifact was already checked
/// against the same URL within <see cref="FreshnessWindow"/>, and sends <c>If-None-Match</c>
/// once the window expires so an unchanged manifest answers 304 without parsing JSON.
/// </summary>
internal static class ArtifactManifestCheck
{
    /// <summary>
    /// Shorter than the 24-hour daily job schedule so scheduled checks always poll, while restarts
    /// inside this window avoid redundant GitHub HTTP, TLS and JSON work.
    /// </summary>
    public static readonly TimeSpan FreshnessWindow = TimeSpan.FromHours(12);

    public enum FetchStatus
    {
        SkippedFresh,
        NotModified,
        Fetched,
        Unavailable,
    }

    public sealed record FetchResult<TManifest>(
        FetchStatus Status,
        TManifest? Manifest,
        string? ETag,
        Exception? Error = null);

    public static async Task<FetchResult<TManifest>> FetchAsync<TManifest>(
        HttpClient client,
        IAppSettings settings,
        string generatedAtKey,
        string manifestUrl,
        bool hasLocalArtifact,
        bool force,
        TimeProvider time,
        CancellationToken ct,
        bool requireInstalledAt = true)
    {
        var canUseCache = !force && hasLocalArtifact;
        if (canUseCache && requireInstalledAt)
        {
            var installedAt = await settings.GetAsync(generatedAtKey, ct);
            if (!DateTime.TryParse(
                    installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            {
                canUseCache = false;
            }
        }

        string? etag = null;
        if (canUseCache)
        {
            var rawStamp = await settings.GetAsync(SettingKeys.ArtifactManifestCheckKey(generatedAtKey), ct);
            if (TryParseStamp(rawStamp, out var checkedAtUtc, out var stampedUrl, out var stampedEtag)
                && string.Equals(stampedUrl, manifestUrl, StringComparison.Ordinal))
            {
                var now = time.GetUtcNow().UtcDateTime;
                if (now >= checkedAtUtc && now - checkedAtUtc < FreshnessWindow)
                {
                    return new FetchResult<TManifest>(FetchStatus.SkippedFresh, default, stampedEtag);
                }

                etag = stampedEtag;
            }
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            if (canUseCache && !string.IsNullOrWhiteSpace(etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (canUseCache && response.StatusCode == HttpStatusCode.NotModified)
            {
                var resolvedEtag = response.Headers.ETag?.ToString() ?? etag;
                await RecordCheckedAsync(settings, generatedAtKey, manifestUrl, resolvedEtag, time, ct);
                return new FetchResult<TManifest>(FetchStatus.NotModified, default, resolvedEtag);
            }

            response.EnsureSuccessStatusCode();
            // From a string, not the bytes: a manifest written on Windows can carry a BOM.
            var json = await response.Content.ReadAsStringAsync(ct);
            var manifest = JsonSerializer.Deserialize<TManifest>(json);
            var responseEtag = response.Headers.ETag?.ToString();
            return new FetchResult<TManifest>(FetchStatus.Fetched, manifest, responseEtag);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new FetchResult<TManifest>(FetchStatus.Unavailable, default, null, ex);
        }
    }

    public static Task RecordCheckedAsync(
        IAppSettings settings,
        string generatedAtKey,
        string manifestUrl,
        string? etag,
        TimeProvider time,
        CancellationToken ct) =>
        settings.SetAsync(
            SettingKeys.ArtifactManifestCheckKey(generatedAtKey),
            FormatStamp(time.GetUtcNow().UtcDateTime, manifestUrl, etag),
            ct);

    public static Task RecordInstalledAsync(
        IAppSettings settings,
        string generatedAtKey,
        DateTime? generatedAt,
        string manifestUrl,
        string? etag,
        TimeProvider time,
        CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var generatedValue = (generatedAt ?? now).ToString("O", CultureInfo.InvariantCulture);
        var checkValue = FormatStamp(now, manifestUrl, etag);
        return settings.SetManyAsync(
            [
                new KeyValuePair<string, string?>(generatedAtKey, generatedValue),
                new KeyValuePair<string, string?>(SettingKeys.ArtifactManifestCheckKey(generatedAtKey), checkValue),
            ],
            ct);
    }

    internal static string FormatStamp(DateTime checkedAtUtc, string manifestUrl, string? etag)
    {
        var cleanEtag = string.IsNullOrWhiteSpace(etag)
            ? string.Empty
            : etag.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{checkedAtUtc.ToUniversalTime():O}\n{manifestUrl}\n{cleanEtag}");
    }

    internal static bool TryParseStamp(string? raw, out DateTime checkedAtUtc, out string manifestUrl, out string? etag)
    {
        checkedAtUtc = default;
        manifestUrl = string.Empty;
        etag = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var parts = raw.Split('\n', 3);
        if (parts.Length < 2
            || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return false;
        }

        checkedAtUtc = parsed.ToUniversalTime();
        manifestUrl = parts[1];
        etag = parts.Length >= 3 && parts[2].Length > 0 ? parts[2] : null;
        return manifestUrl.Length > 0;
    }
}
