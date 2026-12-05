using System.Collections.Concurrent;
using Maki.Core.Io;
using PuppeteerSharp;

namespace Maki.Sources.Common;

/// <summary>
/// Starts and shares the headless Chromium shell across browser sources, talking to it over the
/// DevTools protocol from this process.
/// <para>
/// Callers with matching launch arguments share one <see cref="IBrowser"/> process through
/// reference-counted <see cref="BrowserLease"/> handles while keeping cookies, storage, proxies,
/// user agents and headers isolated in separate <see cref="IBrowserContext"/> instances. Callers
/// that pass custom launch arguments (such as host-resolver rules) get their own pool slot keyed by
/// normalized launch signature.
/// </para>
/// <para>
/// Counts the browsers it has running so the shell's files can leave the page cache once the last
/// one exits. When a new process must launch for a different signature, any other owner's browser
/// idle for <see cref="ReleaseOthersIdleFor"/> is closed first so two Chromium trees do not overlap
/// until the idle job runs.
/// </para>
/// </summary>
public sealed class HeadlessBrowserLauncher : IAsyncDisposable
{
    private const int LaunchTimeoutMs = 60_000;
    private const int MaxAcquireRetries = 3;

    /// <summary>PuppeteerSharp gives a graceful close five seconds before it kills the process, and
    /// the DevTools call itself waits on its protocol timeout; this bounds the whole of it.</summary>
    private static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromSeconds(15);

    private readonly BrowserInstaller? _installer;
    private readonly Func<LaunchOptions, Task<IBrowser>> _launch;
    private readonly Action _dropBinaryCache;
    private readonly TimeSpan _closeTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<IIdleBrowser, byte> _owners = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _poolLock = new();
    private readonly HashSet<IBrowser> _open = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IBrowser, Task> _closingBrowsers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Task> _dedicatedLaunches = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PoolSlot> _pool = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _running;
    private bool _disposed;
    private Task? _disposeTask;

    public static readonly TimeSpan DefaultReleaseOthersIdleFor = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long another owner's browser must have been idle for a new launch to close it first; null
    /// keeps it (<c>MAKI_BROWSER_IDLE_MINUTES=0</c>, which keeps every browser alive).
    /// </summary>
    public TimeSpan? ReleaseOthersIdleFor { get; init; } = DefaultReleaseOthersIdleFor;

    /// <summary>
    /// How long an unleased pooled browser stays warm before closing on its own. Zero closes it as
    /// soon as the last lease is released (sources that hold leases until <c>BrowserIdleShutdownJob</c>
    /// runs already apply their own idle window).
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.Zero;

    public HeadlessBrowserLauncher(BrowserInstaller? installer = null)
        : this(installer, options => Puppeteer.LaunchAsync(options), DropBinaryCache, DefaultCloseTimeout, TimeProvider.System)
    {
    }

    internal HeadlessBrowserLauncher(
        BrowserInstaller? installer,
        Func<LaunchOptions, Task<IBrowser>> launch,
        Action dropBinaryCache,
        TimeSpan closeTimeout,
        TimeProvider? timeProvider = null)
    {
        _installer = installer;
        _launch = launch;
        _dropBinaryCache = dropBinaryCache;
        _closeTimeout = closeTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>How many Chromium browser processes this launcher has up or starting right now.</summary>
    public int Running => Volatile.Read(ref _running);

    /// <summary>
    /// Reference-counted lease on a shared <see cref="IBrowser"/>. Disposing it releases the
    /// caller's reference; <see cref="InvalidateAsync"/> also evicts the browser from the pool so
    /// subsequent callers launch a fresh process.
    /// </summary>
    public sealed class BrowserLease : IAsyncDisposable
    {
        private readonly HeadlessBrowserLauncher _launcher;
        private readonly PoolSlot _slot;
        private int _released;

        internal BrowserLease(HeadlessBrowserLauncher launcher, PoolSlot slot, IBrowser browser)
        {
            _launcher = launcher;
            _slot = slot;
            Browser = browser;
        }

        public IBrowser Browser { get; }

        /// <summary>
        /// Whether this browser's pool slot has been retired (for example after a sibling retired a
        /// wedged browser). Surviving owners check this between scrapes to migrate onto the active
        /// shared process so two browser trees do not stay alive side by side.
        /// </summary>
        public bool IsEvicted => _launcher.IsSlotEvicted(_slot);

        /// <summary>
        /// Evicts this browser from the pool and releases this lease. If other healthy leases are
        /// still active on a connected browser, the process closes once they release; if this was
        /// the last lease or the browser is already disconnected, it closes immediately.
        /// </summary>
        public Task InvalidateAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return Task.CompletedTask;
            }

            return _launcher.ReleaseLeaseAsync(_slot, Browser, faulted: true);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            return new ValueTask(_launcher.ReleaseLeaseAsync(_slot, Browser, faulted: false));
        }
    }

    /// <summary>
    /// Acquires a reference-counted lease on a shared browser matching <paramref name="extraArgs"/>,
    /// launching one if no connected browser exists for that normalized launch signature. Concurrent
    /// callers for the same signature share a single launch.
    /// </summary>
    public async Task<BrowserLease> AcquireAsync(
        IEnumerable<string>? extraArgs = null,
        CancellationToken ct = default,
        IIdleBrowser? owner = null)
    {
        ThrowIfDisposed();

        var executable = await ResolveExecutableAsync(ct);
        ct.ThrowIfCancellationRequested();

        if (owner is not null)
        {
            _owners.TryAdd(owner, 0);
        }

        var (key, normalizedArgs) = NormalizeLaunchSignature(executable, extraArgs);

        for (var attempt = 0; attempt < MaxAcquireRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            PoolSlot? waitSlot = null;
            Task<IBrowser>? waitTask = null;
            TaskCompletionSource<IBrowser>? initiateTcs = null;
            IBrowser? deadBrowserToClose = null;
            EventHandler? deadHandlerToDetach = null;

            lock (_poolLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_pool.TryGetValue(key, out var existing))
                {
                    if (existing.Browser is { } browser)
                    {
                        if (!existing.Evicted && !existing.Closing && IsConnected(browser))
                        {
                            CancelIdleTimerLocked(existing);
                            existing.Leases++;
                            return new BrowserLease(this, existing, browser);
                        }

                        // The cached browser disconnected or was already invalidated; evict it and
                        // fall through to launch a fresh one for this key.
                        _pool.Remove(key);
                        existing.Evicted = true;
                        CancelIdleTimerLocked(existing);
                        if (!existing.Closing && existing.Leases == 0 && existing.Waiters == 0)
                        {
                            existing.Closing = true;
                            deadBrowserToClose = browser;
                            deadHandlerToDetach = existing.DisconnectedHandler;
                            existing.Browser = null;
                            existing.DisconnectedHandler = null;
                        }
                    }
                    else if (existing.LaunchTask is { } inFlight && !existing.Evicted)
                    {
                        existing.Waiters++;
                        waitSlot = existing;
                        waitTask = inFlight;
                    }
                    else
                    {
                        _pool.Remove(key);
                    }
                }

                if (waitSlot is null)
                {
                    var slot = new PoolSlot
                    {
                        Key = key,
                        Waiters = 1,
                        LaunchCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token),
                    };
                    initiateTcs = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
                    slot.LaunchTask = initiateTcs.Task;
                    _pool[key] = slot;
                    waitSlot = slot;
                    waitTask = initiateTcs.Task;
                }
            }

            if (deadBrowserToClose is not null)
            {
                await CloseDetachedAsync(deadBrowserToClose, deadHandlerToDetach);
            }

            if (initiateTcs is not null)
            {
                _ = CompletePooledLaunchAsync(waitSlot, initiateTcs, executable, normalizedArgs, owner);
            }

            var claimed = await WaitForSlotLaunchAsync(waitSlot, waitTask!, ct);
            if (claimed is not null)
            {
                return claimed;
            }
        }

        throw new ProcessException("Failed to acquire a connected headless browser after repeated evictions.");
    }

    /// <summary>
    /// Installs the browser first if this build shipped without it; see <see cref="BrowserInstaller"/>.
    /// Launches a dedicated (non-pooled) browser instance; callers should close it with
    /// <see cref="CloseAsync"/>. With an <paramref name="owner"/>, other owners' idle browsers are
    /// closed before this one starts.
    /// </summary>
    public async Task<IBrowser> LaunchAsync(
        IEnumerable<string>? extraArgs = null,
        CancellationToken ct = default,
        IIdleBrowser? owner = null)
    {
        ThrowIfDisposed();

        var executable = await ResolveExecutableAsync(ct);
        ct.ThrowIfCancellationRequested();

        var rawArgs = extraArgs is null ? [] : extraArgs.ToArray();
        var tracker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? linkedCts = null;

        lock (_poolLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _dedicatedLaunches.Add(tracker.Task);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        }

        try
        {
            return await LaunchInternalAsync(executable, rawArgs, linkedCts.Token, owner);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ThrowIfDisposed();
            throw;
        }
        finally
        {
            linkedCts.Dispose();
            lock (_poolLock)
            {
                _dedicatedLaunches.Remove(tracker.Task);
            }

            tracker.TrySetResult();
        }
    }

    /// <summary>
    /// Closes any unleased pooled browsers that have been idle for at least <paramref name="idleFor"/>
    /// (or immediately when <paramref name="idleFor"/> is zero or negative). Returns the number of
    /// browsers closed.
    /// </summary>
    public async Task<int> ReleaseIdleAsync(TimeSpan idleFor)
    {
        var now = _timeProvider.GetUtcNow();
        List<(IBrowser Browser, EventHandler? Handler)>? toClose = null;

        lock (_poolLock)
        {
            List<string>? removeKeys = null;
            foreach (var (key, slot) in _pool)
            {
                if (slot.Leases > 0 || slot.Waiters > 0 || slot.Closing || slot.Browser is null)
                {
                    continue;
                }

                if (idleFor > TimeSpan.Zero && (slot.IdleSince is not { } since || now - since < idleFor))
                {
                    continue;
                }

                (removeKeys ??= []).Add(key);
                slot.Evicted = true;
                slot.Closing = true;
                CancelIdleTimerLocked(slot);
                (toClose ??= []).Add((slot.Browser, slot.DisconnectedHandler));
                slot.Browser = null;
                slot.DisconnectedHandler = null;
            }

            if (removeKeys is not null)
            {
                foreach (var key in removeKeys)
                {
                    _pool.Remove(key);
                }
            }
        }

        if (toClose is null)
        {
            return 0;
        }

        await Task.WhenAll(toClose.Select(item => CloseDetachedAsync(item.Browser, item.Handler)));
        return toClose.Count;
    }

    /// <summary>
    /// Closes a browser this launcher started. One that already died, or whose close throws or hangs,
    /// is still killed and counted out; a second close of the same browser awaits the first and does
    /// not count it out twice.
    /// </summary>
    public Task CloseAsync(IBrowser? browser)
    {
        if (browser is null)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource? ownedClose = null;
        Task waitTask;
        lock (_poolLock)
        {
            if (_open.Remove(browser))
            {
                ownedClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closingBrowsers[browser] = ownedClose.Task;
                waitTask = ownedClose.Task;
            }
            else if (_closingBrowsers.TryGetValue(browser, out var inFlightClose))
            {
                waitTask = inFlightClose;
            }
            else
            {
                return Task.CompletedTask;
            }
        }

        return ownedClose is null ? waitTask : CloseCoreAsync(browser, ownedClose);
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_poolLock)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            _disposed = true;
            disposeTask = DisposeCoreAsync();
            _disposeTask = disposeTask;
        }

        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        List<Task> inFlight = [];
        List<(IBrowser Browser, EventHandler? Handler)> pooledBrowsers = [];

        lock (_poolLock)
        {
            foreach (var slot in _pool.Values)
            {
                slot.Evicted = true;
                CancelIdleTimerLocked(slot);
                if (slot.LaunchTask is { } task)
                {
                    inFlight.Add(task);
                }

                if (slot.Browser is { } browser && !slot.Closing)
                {
                    slot.Closing = true;
                    pooledBrowsers.Add((browser, slot.DisconnectedHandler));
                    slot.Browser = null;
                    slot.DisconnectedHandler = null;
                }
            }

            _pool.Clear();
            inFlight.AddRange(_dedicatedLaunches);
        }

        try
        {
            await _shutdownCts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }

        if (inFlight.Count > 0)
        {
            try
            {
                await Task.WhenAll(inFlight).WaitAsync(_closeTimeout);
            }
            catch (Exception)
            {
            }
        }

        if (pooledBrowsers.Count > 0)
        {
            await Task.WhenAll(pooledBrowsers.Select(item => CloseDetachedSafeAsync(item.Browser, item.Handler)));
        }

        while (true)
        {
            IBrowser[] remainingOpen;
            Task[] activeCloses;
            lock (_poolLock)
            {
                remainingOpen = [.. _open];
                activeCloses = [.. _closingBrowsers.Values];
            }

            if (remainingOpen.Length == 0 && activeCloses.Length == 0)
            {
                break;
            }

            var pending = new List<Task>(remainingOpen.Length + activeCloses.Length);
            foreach (var browser in remainingOpen)
            {
                pending.Add(CloseAsync(browser));
            }

            pending.AddRange(activeCloses);
            await Task.WhenAll(pending);
        }

        _shutdownCts.Dispose();
    }

    internal static (string Key, string[] NormalizedArgs) NormalizeLaunchSignature(
        string executable,
        IEnumerable<string>? extraArgs)
    {
        if (extraArgs is null)
        {
            return (executable, []);
        }

        var args = new List<string>();
        foreach (var raw in extraArgs)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                args.Add(raw.Trim());
            }
        }

        if (args.Count == 0)
        {
            return (executable, []);
        }

        if (args.Count > 1 && HasDistinctFlagNames(args))
        {
            args.Sort(StringComparer.Ordinal);
        }

        var normalized = args.ToArray();
        return (string.Join('\0', [executable, .. normalized]), normalized);
    }

    private static bool HasDistinctFlagNames(List<string> args)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var arg in args)
        {
            var eq = arg.IndexOf('=');
            var name = eq >= 0 ? arg[..eq] : arg;
            if (!seen.Add(name))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<string> ResolveExecutableAsync(CancellationToken ct)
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

        return executable;
    }

    private async Task<IBrowser> LaunchInternalAsync(
        string executable,
        string[] extraArgs,
        CancellationToken ct,
        IIdleBrowser? owner)
    {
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

            ct.ThrowIfCancellationRequested();

            var launchOptions = new LaunchOptions
            {
                ExecutablePath = executable,
                Headless = true,
                IgnoreDefaultArgs = true,
                Args = [.. BrowserSupport.ChromiumArgs, .. extraArgs.Select(BrowserSupport.QuoteArgument)],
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

        TaskCompletionSource? disposeOnLateLaunch = null;
        lock (_poolLock)
        {
            if (_disposed)
            {
                disposeOnLateLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closingBrowsers[browser] = disposeOnLateLaunch.Task;
            }
            else
            {
                _open.Add(browser);
            }
        }

        if (disposeOnLateLaunch is not null)
        {
            await CloseCoreAsync(browser, disposeOnLateLaunch);
            throw new ObjectDisposedException(nameof(HeadlessBrowserLauncher));
        }

        return browser;
    }

    private async Task CloseCoreAsync(IBrowser browser, TaskCompletionSource completion)
    {
        try
        {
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
        finally
        {
            lock (_poolLock)
            {
                _closingBrowsers.Remove(browser);
            }

            completion.TrySetResult();
        }
    }

    private async Task CompletePooledLaunchAsync(
        PoolSlot slot,
        TaskCompletionSource<IBrowser> launchTcs,
        string executable,
        string[] normalizedArgs,
        IIdleBrowser? owner)
    {
        IBrowser? browser = null;
        EventHandler? onDisconnected = null;
        try
        {
            CancellationToken launchToken;
            lock (_poolLock)
            {
                if (_disposed || slot.Evicted || slot.LaunchCts is null)
                {
                    launchTcs.TrySetCanceled();
                    return;
                }

                launchToken = slot.LaunchCts.Token;
            }

            browser = await LaunchInternalAsync(executable, normalizedArgs, launchToken, owner);

            onDisconnected = (_, _) => HandleBrowserDisconnected(slot, browser);
            browser.Disconnected += onDisconnected;

            var closeImmediately = false;
            var disconnectedAtStartup = !IsConnected(browser);
            lock (_poolLock)
            {
                slot.LaunchTask = null;
                var launchCts = slot.LaunchCts;
                slot.LaunchCts = null;
                launchCts?.Dispose();

                if (_disposed || slot.Evicted || disconnectedAtStartup || (slot.Waiters == 0 && slot.Leases == 0))
                {
                    if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
                    {
                        _pool.Remove(slot.Key);
                    }

                    slot.Evicted = true;
                    slot.Closing = true;
                    closeImmediately = true;
                }
                else
                {
                    slot.Browser = browser;
                    slot.DisconnectedHandler = onDisconnected;
                }
            }

            if (closeImmediately)
            {
                await CloseDetachedAsync(browser, onDisconnected);
                if (disconnectedAtStartup)
                {
                    launchTcs.TrySetException(new ProcessException("Headless browser disconnected immediately after launch."));
                }
                else
                {
                    launchTcs.TrySetCanceled();
                }

                return;
            }

            launchTcs.TrySetResult(browser);
        }
        catch (Exception ex)
        {
            lock (_poolLock)
            {
                slot.LaunchTask = null;
                var launchCts = slot.LaunchCts;
                slot.LaunchCts = null;
                launchCts?.Dispose();

                if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
                {
                    _pool.Remove(slot.Key);
                }

                slot.Evicted = true;
            }

            if (browser is not null)
            {
                await CloseDetachedAsync(browser, onDisconnected);
            }

            if (ex is OperationCanceledException oce)
            {
                launchTcs.TrySetCanceled(oce.CancellationToken);
            }
            else
            {
                launchTcs.TrySetException(ex);
            }
        }
    }

    private async Task<BrowserLease?> WaitForSlotLaunchAsync(PoolSlot slot, Task<IBrowser> waitTask, CancellationToken ct)
    {
        try
        {
            await waitTask.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            IBrowser? browserToClose = null;
            EventHandler? handlerToDetach = null;
            CancellationTokenSource? ctsToCancel = null;

            lock (_poolLock)
            {
                slot.Waiters--;
                if (slot.Waiters == 0 && slot.Leases == 0)
                {
                    if (slot.LaunchCts is not null)
                    {
                        ctsToCancel = slot.LaunchCts;
                    }
                    else
                    {
                        (browserToClose, handlerToDetach) = HandleUnreferencedLocked(slot);
                    }
                }
            }

            if (ctsToCancel is not null)
            {
                try
                {
                    await ctsToCancel.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (browserToClose is not null)
            {
                await CloseDetachedAsync(browserToClose, handlerToDetach);
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            // The shared launch itself was cancelled (e.g. an earlier waiter cancelled before this
            // waiter joined, or the launcher was disposed).
            lock (_poolLock)
            {
                slot.Waiters--;
                ObjectDisposedException.ThrowIf(_disposed, this);
            }

            return null;
        }
        catch
        {
            lock (_poolLock)
            {
                slot.Waiters--;
            }

            throw;
        }

        IBrowser? staleToClose = null;
        EventHandler? staleHandler = null;
        lock (_poolLock)
        {
            slot.Waiters--;
            if (!_disposed && !slot.Evicted && !slot.Closing && slot.Browser is { } browser && IsConnected(browser))
            {
                CancelIdleTimerLocked(slot);
                slot.Leases++;
                return new BrowserLease(this, slot, browser);
            }

            if (slot.Waiters == 0 && slot.Leases == 0)
            {
                (staleToClose, staleHandler) = HandleUnreferencedLocked(slot);
            }
        }

        if (staleToClose is not null)
        {
            await CloseDetachedAsync(staleToClose, staleHandler);
        }

        ThrowIfDisposed();
        return null;
    }

    private async Task ReleaseLeaseAsync(PoolSlot slot, IBrowser browser, bool faulted)
    {
        IBrowser? browserToClose = null;
        EventHandler? handlerToDetach = null;

        lock (_poolLock)
        {
            slot.Leases--;
            var disconnected = !IsConnected(browser);
            if (faulted || disconnected)
            {
                if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
                {
                    _pool.Remove(slot.Key);
                }

                slot.Evicted = true;
                CancelIdleTimerLocked(slot);
            }

            if (!slot.Closing && (disconnected || (slot.Leases == 0 && slot.Waiters == 0)))
            {
                if (disconnected || _disposed || slot.Evicted || IdleTimeout <= TimeSpan.Zero)
                {
                    if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
                    {
                        _pool.Remove(slot.Key);
                    }

                    slot.Evicted = true;
                    slot.Closing = true;
                    CancelIdleTimerLocked(slot);
                    browserToClose = slot.Browser ?? browser;
                    handlerToDetach = slot.DisconnectedHandler;
                    slot.Browser = null;
                    slot.DisconnectedHandler = null;
                }
                else
                {
                    ArmIdleTimerLocked(slot);
                }
            }
        }

        if (browserToClose is not null)
        {
            await CloseDetachedAsync(browserToClose, handlerToDetach);
        }
    }

    private void HandleBrowserDisconnected(PoolSlot slot, IBrowser browser)
    {
        IBrowser? browserToClose = null;
        EventHandler? handlerToDetach = null;

        lock (_poolLock)
        {
            if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
            {
                _pool.Remove(slot.Key);
            }

            slot.Evicted = true;
            CancelIdleTimerLocked(slot);

            if (!slot.Closing)
            {
                slot.Closing = true;
                browserToClose = slot.Browser ?? browser;
                handlerToDetach = slot.DisconnectedHandler;
                slot.Browser = null;
                slot.DisconnectedHandler = null;
            }
        }

        if (browserToClose is not null)
        {
            _ = CloseDetachedSafeAsync(browserToClose, handlerToDetach);
        }
    }

    private (IBrowser? Browser, EventHandler? Handler) HandleUnreferencedLocked(PoolSlot slot)
    {
        if (slot.Closing || slot.Browser is null)
        {
            return (null, null);
        }

        if (_disposed || slot.Evicted || IdleTimeout <= TimeSpan.Zero || !IsConnected(slot.Browser))
        {
            if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
            {
                _pool.Remove(slot.Key);
            }

            slot.Evicted = true;
            slot.Closing = true;
            CancelIdleTimerLocked(slot);
            var browser = slot.Browser;
            var handler = slot.DisconnectedHandler;
            slot.Browser = null;
            slot.DisconnectedHandler = null;
            return (browser, handler);
        }

        ArmIdleTimerLocked(slot);
        return (null, null);
    }

    private void ArmIdleTimerLocked(PoolSlot slot)
    {
        var generation = ++slot.IdleGeneration;
        slot.IdleTimer?.Dispose();
        slot.IdleSince = _timeProvider.GetUtcNow();
        slot.IdleTimer = _timeProvider.CreateTimer(
            static state =>
            {
                var (launcher, targetSlot, gen) = ((HeadlessBrowserLauncher, PoolSlot, int))state!;
                _ = launcher.TryCloseIdleSlotSafeAsync(targetSlot, gen);
            },
            (this, slot, generation),
            IdleTimeout,
            Timeout.InfiniteTimeSpan);
    }

    private static void CancelIdleTimerLocked(PoolSlot slot)
    {
        slot.IdleGeneration++;
        slot.IdleTimer?.Dispose();
        slot.IdleTimer = null;
        slot.IdleSince = null;
    }

    private async Task TryCloseIdleSlotSafeAsync(PoolSlot slot, int generation)
    {
        IBrowser? browserToClose = null;
        EventHandler? handlerToDetach = null;

        lock (_poolLock)
        {
            if (slot.IdleGeneration != generation ||
                slot.Leases > 0 ||
                slot.Waiters > 0 ||
                slot.Closing ||
                slot.Browser is null)
            {
                return;
            }

            if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
            {
                _pool.Remove(slot.Key);
            }

            slot.Evicted = true;
            slot.Closing = true;
            CancelIdleTimerLocked(slot);
            browserToClose = slot.Browser;
            handlerToDetach = slot.DisconnectedHandler;
            slot.Browser = null;
            slot.DisconnectedHandler = null;
        }

        if (browserToClose is not null)
        {
            await CloseDetachedSafeAsync(browserToClose, handlerToDetach);
        }
    }

    private async Task CloseDetachedSafeAsync(IBrowser browser, EventHandler? handler)
    {
        try
        {
            await CloseDetachedAsync(browser, handler);
        }
        catch (Exception)
        {
        }
    }

    private Task CloseDetachedAsync(IBrowser browser, EventHandler? handler)
    {
        if (handler is not null)
        {
            try
            {
                browser.Disconnected -= handler;
            }
            catch (Exception)
            {
            }
        }

        return CloseAsync(browser);
    }

    private bool IsSlotEvicted(PoolSlot slot)
    {
        lock (_poolLock)
        {
            return slot.Evicted || slot.Closing;
        }
    }

    private static bool IsConnected(IBrowser browser)
    {
        try
        {
            return browser.IsConnected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_poolLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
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

    internal sealed class PoolSlot
    {
        public required string Key { get; init; }
        public IBrowser? Browser { get; set; }
        public Task<IBrowser>? LaunchTask { get; set; }
        public CancellationTokenSource? LaunchCts { get; set; }
        public int Waiters { get; set; }
        public int Leases { get; set; }
        public bool Evicted { get; set; }
        public bool Closing { get; set; }
        public int IdleGeneration { get; set; }
        public ITimer? IdleTimer { get; set; }
        public DateTimeOffset? IdleSince { get; set; }
        public EventHandler? DisconnectedHandler { get; set; }
    }
}
