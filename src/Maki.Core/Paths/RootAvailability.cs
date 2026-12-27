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

    private sealed class Check
    {
        public Check(string key, string root, Func<string, bool> look) => Answer = new(() => Task.Factory.StartNew(() =>
        {
            try
            {
                return look(root);
            }
            finally
            {
                // Also when nobody waits any more, or the next caller would be told what was true back then.
                Running.TryRemove(KeyValuePair.Create(key, this));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

        public Lazy<Task<bool>> Answer { get; }
        public long StartedAt { get; } = Environment.TickCount64;

        /// <summary>A caller stopped waiting for it.</summary>
        public volatile bool GivenUp;

        public bool Stalled => GivenUp && !Answer.Value.IsCompleted;
    }

    private static readonly ConcurrentDictionary<string, Check> Running = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="root"/> is there, and lists something when <paramref name="holdsFiles"/> says it should.</summary>
    public static Task<bool> IsOnlineAsync(string root, bool holdsFiles, CancellationToken ct) =>
        IsOnlineAsync(root, holdsFiles ? "files" : "folder",
            holdsFiles ? LibraryPaths.RootListable : Directory.Exists, Limit, ct);

    internal static async Task<bool> IsOnlineAsync(
        string root, string kind, Func<string, bool> look, TimeSpan limit, CancellationToken ct)
    {
        // One thread per folder at most: a check that has not come back is waited on again, not started again,
        // and while it is late no other kind of check starts.
        if (IsStalled(root))
        {
            return false;
        }

        var check = Running.GetOrAdd($"{kind}:{root}", key => new Check(key, root, look));
        var left = limit - TimeSpan.FromMilliseconds(Environment.TickCount64 - check.StartedAt);
        try
        {
            return await check.Answer.Value.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
        }
        catch (TimeoutException)
        {
            check.GivenUp = true;
            return false;
        }
    }

    /// <summary>Whether the last check of <paramref name="root"/> never came back, so nothing else should touch it either.</summary>
    public static bool IsStalled(string root) =>
        Running.TryGetValue($"files:{root}", out var files) && files.Stalled ||
        Running.TryGetValue($"folder:{root}", out var folder) && folder.Stalled;
}
