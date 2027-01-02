using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Maki.Metadata.RecoGraph;

/// <summary>
/// What the published manifest says about a graph artifact. Field names match the JSON written by
/// <c>distribution/graph-artifact.cs</c>.
/// </summary>
public record RecoGraphManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }

    [JsonPropertyName("formatVersion")] public int? FormatVersion { get; init; }

    [JsonPropertyName("bundleVersion")] public string? BundleVersion { get; init; }

    [JsonPropertyName("reserveSpec")] public string? ReserveSpec { get; init; }

    [JsonPropertyName("pairCount")] public long PairCount { get; init; }

    [JsonPropertyName("seriesCount")] public long SeriesCount { get; init; }

    [JsonPropertyName("providers")] public string? Providers { get; init; }

    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("compact")] public CompactArtifactManifest? Compact { get; init; }
}

/// <summary>
/// Outcome of one install attempt, for logs and the settings UI.
/// <para>
/// <see cref="Reason"/> is a server message catalogue key, not display text; this project has no
/// <c>ILocalizer</c> (see <c>AGENTS.md</c>'s directory ownership), so the caller in <c>Maki.Api</c>
/// renders it. <c>Install failed: {ex.Message}</c> is the one exception: it embeds a raw exception
/// message and stays unconverted, same as every other site in this codebase that does that.
/// </para>
/// </summary>
public record RecoGraphResult(bool Installed, string Reason, long? PairCount = null, object? ReasonArgs = null);

/// <summary>
/// Downloads and installs the co-recommendation graph published alongside Maki.
///
/// <para>
/// Unlike the embedding index, this one cannot be built locally at all: it is days of paced
/// requests against two third-party sites, and the fetcher that produces it does not ship with the
/// app. Downloading is the only way an install gets the channel, which is why an absent artifact
/// has to stay a clean no-op rather than an error - see <see cref="RecoGraphCache"/>.
/// </para>
///
/// <para>
/// The file is derived public data, so replacing it loses nothing the user authored. That is what
/// makes the blunt "swap the file" approach acceptable, and it is why the guards below are about
/// <em>compatibility</em> rather than data safety: a wrong-shaped file would leave the channel
/// silently contributing nothing rather than loudly failing.
/// </para>
/// </summary>
public class RecoGraphInstaller(
    IHttpClientFactory httpClientFactory,
    RecoGraphOptions options,
    RecoGraphCache cache,
    IAppSettings settings,
    ILogger<RecoGraphInstaller> logger)
{
    public const string HttpClientName = "reco-graph";

    private readonly SemaphoreSlim _installGate = new(1, 1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// The schema this build understands. Bumped only when the <c>pair</c> table's shape changes in
    /// a way <see cref="RecoGraphCache.ReadPairs"/> could not read; a newer artifact is refused
    /// rather than half-read.
    /// </summary>
    public const int SupportedSchemaVersion = 1;

    public const int SupportedFormatVersion = 1;

    /// <summary>A moving tag, so the manifest URL stays the same across republishes.</summary>
    public const string ReleaseTag = "reco-graph-latest";

    public string DefaultManifestUrl =>
        $"https://github.com/OrbitMPGH/Maki/releases/download/{ReleaseTag}/manifest.json";

    /// <summary>
    /// Sanity floor: an artifact this small is a mispublish, not a small graph. Well under the
    /// ~116k pairs a real one carries, so it only catches a truncated or half-written file.
    /// </summary>
    private const long MinPairs = 1000;

    /// <summary>
    /// Tied to the channel's own kill-switch: if recommendations may not use the graph, there is
    /// nothing to be gained by downloading it. Default on, matching how the switch reads elsewhere.
    /// </summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsCoGraph, ct) != "false";

    /// <summary>
    /// Installs the published graph when it is compatible with this build and newer than what is
    /// already here. <paramref name="force"/> skips only the freshness check (for a manual
    /// "download now"), never the compatibility ones.
    /// </summary>
    public async Task<RecoGraphResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct))
        {
            return new RecoGraphResult(false, "install.recoGraph.disabled");
        }

        var manifestUrl = await settings.GetAsync(SettingKeys.RecommendationsCoGraphUrl, ct);
        manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();

        var client = httpClientFactory.CreateClient(HttpClientName);
        var fetch = await ArtifactManifestCheck.FetchAsync<RecoGraphManifest>(
            client, settings, SettingKeys.RecommendationsCoGraphGeneratedAt, manifestUrl,
            hasLocalArtifact: cache.HasArtifact, force, Time, ct);
        if (fetch.Status is ArtifactManifestCheck.FetchStatus.SkippedFresh or ArtifactManifestCheck.FetchStatus.NotModified)
        {
            return new RecoGraphResult(false, "install.recoGraph.current");
        }

        if (fetch.Status == ArtifactManifestCheck.FetchStatus.Unavailable)
        {
            // Debug, not warning: until an artifact is actually published this is the normal state
            // of every install, and it must not fill logs with something nobody can act on.
            logger.LogDebug(fetch.Error, "Co-recommendation graph manifest unavailable at {Url}", manifestUrl);
            return new RecoGraphResult(false, "install.recoGraph.manifestUnavailable");
        }

        var manifest = fetch.Manifest;

        var compact = SelectCompact(manifest);
        if (manifest is null || (compact is null && string.IsNullOrWhiteSpace(manifest.Url)))
        {
            return new RecoGraphResult(false, "install.recoGraph.manifestMalformed");
        }

        if (manifest.SchemaVersion > SupportedSchemaVersion
            || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation(
                "Ignoring the published co-recommendation graph: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new RecoGraphResult(false, "install.graph.schemaNewer");
        }

        if (ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning(
                "Refusing the published co-recommendation graph: reserveSpec '{Reserve}' is an evaluation build",
                manifest.ReserveSpec);
            return new RecoGraphResult(false, "install.graph.evaluationBuild");
        }

        if (manifest.PairCount < MinPairs)
        {
            return new RecoGraphResult(false, "install.graph.truncated");
        }

        if (!force && !await IsNewerThanLocalAsync(manifest, ct))
        {
            await ArtifactManifestCheck.RecordCheckedAsync(
                settings, SettingKeys.RecommendationsCoGraphGeneratedAt, manifestUrl, fetch.ETag, Time, ct);
            return new RecoGraphResult(false, "install.recoGraph.current");
        }

        Directory.CreateDirectory(options.StagingDirectory);
        var staging = Path.Combine(options.StagingDirectory, compact is not null ? "reco-edges.mkbin.partial" : "reco-edges.db.partial");
        var stagingDurable = Path.Combine(options.StagingDirectory, "reco-edges.mkpairs.partial");

        if (!_installGate.Wait(0))
        {
            return new RecoGraphResult(false, "install.alreadyRunning");
        }

        try
        {
            long pairs;
            if (compact is not null)
            {
                await DownloadAndDecompressAsync(client, compact.Url!, compact.SizeBytes, compact.Sha256, staging, ct);
                pairs = CompactGraphWire.DecodeRecoToDurable(
                    staging, stagingDurable, RecoGraphCache.SnapshotMagic, SupportedFormatVersion, MinPairs, manifest.PairCount);
                await cache.SwapDurableAsync(stagingDurable, ct);
            }
            else
            {
                await DownloadAndDecompressAsync(client, manifest.Url!, manifest.SizeBytes, manifest.Sha256, staging, ct);
                pairs = ValidateStaged(staging, manifest);
                await cache.SwapDatabaseAsync(staging, ct);
            }

            await ArtifactManifestCheck.RecordInstalledAsync(
                settings, SettingKeys.RecommendationsCoGraphGeneratedAt, manifest.GeneratedAt, manifestUrl, fetch.ETag, Time, ct);

            logger.LogInformation("Installed the co-recommendation graph ({Pairs} pairs)", pairs);

            return new RecoGraphResult(true, "install.recoGraph.installed", pairs, new { pairs });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Co-recommendation graph install failed");
            return new RecoGraphResult(false, $"Install failed: {ex.Message}");
        }
        finally
        {
            TryDelete(staging);
            TryDelete(stagingDurable);
            _installGate.Release();
        }
    }

    private static CompactArtifactManifest? SelectCompact(RecoGraphManifest? manifest) =>
        manifest?.Compact is { WireVersion: >= 1 and <= CompactGraphWire.CurrentWireVersion, Url.Length: > 0 } c
            ? c
            : null;

    /// <summary>
    /// True when the published artifact is newer than the one we installed, or when there is no
    /// usable local graph at all. Never installs <em>older</em> than what is here.
    /// </summary>
    private async Task<bool> IsNewerThanLocalAsync(RecoGraphManifest manifest, CancellationToken ct)
    {
        if (!cache.HasArtifact)
        {
            return true;
        }

        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsCoGraphGeneratedAt, ct);
        if (!DateTime.TryParse(
                installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed))
        {
            // A file is present that we did not put there, or a marker lost to a settings reset.
            // Installing over it is the right call: the published artifact is the known quantity.
            return true;
        }

        return manifest.GeneratedAt is not { } published || published > installed;
    }

    private async Task DownloadAndDecompressAsync(
        HttpClient client, string url, long sizeBytes, string? expectedSha256, string staging, CancellationToken ct)
    {
        logger.LogInformation(
            "Downloading the co-recommendation graph ({Size:N0} KB)…", sizeBytes / 1000);

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        // Hash the compressed bytes as they stream past, so a truncated or tampered artifact is
        // caught without buffering the file twice.
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var network = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct)))
        await using (var hashing = new HashingReadStream(network, sha256))
        await using (var decompressor = new DecompressionStream(hashing))
        await using (var output = File.Create(staging))
        {
            await decompressor.CopyToAsync(output, ct);
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return;
        }

        var actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"checksum mismatch (expected {expectedSha256}, got {actual})");
        }
    }

    /// <summary>Opens the staged file and proves it is a usable graph before it replaces the live one.</summary>
    internal static long ValidateStaged(string staging, RecoGraphManifest manifest)
    {
        using var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False");
        conn.Open();

        ArtifactChecks.RequireIntegrity(conn, "graph");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "co-recommendation graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-recommendation graph");

        // The fetcher's working database has an `edge` table and no `pair` table. Loading it would
        // yield an empty graph rather than an error, so name the mistake here instead.
        using (var shape = conn.CreateCommand())
        {
            shape.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'pair'";
            if (shape.ExecuteScalar() is not long found || found == 0)
            {
                throw new InvalidOperationException("downloaded file has no 'pair' table");
            }
        }

        using var stats = conn.CreateCommand();
        stats.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN a_id = b_id THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN anilist_votes < 0 OR mal_votes < 0 THEN 1 ELSE 0 END), 0)
            FROM pair
            """;
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var pairs = reader.GetInt64(0);
        var selfPairs = reader.GetInt64(1);
        var negativeVotes = reader.GetInt64(2);

        if (pairs < MinPairs)
        {
            throw new InvalidOperationException($"downloaded graph holds only {pairs} pairs");
        }

        if (selfPairs > 0)
        {
            throw new InvalidOperationException($"downloaded graph has {selfPairs} self-pairs");
        }

        // log1p of a negative is NaN, which would poison every score it touched.
        if (negativeVotes > 0)
        {
            throw new InvalidOperationException($"downloaded graph has {negativeVotes} negative vote counts");
        }

        // Not fatal in principle - the count is the publisher's claim, not a contract - but a big
        // shortfall means we fetched something other than what was advertised.
        if (manifest.PairCount > 0 && pairs < manifest.PairCount * 0.95)
        {
            throw new InvalidOperationException(
                $"downloaded graph holds {pairs} pairs, well short of the {manifest.PairCount} advertised");
        }

        return pairs;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
