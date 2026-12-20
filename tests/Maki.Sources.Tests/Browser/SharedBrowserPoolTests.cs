using System.Net.Sockets;
using Maki.Core.Http.Proxy;
using Maki.Sources.MangaFire;
using Maki.Sources.TopManhua;
using Microsoft.Extensions.Time.Testing;
using PuppeteerSharp;
using Xunit.Abstractions;
namespace Maki.Sources.Tests.Browser;
public class SharedBrowserPoolTests : IDisposable {
    private readonly ITestOutputHelper _output;
    private readonly string _root = Directory.CreateTempSubdirectory("maki-pool-").FullName;
    private readonly BrowserInstaller _installer;
    private int _drops;
    public SharedBrowserPoolTests(ITestOutputHelper output) {
        _output = output;
        var directory = Combine(_root, "chromium_headless_shell-test");
        var build = new BrowserInstaller.BrowserBuild(["https://fixture.test/shell.zip"], Combine("shell", "headless_shell"), "");
        Directory.CreateDirectory(Combine(directory, "shell"));
        File.WriteAllText(Combine(directory, "shell", "headless_shell"), "");
        File.WriteAllText(Combine(directory, "INSTALLATION_COMPLETE"), "");
        _installer = new BrowserInstaller(null, NullLogger.Instance, directory, build, Secs(5));
    }
    public void Dispose() {
        _installer.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
    private HeadlessBrowserLauncher CreateLauncher(Func<LaunchOptions, Task<IBrowser>> launch, TimeSpan? idleTimeout = null, TimeProvider? timeProvider = null, TimeSpan? closeTimeout = null, TimeSpan? releaseOthersIdleFor = null, bool useDefaultReleaseOthers = true) =>
        new(_installer, launch, () => Interlocked.Increment(ref _drops), closeTimeout ?? Secs(5), timeProvider) { IdleTimeout = idleTimeout ?? TimeSpan.Zero, ReleaseOthersIdleFor = useDefaultReleaseOthers ? HeadlessBrowserLauncher.DefaultReleaseOthersIdleFor : releaseOthersIdleFor, };
    private sealed class FakeBrowserHandle {
        private EventHandler? _disconnected;
        private readonly Func<Task>? _onClose;
        private readonly Func<BrowserContextOptions?, Task<IBrowserContext>>? _onCreateContext;
        public TaskCompletionSource CloseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Connected { get; set; } = true;
        public int CloseCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public int CreateContextCalls { get; private set; }
        public IBrowser Instance { get; }
        public FakeBrowserHandle(Func<Task>? onClose = null, Func<BrowserContextOptions?, Task<IBrowserContext>>? onCreateContext = null) {
            _onClose = onClose;
            _onCreateContext = onCreateContext;
            var (instance, _) = Fake<IBrowser>.Create((name, args) => { switch (name) { case "get_IsConnected": return Connected; case "add_Disconnected": _disconnected += (EventHandler)args![0]!; return null; case "remove_Disconnected": _disconnected -= (EventHandler)args![0]!; return null; case nameof(IBrowser.CreateBrowserContextAsync): CreateContextCalls++; if (_onCreateContext is not null) {
                            return _onCreateContext(args is { Length: > 0 } ? args[0] as BrowserContextOptions : null);
                        }
                        return FromResult(CreateContext().Instance);
                    case nameof(IBrowser.CloseAsync):
                        CloseCalls++;
                        Connected = false;
                        CloseStarted.TrySetResult();
                        return _onClose is not null ? _onClose() : CompletedTask;
                    case nameof(IDisposable.Dispose):
                        DisposeCalls++;
                        Closed.TrySetResult();
                        return null;
                    default:
                        return null;
                }
            });
            Instance = instance;
        }
        public void SimulateDisconnect() { Connected = false; _disconnected?.Invoke(Instance, EventArgs.Empty); }
    }
    private sealed class FakeContextHandle {
        public int CloseCalls { get; private set; }
        public int NewPageCalls { get; private set; }
        public IBrowserContext Instance { get; }
        public FakeContextHandle(Func<Task<IPage>>? onNewPage = null, Func<Task>? onClose = null) {
            var (instance, _) = Fake<IBrowserContext>.Create((name, _) => { switch (name) { case nameof(IBrowserContext.NewPageAsync): NewPageCalls++; return onNewPage is not null ? onNewPage() : FromResult(CreateReadyPage()); case nameof(IBrowserContext.SetCookieAsync): return CompletedTask; case nameof(IBrowserContext.CloseAsync): CloseCalls++;
                        return onClose is not null ? onClose() : CompletedTask;
                    default:
                        return null;
                }
            });
            Instance = instance;
        }
    }
    private static FakeContextHandle CreateContext(Func<Task<IPage>>? onNewPage = null, Func<Task>? onClose = null) => new(onNewPage, onClose);
    private static IPage CreateReadyPage(Func<string, object?[]?, object?>? extra = null) {
        var windowJson = JsonDocument.Parse("""{"windowId":1}""").RootElement.Clone();
        var (client, _) = Fake<ICDPSession>.Create((name, args) => { if (name == nameof(ICDPSession.SendAsync)) { if (args is { Length: > 0 } && args[0] is "Browser.getWindowForTarget") { return FromResult(windowJson); } return Task.FromResult<JsonElement?>(null); } return CompletedTask; });
        var (page, _) = Fake<IPage>.Create((name, args) => { if (extra?.Invoke(name, args) is { } handled) { return handled; } return name switch { "get_Client" => client, nameof(IPage.CloseAsync) => CompletedTask, nameof(IPage.SetExtraHttpHeadersAsync) => CompletedTask, nameof(IPage.EvaluateExpressionOnNewDocumentAsync) => FromResult(new NewDocumentScriptEvaluation("1")),
                nameof(IPage.EvaluateExpressionAsync) => Task.FromResult<JsonElement?>(null),
                nameof(IPage.GetTitleAsync) => FromResult("Chapter 1"),
                nameof(IPage.GetContentAsync) => FromResult("<html><body>ok</body></html>"),
                nameof(IPage.SetCacheEnabledAsync) => CompletedTask,
                nameof(IPage.SetRequestInterceptionAsync) => CompletedTask,
                _ => null,
            };
        });
        return page;
    }
    private sealed class StubOwner(string name) : IIdleBrowser {
        public readonly List<TimeSpan> Asked = [];
        public Func<Task>? OnRelease;
        public string BrowserName => name;
        public bool IsRunning { get; set; }
        public async Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor) {
            Asked.Add(idleFor);
            if (!IsRunning) { return false; }
            IsRunning = false;
            if (OnRelease is not null) { await OnRelease(); }
            return true;
        }
    }
    private sealed class StubSettings(Dictionary<string, string?>? values = null) : IAppSettings {
        private readonly Dictionary<string, string?> _values = values ?? [];
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => FromResult(_values.GetValueOrDefault(key));
        public Task SetAsync(string key, string? value, CancellationToken ct = default) { _values[key] = value; return CompletedTask; }
    }
    private sealed class FlareStubHandler : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            FromResult(new HttpResponseMessage(OK) { Content = new StringContent("""{"status":"ok","solution":{"url":"https://www.topmanhua.fan/","status":200,"response":"<html></html>","cookies":[{"name":"cf_clearance","value":"ok"}],"userAgent":"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36"}}""",
                    UTF8,
                    "application/json"),
            });
    }
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private static ChallengeAwareFetcher CreateFetcher() {
        var factory = new StubHttpClientFactory(new FlareStubHandler());
        return new ChallengeAwareFetcher(factory, new FlareSolverrClient(factory), new StubSettings(new Dictionary<string, string?> { [SettingKeys.FlareSolverrUrl] = "http://flare.test:8191" }), NullLogger<ChallengeAwareFetcher>.Instance);
    }
    [Fact] public async Task Matching_launch_signatures_share_one_browser_and_refcount_teardown() {
        var launched = new List<FakeBrowserHandle>();
        await using var launcher = CreateLauncher(_ => { var handle = new FakeBrowserHandle(); launched.Add(handle); return FromResult(handle.Instance); });
        var ownerA = new StubOwner("MangaFire");
        var ownerB = new StubOwner("TopManhua");
        var leaseA = await launcher.AcquireAsync(null, default, ownerA);
        ownerA.IsRunning = true;
        var leaseB = await launcher.AcquireAsync([], default, ownerB);
        ownerB.IsRunning = true;
        var leaseC = await launcher.AcquireAsync(["  ", ""], default);
        Single(launched);
        Same(leaseA.Browser, leaseB.Browser);
        Same(leaseA.Browser, leaseC.Browser);
        Equal(1, launcher.Running);
        False(leaseA.IsEvicted);
        Empty(ownerA.Asked);
        Empty(ownerB.Asked);
        await leaseA.DisposeAsync();
        await leaseA.DisposeAsync();
        Equal(1, launcher.Running);
        Equal(0, launched[0].CloseCalls);
        Equal(0, _drops);
        await leaseB.DisposeAsync();
        Equal(1, launcher.Running);
        Equal(0, launched[0].CloseCalls);
        await leaseC.DisposeAsync();
        Equal(0, launcher.Running);
        Equal(1, launched[0].CloseCalls);
        Equal(1, _drops);
    }
    [Fact] public async Task Custom_launch_args_stay_isolated_in_separate_pool_slots() {
        var seenArgs = new List<string[]>();
        await using var launcher = CreateLauncher(options => { seenArgs.Add(options.Args); return FromResult(new FakeBrowserHandle().Instance); });
        await using var defaultLease = await launcher.AcquireAsync();
        await using var customLease1 = await launcher.AcquireAsync(["--host-resolver-rules=MAP mangafire.to 127.0.0.1"]);
        await using var customLease2 = await launcher.AcquireAsync(["  --host-resolver-rules=MAP mangafire.to 127.0.0.1  "]);
        await using var otherCustom = await launcher.AcquireAsync(["--host-resolver-rules=MAP other.test 127.0.0.1"]);
        Equal(3, seenArgs.Count);
        Equal(3, launcher.Running);
        NotSame(defaultLease.Browser, customLease1.Browser);
        Same(customLease1.Browser, customLease2.Browser);
        NotSame(customLease1.Browser, otherCustom.Browser);
        Contains(BrowserSupport.QuoteArgument("--host-resolver-rules=MAP mangafire.to 127.0.0.1"), seenArgs[1]);
        DoesNotContain(seenArgs[0], a => a.Contains("--host-resolver-rules", Ordinal));
    }
    [Fact] public void Launch_signature_normalization_canonicalizes_distinct_flags_and_preserves_duplicate_order() {
        var (defaultA, argsA) = HeadlessBrowserLauncher.NormalizeLaunchSignature("/bin/shell", null);
        var (defaultB, argsB) = HeadlessBrowserLauncher.NormalizeLaunchSignature("/bin/shell", ["", "   "]);
        Equal(defaultA, defaultB);
        Empty(argsA);
        Empty(argsB);
        var (orderedA, _) = HeadlessBrowserLauncher.NormalizeLaunchSignature("/bin/shell", ["--flag-b=2", "--flag-a=1"]);
        var (orderedB, _) = HeadlessBrowserLauncher.NormalizeLaunchSignature("/bin/shell", [" --flag-a=1 ", "--flag-b=2"]);
        Equal(orderedA, orderedB);
        var (dupA, dupArgsA) = HeadlessBrowserLauncher.NormalizeLaunchSignature("/bin/shell", ["--flag=1", "--flag=2"]);
        var (dupB, dupArgsB) = HeadlessBrowserLauncher.NormalizeLaunchSignature("/bin/shell", ["--flag=2", "--flag=1"]);
        NotEqual(dupA, dupB);
        Equal(["--flag=1", "--flag=2"], dupArgsA);
        Equal(["--flag=2", "--flag=1"], dupArgsB);
    }
    [Fact] public async Task Launching_a_different_signature_still_asks_other_idle_owners_to_release() {
        await using var launcher = CreateLauncher(_ => FromResult(new FakeBrowserHandle().Instance));
        var customOwner = new StubOwner("MangaFire");
        var defaultOwner = new StubOwner("TopManhua");
        var customLease = await launcher.AcquireAsync(["--host-resolver-rules=MAP a b"], default, customOwner);
        customOwner.IsRunning = true;
        customOwner.OnRelease = () => customLease.DisposeAsync().AsTask();
        await using var defaultLease = await launcher.AcquireAsync(null, default, defaultOwner);
        Equal([HeadlessBrowserLauncher.DefaultReleaseOthersIdleFor], customOwner.Asked);
        False(customOwner.IsRunning);
        Equal(1, launcher.Running);
        Equal(0, _drops);
    }
    [Fact] public async Task Concurrent_acquires_for_the_same_signature_coalesce_into_a_single_launch() {
        var launchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchCount = 0;
        await using var launcher = CreateLauncher(_ => { Interlocked.Increment(ref launchCount); launchStarted.TrySetResult(); return allowFinish.Task; });
        var firstTask = launcher.AcquireAsync();
        await launchStarted.Task;
        var secondTask = launcher.AcquireAsync();
        var thirdTask = launcher.AcquireAsync();
        var browser = new FakeBrowserHandle();
        allowFinish.SetResult(browser.Instance);
        var leases = await WhenAll(firstTask, secondTask, thirdTask);
        Equal(1, launchCount);
        Equal(1, launcher.Running);
        Same(browser.Instance, leases[0].Browser);
        Same(browser.Instance, leases[1].Browser);
        Same(browser.Instance, leases[2].Browser);
        foreach (var lease in leases) { await lease.DisposeAsync(); }
        Equal(0, launcher.Running);
        Equal(1, browser.CloseCalls);
    }
    [Fact] public async Task Cancelling_one_coalesced_waiter_does_not_abort_the_launch_for_other_waiters() {
        var launchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchCount = 0;
        await using var launcher = CreateLauncher(_ => { Interlocked.Increment(ref launchCount); launchStarted.TrySetResult(); return allowFinish.Task; });
        using var ctsA = new CancellationTokenSource();
        var waiterA = launcher.AcquireAsync(ct: ctsA.Token);
        await launchStarted.Task;
        var waiterB = launcher.AcquireAsync();
        await ctsA.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => waiterA);
        var browser = new FakeBrowserHandle();
        allowFinish.SetResult(browser.Instance);
        await using var leaseB = await waiterB;
        Equal(1, launchCount);
        Same(browser.Instance, leaseB.Browser);
        Equal(1, launcher.Running);
    }
    [Fact] public async Task Cancelling_the_only_waiter_closes_a_browser_that_finishes_launching_after_cancellation() {
        var launchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var launcher = CreateLauncher(_ => { launchStarted.TrySetResult(); return allowFinish.Task; });
        using var cts = new CancellationTokenSource();
        var acquire = launcher.AcquireAsync(ct: cts.Token);
        await launchStarted.Task;
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => acquire);
        var browser = new FakeBrowserHandle();
        allowFinish.SetResult(browser.Instance);
        await browser.Closed.Task.WaitAsync(Secs(5));
        Equal(0, launcher.Running);
        Equal(1, browser.CloseCalls);
    }
    [Fact] public async Task Cancelling_during_ReleaseOthersAsync_aborts_before_launching_a_browser() {
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchCalls = 0;
        await using var launcher = CreateLauncher(_ => { Interlocked.Increment(ref launchCalls); return FromResult(new FakeBrowserHandle().Instance); });
        var existingOwner = new StubOwner("Custom");
        var existingLease = await launcher.AcquireAsync(["--custom=1"], default, existingOwner);
        existingOwner.IsRunning = true;
        existingOwner.OnRelease = async () => { releaseEntered.TrySetResult(); await allowRelease.Task; await existingLease.DisposeAsync(); };
        using var cts = new CancellationTokenSource();
        var secondOwner = new StubOwner("Default");
        var acquire = launcher.AcquireAsync(null, cts.Token, secondOwner);
        await releaseEntered.Task;
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => acquire);
        allowRelease.SetResult();
        await existingLease.DisposeAsync();
        Equal(1, launchCalls);
    }
    [Fact] public async Task Startup_disconnect_fails_fast_instead_of_looping() {
        var launchCalls = 0;
        var disconnectedAtStartup = new FakeBrowserHandle { Connected = false };
        await using var launcher = CreateLauncher(_ => { Interlocked.Increment(ref launchCalls); return FromResult(disconnectedAtStartup.Instance); });
        await ThrowsAsync<ProcessException>(() => launcher.AcquireAsync());
        Equal(1, launchCalls);
        Equal(1, disconnectedAtStartup.CloseCalls);
        Equal(0, launcher.Running);
    }
    [Fact] public async Task Disconnected_browser_is_evicted_and_replaced_on_next_acquire() {
        var first = new FakeBrowserHandle();
        var second = new FakeBrowserHandle();
        var browsers = new Queue<FakeBrowserHandle>([first, second]);
        await using var launcher = CreateLauncher(_ => FromResult(browsers.Dequeue().Instance));
        var firstLease = await launcher.AcquireAsync();
        Same(first.Instance, firstLease.Browser);
        first.SimulateDisconnect();
        await first.Closed.Task.WaitAsync(Secs(5));
        True(firstLease.IsEvicted);
        Equal(1, first.CloseCalls);
        Equal(0, launcher.Running);
        await using var secondLease = await launcher.AcquireAsync();
        Same(second.Instance, secondLease.Browser);
        Equal(1, launcher.Running);
        await firstLease.DisposeAsync();
        Equal(1, launcher.Running);
        Equal(0, second.CloseCalls);
    }
    [Fact] public async Task Invalidating_a_shared_connected_lease_evicts_and_flags_sibling_without_killing_in_flight_work() {
        var first = new FakeBrowserHandle();
        var second = new FakeBrowserHandle();
        var browsers = new Queue<FakeBrowserHandle>([first, second]);
        await using var launcher = CreateLauncher(_ => FromResult(browsers.Dequeue().Instance));
        var leaseA = await launcher.AcquireAsync();
        var leaseB = await launcher.AcquireAsync();
        Same(first.Instance, leaseA.Browser);
        Same(first.Instance, leaseB.Browser);
        await leaseA.InvalidateAsync();
        Equal(0, first.CloseCalls);
        Equal(1, launcher.Running);
        True(leaseB.IsEvicted);
        await using var retryLease = await launcher.AcquireAsync();
        Same(second.Instance, retryLease.Browser);
        False(retryLease.IsEvicted);
        Equal(2, launcher.Running);
        await leaseB.DisposeAsync();
        Equal(1, first.CloseCalls);
        Equal(1, launcher.Running);
    }
    [Fact] public async Task Invalidating_a_shared_lease_asks_sibling_owners_to_let_go_of_the_retired_browser() {
        var first = new FakeBrowserHandle();
        var second = new FakeBrowserHandle();
        var browsers = new Queue<FakeBrowserHandle>([first, second]);
        await using var launcher = CreateLauncher(_ => FromResult(browsers.Dequeue().Instance));
        var sibling = new EvictionOwner();
        var leaseA = await launcher.AcquireAsync();
        sibling.Lease = await launcher.AcquireAsync(owner: sibling);
        await leaseA.InvalidateAsync();
        await sibling.Released.Task.WaitAsync(Secs(5));
        Null(sibling.Lease);
        Equal(1, first.CloseCalls);
        await using var replacement = await launcher.AcquireAsync();
        Same(second.Instance, replacement.Browser);
        Equal(1, launcher.Running);
    }
    private sealed class EvictionOwner : IIdleBrowser {
        public HeadlessBrowserLauncher.BrowserLease? Lease;
        public readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string BrowserName => "Sibling";
        public bool IsRunning => Lease is not null;
        public Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor) => FromResult(false);
        public async Task<bool> ReleaseIfEvictedAsync() {
            if (Lease is not { IsEvicted: true } lease) { return false; }
            Lease = null;
            await lease.DisposeAsync();
            Released.TrySetResult();
            return true;
        }
    }
    [Fact] public async Task Failed_coalesced_launch_propagates_to_all_waiters_and_next_acquire_retries_cleanly() {
        var launchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failLaunch = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var launcher = CreateLauncher(_ => { if (Interlocked.Increment(ref attempts) == 1) { launchStarted.TrySetResult(); return failLaunch.Task; } return FromResult(new FakeBrowserHandle().Instance); });
        var first = launcher.AcquireAsync();
        await launchStarted.Task;
        var second = launcher.AcquireAsync();
        failLaunch.SetException(new ProcessException("crash during startup"));
        await ThrowsAsync<ProcessException>(() => first);
        await ThrowsAsync<ProcessException>(() => second);
        Equal(0, launcher.Running);
        await using var recovered = await launcher.AcquireAsync();
        Equal(2, attempts);
        Equal(1, launcher.Running);
    }
    [Fact] public async Task Invalidating_a_disconnected_shared_lease_closes_immediately() {
        var first = new FakeBrowserHandle();
        var second = new FakeBrowserHandle();
        var queue = new Queue<FakeBrowserHandle>([first, second]);
        await using var launcher = CreateLauncher(_ => FromResult(queue.Dequeue().Instance));
        var leaseA = await launcher.AcquireAsync();
        var leaseB = await launcher.AcquireAsync();
        first.Connected = false;
        await leaseA.InvalidateAsync();
        Equal(1, first.CloseCalls);
        Equal(0, launcher.Running);
        await using var replacement = await launcher.AcquireAsync();
        Same(second.Instance, replacement.Browser);
        Equal(1, launcher.Running);
        await leaseB.DisposeAsync();
        Equal(1, launcher.Running);
    }
    [Fact] public async Task Idle_timeout_keeps_browser_warm_for_reuse_and_closes_when_elapsed() {
        var time = new FakeTimeProvider(UtcOff(2026, 12, 4, 12, 0, 0));
        var launched = new List<FakeBrowserHandle>();
        await using var launcher = CreateLauncher(_ => { var b = new FakeBrowserHandle(); launched.Add(b); return FromResult(b.Instance); }, idleTimeout: Secs(30), timeProvider: time);
        var lease1 = await launcher.AcquireAsync();
        await lease1.DisposeAsync();
        Equal(1, launcher.Running);
        Equal(0, launched[0].CloseCalls);
        time.Advance(Secs(20));
        var lease2 = await launcher.AcquireAsync();
        Single(launched);
        Same(launched[0].Instance, lease2.Browser);
        time.Advance(Secs(20));
        Equal(0, launched[0].CloseCalls);
        await lease2.DisposeAsync();
        time.Advance(Secs(30));
        await launched[0].Closed.Task.WaitAsync(Secs(5));
        Equal(0, launcher.Running);
        Equal(1, launched[0].CloseCalls);
        Equal(1, _drops);
    }
    [Fact] public async Task Disposing_launcher_waits_for_in_flight_closes_and_dedicated_launches() {
        var allowClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closingBrowser = new FakeBrowserHandle(onClose: () => allowClose.Task);
        var dedicatedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDedicated = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dedicatedBrowser = new FakeBrowserHandle();
        var calls = 0;
        var launcher = CreateLauncher(_ => { if (Interlocked.Increment(ref calls) == 1) { return FromResult(closingBrowser.Instance); } dedicatedStarted.TrySetResult(); return allowDedicated.Task; });
        var lease = await launcher.AcquireAsync();
        var releaseTask = lease.DisposeAsync().AsTask();
        await closingBrowser.CloseStarted.Task;
        var dedicatedTask = launcher.LaunchAsync();
        await dedicatedStarted.Task;
        var disposeTask = launcher.DisposeAsync().AsTask();
        False(disposeTask.IsCompleted);
        allowDedicated.SetResult(dedicatedBrowser.Instance);
        await ThrowsAsync<ObjectDisposedException>(() => dedicatedTask);
        Equal(1, dedicatedBrowser.CloseCalls);
        False(disposeTask.IsCompleted);
        allowClose.SetResult();
        await WhenAll(releaseTask, disposeTask);
        Equal(0, launcher.Running);
        Equal(1, closingBrowser.CloseCalls);
        Equal(1, _drops);
        await ThrowsAsync<ObjectDisposedException>(() => launcher.AcquireAsync());
        await ThrowsAsync<ObjectDisposedException>(() => launcher.LaunchAsync());
    }
    [Fact] public async Task TryCloseAsync_reports_false_when_context_close_throws() {
        var healthy = CreateContext();
        var broken = CreateContext(onClose: () => Task.FromException(new TargetClosedException("wedged")));
        True(await BrowserSupport.TryCloseAsync(null));
        True(await BrowserSupport.TryCloseAsync(healthy.Instance));
        False(await BrowserSupport.TryCloseAsync(broken.Instance));
    }
    [Fact] public async Task Failed_context_close_retires_shared_browser_slot_and_sibling_migrates() {
        var contextCloseShouldFail = true;
        var contexts = new List<FakeContextHandle>();
        var browsers = new List<FakeBrowserHandle>();
        await using var launcher = CreateLauncher(_ => { FakeBrowserHandle handle = null!; handle = new FakeBrowserHandle(onCreateContext: _ => { var shouldFail = contextCloseShouldFail; contextCloseShouldFail = false; var ctx = CreateContext(onNewPage: () => FromResult(CreateReadyPage((name, _) => { if (name == nameof(IPage.GoToAsync)) { return Task.FromResult<IResponse>(null!); }
                        if (name == nameof(IPage.EvaluateFunctionAsync) || name == nameof(IPage.EvaluateExpressionAsync)) { return Task.FromResult<string?>(null); }
                        return null;
                    })),
                    onClose: shouldFail ? () => Task.FromException(new TargetClosedException("context stuck")) : null);
                contexts.Add(ctx);
                return FromResult(ctx.Instance);
            });
            browsers.Add(handle);
            return FromResult(handle.Instance);
        });
        var fetcher = CreateFetcher();
        await using var topManhua = new TopManhuaImageBrowser(fetcher, launcher, NullLogger<TopManhuaImageBrowser>.Instance);
        var siblingLease = await launcher.AcquireAsync();
        Single(browsers);
        using (var staged = await topManhua.FetchImagesAsync("https://www.topmanhua.fan/ch/1", [], default)) { Empty(staged.Paths); }
        Single(browsers);
        Equal(1, launcher.Running);
        True(await topManhua.ReleaseIfIdleAsync(TimeSpan.Zero));
        True(siblingLease.IsEvicted);
        Equal(0, browsers[0].CloseCalls);
        await siblingLease.DisposeAsync();
        Equal(1, browsers[0].CloseCalls);
        using (var staged2 = await topManhua.FetchImagesAsync("https://www.topmanhua.fan/ch/2", [], default)) { Empty(staged2.Paths); }
        Equal(2, browsers.Count);
        Equal(1, launcher.Running);
    }
    [Fact] public async Task Context_local_NewPage_failure_resets_context_without_evicting_connected_shared_browser() {
        var newPageCalls = 0;
        var browsers = new List<FakeBrowserHandle>();
        await using var launcher = CreateLauncher(_ => { var handle = new FakeBrowserHandle(onCreateContext: _ => { var ctx = CreateContext(onNewPage: () => { if (Interlocked.Increment(ref newPageCalls) == 1) { return Task.FromException<IPage>(new TargetClosedException("transient context error")); } return FromResult(CreateReadyPage((name, _) =>
                        name == nameof(IPage.GoToAsync) ? Task.FromResult<IResponse>(null!) : null));
                });
                return FromResult(ctx.Instance);
            });
            browsers.Add(handle);
            return FromResult(handle.Instance);
        });
        var fetcher = CreateFetcher();
        await using var topManhua = new TopManhuaImageBrowser(fetcher, launcher, NullLogger<TopManhuaImageBrowser>.Instance);
        await using var siblingLease = await launcher.AcquireAsync();
        using (var staged = await topManhua.FetchImagesAsync("https://www.topmanhua.fan/ch/1", [], default)) { Empty(staged.Paths); }
        Single(browsers);
        False(siblingLease.IsEvicted);
        Equal(2, browsers[0].CreateContextCalls);
        Equal(1, launcher.Running);
    }
    [Fact] public async Task Context_creation_failure_on_connected_shared_browser_does_not_evict_sibling() {
        var browsers = new List<FakeBrowserHandle>();
        await using var launcher = CreateLauncher(_ => { var handle = new FakeBrowserHandle(onCreateContext: _ => Task.FromException<IBrowserContext>(new PuppeteerException("invalid proxy config"))); browsers.Add(handle); return FromResult(handle.Instance); });
        var fetcher = CreateFetcher();
        await using var topManhua = new TopManhuaImageBrowser(fetcher, launcher, NullLogger<TopManhuaImageBrowser>.Instance);
        await using var siblingLease = await launcher.AcquireAsync();
        await ThrowsAsync<PuppeteerException>(() => topManhua.FetchImagesAsync("https://www.topmanhua.fan/ch/1", [], default));
        Single(browsers);
        False(siblingLease.IsEvicted);
        Equal(0, browsers[0].CloseCalls);
    }
    [Fact] public async Task Shared_browser_contexts_isolate_cookies_storage_headers_and_proxy_in_real_shell() {
        if (BrowserInstaller.ExecutablePath() is not { } exe || !File.Exists(exe)) { _output.WriteLine("The headless shell is not installed here; real-shell isolation check skipped."); return; }
        using var origin = new LocalTestServer();
        using var proxy = new LocalHttpProxyServer();
        origin.Start();
        proxy.Start();
        await using var launcher = new HeadlessBrowserLauncher();
        await using var leaseA = await launcher.AcquireAsync();
        await using var leaseB = await launcher.AcquireAsync();
        Same(leaseA.Browser, leaseB.Browser);
        Equal(1, launcher.Running);
        var directRoute = ProxyRoute.Direct;
        var proxiedRoute = ProxyRoute.Via(new Uri(proxy.BaseUrl));
        var ctxA = await leaseA.Browser.CreateBrowserContextAsync(BrowserSupport.ContextOptions(directRoute));
        var ctxB = await leaseB.Browser.CreateBrowserContextAsync(BrowserSupport.ContextOptions(proxiedRoute));
        try {
            await ctxA.SetCookieAsync(new CookieData { Name = "source", Value = "mangafire", Domain = "127.0.0.1", Path = "/" });
            await ctxB.SetCookieAsync(new CookieData { Name = "source", Value = "topmanhua", Domain = "127.0.0.1", Path = "/" });
            await using var pageA = await ctxA.NewPageAsync();
            await using var pageB = await ctxB.NewPageAsync();
            const string uaA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";
            const string uaB = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/148.0.0.0 Safari/537.36";
            await BrowserSupport.PreparePageAsync(pageA, new BrowserProfile(uaA, 1280, 900, BrowserSupport.ClientHintsFor(uaA), [BrowserSupport.HideWebDriver], _ => false));
            await BrowserSupport.PreparePageAsync(pageB, new BrowserProfile(uaB, TopManhuaImageBrowser.ViewportWidth, TopManhuaImageBrowser.ViewportHeight, BrowserSupport.ClientHintsFor(uaB, brandSecond: true), [BrowserSupport.HideWebDriver], _ => false));
            await pageA.GoToAsync($"{origin.BaseUrl}/echo?id=a");
            await pageA.EvaluateExpressionAsync("localStorage.setItem('tag', 'mf')");
            await pageB.GoToAsync($"{origin.BaseUrl}/echo?id=b");
            await pageB.EvaluateExpressionAsync("localStorage.setItem('tag', 'tm')");
            Equal("mf", await pageA.EvaluateExpressionAsync<string>("localStorage.getItem('tag')"));
            Equal("tm", await pageB.EvaluateExpressionAsync<string>("localStorage.getItem('tag')"));
            var reqA = origin.Requests["a"];
            var reqB = origin.Requests["b"];
            Equal(uaA, reqA["User-Agent"]);
            Equal(uaB, reqB["User-Agent"]);
            Contains("source=mangafire", reqA["Cookie"]);
            Contains("source=topmanhua", reqB["Cookie"]);
            Contains("Google Chrome", reqA["sec-ch-ua"]);
            Contains("Not_A Brand", reqB["sec-ch-ua"]);
            Equal(0, proxy.RequestCountFor("a"));
            True(proxy.RequestCountFor("b") > 0);
        } finally { await BrowserSupport.CloseQuietlyAsync(ctxA); await BrowserSupport.CloseQuietlyAsync(ctxB); }
    }
    [Fact] public async Task TopManhua_activation_loads_offscreen_lazy_images_with_900px_viewport_in_real_shell() {
        if (BrowserInstaller.ExecutablePath() is not { } exe || !File.Exists(exe)) { _output.WriteLine("The headless shell is not installed here; real-shell lazy-load check skipped."); return; }
        using var origin = new LocalTestServer();
        origin.Start();
        await using var launcher = new HeadlessBrowserLauncher();
        await using var lease = await launcher.AcquireAsync();
        var ctx = await lease.Browser.CreateBrowserContextAsync();
        try {
            await using var page = await ctx.NewPageAsync();
            const string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";
            await BrowserSupport.PreparePageAsync(page, new BrowserProfile(ua, TopManhuaImageBrowser.ViewportWidth, TopManhuaImageBrowser.ViewportHeight, BrowserSupport.ClientHintsFor(ua, brandSecond: true), [BrowserSupport.HideWebDriver], _ => false));
            var captured = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            page.Response += (_, e) => {
                if (e.Response.Url.Contains("/img/", Ordinal) && e.Response.Ok) { captured[e.Response.Url] = 0; }
            };
            await page.GoToAsync($"{origin.BaseUrl}/lazy-chapter");
            var totalActivated = 0;
            while (true) {
                var batch = await page.EvaluateFunctionAsync<TopManhuaImageBrowser.ActivationBatch>(TopManhuaImageBrowser.ActivateImagesScript, 4);
                if (batch is null || batch.Urls.Length == 0) { break; }
                totalActivated += batch.Urls.Length;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && !batch.Urls.All(captured.ContainsKey)) { await Task.Delay(25); }
                All(batch.Urls, url => True(captured.ContainsKey(url), $"Image did not load: {url}"));
            }
            Equal(LocalTestServer.LazyImageCount, totalActivated);
            Equal(LocalTestServer.LazyImageCount, captured.Count);
        } finally { await BrowserSupport.CloseQuietlyAsync(ctx); }
    }
    private sealed class LocalTestServer : IDisposable {
        public const int LazyImageCount = 12;
        private static readonly byte[] OnePixelPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        public ConcurrentDictionary<string, Dictionary<string, string>> Requests { get; } = new();
        public string BaseUrl { get; }
        public LocalTestServer() {
            using var sock = new TcpListener(IPAddress.Loopback, 0);
            sock.Start();
            var port = ((IPEndPoint)sock.LocalEndpoint).Port;
            sock.Stop();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
        }
        public void Start() {
            _listener.Start();
            _ = Task.Run(async () => { while (!_cts.IsCancellationRequested) { HttpListenerContext ctx; try { ctx = await _listener.GetContextAsync(); } catch { break; } _ = Task.Run(() => HandleAsync(ctx)); } });
        }
        private async Task HandleAsync(HttpListenerContext ctx) {
            try {
                var path = ctx.Request.Url!.AbsolutePath;
                if (path == "/echo") {
                    var id = ctx.Request.QueryString["id"] ?? "";
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string key in ctx.Request.Headers.Keys) { headers[key] = ctx.Request.Headers[key] ?? ""; }
                    Requests[id] = headers;
                    var body = UTF8.GetBytes("<!doctype html><html><body>ok</body></html>");
                    ctx.Response.ContentType = "text/html";
                    await ctx.Response.OutputStream.WriteAsync(body);
                } else if (path == "/lazy-chapter") {
                    var sb = new StringBuilder("<!doctype html><html><body style='margin:0'><div style='height:5000px'></div><div class='reading-content'>");
                    for (var i = 1; i <= LazyImageCount; i++) {
                        sb.Append($"<img loading='lazy' data-src='{BaseUrl}/img/{i:00}.png' style='display:block;width:800px;height:1200px'/>");
                    }
                    sb.Append("</div></body></html>");
                    var body = UTF8.GetBytes(sb.ToString());
                    ctx.Response.ContentType = "text/html";
                    await ctx.Response.OutputStream.WriteAsync(body);
                } else if (path.StartsWith("/img/", Ordinal)) { ctx.Response.ContentType = "image/png"; await ctx.Response.OutputStream.WriteAsync(OnePixelPng); }
                else { ctx.Response.StatusCode = 404; }
            } catch {
            } finally {
                try { ctx.Response.Close(); } catch { }
            }
        }
        public void Dispose() {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }
    private sealed class LocalHttpProxyServer : IDisposable {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly HttpClient _forwarder = new();
        private readonly ConcurrentBag<string> _seenUrls = [];
        public string BaseUrl { get; private set; } = "";
        public int RequestCountFor(string id) => _seenUrls.Count(u => u.Contains($"id={id}", Ordinal));
        public void Start() {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _ = Task.Run(async () => { while (!_cts.IsCancellationRequested) { TcpClient client; try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { break; } _ = Task.Run(() => HandleClientAsync(client)); } });
        }
        private async Task HandleClientAsync(TcpClient client) {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true)) {
                try {
                    var requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(requestLine)) { return; }
                    var parts = requestLine.Split(' ');
                    if (parts.Length < 2) { return; }
                    var method = parts[0];
                    var url = parts[1];
                    _seenUrls.Add(url);
                    using var msg = new HttpRequestMessage(new HttpMethod(method), url);
                    while (await reader.ReadLineAsync() is { Length: > 0 } line) {
                        var colon = line.IndexOf(':');
                        if (colon > 0) {
                            var name = line[..colon].Trim();
                            var value = line[(colon + 1)..].Trim();
                            if (!name.Equals("Host", OrdinalIgnoreCase) && !name.Equals("Proxy-Connection", OrdinalIgnoreCase)) { msg.Headers.TryAddWithoutValidation(name, value); }
                        }
                    }
                    using var resp = await _forwarder.SendAsync(msg, _cts.Token);
                    var bytes = await resp.Content.ReadAsByteArrayAsync(_cts.Token);
                    var header = $"HTTP/1.1 {(int)resp.StatusCode} {resp.ReasonPhrase}\r\nContent-Type: {resp.Content.Headers.ContentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    var headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, _cts.Token);
                    await stream.WriteAsync(bytes, _cts.Token);
                } catch {
                }
            }
        }
        public void Dispose() {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            _forwarder.Dispose();
            _cts.Dispose();
        }
    }
}
