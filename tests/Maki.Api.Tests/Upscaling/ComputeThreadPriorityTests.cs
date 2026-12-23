using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class ComputeThreadPriorityTests
{
    [Fact]
    public void A_compute_thread_steps_back_and_other_threads_do_not()
    {
        string? before = null, after = null, child = null;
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
            Assert.Equal("0", before);
            Assert.Equal("5", after);
            Assert.Equal("5", child);
            Assert.Equal("0", Nice());
        }
    }

    /// <summary>The calling thread's nice value: 0 is normal. Null off Linux.</summary>
    private static string? Nice()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        // Field 19 of proc_pid_stat(5); the name in field 2 may hold spaces, so counted from its closing bracket.
        var stat = File.ReadAllText("/proc/thread-self/stat");
        return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[16];
    }
}
