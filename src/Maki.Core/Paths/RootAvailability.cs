using System.Collections.Concurrent;

namespace Maki.Core.Paths;

/// <summary>
/// Asks whether a folder is there without waiting for ever. A dropped NFS or SMB share does not fail a call,
/// it holds it, sometimes for hours, and a call that hangs in the kernel cannot be cancelled. So the check
/// runs on a thread of its own and a folder that does not answer in time counts as offline.
/// </summary>
public static class RootAvailability
{
    /// <summary>Longer than a sleeping disk takes to spin up.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private sealed record Check(Lazy<Task<bool>> Answer, long StartedAt);

    private static readonly ConcurrentDictionary<string, Check> Running = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="root"/> is there, and lists something when <paramref name="holdsFiles"/> says it should.</summary>
    public static Task<bool> IsOnlineAsync(string root, bool holdsFiles, CancellationToken ct) =>
        IsOnlineAsync(root, holdsFiles ? "files" : "folder",
            holdsFiles ? LibraryPaths.RootListable : Directory.Exists, Limit, ct);

    internal static async Task<bool> IsOnlineAsync(
        string root, string kind, Func<string, bool> look, TimeSpan limit, CancellationToken ct)
    {
        // One thread per folder at most: a check that has not come back is waited on again, not started again.
        var key = $"{kind}:{root}";
        var check = Running.GetOrAdd(key, _ => new Check(
            new Lazy<Task<bool>>(() => Task.Factory.StartNew(
                () => look(root), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)),
            Environment.TickCount64));
        var answer = check.Answer.Value;
        var left = limit - TimeSpan.FromMilliseconds(Environment.TickCount64 - check.StartedAt);
        try
        {
            return await answer.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            if (answer.IsCompleted)
            {
                Running.TryRemove(KeyValuePair.Create(key, check));
            }
        }
    }

    /// <summary>Whether the last check of <paramref name="root"/> never came back, so nothing else should touch it either.</summary>
    public static bool IsStalled(string root) =>
        Running.TryGetValue($"files:{root}", out var files) && Late(files) ||
        Running.TryGetValue($"folder:{root}", out var folder) && Late(folder);

    private static bool Late(Check check) =>
        !check.Answer.Value.IsCompleted && Environment.TickCount64 - check.StartedAt >= Limit.TotalMilliseconds;
}
