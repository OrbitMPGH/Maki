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
    /// inside this window avoid redundant GitHub HTTP, TLS and JSON work. A restart near the end
    /// of the window (for example at 11 hours) skips the startup check and waits for the next
    /// 24-hour scheduled run, so a new publish can wait up to roughly 36 hours in the worst case.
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
        bool requireInstalledAt = true,
        string? localState = null)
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

        var sanitizedLocalState = SanitizeStampLine(localState);
        var expectedLocalState = sanitizedLocalState.Length > 0 ? sanitizedLocalState : null;

        string? etag = null;
        if (canUseCache)
        {
            var rawStamp = await settings.GetAsync(SettingKeys.ArtifactManifestCheckKey(generatedAtKey), ct);
            if (TryParseStamp(rawStamp, out var checkedAtUtc, out var stampedUrl, out var stampedEtag, out var stampedLocalState)
                && string.Equals(stampedUrl, manifestUrl, StringComparison.Ordinal)
                && string.Equals(stampedLocalState, expectedLocalState, StringComparison.Ordinal))
            {
                var now = time.GetUtcNow().UtcDateTime;
                if (now >= checkedAtUtc && now - checkedAtUtc < FreshnessWindow)
                {
                    return new FetchResult<TManifest>(FetchStatus.SkippedFresh, default, stampedEtag);
                }

                etag = stampedEtag;
            }
        }

        string? notModifiedEtag;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            if (canUseCache && !string.IsNullOrWhiteSpace(etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            // ResponseContentRead so HttpClient.Timeout covers the full manifest body as well as headers.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            if (canUseCache && response.StatusCode == HttpStatusCode.NotModified)
            {
                notModifiedEtag = response.Headers.ETag?.ToString() ?? etag;
            }
            else
            {
                response.EnsureSuccessStatusCode();
                // From a string, not the bytes: a manifest written on Windows can carry a BOM.
                var json = await response.Content.ReadAsStringAsync(ct);
                var manifest = JsonSerializer.Deserialize<TManifest>(json);
                var responseEtag = response.Headers.ETag?.ToString();
                return new FetchResult<TManifest>(FetchStatus.Fetched, manifest, responseEtag);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new FetchResult<TManifest>(FetchStatus.Unavailable, default, null, ex);
        }

        await RecordCheckedAsync(settings, generatedAtKey, manifestUrl, notModifiedEtag, time, ct, expectedLocalState);
        return new FetchResult<TManifest>(FetchStatus.NotModified, default, notModifiedEtag);
    }

    public static Task RecordCheckedAsync(
        IAppSettings settings,
        string generatedAtKey,
        string manifestUrl,
        string? etag,
        TimeProvider time,
        CancellationToken ct,
        string? localState = null) =>
        settings.SetAsync(
            SettingKeys.ArtifactManifestCheckKey(generatedAtKey),
            FormatStamp(time.GetUtcNow().UtcDateTime, manifestUrl, etag, localState),
            ct);

    public static Task RecordInstalledAsync(
        IAppSettings settings,
        string generatedAtKey,
        DateTime? generatedAt,
        string manifestUrl,
        string? etag,
        TimeProvider time,
        CancellationToken ct,
        string? localState = null)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var generatedValue = (generatedAt ?? now).ToString("O", CultureInfo.InvariantCulture);
        var checkValue = FormatStamp(now, manifestUrl, etag, localState);
        return settings.SetManyAsync(
            [
                new KeyValuePair<string, string?>(generatedAtKey, generatedValue),
                new KeyValuePair<string, string?>(SettingKeys.ArtifactManifestCheckKey(generatedAtKey), checkValue),
            ],
            ct);
    }

    internal static string FormatStamp(
        DateTime checkedAtUtc, string manifestUrl, string? etag, string? localState = null)
    {
        var cleanEtag = SanitizeStampLine(etag);
        var cleanLocalState = SanitizeStampLine(localState);
        return cleanLocalState.Length > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{checkedAtUtc.ToUniversalTime():O}\n{manifestUrl}\n{cleanEtag}\n{cleanLocalState}")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{checkedAtUtc.ToUniversalTime():O}\n{manifestUrl}\n{cleanEtag}");
    }

    internal static bool TryParseStamp(
        string? raw, out DateTime checkedAtUtc, out string manifestUrl, out string? etag) =>
        TryParseStamp(raw, out checkedAtUtc, out manifestUrl, out etag, out _);

    internal static bool TryParseStamp(
        string? raw, out DateTime checkedAtUtc, out string manifestUrl, out string? etag, out string? localState)
    {
        checkedAtUtc = default;
        manifestUrl = string.Empty;
        etag = null;
        localState = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var parts = raw.Split('\n');
        if (parts.Length < 2 || parts.Length > 4
            || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            || string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        checkedAtUtc = parsed.ToUniversalTime();
        manifestUrl = parts[1];
        etag = parts.Length >= 3 && parts[2].Length > 0 ? parts[2] : null;
        localState = parts.Length >= 4 && parts[3].Length > 0 ? parts[3] : null;
        return true;
    }

    private static string SanitizeStampLine(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
}
