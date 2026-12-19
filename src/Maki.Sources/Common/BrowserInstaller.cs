using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Maki.Core.Storage;

namespace Maki.Sources.Common;

public enum BrowserInstallState
{
    NotInstalled,
    Installing,
    Installed,
    Failed,
}

public sealed class BrowserUnavailableException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class BrowserInstaller : IDisposable
{
    public const string HttpClientName = "headless-browser";
    // Keep Version and Revision aligned with distribution/docker/Dockerfile.
    public const string Version = "149.0.7827.55";
    public const string Revision = "1228";
    public const long RequiredFreeBytes = 600L * 1024 * 1024;

    private const string MarkerName = "INSTALLATION_COMPLETE";
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LockWait = TimeSpan.FromMinutes(30);

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ILogger _logger;
    private readonly string? _directory;
    private readonly BrowserBuild? _build;
    private readonly TimeSpan _stallTimeout;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _install;
    private volatile bool _confirmed;
    private DateTimeOffset _failedAt;

    public BrowserInstaller(IHttpClientFactory? httpClientFactory, ILogger<BrowserInstaller> logger)
        : this(httpClientFactory, logger, BrowserDirectory(), Build(), DefaultStallTimeout) { }

    internal BrowserInstaller(
        IHttpClientFactory? httpClientFactory, ILogger logger, string? directory, BrowserBuild? build, TimeSpan stallTimeout)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _directory = directory;
        _build = build;
        _stallTimeout = stallTimeout;
    }

    public BrowserInstallState State { get; private set; } = BrowserInstallState.NotInstalled;
    public int? Percent { get; private set; }
    public string? Error { get; private set; }

    internal string? Executable => _directory is { } dir && _build is { } build ? Path.Combine(dir, build.Executable) : null;
    internal string? InstallDirectory => _directory;
    private string? Marker => _directory is { } dir ? Path.Combine(dir, MarkerName) : null;

    public bool IsInstalled()
    {
        if (_confirmed) return true;
        if (!IsOnDisk()) return false;
        _confirmed = true;
        State = BrowserInstallState.Installed;
        return true;
    }

    public Task EnsureInstalledAsync(CancellationToken ct = default)
    {
        if (IsInstalled()) return Task.CompletedTask;
        lock (_gate)
        {
            if (_install is null || _install.IsCompleted)
            {
                if (State == BrowserInstallState.Failed && DateTimeOffset.UtcNow - _failedAt < RetryAfterFailure)
                    throw new BrowserUnavailableException($"The headless browser is not installed: {Error}");
                _install = InstallAsync(_shutdown.Token);
            }
            return _install.WaitAsync(ct);
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private async Task InstallAsync(CancellationToken ct)
    {
        State = BrowserInstallState.Installing;
        Percent = 0;
        Error = null;
        try
        {
            if (_build is not { } build || _directory is not { } target)
                throw new BrowserUnavailableException($"No headless browser build exists for {RuntimeInformation.RuntimeIdentifier}.");

            var root = Path.GetDirectoryName(target)!;
            if (DiskSpace.AvailableFor(ExistingAncestor(root)) is { } free && free < RequiredFreeBytes)
                throw new BrowserUnavailableException(
                    $"Not enough free space to install it: {free / 1048576} MB free at {root}, {RequiredFreeBytes / 1048576} MB needed.");
            if (_httpClientFactory is null)
                throw new BrowserUnavailableException("The headless browser is missing and this build cannot download it.");

            Directory.CreateDirectory(root);
            await using (await LockFolderAsync(root, Path.GetFileName(target), ct))
            {
                if (!IsOnDisk())
                    await DownloadAndUnpackAsync(build, root, target, ct);
            }

            if (!IsInstalled())
                throw new BrowserUnavailableException("The browser install finished but the browser is still missing.");

            Percent = null;
            _logger.LogInformation("Headless browser installed");
        }
        catch (OperationCanceledException)
        {
            State = BrowserInstallState.NotInstalled;
            Percent = null;
            throw;
        }
        catch (Exception ex)
        {
            State = BrowserInstallState.Failed;
            Percent = null;
            Error = ex.Message;
            _failedAt = DateTimeOffset.UtcNow;
            _logger.LogWarning(ex, "Could not install the headless browser");
            throw ex as BrowserUnavailableException ?? new BrowserUnavailableException(ex.Message, ex);
        }
    }

    private async Task DownloadAndUnpackAsync(BrowserBuild build, string root, string target, CancellationToken ct)
    {
        _logger.LogInformation("Installing the headless browser, about 100 MB");
        var stem = $"{Path.GetFileName(target)}.{Environment.ProcessId}";
        var archive = Path.Combine(root, $"{stem}.zip");
        var staging = Path.Combine(root, $"{stem}.tmp");
        try
        {
            await DownloadAsync(build, archive, ct);
            Percent = 100;
            Unpack(archive, staging, build.Executable);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
            await File.WriteAllTextAsync(Marker!, string.Empty, CancellationToken.None);
        }
        finally
        {
            TryCleanup(() => File.Delete(archive));
            if (Directory.Exists(staging)) TryCleanup(() => Directory.Delete(staging, recursive: true));
        }
    }

    // Exclusive lock file prevents a second Maki process from racing an active install in the same folder.
    private async Task<FileStream> LockFolderAsync(string root, string name, CancellationToken ct)
    {
        var path = Path.Combine(root, $"{name}.lock");
        var deadline = DateTime.UtcNow + LockWait;
        var waiting = false;
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                if (!waiting)
                {
                    _logger.LogInformation("Another Maki process is installing the headless browser; waiting for it");
                    waiting = true;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private async Task DownloadAsync(BrowserBuild build, string path, CancellationToken ct)
    {
        var client = _httpClientFactory!.CreateClient(HttpClientName);
        Exception? last = null;
        foreach (var url in build.Urls)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                stall.CancelAfter(_stallTimeout);
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
                await using var file = File.Create(path);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long read = 0;
                while (true)
                {
                    stall.CancelAfter(_stallTimeout);
                    var n = await source.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    read += n;
                    if (total is > 0) Percent = (int)Math.Min(99, read * 100 / total.Value);
                }

                if (total is { } expected && read != expected)
                    throw new IOException($"{url} ended after {read} of {expected} bytes");
                var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(sha256, build.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"{url} sent a file with SHA-256 {sha256}, expected {build.Sha256}");
                return;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogInformation("Headless browser download from {Url} stalled for {Seconds:F0} s", url, _stallTimeout.TotalSeconds);
                last = new IOException($"{url} stopped sending data", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                _logger.LogInformation("Headless browser download from {Url} failed: {Error}", url, ex.Message);
                last = ex;
            }
        }
        throw new BrowserUnavailableException($"The browser download failed: {last?.Message}", last);
    }

    internal static void Unpack(string archive, string staging, string executable)
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        ZipFile.ExtractToDirectory(archive, staging);

        foreach (var locale in Directory.EnumerateFiles(staging, "*.pak", SearchOption.AllDirectories))
            if (Path.GetFileName(Path.GetDirectoryName(locale)) == "locales" && Path.GetFileName(locale) != "en-US.pak")
                File.Delete(locale);

        var exe = Path.Combine(staging, executable);
        if (!File.Exists(exe))
            throw new BrowserUnavailableException($"The browser download did not contain {executable}.");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(exe, File.GetUnixFileMode(exe)
                | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute
                | UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    internal sealed record BrowserBuild(IReadOnlyList<string> Urls, string Executable, string Sha256);

    internal static BrowserBuild? Build() => Build(
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux,
        RuntimeInformation.ProcessArchitecture);

    internal static BrowserBuild? Build(OSPlatform os, Architecture arch)
    {
        static BrowserBuild Cft(string platform, string executable, string sha256)
        {
            var file = $"{platform}/chrome-headless-shell-{platform}.zip";
            return new(
                [$"https://cdn.playwright.dev/builds/cft/{Version}/{file}", $"https://storage.googleapis.com/chrome-for-testing-public/{Version}/{file}"],
                Path.Combine($"chrome-headless-shell-{platform}", executable),
                sha256);
        }

        if (os == OSPlatform.Windows && arch == Architecture.X64)
            return Cft("win64", "chrome-headless-shell.exe", "5cfda0c763aa6a867ce2efad0c467e3220e9c5c01c4cba02fd57afe49ede5457");
        if (os == OSPlatform.OSX && arch == Architecture.X64)
            return Cft("mac-x64", "chrome-headless-shell", "a32029e1861329a431b712d5b864e213d9cf8ef51a82ce4c24b27e25f6605434");
        if (os == OSPlatform.OSX && arch == Architecture.Arm64)
            return Cft("mac-arm64", "chrome-headless-shell", "302f82603be06683947594ecd60f849e362a8fe3dd82a89bd4408477c97e75a6");
        if (os == OSPlatform.Linux && arch == Architecture.X64)
            return Cft("linux64", "chrome-headless-shell", "410c9407d5de3fea80d9398666be06f2aa09154a3fa7b327dc254e336bb4c4b7");
        if (os == OSPlatform.Linux && arch == Architecture.Arm64)
        {
            var path = $"builds/chromium/{Revision}/chromium-headless-shell-linux-arm64.zip";
            return new(
                [
                    $"https://cdn.playwright.dev/dbazure/download/playwright/{path}",
                    $"https://playwright.download.prss.microsoft.com/dbazure/download/playwright/{path}",
                    $"https://cdn.playwright.dev/{path}",
                ],
                Path.Combine("chrome-linux", "headless_shell"),
                "1652929a70f4afb17aca36fce073fb7ed22262d16825be761b0801972f43ac4f");
        }
        return null;
    }

    public static string? DownloadUrl() => Build()?.Urls[0];

    public static string? ExecutablePath() =>
        BrowserDirectory() is { } dir && Build() is { } build ? Path.Combine(dir, build.Executable) : null;

    internal static string? InstallMarker() =>
        BrowserDirectory() is { } dir ? Path.Combine(dir, MarkerName) : null;

    private bool IsOnDisk() =>
        Marker is { } marker && File.Exists(marker) && Executable is { } exe && File.Exists(exe);

    internal static string? BrowserDirectory() =>
        BrowsersPath() is { } root ? Path.Combine(root, $"chromium_headless_shell-{Revision}") : null;

    // PLAYWRIGHT_BROWSERS_PATH is preserved for existing Docker and admin overrides.
    internal static string? BrowsersPath()
    {
        var configured = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && configured != "0") return configured;
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "ms-playwright");
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        return Path.Combine(string.IsNullOrWhiteSpace(cache) ? Path.Combine(home, ".cache") : cache, "ms-playwright");
    }

    private static void TryCleanup(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string ExistingAncestor(string path)
    {
        while (!Directory.Exists(path) && Path.GetDirectoryName(path) is { } parent)
            path = parent;
        return path;
    }
}
