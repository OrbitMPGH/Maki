using System.Globalization;
using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class ComputeThreadPriorityTests
{
    [Fact]
    public void A_compute_thread_steps_back_and_other_threads_do_not()
    {
        int? before = null, after = null, child = null;
        var thread = new Thread(() =>
        {
            before = Nice();
            ComputeThreadPriority.YieldToRequests();
            after = Nice();
            var inner = new Thread(() => child = Nice());
            inner.Start();
            inner.Join();
        });
        thread.Start();
        thread.Join();

        if (OperatingSystem.IsLinux())
        {
            Assert.NotNull(before);
            Assert.Equal(Math.Min(19, before.Value + 5), after);
            Assert.Equal(after, child);
            Assert.Equal(before, Nice());
        }
    }

    /// <summary>The nice value of the calling thread. Null off Linux.</summary>
    private static int? Nice() => OperatingSystem.IsLinux() ? NiceOf("/proc/thread-self/stat") : null;

    /// <summary>The nice value in a thread's stat file: 0 is normal, 19 the lowest priority.</summary>
    internal static int NiceOf(string statFile)
    {
        // Field 19 of proc_pid_stat(5); the name in field 2 may hold spaces, so counted from its closing bracket.
        var stat = File.ReadAllText(statFile);
        return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[16], CultureInfo.InvariantCulture);
    }
}
