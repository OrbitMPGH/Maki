using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Maki.Metadata.CoRead;

/// <summary>
/// What the published manifest says about a co-read artifact. Field names match the JSON written
/// by <c>distribution/graph-artifact.cs</c>.
/// </summary>
public record CoReadManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }

    [JsonPropertyName("formatVersion")] public int? FormatVersion { get; init; }

    [JsonPropertyName("bundleVersion")] public string? BundleVersion { get; init; }

    [JsonPropertyName("reserveSpec")] public string? ReserveSpec { get; init; }

    [JsonPropertyName("pairCount")] public long PairCount { get; init; }

    [JsonPropertyName("seriesCount")] public long SeriesCount { get; init; }

    [JsonPropertyName("userCount")] public long UserCount { get; init; }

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
public record CoReadResult(bool Installed, string Reason, long? PairCount = null, object? ReasonArgs = null);

/// <summary>
/// Downloads and installs the co-read graph published alongside Maki. Deliberately shaped like
/// <see cref="RecoGraph.RecoGraphInstaller"/>, including the reasons: this artifact cannot be built
/// locally either (it is days of paced requests against AniList with a tool that does not ship with
/// the app), so downloading is the only way an install gets the channel, and an absent artifact has
/// to stay a clean no-op rather than an error.
///
/// <para>
/// <b>One guard is not shared, and it is the important one.</b> The co-read fetcher's working
/// database sits next to the artifact, has a near-identical name, and holds <c>user_entry</c> — the
/// per-user reading rows the whole pipeline exists to keep local. Publishing it by mistake would be
/// a privacy incident rather than a broken feature, so <see cref="ValidateStaged"/> refuses any file
/// carrying that table outright, before it is ever swapped in. That check is cheap, and it is the
/// last place the mistake can still be caught.
/// </para>
/// </summary>
public class CoReadInstaller(
    IHttpClientFactory httpClientFactory,
    CoReadOptions options,
    CoReadCache cache,
    IAppSettings settings,
    ILogger<CoReadInstaller> logger)
{
    public const string HttpClientName = "coread-graph";

    private readonly SemaphoreSlim _installGate = new(1, 1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// The schema this build understands. Bumped only when the <c>pair</c> table's shape changes in
    /// a way <c>CoReadCache</c> could not read; a newer artifact is refused rather than half-read.
    /// </summary>
    public const int SupportedSchemaVersion = 1;

    public const int SupportedFormatVersion = 1;

    /// <summary>A moving tag, so the manifest URL stays the same across republishes.</summary>
    public const string ReleaseTag = "coread-graph-latest";

    public string DefaultManifestUrl =>
        $"https://github.com/OrbitMPGH/Maki/releases/download/{ReleaseTag}/manifest.json";

    /// <summary>
    /// Sanity floor: an artifact this small is a mispublish, not a small graph. Well under the
    /// ~1.18M pairs a real one carries, so it only catches a truncated or half-written file.
    /// </summary>
    private const long MinPairs = 1000;

    /// <summary>
    /// Tied to the channel's own kill-switch: if recommendations may not use the co-read graph,
    /// there is nothing to be gained by downloading it. Default on, matching how the switch reads
    /// elsewhere.
    /// </summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsCoRead, ct) != "false";

    /// <summary>
    /// Installs the published graph when it is compatible with this build and newer than what is
    /// already here. <paramref name="force"/> skips only the freshness check (for a manual
    /// "download now"), never the compatibility or safety ones.
    /// </summary>
    public async Task<CoReadResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct))
        {
            return new CoReadResult(false, "install.coread.disabled");
        }

        var manifestUrl = await settings.GetAsync(SettingKeys.RecommendationsCoReadUrl, ct);
        manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();

        var client = httpClientFactory.CreateClient(HttpClientName);
        var fetch = await ArtifactManifestCheck.FetchAsync<CoReadManifest>(
            client, settings, SettingKeys.RecommendationsCoReadGeneratedAt, manifestUrl,
            hasLocalArtifact: cache.HasArtifact, force, Time, ct);
        if (fetch.Status is ArtifactManifestCheck.FetchStatus.SkippedFresh or ArtifactManifestCheck.FetchStatus.NotModified)
        {
            return new CoReadResult(false, "install.coread.current");
        }

        if (fetch.Status == ArtifactManifestCheck.FetchStatus.Unavailable)
        {
            // Debug, not warning: until an artifact is published this is the normal state of every
            // install, and it must not fill logs with something nobody can act on.
            logger.LogDebug(fetch.Error, "Co-read graph manifest unavailable at {Url}", manifestUrl);
            return new CoReadResult(false, "install.coread.manifestUnavailable");
        }

        var manifest = fetch.Manifest;

        var compact = SelectCompact(manifest);
        if (manifest is null || (compact is null && string.IsNullOrWhiteSpace(manifest.Url)))
        {
            return new CoReadResult(false, "install.coread.manifestMalformed");
        }

        if (manifest.SchemaVersion > SupportedSchemaVersion
            || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation(
                "Ignoring the published co-read graph: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new CoReadResult(false, "install.graph.schemaNewer");
        }

        if (ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning(
                "Refusing the published co-read graph: reserveSpec '{Reserve}' is an evaluation build",
                manifest.ReserveSpec);
            return new CoReadResult(false, "install.graph.evaluationBuild");
        }

        if (manifest.PairCount < MinPairs)
        {
            return new CoReadResult(false, "install.graph.truncated");
        }

        if (!force && !await IsNewerThanLocalAsync(manifest, ct))
        {
            await ArtifactManifestCheck.RecordCheckedAsync(
                settings, SettingKeys.RecommendationsCoReadGeneratedAt, manifestUrl, fetch.ETag, Time, ct);
            return new CoReadResult(false, "install.coread.current");
        }

        Directory.CreateDirectory(options.StagingDirectory);
        var staging = Path.Combine(options.StagingDirectory, compact is not null ? "coread-edges.mkbin.partial" : "coread-edges.db.partial");
        var stagingDurable = Path.Combine(options.StagingDirectory, "coread-edges.mkpairs.partial");

        if (!_installGate.Wait(0))
        {
            return new CoReadResult(false, "install.alreadyRunning");
        }

        try
        {
            long pairs;
            if (compact is not null)
            {
                await DownloadAndDecompressAsync(client, compact.Url!, compact.SizeBytes, compact.Sha256, staging, ct);
                pairs = CompactGraphWire.DecodeCoreadToDurable(
                    staging, stagingDurable, CoReadCache.SnapshotMagic, SupportedFormatVersion, MinPairs, manifest.PairCount);
                await cache.SwapDurableAsync(stagingDurable, ct);
            }
            else
            {
                await DownloadAndDecompressAsync(client, manifest.Url!, manifest.SizeBytes, manifest.Sha256, staging, ct);
                pairs = ValidateStaged(staging, manifest);
                await cache.SwapDatabaseAsync(staging, ct);
            }

            await ArtifactManifestCheck.RecordInstalledAsync(
                settings, SettingKeys.RecommendationsCoReadGeneratedAt, manifest.GeneratedAt, manifestUrl, fetch.ETag, Time, ct);

            logger.LogInformation("Installed the co-read graph ({Pairs} pairs)", pairs);

            return new CoReadResult(true, "install.coread.installed", pairs, new { pairs });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Co-read graph install failed");
            return new CoReadResult(false, $"Install failed: {ex.Message}");
        }
        finally
        {
            TryDelete(staging);
            TryDelete(stagingDurable);
            _installGate.Release();
        }
    }

    private static CompactArtifactManifest? SelectCompact(CoReadManifest? manifest) =>
        manifest?.Compact is { WireVersion: >= 1 and <= CompactGraphWire.CurrentWireVersion, Url.Length: > 0 } c
            ? c
            : null;

    /// <summary>
    /// True when the published artifact is newer than the one we installed, or when there is no
    /// usable local graph at all. Never installs <em>older</em> than what is here.
    /// </summary>
    private async Task<bool> IsNewerThanLocalAsync(CoReadManifest manifest, CancellationToken ct)
    {
        if (!cache.HasArtifact)
        {
            return true;
        }

        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsCoReadGeneratedAt, ct);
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
            "Downloading the co-read graph ({Size:N0} MB)…", sizeBytes / 1_000_000);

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
    internal static long ValidateStaged(string staging, CoReadManifest manifest)
    {
        using var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False");
        conn.Open();

        ArtifactChecks.RequireIntegrity(conn, "graph");

        // The fetcher's working database is what this is most likely to be by mistake, and it holds
        // one row per user per series read. Refusing it here does not undo a publish, but it does
        // stop every install that would otherwise have downloaded and kept a copy, and it makes the
        // mistake loud instead of silent.
        ArtifactChecks.RefusePerUserTables(conn, "fetcher's");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "co-read graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-read graph");

        using (var shape = conn.CreateCommand())
        {
            shape.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'pair'";
            if (shape.ExecuteScalar() is not long found || found == 0)
            {
                throw new InvalidOperationException("downloaded file has no 'pair' table");
            }
        }

        // fetch-coread-graph.cs build --fold-out leaves a quarter of the readers out so the eval
        // can grade the graph. Such a file looks fine at runtime, so it is refused by its own
        // label. Exports from before that option carry no trainingFold and saw every reader.
        using (var fold = conn.CreateCommand())
        {
            fold.CommandText = "SELECT value FROM meta WHERE key = 'trainingFold'";
            string? trained = null;
            try
            {
                trained = fold.ExecuteScalar()?.ToString();
            }
            catch (SqliteException)
            {
            }

            if (trained is { Length: > 0 } && !trained.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"downloaded graph is a fold-limited evaluation build (trained on folds '{trained}')");
            }
        }

        // The shipped co-read graph backs completion-only captions ("Readers who finished X also
        // finished this"), so a mixed-status experimental export must never replace it. Exports
        // built before meta.statuses existed are completion-only.
        using (var statusesCmd = conn.CreateCommand())
        {
            statusesCmd.CommandText = "SELECT value FROM meta WHERE key = 'statuses'";
            string? statuses = null;
            try
            {
                statuses = statusesCmd.ExecuteScalar()?.ToString();
            }
            catch (SqliteException)
            {
            }

            if (!ArtifactChecks.IsCompletionOnlyStatuses(statuses))
            {
                throw new InvalidOperationException(
                    $"downloaded co-read graph was built from non-completion statuses ('{statuses}')");
            }
        }

        using var stats = conn.CreateCommand();
        stats.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN a_id = b_id THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN strength IS NULL OR NOT (strength > 0) THEN 1 ELSE 0 END), 0)
            FROM pair
            """;
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var pairs = reader.GetInt64(0);
        var selfPairs = reader.GetInt64(1);
        var badStrengths = reader.GetInt64(2);

        if (pairs < MinPairs)
        {
            throw new InvalidOperationException($"downloaded graph holds only {pairs} pairs");
        }

        if (selfPairs > 0)
        {
            throw new InvalidOperationException($"downloaded graph has {selfPairs} self-pairs");
        }

        // Written as `strength IS NULL OR NOT (strength > 0)` rather than `<= 0`, because a
        // three-valued comparison against NULL yields NULL and the CASE would fall through to 0 —
        // the row would pass. NULL is the case that actually occurs: SQLite has no NaN, it stores
        // one as NULL, and CoReadCache would then read the edge as weightless rather than as
        // broken. A zero or negative strength is the other half; both mean the file was not
        // produced by the exporter.
        if (badStrengths > 0)
        {
            throw new InvalidOperationException(
                $"downloaded graph has {badStrengths} missing or non-positive strengths");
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
