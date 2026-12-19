using PuppeteerSharp;

namespace Maki.Sources.Common;

internal static class CancellableBrowserCall
{
    public static async Task<T> RunAsync<T>(Func<Task> closePage, Func<Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Dedicated TCS ensures closePage() runs before the call unblocks (WaitAsync runs LIFO).
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() =>
        {
            try { _ = closePage(); }
            finally { cancelled.TrySetResult(); }
        });

        var work = action();
        try
        {
            if (await Task.WhenAny(work, cancelled.Task) != work)
            {
                _ = work.ContinueWith(static t =>
                {
                    if (t.IsFaulted) _ = t.Exception;
                    else if (t.IsCompletedSuccessfully && t.Result is IDisposable d) d.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new OperationCanceledException(ct);
            }
            return await work;
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }
}
