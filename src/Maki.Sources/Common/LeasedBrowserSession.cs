using Maki.Core;
using PuppeteerSharp;

namespace Maki.Sources.Common;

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
    private readonly IdleStamp _idle = new();
    private HeadlessBrowserLauncher.BrowserLease? _lease;
    private IBrowserContext? _context;
    private BrowserProfile? _profile;
    private ProxyRoute _route = ProxyRoute.Direct;

    public string BrowserName => browserName;
    public bool IsRunning => _lease is not null;

    public async Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor)
    {
        bool NotIdle() => _lease is null || (idleFor > TimeSpan.Zero && _idle.Idle < idleFor);
        // Zero timeout: failing the gate means a scrape is running.
        if (NotIdle() || !await _gate.WaitAsync(0)) return false;

        try
        {
            if (NotIdle()) return false;
            var idle = _idle.Idle;
            await ShutdownAsync();
            if (idleFor > TimeSpan.Zero)
                logger.LogInformation("Closed the {Browser:l} browser after {Minutes:F0} idle minute(s); it relaunches on next use", browserName, idle.TotalMinutes);
            else
                logger.LogInformation("Closed the {Browser:l} browser; it relaunches on next use", browserName);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> ReleaseIfEvictedAsync()
    {
        if (_lease is not { IsEvicted: true } || !await _gate.WaitAsync(0)) return false;
        try
        {
            if (_lease is not { IsEvicted: true }) return false;
            await ShutdownAsync();
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<T> RunAsync<T>(Func<IPage, Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await WithPageAsync(action, ct); }
        finally { _gate.Release(); }
    }

    private async Task<T> WithPageAsync<T>(Func<IPage, Task<T>> action, CancellationToken ct)
    {
        _idle.Touch();
        bool challenged = false, resetContext = false, relaunched = false;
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
                if (ex is not PuppeteerException) throw;

                if (_lease is not { Browser.IsConnected: true })
                {
                    if (relaunched) throw;
                    relaunched = true;
                    logger.LogWarning("{Browser:l} browser process disconnected while opening a page; relaunching it", browserName);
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

                if (relaunched) throw;
                relaunched = true;
                logger.LogWarning("{Browser:l} browser could not open a page after context reset; relaunching it", browserName);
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

        var route = await fetcher.RouteForAsync(sourceName, ct);
        if (_context is not null && _profile is not null)
        {
            if (route.Equals(_route)) return (_context, _profile);
            logger.LogInformation("{Browser:l}'s proxy setting changed; starting a new browser context", browserName);
            await ResetContextAsync();
        }

        var session = await fetcher.GetBrowserSessionAsync(sessionUrl, route, ct);
        _lease ??= await launcher.AcquireAsync(await launchArgs(ct), ct, this);

        var context = await _lease.Browser.CreateBrowserContextAsync(BrowserSupport.ContextOptions(route));
        try { await context.SetCookieAsync(BrowserSupport.SessionCookies(session.Cookies, host)); }
        catch
        {
            await BrowserSupport.CloseQuietlyAsync(context);
            throw;
        }

        (_route, _profile, _context) = (route, profileFor(session), context);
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

    private async Task ShutdownAsync(bool faulted = false)
    {
        var (context, lease) = (_context, _lease);
        _context = null;
        _lease = null;
        _profile = null;

        var closed = false;
        try { closed = await BrowserSupport.TryCloseAsync(context); }
        finally
        {
            if (lease is not null)
            {
                // Retire the shared slot if context disposal could not be confirmed.
                if (faulted || !closed) await lease.InvalidateAsync();
                else await lease.DisposeAsync();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
        _gate.Dispose();
    }
}
