using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Maki.Api.Services.Upscaling;

/// <summary>The four Debian packages that make Intel's OpenCL runtime.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GpuRuntimePackageKind>))]
public enum GpuRuntimePackageKind
{
    OpenClIcd,
    Gmm,
    IgcCore,
    IgcOpenCl,
}

/// <param name="Sha256">Lower-case hex.</param>
/// <param name="ChecksumSource"><see cref="GpuRuntimeReleases.IntelSums"/>, or <see cref="GpuRuntimeReleases.GitHubDigest"/> when Intel published no sum for the file.</param>
public sealed record GpuRuntimePackage(GpuRuntimePackageKind Kind, string Name, string Url, long Size, string Sha256, string ChecksumSource);

/// <summary>One compute-runtime release with the graphics compiler release it names.</summary>
/// <param name="Version">Both versions, such as <c>26.44.40734.8-igc2.43.9</c>, which names the install folder.</param>
public sealed record GpuRuntimeRelease(string Version, string ComputeRuntime, string Compiler, IReadOnlyList<GpuRuntimePackage> Packages)
{
    [JsonIgnore]
    public long TotalBytes => Packages.Sum(p => p.Size);
}

/// <summary>
/// Works out Intel's latest runtime from GitHub: <c>intel/compute-runtime</c>'s latest release (the OpenCL driver and
/// gmmlib, with a <c>ww*.sum</c> asset holding their SHA-256), and the <c>intel/intel-graphics-compiler</c> release
/// its notes name (the compiler, whose notes list their own SHA-256). Two API calls, no token, nothing about the
/// instance in any header.
/// </summary>
internal static partial class GpuRuntimeReleases
{
    public const string IntelSums = "intel";
    public const string GitHubDigest = "githubDigest";

    internal const string LatestUrl = "https://api.github.com/repos/intel/compute-runtime/releases/latest";
    internal const string CompilerUrl = "https://api.github.com/repos/intel/intel-graphics-compiler/releases/tags/";
    internal const string ComputeRuntimeDownloads = "https://github.com/intel/compute-runtime/releases/download/";
    internal const string CompilerDownloads = "https://github.com/intel/intel-graphics-compiler/releases/download/";

    internal sealed record Asset(string Name, long Size, string Url, string? Digest);

    internal sealed record Release(string Tag, string Body, IReadOnlyList<Asset> Assets);

    [GeneratedRegex(@"^intel-opencl-icd_(?<v>[0-9][0-9A-Za-z.+~-]*)_amd64\.deb$")]
    private static partial Regex OpenClIcdName();

    [GeneratedRegex(@"^libigdgmm[0-9]+_[0-9][0-9A-Za-z.+~-]*_amd64\.deb$")]
    private static partial Regex GmmName();

    [GeneratedRegex(@"^intel-igc-core-[0-9]+_(?<v>[0-9][0-9A-Za-z.+~-]*)_amd64\.deb$")]
    private static partial Regex IgcCoreName();

    [GeneratedRegex(@"^intel-igc-opencl-[0-9]+_[0-9][0-9A-Za-z.+~-]*_amd64\.deb$")]
    private static partial Regex IgcOpenClName();

    [GeneratedRegex(@"^ww[0-9]+\.sum$")]
    private static partial Regex SumsName();

    [GeneratedRegex(@"^\s*(?<sha>[0-9a-fA-F]{64})\s+\*?(?<name>\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex SumLine();

    [GeneratedRegex(@"(?:github\.com/intel/intel-graphics-compiler/releases/(?:download|tag)/|intel/intel-graphics-compiler@)(?<tag>v?[0-9][0-9A-Za-z.+_-]*[0-9A-Za-z])")]
    private static partial Regex CompilerTagRef();

    [GeneratedRegex(@"^[0-9][0-9A-Za-z.+_-]*$")]
    private static partial Regex SafeVersion();

    public static GpuRuntimePackageKind? KindOf(string fileName) =>
        OpenClIcdName().IsMatch(fileName) ? GpuRuntimePackageKind.OpenClIcd
        : GmmName().IsMatch(fileName) ? GpuRuntimePackageKind.Gmm
        : IgcCoreName().IsMatch(fileName) ? GpuRuntimePackageKind.IgcCore
        : IgcOpenClName().IsMatch(fileName) ? GpuRuntimePackageKind.IgcOpenCl
        : null;

    /// <summary>A version that is safe as a folder name: starts with a digit, no separators, no <c>..</c>.</summary>
    public static bool IsSafeVersion(string version) =>
        version.Length <= 100 && SafeVersion().IsMatch(version) && !version.Contains("..", StringComparison.Ordinal);

    public static string VersionOf(string computeRuntime, string compiler) => $"{computeRuntime}-igc{compiler}";

    /// <summary>Lines of <c>sha256sum</c> output, by file name.</summary>
    public static Dictionary<string, string> ParseSums(string text)
    {
        var sums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in SumLine().Matches(text))
        {
            sums[match.Groups["name"].Value] = match.Groups["sha"].Value.ToLowerInvariant();
        }

        return sums;
    }

    /// <summary>The compiler tag a compute-runtime release's notes name, or null when they name none or several.</summary>
    public static string? CompilerTag(string body)
    {
        var tags = CompilerTagRef().Matches(body).Select(m => m.Groups["tag"].Value).Distinct(StringComparer.Ordinal).ToList();
        return tags.Count == 1 ? tags[0] : null;
    }

    public static Release ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var assets = new List<Asset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (name is null || url is null)
                {
                    continue;
                }

                var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
                var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                assets.Add(new Asset(name, size, url, digest));
            }
        }

        return new Release(
            root.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? string.Empty : string.Empty,
            root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() ?? string.Empty : string.Empty,
            assets);
    }

    /// <summary>
    /// The runtime from the two releases and the compute-runtime's sums. Every package must be there, at Intel's own
    /// download address, with a SHA-256 from Intel (or, only when Intel lists none for it, GitHub's digest; when both
    /// exist they must agree).
    /// </summary>
    public static GpuRuntimeRelease Build(Release computeRuntime, string computeRuntimeSums, Release compiler)
    {
        var crVersion = computeRuntime.Tag;
        var igcVersion = compiler.Tag.StartsWith('v') ? compiler.Tag[1..] : compiler.Tag;
        if (!IsSafeVersion(crVersion) || !IsSafeVersion(igcVersion))
        {
            throw Unavailable($"Unexpected release tags '{computeRuntime.Tag}' and '{compiler.Tag}'.");
        }

        var crSums = ParseSums(computeRuntimeSums);
        var igcSums = ParseSums(compiler.Body);
        var packages = new List<GpuRuntimePackage>
        {
            Package(GpuRuntimePackageKind.OpenClIcd, computeRuntime, crSums, ComputeRuntimeDownloads),
            Package(GpuRuntimePackageKind.Gmm, computeRuntime, crSums, ComputeRuntimeDownloads),
            Package(GpuRuntimePackageKind.IgcCore, compiler, igcSums, CompilerDownloads),
            Package(GpuRuntimePackageKind.IgcOpenCl, compiler, igcSums, CompilerDownloads),
        };
        return new GpuRuntimeRelease(VersionOf(crVersion, igcVersion), crVersion, igcVersion, packages);
    }

    private static GpuRuntimePackage Package(GpuRuntimePackageKind kind, Release release, Dictionary<string, string> sums, string downloads)
    {
        var matches = release.Assets.Where(a => KindOf(a.Name) == kind).ToList();
        if (matches.Count != 1)
        {
            throw Unavailable($"Release {release.Tag} has {matches.Count} {kind} packages.");
        }

        var asset = matches[0];
        if (!asset.Url.StartsWith(downloads, StringComparison.Ordinal) || asset.Size <= 0)
        {
            throw Unavailable($"Release {release.Tag} lists {asset.Name} at an unexpected address.");
        }

        var digest = asset.Digest is { } d && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && d.Length == 71
            ? d[7..].ToLowerInvariant()
            : null;
        if (sums.TryGetValue(asset.Name, out var sha))
        {
            if (digest is not null && digest != sha)
            {
                throw new GpuRuntimeException(GpuRuntime.Checksum,
                    $"Intel's SHA-256 for {asset.Name} ({sha}) differs from GitHub's ({digest}).");
            }

            return new GpuRuntimePackage(kind, asset.Name, asset.Url, asset.Size, sha, IntelSums);
        }

        if (digest is not null)
        {
            return new GpuRuntimePackage(kind, asset.Name, asset.Url, asset.Size, digest, GitHubDigest);
        }

        throw Unavailable($"No SHA-256 is published for {asset.Name}.");
    }

    /// <summary>The compute-runtime and compiler versions an offline folder's file names carry, as in <see cref="VersionOf"/>.</summary>
    public static string? VersionFromFiles(string openClIcd, string igcCore)
    {
        var cr = OpenClIcdName().Match(openClIcd);
        var igc = IgcCoreName().Match(igcCore);
        if (!cr.Success || !igc.Success)
        {
            return null;
        }

        // Debian revision (-0) and build number (+23453) are not part of the release tags.
        var crVersion = cr.Groups["v"].Value;
        var dash = crVersion.LastIndexOf('-');
        crVersion = dash > 0 ? crVersion[..dash] : crVersion;
        var igcVersion = igc.Groups["v"].Value;
        var plus = igcVersion.IndexOf('+', StringComparison.Ordinal);
        igcVersion = plus > 0 ? igcVersion[..plus] : igcVersion;
        var version = VersionOf(crVersion, igcVersion);
        return IsSafeVersion(version) ? version : null;
    }

    public static async Task<GpuRuntimeRelease> DiscoverAsync(HttpClient client, CancellationToken ct)
    {
        var computeRuntime = ParseRelease(await GetApiAsync(client, LatestUrl, ct));
        var tag = CompilerTag(computeRuntime.Body)
            ?? throw Unavailable($"Release {computeRuntime.Tag} does not name one graphics compiler release.");
        if (!IsSafeVersion(tag.TrimStart('v')))
        {
            throw Unavailable($"Unexpected graphics compiler tag '{tag}'.");
        }

        var sums = new List<string>();
        foreach (var asset in computeRuntime.Assets.Where(a => SumsName().IsMatch(a.Name)))
        {
            if (!asset.Url.StartsWith(ComputeRuntimeDownloads, StringComparison.Ordinal))
            {
                continue;
            }

            using var response = await client.GetAsync(asset.Url, ct);
            response.EnsureSuccessStatusCode();
            sums.Add(await response.Content.ReadAsStringAsync(ct));
        }

        var compiler = ParseRelease(await GetApiAsync(client, CompilerUrl + Uri.EscapeDataString(tag), ct));
        return Build(computeRuntime, string.Join('\n', sums), compiler);
    }

    private static async Task<string> GetApiAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0")
        {
            DateTimeOffset? reset = response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
                && long.TryParse(values.FirstOrDefault(), out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
            throw new GpuRuntimeException(GpuRuntime.ReleaseUnavailable, "GitHub's API rate limit was reached.") { RetryAt = reset };
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static GpuRuntimeException Unavailable(string message) => new(GpuRuntime.ReleaseUnavailable, message);
}
