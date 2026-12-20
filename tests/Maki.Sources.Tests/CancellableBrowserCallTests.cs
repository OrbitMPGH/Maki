using PuppeteerSharp;
namespace Maki.Sources.Tests;
public class CancellableBrowserCallTests {
    [Fact] public async Task Cancelling_closes_the_page_and_surfaces_a_cancellation() {
        var stuck = new TaskCompletionSource<int>();
        var closed = 0;
        using var cts = new CancellationTokenSource();
        var call = CancellableBrowserCall.RunAsync(() => { closed++; stuck.SetException(new PuppeteerException("Target page, context or browser has been closed")); return CompletedTask; }, () => stuck.Task, cts.Token);
        False(call.IsCompleted);
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => call);
        Equal(1, closed);
    }
    [Fact] public async Task Cancelling_returns_even_when_closing_the_page_does_not_end_the_wait() {
        var never = new TaskCompletionSource<int>();
        using var cts = new CancellationTokenSource();
        var call = CancellableBrowserCall.RunAsync(() => CompletedTask, () => never.Task, cts.Token);
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Secs(5)));
    }
    [Fact] public async Task A_body_that_never_arrives_times_out() {
        var response = Browser.Fake<IResponse>.Create((name, _) => name == nameof(IResponse.TextAsync) ? new TaskCompletionSource<string>().Task : null).Instance;
        await ThrowsAsync<TimeoutException>(() => BrowserSupport.ReadTextAsync(response, Ms(100), default));
    }
    [Fact] public async Task A_body_read_ends_with_its_caller() {
        var response = Browser.Fake<IResponse>.Create((name, _) => name == nameof(IResponse.TextAsync) ? new TaskCompletionSource<string>().Task : null).Instance;
        using var cts = new CancellationTokenSource(Ms(100));
        await ThrowsAnyAsync<OperationCanceledException>(() => BrowserSupport.ReadTextAsync(response, Mins(1), cts.Token));
    }
    [Fact] public async Task A_browser_failure_without_cancellation_is_left_alone() { await ThrowsAsync<PuppeteerException>(() => CancellableBrowserCall.RunAsync<int>(() => CompletedTask, () => throw new PuppeteerException("boom"), default)); }
    [Fact] public async Task A_token_cancelled_up_front_never_starts_the_action() {
        var started = false;
        await ThrowsAnyAsync<OperationCanceledException>(() => CancellableBrowserCall.RunAsync(() => CompletedTask, () => { started = true; return FromResult(0); }, new CancellationToken(canceled: true)));
        False(started);
    }
    [Fact] public async Task A_finished_call_returns_its_result() { var result = await CancellableBrowserCall.RunAsync(() => CompletedTask, () => FromResult(7), default); Equal(7, result); }
}
