using Maki.Core;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;

namespace Maki.Sources.Common;

/// <summary>
/// The browser session a browser source holds: the gate every scrape takes, the shared browser
/// lease, the source's own context, profile and proxy route, and the idle stamp. It is the owner it
/// registers with <see cref="HeadlessBrowserLauncher"/>, so the launcher's idle and eviction requests
/// reach it directly. The source keeps its page logic, launch arguments and profile.
/// </summary>
internal sealed class LeasedBrowserSession(
    string browserName,
    string sourceName,
    string host,
    string sessionUrl,
    ChallengeAwareFetcher fetcher,
    HeadlessBrowserLauncher launcher,
    ILogger logger,
    Func<CancellationToken, Task<IEnumerable<string>?>> launchArgs,
    Func<ChallengeAwareFetcher.BrowserSession, BrowserProfile> profileFor) : IIdleBrowser, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HeadlessBrowserLauncher.BrowserLease? _lease;
    private IBrowserContext? _context;
    private BrowserProfile? _profile;

    /// <summary>The route the current context was made with, and the clearance it holds was earned through.</summary>
    private ProxyRoute _route = ProxyRoute.Direct;
    private readonly IdleStamp _idle = new();

    public string BrowserName => browserName;

    public bool IsRunning => _lease is not null;

    /// <summary>
    /// Closes the browser session once nothing has scraped for
    /// <paramref name="idleFor"/>. See <see cref="IIdleBrowser"/> for what that is worth.
    /// </summary>
    public async Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor)
    {
        if (_lease is null || (idleFor > TimeSpan.Zero && _idle.Idle < idleFor))
        {
            return false;
        }

        // Zero timeout on purpose. The gate is held for the whole of a scrape, so failing to take
        // it means one is running and this is not an idle browser after all; there is nothing to
        // wait for, the next pass will find it idle.
        if (!await _gate.WaitAsync(0))
        {
            return false;
        }

        try
        {
            if (_lease is null || (idleFor > TimeSpan.Zero && _idle.Idle < idleFor))
            {
                return false;
            }

            var idle = _idle.Idle;
            await ShutdownAsync();
            if (idleFor > TimeSpan.Zero)
            {
                logger.LogInformation(
                    "Closed the {Browser:l} browser after {Minutes:F0} idle minute(s); it relaunches on next use",
                    browserName,
                    idle.TotalMinutes);
            }
            else
            {
                logger.LogInformation("Closed the {Browser:l} browser; it relaunches on next use", browserName);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ReleaseIfEvictedAsync()
    {
        if (_lease is not { IsEvicted: true } || !await _gate.WaitAsync(0))
        {
            return false;
        }

        try
        {
            if (_lease is not { IsEvicted: true })
            {
                return false;
            }

            await ShutdownAsync();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes the gate and runs <paramref name="action"/> on a fresh page. A page that cannot be
    /// opened resets the context once, then relaunches the browser once; a challenge re-solves
    /// clearance and retries once.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<IPage, Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await WithPageAsync(action, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> WithPageAsync<T>(Func<IPage, Task<T>> action, CancellationToken ct)
    {
        _idle.Touch();
        var challenged = false;
        var resetContext = false;
        var relaunched = false;
        while (true)
        {
            IBrowserContext context;
            BrowserProfile profile;
            try
            {
                (context, profile) = await EnsureContextAsync(ct);
            }
            catch (PuppeteerException) when (!relaunched && _lease is not { Browser.IsConnected: true })
            {
                relaunched = true;
                logger.LogWarning("{Browser:l} browser disconnected while creating a context; relaunching it", browserName);
                await ShutdownAsync(faulted: true);
                continue;
            }

            IPage? opened = null;
            try
            {
                opened = await context.NewPageAsync();
                await BrowserSupport.PreparePageAsync(opened, profile);
            }
            catch (Exception ex)
            {
                await BrowserSupport.CloseQuietlyAsync(opened);
                if (ex is not PuppeteerException)
                {
                    throw;
                }

                if (_lease is not { Browser.IsConnected: true })
                {
                    if (relaunched)
                    {
                        throw;
                    }

                    relaunched = true;
                    logger.LogWarning(
                        "{Browser:l} browser process disconnected while opening a page; relaunching it", browserName);
                    await ShutdownAsync(faulted: true);
                    continue;
                }

                // Retry a context-local failure on the connected shared process before retiring it.
                if (!resetContext)
                {
                    resetContext = true;
                    logger.LogWarning("{Browser:l} browser could not open a page; resetting its context", browserName);
                    await ResetContextAsync();
                    continue;
                }

                if (relaunched)
                {
                    throw;
                }

                relaunched = true;
                logger.LogWarning(
                    "{Browser:l} browser could not open a page after context reset; relaunching it", browserName);
                await ShutdownAsync(faulted: true);
                continue;
            }

            var page = opened;

            try
            {
                return await CancellableBrowserCall.RunAsync(() => BrowserSupport.CloseQuietlyAsync(page), () => action(page), ct);
            }
            catch (NavigationException ex) when (BrowserSupport.ProxyFailure(ex, _route, sourceName) is { } proxyFailure)
            {
                throw proxyFailure;
            }
            catch (ChallengeException) when (!challenged)
            {
                challenged = true;
                logger.LogInformation("{Browser:l} browser hit a challenge; re-solving clearance and retrying", browserName);
                fetcher.InvalidateSession(host, _route);
                await ResetContextAsync();
            }
            finally
            {
                await BrowserSupport.CloseQuietlyAsync(page);
                _idle.Touch();
            }
        }
    }

    private async Task<(IBrowserContext Context, BrowserProfile Profile)> EnsureContextAsync(CancellationToken ct)
    {
        if (_lease is { Browser.IsConnected: false })
        {
            logger.LogWarning("The {Browser:l} browser process is gone; relaunching it", browserName);
            await ShutdownAsync(faulted: true);
        }
        else if (_lease is { IsEvicted: true })
        {
            logger.LogInformation("The shared {Browser:l} browser slot was retired; migrating to a fresh process", browserName);
            await ShutdownAsync(faulted: false);
        }

        // Resolved once per context: the context's proxy, its clearance and every request it makes
        // share one egress for as long as the context lives.
        var route = await fetcher.RouteForAsync(sourceName, ct);
        if (_context != null && _profile != null)
        {
            if (route.Equals(_route))
            {
                return (_context, _profile);
            }

            logger.LogInformation("{Browser:l}'s proxy setting changed; starting a new browser context", browserName);
            await ResetContextAsync();
        }

        var session = await fetcher.GetBrowserSessionAsync(sessionUrl, route, ct);

        _lease ??= await launcher.AcquireAsync(await launchArgs(ct), ct, this);

        var context = await _lease.Browser.CreateBrowserContextAsync(BrowserSupport.ContextOptions(route));
        try
        {
            await context.SetCookieAsync(BrowserSupport.SessionCookies(session.Cookies, host));
        }
        catch
        {
            await BrowserSupport.CloseQuietlyAsync(context);
            throw;
        }

        _route = route;
        _profile = profileFor(session);
        _context = context;
        return (_context, _profile);
    }

    private async Task ResetContextAsync()
    {
        var context = _context;
        _context = null;
        _profile = null;
        if (!await BrowserSupport.TryCloseAsync(context) && _lease is { } lease)
        {
            _lease = null;
            await lease.InvalidateAsync();
        }
    }

    /// <summary>Closes the context, then releases the shared browser lease.</summary>
    private async Task ShutdownAsync(bool faulted = false)
    {
        var context = _context;
        var lease = _lease;
        _context = null;
        _lease = null;
        _profile = null;

        var closed = false;
        try
        {
            closed = await BrowserSupport.TryCloseAsync(context);
        }
        finally
        {
            if (lease is not null)
            {
                // Retire the shared slot if context disposal could not be confirmed so a leaked
                // context does not remain resident inside a process kept alive by another source.
                if (faulted || !closed)
                {
                    await lease.InvalidateAsync();
                }
                else
                {
                    await lease.DisposeAsync();
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
        _gate.Dispose();
    }
}
