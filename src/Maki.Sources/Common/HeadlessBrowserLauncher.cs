using Maki.Core.Io;
using PuppeteerSharp;

namespace Maki.Sources.Common;

public sealed class HeadlessBrowserLauncher : IAsyncDisposable
{
    private const int LaunchTimeoutMs = 60_000;
    private const int MaxAcquireRetries = 3;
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
    public TimeSpan? ReleaseOthersIdleFor { get; init; } = DefaultReleaseOthersIdleFor;
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.Zero;

    public HeadlessBrowserLauncher(BrowserInstaller? installer = null)
        : this(installer, Puppeteer.LaunchAsync, DropBinaryCache, DefaultCloseTimeout, TimeProvider.System) { }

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

    public int Running => Volatile.Read(ref _running);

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
        public bool IsEvicted => _launcher.IsSlotEvicted(_slot);

        public Task InvalidateAsync() =>
            Interlocked.Exchange(ref _released, 1) != 0
                ? Task.CompletedTask
                : _launcher.ReleaseLeaseAsync(_slot, Browser, faulted: true);

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _released, 1) != 0
                ? ValueTask.CompletedTask
                : new ValueTask(_launcher.ReleaseLeaseAsync(_slot, Browser, faulted: false));
    }

    public async Task<BrowserLease> AcquireAsync(
        IEnumerable<string>? extraArgs = null,
        CancellationToken ct = default,
        IIdleBrowser? owner = null)
    {
        ThrowIfDisposed();
        var executable = await ResolveExecutableAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (owner is not null) _owners.TryAdd(owner, 0);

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

                        _pool.Remove(key);
                        existing.Evicted = true;
                        CancelIdleTimerLocked(existing);
                        if (!existing.Closing && existing.Leases == 0 && existing.Waiters == 0)
                            (deadBrowserToClose, deadHandlerToDetach) = DetachForCloseLocked(existing, browser);
                    }
                    else if (existing.LaunchTask is { } inFlight && !existing.Evicted)
                    {
                        existing.Waiters++;
                        (waitSlot, waitTask) = (existing, inFlight);
                    }
                    else _pool.Remove(key);
                }

                if (waitSlot is null)
                {
                    initiateTcs = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
                    waitSlot = new PoolSlot
                    {
                        Key = key,
                        Waiters = 1,
                        LaunchCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token),
                        LaunchTask = initiateTcs.Task,
                    };
                    _pool[key] = waitSlot;
                    waitTask = initiateTcs.Task;
                }
            }

            if (deadBrowserToClose is not null) await CloseDetachedAsync(deadBrowserToClose, deadHandlerToDetach);
            if (initiateTcs is not null) _ = CompletePooledLaunchAsync(waitSlot, initiateTcs, executable, normalizedArgs, owner);

            if (await WaitForSlotLaunchAsync(waitSlot, waitTask!, ct) is { } claimed)
                return claimed;
        }

        throw new ProcessException("Failed to acquire a connected headless browser after repeated evictions.");
    }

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
        CancellationTokenSource linkedCts;
        lock (_poolLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _dedicatedLaunches.Add(tracker.Task);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        }

        try { return await LaunchInternalAsync(executable, rawArgs, linkedCts.Token, owner); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ThrowIfDisposed();
            throw;
        }
        finally
        {
            linkedCts.Dispose();
            lock (_poolLock) _dedicatedLaunches.Remove(tracker.Task);
            tracker.TrySetResult();
        }
    }

    public Task CloseAsync(IBrowser? browser)
    {
        if (browser is null) return Task.CompletedTask;

        TaskCompletionSource? ownedClose = null;
        Task waitTask;
        lock (_poolLock)
        {
            if (_open.Remove(browser))
            {
                ownedClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _closingBrowsers[browser] = ownedClose.Task;
            }
            else if (_closingBrowsers.TryGetValue(browser, out var inFlightClose))
                waitTask = inFlightClose;
            else return Task.CompletedTask;
        }

        return ownedClose is null ? waitTask : CloseCoreAsync(browser, ownedClose);
    }

    public ValueTask DisposeAsync()
    {
        lock (_poolLock)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _disposed = true;
            _disposeTask = DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        List<Task> inFlight = [];
        List<(IBrowser Browser, EventHandler? Handler)> pooledBrowsers = [];
        lock (_poolLock)
        {
            var slots = _pool.Values.ToArray();
            _pool.Clear();
            foreach (var slot in slots)
            {
                slot.Evicted = true;
                CancelIdleTimerLocked(slot);
                if (slot.LaunchTask is { } task) inFlight.Add(task);
                if (slot.Browser is not null && !slot.Closing)
                    pooledBrowsers.Add(DetachForCloseLocked(slot));
            }
            inFlight.AddRange(_dedicatedLaunches);
        }

        try { await _shutdownCts.CancelAsync(); }
        catch (ObjectDisposedException) { }

        if (inFlight.Count > 0)
        {
            try { await Task.WhenAll(inFlight).WaitAsync(_closeTimeout); }
            catch (Exception) { }
        }

        if (pooledBrowsers.Count > 0)
            await Task.WhenAll(pooledBrowsers.Select(item => CloseDetachedSafeAsync(item.Browser, item.Handler)));

        while (true)
        {
            IBrowser[] remainingOpen;
            Task[] activeCloses;
            lock (_poolLock)
            {
                remainingOpen = [.. _open];
                activeCloses = [.. _closingBrowsers.Values];
            }
            if (remainingOpen.Length == 0 && activeCloses.Length == 0) break;
            await Task.WhenAll(remainingOpen.Select(CloseAsync).Concat(activeCloses));
        }

        _shutdownCts.Dispose();
    }

    internal static (string Key, string[] NormalizedArgs) NormalizeLaunchSignature(string executable, IEnumerable<string>? extraArgs)
    {
        if (extraArgs is null) return (executable, []);
        var args = extraArgs.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToList();
        if (args.Count == 0) return (executable, []);
        if (args.Count > 1 && HasDistinctFlagNames(args)) args.Sort(StringComparer.Ordinal);
        var normalized = args.ToArray();
        return (string.Join('\0', [executable, .. normalized]), normalized);
    }

    private static bool HasDistinctFlagNames(List<string> args)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return args.All(arg => seen.Add(arg.IndexOf('=') is >= 0 and var eq ? arg[..eq] : arg));
    }

    private async Task<string> ResolveExecutableAsync(CancellationToken ct)
    {
        if (_installer is not null) await _installer.EnsureInstalledAsync(ct);
        var executable = _installer?.Executable ?? BrowserInstaller.ExecutablePath();
        return executable is not null && File.Exists(executable)
            ? executable
            : throw new BrowserUnavailableException("The headless browser is not installed.");
    }

    private async Task<IBrowser> LaunchInternalAsync(string executable, string[] extraArgs, CancellationToken ct, IIdleBrowser? owner)
    {
        // Counted before closing other owners' browsers so _running cannot drop to zero mid-launch.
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
                WaitForInitialPage = false,
                // Pipe ties Chromium lifetime to Maki (port transport outlived hard kills on Windows).
                Pipe = true,
                Timeout = LaunchTimeoutMs,
            };
            if (launchOptions.Env is not null) StripAllocatorEnvironment(launchOptions.Env);
            browser = await _launch(launchOptions);
        }
        catch { Release(); throw; }

        TaskCompletionSource? disposeOnLateLaunch = null;
        lock (_poolLock)
        {
            if (_disposed)
            {
                disposeOnLateLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closingBrowsers[browser] = disposeOnLateLaunch.Task;
            }
            else _open.Add(browser);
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
            try { await browser.CloseAsync().WaitAsync(_closeTimeout); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            finally
            {
                try
                {
                    if (browser.Process is { HasExited: false } process)
                        process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }

                try { browser.Dispose(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }

                Release();
            }
        }
        finally
        {
            lock (_poolLock) _closingBrowsers.Remove(browser);
            completion.TrySetResult();
        }
    }

    private async Task CompletePooledLaunchAsync(
        PoolSlot slot, TaskCompletionSource<IBrowser> launchTcs, string executable, string[] normalizedArgs, IIdleBrowser? owner)
    {
        IBrowser? browser = null;
        EventHandler? onDisconnected = null;
        try
        {
            CancellationToken launchToken;
            lock (_poolLock)
            {
                if (_disposed || slot.Evicted || slot.LaunchCts is null) { launchTcs.TrySetCanceled(); return; }
                launchToken = slot.LaunchCts.Token;
            }

            browser = await LaunchInternalAsync(executable, normalizedArgs, launchToken, owner);
            onDisconnected = (_, _) => HandleBrowserDisconnected(slot, browser);
            browser.Disconnected += onDisconnected;

            var closeImmediately = false;
            var disconnectedAtStartup = !IsConnected(browser);
            lock (_poolLock)
            {
                ClearLaunchLocked(slot);
                if (_disposed || slot.Evicted || disconnectedAtStartup || (slot.Waiters == 0 && slot.Leases == 0))
                {
                    RemoveFromPoolLocked(slot);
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
                    launchTcs.TrySetException(new ProcessException("Headless browser disconnected immediately after launch."));
                else launchTcs.TrySetCanceled();
                return;
            }

            launchTcs.TrySetResult(browser);
        }
        catch (Exception ex)
        {
            lock (_poolLock)
            {
                ClearLaunchLocked(slot);
                RemoveFromPoolLocked(slot);
                slot.Evicted = true;
            }

            if (browser is not null) await CloseDetachedAsync(browser, onDisconnected);
            if (ex is OperationCanceledException oce) launchTcs.TrySetCanceled(oce.CancellationToken);
            else launchTcs.TrySetException(ex);
        }
    }

    private async Task<BrowserLease?> WaitForSlotLaunchAsync(PoolSlot slot, Task<IBrowser> waitTask, CancellationToken ct)
    {
        try { await waitTask.WaitAsync(ct); }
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
                    if (slot.LaunchCts is not null) ctsToCancel = slot.LaunchCts;
                    else (browserToClose, handlerToDetach) = HandleUnreferencedLocked(slot);
                }
            }

            if (ctsToCancel is not null)
            {
                try { await ctsToCancel.CancelAsync(); }
                catch (ObjectDisposedException) { }
            }
            if (browserToClose is not null) await CloseDetachedAsync(browserToClose, handlerToDetach);
            throw;
        }
        catch (OperationCanceledException)
        {
            lock (_poolLock)
            {
                slot.Waiters--;
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
            return null;
        }
        catch
        {
            lock (_poolLock) slot.Waiters--;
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
                (staleToClose, staleHandler) = HandleUnreferencedLocked(slot);
        }

        if (staleToClose is not null) await CloseDetachedAsync(staleToClose, staleHandler);
        ThrowIfDisposed();
        return null;
    }

    private async Task ReleaseLeaseAsync(PoolSlot slot, IBrowser browser, bool faulted)
    {
        IBrowser? browserToClose = null;
        EventHandler? handlerToDetach = null;
        var siblingsHoldRetired = false;

        lock (_poolLock)
        {
            slot.Leases--;
            var disconnected = !IsConnected(browser);
            if (faulted || disconnected)
            {
                RemoveFromPoolLocked(slot);
                slot.Evicted = true;
                CancelIdleTimerLocked(slot);
                siblingsHoldRetired = !disconnected && slot.Leases > 0;
            }

            if (!slot.Closing && (disconnected || (slot.Leases == 0 && slot.Waiters == 0)))
            {
                if (disconnected || _disposed || slot.Evicted || IdleTimeout <= TimeSpan.Zero)
                    (browserToClose, handlerToDetach) = DetachForCloseLocked(slot, browser);
                else ArmIdleTimerLocked(slot);
            }
        }

        if (browserToClose is not null) await CloseDetachedAsync(browserToClose, handlerToDetach);
        if (siblingsHoldRetired) _ = Task.Run(ReleaseEvictedOwnersAsync);
    }

    internal async Task ReleaseEvictedOwnersAsync()
    {
        foreach (var owner in _owners.Keys)
        {
            try { await owner.ReleaseIfEvictedAsync(); }
            catch (Exception) { }
        }
    }

    private void HandleBrowserDisconnected(PoolSlot slot, IBrowser browser)
    {
        IBrowser? browserToClose = null;
        EventHandler? handlerToDetach = null;
        lock (_poolLock)
        {
            if (!slot.Closing) (browserToClose, handlerToDetach) = DetachForCloseLocked(slot, browser);
            else
            {
                RemoveFromPoolLocked(slot);
                slot.Evicted = true;
                CancelIdleTimerLocked(slot);
            }
        }
        if (browserToClose is not null) _ = CloseDetachedSafeAsync(browserToClose, handlerToDetach);
    }

    private (IBrowser? Browser, EventHandler? Handler) HandleUnreferencedLocked(PoolSlot slot)
    {
        if (slot.Closing || slot.Browser is null) return (null, null);
        if (_disposed || slot.Evicted || IdleTimeout <= TimeSpan.Zero || !IsConnected(slot.Browser))
            return DetachForCloseLocked(slot);
        ArmIdleTimerLocked(slot);
        return (null, null);
    }

    private void RemoveFromPoolLocked(PoolSlot slot)
    {
        if (_pool.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
            _pool.Remove(slot.Key);
    }

    private (IBrowser Browser, EventHandler? Handler) DetachForCloseLocked(PoolSlot slot, IBrowser? fallback = null)
    {
        RemoveFromPoolLocked(slot);
        slot.Evicted = true;
        slot.Closing = true;
        CancelIdleTimerLocked(slot);
        var browser = slot.Browser ?? fallback!;
        var handler = slot.DisconnectedHandler;
        slot.Browser = null;
        slot.DisconnectedHandler = null;
        return (browser, handler);
    }

    private static void ClearLaunchLocked(PoolSlot slot)
    {
        slot.LaunchTask = null;
        slot.LaunchCts?.Dispose();
        slot.LaunchCts = null;
    }

    private void ArmIdleTimerLocked(PoolSlot slot)
    {
        var generation = ++slot.IdleGeneration;
        slot.IdleTimer?.Dispose();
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
    }

    private async Task TryCloseIdleSlotSafeAsync(PoolSlot slot, int generation)
    {
        IBrowser? browserToClose;
        EventHandler? handlerToDetach;
        lock (_poolLock)
        {
            if (slot.IdleGeneration != generation || slot.Leases > 0 || slot.Waiters > 0 || slot.Closing || slot.Browser is null)
                return;
            (browserToClose, handlerToDetach) = DetachForCloseLocked(slot);
        }
        await CloseDetachedSafeAsync(browserToClose, handlerToDetach);
    }

    private async Task CloseDetachedSafeAsync(IBrowser browser, EventHandler? handler)
    {
        try { await CloseDetachedAsync(browser, handler); }
        catch (Exception) { }
    }

    private Task CloseDetachedAsync(IBrowser browser, EventHandler? handler)
    {
        if (handler is not null)
        {
            try { browser.Disconnected -= handler; }
            catch (Exception) { }
        }
        return CloseAsync(browser);
    }

    private bool IsSlotEvicted(PoolSlot slot)
    {
        lock (_poolLock) return slot.Evicted || slot.Closing;
    }

    private static bool IsConnected(IBrowser browser)
    {
        try { return browser.IsConnected; }
        catch (ObjectDisposedException) { return false; }
    }

    private void ThrowIfDisposed()
    {
        lock (_poolLock) ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private async Task ReleaseOthersAsync(IIdleBrowser owner)
    {
        if (ReleaseOthersIdleFor is not { } idleFor) return;
        foreach (var other in _owners.Keys)
        {
            if (ReferenceEquals(other, owner) || !other.IsRunning) continue;
            try { await other.ReleaseIfIdleAsync(idleFor); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _running) == 0) _dropBinaryCache();
    }

    // Chromium uses PartitionAlloc; inheriting Maki's LD_PRELOAD jemalloc conflicts with it.
    internal static void StripAllocatorEnvironment(
        IDictionary<string, string> env,
        IEnumerable<KeyValuePair<string, string>>? currentEnvironment = null)
    {
        string? ldPreload = null;
        var hasMallocConf = false;
        foreach (var (key, value) in currentEnvironment ?? ReadCurrentEnvironment())
        {
            if (key.Equals("LD_PRELOAD", StringComparison.Ordinal)) ldPreload = value;
            else if (key.Equals("MALLOC_CONF", StringComparison.Ordinal) && !string.IsNullOrEmpty(value)) hasMallocConf = true;
        }
        if (string.IsNullOrWhiteSpace(ldPreload)) return;

        var tokens = NativeHeap.PreloadEntries(ldPreload);
        var remaining = new List<string>(tokens.Length);
        var stripped = false;
        foreach (var token in tokens)
        {
            if (NativeHeap.IsJemallocLibrary(token)) stripped = true;
            else remaining.Add(token);
        }
        if (!stripped) return;

        // Setting empty string overrides inherited env vars in PuppeteerSharp's merged ProcessStartInfo.Environment.
        env["LD_PRELOAD"] = string.Join(':', remaining);
        if (hasMallocConf) env["MALLOC_CONF"] = string.Empty;
    }

    private static IEnumerable<KeyValuePair<string, string>> ReadCurrentEnvironment()
    {
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value)
                yield return new KeyValuePair<string, string>(key, value);
    }

    private static void DropBinaryCache()
    {
        if (!OperatingSystem.IsLinux() || BrowserInstaller.BrowserDirectory() is not { } root || !Directory.Exists(root))
            return;
        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.Length >= 1024 * 1024)
                    PageCache.DropAfterScan(file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
        public EventHandler? DisconnectedHandler { get; set; }
    }
}
