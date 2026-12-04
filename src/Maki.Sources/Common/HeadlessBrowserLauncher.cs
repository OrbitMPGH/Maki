using System.Collections.Concurrent;
using Maki.Core.Io;
using PuppeteerSharp;

namespace Maki.Sources.Common;

/// <summary>
/// Starts the headless shell for both browser sources and talks to it over the DevTools protocol
/// from this process. There used to be a Playwright Node driver between the two (~96 MB fresh on a
/// NAS, 240 to 260 MB after a TopManhua burst, since every captured image crossed it as base64);
/// now there is only Chromium.
/// <para>
/// Counts the browsers it has running so the shell's files can leave the page cache once the last
/// one exits.
/// </para>
/// <para>
/// Remembers the browser owners that launched through it, and a launch first closes any other owner's
/// browser idle for <see cref="ReleaseOthersIdleFor"/>, so a sync that moves from one browser source to
/// the other does not hold two Chromium trees until the idle job comes round.
/// </para>
/// </summary>
public sealed class HeadlessBrowserLauncher
{
    private const int LaunchTimeoutMs = 60_000;

    /// <summary>PuppeteerSharp gives a graceful close five seconds before it kills the process, and
    /// the DevTools call itself waits on its protocol timeout; this bounds the whole of it.</summary>
    private static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromSeconds(15);

    private readonly BrowserInstaller? _installer;
    private readonly Func<LaunchOptions, Task<IBrowser>> _launch;
    private readonly Action _dropBinaryCache;
    private readonly TimeSpan _closeTimeout;
    private readonly ConcurrentDictionary<IBrowser, byte> _open = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<IIdleBrowser, byte> _owners = new(ReferenceEqualityComparer.Instance);
    private int _running;

    public static readonly TimeSpan DefaultReleaseOthersIdleFor = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long another owner's browser must have been idle for a launch to close it first; null keeps
    /// it (<c>MAKI_BROWSER_IDLE_MINUTES=0</c>, which keeps every browser alive).
    /// </summary>
    public TimeSpan? ReleaseOthersIdleFor { get; init; } = DefaultReleaseOthersIdleFor;

    public HeadlessBrowserLauncher(BrowserInstaller? installer = null)
        : this(installer, options => Puppeteer.LaunchAsync(options), DropBinaryCache, DefaultCloseTimeout)
    {
    }

    internal HeadlessBrowserLauncher(
        BrowserInstaller? installer, Func<LaunchOptions, Task<IBrowser>> launch, Action dropBinaryCache, TimeSpan closeTimeout)
    {
        _installer = installer;
        _launch = launch;
        _dropBinaryCache = dropBinaryCache;
        _closeTimeout = closeTimeout;
    }

    /// <summary>How many browsers this launcher has up or starting right now.</summary>
    public int Running => Volatile.Read(ref _running);

    /// <summary>
    /// Installs the browser first if this build shipped without it; see <see cref="BrowserInstaller"/>.
    /// With an <paramref name="owner"/>, other owners' idle browsers are closed before this one starts.
    /// </summary>
    public async Task<IBrowser> LaunchAsync(IEnumerable<string>? extraArgs = null, CancellationToken ct = default,
        IIdleBrowser? owner = null)
    {
        if (_installer is not null)
        {
            await _installer.EnsureInstalledAsync(ct);
        }

        var executable = _installer?.Executable ?? BrowserInstaller.ExecutablePath();
        if (executable is null || !File.Exists(executable))
        {
            throw new BrowserUnavailableException("The headless browser is not installed.");
        }

        ct.ThrowIfCancellationRequested();

        // Counted before the launch and before closing the other owners' browsers, so neither another
        // browser closing meanwhile nor the release below can take the count to zero and drop the
        // files this one is about to read in.
        Interlocked.Increment(ref _running);
        IBrowser browser;
        try
        {
            if (owner is not null)
            {
                _owners.TryAdd(owner, 0);
                await ReleaseOthersAsync(owner);
            }

            var launchOptions = new LaunchOptions
            {
                ExecutablePath = executable,
                Headless = true,
                IgnoreDefaultArgs = true,
                Args = [.. BrowserSupport.ChromiumArgs, .. (extraArgs ?? []).Select(BrowserSupport.QuoteArgument)],
                DefaultViewport = null,
                // The shell starts with no window (--no-startup-window), so there is no first page to wait for.
                WaitForInitialPage = false,
                // A pipe rather than a localhost port: no other local process can reach the browser, and
                // Chromium exits when Maki does, even when Maki is killed. Over a port it outlived a hard
                // kill (checked on Windows, 2026-11-19), which Playwright's driver never let happen.
                Pipe = true,
                Timeout = LaunchTimeoutMs,
            };
            if (launchOptions.Env is not null)
            {
                StripAllocatorEnvironment(launchOptions.Env);
            }

            browser = await _launch(launchOptions);
        }
        catch
        {
            Release();
            throw;
        }

        _open[browser] = 0;
        return browser;
    }

    /// <summary>
    /// Closes a browser this launcher started. One that already died, or whose close throws or hangs,
    /// is still killed and counted out; a second close of the same browser does nothing.
    /// </summary>
    public async Task CloseAsync(IBrowser? browser)
    {
        if (browser is null || !_open.TryRemove(browser, out _))
        {
            return;
        }

        try
        {
            await browser.CloseAsync().WaitAsync(_closeTimeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        finally
        {
            try
            {
                if (browser.Process is { HasExited: false } process)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            try
            {
                browser.Dispose();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }

            Release();
        }
    }

    /// <summary>
    /// Closes the other owners' browsers that have been idle long enough. Each owner takes its own
    /// scrape gate with a zero timeout, so a browser in the middle of a scrape is never touched and
    /// two owners launching at once cannot wait on each other.
    /// </summary>
    private async Task ReleaseOthersAsync(IIdleBrowser owner)
    {
        if (ReleaseOthersIdleFor is not { } idleFor)
        {
            return;
        }

        foreach (var other in _owners.Keys)
        {
            if (ReferenceEquals(other, owner) || !other.IsRunning)
            {
                continue;
            }

            try
            {
                await other.ReleaseIfIdleAsync(idleFor);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The idle job tries it again; this launch goes ahead either way.
            }
        }
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _running) == 0)
        {
            _dropBinaryCache();
        }
    }

    /// <summary>
    /// Strips preloaded jemalloc from the browser child's environment. Chromium ships its own
    /// PartitionAlloc allocator, and inheriting Maki's <c>LD_PRELOAD</c> allocator into the
    /// headless shell and its helper processes adds overhead or conflicts with it. Non-jemalloc
    /// preload entries, if any, are preserved.
    /// </summary>
    internal static void StripAllocatorEnvironment(
        IDictionary<string, string> env,
        IEnumerable<KeyValuePair<string, string>>? currentEnvironment = null)
    {
        var source = currentEnvironment ?? ReadCurrentEnvironment();
        string? ldPreload = null;
        var hasMallocConf = false;

        foreach (var (key, value) in source)
        {
            if (key.Equals("LD_PRELOAD", StringComparison.Ordinal))
            {
                ldPreload = value;
            }
            else if (key.Equals("MALLOC_CONF", StringComparison.Ordinal) && !string.IsNullOrEmpty(value))
            {
                hasMallocConf = true;
            }
        }

        if (string.IsNullOrWhiteSpace(ldPreload))
        {
            return;
        }

        var tokens = ldPreload.Split([':', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var remaining = new List<string>(tokens.Length);
        var stripped = false;
        foreach (var token in tokens)
        {
            if (IsJemallocLibrary(token))
            {
                stripped = true;
            }
            else
            {
                remaining.Add(token);
            }
        }

        if (!stripped)
        {
            return;
        }

        // PuppeteerSharp merges LaunchOptions.Env onto ProcessStartInfo.Environment; setting an
        // empty string overrides the inherited LD_PRELOAD, which glibc ld.so ignores cleanly.
        env["LD_PRELOAD"] = string.Join(':', remaining);
        if (hasMallocConf)
        {
            env["MALLOC_CONF"] = string.Empty;
        }
    }

    private static bool IsJemallocLibrary(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.Equals("libjemalloc.so", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("libjemalloc.so.", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<KeyValuePair<string, string>> ReadCurrentEnvironment()
    {
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                yield return new KeyValuePair<string, string>(key, value);
            }
        }
    }

    /// <summary>
    /// Drops the headless shell's files from the page cache once no browser runs. A blank page put
    /// over 100 MB of them into the container's <c>memory.current</c>, which is what dashboards show,
    /// and nothing reads them again until the next launch.
    /// </summary>
    private static void DropBinaryCache()
    {
        if (!OperatingSystem.IsLinux() || BrowserInstaller.BrowserDirectory() is not { } root || !Directory.Exists(root))
        {
            return;
        }

        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (file.Length >= 1024 * 1024)
                {
                    PageCache.DropAfterScan(file.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
